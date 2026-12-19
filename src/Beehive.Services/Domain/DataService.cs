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
using Etherna.Beehive.Persistence.Extensions;
using Etherna.Beehive.Services.Extensions;
using Etherna.Beehive.Services.Utilities;
using Etherna.MongoDB.Driver.Linq;
using Etherna.Scrinium.Core.Serialization.Modifiers;
using Etherna.SwarmSdk.Hashing.Postage;
using Etherna.SwarmSdk.Hashing.Signer;
using Etherna.SwarmSdk.Models;
using Etherna.SwarmSdk.Stores;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PostageStamp = Etherna.SwarmSdk.Models.PostageStamp;

namespace Etherna.Beehive.Services.Domain
{
    public sealed class DataService(
        IBeeNodeLiveManager beeNodeLiveManager,
        IBeehiveDbContext dbContext,
        ILogger<DataService> logger,
        IPinService pinService,
        IPostageBatchService postageBatchService,
        IPushChunksSignaler pushChunksSignaler,
        ISerializerModifierAccessor serializerModifierAccessor)
        : IDataService
    {
        // Consts.
        /// <summary>
        /// The push queue refs of an upload created in one transaction
        /// </summary>
        /// <remarks>
        /// The refs of an upload carry the same batch id: created in one transaction they pile up, uncommitted, at
        /// one point of the index of the claims, which opens with it. Past a number of them (about 32,500, measured
        /// with an index on the batch id alone) MongoDB rewrites their page at every insert, without being able to
        /// evict it, and aborts the transaction at its 60 seconds of life.
        /// </remarks>
        public const int PushRefsCreationBatchSize = 5000;

        // Methods.
        [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A pin failing to be deleted must not hide the failure of the upload")]
        public async Task<SwarmReference> UploadAsync(
            PostageBatchId batchId,
            EthAddress? batchOwner,
            bool useChunkCompaction,
            bool pinContent,
            Func<IChunkStore, IPostageStamper, CancellationToken, Task<SwarmReference>> chunkingFuncAsync,
            IDictionary<SwarmHash, PostageStamp>? presignedPostageStamps = null)
        {
            ArgumentNullException.ThrowIfNull(chunkingFuncAsync);
            
            // Acquire lock on postage batch.
            await using var batchLockLease = await postageBatchService.AcquireLockAsync(batchId, useChunkCompaction);
            
            // Verify postage batch, load status and build postage stamper.
            var postageBatchCache = await dbContext.PostageBatchesCache.TryFindOneAsync(b => b.BatchId == batchId);
            if (postageBatchCache is null) //a batch beehive doesn't know is not found, as one its owner node reports gone
                throw new PostageBatchNotFoundException($"Batch {batchId} is not known to beehive");
            await postageBatchService.VerifyPostageBatchUsableAsync(postageBatchCache); //on its owner node, before storing anything
            var postageStampsCache = await dbContext.PostageStamps.QueryElementsAsync(
                elements => elements.Where(s => s.BatchId == batchId)
                    .ToListAsync());

            using var postageBuckets = new PostageBuckets(postageBatchCache.Buckets.ToArray());
            var stampStore = new MemoryStampStore(
                postageStampsCache.Select(stamp =>
                    new StampStoreItem(
                        batchId,
                        stamp.ChunkHash,
                        new PostageBucketIndex(
                            stamp.BucketId,
                            stamp.BucketCounter))));
            var postageStamper = new PostageStamper(
                new FakeSigner(),
                new PostageStampIssuer(
                    new PostageBatch(
                        id: postageBatchCache.BatchId,
                        amount: 0,
                        blockNumber: 0,
                        depth: postageBatchCache.Depth,
                        exists: true,
                        isImmutable: postageBatchCache.IsImmutable,
                        isUsable: true,
                        label: null,
                        ttl: TimeSpan.FromDays(3650),
                        utilization: 0),
                    batchOwner,
                    postageBuckets),
                stampStore,
                presignedPostageStamps);

            // Create pin if required.
            ChunkPin? pin = null;
            if (pinContent)
            {
                pin = new ChunkPin(null); //set root hash later
                await dbContext.ChunkPins.CreateAsync(pin);
            }

            // Upload, and give the pin its reference. Until the pin has one, a failure of the upload deletes it:
            // nothing else would give it a reference, and it would keep the chunks the upload wrote already. A failed
            // delete is logged beside the failure of the upload, which stands.
            ConcurrentBag<PushingChunkRef> chunkRefs = [];
            SwarmReference rootReference;
            ChunkPin? referencePin = null;
            try
            {
                // Upload. The chunks it creates leave the db context once the chunking ends: every creation ends with
                // a save of the db context, which compares each model created on it with its document.
                using (dbContext.StartTransientModelsScope())
                await using (
                    var dbChunkStore = new BeehiveChunkStore(
                        beeNodeLiveManager,
                        dbContext,
                        logger,
                        serializerModifierAccessor,
                        onSavingChunk: c =>
                        {
                            if (pin != null)
                                c.AddPin(pin);
                            chunkRefs.Add(new(c.Id, batchId, c.IsSoc));
                        }))
                {
                    //create and store chunks: the chunking stops at its next chunk once the lease is lost
                    try
                    {
                        rootReference = await chunkingFuncAsync(dbChunkStore, postageStamper, batchLockLease.LeaseLostToken);
                    }
                    catch (OperationCanceledException) when (batchLockLease.LeaseLostToken.IsCancellationRequested)
                    {
                        throw new ResourceLockException($"Lock on batch Id '{batchId}' lost during the upload");
                    }

                    //write the chunks left in the buffer: only a chunking that succeeded does. The chunks buffered by
                    //a failed one are dropped with the store, nothing would record them on the batch nor push them
                    await dbChunkStore.FlushSaveAsync();
                }

                // A lease lost during the upload leaves the batch to whoever holds it now: nothing is recorded on it.
                if (batchLockLease.LeaseLostToken.IsCancellationRequested)
                    throw new ResourceLockException($"Lock on batch Id '{batchId}' lost during the upload");

                // Add new stamped chunks to postage batch cache.
                await postageBatchService.StoreStampedChunksAsync(
                    postageBatchCache,
                    postageStampsCache.Select(s => s.ChunkHash).ToHashSet(),
                    postageStamper);

                // Confirm chunk's push, in bounded batches, each signaled to the push service as soon as it is queued.
                // A failure leaves the batches before it in the queue: their chunks, stored and stamped, are pushed.
                foreach (var refs in chunkRefs.Chunk(PushRefsCreationBatchSize))
                {
                    using (dbContext.StartTransientModelsScope()) //the refs of a batch leave the db context with it
                        await dbContext.ChunkPushQueue.CreateAsync(refs);
                    pushChunksSignaler.Signal();
                }

                // Give the pin its reference, if required. A reference has one pin: when it has one already, that one
                // is kept, as bee keeps its pin collection.
                if (pin != null)
                {
                    referencePin = await dbContext.ChunkPins.TryFindOneAsync(p => p.Reference == rootReference);
                    if (referencePin is null)
                    {
                        pin.UploadSucceeded(rootReference, chunkRefs.Count);
                        try
                        {
                            await dbContext.SaveChangesAsync();
                            referencePin = pin;
                        }
                        catch (Exception e) when (e.IsDuplicateKeyFailure())
                        {
                            //a pin of the reference created meanwhile, unless an unpin deleted it since
                            referencePin = await dbContext.ChunkPins.TryFindOneAsync(p =>
                                p.Reference == rootReference && p.Id != pin.Id);
                        }
                    }
                }
            }
            catch (Exception) when (pin is not null)
            {
                try
                {
                    await dbContext.ChunkPins.DeleteAsync(pin); //its chunks lose it in background
                }
                catch (Exception deleteFailure)
                {
                    logger.UploadPinNotDeleted(pin.Id, deleteFailure);
                }
                throw;
            }

            // The pin of the upload is deleted when the reference kept another one, the chunks losing it in background
            // by the delete policy of their pins. A pin kept not succeeded is pinned again in background, finding every
            // chunk of its content on the db.
            if (pin != null && referencePin?.Id != pin.Id)
            {
                await dbContext.ChunkPins.DeleteAsync(pin); //with the change the db refused, if any
                if (referencePin is not null)
                {
                    var pinningEnqueued = referencePin.State != ChunkPinState.Succeeded &&
                                          await pinService.TryEnqueuePinChunksAsync(referencePin.Id);
                    logger.UploadKeptPinOfReference(rootReference, referencePin.Id, referencePin.State, pinningEnqueued);
                }
            }

            logger.UploadCompleted(rootReference, batchId, chunkRefs.Count, pin != null);

            return rootReference;
        }
    }
}