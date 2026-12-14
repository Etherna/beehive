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
using Etherna.Beehive.Services.Helpers;
using Etherna.Beehive.Services.Options;
using Etherna.Beehive.Services.Utilities;
using Etherna.Beehive.Services.Utilities.Models;
using Etherna.MongoDB.Driver;
using Etherna.Scrinium.Core;
using Etherna.Scrinium.Core.Repositories;
using Etherna.Scrinium.Core.Serialization.Modifiers;
using Etherna.Scrinium.Core.Utility;
using Etherna.SwarmSdk.Exceptions;
using Etherna.SwarmSdk.Hashing;
using Etherna.SwarmSdk.Hashing.Signer;
using Etherna.SwarmSdk.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using PostageStamp = Etherna.SwarmSdk.Models.PostageStamp;

namespace Etherna.Beehive.Services.Tasks.Background
{
    public sealed class PushChunksBackgroundServiceTest : IDisposable
    {
        // Consts.
        private static readonly PostageBatchId BatchA = "aa00000000000000000000000000000000000000000000000000000000000001";
        private static readonly PostageBatchId BatchB = "bb00000000000000000000000000000000000000000000000000000000000002";
        private static readonly PostageBatchId BatchC = "cc00000000000000000000000000000000000000000000000000000000000003";
        private const int ClaimSize = PushChunksBackgroundService.ClaimedChunksPerParallelPush; //at one push at a time
        private static readonly DateTime FirstQueuedTime = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private const string PrivateKeyHex = "0x4f3edf983ac636a65a842ce7c78d9aa706d3b113bce9c46f30d7d21715b23b1d";

        // Fields.
        private readonly Mock<IBeeNodeLiveManager> beeNodeLiveManagerMock = new();
        private readonly InMemoryBeehiveDb db = new();
        private readonly HashSet<PostageBatchId> lockedBatches = []; //held by another instance
        private readonly CapturingLogger<PushChunksBackgroundService> logger = new();
        private readonly FakeBeeNode nodeA = new("nodeA", "aa00000000000000000000000000000000000000000000000000000000000000");
        private readonly FakeBeeNode nodeB = new("nodeB", "bb00000000000000000000000000000000000000000000000000000000000000");
        private Action? onPush; //run by a node as a push reaches it
        private Func<Task>? onPushAsync; //awaited by a node before it answers a push
        private Action? onQueueUpdate; //run before the queue applies an update
        private readonly Dictionary<PostageBatchId, BeeNodeLiveInstance> ownerNodes = [];
        private readonly PushChunksSignaler pushChunksSignaler = new();
        private readonly List<SwarmHash> pushedHashes = [];
        private readonly Dictionary<string, Exception> pushFailures = []; //by node id, thrown for every chunk
        private readonly Dictionary<SwarmHash, Exception> pushFailuresByChunk = [];
        private readonly List<PushingChunkRef> queue = [];
        private readonly Mock<IRepository<PushingChunkRef, string>> queueMock = new();
        private readonly Mock<IServiceScopeFactory> scopeFactoryMock = new();
        private readonly PushChunksBackgroundService service;

