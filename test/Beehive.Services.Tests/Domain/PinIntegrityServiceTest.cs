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
using Etherna.Beehive.Services.Utilities.Models;
using Etherna.Scrinium.Core;
using Etherna.Scrinium.Core.Serialization.Modifiers;
using Etherna.Scrinium.Core.Utility;
using Etherna.SwarmSdk.Chunks;
using Etherna.SwarmSdk.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Etherna.Beehive.Services.Domain
{
    public class PinIntegrityServiceTest
    {
        // Consts.
        private const string NodeId = "nodeA";
        private const string NodeOverlay = "aa00000000000000000000000000000000000000000000000000000000000001";

        // Fields.
        private readonly InMemoryBeehiveDb db = new();
        private readonly FakeDeprecatedChunkStores deprecatedChunkStores = new();
        private readonly FakeBeeNode node = new(NodeId, NodeOverlay);
        private readonly List<FakeResourceLockLease> pinLeases = [];
        private readonly Mock<IPinService> pinServiceMock = new();
        private readonly PinIntegrityService service;

        // Constructor.
        public PinIntegrityServiceTest()
        {
            // The node is the only healthy one, holding every content: the check must never ask it.
            var beeNodeLiveManagerMock = new Mock<IBeeNodeLiveManager>();
            beeNodeLiveManagerMock.Setup(m => m.HealthyNodes).Returns(() => [node.Instance]);
            beeNodeLiveManagerMock.Setup(m => m.SelectNearestHealthyNode(It.IsAny<SwarmHash>())).Returns(node.Instance);

            pinServiceMock.Setup(s => s.AcquireLockAsync(It.IsAny<string>(), true))
                .ReturnsAsync(() =>
                {
                    var lease = new FakeResourceLockLease();
                    pinLeases.Add(lease);
                    return lease;
                });

            service = new PinIntegrityService(
                beeNodeLiveManagerMock.Object,
                db.DbContext,
                deprecatedChunkStores,
                NullLogger<PinIntegrityService>.Instance,
                pinServiceMock.Object,
                new Mock<ISerializerModifierAccessor>().Object);
        }

        // Tests.

        [Theory]
        [InlineData(0)] //the root
        [InlineData(1)] //an intermediate chunk
        [InlineData(152)] //a data chunk
        public async Task ADryRunCountsAsMissingAChunkTheRedundancyRecovers(int lostChunkIndex)
        {
            // Setup.
            //a content uploaded with redundancy, held with its parities and the replicas of its root, but one chunk
            var (pin, _) = await NewPinnedContentAsync(RedundancyLevel.Medium);
            List<SwarmChunk> contentChunks = [];
            await new ChunkTraverser(node.Chunks).TraverseAsync(
                pin.Reference!.Value,
                (chunk, _) =>
                {
                    contentChunks.Add(chunk);
                    return Task.CompletedTask;
                },
                (_, _) => Task.CompletedTask,
                _ => Task.CompletedTask,
                cancellationToken: TestContext.Current.CancellationToken);
            var lostHash = contentChunks //from the root down to the data chunks, by the data each one covers
                .OrderByDescending(c => SwarmCac.SpanToLength(((SwarmCac)c).Span.Span))
                .ElementAt(lostChunkIndex)
                .Hash;
            db.SwarmChunks.RemoveAll(c => c.Id == lostHash);
            var heldChunks = db.SwarmChunks.ToArray();

            // Action.
            var dryResult = await service.CheckPinsAsync(
                pin.Reference!.Value,
                true,
                TestContext.Current.CancellationToken);
            var chunksAfterDryRun = db.SwarmChunks.ToArray();
            var result = await service.CheckPinsAsync(
                pin.Reference!.Value,
                false,
                TestContext.Current.CancellationToken);

            // Assert.
            Assert.Equal(153, contentChunks.Count);
            Assert.Equal([lostHash], dryResult.MissingChunks);
            Assert.Empty(dryResult.InvalidChunks);
            Assert.Equal(contentChunks.Count, dryResult.TotalChunks);
            //the same counts of a check that writes
            Assert.Equal(result.MissingChunks, dryResult.MissingChunks);
            Assert.Equal(result.InvalidChunks, dryResult.InvalidChunks);
            Assert.Equal(result.TotalChunks, dryResult.TotalChunks);
            //and nothing written: the recovered chunk is not saved
            Assert.Equal(heldChunks, chunksAfterDryRun);
        }

        [Fact]
        public async Task ADryRunLeavesWithoutThePinAChunkHeldWithoutItAndCountsItHeld()
        {
            // Setup.
            var (pin, contentHashes) = await NewPinnedContentAsync();
            //a data chunk document held without the pin among its references
            var pinnedChunk = db.SwarmChunks.First(c => IsDataChunk(c.Payload));
            db.SwarmChunks.Remove(pinnedChunk);
            var unreferencedChunk = NewChunkDocument(pinnedChunk.Id, pinnedChunk.Payload.ToArray(), false, null);
            db.AddChunk(unreferencedChunk);

            // Action.
            var result = await service.CheckPinsAsync(
                pin.Reference!.Value,
                true,
                TestContext.Current.CancellationToken);

            // Assert.
            //the same counts of a check that writes, and nothing written
            Assert.True(result.IsComplete);
            Assert.Equal(contentHashes.Length, result.TotalChunks);
            Assert.Equal(0, result.ReferencedChunks);
            Assert.Empty(unreferencedChunk.Pins);
        }

        [Fact]
        public async Task AttachesThePinToAChunkHeldWithoutIt()
        {
            // Setup.
            var (pin, _) = await NewPinnedContentAsync();
            //a data chunk document held without the pin among its references
            var pinnedChunk = db.SwarmChunks.First(c => IsDataChunk(c.Payload));
            db.SwarmChunks.Remove(pinnedChunk);
            var unreferencedChunk = NewChunkDocument(pinnedChunk.Id, pinnedChunk.Payload.ToArray(), false, null);
            db.AddChunk(unreferencedChunk);

            // Action.
            var result = await service.CheckPinsAsync(
                pin.Reference!.Value,
                false,
                TestContext.Current.CancellationToken);

            // Assert.
            Assert.True(result.IsComplete);
            Assert.Equal(1, result.ReferencedChunks);
            Assert.Equal([pin], unreferencedChunk.Pins);
        }

        [Fact]
        public async Task ChecksAContentOnceForEveryPinOfItsReference()
        {
            // Setup.
            //a content uploaded twice with its pin has two pins: the chunks carry the first one only
            var (pin, contentHashes) = await NewPinnedContentAsync();
            var secondPin = NewPin(pin.Reference!.Value);
            NewPin("aa00000000000000000000000000000000000000000000000000000000000007"); //the pin of another content

            // Action.
            var result = await service.CheckPinsAsync(
                pin.Reference!.Value,
                false,
                TestContext.Current.CancellationToken);

            // Assert.
            //one result for the reference, and every chunk of it carrying both its pins, and no other one
            Assert.True(result.IsComplete);
            Assert.Equal(contentHashes.Length, result.TotalChunks);
            Assert.Equal(contentHashes.Length, result.ReferencedChunks);
            Assert.All(db.SwarmChunks, c => Assert.Equal([pin, secondPin], c.Pins));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CorrectPinsDeclaresSucceededAPinFoundWholeThatWasNot(bool isProcessed)
        {
            // Setup.
            //the pin of a content beehive holds in full, declared incomplete, or not processed yet
            var (pin, contentHashes) = await NewPinnedContentAsync();
            var declaredPin = NewPin(pin.Reference!.Value);
            if (isProcessed)
                declaredPin.UpdateProcessed([contentHashes[0]], contentHashes.Length - 1);
            var checkResult = new PinCheckResult(pin.Reference!.Value, contentHashes.Length, [], [], 0);

            // Action.
            var correctedPin = await service.CorrectPinsAsync(
                [declaredPin],
                checkResult,
                TestContext.Current.CancellationToken);

            // Assert.
            Assert.Same(declaredPin, correctedPin);
            Assert.Equal(ChunkPinState.Succeeded, declaredPin.State);
            Assert.Empty(declaredPin.MissingChunks);
            Assert.Equal(contentHashes.Length, declaredPin.TotPinnedChunks);
            Assert.True(Assert.Single(pinLeases).IsReleased); //under the pin's lock
            db.DbContextMock.Verify(c => c.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task CorrectPinsKeepsTheOldestPinOfTheReferenceAndDeletesTheOthers()
        {
            // Setup.
            //a content pinned by three uploads before the pins of a reference were unique: the oldest pin not
            //processed, the others not in their order of age
            var (pin, contentHashes) = await NewPinnedContentAsync();
            var oldestPin = NewPin(pin.Reference!.Value);
            var middlePin = NewPin(pin.Reference!.Value);
            var now = DateTime.UtcNow;
            ReflectionHelper.SetValue(pin, p => p.CreationDateTime, now);
            ReflectionHelper.SetValue(oldestPin, p => p.CreationDateTime, now.AddDays(-2));
            ReflectionHelper.SetValue(middlePin, p => p.CreationDateTime, now.AddDays(-1));
            var checkResult = new PinCheckResult(pin.Reference!.Value, contentHashes.Length, [], [], 0);

            // Action.
            var keptPin = await service.CorrectPinsAsync(
                [pin, oldestPin, middlePin],
                checkResult,
                TestContext.Current.CancellationToken);

            // Assert.
            //the reference keeps the oldest pin, brought to what the check found, and the others are deleted
            Assert.Same(oldestPin, keptPin);
            Assert.Equal(ChunkPinState.Succeeded, oldestPin.State);
            Assert.Equal(contentHashes.Length, oldestPin.TotPinnedChunks);
            Assert.Equal([oldestPin], db.ChunkPins);
            Assert.All(pinLeases, l => Assert.True(l.IsReleased));
        }

        [Fact]
        public async Task CorrectPinsLeavesADuplicateLockedByAnotherOperation()
        {
            // Setup.
            //a second pin of the content, in the hands of another operation
            var (pin, contentHashes) = await NewPinnedContentAsync();
            var duplicatePin = NewPin(pin.Reference!.Value);
            ReflectionHelper.SetValue(duplicatePin, p => p.CreationDateTime, pin.CreationDateTime.AddMinutes(1));
            pinServiceMock.Setup(s => s.AcquireLockAsync(duplicatePin.Id, true))
                .ThrowsAsync(new ResourceLockException($"Pin {duplicatePin.Id} is locked by another operation"));
            var checkResult = new PinCheckResult(pin.Reference!.Value, contentHashes.Length, [], [], 0);

            // Action and assert.
            await Assert.ThrowsAsync<ResourceLockException>(() => service.CorrectPinsAsync(
                [duplicatePin, pin],
                checkResult,
                TestContext.Current.CancellationToken));
            Assert.Equal([pin, duplicatePin], db.ChunkPins); //left to that operation, for a later check
        }

        [Fact]
        public async Task CorrectPinsLeavesASucceededPinFoundWholeAsItIs()
        {
            // Setup.
            var (pin, contentHashes) = await NewPinnedContentAsync();
            var checkResult = new PinCheckResult(pin.Reference!.Value, contentHashes.Length + 5, [], [], 0); //a total the pin doesn't take

            // Action.
            var correctedPin = await service.CorrectPinsAsync([pin], checkResult, TestContext.Current.CancellationToken);

            // Assert.
            //nothing to write, no lock to take
            Assert.Same(pin, correctedPin);
            Assert.Equal(ChunkPinState.Succeeded, pin.State);
            Assert.Equal(contentHashes.Length, pin.TotPinnedChunks);
            Assert.Empty(pinLeases);
            db.DbContextMock.Verify(c => c.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task CorrectPinsResetsAPinFoundIncomplete()
        {
            // Setup.
            var (pin, contentHashes) = await NewPinnedContentAsync();
            var checkResult = new PinCheckResult(pin.Reference!.Value, contentHashes.Length, [contentHashes[0]], [], 0);

            // Action.
            var correctedPin = await service.CorrectPinsAsync([pin], checkResult, TestContext.Current.CancellationToken);

            // Assert.
            Assert.Same(pin, correctedPin);
            Assert.Equal(ChunkPinState.Incomplete, pin.State);
            Assert.Equal([contentHashes[0]], pin.MissingChunks);
            Assert.Equal(contentHashes.Length - 1, pin.TotPinnedChunks);
            Assert.True(Assert.Single(pinLeases).IsReleased);
        }

        [Fact]
        public async Task CountsAsInvalidAChunkWhosePayloadIsNotTheChunkAtItsAddress()
        {
            // Setup.
            //a data chunk document whose payload has one byte changed: same length, another hash
            var (pin, contentHashes) = await NewPinnedContentAsync();
            var corruptChunk = db.SwarmChunks.First(c => IsDataChunk(c.Payload));
            db.SwarmChunks.Remove(corruptChunk);
            var corruptPayload = corruptChunk.Payload.ToArray();
            corruptPayload[^1] ^= 0xff;
            db.AddChunk(NewChunkDocument(corruptChunk.Id, corruptPayload, false, pin));

            // Action.
            var result = await service.CheckPinsAsync(
                pin.Reference!.Value,
                false,
                TestContext.Current.CancellationToken);

            // Assert.
            Assert.False(result.IsComplete);
            Assert.Equal([corruptChunk.Id], result.InvalidChunks);
            Assert.Empty(result.MissingChunks);
            Assert.Equal(contentHashes.Length, result.TotalChunks);
        }

        [Fact]
        public async Task CountsAsInvalidAChunkThatIsNotANodeOfTheContentTreeAndStopsAtIt()
        {
            // Setup.
            //a root that is the chunk at its address, but whose span says more than a chunk holds while its data is
            //not a list of references
            var payload = new byte[SwarmCac.SpanSize + 40];
            BitConverter.GetBytes(8192UL).CopyTo(payload, 0);
            var hash = new SwarmChunkBmt().Hash(payload);
            var pin = NewPin(new SwarmReference(hash, null));
            db.AddChunk(NewChunkDocument(hash, payload, false, pin));

            // Action.
            var result = await service.CheckPinsAsync(
                pin.Reference!.Value,
                false,
                TestContext.Current.CancellationToken);

            // Assert.
            Assert.False(result.IsComplete);
            Assert.Equal([hash], result.InvalidChunks);
            Assert.Equal(hash, result.MalformedChunk);
            Assert.Empty(result.MissingChunks);
            Assert.Equal(1, result.TotalChunks);
        }

        [Fact]
        public async Task CountsAsInvalidASingleOwnerChunkRootThatDoesNotVerify()
        {
            // Setup.
            //the document of a soc whose wrapped data has one byte changed: its signature no longer verifies
            var soc = TestContents.NewSignedSoc();
            var corruptPayload = soc.GetFullPayloadToByteArray();
            corruptPayload[^1] ^= 0xff;
            var pin = NewPin(new SwarmReference(soc.Hash, null));
            db.AddChunk(NewChunkDocument(soc.Hash, corruptPayload, true, pin));

            // Action.
            var result = await service.CheckPinsAsync(
                pin.Reference!.Value,
                false,
                TestContext.Current.CancellationToken);

            // Assert.
            Assert.Equal(1, result.TotalChunks);
            Assert.Equal([soc.Hash], result.InvalidChunks);
            Assert.Empty(result.MissingChunks);
        }

        [Fact]
        public async Task CountsAsMissingAChunkHeldOnlyInTheDeprecatedChunks()
        {
            // Setup.
            //a data chunk held by a document of the deprecated chunks: the check reads the chunks keyed by hash only
            var (pin, contentHashes) = await NewPinnedContentAsync();
            var movedChunk = db.SwarmChunks.First(c => IsDataChunk(c.Payload));
            db.SwarmChunks.Remove(movedChunk);
            var legacyDocument = new LegacyChunk(movedChunk.Id, movedChunk.Payload, false);
            db.AddLegacyChunk(legacyDocument);

            // Action.
            var result = await service.CheckPinsAsync(
                pin.Reference!.Value,
                false,
                TestContext.Current.CancellationToken);

            // Assert.
            Assert.False(result.IsComplete);
            Assert.Equal([movedChunk.Id], result.MissingChunks);
            Assert.Equal(contentHashes.Length, result.TotalChunks);
            Assert.Empty(legacyDocument.Pins); //the deprecated document is left as it is
        }

        [Fact]
        public async Task CountsAsMissingAChunkOnlyTheNodesHoldWithoutAskingThem()
        {
            // Setup.
            var (pin, contentHashes) = await NewPinnedContentAsync();
            var goneChunk = db.SwarmChunks.First(c => IsDataChunk(c.Payload));
            db.SwarmChunks.Remove(goneChunk);

            // Action.
            var result = await service.CheckPinsAsync(
                pin.Reference!.Value,
                false,
                TestContext.Current.CancellationToken);

            // Assert.
            Assert.False(result.IsComplete);
            Assert.Equal([goneChunk.Id], result.MissingChunks);
            Assert.Empty(result.InvalidChunks);
            Assert.Equal(contentHashes.Length, result.TotalChunks);
            Assert.Empty(node.RequestedHashes);
            Assert.DoesNotContain(db.SwarmChunks, c => c.Id == goneChunk.Id); //nothing was read and saved
        }

        [Fact]
        public async Task FindsCompleteAContentBeehiveHoldsInFull()
        {
            // Setup.
            var (pin, contentHashes) = await NewPinnedContentAsync();

            // Action.
            var result = await service.CheckPinsAsync(
                pin.Reference!.Value,
                false,
                TestContext.Current.CancellationToken);

            // Assert.
            Assert.True(contentHashes.Length > 130); //a three level content, not a tiny one
            Assert.True(result.IsComplete);
            Assert.Equal(pin.Reference, result.Reference);
            Assert.Equal(contentHashes.Length, result.TotalChunks);
            Assert.Equal(0, result.ReferencedChunks);
            Assert.Empty(node.RequestedHashes);
        }

        [Fact]
        public async Task ResetPinDeletesTheInvalidChunksAndLeavesThePinNotSucceeded()
        {
            // Setup.
            var (pin, contentHashes) = await NewPinnedContentAsync();
            var dataChunks = db.SwarmChunks.Where(c => IsDataChunk(c.Payload)).Take(2).ToArray();
            var missingHash = dataChunks[0].Id;
            var invalidHash = dataChunks[1].Id;
            db.SwarmChunks.Remove(dataChunks[0]);
            var checkResult = new PinCheckResult(pin.Reference!.Value, contentHashes.Length, [missingHash], [invalidHash], 0);

            // Action.
            var resetPin = await service.ResetPinAsync(pin.Id, checkResult, TestContext.Current.CancellationToken);

            // Assert.
            Assert.Same(pin, resetPin);
            Assert.NotEqual(ChunkPinState.Succeeded, pin.State);
            Assert.Equal(new HashSet<SwarmHash> { missingHash, invalidHash }, pin.MissingChunks.ToHashSet());
            Assert.Equal(contentHashes.Length - 2, pin.TotPinnedChunks);
            Assert.DoesNotContain(db.SwarmChunks, c => c.Id == invalidHash); //a new pinning reads it from the nodes
            Assert.Equal(contentHashes.Length - 2, db.SwarmChunks.Count);
            Assert.True(Assert.Single(pinLeases).IsReleased);
        }

        [Fact]
        public async Task ResetPinKeepsTheMalformedChunk()
        {
            // Setup.
            //a chunk of the content stands for the malformed one: its payload is the chunk at its address
            var (pin, contentHashes) = await NewPinnedContentAsync();
            var malformedHash = db.SwarmChunks.First(c => IsDataChunk(c.Payload)).Id;
            var checkResult = new PinCheckResult(
                pin.Reference!.Value, contentHashes.Length, [], [malformedHash], 0, malformedHash);

            // Action.
            await service.ResetPinAsync(pin.Id, checkResult, TestContext.Current.CancellationToken);

            // Assert.
            Assert.NotEqual(ChunkPinState.Succeeded, pin.State);
            Assert.Equal([malformedHash], pin.MissingChunks);
            Assert.Contains(db.SwarmChunks, c => c.Id == malformedHash); //a node would serve the same payload
            Assert.Equal(contentHashes.Length, db.SwarmChunks.Count);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TryAcquirePinsCheckLockTakesTheLockOfTheChecksOfManyPins(bool isFree)
        {
            // Setup.
            //one lock for every check of many pins, whichever way it runs
            await using var lease = new FakeResourceLockLease();
            db.DbContextMock.Setup(c => c.TryAcquireResourceLockAsync(
                    ResourceLockNamespaces.PinChecks,
                    "all",
                    ResourceLockMode.Exclusive,
                    null))
                .ReturnsAsync(isFree ? lease : null);

            // Action.
            var acquiredLease = await service.TryAcquirePinsCheckLockAsync();

            // Assert.
            Assert.Same(isFree ? lease : null, acquiredLease);
        }

        [Fact]
        public async Task VerifiesThatThePinsCanBeCheckedOnlyWhileTheDeprecatedStoresAreEmpty()
        {
            // Action and assert.
            await service.VerifyPinsCanBeCheckedAsync(TestContext.Current.CancellationToken);

            //a chunk still in the deprecated chunks collection: a check would count it missing
            var legacyChunk = new FakeDeprecatedChunkStores.StoredLegacyChunk(
                "000000000000000000000001", SwarmHash.Zero, [1], false, DateTime.UtcNow);
            deprecatedChunkStores.LegacyChunks.Add(legacyChunk);
            await Assert.ThrowsAsync<DeprecatedChunksNotMigratedException>(() => service.VerifyPinsCanBeCheckedAsync(
                TestContext.Current.CancellationToken));
            deprecatedChunkStores.LegacyChunks.Remove(legacyChunk);

            //a chunk still in the deprecated GridFS bucket
            deprecatedChunkStores.GridFsFiles.Add(new FakeDeprecatedChunkStores.StoredGridFsFile(
                MongoDB.Bson.ObjectId.GenerateNewId(), "f", [1], DateTime.UtcNow));
            await Assert.ThrowsAsync<DeprecatedChunksNotMigratedException>(() => service.VerifyPinsCanBeCheckedAsync(
                TestContext.Current.CancellationToken));
        }

        // Helpers.
        private static bool IsDataChunk(ReadOnlyMemory<byte> payload) =>
            SwarmCac.SpanToLength(payload.Span[..SwarmCac.SpanSize]) <= SwarmCac.DataSize;

        private static Chunk NewChunkDocument(SwarmHash hash, byte[] payload, bool isSoc, ChunkPin? pin)
        {
            var chunk = new Chunk(hash, payload, isSoc);
            if (pin is not null)
                chunk.AddPin(pin);
            return chunk;
        }

        private ChunkPin NewPin(SwarmReference reference)
        {
            var pin = new ChunkPin(reference);
            db.AddPin(pin);
            return pin;
        }

        /// <summary>
        /// A content uploaded to the node and held by beehive in full, every chunk document carrying the pin,
        /// declared succeeded
        /// </summary>
        private async Task<(ChunkPin Pin, SwarmHash[] ContentHashes)> NewPinnedContentAsync(
            RedundancyLevel redundancyLevel = RedundancyLevel.None)
        {
            var reference = await TestContents.UploadContentAsync(node.Chunks, redundancyLevel);
            var pin = NewPin(reference);
            foreach (var chunk in node.Chunks.AllChunks.Values)
                db.AddChunk(NewChunkDocument(chunk.Hash, chunk.GetFullPayloadToByteArray(), chunk is SwarmSoc, pin));
            pin.UpdateProcessed([], node.Chunks.AllChunks.Count);
            return (pin, [.. node.Chunks.AllChunks.Keys]);
        }
    }
}
