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

using Etherna.Beehive.Helpers;
using Etherna.Beehive.Services.Domain;
using Etherna.Scrinium.Core.Serialization.Modifiers;
using Etherna.SwarmSdk.Hashing;
using Etherna.SwarmSdk.Hashing.Postage;
using Etherna.SwarmSdk.Models;
using Etherna.SwarmSdk.Services;
using Etherna.SwarmSdk.Stores;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Etherna.Beehive.Areas.Api.SwarmApiHandlers
{
    public class BzzApiHandlerTest
    {
        // Tests.

        [Fact]
        public async Task DownloadWalksTheManifestAtTheRedundancyLevelOfTheRequest()
        {
            // Setup.
            //a file in a manifest: beehive holds the root chunk of the manifest, neither beehive nor the node the
            //chunks of its other nodes
            var manifestChunks = new MemoryChunkStore();
            var upload = await new ChunkService().UploadSingleFileAsync(
                new byte[42],
                "text/plain",
                "file.txt",
                new Hasher(),
                postageStamper: new FakePostageStamper(),
                chunkStore: manifestChunks,
                cancellationToken: TestContext.Current.CancellationToken);
            var nodeChunks = new ReadRecordingChunkStore();
            var env = new HandlerTestEnvironment(HandlerTestEnvironment.NewAliveNode(nodeChunks));
            env.DbChunks.Add(HandlerTestEnvironment.DocumentOf(manifestChunks.AllChunks[upload.Reference.Hash]));
            var handler = NewHandler(env);

            // Action.
            await env.ExecuteSwarmApiAsync(() => handler.DownloadBzzAsync(
                $"{upload.Reference}/file.txt",
                RedundancyLevel.None,
                RedundancyStrategy.None,
                false));

            // Assert.
            //the node is asked for the manifest chunk the walk misses, by each of its visits, and for none of its replicas
            Assert.Equal(StatusCodes.Status404NotFound, env.HttpContext.Response.StatusCode);
            Assert.Contains(Assert.Single(nodeChunks.ReadHashes.Distinct()), manifestChunks.AllChunks.Keys);
        }

        // Helpers.
        private static BzzApiHandler NewHandler(HandlerTestEnvironment env) =>
            new(
                env.BeeNodeLiveManager,
                new ChunkService(),
                new Mock<IDataService>().Object,
                env.DbContext,
                new Mock<IFeedService>().Object,
                env.HttpContextAccessor,
                NullLogger<BzzApiHandler>.Instance,
                new Mock<ISerializerModifierAccessor>().Object);

        /// <summary>
        /// A memory store recording the hashes it is asked for
        /// </summary>
        private sealed class ReadRecordingChunkStore : MemoryChunkStore
        {
            public ConcurrentBag<SwarmHash> ReadHashes { get; } = [];

            public override Task<SwarmChunk> GetAsync(SwarmHash hash, CancellationToken cancellationToken = default)
            {
                ReadHashes.Add(hash);
                return base.GetAsync(hash, cancellationToken);
            }
        }
    }
}
