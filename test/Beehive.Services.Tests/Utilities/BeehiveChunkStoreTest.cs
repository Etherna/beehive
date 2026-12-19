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
using Etherna.Beehive.Services.Utilities.Models;
using Etherna.MongoDB.Driver;
using Etherna.Scrinium.Core.Serialization.Modifiers;
using Etherna.SwarmSdk;
using Etherna.SwarmSdk.Exceptions;
using Etherna.SwarmSdk.Models;
using Microsoft.Extensions.Logging;
using Moq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Etherna.Beehive.Services.Utilities
{
    public class BeehiveChunkStoreTest
    {
        // Consts.
        private const string NodeAOverlay = "0000000000000000000000000000000000000000000000000000000000000001";
        private const string NodeBOverlay = "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff";

        // Fields.
        private readonly Mock<IBeeNodeLiveManager> beeNodeLiveManagerMock = new();
        private readonly InMemoryBeehiveDb db = new();
        private readonly MongoException dbFailure = new("db down");
        private readonly CapturingLogger logger = new();
        private readonly FakeBeeNode nodeA = new("nodeA", NodeAOverlay);
        private readonly FakeBeeNode nodeB = new("nodeB", NodeBOverlay);

        // Constructor.
        public BeehiveChunkStoreTest()
        {
            beeNodeLiveManagerMock.Setup(m => m.HealthyNodes).Returns(() => [nodeA.Instance, nodeB.Instance]);
        }

        // Tests.

        [Theory]
        [InlineData(0)] //written at once
        [InlineData(1)] //flushed by the add that fills the buffer
        public async Task AddPropagatesTheRefusedWrite(int savingBufferLength)
        {
            // Setup.
            RefuseEveryWrite();
            await using var store = NewStore(savingBufferLength);

            // Action.
            var exception = await Assert.ThrowsAsync<MongoException>(() => store.AddAsync(
                NewChunk(),
                TestContext.Current.CancellationToken));

            // Assert.
            Assert.Same(dbFailure, exception);
        }

        [Theory]
        [InlineData(0)] //written at once
        [InlineData(1)] //flushed by the add that fills the buffer
        public async Task AfterARefusedWriteTheStoreThrowsItAgainWithoutWriting(int savingBufferLength)
        {
            // Setup.
            RefuseEveryWrite();
            await using var store = NewStore(savingBufferLength);
            await Assert.ThrowsAsync<MongoException>(() => store.AddAsync(
                NewChunk(),
                TestContext.Current.CancellationToken));

            // Action.
            var addException = await Assert.ThrowsAsync<MongoException>(() => store.AddAsync(
                NewChunk(),
                TestContext.Current.CancellationToken));
            var flushException = await Assert.ThrowsAsync<MongoException>(() => store.FlushSaveAsync());

            // Assert.
            //the same failure, at once: the sdk pipeline feeds every remaining chunk before observing a failure,
            //a new db round trip per chunk would make a refused upload fail slow
            Assert.Same(dbFailure, addException);
            Assert.Same(dbFailure, flushException);
            db.SwarmChunksMock.Verify( //written at once or flushed, one refused write
                r => r.CreateAsync(It.IsAny<IEnumerable<Chunk>>(), It.IsAny<CancellationToken>()),
                Times.Once);
        }

        [Fact]
        public async Task AfterARefusedFlushTheChunkStaysReadableAndTheDisposeDoesNotWriteAgain()
        {
            // Setup.
            RefuseEveryWrite();
            var chunk = NewChunk();
            var store = NewStore(savingBufferLength: 1);
            await Assert.ThrowsAsync<MongoException>(() => store.AddAsync(
                chunk,
                TestContext.Current.CancellationToken));

            // Action.
            var readBack = await store.GetAsync(chunk.Hash, TestContext.Current.CancellationToken);
            await store.DisposeAsync();

            // Assert.
            //the chunk is served from the buffer it stayed in
            Assert.Equal(chunk.Hash, readBack.Hash);
            //one refused write, the one of the add: the dispose left the buffer alone
            db.SwarmChunksMock.Verify(
                r => r.CreateAsync(It.IsAny<IEnumerable<Chunk>>(), It.IsAny<CancellationToken>()),
                Times.Once);
        }

        [Fact]
        public async Task DeclaresTheOverlaysOfTheNodesItReadsThrough()
        {
            // Setup.
            await using var store = NewStore();
            await using var sourceNodeStore = NewStore(sourceNode: nodeB);
            await using var ownChunksStore = NewStore(readFromNodes: false);

            // Action.
            var overlays = await store.GetNodeOverlaysAsync(TestContext.Current.CancellationToken);
            var sourceNodeOverlays = await sourceNodeStore.GetNodeOverlaysAsync(TestContext.Current.CancellationToken);
            var ownChunksOverlays = await ownChunksStore.GetNodeOverlaysAsync(TestContext.Current.CancellationToken);

            // Assert.
            //the healthy nodes, a chunk read alone from the nearest; the source node only; none, as no node is read
            Assert.Equal(new SwarmOverlayAddress[] { NodeAOverlay, NodeBOverlay }, overlays);
            Assert.Equal(new SwarmOverlayAddress[] { NodeBOverlay }, sourceNodeOverlays);
            Assert.Empty(ownChunksOverlays);
        }

        [Fact]
        public async Task DoesNotAskAnotherNodeForAChunkItsPartitionNodeDoesNotHold()
        {
            // Setup.
            //the other node holds the chunk, but the partition node already searched the network for it
            var chunk = NewChunk();
            await OtherNodeOf(chunk.Hash).Chunks.AddAsync(chunk, TestContext.Current.CancellationToken);
            await using var store = NewStore();

            // Action.
            var result = await store.GetAsync([chunk.Hash], cancellationToken: TestContext.Current.CancellationToken);

            // Assert.
            Assert.Null(Assert.Single(result, r => r.Key == chunk.Hash).Value); //answered as not found
            Assert.Contains(chunk.Hash, PartitionNodeOf(chunk.Hash).RequestedHashes);
            Assert.Empty(OtherNodeOf(chunk.Hash).RequestedHashes);
            Assert.Empty(db.SwarmChunks);
            var notFound = Assert.Single(logger.Events, e => e.EventName == nameof(Extensions.LoggerExtensions.ChunksNotFoundOnNode));
            Assert.Equal(LogLevel.Debug, notFound.Level);
            Assert.Contains(PartitionNodeOf(chunk.Hash).Instance.Id, notFound.Message, StringComparison.Ordinal);
            Assert.Contains(chunk.Hash.ToString(), notFound.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(logger.Events, e => e.Level >= LogLevel.Warning);
        }

        [Fact]
        public async Task PropagatesTheReadFailureOfANode()
        {
            // Setup.
            //the node of the partition fails every read
            var chunk = NewChunk();
            PartitionNodeOf(chunk.Hash).MissingChunkStatusCode = 500;
            await using var store = NewStore();

            // Action & assert.
            var exception = await Assert.ThrowsAsync<SwarmSdkApiException>(() => store.GetAsync(
                [chunk.Hash],
                cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(500, exception.StatusCode);
            Assert.Empty(OtherNodeOf(chunk.Hash).RequestedHashes);
            Assert.DoesNotContain(logger.Events, e => e.Level >= LogLevel.Warning); //logged once, by who answers the failure
        }

        [Fact]
        public async Task ReadsAChunkFromItsPartitionNodeAndSavesIt()
        {
            // Setup.
            var chunk = NewChunk();
            await PartitionNodeOf(chunk.Hash).Chunks.AddAsync(chunk, TestContext.Current.CancellationToken);
            await using var store = NewStore();

            // Action.
            var result = await store.GetAsync([chunk.Hash], cancellationToken: TestContext.Current.CancellationToken);

            // Assert.
            Assert.Equal(chunk.Hash, Assert.Single(result).Value?.Hash);
            Assert.Empty(OtherNodeOf(chunk.Hash).RequestedHashes);
            Assert.Equal(chunk.Hash, Assert.Single(db.SwarmChunks).Id); //saved, as any chunk read from a node
            Assert.DoesNotContain(logger.Events, e => e.Level >= LogLevel.Warning);
        }

        [Fact]
        public async Task ReadsAChunkOfTheDeprecatedChunksWithoutAskingTheNodesNorCopyingIt()
        {
            // Setup.
            //a chunk of the chunks of 0.4.0, not migrated yet: a node holds it too
            var chunk = NewChunk();
            db.AddLegacyChunk(new LegacyChunk(chunk.Hash, chunk.SpanData, false));
            await PartitionNodeOf(chunk.Hash).Chunks.AddAsync(chunk, TestContext.Current.CancellationToken);
            await using var store = NewStore();

            // Action.
            var single = await store.GetAsync(chunk.Hash, TestContext.Current.CancellationToken);
            var batch = await store.GetAsync([chunk.Hash], cancellationToken: TestContext.Current.CancellationToken);

            // Assert.
            Assert.Equal(chunk.SpanData.ToArray(), Assert.IsType<SwarmCac>(single).SpanData.ToArray());
            Assert.Equal(chunk.Hash, Assert.Single(batch).Value?.Hash);
            Assert.Empty(nodeA.RequestedHashes);
            Assert.Empty(nodeB.RequestedHashes);
            Assert.Empty(db.SwarmChunks); //moved by the migration, never by a read
        }

        [Fact]
        public async Task ReadsFromTheSourceNodeOnlyWhenOneIsGiven()
        {
            // Setup.
            var chunk = NewChunk();
            await nodeB.Chunks.AddAsync(chunk, TestContext.Current.CancellationToken);
            await using var store = NewStore(sourceNode: nodeA);

            // Action.
            var result = await store.GetAsync([chunk.Hash], cancellationToken: TestContext.Current.CancellationToken);

            // Assert.
            Assert.Null(Assert.Single(result, r => r.Key == chunk.Hash).Value); //answered as not found
            Assert.Contains(chunk.Hash, nodeA.RequestedHashes);
            Assert.Empty(nodeB.RequestedHashes);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task RefusesToReadFromTheNodesWhenNoneCanBeAsked(bool isNodeAlive)
        {
            // Setup.
            //no node is alive, or the one alive didn't tell its overlay address yet; beehive holds one chunk of two
            var node = new BeeNodeLiveInstance("nodeC", new Mock<ISwarmClient>().Object, true, logger);
            node.Status.SucceededHeartbeatAttempt(DateTime.UtcNow);
            beeNodeLiveManagerMock.Setup(m => m.HealthyNodes).Returns(() => isNodeAlive ? [node] : []);
            var chunk = NewChunk();
            var heldChunk = NewChunk(1);
            db.AddChunk(new Chunk(heldChunk.Hash, heldChunk.GetFullPayloadToByteArray(), false));
            await using var store = NewStore();

            // Action.
            var heldChunks = await store.GetAsync([heldChunk.Hash], cancellationToken: TestContext.Current.CancellationToken);
            var exception = await Assert.ThrowsAsync<BeeNodeUnavailableException>(() => store.GetAsync(
                [chunk.Hash, heldChunk.Hash],
                cancellationToken: TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<BeeNodeUnavailableException>(() => store.GetNodeOverlaysAsync(
                TestContext.Current.CancellationToken));

            // Assert.
            //a condition of the cluster, never an answer about the chunks; the ones beehive holds need no node
            Assert.Contains("not alive", exception.Message, StringComparison.Ordinal);
            Assert.Equal(heldChunk.Hash, Assert.Single(heldChunks).Value?.Hash);
        }

        [Fact]
        public async Task SavesAChunkHeldAlreadyOnceWithThePinsOfTheSavedOne()
        {
            // Setup.
            //the chunk is held with a pin, and saved again by an upload pinning it with another one
            var chunk = NewChunk();
            var heldPin = NewPin();
            var savedPin = NewPin();
            var heldDocument = new Chunk(chunk.Hash, chunk.SpanData, false);
            heldDocument.AddPin(heldPin);
            db.AddChunk(heldDocument);
            await using var store = NewStore(onSavingChunk: c => c.AddPin(savedPin));

            // Action.
            await store.AddAsync(chunk, TestContext.Current.CancellationToken);
            await store.FlushSaveAsync();

            // Assert.
            var document = Assert.Single(db.SwarmChunks);
            Assert.Same(heldDocument, document);
            Assert.Equal([heldPin, savedPin], document.Pins);
        }

        [Fact]
        public async Task WithoutReadingFromNodesAChunkOnlyTheNodesHoldIsNotFoundAndNoNodeIsAsked()
        {
            // Setup.
            //every node holds the chunk, beehive doesn't; another chunk is held by beehive
            var chunk = NewChunk();
            await nodeA.Chunks.AddAsync(chunk, TestContext.Current.CancellationToken);
            await nodeB.Chunks.AddAsync(chunk, TestContext.Current.CancellationToken);
            var heldChunk = NewChunk(1);
            db.AddChunk(new Chunk(heldChunk.Hash, heldChunk.GetFullPayloadToByteArray(), false));
            await using var store = NewStore(readFromNodes: false);

            // Action.
            var foundChunks = await store.GetAsync(
                [chunk.Hash, heldChunk.Hash],
                cancellationToken: TestContext.Current.CancellationToken);
            var isHeld = await store.HasChunkAsync(chunk.Hash, TestContext.Current.CancellationToken);

            // Assert.
            //by each way of reading: the chunks asked together, the single one, and whether it is held
            Assert.Null(foundChunks[chunk.Hash]); //every chunk asked is answered, the one not found as null
            Assert.Equal(heldChunk.Hash, Assert.Single(foundChunks, c => c.Value is not null).Key);
            await Assert.ThrowsAsync<KeyNotFoundException>(() => store.GetAsync(
                chunk.Hash,
                TestContext.Current.CancellationToken));
            Assert.False(isHeld);
            Assert.True(await store.HasChunkAsync(heldChunk.Hash, TestContext.Current.CancellationToken));
            Assert.Empty(nodeA.RequestedHashes);
            Assert.Empty(nodeB.RequestedHashes);
            Assert.Equal(heldChunk.Hash, Assert.Single(db.SwarmChunks).Id); //nothing saved
        }

        [Fact]
        public async Task WritesAFullBufferABufferLengthOfChunksAtATime()
        {
            // Setup.
            //the first write is held until every chunk is buffered: the ones added meanwhile wait behind it
            List<SwarmHash[]> writes = [];
            var firstWrite = new TaskCompletionSource();
            db.SwarmChunksMock.Setup(r => r.CreateAsync(It.IsAny<IEnumerable<Chunk>>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<Chunk> written, CancellationToken _) =>
                {
                    writes.Add(written.Select(c => c.Id).ToArray());
                    return firstWrite.Task;
                });
            var chunks = Enumerable.Range(0, 8).Select(NewChunk).ToArray();
            await using var store = NewStore(savingBufferLength: 3);

            // Action.
            var adds = chunks.Select(c => store.AddAsync(c, TestContext.Current.CancellationToken)).ToArray();
            firstWrite.SetResult();
            await Task.WhenAll(adds);
            var writesOfTheAdds = writes.Select(w => w.Length).ToArray();
            await store.FlushSaveAsync();

            // Assert.
            //the adds write full buffers only, and the chunks left wait the flush of the owner
            Assert.Equal([3, 3], writesOfTheAdds);
            Assert.Equal([3, 3, 2], writes.Select(w => w.Length));
            Assert.Equal( //each chunk once
                chunks.Select(c => c.Hash).Order(),
                writes.SelectMany(w => w).Order());
        }

        // Helpers.
        /// <summary>
        /// A content addressed chunk, as an upload would build it
        /// </summary>
        private static SwarmCac NewChunk(int seed = 0)
        {
            var bmt = new SwarmChunkBmt();
            var spanData = SwarmCac.BuildFromData(SwarmHash.Zero, Enumerable.Range(seed, 42).Select(i => (byte)i).ToArray()).SpanData;
            return new SwarmCac(bmt.Hash(spanData), spanData);
        }

        private ChunkPin NewPin()
        {
            var pin = new ChunkPin(new SwarmReference(NewChunk().Hash, null));
            db.AddPin(pin);
            return pin;
        }

        private BeehiveChunkStore NewStore(
            int savingBufferLength = BeehiveChunkStore.DefaultSavingBufferLength,
            FakeBeeNode? sourceNode = null,
            Action<Chunk>? onSavingChunk = null,
            bool readFromNodes = true) =>
            new(
                beeNodeLiveManagerMock.Object,
                db.DbContext,
                logger,
                new Mock<ISerializerModifierAccessor>().Object,
                savingBufferLength,
                onSavingChunk,
                sourceNode?.Instance,
                readFromNodes);

        private FakeBeeNode OtherNodeOf(SwarmHash hash) =>
            PartitionNodeOf(hash) == nodeA ? nodeB : nodeA;

        /// <summary>
        /// The node the store asks first: the healthy nodes ordered by overlay, each taking a bucket range
        /// </summary>
        private FakeBeeNode PartitionNodeOf(SwarmHash hash) =>
            (hash.ToBucketId() * 2u) >> 16 == 0 ? nodeA : nodeB;

        /// <summary>
        /// The db refuses every chunk write
        /// </summary>
        private void RefuseEveryWrite()
        {
            db.SwarmChunksMock.Setup(r => r.CreateAsync(It.IsAny<IEnumerable<Chunk>>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(dbFailure);
        }
    }
}
