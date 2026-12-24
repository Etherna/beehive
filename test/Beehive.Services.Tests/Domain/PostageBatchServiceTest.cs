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
using Etherna.Beehive.Services.Helpers;
using Etherna.Beehive.Services.Utilities;
using Etherna.Beehive.Services.Utilities.Models;
using Etherna.MongoDB.Driver;
using Etherna.Scrinium.Core.Repositories;
using Etherna.Scrinium.Core.Utility;
using Etherna.SwarmSdk;
using Etherna.SwarmSdk.Exceptions;
using Etherna.SwarmSdk.Hashing.Postage;
using Etherna.SwarmSdk.Hashing.Signer;
using Etherna.SwarmSdk.Models;
using Etherna.SwarmSdk.Stores;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using PostageStamp = Etherna.Beehive.Domain.Models.PostageStamp;

namespace Etherna.Beehive.Services.Domain
{
    [Collection("Static Prometheus counters")] //both classes use the purchases with no node, one series for the process: run them one at a time
    public class PostageBatchServiceTest
    {
        // Consts.
        private const string NodeAId = "nodeA";
        private const string NodeBId = "nodeB";
        private static readonly PostageBatchId BatchOnNodeAId = "aa00000000000000000000000000000000000000000000000000000000000001";
        private static readonly PostageBatchId BatchOnNodeBId = "bb00000000000000000000000000000000000000000000000000000000000002";
        private const string SyncingErrorBody = """{"code":503,"message":"syncing in progress"}""";

        // Fields.
        private readonly Mock<IBeeNodeLiveManager> beeNodeLiveManagerMock = new();
        private readonly Mock<ISwarmClient> nodeAClientMock = new();
        private readonly BeeNodeLiveInstance nodeA;
        private readonly Mock<ISwarmClient> nodeBClientMock = new();
        private readonly BeeNodeLiveInstance nodeB;
        private readonly Mock<IBeehiveDbContext> dbContextMock = new();
        private readonly List<PostageBatchCache> postageBatchesCache = [];
        private readonly PostageBatchService service;

