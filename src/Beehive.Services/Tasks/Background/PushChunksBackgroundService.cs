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

using Etherna.Beehive.Domain.Models;
using Etherna.Beehive.Persistence;
using Etherna.Beehive.Services.Domain;
using Etherna.Beehive.Services.Extensions;
using Etherna.Beehive.Services.Metrics;
using Etherna.Beehive.Services.Options;
using Etherna.Beehive.Services.Utilities;
using Etherna.Beehive.Services.Utilities.Models;
using Etherna.MongoDB.Driver;
using Etherna.MongoDB.Driver.Linq;
using Etherna.Scrinium.Core.Serialization.Modifiers;
using Etherna.Scrinium.Core.Utility;
using Etherna.SwarmSdk.Exceptions;
using Etherna.SwarmSdk.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Etherna.Beehive.Services.Tasks.Background
{
    [SuppressMessage("Design", "CA1031:Do not catch general exception types")]
    public class PushChunksBackgroundService(
        IBeeNodeLiveManager beeNodeLiveManager,
        ILogger<PushChunksBackgroundService> logger,
        IOptions<PushChunksOptions> options,
        IPushChunksSignaler pushChunksSignaler,
        ISerializerModifierAccessor serializerModifierAccessor,
        IServiceScopeFactory serviceScopeFactory)
        : BackgroundService
    {
        // Consts.
        /// <summary>
        /// The chunk refs of a claim, for each chunk pushed at the same time: a claim feeds ten rounds of pushes,
        /// so the pushes that end it, fewer and fewer at the same time, weigh little on the whole
        /// </summary>
        internal const int ClaimedChunksPerParallelPush = 10;
        private const int MaxFailedAttempts = 100;
        
        // Fields.
        private readonly Dictionary<PostageBatchId, DateTime> deferredBatches = []; //with the time each can be tried again
        private PostageBatchId? lastTurnBatchId; //the round goes on with the batches after it
        private readonly int parallelism = options.Value.Parallelism >= 1 ?
            options.Value.Parallelism :
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.Value.Parallelism,
                $"{PushChunksOptions.ConfigPosition}:{nameof(PushChunksOptions.Parallelism)} must be at least 1");
        private readonly TimeSpan retryChunkAfter = TimeSpan.FromSeconds(60);

        // Properties.
        /// <summary>
        /// How long the pushes wait for a signal of chunks queued before they look at the queue again, and the time
        /// between two rounds of the requeue
        /// </summary>
        internal TimeSpan ProcessInterval { get; init; } = TimeSpan.FromSeconds(5);

        /// <summary>
        /// How long a postage batch whose owner node can't take its chunks waits before it is tried again
        /// </summary>
        internal TimeSpan RetryBatchAfter { get; init; } = TimeSpan.FromSeconds(60);

        // Internal methods.
        /// <summary>
        /// Give back to the queue the chunks pushed to the nodes now isolated: such a node took them with no peer to
        /// push them to. A pushed chunk ref is kept for a minute, so the chunks pushed before the heartbeat found the
        /// node isolated are among them
        /// </summary>
        internal async Task RequeueChunksPushedToIsolatedNodesAsync(
            CancellationToken cancellationToken)
        {
            // Nothing to ask the db while every node is in the network.
            if (!beeNodeLiveManager.AllNodes.Any(n => n.Status.IsIsolated))
                return;

            // Initialize scope.
            using var scope = serviceScopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<IBeehiveDbContext>();
            var postageBatchService = scope.ServiceProvider.GetRequiredService<IPostageBatchService>();

            // Open the ambient context scrinium requires outside a request: the db operations of this round.
            using var dbExecutionContext = new DbExecutionContextHandler(dbContext);

            // The pushed chunk refs of a batch whose owner node is isolated go back to the queue as they were before
            // their push, free to be claimed once the node is back in the network. Done at every round while a node
            // is isolated: a push that raced the isolation is caught by the next one.
            var pushedBatchIds = await dbContext.ChunkPushQueue.QueryElementsAsync(chunkRefs =>
                chunkRefs.Where(r => r.PushedDateTime != null)
                    .Select(r => r.BatchId)
                    .Distinct()
                    .ToListAsync(cancellationToken: cancellationToken));
            foreach (var batchId in pushedBatchIds)
            {
                var ownerNode = await postageBatchService.TryGetPostageBatchOwnerNodeAsync(batchId);
                if (ownerNode?.Status.IsIsolated != true)
                    continue;

                var result = await dbContext.ChunkPushQueue.UpdateManyAsync(
                    r => r.BatchId == batchId && r.PushedDateTime != null,
                    Builders<PushingChunkRef>.Update
                        .Set(r => r.HandledDateTime, null)
                        .Set(r => r.PushedDateTime, null),
                    cancellationToken: cancellationToken);
                if (result.ModifiedCount > 0)
                    logger.PostageBatchPushesRequeuedOnNodeIsolated(result.ModifiedCount, batchId, ownerNode.Id);
            }
        }

        /// <summary>
        /// Push to its owner node a claim of the queued chunks of the postage batch in turn
        /// </summary>
        /// <returns>False when no chunk waits to be pushed</returns>
        internal async Task<bool> TryProcessWorkAsync(
            CancellationToken cancellationToken)
        {
            // Initialize scope.
            using var scope = serviceScopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<IBeehiveDbContext>();
            await using var chunkStore = new BeehiveChunkStore(beeNodeLiveManager, dbContext, logger, serializerModifierAccessor);
            var postageBatchService = scope.ServiceProvider.GetRequiredService<IPostageBatchService>();

            // Open the ambient context scrinium requires outside a request: the db operations of this cycle.
            using var dbExecutionContext = new DbExecutionContextHandler(dbContext);

            // Search the postage batch in turn, and lock it. The batches with chunks to push take turns, a claim
            // each, in the order of their ids, which the index of the claims keeps, so the search reads the batches
            // and not their refs: the first batch after the one of the last turn, and once past the last batch the
            // round starts again from the first one. A batch queued meanwhile has its turn when the round reaches
            // its id. The search only reads: a chunk ref is claimed under the lock of its batch, so the refs of a
            // batch another instance is pushing stay as they are, and the round goes on past it.
            var now = DateTime.UtcNow;
            foreach (var deferredBatchId in deferredBatches.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
                deferredBatches.Remove(deferredBatchId);
            List<PostageBatchId> skipBatchIds = [.. deferredBatches.Keys];
            var roundCursor = lastTurnBatchId;
            PostageBatchId batchId = default;
            IResourceLockLease? lockLease = null;
            while (lockLease == null)
            {
                var retryBefore = DateTime.UtcNow - retryChunkAfter;
                var nextBatchIds = await dbContext.ChunkPushQueue.QueryElementsAsync(chunkRefs =>
                    (roundCursor is { } cursor ? chunkRefs.Where(r => r.BatchId.CompareTo(cursor) > 0) : chunkRefs)
                        .Where(r =>
                            !skipBatchIds.Contains(r.BatchId) &&
                            r.PushedDateTime == null &&
                            (r.HandledDateTime == null || r.HandledDateTime <= retryBefore) &&
                            r.FailedAttempts < MaxFailedAttempts)
                        .OrderBy(r => r.BatchId)
                        .Select(r => r.BatchId)
                        .Take(1)
                        .ToListAsync(cancellationToken: cancellationToken));
                if (nextBatchIds.Count == 0)
                {
                    // No batch after the one of the last turn has chunks to push, or the ones that have are held by
                    // another instance: the round starts again from the first batch, rather than leaving this
                    // instance idle while chunks wait.
                    if (roundCursor is not null)
                    {
                        roundCursor = null;
                        continue;
                    }

                    logger.NoChunksToPush();
                    return false;
                }

                // Try to lock on postage batch to push chunks.
                batchId = nextBatchIds[0];
                lockLease = await postageBatchService.TryAcquireChunkPushLockAsync(batchId);
                if (lockLease is null)
                    skipBatchIds.Add(batchId);
            }
            lastTurnBatchId = batchId;

            await using (lockLease)
            {
                // Identify the node owner of the postage batch. Without a node able to take them the chunk refs stay
                // in queue with their attempts, and the batch is tried again later: a node can be away for long.
                var ownerNode = await postageBatchService.TryGetPostageBatchOwnerNodeAsync(batchId);
                if (ownerNode is null)
                {
                    logger.PostageBatchOwnerNodeNotFound(batchId);
                    deferredBatches[batchId] = DateTime.UtcNow + RetryBatchAfter;
                    return true;
                }
                if (ownerNode.Status.NotAliveReason is not null)
                {
                    logger.PostageBatchPushesDeferredOnNodeNotAlive(batchId, ownerNode.Id);
                    deferredBatches[batchId] = DateTime.UtcNow + RetryBatchAfter;
                    return true;
                }

                // Push a claim of the chunks of the batch: the next one waits for its next turn.
                await PushNextChunksAsync(batchId, chunkStore, dbContext, ownerNode, cancellationToken);

                return true;
            }
        }

        // Protected methods.
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            logger.PushChunksBackgroundServiceStarted();

            // The pushes and the requeues run side by side: a push can hold its cycle for minutes, while the chunks
            // pushed to a node found isolated have the minute their refs are kept to go back to the queue.
            await Task.WhenAll(
                RunPushCyclesAsync(stoppingToken),
                RunRequeueRoundsAsync(stoppingToken));

            logger.PushChunksBackgroundServiceStopped();
        }

        // Helpers.
        private async Task RunPushCyclesAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    while (await TryProcessWorkAsync(stoppingToken)) { }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    logger.UnhandledExceptionPushingChunksToNode(ex);
                }

                // Wait for the chunks an upload of this instance queues, or for the next poll of the queue, which
                // finds what nothing signals: the chunks queued by another instance, and the ones a cycle left.
                if (!stoppingToken.IsCancellationRequested)
                    await pushChunksSignaler.WaitAsync(ProcessInterval, stoppingToken);
            }
        }

        private async Task RunRequeueRoundsAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await RequeueChunksPushedToIsolatedNodesAsync(stoppingToken);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    logger.UnhandledExceptionRequeuingPushedChunks(ex);
                }

                if (!stoppingToken.IsCancellationRequested)
                    await Task.Delay(ProcessInterval, stoppingToken);
            }
        }

        /// <summary>
        /// Claim the next queued chunks of a postage batch and push them to its owner node, a bounded number of them
        /// at the same time. The db is asked for the claim as a whole: its chunk refs, its chunks, its outcome
        /// </summary>
        private async Task PushNextChunksAsync(
            PostageBatchId batchId,
            BeehiveChunkStore chunkStore,
            IBeehiveDbContext dbContext,
            BeeNodeLiveInstance ownerNode,
            CancellationToken cancellationToken)
        {
            // An isolated node would take the chunks, and keep them in its own store with no peer to push them to.
            if (ownerNode.Status.IsIsolated)
            {
                logger.PostageBatchPushesDeferredOnNodeIsolated(batchId, ownerNode.Id);
                deferredBatches[batchId] = DateTime.UtcNow + RetryBatchAfter;
                return;
            }

            // The chunk refs and the chunks read for a claim leave the db context with it.
            using var transientModels = dbContext.StartTransientModelsScope();

            // Claim the next chunk refs of the batch: its single owner chunks first, so a feed update doesn't wait
            // behind the content queued before it, then the oldest. An update can't be limited to a number of
            // documents, nor tells which ones it took: the refs to claim are searched, claimed with the time of the
            // claim, and read back by it, in the same order, the order of their pushes. A ref another pusher of the
            // batch claimed meanwhile is not among them.
            var claimTime = DateTime.UtcNow;
            var retryBefore = claimTime - retryChunkAfter;
            var claimableRefIds = await dbContext.ChunkPushQueue.QueryElementsAsync(chunkRefs =>
                chunkRefs.Where(r =>
                        r.BatchId == batchId &&
                        r.PushedDateTime == null &&
                        (r.HandledDateTime == null || r.HandledDateTime <= retryBefore) &&
                        r.FailedAttempts < MaxFailedAttempts)
                    .OrderByDescending(r => r.IsSoc)
                    .ThenBy(r => r.CreationDateTime)
                    .Take(parallelism * ClaimedChunksPerParallelPush)
                    .Select(r => r.Id)
                    .ToListAsync(cancellationToken));
            if (claimableRefIds.Count == 0)
                return;
            await dbContext.ChunkPushQueue.UpdateManyAsync(
                r => claimableRefIds.Contains(r.Id) &&
                     r.PushedDateTime == null &&
                     (r.HandledDateTime == null || r.HandledDateTime <= retryBefore),
                Builders<PushingChunkRef>.Update.Set(r => r.HandledDateTime, claimTime),
                cancellationToken: cancellationToken);
            var claimedRefs = await dbContext.ChunkPushQueue.QueryElementsAsync(chunkRefs =>
                chunkRefs.Where(r => claimableRefIds.Contains(r.Id) && r.HandledDateTime == claimTime)
                    .OrderByDescending(r => r.IsSoc)
                    .ThenBy(r => r.CreationDateTime)
                    .ToListAsync(cancellationToken));

            ConcurrentBag<string> failedRefIds = []; //of the chunks that failed on their own
            string[] freedRefIds; //of the chunks neither pushed nor failed on their own
            ConcurrentBag<string> pushedRefIds = [];
            var isBatchNotFound = false;
            var isBatchStopped = 0; //set by the first push finding that the batch can't go on
            try
            {
                // Read the chunks of the claim with one query. Its failure can be of one chunk alone (a document
                // that is not the chunk it says, a node failing to serve a chunk beehive doesn't hold): then each
                // chunk is read alone, so the failure stays with its chunk.
                Dictionary<SwarmHash, SwarmChunk> chunks = [];
                Dictionary<SwarmHash, Exception> readFailures = [];
                try
                {
                    foreach (var (hash, chunk) in await chunkStore.GetAsync(
                                 claimedRefs.Select(r => r.Hash),
                                 cancellationToken: cancellationToken))
                    {
                        if (chunk is not null)
                            chunks[hash] = chunk;
                        else
                            readFailures[hash] = new KeyNotFoundException($"Chunk {hash} not found");
                    }
                }
                catch (Exception e) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.PostageBatchPushesReadOneByOne(batchId, e);

                    foreach (var hash in claimedRefs.Select(r => r.Hash).Distinct())
                    {
                        try
                        {
                            chunks[hash] = await chunkStore.GetAsync(hash, cancellationToken);
                        }
                        catch (Exception readException) when (!cancellationToken.IsCancellationRequested)
                        {
                            readFailures[hash] = readException;
                        }
                    }
                }
                foreach (var chunkRef in claimedRefs.Where(r => readFailures.ContainsKey(r.Hash)))
                {
                    logger.FailedToPushChunk(chunkRef.Hash, readFailures[chunkRef.Hash]);
                    BeehiveMetrics.RecordChunkPush(ownerNode.Id, ChunkPushResults.FailedOther);
                    failedRefIds.Add(chunkRef.Id);
                }

                // Push the chunks to the node. The pushes read no model and ask nothing to the db, which serves one
                // operation at a time: each only reports its outcome.
                var pushes = claimedRefs
                    .Where(r => chunks.ContainsKey(r.Hash))
                    .Select(r => (RefId: r.Id, Chunk: chunks[r.Hash]))
                    .ToArray();
                await Parallel.ForEachAsync(
                    pushes,
                    new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = parallelism },
                    async (push, pushCancellationToken) =>
                    {
                        // Once the batch can't go on, the chunks not pushed yet are left to a later cycle. The node
                        // is asked before every chunk whether it is isolated: it can turn so while its batch is pushed.
                        if (Volatile.Read(ref isBatchStopped) != 0)
                            return;
                        if (ownerNode.Status.IsIsolated)
                        {
                            if (Interlocked.Exchange(ref isBatchStopped, 1) == 0)
                                logger.PostageBatchPushesDeferredOnNodeIsolated(batchId, ownerNode.Id);
                            return;
                        }

                        try
                        {
                            if (push.Chunk is SwarmCac cac)
                            {
                                await ownerNode.Client.UploadChunkAsync(
                                    cac,
                                    batchId,
                                    cancellationToken: pushCancellationToken);

                                logger.SucceededToPushCac(cac.Hash);
                            }
                            else
                            {
                                await ownerNode.Client.UploadSocAsync(
                                    (SwarmSoc)push.Chunk,
                                    batchId,
                                    cancellationToken: pushCancellationToken);

                                logger.SucceededToPushSoc(push.Chunk.Hash);
                            }

                            BeehiveMetrics.RecordChunkPush(ownerNode.Id, ChunkPushResults.Pushed);
                            pushedRefIds.Add(push.RefId);
                        }
                        catch (SwarmSdkApiException e) when (e.StatusCode == 404)
                        {
                            // The node's answer: the batch is gone.
                            BeehiveMetrics.RecordChunkPush(ownerNode.Id, ChunkPushResults.Failed404);
                            if (Interlocked.Exchange(ref isBatchStopped, 1) == 0)
                            {
                                isBatchNotFound = true;
                                logger.PostageBatchNotFound(batchId);
                                logger.FailedToPushChunk(push.Chunk.Hash, e);
                            }
                        }
                        catch (SwarmSdkApiException e) when (e.StatusCode < 500)
                        {
                            // The node refused this chunk: its failure alone, the batch goes on with the others.
                            logger.FailedToPushChunk(push.Chunk.Hash, e);
                            BeehiveMetrics.RecordChunkPush(ownerNode.Id, ChunkPushResults.FailedOther);
                            failedRefIds.Add(push.RefId);
                        }
                        catch (Exception e) when (!pushCancellationToken.IsCancellationRequested)
                        {
                            // The node didn't answer, or failed on its own: nothing says the chunk is at fault. Its ref
                            // keeps its attempts, and the batch is tried again later. The pushes failing at the same
                            // time tell the same failure of the node, logged once.
                            BeehiveMetrics.RecordChunkPush(ownerNode.Id, ChunkPushResults.FailedNode);
                            if (Interlocked.Exchange(ref isBatchStopped, 1) == 0)
                                logger.PostageBatchPushesDeferredOnNodeFailure(batchId, ownerNode.Id, push.Chunk.Hash, e);
                        }
                    });
            }
            finally
            {
                // Write the outcome of the claim, whatever ended it, a cancellation too: what the node took is
                // recorded, and a cycle leaves no chunk ref claimed behind it.
                // A pushed chunk ref leaves the queue. It is kept for a minute, then deleted by the db: until then
                // it goes back to the queue if the node turns out isolated.
                var pushedIds = pushedRefIds.ToArray();
                if (pushedIds.Length > 0)
                    await dbContext.ChunkPushQueue.UpdateManyAsync(
                        r => pushedIds.Contains(r.Id),
                        Builders<PushingChunkRef>.Update.Set(r => r.PushedDateTime, DateTime.UtcNow),
                        cancellationToken: CancellationToken.None);

                // A chunk that failed on its own is charged, and tried again a minute after its claim.
                var failedIds = failedRefIds.ToArray();
                if (failedIds.Length > 0)
                {
                    var abandonedRefs = claimedRefs
                        .Where(r => failedIds.Contains(r.Id) && r.FailedAttempts + 1 >= MaxFailedAttempts)
                        .Select(r => (r.Hash, FailedAttempts: r.FailedAttempts + 1))
                        .ToArray();
                    await dbContext.ChunkPushQueue.UpdateManyAsync(
                        r => failedIds.Contains(r.Id),
                        Builders<PushingChunkRef>.Update.Inc(r => r.FailedAttempts, 1),
                        cancellationToken: CancellationToken.None);

                    foreach (var (hash, failedAttempts) in abandonedRefs)
                        logger.ChunkPushAbandoned(hash, batchId, failedAttempts);
                    if (abandonedRefs.Length > 0)
                        BeehiveMetrics.RecordAbandonedChunkPushes(ownerNode.Id, abandonedRefs.Length);
                }

                // Any other chunk ref goes back to the queue as it was, unclaimed: the batch stopped before its push,
                // or on it, for a reason that is not of its chunk.
                freedRefIds = [.. claimedRefs.Select(r => r.Id).Except(pushedIds).Except(failedIds)];
                if (freedRefIds.Length > 0)
                    await dbContext.ChunkPushQueue.UpdateManyAsync(
                        r => freedRefIds.Contains(r.Id),
                        Builders<PushingChunkRef>.Update.Set(r => r.HandledDateTime, null),
                        cancellationToken: CancellationToken.None);
            }

            // The batch keeps its turns when every chunk of this claim was pushed, or failed on its own. A claim that
            // freed chunk refs defers its batch, which waits before it is tried again: whatever freed them, this
            // instance doesn't claim them again at its next turn.
            if (freedRefIds.Length == 0)
                return;

            if (isBatchNotFound)
            {
                // Abandon the queued chunks of the batch, no retry can push them anymore: exhausting their attempts
                // at once leaves the chunk refs in the final state of any failed push.
                var abandoned = await dbContext.ChunkPushQueue.UpdateManyAsync(
                    r => r.BatchId == batchId && r.PushedDateTime == null && r.FailedAttempts < MaxFailedAttempts,
                    Builders<PushingChunkRef>.Update.Set(r => r.FailedAttempts, MaxFailedAttempts),
                    cancellationToken: cancellationToken);

                logger.AbandonedPostageBatchChunks(batchId, abandoned.ModifiedCount);
                if (abandoned.ModifiedCount > 0)
                    BeehiveMetrics.RecordAbandonedChunkPushes(ownerNode.Id, abandoned.ModifiedCount);
            }
            else
                deferredBatches[batchId] = DateTime.UtcNow + RetryBatchAfter;
        }
    }
}