        // Constructor.
        public PushChunksBackgroundServiceTest()
        {
            // The queue: the searches run over the list, and an update changes the chunk refs its filter matches as
            // the db would.
            queueMock.Setup(r => r.QueryElementsAsync(
                    It.IsAny<Func<IQueryable<PushingChunkRef>, Task<List<PostageBatchId>>>>(),
                    null))
                .Returns((Func<IQueryable<PushingChunkRef>, Task<List<PostageBatchId>>> query, AggregateOptions? _) =>
                    query(InMemoryQueryable.Of(queue)));
            queueMock.Setup(r => r.QueryElementsAsync(
                    It.IsAny<Func<IQueryable<PushingChunkRef>, Task<List<PushingChunkRef>>>>(),
                    null))
                .Returns((Func<IQueryable<PushingChunkRef>, Task<List<PushingChunkRef>>> query, AggregateOptions? _) =>
                    query(InMemoryQueryable.Of(queue)));
            queueMock.Setup(r => r.QueryElementsAsync(
                    It.IsAny<Func<IQueryable<PushingChunkRef>, Task<List<string>>>>(),
                    null))
                .Returns((Func<IQueryable<PushingChunkRef>, Task<List<string>>> query, AggregateOptions? _) =>
                    query(InMemoryQueryable.Of(queue)));
            queueMock.Setup(r => r.UpdateManyAsync(
                    It.IsAny<Expression<Func<PushingChunkRef, bool>>>(),
                    It.IsAny<UpdateDefinition<PushingChunkRef>>(),
                    It.IsAny<UpdateOptions?>(),
                    It.IsAny<CancellationToken>()))
                .Returns((
                    Expression<Func<PushingChunkRef, bool>> filter,
                    UpdateDefinition<PushingChunkRef> update,
                    UpdateOptions? _,
                    CancellationToken cancellationToken) =>
                {
                    cancellationToken.ThrowIfCancellationRequested(); //as the driver, whose operation is cancelled
                    onQueueUpdate?.Invoke();
                    var matched = queue.Where(filter.Compile()).ToArray();
                    InMemoryUpdate.Apply(update, matched);
                    return Task.FromResult<UpdateResult>(new UpdateResult.Acknowledged(matched.Length, matched.Length, null));
                });
            db.DbContextMock.Setup(c => c.ChunkPushQueue).Returns(queueMock.Object);

            // The nodes: each takes a chunk, or throws the failure a test gave it. More than one push can reach a node
            // at the same time.
            foreach (var node in new[] { nodeA, nodeB })
            {
                node.ClientMock.Setup(c => c.UploadChunkAsync(
                        It.IsAny<SwarmCac>(),
                        It.IsAny<PostageBatchId?>(),
                        It.IsAny<TagId?>(),
                        It.IsAny<PostageStamp?>(),
                        It.IsAny<CancellationToken>()))
                    .Returns(async (SwarmCac chunk, PostageBatchId? _, TagId? _, PostageStamp? _, CancellationToken _) =>
                    {
                        onPush?.Invoke();
                        if (onPushAsync is not null)
                            await onPushAsync();
                        if (pushFailures.TryGetValue(node.Instance.Id, out var nodeFailure))
                            throw nodeFailure;
                        if (pushFailuresByChunk.TryGetValue(chunk.Hash, out var chunkFailure))
                            throw chunkFailure;
                        lock (pushedHashes)
                            pushedHashes.Add(chunk.Hash);
                        return chunk.Hash;
                    });
                node.ClientMock.Setup(c => c.UploadSocAsync(
                        It.IsAny<SwarmSoc>(),
                        It.IsAny<PostageBatchId?>(),
                        It.IsAny<PostageStamp?>(),
                        It.IsAny<TagId?>(),
                        It.IsAny<bool>(),
                        It.IsAny<bool?>(),
                        It.IsAny<CancellationToken>()))
                    .Returns((SwarmSoc soc, PostageBatchId? _, PostageStamp? _, TagId? _, bool _, bool? _, CancellationToken _) =>
                    {
                        lock (pushedHashes)
                            pushedHashes.Add(soc.Hash);
                        return Task.FromResult(soc.Hash);
                    });
            }
            ownerNodes[BatchA] = nodeA.Instance;
            ownerNodes[BatchB] = nodeB.Instance;
            ownerNodes[BatchC] = nodeA.Instance;
            beeNodeLiveManagerMock.Setup(m => m.AllNodes).Returns(() => [nodeA.Instance, nodeB.Instance]);

            // The batches: locked when another instance holds them, each owned by its node.
            var postageBatchServiceMock = new Mock<IPostageBatchService>();
            postageBatchServiceMock.Setup(s => s.TryAcquireChunkPushLockAsync(It.IsAny<PostageBatchId>()))
                .ReturnsAsync((PostageBatchId batchId) =>
                    lockedBatches.Contains(batchId) ? null : new FakeResourceLockLease());
            postageBatchServiceMock.Setup(s => s.TryGetPostageBatchOwnerNodeAsync(It.IsAny<PostageBatchId>()))
                .ReturnsAsync((PostageBatchId batchId) => ownerNodes.GetValueOrDefault(batchId));

            var serviceProviderMock = new Mock<IServiceProvider>();
            serviceProviderMock.Setup(p => p.GetService(typeof(IBeehiveDbContext))).Returns(db.DbContext);
            serviceProviderMock.Setup(p => p.GetService(typeof(IPostageBatchService))).Returns(postageBatchServiceMock.Object);
            var scopeMock = new Mock<IServiceScope>();
            scopeMock.Setup(s => s.ServiceProvider).Returns(serviceProviderMock.Object);
            scopeFactoryMock.Setup(f => f.CreateScope()).Returns(scopeMock.Object);

            // One push at a time, so the pushes of a batch are read in queue order: the tests of the pushes at the same
            // time build their own service.
            service = NewService(parallelism: 1);
        }

        // Dispose.
        public void Dispose() => service.Dispose();

        // Properties.
        /// <summary>
        /// The chunk refs waiting to be pushed: the pushed ones stay in the collection, for the db to delete
        /// </summary>
        private PushingChunkRef[] Waiting => [.. queue.Where(r => r.PushedDateTime is null)];