        // Constructor.
        public PostageBatchServiceTest()
        {
            // Two registered nodes, both alive unless a test says otherwise.
            nodeA = new BeeNodeLiveInstance(NodeAId, nodeAClientMock.Object, true, NullLogger.Instance);
            nodeA.Status.SucceededHeartbeatAttempt(DateTime.UtcNow);
            nodeB = new BeeNodeLiveInstance(NodeBId, nodeBClientMock.Object, true, NullLogger.Instance);
            nodeB.Status.SucceededHeartbeatAttempt(DateTime.UtcNow);
            beeNodeLiveManagerMock.Setup(m => m.AllNodes).Returns(() => [nodeA, nodeB]);

            // A batch cache in memory: the lookups run their predicates and queries over it.
            var postageBatchesCacheMock = new Mock<IRepository<PostageBatchCache, string>>();
            postageBatchesCacheMock.Setup(r => r.TryFindOneAsync(
                    It.IsAny<Expression<Func<PostageBatchCache, bool>>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync((Expression<Func<PostageBatchCache, bool>> predicate, CancellationToken _) =>
                    postageBatchesCache.FirstOrDefault(predicate.Compile()));
            postageBatchesCacheMock.Setup(r => r.QueryElementsAsync(
                    It.IsAny<Func<IQueryable<PostageBatchCache>, Task<List<PostageBatchCache>>>>(),
                    null))
                .Returns((Func<IQueryable<PostageBatchCache>, Task<List<PostageBatchCache>>> query, AggregateOptions? _) =>
                    query(InMemoryQueryable.Of(postageBatchesCache)));
            dbContextMock.Setup(c => c.PostageBatchesCache).Returns(postageBatchesCacheMock.Object);

            // The batch lock is granted, unless a test holds it: the operations on a batch run inside it.
            dbContextMock.Setup(c => c.TryAcquireResourceLockAsync(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<ResourceLockMode>(),
                    It.IsAny<TimeSpan?>()))
                .ReturnsAsync(() => new FakeResourceLockLease());

            service = new PostageBatchService(
                beeNodeLiveManagerMock.Object,
                dbContextMock.Object,
                NullLogger<PostageBatchService>.Instance);
        }

        // Test data.
        public static IEnumerable<object[]> NodeFailureTests
        {
            get
            {
                var tests = new List<(Exception Exception, string ExpectedError)>
                {
                    //the node answered an error: its own reason
                    (NewApiException(503, SyncingErrorBody), "syncing in progress"),
                    (NewApiException(500, """{"code":500,"message":"get issuer failed"}"""), "get issuer failed"),

                    //the node did not answer
                    (new HttpRequestException("Connection refused (nodeB:1633)"), "Connection refused (nodeB:1633)"),
                    //the node did not complete the read within the bound of the client
                    (new SwarmClientTimeoutException("SwarmClient.GetPostageBatchAsync", TimeSpan.FromSeconds(5), null),
                        "SwarmClient.GetPostageBatchAsync did not complete within 5 s")
                };

                return tests.Select(t => new object[] { t.Exception, t.ExpectedError });
            }
        }

        // Tests.

        [Theory]
        [InlineData(true, ResourceLockMode.Exclusive)]
        [InlineData(false, ResourceLockMode.Shared)]
        public async Task AcquireLockThrowsResourceLockExceptionWhenTheBatchIsHeldInTheModeAsked(
            bool exclusiveAccess,
            ResourceLockMode mode)
        {
            // Setup.
            //the lease of the batch in that mode is denied by the db context: a live lease of another holder
            dbContextMock.Setup(c => c.TryAcquireResourceLockAsync(
                    ResourceLockNamespaces.PostageBatches,
                    BatchOnNodeAId.ToString(),
                    mode,
                    null))
                .ReturnsAsync((IResourceLockLease?)null);

            // Action & assert.
            var exception = await Assert.ThrowsAsync<ResourceLockException>(() => service.AcquireLockAsync(BatchOnNodeAId, exclusiveAccess));
            Assert.Contains(BatchOnNodeAId.ToString(), exception.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(false, NodeAId)] //the first node of the round
        [InlineData(true, NodeBId)] //the next one, when the first is isolated
        public async Task BuyPostageBatchBuysOnANodeThatIsNotIsolated(bool isNodeAIsolated, string expectedNodeId)
        {
            // Setup.
            if (isNodeAIsolated)
                NodeNetworkStatuses.Isolate(nodeA.Status);
            SelectNodesInOrder("buyPostageBatch");
            foreach (var clientMock in new[] { nodeAClientMock, nodeBClientMock })
                clientMock.Setup(c => c.BuyPostageBatchAsync(
                        It.IsAny<BzzValue>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<bool?>(),
                        It.IsAny<ulong?>(), It.IsAny<XDaiValue?>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((BatchOnNodeAId, EthTxHash.Zero));
            PostageBatchCache? createdCache = null;
            Mock.Get(dbContextMock.Object.PostageBatchesCache)
                .Setup(r => r.CreateAsync(It.IsAny<PostageBatchCache>(), It.IsAny<CancellationToken>()))
                .Callback((PostageBatchCache cache, CancellationToken _) => createdCache = cache)
                .Returns(Task.CompletedTask);

            // Action.
            await service.BuyPostageBatchAsync(BzzValue.FromPlurDecimal(1000), 20, null, false, null, null);

            // Assert.
            Assert.Equal(expectedNodeId, createdCache?.OwnerNodeId);
        }

        [Fact]
        public async Task BuyPostageBatchCountsThePurchasesByNodeAndOutcome()
        {
            // Setup.
            //the node counters are shared by the tests of this class only, the one with no node by the metrics tests too:
            //the collection runs them one at a time
            const string SucceededSeries = "beehive_postage_batch_purchases_total{node=\"nodeA\",result=\"succeeded\"}";
            const string FailedSeries = "beehive_postage_batch_purchases_total{node=\"nodeA\",result=\"failed\"}";
            const string NoNodeSeries = "beehive_postage_batch_purchases_total{node=\"\",result=\"no_node\"}";
            var countersBefore = await ReadCountersAsync(SucceededSeries, FailedSeries, NoNodeSeries);
            SelectNodesInOrder("buyPostageBatch");
            nodeAClientMock.SetupSequence(c => c.BuyPostageBatchAsync(
                    It.IsAny<BzzValue>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<bool?>(),
                    It.IsAny<ulong?>(), It.IsAny<XDaiValue?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((BatchOnNodeAId, EthTxHash.Zero))
                .ThrowsAsync(new HttpRequestException("Connection refused"));

            // Action.
            await service.BuyPostageBatchAsync(BzzValue.FromPlurDecimal(1000), 20, null, false, null, null);
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                service.BuyPostageBatchAsync(BzzValue.FromPlurDecimal(1000), 20, null, false, null, null));
            NodeNetworkStatuses.Isolate(nodeA.Status);
            NodeNetworkStatuses.Isolate(nodeB.Status);
            await Assert.ThrowsAsync<BeeNodeUnavailableException>(() =>
                service.BuyPostageBatchAsync(BzzValue.FromPlurDecimal(1000), 20, null, false, null, null));

            // Assert.
            var countersAfter = await ReadCountersAsync(SucceededSeries, FailedSeries, NoNodeSeries);
            Assert.Equal(
                [1, 1, 1],
                countersAfter.Zip(countersBefore, (after, before) => after - before));
        }

        [Fact]
        public async Task BuyPostageBatchRefusesWhenEveryNodeIsIsolated()
        {
            // Setup.
            NodeNetworkStatuses.Isolate(nodeA.Status);
            NodeNetworkStatuses.Isolate(nodeB.Status);
            SelectNodesInOrder("buyPostageBatch");

            // Action.
            var exception = await Assert.ThrowsAsync<BeeNodeUnavailableException>(() =>
                service.BuyPostageBatchAsync(BzzValue.FromPlurDecimal(1000), 20, null, false, null, null));

            // Assert.
            Assert.Contains("isolated", exception.Message, StringComparison.Ordinal);
            nodeAClientMock.Verify(c => c.BuyPostageBatchAsync(
                It.IsAny<BzzValue>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<bool?>(),
                It.IsAny<ulong?>(), It.IsAny<XDaiValue?>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task DilutePostageBatchRefusesBatchWithUnregisteredOwnerNodeAsUnavailable()
        {
            // Setup.
            postageBatchesCache.Add(NewPostageBatchCache(BatchOnNodeAId, "nodeGone"));

            // Action.
            var exception = await Assert.ThrowsAsync<BeeNodeUnavailableException>(() =>
                service.DilutePostageBatchAsync(BatchOnNodeAId, 21, null, null));

            // Assert.
            Assert.Contains("nodeGone", exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task DilutePostageBatchRefusesUnknownBatchAsBatchNotFound()
        {
            // Action.
            var exception = await Assert.ThrowsAsync<PostageBatchNotFoundException>(() =>
                service.DilutePostageBatchAsync(BatchOnNodeAId, 21, null, null));

            // Assert.
            Assert.Contains(BatchOnNodeAId.ToString(), exception.Message, StringComparison.Ordinal);
            nodeAClientMock.Verify(c => c.DilutePostageBatchAsync(
                It.IsAny<PostageBatchId>(), It.IsAny<int>(), It.IsAny<XDaiValue?>(), It.IsAny<ulong?>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Fact]
        public async Task GetGlobalValidPostageBatchesRefusesWhenNoNodeIsAlive()
        {
            // Setup.
            nodeA.Status.FailedHeartbeatAttempt(["Node is not ready"], DateTime.UtcNow);
            nodeB.Status.FailedHeartbeatAttempt(["Node is not ready"], DateTime.UtcNow);
            SelectNodesInOrder("getGlobalPostageBatches");

            // Action.
            var exception = await Assert.ThrowsAsync<BeeNodeUnavailableException>(
                service.GetGlobalValidPostageBatchesAsync);

            // Assert.
            Assert.Contains("not alive", exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task GetOwnedPostageBatchesReportsBatchesOfNotAliveNodeFromCache()
        {
            // Setup.
            nodeB.Status.FailedHeartbeatAttempt(["Node is not ready"], DateTime.UtcNow);
            nodeAClientMock.Setup(c => c.GetOwnedPostageBatchesAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync([NewLivePostageBatchResponse(BatchOnNodeAId, isUsable: true)]);
            postageBatchesCache.Add(NewPostageBatchCache(BatchOnNodeAId, NodeAId));
            postageBatchesCache.Add(NewPostageBatchCache(BatchOnNodeBId, NodeBId));

            // Action.
            var result = (await service.GetOwnedPostageBatchesAsync()).ToArray();

            // Assert.
            Assert.Equal(2, result.Length);
            var liveBatch = Assert.Single(result, b => b.BatchId == BatchOnNodeAId);
            Assert.Null(liveBatch.Error);
            Assert.True(liveBatch.IsUsable);
            var degradedBatch = Assert.Single(result, b => b.BatchId == BatchOnNodeBId);
            AssertDegradedFromCache(degradedBatch, "Node is not ready");
            nodeBClientMock.Verify(c => c.GetOwnedPostageBatchesAsync(It.IsAny<CancellationToken>()), Times.Never);
        }

        [Theory, MemberData(nameof(NodeFailureTests))]
        public async Task GetOwnedPostageBatchesReportsBatchesOfFailingNodeFromCache(
            Exception exception,
            string expectedError)
        {
            // Setup.
            nodeAClientMock.Setup(c => c.GetOwnedPostageBatchesAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync([NewLivePostageBatchResponse(BatchOnNodeAId, isUsable: true)]);
            nodeBClientMock.Setup(c => c.GetOwnedPostageBatchesAsync(It.IsAny<CancellationToken>()))
                .ThrowsAsync(exception);
            postageBatchesCache.Add(NewPostageBatchCache(BatchOnNodeAId, NodeAId));
            postageBatchesCache.Add(NewPostageBatchCache(BatchOnNodeBId, NodeBId));

            // Action.
            var result = (await service.GetOwnedPostageBatchesAsync()).ToArray();

            // Assert.
            Assert.Equal(2, result.Length);
            Assert.Null(Assert.Single(result, b => b.BatchId == BatchOnNodeAId).Error);
            AssertDegradedFromCache(Assert.Single(result, b => b.BatchId == BatchOnNodeBId), expectedError);
        }

        [Fact]
        public async Task StoreStampedChunksCountsTheStampsInTheBucketsThenCreatesThemInBoundedBatches()
        {
            // Setup.
            //an upload that stamped one chunk more than a batch of stamps, each chunk in a bucket of its own
            var batchCache = new PostageBatchCache(BatchOnNodeAId, new uint[PostageBuckets.BucketsSize], 20, true, NodeAId);
            using var postageBuckets = new PostageBuckets(batchCache.Buckets.ToArray());
            var stamper = NewPostageStamper(batchCache, postageBuckets);
            var stampedHashes = Enumerable.Range(0, PostageBatchService.StampsCreationBatchSize + 1)
                .Select(i => (SwarmHash)(i.ToString("x4", CultureInfo.InvariantCulture) + new string('0', 60)))
                .ToList();
            foreach (var hash in stampedHashes)
                stamper.Stamp(hash);

            //the writes on the db and the scopes of transient models they run in, in their order
            List<string> dbWrites = [];
            dbContextMock.Setup(c => c.StartTransientModelsScope())
                .Returns(() =>
                {
                    dbWrites.Add("scope starts");
                    var scopeMock = new Mock<IDisposable>();
                    scopeMock.Setup(s => s.Dispose()).Callback(() => dbWrites.Add("scope ends"));
                    return scopeMock.Object;
                });
            List<PostageStamp[]> createdBatches = [];
            var postageStampsMock = new Mock<IRepository<PostageStamp, string>>();
            postageStampsMock.Setup(r => r.CreateAsync(It.IsAny<IEnumerable<PostageStamp>>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<PostageStamp> stamps, CancellationToken _) =>
                {
                    dbWrites.Add("stamps");
                    createdBatches.Add(stamps.ToArray());
                    return Task.CompletedTask;
                });
            dbContextMock.Setup(c => c.PostageStamps).Returns(postageStampsMock.Object);
            Mock.Get(dbContextMock.Object.PostageBatchesCache)
                .Setup(r => r.TryFindOneAndUpdateAsync(
                    It.IsAny<FilterDefinition<PostageBatchCache>>(),
                    It.IsAny<UpdateDefinition<PostageBatchCache>>(),
                    It.IsAny<FindOneAndUpdateOptions<PostageBatchCache>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    dbWrites.Add("buckets");
                    return Task.FromResult<PostageBatchCache?>(batchCache);
                });

            // Action.
            await service.StoreStampedChunksAsync(batchCache, [], stamper);

            // Assert.
            //the buckets count the stamps before any of them is created: a failure among the batches leaves no stamp
            //out of the count. Each batch leaves the db context before the next one
            Assert.Equal(
                [
                    "buckets",
                    "scope starts", "stamps", "scope ends",
                    "scope starts", "stamps", "scope ends"
                ],
                dbWrites);
            //no creation takes more stamps than a batch
            Assert.All(createdBatches, stamps => Assert.InRange(stamps.Length, 1, PostageBatchService.StampsCreationBatchSize));
            //together they create the stamp of every chunk once, on the batch
            var createdStamps = createdBatches.SelectMany(stamps => stamps).ToList();
            Assert.Equal(stampedHashes.Count, createdStamps.Count);
            Assert.Equal(stampedHashes.ToHashSet(), createdStamps.Select(s => s.ChunkHash).ToHashSet());
            Assert.All(createdStamps, s => Assert.Equal(BatchOnNodeAId, s.BatchId));
        }

        [Fact]
        public async Task StoreStampedChunksCreatesTheStampsLeftWhenConcurrentUploadsKeepStampingItsChunks()
        {
            // Setup.
            //an upload that stamped five chunks, each in the bucket of its index, on a batch with no stamp at its start
            var batchCache = new PostageBatchCache(BatchOnNodeAId, new uint[PostageBuckets.BucketsSize], 20, true, NodeAId);
            using var postageBuckets = new PostageBuckets(batchCache.Buckets.ToArray());
            var stamper = NewPostageStamper(batchCache, postageBuckets);
            var stampedHashes = Enumerable.Range(0, 5)
                .Select(i => (SwarmHash)(i.ToString("x4", CultureInfo.InvariantCulture) + new string('0', 60)))
                .ToList();
            foreach (var hash in stampedHashes)
                stamper.Stamp(hash);

            //two concurrent uploads stamp one of those chunks each, counting its slot first as every upload does: one
            //right before the stamps are created, the other once the stamps held were read, before the creation of
            //the ones left. Another chunk has a stamp on another batch, which is not a stamp held on this one
            var postageStamps = new InMemoryPostageStamps();
            var otherBatchStamp = new PostageStamp(BatchOnNodeBId, stampedHashes[4], 4, 0);
            postageStamps.Create([otherBatchStamp]);
            var concurrentStamps = stampedHashes.Take(2)
                .Select((hash, i) => new PostageStamp(BatchOnNodeAId, hash, (ushort)i, 0))
                .ToList();
            var nextConcurrentStamps = new Queue<PostageStamp>(concurrentStamps);
            postageStamps.RepositoryMock.Setup(r => r.CreateAsync(It.IsAny<IEnumerable<PostageStamp>>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<PostageStamp> stamps, CancellationToken _) =>
                {
                    if (nextConcurrentStamps.TryDequeue(out var concurrentStamp))
                    {
                        InMemoryUpdate.Apply(
                            Builders<PostageBatchCache>.Update.Inc($"{nameof(PostageBatchCache.Buckets)}.{concurrentStamp.BucketId}", 1u),
                            [batchCache]);
                        postageStamps.Create([concurrentStamp]);
                    }
                    postageStamps.Create(stamps);
                    return Task.CompletedTask;
                });
            dbContextMock.Setup(c => c.PostageStamps).Returns(postageStamps.RepositoryMock.Object);
            Mock.Get(dbContextMock.Object.PostageBatchesCache)
                .Setup(r => r.TryFindOneAndUpdateAsync(
                    It.IsAny<FilterDefinition<PostageBatchCache>>(),
                    It.IsAny<UpdateDefinition<PostageBatchCache>>(),
                    It.IsAny<FindOneAndUpdateOptions<PostageBatchCache>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync((
                    FilterDefinition<PostageBatchCache> _,
                    UpdateDefinition<PostageBatchCache> update,
                    FindOneAndUpdateOptions<PostageBatchCache> _,
                    CancellationToken _) =>
                {
                    InMemoryUpdate.Apply(update, [batchCache]);
                    return batchCache;
                });

            // Action.
            await service.StoreStampedChunksAsync(batchCache, [], stamper);

            // Assert.
            //every chunk has one stamp: the ones of the concurrent uploads as they created them, the others created
            //at the third attempt
            Assert.Equal(
                stampedHashes,
                postageStamps.Stamps.Where(s => s.BatchId == BatchOnNodeAId).Select(s => s.ChunkHash).Order());
            Assert.All(concurrentStamps, s => Assert.Contains(s, postageStamps.Stamps));
            Assert.Contains(otherBatchStamp, postageStamps.Stamps);
            //and the buckets count one slot for each stamp, the ones found held at either attempt given back
            Assert.All(stampedHashes, (_, i) => Assert.Equal(1u, batchCache.Buckets.ElementAt(i)));
            Assert.Equal(stampedHashes.Count, batchCache.Buckets.Sum(b => (long)b));
        }

        [Fact]
        public async Task StoreStampedChunksThrowsTheRefusalNoStampHeldExplains()
        {
            // Setup.
            var batchCache = new PostageBatchCache(BatchOnNodeAId, new uint[PostageBuckets.BucketsSize], 20, true, NodeAId);
            using var postageBuckets = new PostageBuckets(batchCache.Buckets.ToArray());
            var stamper = NewPostageStamper(batchCache, postageBuckets);
            stamper.Stamp(SwarmHash.Zero);

            //the db refuses the stamp with a duplicate key, while its chunk has no stamp on the batch
            var refusal = MongoExceptions.DuplicateKeyOnInsert("postageStamps");
            var postageStamps = new InMemoryPostageStamps();
            postageStamps.RepositoryMock.SetupSequence(r => r.CreateAsync(It.IsAny<IEnumerable<PostageStamp>>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(refusal);
            dbContextMock.Setup(c => c.PostageStamps).Returns(postageStamps.RepositoryMock.Object);

            // Action.
            var exception = await Assert.ThrowsAsync<MongoWriteException>(() =>
                service.StoreStampedChunksAsync(batchCache, [], stamper));

            // Assert.
            //thrown at once: the same creation would be refused again, with no end
            Assert.Same(refusal, exception);
            postageStamps.RepositoryMock.Verify(
                r => r.CreateAsync(It.IsAny<IEnumerable<PostageStamp>>(), It.IsAny<CancellationToken>()),
                Times.Once);
        }

        [Fact]
        public async Task TopUpPostageBatchRefusesBatchWithUnregisteredOwnerNodeAsUnavailable()
        {
            // Setup.
            postageBatchesCache.Add(NewPostageBatchCache(BatchOnNodeAId, "nodeGone"));

            // Action.
            var exception = await Assert.ThrowsAsync<BeeNodeUnavailableException>(() =>
                service.TopUpPostageBatchAsync(BatchOnNodeAId, BzzValue.FromPlurDecimal(1), null, null));

            // Assert.
            Assert.Contains("nodeGone", exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task TopUpPostageBatchRefusesUnknownBatchAsBatchNotFound()
        {
            // Action.
            var exception = await Assert.ThrowsAsync<PostageBatchNotFoundException>(() =>
                service.TopUpPostageBatchAsync(BatchOnNodeAId, BzzValue.FromPlurDecimal(1), null, null));

            // Assert.
            Assert.Contains(BatchOnNodeAId.ToString(), exception.Message, StringComparison.Ordinal);
            nodeAClientMock.Verify(c => c.TopUpPostageBatchAsync(
                It.IsAny<PostageBatchId>(), It.IsAny<BzzValue>(), It.IsAny<XDaiValue?>(), It.IsAny<ulong?>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Fact]
        public async Task TryGetPostageBatchDetailsDoesNotAskNotAliveOwnerNode()
        {
            // Setup.
            nodeB.Status.FailedHeartbeatAttempt(["Node is not ready"], DateTime.UtcNow);
            postageBatchesCache.Add(NewPostageBatchCache(BatchOnNodeBId, NodeBId));

            // Action.
            var result = await service.TryGetPostageBatchDetailsAsync(BatchOnNodeBId);

            // Assert.
            Assert.NotNull(result);
            AssertDegradedFromCache(result, "Node is not ready");
            nodeBClientMock.Verify(c => c.GetPostageBatchAsync(It.IsAny<PostageBatchId>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task TryGetPostageBatchDetailsReturnsNullOnNotFoundAnswer()
        {
            // Setup.
            nodeBClientMock.Setup(c => c.GetPostageBatchAsync(BatchOnNodeBId, It.IsAny<CancellationToken>()))
                .ThrowsAsync(NewApiException(404, """{"code":404,"message":"issuer does not exist"}"""));
            postageBatchesCache.Add(NewPostageBatchCache(BatchOnNodeBId, NodeBId));

            // Action.
            var result = await service.TryGetPostageBatchDetailsAsync(BatchOnNodeBId);

            // Assert.
            Assert.Null(result);
        }

        [Theory, MemberData(nameof(NodeFailureTests))]
        public async Task TryGetPostageBatchDetailsReportsFailingOwnerNodeFromCache(
            Exception exception,
            string expectedError)
        {
            // Setup.
            nodeBClientMock.Setup(c => c.GetPostageBatchAsync(BatchOnNodeBId, It.IsAny<CancellationToken>()))
                .ThrowsAsync(exception);
            postageBatchesCache.Add(NewPostageBatchCache(BatchOnNodeBId, NodeBId));

            // Action.
            var result = await service.TryGetPostageBatchDetailsAsync(BatchOnNodeBId);

            // Assert.
            Assert.NotNull(result);
            AssertDegradedFromCache(result, expectedError);
        }

        [Fact]
        public async Task TryGetPostageBatchDetailsReturnsLiveDetails()
        {
            // Setup.
            nodeBClientMock.Setup(c => c.GetPostageBatchAsync(BatchOnNodeBId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(NewLivePostageBatchResponse(BatchOnNodeBId, isUsable: true));
            postageBatchesCache.Add(NewPostageBatchCache(BatchOnNodeBId, NodeBId));

            // Action.
            var result = await service.TryGetPostageBatchDetailsAsync(BatchOnNodeBId);

            // Assert.
            Assert.NotNull(result);
            Assert.Equal(BzzValue.FromPlurDecimal(1_000_000), result.Amount);
            Assert.Equal(BatchOnNodeBId, result.BatchId);
            Assert.Equal(42ul, result.BlockNumber);
            Assert.Equal(22, result.Depth);
            Assert.Null(result.Error);
            Assert.True(result.Exists);
            Assert.False(result.IsImmutable);
            Assert.True(result.IsUsable);
            Assert.Equal("live", result.Label);
            Assert.Equal(TimeSpan.FromDays(1), result.Ttl);
            Assert.Equal(3u, result.Utilization);
        }

        [Fact]
        public async Task TryGetPostageBatchDetailsReturnsNullWithUnknownBatch()
        {
            // Action.
            var result = await service.TryGetPostageBatchDetailsAsync(BatchOnNodeBId);

            // Assert.
            Assert.Null(result);
        }

        [Fact]
        public async Task VerifyPostageBatchUsableAcceptsUsableBatch()
        {
            // Setup.
            var postageBatchCache = NewPostageBatchCache(BatchOnNodeBId, NodeBId);
            nodeBClientMock.Setup(c => c.GetPostageBatchAsync(BatchOnNodeBId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(NewLivePostageBatchResponse(BatchOnNodeBId, isUsable: true));

            // Action.
            await service.VerifyPostageBatchUsableAsync(postageBatchCache);

            // Assert.
            nodeBClientMock.Verify(c => c.GetPostageBatchAsync(BatchOnNodeBId, It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task VerifyPostageBatchUsableCountsTheRefusalsByOwnerNodeAndReason()
        {
            // Setup.
            //the counters are shared by the tests of this class only, which run one at a time
            string[] series =
            [
                "beehive_postage_batch_usable_check_failures_total{node=\"nodeB\",reason=\"node_unavailable\"}",
                "beehive_postage_batch_usable_check_failures_total{node=\"nodeB\",reason=\"not_found\"}",
                "beehive_postage_batch_usable_check_failures_total{node=\"nodeB\",reason=\"not_usable\"}",
                "beehive_postage_batch_usable_check_failures_total{node=\"nodeGone\",reason=\"node_unavailable\"}"
            ];
            var countersBefore = await ReadCountersAsync(series);
            var batchOnNodeB = NewPostageBatchCache(BatchOnNodeBId, NodeBId);
            nodeBClientMock.SetupSequence(c => c.GetPostageBatchAsync(BatchOnNodeBId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(NewLivePostageBatchResponse(BatchOnNodeBId, isUsable: true))
                .ThrowsAsync(NewApiException(404, """{"code":404,"message":"issuer does not exist"}"""))
                .ReturnsAsync(NewLivePostageBatchResponse(BatchOnNodeBId, isUsable: false))
                .ThrowsAsync(new HttpRequestException("Connection refused"));

            // Action.
            await service.VerifyPostageBatchUsableAsync(batchOnNodeB); //usable: no refusal
            await Assert.ThrowsAsync<PostageBatchNotFoundException>(() => service.VerifyPostageBatchUsableAsync(batchOnNodeB));
            await Assert.ThrowsAsync<PostageBatchNotUsableException>(() => service.VerifyPostageBatchUsableAsync(batchOnNodeB));
            await Assert.ThrowsAsync<BeeNodeUnavailableException>(() => service.VerifyPostageBatchUsableAsync(batchOnNodeB));
            nodeB.Status.FailedHeartbeatAttempt(["Node is not ready"], DateTime.UtcNow);
            await Assert.ThrowsAsync<BeeNodeUnavailableException>(() => service.VerifyPostageBatchUsableAsync(batchOnNodeB));
            await Assert.ThrowsAsync<BeeNodeUnavailableException>(() =>
                service.VerifyPostageBatchUsableAsync(NewPostageBatchCache(BatchOnNodeAId, "nodeGone"))); //not registered

            // Assert.
            var countersAfter = await ReadCountersAsync(series);
            Assert.Equal(
                [2, 1, 1, 1],
                countersAfter.Zip(countersBefore, (after, before) => after - before));
        }

        [Fact]
        public async Task VerifyPostageBatchUsableRefusesBatchNotFoundOnOwnerNode()
        {
            // Setup.
            var postageBatchCache = NewPostageBatchCache(BatchOnNodeBId, NodeBId);
            nodeBClientMock.Setup(c => c.GetPostageBatchAsync(BatchOnNodeBId, It.IsAny<CancellationToken>()))
                .ThrowsAsync(NewApiException(404, """{"code":404,"message":"issuer does not exist"}"""));

            // Action & assert.
            await Assert.ThrowsAsync<PostageBatchNotFoundException>(
                () => service.VerifyPostageBatchUsableAsync(postageBatchCache));
        }

        [Fact]
        public async Task VerifyPostageBatchUsableRefusesNotAliveOwnerNodeWithItsReason()
        {
            // Setup.
            var postageBatchCache = NewPostageBatchCache(BatchOnNodeBId, NodeBId);
            nodeB.Status.FailedHeartbeatAttempt(["Node is not ready"], DateTime.UtcNow);

            // Action & assert.
            var exception = await Assert.ThrowsAsync<BeeNodeUnavailableException>(
                () => service.VerifyPostageBatchUsableAsync(postageBatchCache));
            Assert.Equal("Node is not ready", exception.Message);
            nodeBClientMock.Verify(c => c.GetPostageBatchAsync(It.IsAny<PostageBatchId>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task VerifyPostageBatchUsableRefusesNotUsableBatch()
        {
            // Setup.
            var postageBatchCache = NewPostageBatchCache(BatchOnNodeBId, NodeBId);
            nodeBClientMock.Setup(c => c.GetPostageBatchAsync(BatchOnNodeBId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(NewLivePostageBatchResponse(BatchOnNodeBId, isUsable: false));

            // Action & assert.
            await Assert.ThrowsAsync<PostageBatchNotUsableException>(
                () => service.VerifyPostageBatchUsableAsync(postageBatchCache));
        }

        [Theory, MemberData(nameof(NodeFailureTests))]
        public async Task VerifyPostageBatchUsableReportsFailingOwnerNodeReason(
            Exception exception,
            string expectedError)
        {
            // Setup.
            var postageBatchCache = NewPostageBatchCache(BatchOnNodeBId, NodeBId);
            nodeBClientMock.Setup(c => c.GetPostageBatchAsync(BatchOnNodeBId, It.IsAny<CancellationToken>()))
                .ThrowsAsync(exception);

            // Action & assert.
            var result = await Assert.ThrowsAsync<BeeNodeUnavailableException>(
                () => service.VerifyPostageBatchUsableAsync(postageBatchCache));
            Assert.Equal(expectedError, result.Message);
        }

        // Helpers.
        /// <summary>
        /// The live manager selects in the context the first alive node, in order, that the predicate of the caller
        /// accepts, if any, as its round robin does on its first selection
        /// </summary>
        private void SelectNodesInOrder(string selectionContext) =>
            beeNodeLiveManagerMock.Setup(m => m.TrySelectHealthyNodeAsync(
                    BeeNodeSelectionMode.RoundRobin,
                    selectionContext,
                    It.IsAny<Func<BeeNodeLiveInstance, Task<bool>>?>()))
                .Returns(async (BeeNodeSelectionMode _, string? _, Func<BeeNodeLiveInstance, Task<bool>>? isValid) =>
                {
                    foreach (var node in new[] { nodeA, nodeB })
                        if (node.Status.IsAlive && (isValid is null || await isValid(node)))
                            return node;
                    return null;
                });

        private static void AssertDegradedFromCache(PostageBatchResult details, string expectedError)
        {
            Assert.Null(details.Amount);
            Assert.Null(details.BlockNumber);
            Assert.Equal(20, details.Depth);
            Assert.Equal(expectedError, details.Error);
            Assert.Null(details.Exists);
            Assert.True(details.IsImmutable);
            Assert.False(details.IsUsable);
            Assert.Equal("", details.Label);
            Assert.Null(details.Ttl);
            Assert.Equal(7u, details.Utilization);
        }

        private static SwarmSdkApiException NewApiException(int statusCode, string responseBody) =>
            new(
                $"The HTTP status code of the response was not expected ({statusCode}).",
                statusCode,
                responseBody,
                new Dictionary<string, IEnumerable<string>>(),
                null);

        private static PostageBatchResponse NewLivePostageBatchResponse(PostageBatchId batchId, bool isUsable) =>
            new(new PostageBatch(
                id: batchId,
                amount: BzzValue.FromPlurDecimal(1_000_000),
                blockNumber: 42,
                depth: 22,
                exists: true,
                isImmutable: false,
                isUsable: isUsable,
                label: "live",
                ttl: TimeSpan.FromDays(1),
                utilization: 3), null);

        private static PostageBatchCache NewPostageBatchCache(PostageBatchId batchId, string ownerNodeId)
        {
            var buckets = new uint[PostageBuckets.BucketsSize];
            buckets[5] = 7; //the fullest bucket gives the utilization
            buckets[6] = 2;
            return new PostageBatchCache(batchId, buckets, 20, true, ownerNodeId);
        }

        /// <summary>
        /// The stamper of an upload on the cached batch, issuing its stamps on the buckets given
        /// </summary>
        private static PostageStamper NewPostageStamper(PostageBatchCache batchCache, PostageBuckets postageBuckets) =>
            new(
                new FakeSigner(),
                new PostageStampIssuer(
                    new PostageBatch(
                        id: batchCache.BatchId,
                        amount: 0,
                        blockNumber: 0,
                        depth: batchCache.Depth,
                        exists: true,
                        isImmutable: batchCache.IsImmutable,
                        isUsable: true,
                        label: null,
                        ttl: TimeSpan.FromDays(3650),
                        utilization: 0),
                    null,
                    postageBuckets),
                new MemoryStampStore());

        private static async Task<double[]> ReadCountersAsync(params string[] series)
        {
            var samples = await MetricSamples.ScrapeAsync(Prometheus.Metrics.DefaultRegistry);
            return [.. series.Select(s => samples.GetValueOrDefault(s))];
        }
    }
}
