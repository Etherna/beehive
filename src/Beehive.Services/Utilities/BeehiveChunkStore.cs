// Copyright 2021-present Etherna SA
// This file is part of Beehive.
// 
// Beehive is free software: you can redistribute it and/or modify it under the terms of the
// GNU Affero General Public License as published by the Free Software Foundation,
// either version 3 of the License, or (at your option) any later version.
// 
// Beehive is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY;
// without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU Affero General Public License for more details.
// 
// You should have received a copy of the GNU Affero General Public License along with Beehive.
// If not, see <https://www.gnu.org/licenses/>.

using Etherna.Beehive.Domain.Exceptions;
using Etherna.Beehive.Domain.Models;
using Etherna.Beehive.Persistence;
using Etherna.Beehive.Services.Extensions;
using Etherna.Beehive.Services.Utilities.Models;
using Etherna.MongoDB.Driver.GridFS;
using Etherna.MongoDB.Driver.Linq;
using Etherna.Scrinium.Core.Serialization.Modifiers;
using Etherna.Scrinium.Core.Utility;
using Etherna.SwarmSdk.Models;
using Etherna.SwarmSdk.Stores;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Etherna.Beehive.Services.Utilities
{
    /// <summary>
    /// The chunk store over beehive's db, falling back on the bee nodes for the chunks it doesn't hold: one node
    /// per chunk among the healthy ones, or the given source node only. A node's not found is final: the node
    /// already searched the network. With no healthy node to ask, a read of chunks the db doesn't hold fails with
    /// <see cref="BeeNodeUnavailableException"/>: it says nothing about the chunks. What a node serves is saved in the
    /// db at once, with <paramref name="onSavingChunk"/> applied.
    /// The db holds one document per chunk, keyed by its hash: a chunk held already is not created again, it takes
    /// the pins of the saved one. Chunks are inserted optimistically, the db read only after a refused insert. The deprecated stores (the chunks of 0.4.0 and the GridFS bucket before them) are
    /// read after it, never written but for the pins of the chunks they hold.
    /// The saving buffer is written by its flushes only: when it is full, right after a read from the nodes, and when
    /// the owner asks. A flush writes a buffer length of chunks at a time, each in its own transaction, and the chunks
    /// written leave the db context. The dispose writes nothing, and drops the chunks not flushed: an owner failing
    /// before its flush leaves none of them on the db.
    /// A chunk the db refuses fails the operation writing it: the write exception propagates, the chunks stay in
    /// the saving buffer, readable, and the store doesn't write again: every further add or flush throws the same
    /// failure at once, without a db round trip.
    /// With <paramref name="readFromNodes"/> false the store reads beehive's own chunks only: a chunk the db doesn't
    /// hold is not found, and no node is asked
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types")]
    public sealed class BeehiveChunkStore(
        IBeeNodeLiveManager beeNodeLiveManager,
        IBeehiveDbContext dbContext,
        ILogger logger,
        ISerializerModifierAccessor serializerModifierAccessor,
        int savingBufferLength = BeehiveChunkStore.DefaultSavingBufferLength,
        Action<Chunk>? onSavingChunk = null,
        BeeNodeLiveInstance? sourceNode = null,
        bool readFromNodes = true)
        : ReadOnlyChunkStoreBase, IAsyncDisposable, IChunkStore, IDisposable, IProximityAwareChunkStore
    {
        // Consts.
        /// <summary>
        /// The chunks buffered before a write, and the most written in one transaction
        /// </summary>
        /// <remarks>
        /// A transaction lives in the cache of MongoDB until its commit, and one that doesn't fit it never
        /// commits. Measured with chunks of 4 KB: a cache of 256 MB, the smallest MongoDB takes by default, holds
        /// a transaction of 9,000 chunks and not one of 10,000; a cache of 1 GB one of 20,000 and not one of 22,000.
        /// </remarks>
        public const int DefaultSavingBufferLength = 5000;
        
        // Fields.
        private readonly ConcurrentDictionary<SwarmHash, Chunk> chunkSavingBuffer = new();
        private readonly SemaphoreSlim flushSemaphore = new(1, 1);
        
        private ExceptionDispatchInfo? writeFailure;
        
        // Dispose.
        public void Dispose() => flushSemaphore.Dispose();
        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
        
        // Methods.
        public async Task<bool> AddAsync(SwarmChunk chunk, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(chunk);
            
            // A failure propagates to the writer: a false would read as "already present" in the sdk contract.
            // Once a write failed, the store throws it again at once: the sdk pipeline observes a failed stage only
            // at the end of the stream, and every remaining chunk would otherwise retry the failed write.
            writeFailure?.Throw();

            var domainChunk = new Chunk(chunk.Hash, chunk.GetFullPayload(), chunk is SwarmSoc);

            onSavingChunk?.Invoke(domainChunk);

            if (savingBufferLength > 0)
            {
                chunkSavingBuffer.TryAdd(chunk.Hash, domainChunk);
                if (chunkSavingBuffer.Count >= savingBufferLength)
                    await FlushSaveAsync(savingBufferLength);
            }
            else
                await WriteAsync([domainChunk], cancellationToken);

            return true;
        }
        
        /// <summary>
        /// Write on the db every chunk in the saving buffer
        /// </summary>
        public Task FlushSaveAsync() => FlushSaveAsync(1);

        public override async Task<SwarmChunk> GetAsync(SwarmHash hash, CancellationToken cancellationToken = default)
        {
            // Try to find on buffer.
            if (chunkSavingBuffer.TryGetValue(hash, out var chunk))
                return ToSwarmChunk(hash, chunk.Payload, chunk.IsSoc);
            
            // Try to load from db.
            using(var _ = serializerModifierAccessor.EnableCacheSerializerModifier(true))
            using(var __ = new DbExecutionContextHandler(dbContext))
            {
                //try to find on repository
                var chunkModel = await dbContext.SwarmChunks.TryFindOneAsync(hash, cancellationToken);
                if (chunkModel is not null)
                    return ToSwarmChunk(hash, chunkModel.Payload, chunkModel.IsSoc);
                
                //fallback on the deprecated chunks of 0.4.0
                var legacyChunkModel = await dbContext.Chunks.TryFindOneAsync(c => c.Hash == hash, cancellationToken);
                if (legacyChunkModel is not null)
                    return ToSwarmChunk(hash, legacyChunkModel.Payload, legacyChunkModel.IsSoc);
            
                //fallback on old gridfs
                try
                {
                    var spanData = await dbContext.ChunksBucket.DownloadAsBytesByNameAsync(hash.ToString(), cancellationToken: cancellationToken);
                    return new SwarmCac(hash, spanData);
                }
                catch (GridFSFileNotFoundException)
                { }
            }
            
            // If it's not found, search on a healthy bee node.
            if (!readFromNodes)
                throw new KeyNotFoundException($"Chunk {hash} is not held by beehive");
            return await GetFromBeeNodeAsync(hash, cancellationToken);
        }

        public override async Task<IReadOnlyDictionary<SwarmHash, SwarmChunk?>> GetAsync(
            IEnumerable<SwarmHash> hashes,
            int? canReturnAfterFailed = null,
            int? canReturnAfterSucceeded = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(hashes);
            
            // Every distinct hash asked is answered: a chunk not found is null.
            var missingHashes = new HashSet<SwarmHash>();
            var results = new Dictionary<SwarmHash, SwarmChunk?>();
            
            // Try to find on buffer.
            foreach (var hash in hashes)
            {
                if (chunkSavingBuffer.TryGetValue(hash, out var chunk))
                    results.TryAdd(hash, ToSwarmChunk(hash, chunk.Payload, chunk.IsSoc));
                else
                    missingHashes.Add(hash);
            }
            if (missingHashes.Count == 0)
                return results;
            
            // Try to load from db.
            using(var _ = serializerModifierAccessor.EnableCacheSerializerModifier(true))
            using(var __ = new DbExecutionContextHandler(dbContext))
            {
                //try to find on repository
                var chunkModels = await dbContext.SwarmChunks.QueryElementsAsync(chunks =>
                    chunks.Where(c => missingHashes.Contains(c.Id))
                        .ToListAsync(cancellationToken));

                foreach (var chunkModel in chunkModels)
                {
                    results.TryAdd(chunkModel.Id, ToSwarmChunk(chunkModel.Id, chunkModel.Payload, chunkModel.IsSoc));
                    missingHashes.Remove(chunkModel.Id);
                }
                
                //fallback on the deprecated chunks of 0.4.0
                if (missingHashes.Count > 0)
                {
                    var legacyChunkModels = await dbContext.Chunks.QueryElementsAsync(chunks =>
                        chunks.Where(c => missingHashes.Contains(c.Hash))
                            .ToListAsync(cancellationToken));
                    foreach (var legacyChunkModel in legacyChunkModels)
                    {
                        results.TryAdd(legacyChunkModel.Hash,
                            ToSwarmChunk(legacyChunkModel.Hash, legacyChunkModel.Payload, legacyChunkModel.IsSoc));
                        missingHashes.Remove(legacyChunkModel.Hash);
                    }
                }
                
                //fallback on old gridfs
                foreach (var hash in missingHashes)
                {
                    try
                    {
                        var spanData = await dbContext.ChunksBucket.DownloadAsBytesByNameAsync(hash.ToString(),
                            cancellationToken: cancellationToken);
                        
                        results.TryAdd(hash, new SwarmCac(hash, spanData));
                        missingHashes.Remove(hash);
                    }
                    catch (GridFSFileNotFoundException) { }
                }
            }
            
            // If it's not found, search on healthy bee nodes.
            if (readFromNodes)
            {
                var fromBeeNodes = await GetFromBeeNodesAsync(missingHashes, cancellationToken);
                foreach (var (hash, chunk) in fromBeeNodes)
                    results.TryAdd(hash, chunk);
            }
            foreach (var hash in missingHashes)
                results.TryAdd(hash, null);
            
            return results;
        }

        /// <summary>
        /// The overlays of the nodes a chunk beehive doesn't hold is read from, for the Prox redundancy strategy:
        /// the source node, or the healthy nodes, a chunk read alone from the one nearest to it. None when the store
        /// doesn't read from the nodes, which fails the strategy
        /// </summary>
        /// <exception cref="BeeNodeUnavailableException">No healthy node can be asked: the strategy fails for it, and
        /// not as if the chunks were not found</exception>
        public Task<IReadOnlyCollection<SwarmOverlayAddress>> GetNodeOverlaysAsync(
            CancellationToken cancellationToken = default)
        {
            IReadOnlyCollection<SwarmOverlayAddress> overlays = !readFromNodes ? [] :
                sourceNode is not null ? sourceNode.Status.Addresses is { } addresses ? [addresses.Overlay] : [] :
                [.. GetHealthyNodes().Select(n => n.Status.Addresses!.Overlay)];
            return Task.FromResult(overlays);
        }

        public override async Task<bool> HasChunkAsync(
            SwarmHash hash,
            CancellationToken cancellationToken = default)
        {
            // Try to find on buffer.
            if (chunkSavingBuffer.ContainsKey(hash))
                return true;
            
            // Try to find on db.
            using(var _ = serializerModifierAccessor.EnableCacheSerializerModifier(true))
            using(var __ = new DbExecutionContextHandler(dbContext))
            {
                //try to find on repository
                var chunkModel = await dbContext.SwarmChunks.TryFindOneAsync(hash, cancellationToken);
                if (chunkModel is not null)
                    return true;
                
                //fallback on the deprecated chunks of 0.4.0
                var legacyChunkModel = await dbContext.Chunks.TryFindOneAsync(c => c.Hash == hash, cancellationToken);
                if (legacyChunkModel is not null)
                    return true;
            
                //fallback on old gridfs
                try
                {
                    await dbContext.ChunksBucket.DownloadAsBytesByNameAsync(hash.ToString(), cancellationToken: cancellationToken);
                    return true;
                }
                catch (GridFSFileNotFoundException)
                { }
            }
            
            // If it's not found, search on the source node, or on a healthy bee node.
            if (!readFromNodes)
                return false;
            var node = sourceNode ?? beeNodeLiveManager.SelectNearestHealthyNode(hash);
            return await node.ChunkStore.HasChunkAsync(hash, cancellationToken);
        }

        public async Task<bool> RemoveAsync(SwarmHash hash, CancellationToken cancellationToken = default)
        {
            using var dbExecContextHandler = new DbExecutionContextHandler(dbContext);

            // Try to remove from buffer.
            var found = chunkSavingBuffer.TryRemove(hash, out _);
            
            // Try to remove from repository.
            var chunk = await dbContext.SwarmChunks.TryFindOneAsync(hash, cancellationToken);
            if (chunk is not null)
            {
                found = true;
                await dbContext.SwarmChunks.DeleteAsync(chunk, cancellationToken);
            }
            
            // Try to remove from the deprecated chunks of 0.4.0.
            var legacyChunk = await dbContext.Chunks.TryFindOneAsync(c => c.Hash == hash, cancellationToken);
            if (legacyChunk is not null)
            {
                found = true;
                await dbContext.Chunks.DeleteAsync(legacyChunk, cancellationToken);
            }
            
            // Try to remove from old gridfs.
            try
            {
                await using var downStream = await dbContext.ChunksBucket.OpenDownloadStreamByNameAsync(
                    hash.ToString(),
                    cancellationToken: cancellationToken);
                found = true;
                var id = downStream.FileInfo.Id;
                await dbContext.ChunksBucket.DeleteAsync(id, cancellationToken);
            }
            catch { }

            return found;
        }
        
        // Helpers.
        /// <summary>
        /// Write the saving buffer on the db, a buffer length of chunks at a time, while it holds a number of them
        /// </summary>
        /// <param name="minBufferedChunks">The buffered chunks under which nothing is written</param>
        private async Task FlushSaveAsync(int minBufferedChunks)
        {
            /*
             * Use flush semaphore to avoid concurrent flushing requests.
             * This could happen if a burst of chunks is wrote faster than the buffer to flush chunks: every add
             * finding the buffer full invokes a flush, and waits here the one already operating.
             *
             * Wait and don't skip because exiting from a flush we need to be sure that all the already present chunks
             * have been written on db. The adds waiting a full buffer find it written, and leave the chunks added
             * meanwhile to the next full buffer, instead of writing them in as many small transactions.
             */
            await flushSemaphore.WaitAsync();

            try
            {
                // A store whose write failed doesn't write again.
                writeFailure?.Throw();

                while (chunkSavingBuffer.Count >= minBufferedChunks)
                {
                    var chunks = chunkSavingBuffer
                        .Take(savingBufferLength)
                        .Select(p => p.Value)
                        .ToArray();

                    // Write on db before to remove from buffer. This permits to have chunks available always.
                    // A failed write keeps them in the buffer.
                    await WriteAsync(chunks, CancellationToken.None);
                    foreach (var chunk in chunks)
                        chunkSavingBuffer.TryRemove(chunk.Id, out _);
                }
            }
            finally
            {
                flushSemaphore.Release();
            }
        }

        private static SwarmChunk ToSwarmChunk(SwarmHash hash, ReadOnlyMemory<byte> payload, bool isSoc) =>
            isSoc ?
                SwarmSoc.BuildFromBytes(hash, payload, new SwarmChunkBmt()) :
                new SwarmCac(hash, payload);

        private async Task<SwarmChunk> GetFromBeeNodeAsync(SwarmHash hash, CancellationToken cancellationToken)
        {
            // Get from the source node, or from the nearest healthy one.
            var node = sourceNode ?? beeNodeLiveManager.SelectNearestHealthyNode(hash);
            var chunk = await node.ChunkStore.GetAsync(hash, cancellationToken: cancellationToken);
            logger.ChunkReadFromNode(hash, node.Id);

            await SaveFetchedChunksAsync([chunk], cancellationToken);
            return chunk;
        }

        private async Task<IReadOnlyDictionary<SwarmHash, SwarmChunk>> GetFromBeeNodesAsync(
            HashSet<SwarmHash> hashes,
            CancellationToken cancellationToken)
        {
            /*
             * Algorithm:
             * Scope is try to balance requests to nodes as much as possible.
             * We need an efficient way to select healthy nodes for each hash, keeping distance between hashes and
             * selected nodes as minimal as possible. Nodes are not equally distributed, and because of this we can't
             * simply select the nearest node, this would create systematic unbalances on loads.
             * Instead, hashes are not equally distributed too, but any unbalance would be random and not systematic.
             *
             * With these considerations, we will retrieve the list of healthy nodes, order them by overlay addresses,
             * and will create equal address partitions to assign hashes to each node. The hash will be assigned to
             * a single partition, and each partition will be searched with its node.
             *
             * In this way load balancing is guaranteed with a high number of hashes, and nodes tend to receive nearest
             * hashes to search. Everything has linear complexity on the number of hashes, that is optimal.
             *
             * Partitioning is made reading first two bytes, and casting to uint16. The hash.ToBucketId() is a ready
             * and perfect implementation of this.
             *
             * Each hash is asked to its node only. A node looks for a chunk in its local store and then retrieves it
             * from the network, so its not found is final: another node of ours would repeat the same retrieval,
             * with its timeouts, for a chunk the network doesn't have.
             */

            if (hashes.Count == 0)
                return new Dictionary<SwarmHash, SwarmChunk>();

            // With a source node, everything is read from it.
            if (sourceNode is not null)
            {
                var foundOnSourceNode = await ReadFromNodeAsync(sourceNode, hashes, cancellationToken);
                await SaveFetchedChunksAsync(foundOnSourceNode.Values, cancellationToken);
                return foundOnSourceNode;
            }
            
            var healthyNodes = GetHealthyNodes()
                .OrderBy(n => n.Status.Addresses!.Overlay)
                .ToArray();

            // Each node is asked the partition of the hashes nearest to it.
            var hashesByNode = new Dictionary<BeeNodeLiveInstance, List<SwarmHash>>();
            foreach (var hash in hashes)
            {
                var hashBucketId = hash.ToBucketId();
                var nodeIndex = (int)((hashBucketId * (uint)healthyNodes.Length) >> 16);
                hashesByNode.TryAdd(healthyNodes[nodeIndex], []);
                hashesByNode[healthyNodes[nodeIndex]].Add(hash);
            }

            var reads = hashesByNode
                .Select(p => ReadFromNodeAsync(p.Key, p.Value, cancellationToken))
                .ToArray();
            await Task.WhenAll(reads); //a node failing its read fails the fetch: the failure propagates

            var found = new Dictionary<SwarmHash, SwarmChunk>();
            foreach (var read in reads)
                foreach (var (hash, chunk) in await read) //already completed
                    found[hash] = chunk;

            await SaveFetchedChunksAsync(found.Values, cancellationToken);
            return found;
        }

        /// <summary>
        /// The healthy nodes whose overlay address is known. None is a condition of the cluster, not an answer about
        /// the chunks to read: it fails as the selection of the node of a single chunk does
        /// </summary>
        private BeeNodeLiveInstance[] GetHealthyNodes()
        {
            var healthyNodes = beeNodeLiveManager.HealthyNodes
                .Where(n => n.Status.Addresses != null)
                .ToArray();
            if (healthyNodes.Length == 0)
                throw new BeeNodeUnavailableException("No node can read the chunk: every node is not alive, or its overlay address is not known yet");
            return healthyNodes;
        }

        /// <summary>
        /// Read a batch of chunks from a node: the chunks it serves. The ones it doesn't hold are logged at Debug
        /// and left out, a failure of the read propagates
        /// </summary>
        private async Task<IReadOnlyDictionary<SwarmHash, SwarmChunk>> ReadFromNodeAsync(
            BeeNodeLiveInstance node,
            IReadOnlyCollection<SwarmHash> hashes,
            CancellationToken cancellationToken)
        {
            var result = await node.ChunkStore.GetAsync(hashes, cancellationToken: cancellationToken);
            var found = result
                .Where(p => p.Value != null)
                .ToDictionary(p => p.Key, p => p.Value!);
            logger.ChunksReadFromNode(found.Count, hashes.Count, node.Id);
            if (found.Count < hashes.Count)
                logger.ChunksNotFoundOnNode(node.Id, hashes.Where(h => !found.ContainsKey(h)));
            return found;
        }

        /// <summary>
        /// Save in the local db the chunks read from the nodes, flushing them at once: a pinning reading through
        /// the store attaches its pin to the documents right after, so they must be on the db already
        /// </summary>
        private async Task SaveFetchedChunksAsync(IEnumerable<SwarmChunk> chunks, CancellationToken cancellationToken)
        {
            foreach (var chunk in chunks)
                await AddAsync(chunk, cancellationToken);
            await FlushSaveAsync();
        }

        /// <summary>
        /// Create chunks on the db in one transaction. A failure marks the store: no further write
        /// </summary>
        private async Task WriteAsync(Chunk[] chunks, CancellationToken cancellationToken)
        {
            // The chunks leave the db context once created, as nothing reads them from it: every creation ends with
            // a save of the db context, which compares each model created on it with its document.
            using var transientModels = dbContext.StartTransientModelsScope();

            try
            {
                await dbContext.SwarmChunks.CreateAsync(chunks, cancellationToken);
            }
            catch (Exception e)
            {
                writeFailure = ExceptionDispatchInfo.Capture(e);
                throw;
            }
        }
    }
}
