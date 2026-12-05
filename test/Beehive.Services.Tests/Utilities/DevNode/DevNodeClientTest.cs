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

using Etherna.SwarmSdk.Exceptions;
using Etherna.SwarmSdk.Models;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Etherna.Beehive.Services.Utilities.DevNode
{
    public class DevNodeClientTest
    {
        // Fields.
        private readonly DevNodeClient devNodeClient = new();

        // Tests.

        [Fact]
        public async Task BuyPostageBatchCreatesReadableBatch()
        {
            // Action.
            var (batchId, txHash) = await devNodeClient.BuyPostageBatchAsync(
                BzzValue.FromPlurDecimal(10_000_000),
                20,
                label: "test",
                immutable: false,
                cancellationToken: TestContext.Current.CancellationToken);

            // Assert.
            Assert.Equal(EthTxHash.Zero, txHash);

            var batch = (await devNodeClient.GetPostageBatchAsync(
                batchId,
                TestContext.Current.CancellationToken)).PostageBatch;
            Assert.Equal(batchId, batch.Id);
            Assert.Equal(BzzValue.FromPlurDecimal(10_000_000), batch.Amount);
            Assert.Equal(20, batch.Depth);
            Assert.Equal("test", batch.Label);
            Assert.False(batch.IsImmutable);
            Assert.True(batch.IsUsable);
            Assert.True(batch.Exists);
        }

        [Fact]
        public async Task BuyPostageBatchGeneratesUniqueBatchIds()
        {
            // Action.
            var (batchId0, _) = await devNodeClient.BuyPostageBatchAsync(
                BzzValue.FromPlurDecimal(1_000_000),
                20,
                cancellationToken: TestContext.Current.CancellationToken);
            var (batchId1, _) = await devNodeClient.BuyPostageBatchAsync(
                BzzValue.FromPlurDecimal(1_000_000),
                20,
                cancellationToken: TestContext.Current.CancellationToken);

            // Assert.
            Assert.NotEqual(batchId0, batchId1);
        }

        [Theory]
        [InlineData(PostageBatch.MinDepth - 1)]
        [InlineData(PostageBatch.MaxDepth + 1)]
        public async Task BuyPostageBatchThrowsWithInvalidDepth(int depth)
        {
            // Action & assert.
            var exception = await Assert.ThrowsAsync<SwarmSdkApiException>(
                () => devNodeClient.BuyPostageBatchAsync(
                    BzzValue.FromPlurDecimal(1_000_000),
                    depth,
                    cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(400, exception.StatusCode);
        }

        [Fact]
        public async Task DilutePostageBatchIncreasesDepth()
        {
            // Setup.
            var (batchId, _) = await devNodeClient.BuyPostageBatchAsync(
                BzzValue.FromPlurDecimal(1_000_000),
                20,
                cancellationToken: TestContext.Current.CancellationToken);

            // Action.
            await devNodeClient.DilutePostageBatchAsync(
                batchId,
                22,
                cancellationToken: TestContext.Current.CancellationToken);

            // Assert.
            var batch = (await devNodeClient.GetPostageBatchAsync(
                batchId,
                TestContext.Current.CancellationToken)).PostageBatch;
            Assert.Equal(22, batch.Depth);
        }

        [Fact]
        public async Task DilutePostageBatchThrowsWithImmutableBatch()
        {
            // Setup.
            var (batchId, _) = await devNodeClient.BuyPostageBatchAsync(
                BzzValue.FromPlurDecimal(1_000_000),
                20,
                immutable: true,
                cancellationToken: TestContext.Current.CancellationToken);

            // Action & assert.
            var exception = await Assert.ThrowsAsync<SwarmSdkApiException>(
                () => devNodeClient.DilutePostageBatchAsync(
                    batchId,
                    22,
                    cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(400, exception.StatusCode);
        }

        [Fact]
        public async Task DilutePostageBatchThrowsWithNotGreaterDepth()
        {
            // Setup.
            var (batchId, _) = await devNodeClient.BuyPostageBatchAsync(
                BzzValue.FromPlurDecimal(1_000_000),
                20,
                cancellationToken: TestContext.Current.CancellationToken);

            // Action & assert.
            var exception = await Assert.ThrowsAsync<SwarmSdkApiException>(
                () => devNodeClient.DilutePostageBatchAsync(
                    batchId,
                    20,
                    cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(400, exception.StatusCode);
        }

        [Fact]
        public async Task DilutePostageBatchThrowsWithUnknownBatch()
        {
            // Action & assert.
            var exception = await Assert.ThrowsAsync<SwarmSdkApiException>(
                () => devNodeClient.DilutePostageBatchAsync(
                    PostageBatchId.Zero,
                    22,
                    cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(404, exception.StatusCode);
        }

        [Fact]
        public async Task CreatePinThrowsWithUnknownContent()
        {
            // Action & assert.
            var exception = await Assert.ThrowsAsync<SwarmSdkApiException>(
                () => devNodeClient.CreatePinAsync(
                    "cc00000000000000000000000000000000000000000000000000000000000001",
                    cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(404, exception.StatusCode);
        }

        [Fact]
        public async Task DeletePinThrowsWithUnknownPin()
        {
            // Action & assert.
            var exception = await Assert.ThrowsAsync<SwarmSdkApiException>(
                () => devNodeClient.DeletePinAsync(
                    "cc00000000000000000000000000000000000000000000000000000000000001",
                    TestContext.Current.CancellationToken));
            Assert.Equal(404, exception.StatusCode);
        }

        [Fact]
        public async Task GetAllPinsListsNothingOnAFreshNode()
        {
            // Action.
            var references = await devNodeClient.GetAllPinsAsync(TestContext.Current.CancellationToken);

            // Assert.
            Assert.Empty(references);
        }

        [Fact]
        public async Task GetChunkThrowsWithUnknownChunk()
        {
            // Action & assert.
            var exception = await Assert.ThrowsAsync<SwarmSdkApiException>(
                () => devNodeClient.GetChunkAsync(
                    "cc00000000000000000000000000000000000000000000000000000000000001",
                    new SwarmChunkBmt(),
                    cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(404, exception.StatusCode);
            Assert.False(await devNodeClient.IsChunkExistingAsync(
                "cc00000000000000000000000000000000000000000000000000000000000001",
                cancellationToken: TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task UploadChunkStoresItForABoughtBatchAndLetsItBePinned()
        {
            // Setup.
            var (batchId, _) = await devNodeClient.BuyPostageBatchAsync(
                BzzValue.FromPlurDecimal(1_000_000),
                20,
                cancellationToken: TestContext.Current.CancellationToken);
            var chunk = NewCac("a content uploaded to the dev node");

            // Action.
            var hash = await devNodeClient.UploadChunkAsync(
                chunk,
                batchId,
                cancellationToken: TestContext.Current.CancellationToken);

            // Assert.
            Assert.Equal(chunk.Hash, hash);
            Assert.True(await devNodeClient.IsChunkExistingAsync(
                hash,
                cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(chunk.SpanData.ToArray(), ((SwarmCac)await devNodeClient.GetChunkAsync(
                hash,
                new SwarmChunkBmt(),
                cancellationToken: TestContext.Current.CancellationToken)).SpanData.ToArray());

            SwarmReference reference = new(hash, null);
            Assert.True(await devNodeClient.CreatePinAsync(
                reference,
                cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal([reference], await devNodeClient.GetAllPinsAsync(TestContext.Current.CancellationToken));
            Assert.True((await devNodeClient.GetPinStatusAsync(
                reference,
                TestContext.Current.CancellationToken)).Succeeded);
            await devNodeClient.DeletePinAsync(reference, TestContext.Current.CancellationToken);
            Assert.Empty(await devNodeClient.GetAllPinsAsync(TestContext.Current.CancellationToken));
            Assert.True(await devNodeClient.IsChunkExistingAsync(
                hash,
                cancellationToken: TestContext.Current.CancellationToken)); //unpinned, still held
        }

        [Fact]
        public async Task UploadChunkFromStreamHashesTheContent()
        {
            // Setup.
            var (batchId, _) = await devNodeClient.BuyPostageBatchAsync(
                BzzValue.FromPlurDecimal(1_000_000),
                20,
                cancellationToken: TestContext.Current.CancellationToken);
            var chunk = NewCac("a raw chunk sent as a stream");
            using var stream = new MemoryStream(chunk.SpanData.ToArray());

            // Action.
            var hash = await devNodeClient.UploadChunkAsync(
                stream,
                batchId,
                cancellationToken: TestContext.Current.CancellationToken);

            // Assert.
            Assert.Equal(chunk.Hash, hash);
            Assert.True(await devNodeClient.IsChunkExistingAsync(
                hash,
                cancellationToken: TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task UploadChunkThrowsWithUnknownBatch()
        {
            // Action & assert.
            var exception = await Assert.ThrowsAsync<SwarmSdkApiException>(
                () => devNodeClient.UploadChunkAsync(
                    NewCac("no batch"),
                    PostageBatchId.Zero,
                    cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(404, exception.StatusCode);
        }

        [Fact]
        public async Task UploadChunkThrowsWithoutBatch()
        {
            // Action & assert.
            var exception = await Assert.ThrowsAsync<SwarmSdkApiException>(
                () => devNodeClient.UploadChunkAsync(
                    NewCac("no batch"),
                    null,
                    cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(400, exception.StatusCode);
        }

        [Fact]
        public async Task GetPinStatusThrowsWithUnknownPin()
        {
            // Action & assert.
            var exception = await Assert.ThrowsAsync<SwarmSdkApiException>(
                () => devNodeClient.GetPinStatusAsync(
                    "cc00000000000000000000000000000000000000000000000000000000000001",
                    TestContext.Current.CancellationToken));
            Assert.Equal(404, exception.StatusCode);
        }

        [Fact]
        public async Task GetGlobalValidPostageBatchesReturnsBoughtBatches()
        {
            // Setup.
            var (batchId0, _) = await devNodeClient.BuyPostageBatchAsync(
                BzzValue.FromPlurDecimal(1_000_000),
                20,
                cancellationToken: TestContext.Current.CancellationToken);
            var (batchId1, _) = await devNodeClient.BuyPostageBatchAsync(
                BzzValue.FromPlurDecimal(1_000_000),
                20,
                cancellationToken: TestContext.Current.CancellationToken);

            // Action.
            var allBatches = await devNodeClient.GetGlobalValidPostageBatchesAsync(
                cancellationToken: TestContext.Current.CancellationToken);
            var filteredBatches = await devNodeClient.GetGlobalValidPostageBatchesAsync(
                batchId1,
                TestContext.Current.CancellationToken);

            // Assert.
            Assert.Equal(2, allBatches.Length);
            Assert.Contains(allBatches, pair => pair.PostageBatch.Id == batchId0);
            var (batch, owner) = Assert.Single(filteredBatches);
            Assert.Equal(batchId1, batch.Id);
            Assert.Equal(DevNodeClient.EthereumAddress, owner);
        }

        [Fact]
        public async Task GetHealthReportsHealthyAndReadyNode()
        {
            // Action.
            var health = await devNodeClient.GetHealthAsync(TestContext.Current.CancellationToken);
            var isReady = await devNodeClient.GetReadinessAsync(TestContext.Current.CancellationToken);

            // Assert.
            Assert.True(health.IsStatusOk);
            Assert.True(isReady);
        }

        [Fact]
        public async Task GetOwnedPostageBatchesReturnsBoughtBatches()
        {
            // Setup.
            var (batchId, _) = await devNodeClient.BuyPostageBatchAsync(
                BzzValue.FromPlurDecimal(1_000_000),
                20,
                cancellationToken: TestContext.Current.CancellationToken);

            // Action.
            var batches = await devNodeClient.GetOwnedPostageBatchesAsync(TestContext.Current.CancellationToken);

            // Assert.
            var batch = Assert.Single(batches);
            Assert.Equal(batchId, batch.PostageBatch.Id);
        }

        [Fact]
        public async Task GetPostageBatchBucketsReturnsEmptyBuckets()
        {
            // Setup.
            var (batchId, _) = await devNodeClient.BuyPostageBatchAsync(
                BzzValue.FromPlurDecimal(1_000_000),
                20,
                cancellationToken: TestContext.Current.CancellationToken);

            // Action.
            var buckets = await devNodeClient.GetPostageBatchBucketsAsync(
                batchId,
                TestContext.Current.CancellationToken);

            // Assert.
            Assert.Equal(PostageBatch.BucketDepth, buckets.BucketDepth);
            Assert.Equal(20, buckets.Depth);
            Assert.Equal(1u << (20 - PostageBatch.BucketDepth), buckets.BucketUpperBound);
            Assert.Equal(1 << PostageBatch.BucketDepth, buckets.Collisions.Count());
            Assert.All(buckets.Collisions, collisions => Assert.Equal(0u, collisions));
        }

        [Fact]
        public async Task GetPostageBatchThrowsWithUnknownBatch()
        {
            // Action & assert.
            var exception = await Assert.ThrowsAsync<SwarmSdkApiException>(
                () => devNodeClient.GetPostageBatchAsync(PostageBatchId.Zero, TestContext.Current.CancellationToken));
            Assert.Equal(404, exception.StatusCode);
        }

        [Fact]
        public async Task TopUpPostageBatchIncreasesAmount()
        {
            // Setup.
            var (batchId, _) = await devNodeClient.BuyPostageBatchAsync(
                BzzValue.FromPlurDecimal(1_000_000),
                20,
                cancellationToken: TestContext.Current.CancellationToken);

            // Action.
            await devNodeClient.TopUpPostageBatchAsync(
                batchId,
                BzzValue.FromPlurDecimal(500_000),
                cancellationToken: TestContext.Current.CancellationToken);

            // Assert.
            var batch = (await devNodeClient.GetPostageBatchAsync(
                batchId,
                TestContext.Current.CancellationToken)).PostageBatch;
            Assert.Equal(BzzValue.FromPlurDecimal(1_500_000), batch.Amount);
        }

        [Fact]
        public async Task TopUpPostageBatchThrowsWithUnknownBatch()
        {
            // Action & assert.
            var exception = await Assert.ThrowsAsync<SwarmSdkApiException>(
                () => devNodeClient.TopUpPostageBatchAsync(
                    PostageBatchId.Zero,
                    BzzValue.FromPlurDecimal(500_000),
                    cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(404, exception.StatusCode);
        }

        // Helpers.
        private static SwarmCac NewCac(string text)
        {
            var spanData = SwarmCac.BuildFromData(SwarmHash.Zero, System.Text.Encoding.UTF8.GetBytes(text)).SpanData;
            return new SwarmCac(new SwarmChunkBmt().Hash(spanData), spanData);
        }
    }
}