        // Tests.
        [Fact]
        public async Task AbandonsTheBatchItsNodeReportsGoneAndGoesOnWithTheOthers()
        {
            var pushedBefore = Enqueue(BatchA, 1);
            var refused = Enqueue(BatchA, 2);
            var sameBatch = Enqueue(BatchA, 3);
            var other = Enqueue(BatchB, 4);
            pushFailuresByChunk[refused.Hash] = ApiException(404);

            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None)); //no pause before the other batch
            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None));
            Assert.False(await service.TryProcessWorkAsync(CancellationToken.None));

            Assert.Equal([pushedBefore.Hash, other.Hash], pushedHashes);
            Assert.Equal([refused, sameBatch], Waiting);
            Assert.All(Waiting, r => Assert.Equal(100, r.FailedAttempts));
            Assert.Equal(0, pushedBefore.FailedAttempts); //pushed already: not among the abandoned
        }

        [Fact]
        public async Task ChargesAChunkBeehiveCannotReadAndGoesOnWithItsBatch()
        {
            var unreadable = Enqueue(BatchA, 1);
            var next = Enqueue(BatchA, 2);
            db.SwarmChunks.RemoveAll(c => c.Id == unreadable.Hash); //and no node holds it

            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None));

            Assert.Equal([next.Hash], pushedHashes);
            Assert.Equal([unreadable], Waiting);
            Assert.Equal(1, unreadable.FailedAttempts);
        }

        [Fact]
        public async Task ChargesTheChunkTheNodeRefusesAndGoesOnWithItsBatch()
        {
            var refused = Enqueue(BatchA, 1);
            var second = Enqueue(BatchA, 2);
            var third = Enqueue(BatchA, 3);
            pushFailuresByChunk[refused.Hash] = ApiException(400);

            var result = await service.TryProcessWorkAsync(CancellationToken.None);

            Assert.True(result);
            Assert.Equal([second.Hash, third.Hash], pushedHashes); //in the same cycle
            Assert.Equal([refused], Waiting);
            Assert.Equal(1, refused.FailedAttempts);
        }

        [Fact]
        public async Task ComesBackAtItsNextRoundToABatchAnotherInstanceHeld()
        {
            var first = Enqueue(BatchA, 1);
            var second = Enqueue(BatchB, 2);
            var third = Enqueue(BatchC, 3);
            lockedBatches.Add(BatchA);

            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None)); //the first batch is held: passed
            lockedBatches.Remove(BatchA); //and then released
            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None));
            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None));

            Assert.Equal([second.Hash, third.Hash, first.Hash], pushedHashes); //the round goes on, then starts again
            Assert.Empty(Waiting);
        }

        [Fact]
        public async Task CountsThePushesByNodeAndOutcomeAndTheChunksAbandoned()
        {
            //the first batch: a chunk pushed, one refused at its last attempt, one beehive can't read
            Enqueue(BatchA, 1);
            var refusedAtLastAttempt = Enqueue(BatchA, 2, failedAttempts: 99);
            var unreadable = Enqueue(BatchA, 3);
            pushFailuresByChunk[refusedAtLastAttempt.Hash] = ApiException(400);
            db.SwarmChunks.RemoveAll(c => c.Id == unreadable.Hash);
            //the second batch: its node reports it gone at its first chunk, with another one waiting
            var gone = Enqueue(BatchB, 4);
            Enqueue(BatchB, 5);
            pushFailuresByChunk[gone.Hash] = ApiException(404);
            var countersBefore = await ReadPushCountersAsync();

            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None)); //the first batch
            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None)); //the second batch
            //then the node of the first batch fails a new chunk
            Enqueue(BatchA, 6);
            pushFailures[nodeA.Instance.Id] = new HttpRequestException("Connection refused");
            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None));
            var countersAfter = await ReadPushCountersAsync();

            Dictionary<string, double> expectedIncrements = new()
            {
                ["beehive_push_chunks_abandoned_total{node=\"nodeA\"}"] = 1,
                ["beehive_push_chunks_abandoned_total{node=\"nodeB\"}"] = 2, //every chunk of the batch gone
                ["beehive_push_chunks_total{node=\"nodeA\",result=\"failed_404\"}"] = 0,
                ["beehive_push_chunks_total{node=\"nodeA\",result=\"failed_node\"}"] = 1,
                ["beehive_push_chunks_total{node=\"nodeA\",result=\"failed_other\"}"] = 2,
                ["beehive_push_chunks_total{node=\"nodeA\",result=\"pushed\"}"] = 1,
                ["beehive_push_chunks_total{node=\"nodeB\",result=\"failed_404\"}"] = 1,
                ["beehive_push_chunks_total{node=\"nodeB\",result=\"failed_node\"}"] = 0,
                ["beehive_push_chunks_total{node=\"nodeB\",result=\"failed_other\"}"] = 0,
                ["beehive_push_chunks_total{node=\"nodeB\",result=\"pushed\"}"] = 0
            };
            Assert.Equal(expectedIncrements, countersAfter.ToDictionary(c => c.Key, c => c.Value - countersBefore[c.Key]));
        }

        [Fact]
        public async Task GivesBackToTheQueueTheChunksPushedToANodeFoundIsolated()
        {
            //both nodes took the chunks of their batches, then the heartbeat finds the first one isolated, with
            //one more chunk of its batch waiting
            var first = Enqueue(BatchA, 1);
            var second = Enqueue(BatchA, 2);
            var other = Enqueue(BatchB, 3);
            while (await service.TryProcessWorkAsync(CancellationToken.None)) { }
            var late = Enqueue(BatchA, 4);
            NodeNetworkStatuses.Isolate(nodeA.Instance.Status);

            await service.RequeueChunksPushedToIsolatedNodesAsync(CancellationToken.None);
            var waitingWhileIsolated = Waiting;
            var claimsWhileIsolated = Waiting.Select(r => r.HandledDateTime).ToArray();
            nodeA.Instance.Status.NetworkStatusRead(NodeNetworkStatuses.New(100, true), NodeNetworkStatuses.MinConnectedPeers); //back in the network
            while (await service.TryProcessWorkAsync(CancellationToken.None)) { }

            Assert.Equal([first, second, late], waitingWhileIsolated);
            Assert.All(waitingWhileIsolated, r => Assert.Equal(0, r.FailedAttempts));
            Assert.All(claimsWhileIsolated, c => Assert.Null(c)); //free to be claimed at once, when the node is back
            Assert.NotNull(other.PushedDateTime); //its node is in the network: it delivered the chunk
            var requeued = Assert.Single(logger.Events, e => e.EventName == "PostageBatchPushesRequeuedOnNodeIsolated");
            Assert.Equal(LogLevel.Warning, requeued.Level);
            Assert.Contains("2 pushed chunks", requeued.Message, StringComparison.Ordinal);
            Assert.Equal([first.Hash, second.Hash, other.Hash, first.Hash, second.Hash, late.Hash], pushedHashes); //pushed again
            Assert.Empty(Waiting);
        }

        [Fact]
        public async Task DefersABatchWhoseNodeFailsThePushesMadeAtTheSameTimeLoggingItOnce()
        {
            const int Parallelism = 3;
            var chunkRefs = Enumerable.Range(1, Parallelism + 2).Select(seed => Enqueue(BatchA, (byte)seed)).ToArray();
            using var parallelService = NewService(Parallelism);
            var heldPushes = new HeldPushes(Parallelism);
            onPushAsync = async () =>
            {
                //the node fails the pushes it holds, then it is back
                await heldPushes.HoldAsync();
                onPush = () => pushFailures.Remove(nodeA.Instance.Id);
            };
            pushFailures[nodeA.Instance.Id] = new HttpRequestException("Connection refused");

            var work = parallelService.TryProcessWorkAsync(TestContext.Current.CancellationToken);
            var areAllHeld = await heldPushes.WaitAllHeldAsync(TestContext.Current.CancellationToken);
            heldPushes.Release(); //the node fails them all together
            await work;

            Assert.True(areAllHeld);
            Assert.Empty(pushedHashes);
            Assert.Single(logger.Events, e =>
                e.Level == LogLevel.Warning && e.EventName == "PostageBatchPushesDeferredOnNodeFailure");
            nodeA.ClientMock.Verify(c => c.UploadChunkAsync(
                It.IsAny<SwarmCac>(),
                It.IsAny<PostageBatchId?>(),
                It.IsAny<TagId?>(),
                It.IsAny<PostageStamp?>(),
                It.IsAny<CancellationToken>()), Times.Exactly(Parallelism)); //the chunks not pushed yet are left
            Assert.Equal(chunkRefs, Waiting);
            Assert.All(Waiting, r => Assert.Equal(0, r.FailedAttempts));
            Assert.All(Waiting, r => Assert.Null(r.HandledDateTime));
        }

        [Theory]
        [InlineData(null)] //the node doesn't answer
        [InlineData(500)]
        [InlineData(503)]
        public async Task DefersABatchWhoseNodeFailsWithoutChargingItsChunks(int? nodeStatusCode)
        {
            var first = Enqueue(BatchA, 1);
            var second = Enqueue(BatchA, 2);
            var other = Enqueue(BatchB, 3);
            pushFailures[nodeA.Instance.Id] = nodeStatusCode is null
                ? new HttpRequestException("Connection refused")
                : ApiException(nodeStatusCode.Value);
            onPushAsync = () =>
            {
                //the node fails one push, then it is back
                onPush = () => pushFailures.Remove(nodeA.Instance.Id);
                return Task.CompletedTask;
            };

            // The batch of the failing node comes first, and stops at its first chunk.
            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None));
            Assert.Empty(pushedHashes);
            Assert.Equal(0, first.FailedAttempts);

            // Its chunks wait in queue as they are, while the other batch is pushed.
            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None));
            Assert.False(await service.TryProcessWorkAsync(CancellationToken.None));

            Assert.Equal([other.Hash], pushedHashes);
            Assert.Equal([first, second], Waiting);
            Assert.All(Waiting, r => Assert.Equal(0, r.FailedAttempts));
            Assert.All(Waiting, r => Assert.Null(r.HandledDateTime)); //back as they were: free to be claimed at once
            nodeA.ClientMock.Verify(c => c.UploadChunkAsync(
                It.IsAny<SwarmCac>(),
                It.IsAny<PostageBatchId?>(),
                It.IsAny<TagId?>(),
                It.IsAny<PostageStamp?>(),
                It.IsAny<CancellationToken>()), Times.Once);
            Assert.Contains(logger.Events, e =>
                e.Level == LogLevel.Warning && e.EventName == "PostageBatchPushesDeferredOnNodeFailure");
        }

        [Fact]
        public async Task LeavesAChunkPushedMoreThanAMinuteAgoThatTheDbDidNotDeleteYet()
        {
            //pushed 90 seconds ago: past the retry time of a claimed chunk, while the db deletes it up to two minutes
            //after its push
            Enqueue(BatchA, 1, handledDateTime: DateTime.UtcNow.AddSeconds(-90), pushedDateTime: DateTime.UtcNow.AddSeconds(-90));
            var waiting = Enqueue(BatchA, 2);

            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None));
            Assert.False(await service.TryProcessWorkAsync(CancellationToken.None));

            Assert.Equal([waiting.Hash], pushedHashes);
        }

        [Fact]
        public async Task LeavesInQueueTheChunksOfABatchWhoseOwnerNodeIsNotRegistered()
        {
            var orphan = Enqueue(BatchA, 1);
            var other = Enqueue(BatchB, 2);
            ownerNodes.Remove(BatchA);

            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None));
            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None));
            Assert.False(await service.TryProcessWorkAsync(CancellationToken.None));

            Assert.Equal([other.Hash], pushedHashes);
            Assert.Equal([orphan], Waiting);
            Assert.Equal(0, orphan.FailedAttempts);
            Assert.Null(orphan.HandledDateTime);
            Assert.Single(logger.Events, e =>
                e.Level == LogLevel.Warning && e.EventName == "PostageBatchOwnerNodeNotFound");
        }

        [Fact]
        public async Task LeavesInQueueTheChunksOfAnIsolatedNodeUntilItIsBackInTheNetwork()
        {
            var waiting = Enqueue(BatchA, 1);
            NodeNetworkStatuses.Isolate(nodeA.Instance.Status);
            using var quickService = new PushChunksBackgroundService(
                new Mock<IBeeNodeLiveManager>().Object,
                logger,
                new OptionsWrapper<PushChunksOptions>(new PushChunksOptions()),
                pushChunksSignaler,
                new Mock<ISerializerModifierAccessor>().Object,
                scopeFactoryMock.Object)
            {
                RetryBatchAfter = TimeSpan.Zero
            };

            Assert.True(await quickService.TryProcessWorkAsync(CancellationToken.None)); //deferred
            var queueWhileIsolated = queue.ToArray();
            var (failedAttemptsWhileIsolated, handledDateTimeWhileIsolated) = (waiting.FailedAttempts, waiting.HandledDateTime);
            var queueUpdatesWhileIsolated = queueMock.Invocations.Count(i => i.Method.Name == nameof(IRepository<,>.UpdateManyAsync));
            var nodeCallsWhileIsolated = nodeA.ClientMock.Invocations.Count;
            nodeA.Instance.Status.NetworkStatusRead(NodeNetworkStatuses.New(100, true), NodeNetworkStatuses.MinConnectedPeers); //back in the network
            Assert.True(await quickService.TryProcessWorkAsync(CancellationToken.None));

            Assert.Equal([waiting], queueWhileIsolated);
            Assert.Equal(0, failedAttemptsWhileIsolated);
            Assert.Null(handledDateTimeWhileIsolated);
            Assert.Equal(0, queueUpdatesWhileIsolated); //never claimed
            Assert.Equal(0, nodeCallsWhileIsolated);
            Assert.Single(logger.Events, e =>
                e.Level == LogLevel.Warning && e.EventName == "PostageBatchPushesDeferredOnNodeIsolated");
            Assert.Equal([waiting.Hash], pushedHashes);
            Assert.Empty(Waiting);
        }

        [Fact]
        public async Task LeavesInQueueTheChunksOfANodeNotAliveWithoutCallingIt()
        {
            var waiting = Enqueue(BatchA, 1);
            nodeA.Instance.Status.FailedHeartbeatAttempt(["Node is not ready"], DateTime.UtcNow);

            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None));
            Assert.False(await service.TryProcessWorkAsync(CancellationToken.None));

            Assert.Equal([waiting], Waiting);
            Assert.Equal(0, waiting.FailedAttempts);
            Assert.Null(waiting.HandledDateTime);
            Assert.Empty(nodeA.ClientMock.Invocations);
        }

        [Fact]
        public async Task LeavesToAnotherPusherTheChunkRefsItTookMeanwhile()
        {
            var first = Enqueue(BatchA, 1);
            var claimed = Enqueue(BatchA, 2);
            var pushed = Enqueue(BatchA, 3, handledDateTime: DateTime.UtcNow.AddSeconds(-90)); //its claim is past the retry time
            var last = Enqueue(BatchA, 4);
            var otherClaimTime = DateTime.UtcNow.AddSeconds(-1);
            onQueueUpdate = () =>
            {
                //a pusher that lost the lock of the batch claims a chunk ref, and records the push of another one,
                //between the search and the claim
                onQueueUpdate = null;
                ReflectionHelper.SetValue(claimed, r => r.HandledDateTime, otherClaimTime);
                ReflectionHelper.SetValue(pushed, r => r.PushedDateTime, DateTime.UtcNow);
            };

            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None));

            Assert.Equal([first.Hash, last.Hash], pushedHashes);
            Assert.Equal([claimed], Waiting);
            Assert.Equal(otherClaimTime, claimed.HandledDateTime); //its claim stands
        }

        [Fact]
        public async Task LeavesUntouchedTheChunkRefsOfABatchAnotherInstanceIsPushing()
        {
            var held = Enqueue(BatchA, 1);
            var free = Enqueue(BatchB, 2);
            lockedBatches.Add(BatchA);

            var result = await service.TryProcessWorkAsync(CancellationToken.None);

            Assert.True(result);
            Assert.Equal([free.Hash], pushedHashes);
            Assert.Equal([held], Waiting);
            Assert.Null(held.HandledDateTime); //free to be claimed at once by who holds its batch
            Assert.Equal(0, held.FailedAttempts);
        }

        [Fact]
        public async Task LogsTheChunkAbandonedAtItsLastFailedAttemptAndLeavesItInQueue()
        {
            var lastAttempt = Enqueue(BatchA, 1, failedAttempts: 99);
            var earlierAttempt = Enqueue(BatchA, 2, failedAttempts: 98);
            pushFailuresByChunk[lastAttempt.Hash] = ApiException(400);
            pushFailuresByChunk[earlierAttempt.Hash] = ApiException(400);

            await service.TryProcessWorkAsync(CancellationToken.None);

            Assert.Equal(100, lastAttempt.FailedAttempts);
            Assert.Equal(99, earlierAttempt.FailedAttempts);
            var abandoned = Assert.Single(logger.Events, e => e.EventName == "ChunkPushAbandoned");
            Assert.Equal(LogLevel.Error, abandoned.Level);
            Assert.Contains(lastAttempt.Hash.ToString(), abandoned.Message, StringComparison.Ordinal);

            // An abandoned chunk ref stays in queue and is not pushed anymore, whatever waits with it.
            ReflectionHelper.SetValue(lastAttempt, r => r.HandledDateTime, null);
            var next = Enqueue(BatchA, 3);

            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None));
            Assert.False(await service.TryProcessWorkAsync(CancellationToken.None));

            Assert.Equal([next.Hash], pushedHashes);
            Assert.Equal(100, lastAttempt.FailedAttempts);
            Assert.Equal([lastAttempt, earlierAttempt], Waiting);
        }

        [Fact]
        public async Task PushesAChunkAgainOnlyAfterItsRetryTime()
        {
            var justFailed = Enqueue(BatchA, 1, failedAttempts: 1, handledDateTime: DateTime.UtcNow.AddSeconds(-30));
            var readyAgain = Enqueue(BatchA, 2, failedAttempts: 1, handledDateTime: DateTime.UtcNow.AddSeconds(-61));

            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None));
            Assert.False(await service.TryProcessWorkAsync(CancellationToken.None));

            Assert.Equal([readyAgain.Hash], pushedHashes);
            Assert.Equal([justFailed], Waiting);
        }

        [Fact]
        public async Task PushesAClaimOfEachBatchInTurn()
        {
            //the batches take turns in the order of their ids, whenever their chunks were queued
            var queuedFirst = Enumerable.Range(0, 2 * ClaimSize).Select(seed => Enqueue(BatchB, (byte)seed)).ToArray();
            var queuedLater = Enumerable.Range(100, 2 * ClaimSize).Select(seed => Enqueue(BatchA, (byte)seed)).ToArray();

            while (await service.TryProcessWorkAsync(CancellationToken.None)) { }

            Assert.Equal(
                [
                    .. queuedLater[..ClaimSize].Select(r => r.Hash),
                    .. queuedFirst[..ClaimSize].Select(r => r.Hash),
                    .. queuedLater[ClaimSize..].Select(r => r.Hash),
                    .. queuedFirst[ClaimSize..].Select(r => r.Hash)
                ],
                pushedHashes);
            Assert.Empty(Waiting);
        }

        [Fact]
        public async Task PushesADeferredBatchAgainOnceItsRetryTimeIsPast()
        {
            var waiting = Enqueue(BatchA, 1);
            nodeA.Instance.Status.FailedHeartbeatAttempt(["Node is not ready"], DateTime.UtcNow);
            using var quickService = new PushChunksBackgroundService(
                new Mock<IBeeNodeLiveManager>().Object,
                logger,
                new OptionsWrapper<PushChunksOptions>(new PushChunksOptions()),
                pushChunksSignaler,
                new Mock<ISerializerModifierAccessor>().Object,
                scopeFactoryMock.Object)
            {
                RetryBatchAfter = TimeSpan.Zero
            };

            Assert.True(await quickService.TryProcessWorkAsync(CancellationToken.None)); //deferred
            nodeA.Instance.Status.SucceededHeartbeatAttempt(DateTime.UtcNow); //the node is back, in the network
            nodeA.Instance.Status.NetworkStatusRead(NodeNetworkStatuses.New(100, true), NodeNetworkStatuses.MinConnectedPeers);
            Assert.True(await quickService.TryProcessWorkAsync(CancellationToken.None));

            Assert.Equal([waiting.Hash], pushedHashes);
            Assert.Empty(Waiting);
        }

        [Fact]
        public async Task PushesASingleOwnerChunk()
        {
            var soc = EnqueueSoc(BatchA, 1);

            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None));

            Assert.Equal([soc.Hash], pushedHashes);
            Assert.Empty(Waiting);
        }

        [Fact]
        public async Task PushesASingleOwnerChunkOfAnotherBatchRightAfterTheClaimInProgress()
        {
            //an upload of three claims, and a feed update on another batch while the first claim is pushed
            var upload = Enumerable.Range(0, 3 * ClaimSize).Select(seed => Enqueue(BatchA, (byte)seed)).ToArray();
            PushingChunkRef? feedUpdate = null;
            onPush = () =>
            {
                onPush = null;
                feedUpdate = EnqueueSoc(BatchB, 100);
            };

            while (await service.TryProcessWorkAsync(CancellationToken.None)) { }

            Assert.NotNull(feedUpdate);
            Assert.Equal(
                [.. upload[..ClaimSize].Select(r => r.Hash), feedUpdate.Hash, .. upload[ClaimSize..].Select(r => r.Hash)],
                pushedHashes); //not behind the whole upload
            Assert.Empty(Waiting);
        }

        [Fact]
        public async Task PushesAtOnceTheChunksSignaledWhileItWaits()
        {
            using var waitingService = NewPollingService(TimeSpan.FromHours(1)); //the signal alone can wake it

            await waitingService.StartAsync(TestContext.Current.CancellationToken);
            var hasFoundNothing = await WaitUntilAsync(() => IsLogged("NoChunksToPush")); //its first cycle, at the start
            var queued = Enqueue(BatchA, 1); //by an upload, which signals it
            pushChunksSignaler.Signal();
            var isPushed = await WaitUntilAsync(() => IsPushed(queued.Hash));
            await waitingService.StopAsync(TestContext.Current.CancellationToken);

            Assert.True(hasFoundNothing);
            Assert.True(isPushed);
        }

        [Fact]
        public async Task PushesAtTheNextPollTheChunksNothingSignals()
        {
            using var pollingService = NewPollingService(TimeSpan.FromSeconds(1));

            await pollingService.StartAsync(TestContext.Current.CancellationToken);
            var hasFoundNothing = await WaitUntilAsync(() => IsLogged("NoChunksToPush")); //its first cycle, at the start
            var queued = Enqueue(BatchA, 1); //by another instance: nothing signals it
            var isPushed = await WaitUntilAsync(() => IsPushed(queued.Hash));
            await pollingService.StopAsync(TestContext.Current.CancellationToken);

            Assert.True(hasFoundNothing);
            Assert.True(isPushed);
        }

        [Fact]
        public async Task PushesTheChunksOfABatchInQueueOrderAndKeepsTheirRefsAsPushed()
        {
            var first = Enqueue(BatchA, 1);
            var second = Enqueue(BatchA, 2);
            var pushTime = DateTime.UtcNow;

            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None));
            Assert.False(await service.TryProcessWorkAsync(CancellationToken.None)); //a pushed chunk doesn't wait

            Assert.Equal([first.Hash, second.Hash], pushedHashes); //once each
            Assert.Equal([first, second], queue); //kept, for the db to delete a minute after their push
            Assert.All(queue, r => Assert.InRange(r.PushedDateTime!.Value, pushTime, DateTime.UtcNow));
        }

        [Fact]
        public async Task PushesTheChunksOfAClaimAtTheSameTimeUpToTheParallelism()
        {
            const int Parallelism = 3;
            const int ParallelClaimSize = Parallelism * PushChunksBackgroundService.ClaimedChunksPerParallelPush;
            var chunkRefs = Enumerable.Range(1, ParallelClaimSize + 5).Select(seed => Enqueue(BatchA, (byte)seed)).ToArray();
            using var parallelService = NewService(Parallelism);
            var heldPushes = new HeldPushes(Parallelism);
            onPushAsync = heldPushes.HoldAsync;

            var work = parallelService.TryProcessWorkAsync(TestContext.Current.CancellationToken);
            var areAllHeld = await heldPushes.WaitAllHeldAsync(TestContext.Current.CancellationToken);
            var claimedWhileHeld = queue.Where(r => r.HandledDateTime is not null).ToArray();
            heldPushes.Release();
            await work;

            Assert.True(areAllHeld); //as many pushes at the same time as the parallelism
            Assert.Equal(Parallelism, heldPushes.MaxHeld); //and never more
            Assert.Equal(chunkRefs[..ParallelClaimSize], claimedWhileHeld); //a claim, of the oldest chunk refs
            Assert.Equal(ParallelClaimSize, pushedHashes.Count);
            Assert.Equal(chunkRefs[..ParallelClaimSize].Select(r => r.Hash).ToHashSet(), pushedHashes.ToHashSet()); //once each
            Assert.Equal(chunkRefs[ParallelClaimSize..], Waiting); //the next claim of the batch waits for its next turn
        }

        [Fact]
        public async Task PushesTheSingleOwnerChunksOfABatchBeforeItsOtherChunks()
        {
            //a content of two claims, then a feed update on the same batch
            var content = Enumerable.Range(0, 2 * ClaimSize).Select(seed => Enqueue(BatchA, (byte)seed)).ToArray();
            var feedUpdate = EnqueueSoc(BatchA, 100);

            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None));

            Assert.Equal([feedUpdate.Hash, .. content[..(ClaimSize - 1)].Select(r => r.Hash)], pushedHashes); //at the head of the first claim
            Assert.Equal(content[(ClaimSize - 1)..], Waiting);
        }

        [Fact]
        public async Task RecordsThePushedChunksAndFreesTheOthersWhenItsCycleIsCancelled()
        {
            var pushedBefore = Enqueue(BatchA, 1);
            var cancelled = Enqueue(BatchA, 2);
            var notPushedYet = Enqueue(BatchA, 3);
            using var cancellation = new CancellationTokenSource();
            pushFailuresByChunk[cancelled.Hash] = new OperationCanceledException(cancellation.Token);
            onPush = () =>
            {
                //a shutdown while the node is answering the second push
                if (pushedHashes.Count == 1)
                    cancellation.Cancel();
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.TryProcessWorkAsync(cancellation.Token));

            Assert.Equal([pushedBefore.Hash], pushedHashes);
            Assert.NotNull(pushedBefore.PushedDateTime); //the node took it: recorded, also by a cancelled cycle
            Assert.Equal([cancelled, notPushedYet], Waiting);
            Assert.All(Waiting, r => Assert.Equal(0, r.FailedAttempts));
            Assert.All(Waiting, r => Assert.Null(r.HandledDateTime)); //free to be claimed at once, by the next cycle
            Assert.DoesNotContain(logger.Events, e =>
                e.EventName is "FailedToPushChunk" or "PostageBatchPushesDeferredOnNodeFailure");
        }

        [Fact]
        public async Task ReadsEachChunkAloneWhenTheChunksOfAClaimCannotBeReadTogether()
        {
            var first = Enqueue(BatchA, 1);
            var corrupt = Enqueue(BatchA, 2);
            var third = Enqueue(BatchA, 3);
            db.SwarmChunks.RemoveAll(c => c.Id == corrupt.Hash);
            db.AddChunk(new Chunk(corrupt.Hash, new byte[42], true)); //a single owner chunk, by a payload that is not one

            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None));

            Assert.Equal([first.Hash, third.Hash], pushedHashes);
            Assert.Equal([corrupt], Waiting);
            Assert.Equal(1, corrupt.FailedAttempts);
            Assert.Single(logger.Events, e =>
                e.Level == LogLevel.Warning && e.EventName == "PostageBatchPushesReadOneByOne");
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        public void RefusesAParallelismBelowOne(int parallelism)
        {
            var exception = Assert.Throws<ArgumentOutOfRangeException>(() => NewService(parallelism).Dispose());

            Assert.Contains("PushChunks:Parallelism", exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task StartsANewRoundWhenTheBatchesLeftInItAreHeldByAnotherInstance()
        {
            var own = Enumerable.Range(0, 2 * ClaimSize).Select(seed => Enqueue(BatchA, (byte)seed)).ToArray();
            var held = Enqueue(BatchB, 100);
            lockedBatches.Add(BatchB);

            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None)); //the turn of the first batch
            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None)); //the second is held: not idle

            Assert.Equal(own.Select(r => r.Hash), pushedHashes);
            Assert.Equal([held], Waiting);
        }

        [Fact]
        public async Task StopsPushingABatchWhoseNodeTurnsIsolated()
        {
            var taken = Enqueue(BatchA, 1);
            var second = Enqueue(BatchA, 2);
            var third = Enqueue(BatchA, 3);
            onPush = () => NodeNetworkStatuses.Isolate(nodeA.Instance.Status); //found isolated while it takes the first chunk

            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None));
            Assert.False(await service.TryProcessWorkAsync(CancellationToken.None)); //the batch waits for its time

            Assert.Equal([taken.Hash], pushedHashes);
            Assert.Equal([second, third], Waiting);
            Assert.All(Waiting, r => Assert.Equal(0, r.FailedAttempts));
            Assert.All(Waiting, r => Assert.Null(r.HandledDateTime));
            Assert.Single(logger.Events, e =>
                e.Level == LogLevel.Warning && e.EventName == "PostageBatchPushesDeferredOnNodeIsolated");
        }

        [Fact]
        public async Task WorksAClaimWithTheSameDbOperationsWhateverItsChunks()
        {
            // A cycle on a batch of one chunk.
            Enqueue(BatchA, 1);
            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None));
            var dbOperationsOfOneChunk = queueMock.Invocations.Count + db.SwarmChunksMock.Invocations.Count;
            queueMock.Invocations.Clear();
            db.SwarmChunksMock.Invocations.Clear();

            // A cycle on a batch of as many chunks as a claim takes.
            for (var seed = 2; seed < 2 + PushChunksBackgroundService.ClaimedChunksPerParallelPush; seed++)
                Enqueue(BatchB, (byte)seed);
            Assert.True(await service.TryProcessWorkAsync(CancellationToken.None));

            Assert.Equal(1 + PushChunksBackgroundService.ClaimedChunksPerParallelPush, pushedHashes.Count);
            Assert.Equal(dbOperationsOfOneChunk, queueMock.Invocations.Count + db.SwarmChunksMock.Invocations.Count);
        }

        // Helpers.
        private static SwarmSdkApiException ApiException(int statusCode) =>
            new($"The HTTP status code of the response was not expected ({statusCode}).",
                statusCode,
                "",
                new Dictionary<string, IEnumerable<string>>(),
                null);

        /// <summary>
        /// Queue a chunk beehive holds, after the ones already queued
        /// </summary>
        private PushingChunkRef Enqueue(
            PostageBatchId batchId,
            byte seed,
            int failedAttempts = 0,
            DateTime? handledDateTime = null,
            DateTime? pushedDateTime = null)
        {
            var spanData = SwarmCac.BuildFromData(
                SwarmHash.Zero, Enumerable.Range(0, 42).Select(i => (byte)(i + seed)).ToArray()).SpanData;
            var chunk = new SwarmCac(new SwarmChunkBmt().Hash(spanData), spanData);
            db.AddChunk(new Chunk(chunk.Hash, chunk.GetFullPayload(), false));

            var chunkRef = new PushingChunkRef(chunk.Hash, batchId, false);
            ReflectionHelper.SetValue(chunkRef, r => r.FailedAttempts, failedAttempts);
            ReflectionHelper.SetValue(chunkRef, r => r.HandledDateTime, handledDateTime);
            ReflectionHelper.SetValue(chunkRef, r => r.PushedDateTime, pushedDateTime);
            return AddToQueue(chunkRef);
        }

        /// <summary>
        /// Queue a single owner chunk beehive holds, as a feed update, after the ones already queued
        /// </summary>
        private PushingChunkRef EnqueueSoc(PostageBatchId batchId, byte seed)
        {
            var signer = new PrivateKeySigner(new EthPrivateKey(PrivateKeyHex));
            var spanData = SwarmCac.BuildFromData(
                SwarmHash.Zero, Enumerable.Range(0, 42).Select(i => (byte)(i + seed)).ToArray()).SpanData;
            SwarmSocIdentifier identifier = Enumerable.Range(0, SwarmSocIdentifier.IdentifierSize).Select(i => (byte)(i + seed)).ToArray();
            var soc = new SwarmSoc(identifier, signer.PublicAddress, new SwarmCac(new SwarmChunkBmt().Hash(spanData), spanData));
            soc.Sign(signer, new Hasher());
            db.AddChunk(new Chunk(soc.Hash, soc.GetFullPayload(), true));

            return AddToQueue(new PushingChunkRef(soc.Hash, batchId, true));
        }

        /// <summary>
        /// Add a chunk ref to the queue, after the ones already queued
        /// </summary>
        private PushingChunkRef AddToQueue(PushingChunkRef chunkRef)
        {
            ReflectionHelper.SetValue(chunkRef, r => r.Id, $"ref-{queue.Count}");
            ReflectionHelper.SetValue(chunkRef, r => r.CreationDateTime, FirstQueuedTime.AddSeconds(queue.Count));
            queue.Add(chunkRef);

            return chunkRef;
        }

        /// <summary>
        /// Whether the service logged the event, read while it runs
        /// </summary>
        private bool IsLogged(string eventName)
        {
            lock (logger.Events)
                return logger.Events.Any(e => e.EventName == eventName);
        }

        /// <summary>
        /// Whether a node took the chunk, read while the service runs
        /// </summary>
        private bool IsPushed(SwarmHash hash)
        {
            lock (pushedHashes)
                return pushedHashes.Contains(hash);
        }

        /// <summary>
        /// A service pushing one chunk at a time, which looks at the queue again after the interval given when nothing
        /// signals it chunks queued
        /// </summary>
        private PushChunksBackgroundService NewPollingService(TimeSpan processInterval) =>
            new(
                beeNodeLiveManagerMock.Object,
                logger,
                new OptionsWrapper<PushChunksOptions>(new PushChunksOptions { Parallelism = 1 }),
                pushChunksSignaler,
                new Mock<ISerializerModifierAccessor>().Object,
                scopeFactoryMock.Object)
            {
                ProcessInterval = processInterval
            };

        /// <summary>
        /// A service pushing as many chunks at the same time as given
        /// </summary>
        private PushChunksBackgroundService NewService(int parallelism) =>
            new(
                beeNodeLiveManagerMock.Object,
                logger,
                new OptionsWrapper<PushChunksOptions>(new PushChunksOptions { Parallelism = parallelism }),
                pushChunksSignaler,
                new Mock<ISerializerModifierAccessor>().Object,
                scopeFactoryMock.Object);

        /// <summary>
        /// The push counters of both nodes: shared by the tests of this class only, which run one at a time
        /// </summary>
        private static async Task<Dictionary<string, double>> ReadPushCountersAsync()
        {
            string[] nodeIds = ["nodeA", "nodeB"];
            string[] results = ["failed_404", "failed_node", "failed_other", "pushed"];
            var samples = await MetricSamples.ScrapeAsync(Prometheus.Metrics.DefaultRegistry);
            return nodeIds
                .SelectMany(nodeId => results
                    .Select(result => $"beehive_push_chunks_total{{node=\"{nodeId}\",result=\"{result}\"}}")
                    .Append($"beehive_push_chunks_abandoned_total{{node=\"{nodeId}\"}}"))
                .ToDictionary(series => series, series => samples.GetValueOrDefault(series));
        }

        /// <returns>False when the condition doesn't hold within a bound no working service gets near</returns>
        private static async Task<bool> WaitUntilAsync(Func<bool> condition)
        {
            var bound = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!condition())
            {
                if (DateTime.UtcNow > bound)
                    return false;
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
            return true;
        }

        // Classes.
        /// <summary>
        /// The pushes a node holds without answering, until they are released: it tells when as many as expected are
        /// held at the same time, and the most that ever were
        /// </summary>
        private sealed class HeldPushes(int expected)
        {
            // Fields.
            private readonly TaskCompletionSource allHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int held;
            private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Properties.
            public int MaxHeld { get; private set; }

            // Methods.
            public async Task HoldAsync()
            {
                lock (allHeld)
                {
                    held++;
                    MaxHeld = Math.Max(MaxHeld, held);
                    if (held == expected)
                        allHeld.TrySetResult();
                }

                await released.Task;

                lock (allHeld)
                    held--;
            }

            public void Release() => released.TrySetResult();

            /// <returns>False when the expected pushes are not held at the same time within a bound no working service gets near</returns>
            public async Task<bool> WaitAllHeldAsync(CancellationToken cancellationToken) =>
                await Task.WhenAny(allHeld.Task, Task.Delay(TimeSpan.FromSeconds(10), cancellationToken)) == allHeld.Task;
        }
    }
}
