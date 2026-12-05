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
        IPostageBatchService postageBatchService,
        ISerializerModifierAccessor serializerModifierAccessor)
        : IDataService
    {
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

            // Upload.
            ConcurrentBag<PushingChunkRef> chunkRefs = [];
            SwarmReference rootReference;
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
                        chunkRefs.Add(new(c.Id, batchId));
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

            // Confirm chunk's push.
            await dbContext.ChunkPushQueue.CreateAsync(chunkRefs);

            // Update pin, if required.
            if (pin != null)
            {
                pin.UploadSucceeded(rootReference, chunkRefs.Count);
                await dbContext.SaveChangesAsync();
            }

            logger.UploadCompleted(rootReference, batchId, chunkRefs.Count, pin != null);

            return rootReference;
        }
    }
}