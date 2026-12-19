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
using Etherna.Beehive.Services.Tasks.Trigger;
using Etherna.Beehive.Services.Utilities;
using Etherna.MongoDB.Driver;
using Etherna.Scrinium.Core;
using Etherna.Scrinium.Core.Serialization.Modifiers;
using Etherna.Scrinium.Core.Utility;
using Etherna.SwarmSdk.Extensions;
using Etherna.SwarmSdk.Hashing;
using Etherna.SwarmSdk.Models;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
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
    public class PinServiceTest
    {
        // Consts.
        private const string NodeId = "nodeA";
        private const string NodeOverlay = "aa00000000000000000000000000000000000000000000000000000000000001";

        // Fields.
        private readonly Mock<IBackgroundJobClient> backgroundJobClientMock = new();
        private readonly InMemoryBeehiveDb db = new();
        private readonly FakeBeeNode node = new(NodeId, NodeOverlay);
        private readonly List<FakeResourceLockLease> pinLeases = [];
        private readonly PinService service;

        // Constructor.
        public PinServiceTest()
        {
            // The node is the only healthy one: the nearest for every hash, and the whole partition.
            var beeNodeLiveManagerMock = new Mock<IBeeNodeLiveManager>();
            beeNodeLiveManagerMock.Setup(m => m.HealthyNodes).Returns(() => [node.Instance]);
            beeNodeLiveManagerMock.Setup(m => m.SelectNearestHealthyNode(It.IsAny<SwarmHash>())).Returns(node.Instance);

            // Every lock is granted, unless a test holds one.
            db.DbContextMock.Setup(c => c.TryAcquireResourceLockAsync(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<ResourceLockMode>(),
                    It.IsAny<TimeSpan?>()))
                .ReturnsAsync(() =>
                {
                    var lease = new FakeResourceLockLease();
                    pinLeases.Add(lease);
                    return lease;
                });

            service = new PinService(
                backgroundJobClientMock.Object,
                beeNodeLiveManagerMock.Object,
                db.DbContext,
                NullLogger<PinService>.Instance,
                new Mock<ISerializerModifierAccessor>().Object);
        }

        // Tests.

        [Fact]
        public async Task AcquireLockThrowsResourceLockExceptionWhenThePinIsHeld()
        {
            // Setup.
            //the exclusive lease of the pin is held by another operation: the db context denies it
            db.DbContextMock.Setup(c => c.TryAcquireResourceLockAsync(
                    ResourceLockNamespaces.ChunkPins,
                    "heldPin",
                    ResourceLockMode.Exclusive,
                    null))
                .ReturnsAsync((IResourceLockLease?)null);

            // Action & assert.
            var exception = await Assert.ThrowsAsync<ResourceLockException>(() => service.AcquireLockAsync("heldPin", true));
            Assert.Contains("heldPin", exception.Message, StringComparison.Ordinal); //the resource locked is named
        }

        [Fact]
        public async Task CountsAsMissingAChunkWhoseDocumentIsGoneWhenThePinIsAttached()
        {
            // Setup.
            //a data chunk document deleted between its fetch and the pinning: the add-to-set finds nothing. The last one,
            //since the traversal reads the beginning of the content again, to tell if it is a manifest, and the store
            //saves back a chunk it has to ask the node again
            var reference = await TestContents.UploadContentAsync(node.Chunks);
            var pin = NewPin(reference);
            var goneHash = GetLastDataChunkHash(reference);
            db.SwarmChunksMock.Setup(r => r.TryFindOneAndAddToSetAsync(
                    It.IsAny<FilterDefinition<Chunk>>(),
                    It.IsAny<Expression<Func<Chunk, IEnumerable<ChunkPin>>>>(),
                    It.IsAny<ChunkPin>(),
                    It.IsAny<FindOneAndUpdateOptions<Chunk>>(),
                    It.IsAny<CancellationToken>()))
                .Returns((
                    FilterDefinition<Chunk> filter,
                    Expression<Func<Chunk, IEnumerable<ChunkPin>>> _,
                    ChunkPin addedPin,
                    FindOneAndUpdateOptions<Chunk> _,
                    CancellationToken _) =>
                {
                    var chunk = db.SwarmChunks.FirstOrDefault(((ExpressionFilterDefinition<Chunk>)filter).Expression.Compile());
                    if (chunk is null)
                        return Task.FromResult<Chunk?>(null);
                    if (chunk.Id == goneHash)
                    {
                        db.SwarmChunks.Remove(chunk);
                        return Task.FromResult<Chunk?>(null);
                    }
                    if (chunk.Pins.All(p => p.Id != addedPin.Id))
                        chunk.AddPin(addedPin);
                    return Task.FromResult<Chunk?>(chunk);
                });

            // Action.
            var result = await service.PinChunksAsync(pin.Id, node.Instance, TestContext.Current.CancellationToken);

            // Assert.
            Assert.NotEqual(ChunkPinState.Succeeded, result.Pin.State);
            Assert.Equal([goneHash], result.Pin.MissingChunks);
            Assert.Equal(node.Chunks.AllChunks.Count - 1, result.Pin.TotPinnedChunks);
            Assert.DoesNotContain(db.SwarmChunks, c => c.Id == goneHash);
            Assert.All(db.SwarmChunks, c => Assert.Equal([pin], c.Pins));
        }

        [Fact]
        public async Task FailsThePinWithTheChunksWhoseDocumentDidNotTakeThePin()
        {
            // Setup.
            //beehive holds the content already, and the add-to-set answers the documents without writing the pin
            var reference = await TestContents.UploadContentAsync(node.Chunks);
            foreach (var chunk in node.Chunks.AllChunks.Values)
                db.AddChunk(new Chunk(chunk.Hash, chunk.GetFullPayload(), false));
            var pin = NewPin(reference);
            db.SwarmChunksMock.Setup(r => r.TryFindOneAndAddToSetAsync(
                    It.IsAny<FilterDefinition<Chunk>>(),
                    It.IsAny<Expression<Func<Chunk, IEnumerable<ChunkPin>>>>(),
                    It.IsAny<ChunkPin>(),
                    It.IsAny<FindOneAndUpdateOptions<Chunk>>(),
                    It.IsAny<CancellationToken>()))
                .Returns((
                    FilterDefinition<Chunk> filter,
                    Expression<Func<Chunk, IEnumerable<ChunkPin>>> _,
                    ChunkPin _,
                    FindOneAndUpdateOptions<Chunk> _,
                    CancellationToken _) =>
                    Task.FromResult(db.SwarmChunks.FirstOrDefault(((ExpressionFilterDefinition<Chunk>)filter).Expression.Compile())));

            // Action.
            var result = await service.PinChunksAsync(pin.Id, node.Instance, TestContext.Current.CancellationToken);

            // Assert.
            Assert.NotEqual(ChunkPinState.Succeeded, result.Pin.State);
            Assert.Equal(0, result.Pin.TotPinnedChunks);
            Assert.Equal(node.Chunks.AllChunks.Count, result.Pin.MissingChunks.Count());
            Assert.Empty(node.RequestedHashes); //nothing was read from the node
        }

        [Fact]
        public async Task FindOrCreatePinAnswersThePinCreatedMeanwhileWhenTheUniqueIndexRefusesItsOwn()
        {
            // Setup.
            //a concurrent operation creates the pin of the reference between the lookup and the creation
            var reference = new SwarmReference(NodeOverlay);
            var concurrentPin = new ChunkPin(reference);
            db.ChunkPinsMock.Setup(r => r.CreateAsync(It.IsAny<ChunkPin>(), It.IsAny<CancellationToken>()))
                .Callback(() => db.AddPin(concurrentPin))
                .ThrowsAsync(MongoExceptions.DuplicateKeyOnInsert("chunkPins"));

            // Action.
            var pin = await service.FindOrCreatePinAsync(reference, TestContext.Current.CancellationToken);

            // Assert.
            Assert.Same(concurrentPin, pin);
            Assert.Equal([concurrentPin], db.ChunkPins);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task PinAsksAgainForThePinningOfAPinNotSucceededWithoutCreatingAnotherOne(bool isProcessed)
        {
            // Setup.
            var reference = await TestContents.UploadContentAsync(node.Chunks);
            var pin = NewPin(reference);
            if (isProcessed)
                pin.UpdateProcessed([node.Chunks.AllChunks.Keys.First()], 0);

            // Action.
            var wasAlreadyPinned = await service.PinAsync(reference, inBackground: true);

            // Assert.
            Assert.False(wasAlreadyPinned);
            Assert.Same(pin, Assert.Single(db.ChunkPins));
            backgroundJobClientMock.Verify(
                c => c.Create(
                    It.Is<Job>(j => j.Type == typeof(IPinChunksTask) && (string)j.Args[0] == pin.Id),
                    It.IsAny<IState>()),
                Times.Once);
            Assert.Empty(node.RequestedHashes); //the content is read by the job, not here
        }

        [Fact]
        public async Task PinCreatesThePinOfAReferenceAndPinsItsContentBeforeReturning()
        {
            // Setup.
            var reference = await TestContents.UploadContentAsync(node.Chunks);

            // Action.
            var wasAlreadyPinned = await service.PinAsync(reference, inBackground: false);

            // Assert.
            Assert.False(wasAlreadyPinned);
            var pin = Assert.Single(db.ChunkPins);
            Assert.Equal(reference, pin.Reference);
            Assert.Equal(ChunkPinState.Succeeded, pin.State);
            Assert.Equal(node.Chunks.AllChunks.Count, db.SwarmChunks.Count);
            Assert.All(db.SwarmChunks, c => Assert.Equal([pin], c.Pins));
            backgroundJobClientMock.Verify(c => c.Create(It.IsAny<Job>(), It.IsAny<IState>()), Times.Never);
        }

        [Fact]
        public async Task PinInBackgroundCreatesThePinAndLeavesItsContentToAJob()
        {
            // Setup.
            var reference = await TestContents.UploadContentAsync(node.Chunks);

            // Action.
            var wasAlreadyPinned = await service.PinAsync(reference, inBackground: true);

            // Assert.
            Assert.False(wasAlreadyPinned);
            var pin = Assert.Single(db.ChunkPins);
            Assert.Equal(reference, pin.Reference);
            Assert.Equal(ChunkPinState.Unprocessed, pin.State);
            Assert.Empty(db.SwarmChunks);
            backgroundJobClientMock.Verify(
                c => c.Create(
                    It.Is<Job>(j => j.Type == typeof(IPinChunksTask) && (string)j.Args[0] == pin.Id),
                    It.IsAny<IState>()),
                Times.Once);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task PinLeavesAPinDeclaredSucceededAsItIs(bool inBackground)
        {
            // Setup.
            //the node holds the content, beehive none of its chunks: the pin says otherwise, and is trusted
            var reference = await TestContents.UploadContentAsync(node.Chunks);
            var pin = NewPin(reference);
            pin.UpdateProcessed([], 3);

            // Action.
            var wasAlreadyPinned = await service.PinAsync(reference, inBackground);

            // Assert.
            Assert.True(wasAlreadyPinned);
            Assert.Same(pin, Assert.Single(db.ChunkPins));
            Assert.Empty(node.RequestedHashes);
            Assert.Empty(pinLeases);
            backgroundJobClientMock.Verify(c => c.Create(It.IsAny<Job>(), It.IsAny<IState>()), Times.Never);
        }

        [Fact]
        public async Task PinChunksCancelledReleasesThePinLockAndLeavesThePinNotProcessed()
        {
            // Setup.
            //the shutdown arrives while the chunks are read from the node: the token reaches the reads, which stop
            var reference = await TestContents.UploadContentAsync(node.Chunks);
            var pin = NewPin(reference);
            using var shutdown = new CancellationTokenSource();
            await shutdown.CancelAsync();

            // Action.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.PinChunksAsync(pin.Id, node.Instance, shutdown.Token));

            // Assert.
            Assert.True(Assert.Single(pinLeases).IsReleased);
            Assert.False(pin.IsProcessed);
            db.DbContextMock.Verify(c => c.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task PinChunksDoesNotDeclareAPinWhoseLockWasLostBeforeItsResult()
        {
            // Setup.
            //the lease is lost when the traversal is over, while the pinned documents are read back
            var reference = await TestContents.UploadContentAsync(node.Chunks);
            var pin = NewPin(reference);
            db.SwarmChunksMock.Setup(r => r.QueryElementsAsync(
                    It.IsAny<Func<IQueryable<Chunk>, Task<List<SwarmHash>>>>(),
                    null))
                .Returns((Func<IQueryable<Chunk>, Task<List<SwarmHash>>> query, AggregateOptions? _) =>
                {
                    pinLeases.Single().Lose();
                    return query(InMemoryQueryable.Of(db.SwarmChunks));
                });

            // Action.
            var exception = await Assert.ThrowsAsync<ResourceLockException>(() => service.PinChunksAsync(
                pin.Id,
                node.Instance,
                TestContext.Current.CancellationToken));

            // Assert.
            Assert.Contains(pin.Id, exception.Message, StringComparison.Ordinal);
            Assert.True(Assert.Single(pinLeases).IsReleased);
            Assert.False(pin.IsProcessed);
            db.DbContextMock.Verify(c => c.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task PinChunksReleasesThePinLockWhenItFails()
        {
            // Action.
            //a pin that can't be loaded fails after its lock was taken
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.PinChunksAsync(
                "missingPin",
                null,
                TestContext.Current.CancellationToken));

            // Assert.
            Assert.True(Assert.Single(pinLeases).IsReleased);
        }

        [Fact]
        public async Task PinChunksStopsReadingTheNodeWhenThePinLockIsLost()
        {
            // Setup.
            //the lease is lost once the pin is loaded: its token reaches the reads of the node, which stop
            var reference = await TestContents.UploadContentAsync(node.Chunks);
            var pin = NewPin(reference);
            db.ChunkPinsMock.Setup(r => r.FindOneAsync(pin.Id, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    pinLeases.Single().Lose();
                    return pin;
                });

            // Action.
            var exception = await Assert.ThrowsAsync<ResourceLockException>(() => service.PinChunksAsync(
                pin.Id,
                node.Instance,
                TestContext.Current.CancellationToken));

            // Assert.
            Assert.Contains(pin.Id, exception.Message, StringComparison.Ordinal);
            Assert.True(Assert.Single(pinLeases).IsReleased);
            Assert.False(pin.IsProcessed);
            Assert.Empty(node.RequestedHashes); //no read was sent after the loss
            Assert.Empty(db.SwarmChunks);
            db.DbContextMock.Verify(c => c.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task PinChunksLeavesAPinDeclaredSucceededAsItIsWithoutReadingItsContent()
        {
            // Setup.
            //the node holds the content, beehive none of its chunks: the pin says otherwise, and is trusted
            var reference = await TestContents.UploadContentAsync(node.Chunks);
            var pin = NewPin(reference);
            pin.UpdateProcessed([], 3);

            // Action.
            var result = await service.PinChunksAsync(pin.Id, null, TestContext.Current.CancellationToken);

            // Assert.
            Assert.Same(pin, result.Pin);
            Assert.Empty(result.InvalidChunks);
            Assert.Equal(3, pin.TotPinnedChunks);
            Assert.Empty(node.RequestedHashes);
            Assert.Empty(db.SwarmChunks);
            Assert.True(Assert.Single(pinLeases).IsReleased);
        }

        [Fact]
        public async Task PinsAContentReadFromTheHealthyNodesWithoutASourceNode()
        {
            // Setup.
            var reference = await TestContents.UploadContentAsync(node.Chunks);
            var pin = NewPin(reference);

            // Action.
            var result = await service.PinChunksAsync(pin.Id, null, TestContext.Current.CancellationToken);

            // Assert.
            AssertContentPinned(result, pin);
        }

        [Fact]
        public async Task PinsAContentReadFromTheSourceNodeSavingEveryChunkWithThePin()
        {
            // Setup.
            var reference = await TestContents.UploadContentAsync(node.Chunks);
            var pin = NewPin(reference);

            // Action.
            var result = await service.PinChunksAsync(pin.Id, node.Instance, TestContext.Current.CancellationToken);

            // Assert.
            AssertContentPinned(result, pin);
        }

        [Fact]
        public async Task PinsAContentWhoseRootIsAnsweredAfterItsReplicasWould()
        {
            // Setup.
            //a content uploaded with redundancy: the node holds its root and the replicas of it, and takes to answer
            //the root longer than the sdk waits before asking for the replicas
            var reference = await TestContents.UploadContentAsync(node.Chunks, RedundancyLevel.Medium);
            node.AnswerDelays[reference.Hash] = TimeSpan.FromMilliseconds(600);
            var pin = NewPin(reference);

            // Action.
            var result = await service.PinChunksAsync(pin.Id, node.Instance, TestContext.Current.CancellationToken);

            // Assert.
            Assert.Equal(ChunkPinState.Succeeded, result.Pin.State);
            Assert.Equal([pin], Assert.Single(db.SwarmChunks, c => c.Id == reference.Hash).Pins); //the root itself, with the pin
            Assert.DoesNotContain(db.SwarmChunks, c => c.IsSoc); //no replica was read, nor saved
        }

        [Fact]
        public async Task PinsAChunkStillInTheDeprecatedChunksOnItsDocument()
        {
            // Setup.
            //beehive holds the content, one data chunk of it in the chunks of 0.4.0 only, not migrated yet
            var reference = await TestContents.UploadContentAsync(node.Chunks);
            var legacyChunk = node.Chunks.AllChunks[GetLastDataChunkHash(reference)];
            foreach (var chunk in node.Chunks.AllChunks.Values.Where(c => c.Hash != legacyChunk.Hash))
                db.AddChunk(new Chunk(chunk.Hash, chunk.GetFullPayload(), false));
            var legacyDocument = new LegacyChunk(legacyChunk.Hash, legacyChunk.GetFullPayload(), false);
            db.AddLegacyChunk(legacyDocument);
            var pin = NewPin(reference);

            // Action.
            var result = await service.PinChunksAsync(pin.Id, node.Instance, TestContext.Current.CancellationToken);

            // Assert.
            Assert.Equal(ChunkPinState.Succeeded, result.Pin.State);
            Assert.Equal(node.Chunks.AllChunks.Count, result.Pin.TotPinnedChunks);
            Assert.Equal([pin], legacyDocument.Pins); //its migration moves the pin
            Assert.DoesNotContain(db.SwarmChunks, c => c.Id == legacyChunk.Hash);
            Assert.Empty(node.RequestedHashes); //nothing was read from the node
        }

        [Fact]
        public async Task PinsASingleOwnerChunkReferenceAsItsSingleChunk()
        {
            // Setup.
            //a soc pinned on the node, nothing in the db: as bee, the wrapped chunk is not entered
            var soc = TestContents.NewSignedSoc();
            await node.Chunks.AddAsync(soc, TestContext.Current.CancellationToken);
            var pin = NewPin(new SwarmReference(soc.Hash, null));

            // Action.
            var result = await service.PinChunksAsync(pin.Id, node.Instance, TestContext.Current.CancellationToken);

            // Assert.
            Assert.Equal(ChunkPinState.Succeeded, result.Pin.State);
            Assert.Equal(1, result.Pin.TotPinnedChunks);
            Assert.Empty(result.InvalidChunks);
            var chunk = Assert.Single(db.SwarmChunks);
            Assert.Equal(soc.Hash, chunk.Id);
            Assert.True(chunk.IsSoc);
            Assert.Contains(pin, chunk.Pins);
        }

        [Fact]
        public async Task TryDeletePinByIdAnswersFalseForAPinBeehiveDoesNotHave()
        {
            // Action.
            var deleted = await service.TryDeletePinByIdAsync("unknown");

            // Assert.
            Assert.False(deleted);
            Assert.Empty(pinLeases);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TryDeletePinByIdDeletesThePinUnderItsLockWithOrWithoutAReference(bool hasReference)
        {
            // Setup.
            //a pin of a content, or the one an upload left without a reference and expired, beside another pin
            var pin = new ChunkPin(hasReference ? new SwarmReference(NodeOverlay) : (SwarmReference?)null);
            if (!hasReference)
                ReflectionHelper.SetValue(pin, p => p.CreationDateTime, DateTime.UtcNow.AddHours(-25));
            db.AddPin(pin);
            var otherPin = new ChunkPin(null);
            db.AddPin(otherPin);

            // Action.
            var deleted = await service.TryDeletePinByIdAsync(pin.Id);

            // Assert.
            Assert.True(deleted);
            db.ChunkPinsMock.Verify(
                r => r.DeleteAsync(pin, It.IsAny<FilterDefinition<ChunkPin>[]?>(), It.IsAny<CancellationToken>()),
                Times.Once);
            db.ChunkPinsMock.Verify(
                r => r.DeleteAsync(otherPin, It.IsAny<FilterDefinition<ChunkPin>[]?>(), It.IsAny<CancellationToken>()),
                Times.Never);
            Assert.True(Assert.Single(pinLeases).IsReleased);
        }

        [Fact]
        public async Task TryDeletePinByIdRefusesAPinWithoutAReferenceBeforeItExpires()
        {
            // Setup.
            //the pin an upload creates before it knows its content, while the upload may still run
            var pin = new ChunkPin(null);
            db.AddPin(pin);

            // Action and assert.
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.TryDeletePinByIdAsync(pin.Id));
            db.ChunkPinsMock.Verify(
                r => r.DeleteAsync(It.IsAny<ChunkPin>(), It.IsAny<FilterDefinition<ChunkPin>[]?>(), It.IsAny<CancellationToken>()),
                Times.Never);
            Assert.Empty(pinLeases);
        }

        [Fact]
        public async Task TryDeletePinDeletesEveryPinOfTheReference()
        {
            // Setup.
            //a content pinned by two uploads before the pins of a reference were unique, beside the pin of an upload
            //without its reference yet
            var reference = new SwarmReference(NodeOverlay);
            NewPin(reference);
            NewPin(reference);
            var uploadPin = new ChunkPin(null);
            db.AddPin(uploadPin);

            // Action.
            var deleted = await service.TryDeletePinAsync(reference);
            var deletedUnknown = await service.TryDeletePinAsync(
                new SwarmReference("bb00000000000000000000000000000000000000000000000000000000000002"));

            // Assert.
            //the reference is unpinned, each pin under its lock
            Assert.True(deleted);
            Assert.False(deletedUnknown);
            Assert.Equal([uploadPin], db.ChunkPins);
            Assert.Equal(2, pinLeases.Count);
            Assert.All(pinLeases, l => Assert.True(l.IsReleased));
        }

        [Fact]
        public async Task TryEnqueuePinChunksLeavesThePinningOfAPinToAJobAndAnswersFalseForAPinBeehiveDoesNotHave()
        {
            // Setup.
            var reference = await TestContents.UploadContentAsync(node.Chunks);
            var pin = NewPin(reference);

            // Action.
            var enqueued = await service.TryEnqueuePinChunksAsync(pin.Id);
            var enqueuedUnknown = await service.TryEnqueuePinChunksAsync("unknown");

            // Assert.
            Assert.True(enqueued);
            Assert.False(enqueuedUnknown);
            backgroundJobClientMock.Verify(
                c => c.Create(
                    It.Is<Job>(j => j.Type == typeof(IPinChunksTask) && (string)j.Args[0] == pin.Id),
                    It.IsAny<IState>()),
                Times.Once);
            backgroundJobClientMock.Verify(c => c.Create(It.IsAny<Job>(), It.IsAny<IState>()), Times.Once); //none for the unknown pin
            Assert.Empty(node.RequestedHashes); //the content is read by the job, not here
        }

        // Helpers.
        private void AssertContentPinned(Utilities.Models.PinChunksResult result, ChunkPin pin)
        {
            var contentHashes = node.Chunks.AllChunks.Keys.ToHashSet();
            Assert.True(contentHashes.Count > 130); //a three level content, not a tiny one

            Assert.Same(pin, result.Pin);
            Assert.Equal(ChunkPinState.Succeeded, result.Pin.State);
            Assert.Empty(result.InvalidChunks);
            Assert.Equal(contentHashes.Count, result.Pin.TotPinnedChunks);

            //every chunk of the content is on the db, once, with the pin once
            Assert.Equal(contentHashes.Count, db.SwarmChunks.Count);
            Assert.Equal(contentHashes, db.SwarmChunks.Select(c => c.Id).ToHashSet());
            Assert.All(db.SwarmChunks, c => Assert.Equal([pin], c.Pins));
        }

        /// <summary>
        /// The last data chunk of a content the node holds, found going down the last child of each chunk from its
        /// root: the same one at every run, where the order of the chunks of the store changes with the process
        /// </summary>
        private SwarmHash GetLastDataChunkHash(SwarmReference reference)
        {
            var hasher = new Hasher();
            while (((SwarmCac)node.Chunks.AllChunks[reference.Hash]).Decode(reference, hasher) is SwarmDecodedIntermediateCac chunk)
                reference = chunk.ChildReferences[^1].Reference;
            return reference.Hash;
        }

        private ChunkPin NewPin(SwarmReference reference)
        {
            var pin = new ChunkPin(reference);
            db.AddPin(pin);
            return pin;
        }
    }
}
