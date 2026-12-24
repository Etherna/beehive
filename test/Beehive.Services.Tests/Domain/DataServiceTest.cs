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
using Etherna.Beehive.Services.Helpers;
using Etherna.Beehive.Services.Utilities;
using Etherna.MongoDB.Driver;
using Etherna.Scrinium.Core.Repositories;
using Etherna.Scrinium.Core.Serialization.Modifiers;
using Etherna.SwarmSdk.Exceptions;
using Etherna.SwarmSdk.Hashing;
using Etherna.SwarmSdk.Hashing.Postage;
using Etherna.SwarmSdk.Hashing.Signer;
using Etherna.SwarmSdk.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Etherna.Beehive.Services.Domain
{
    public class DataServiceTest
    {
        // Consts.
        private const string NodeId = "nodeA";
        private const string PrivateKeyHex = "0x4f3edf983ac636a65a842ce7c78d9aa706d3b113bce9c46f30d7d21715b23b1d";
        private static readonly PostageBatchId BatchId = "aa00000000000000000000000000000000000000000000000000000000000001";
        private static readonly PostageBatchId UnknownBatchId = "aa00000000000000000000000000000000000000000000000000000000000002";

        // Fields.
        private readonly List<FakeResourceLockLease> batchLeases = [];
        private readonly Mock<IRepository<PushingChunkRef, string>> chunkPushQueueMock = new();
        private readonly InMemoryBeehiveDb db = new();
        private readonly CapturingLogger<DataService> logger = new();
        private readonly Mock<IPinService> pinServiceMock = new();
        private readonly PostageBatchCache postageBatchCache = new(BatchId, new uint[PostageBuckets.BucketsSize], 17, false, NodeId);
        private readonly Mock<IRepository<PostageBatchCache, string>> postageBatchesCacheMock = new();
        private readonly Mock<IPostageBatchService> postageBatchServiceMock = new();
        private readonly InMemoryPostageStamps postageStamps = new();
        private readonly Mock<IPushChunksSignaler> pushChunksSignalerMock = new();
        private readonly DataService service;

        // Constructor.
        public DataServiceTest()
        {
            // A batch cache knowing one batch, free to lock and usable on its node: an upload on it reaches the chunk store.
            // Each lookup answers its own copy of the batch, as a document read from the db: an update of the stored
            // one doesn't change the batch an upload read at its start.
            postageBatchesCacheMock.Setup(r => r.TryFindOneAsync(
                    It.IsAny<Expression<Func<PostageBatchCache, bool>>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync((Expression<Func<PostageBatchCache, bool>> predicate, CancellationToken _) =>
                    new[]
                    {
                        new PostageBatchCache(
                            postageBatchCache.BatchId,
                            postageBatchCache.Buckets.ToArray(),
                            postageBatchCache.Depth,
                            postageBatchCache.IsImmutable,
                            postageBatchCache.OwnerNodeId)
                    }.AsQueryable().FirstOrDefault(predicate));
            db.DbContextMock.Setup(c => c.ChunkPushQueue).Returns(chunkPushQueueMock.Object);
            db.DbContextMock.Setup(c => c.PostageBatchesCache).Returns(postageBatchesCacheMock.Object);
            db.DbContextMock.Setup(c => c.PostageStamps).Returns(postageStamps.RepositoryMock.Object);

            // The batch lock is granted: the lookup runs inside it.
            postageBatchServiceMock.Setup(s => s.AcquireLockAsync(It.IsAny<PostageBatchId>(), It.IsAny<bool>()))
                .ReturnsAsync(() =>
                {
                    var lease = new FakeResourceLockLease();
                    batchLeases.Add(lease);
                    return lease;
                });

            service = new DataService(
                new Mock<IBeeNodeLiveManager>().Object,
                db.DbContext,
                logger,
                pinServiceMock.Object,
                postageBatchServiceMock.Object,
                pushChunksSignalerMock.Object,
                new Mock<ISerializerModifierAccessor>().Object);
        }

        // Tests.

        [Fact]
        public async Task UploadFailingAnswersItsFailureWhenItsPinCannotBeDeletedEither()
        {
            // Setup.
            //the db refuses the chunks, and the delete of the pin
            var dbFailure = new MongoException("db down");
            db.SwarmChunksMock.Setup(r => r.CreateAsync(It.IsAny<IEnumerable<Chunk>>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(dbFailure);
            db.ChunkPinsMock.Setup(r => r.DeleteAsync(
                    It.IsAny<ChunkPin>(),
                    It.IsAny<FilterDefinition<ChunkPin>[]?>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new MongoException("still down"));

            // Action.
            var exception = await Assert.ThrowsAsync<MongoException>(() => UploadPinnedAsync(NewChunk()));

            // Assert.
            Assert.Same(dbFailure, exception); //the failure of the upload, not the one of the delete
            var pin = Assert.Single(db.ChunkPins); //left without a reference, and logged
            Assert.Contains(logger.Events, e =>
                e.Level == LogLevel.Warning &&
                e.EventName == "UploadPinNotDeleted" &&
                e.Message.Contains(pin.Id, StringComparison.Ordinal));
        }

        [Fact]
        public async Task UploadFailingWhileChunkingAnswersItsFailureAndWritesNoChunk()
        {
            // Setup.
            //the db refuses the chunks: a write of them would answer its own failure
            db.SwarmChunksMock.Setup(r => r.CreateAsync(It.IsAny<IEnumerable<Chunk>>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new MongoException("db down"));
            var chunkingFailure = new PostageBucketFullException(BatchId, 0);

            // Action.
            //the chunking stores a chunk, left in the saving buffer, and fails on the next one
            var exception = await Assert.ThrowsAsync<PostageBucketFullException>(() => service.UploadAsync(
                BatchId,
                null,
                false,
                true,
                async (chunkStore, postageStamper, cancellationToken) =>
                {
                    var chunk = NewChunk();
                    postageStamper.Stamp(chunk.Hash);
                    await chunkStore.AddAsync(chunk, cancellationToken);
                    throw chunkingFailure;
                }));

            // Assert.
            Assert.Same(chunkingFailure, exception);
            //the buffered chunk is never written: nothing would record it on the batch, nor push it
            db.SwarmChunksMock.Verify(
                r => r.CreateAsync(It.IsAny<IEnumerable<Chunk>>(), It.IsAny<CancellationToken>()),
                Times.Never);
            Assert.True(Assert.Single(batchLeases).IsReleased);
        }

        [Fact]
        public async Task UploadFailsAtTheRefusedWriteWithoutQueueingNorPinning()
        {
            // Setup.
            //the db refuses the chunks
            var dbFailure = new MongoException("db down");
            db.SwarmChunksMock.Setup(r => r.CreateAsync(It.IsAny<IEnumerable<Chunk>>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(dbFailure);

            // Action.
            var exception = await Assert.ThrowsAsync<MongoException>(() => service.UploadAsync(
                BatchId,
                null,
                false,
                true,
                async (chunkStore, postageStamper, cancellationToken) =>
                {
                    var bmt = new SwarmChunkBmt();
                    var spanData = SwarmCac.BuildFromData(SwarmHash.Zero, Enumerable.Range(0, 42).Select(i => (byte)i).ToArray()).SpanData;
                    var chunk = new SwarmCac(bmt.Hash(spanData), spanData);

                    postageStamper.Stamp(chunk.Hash);
                    await chunkStore.AddAsync(chunk, cancellationToken);

                    return new SwarmReference(chunk.Hash, null);
                }));

            // Assert.
            Assert.Same(dbFailure, exception);
            //one refused write, the flush of the upload: the store's dispose didn't try it again
            db.SwarmChunksMock.Verify(
                r => r.CreateAsync(It.IsAny<IEnumerable<Chunk>>(), It.IsAny<CancellationToken>()),
                Times.Once);
            //nothing recorded as succeeded: no stamps, no push, and the pin of the upload deleted
            postageBatchServiceMock.Verify(
                s => s.StoreStampedChunksAsync(It.IsAny<PostageBatchCache>(), It.IsAny<HashSet<SwarmHash>>(), It.IsAny<IPostageStamper>()),
                Times.Never);
            chunkPushQueueMock.Verify(
                r => r.CreateAsync(It.IsAny<IEnumerable<PushingChunkRef>>(), It.IsAny<CancellationToken>()),
                Times.Never);
            Assert.Empty(db.ChunkPins);
            db.DbContextMock.Verify(c => c.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
            //the batch lock taken by the upload is released with its failure
            Assert.True(Assert.Single(batchLeases).IsReleased);
        }

        [Fact]
        public async Task UploadGivesItsPinTheReferenceWhenTheReferenceHasNone()
        {
            // Setup.
            var chunk = NewChunk();

            // Action.
            var reference = await UploadPinnedAsync(chunk);

            // Assert.
            var pin = Assert.Single(db.ChunkPins);
            Assert.Equal(reference, pin.Reference);
            Assert.Equal(ChunkPinState.Succeeded, pin.State);
            Assert.Equal(1, pin.TotPinnedChunks);
            Assert.Equal([pin], Assert.Single(db.SwarmChunks).Pins);
            db.ChunkPinsMock.Verify(
                r => r.DeleteAsync(It.IsAny<ChunkPin>(), It.IsAny<FilterDefinition<ChunkPin>[]?>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Fact]
        public async Task UploadKeepsThePinCreatedMeanwhileWhenTheUniqueIndexRefusesItsOwn()
        {
            // Setup.
            //a concurrent pinning of the same content gives the reference its pin while this upload runs: the unique
            //index refuses the reference to the pin of the upload
            var chunk = NewChunk();
            var concurrentPin = new ChunkPin(new SwarmReference(chunk.Hash, null));
            concurrentPin.UpdateProcessed([], 1);
            db.DbContextMock.Setup(c => c.SaveChangesAsync(It.IsAny<CancellationToken>()))
                .Callback(() => db.AddPin(concurrentPin))
                .ThrowsAsync(MongoExceptions.DuplicateKeyOnUpdate("chunkPins"));

            // Action.
            var reference = await UploadPinnedAsync(chunk);

            // Assert.
            //the upload succeeds, and the reference keeps the one pin it has
            Assert.Equal(concurrentPin.Reference, reference);
            Assert.Equal([concurrentPin], db.ChunkPins);
            pinServiceMock.Verify(s => s.TryEnqueuePinChunksAsync(It.IsAny<string>()), Times.Never);
        }

        [Theory]
        [InlineData(ChunkPinState.Incomplete)]
        [InlineData(ChunkPinState.Succeeded)]
        [InlineData(ChunkPinState.Unprocessed)]
        public async Task UploadOfAReferencePinnedAlreadyKeepsItsPinAndDeletesItsOwn(ChunkPinState pinState)
        {
            // Setup.
            var chunk = NewChunk();
            var referencePin = new ChunkPin(new SwarmReference(chunk.Hash, null));
            if (pinState == ChunkPinState.Incomplete)
                referencePin.UpdateProcessed([chunk.Hash], 0);
            else if (pinState == ChunkPinState.Succeeded)
                referencePin.UpdateProcessed([], 1);
            db.AddPin(referencePin);
            pinServiceMock.Setup(s => s.TryEnqueuePinChunksAsync(referencePin.Id)).ReturnsAsync(true);

            // Action.
            await UploadPinnedAsync(chunk);

            // Assert.
            //the reference keeps its pin, as it was, and the pin of the upload is deleted
            Assert.Equal([referencePin], db.ChunkPins);
            Assert.Equal(pinState, referencePin.State);
            //a pin not succeeded is pinned again in background, finding its content on the db
            pinServiceMock.Verify(
                s => s.TryEnqueuePinChunksAsync(referencePin.Id),
                pinState == ChunkPinState.Succeeded ? Times.Never() : Times.Once());
        }

        [Fact]
        public async Task UploadOnABatchUnknownToBeehiveIsRefusedAsBatchNotFound()
        {
            // Setup.
            var chunkingInvoked = false;

            // Action.
            var exception = await Assert.ThrowsAsync<PostageBatchNotFoundException>(() => service.UploadAsync(
                UnknownBatchId,
                null,
                false,
                false,
                (_, _, _) =>
                {
                    chunkingInvoked = true;
                    return Task.FromResult(new SwarmReference(SwarmHash.Zero, null));
                }));

            // Assert.
            Assert.Contains(UnknownBatchId.ToString(), exception.Message, StringComparison.Ordinal);
            Assert.False(chunkingInvoked); //refused before anything is stored
        }

        [Fact]
        public async Task UploadOnABatchWhoseLockWasLostMeanwhileRecordsNothing()
        {
            // Action.
            //the lease of the batch is lost while the content is chunked
            var exception = await Assert.ThrowsAsync<ResourceLockException>(() => service.UploadAsync(
                BatchId,
                null,
                false,
                true,
                (_, _, _) =>
                {
                    batchLeases.Single().Lose();
                    return Task.FromResult(new SwarmReference(SwarmHash.Zero, null));
                }));

            // Assert.
            Assert.Contains(BatchId.ToString(), exception.Message, StringComparison.Ordinal);
            //nothing recorded on the batch: no stamps, no push, and the pin of the upload deleted
            postageBatchServiceMock.Verify(
                s => s.StoreStampedChunksAsync(It.IsAny<PostageBatchCache>(), It.IsAny<HashSet<SwarmHash>>(), It.IsAny<IPostageStamper>()),
                Times.Never);
            chunkPushQueueMock.Verify(
                r => r.CreateAsync(It.IsAny<IEnumerable<PushingChunkRef>>(), It.IsAny<CancellationToken>()),
                Times.Never);
            Assert.Empty(db.ChunkPins);
            db.DbContextMock.Verify(c => c.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
            Assert.True(Assert.Single(batchLeases).IsReleased);
        }

        [Fact]
        public async Task UploadQueuesItsSingleOwnerChunksAsSuch()
        {
            // Setup.
            List<PushingChunkRef> queuedRefs = [];
            chunkPushQueueMock.Setup(r => r.CreateAsync(It.IsAny<IEnumerable<PushingChunkRef>>(), It.IsAny<CancellationToken>()))
                .Callback((IEnumerable<PushingChunkRef> refs, CancellationToken _) => queuedRefs.AddRange(refs))
                .Returns(Task.CompletedTask);
            var signer = new PrivateKeySigner(new EthPrivateKey(PrivateKeyHex));
            var spanData = SwarmCac.BuildFromData(SwarmHash.Zero, Enumerable.Range(0, 42).Select(i => (byte)i).ToArray()).SpanData;
            var cac = new SwarmCac(new SwarmChunkBmt().Hash(spanData), spanData);
            SwarmSocIdentifier identifier = Enumerable.Range(0, SwarmSocIdentifier.IdentifierSize).Select(i => (byte)i).ToArray();
            var soc = new SwarmSoc(identifier, signer.PublicAddress, cac); //a feed update, wrapping the content chunk
            soc.Sign(signer, new Hasher());

            // Action.
            await service.UploadAsync(
                BatchId,
                null,
                false,
                false,
                async (chunkStore, _, cancellationToken) =>
                {
                    await chunkStore.AddAsync(cac, cancellationToken);
                    await chunkStore.AddAsync(soc, cancellationToken);
                    return new SwarmReference(soc.Hash, null);
                });

            // Assert.
            Assert.Equal(
                new Dictionary<SwarmHash, bool> { [cac.Hash] = false, [soc.Hash] = true },
                queuedRefs.ToDictionary(r => r.Hash, r => r.IsSoc));
        }

        [Fact]
        public async Task UploadQueuesTheRefsOfItsChunksInBoundedBatches()
        {
            // Setup.
            //a content of one chunk more than a batch of refs, and than a write of the chunk store
            var chunksCount = DataService.PushRefsCreationBatchSize + 1;
            List<SwarmHash> uploadedHashes = [];
            List<PushingChunkRef[]> createdBatches = [];

            //the writes of the upload and the scopes of transient models they run in, in their order
            List<string> dbEvents = [];
            db.DbContextMock.Setup(c => c.StartTransientModelsScope())
                .Returns(() =>
                {
                    dbEvents.Add("scope starts");
                    var scopeMock = new Mock<IDisposable>();
                    scopeMock.Setup(s => s.Dispose()).Callback(() => dbEvents.Add("scope ends"));
                    return scopeMock.Object;
                });
            db.SwarmChunksMock.Setup(r => r.CreateAsync(It.IsAny<IEnumerable<Chunk>>(), It.IsAny<CancellationToken>()))
                .Callback(() => dbEvents.Add("chunks"))
                .Returns(Task.CompletedTask);
            postageBatchServiceMock.Setup(s => s.StoreStampedChunksAsync(
                    It.IsAny<PostageBatchCache>(),
                    It.IsAny<HashSet<SwarmHash>>(),
                    It.IsAny<IPostageStamper>()))
                .Callback(() => dbEvents.Add("stamps"))
                .Returns(Task.CompletedTask);
            chunkPushQueueMock.Setup(r => r.CreateAsync(It.IsAny<IEnumerable<PushingChunkRef>>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<PushingChunkRef> refs, CancellationToken _) =>
                {
                    dbEvents.Add("refs");
                    createdBatches.Add(refs.ToArray());
                    return Task.CompletedTask;
                });
            pushChunksSignalerMock.Setup(s => s.Signal())
                .Callback(() => dbEvents.Add("push signaled"));

            // Action.
            await service.UploadAsync(
                BatchId,
                null,
                false,
                false,
                async (chunkStore, _, cancellationToken) =>
                {
                    for (var i = 0; i < chunksCount; i++)
                    {
                        var spanData = SwarmCac.BuildFromData(SwarmHash.Zero, BitConverter.GetBytes(i)).SpanData;
                        var chunk = new SwarmCac(new SwarmChunkBmt().Hash(spanData), spanData);

                        uploadedHashes.Add(chunk.Hash);
                        await chunkStore.AddAsync(chunk, cancellationToken);
                    }

                    return new SwarmReference(uploadedHashes[^1], null);
                });

            // Assert.
            //no creation takes more refs than a batch
            Assert.Equal(2, createdBatches.Count);
            Assert.All(createdBatches, refs => Assert.InRange(refs.Length, 1, DataService.PushRefsCreationBatchSize));
            //together they queue every chunk once, on the batch of the upload
            var queuedRefs = createdBatches.SelectMany(refs => refs).ToList();
            Assert.Equal(chunksCount, queuedRefs.Count);
            Assert.Equal(uploadedHashes.ToHashSet(), queuedRefs.Select(r => r.Hash).ToHashSet());
            Assert.All(queuedRefs, r => Assert.Equal(BatchId, r.BatchId));
            //the chunks of a write leave the db context before the next one, and so does each batch of refs: no
            //creation compares again the models of the ones before it. The push service is signaled as each batch of
            //refs is queued, never before
            Assert.Equal(
                [
                    "scope starts", "chunks", "scope ends",
                    "scope starts", "chunks", "scope ends",
                    "stamps",
                    "scope starts", "refs", "scope ends", "push signaled",
                    "scope starts", "refs", "scope ends", "push signaled"
                ],
                dbEvents);
        }

        [Fact]
        public async Task UploadSharingAChunkWithAConcurrentUploadOfItsBatchSucceedsAndStampsItOnce()
        {
            // Setup.
            //the stamps are recorded by the real service, on a db that refuses a second stamp of a chunk on its batch
            //and applies the updates of the buckets
            var postageBatchService = new PostageBatchService(
                new Mock<IBeeNodeLiveManager>().Object,
                db.DbContext,
                NullLogger<PostageBatchService>.Instance);
            postageBatchServiceMock.Setup(s => s.StoreStampedChunksAsync(
                    It.IsAny<PostageBatchCache>(),
                    It.IsAny<HashSet<SwarmHash>>(),
                    It.IsAny<IPostageStamper>()))
                .Returns(postageBatchService.StoreStampedChunksAsync);
            postageBatchesCacheMock.Setup(r => r.TryFindOneAndUpdateAsync(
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
                    InMemoryUpdate.Apply(update, [postageBatchCache]);
                    return postageBatchCache;
                });
            List<PushingChunkRef> queuedRefs = [];
            chunkPushQueueMock.Setup(r => r.CreateAsync(It.IsAny<IEnumerable<PushingChunkRef>>(), It.IsAny<CancellationToken>()))
                .Callback((IEnumerable<PushingChunkRef> refs, CancellationToken _) => queuedRefs.AddRange(refs))
                .Returns(Task.CompletedTask);
            var sharedChunk = NewChunk(0);
            var firstUploadChunk = NewChunk(1);
            var secondUploadChunk = NewChunk(2);

            // Action.
            //the second upload starts, reading the stamps of the batch, and waits before its chunks: the first one
            //runs whole meanwhile, and records its stamps
            var firstUploadEnded = new TaskCompletionSource();
            var secondUpload = UploadAsync([sharedChunk, secondUploadChunk], firstUploadEnded.Task);
            await UploadAsync([sharedChunk, firstUploadChunk], Task.CompletedTask);
            firstUploadEnded.SetResult();
            await secondUpload;

            // Assert.
            //every chunk has one stamp, the shared one too, and the buckets count one slot for each stamp
            Assert.Equal(
                new[] { sharedChunk.Hash, firstUploadChunk.Hash, secondUploadChunk.Hash }.Select(h => h.ToString()).Order(),
                postageStamps.Stamps.Select(s => s.ChunkHash.ToString()).Order());
            Assert.All(postageStamps.Stamps, s => Assert.Equal(BatchId, s.BatchId));
            Assert.Equal(3L, postageBatchCache.Buckets.Sum(b => (long)b));
            Assert.All(postageStamps.Stamps, s => Assert.Equal(1u, postageBatchCache.Buckets.ElementAt(s.BucketId)));
            //the chunks of both uploads are queued for the push
            Assert.Equal(
                new[] { sharedChunk.Hash, firstUploadChunk.Hash, sharedChunk.Hash, secondUploadChunk.Hash }.Select(h => h.ToString()).Order(),
                queuedRefs.Select(r => r.Hash.ToString()).Order());
        }

        [Fact]
        public async Task UploadStopsItsChunkingAtTheLossOfTheBatchLockAndRecordsNothing()
        {
            // Setup.
            var chunkingEnded = false;

            // Action.
            //the lease of the batch is lost while the content is chunked: the chunking stops at its next chunk on
            //the token it is given, as the pipelines of the sdk do
            var exception = await Assert.ThrowsAsync<ResourceLockException>(() => service.UploadAsync(
                BatchId,
                null,
                false,
                true,
                (_, _, cancellationToken) =>
                {
                    batchLeases.Single().Lose();
                    cancellationToken.ThrowIfCancellationRequested();
                    chunkingEnded = true;
                    return Task.FromResult(new SwarmReference(SwarmHash.Zero, null));
                }));

            // Assert.
            Assert.Contains(BatchId.ToString(), exception.Message, StringComparison.Ordinal);
            Assert.False(chunkingEnded); //stopped where it was, not after the whole content
            //nothing recorded on the batch: no stamps, no push, and the pin of the upload deleted
            postageBatchServiceMock.Verify(
                s => s.StoreStampedChunksAsync(It.IsAny<PostageBatchCache>(), It.IsAny<HashSet<SwarmHash>>(), It.IsAny<IPostageStamper>()),
                Times.Never);
            chunkPushQueueMock.Verify(
                r => r.CreateAsync(It.IsAny<IEnumerable<PushingChunkRef>>(), It.IsAny<CancellationToken>()),
                Times.Never);
            Assert.Empty(db.ChunkPins);
            db.DbContextMock.Verify(c => c.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
            Assert.True(Assert.Single(batchLeases).IsReleased);
        }

        // Helpers.
        private static SwarmCac NewChunk(byte firstByte = 0)
        {
            var spanData = SwarmCac.BuildFromData(SwarmHash.Zero, Enumerable.Range(firstByte, 42).Select(i => (byte)i).ToArray()).SpanData;
            return new SwarmCac(new SwarmChunkBmt().Hash(spanData), spanData);
        }

        /// <summary>
        /// Upload the chunks on the batch, stamping each one, once the gate opens: by then the upload read the stamps
        /// of the batch
        /// </summary>
        private Task<SwarmReference> UploadAsync(SwarmCac[] chunks, Task chunkingGate) =>
            service.UploadAsync(
                BatchId,
                null,
                false,
                false,
                async (chunkStore, postageStamper, cancellationToken) =>
                {
                    await chunkingGate;
                    foreach (var chunk in chunks)
                    {
                        postageStamper.Stamp(chunk.Hash);
                        await chunkStore.AddAsync(chunk, cancellationToken);
                    }
                    return new SwarmReference(chunks[^1].Hash, null);
                });

        private Task<SwarmReference> UploadPinnedAsync(SwarmCac chunk) =>
            service.UploadAsync(
                BatchId,
                null,
                false,
                true,
                async (chunkStore, postageStamper, cancellationToken) =>
                {
                    postageStamper.Stamp(chunk.Hash);
                    await chunkStore.AddAsync(chunk, cancellationToken);
                    return new SwarmReference(chunk.Hash, null);
                });
    }
}
