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

using Etherna.Beehive.Configs;
using Etherna.Beehive.Helpers;
using Etherna.Beehive.Services.Domain;
using Etherna.Scrinium.Core.Serialization.Modifiers;
using Etherna.SwarmSdk.Extensions;
using Etherna.SwarmSdk.Hashing;
using Etherna.SwarmSdk.Hashing.Pipeline;
using Etherna.SwarmSdk.Hashing.Postage;
using Etherna.SwarmSdk.Models;
using Etherna.SwarmSdk.Stores;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Net.Http.Headers;
using Moq;
using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace Etherna.Beehive.Areas.Api.SwarmApiHandlers
{
    public class BytesApiHandlerTest
    {
        // Tests.

        [Fact]
        public async Task DownloadAnswersNotFoundWhenAChunkIsMissingOnTheFirstRead()
        {
            // Setup.
            //beehive holds the root chunk of a content and none of its data chunks, and the healthy node doesn't find them
            var chunks = new MemoryChunkStore();
            var (reference, _) = await HandlerTestEnvironment.NewContentAsync(10 * 1024, chunks);
            var dataChunkHashes = HandlerTestEnvironment.ChildHashesOf(reference, chunks);
            var env = new HandlerTestEnvironment(HandlerTestEnvironment.NewAliveNode(new MemoryChunkStore()));
            env.DbChunks.Add(HandlerTestEnvironment.DocumentOf(chunks.AllChunks[reference.Hash]));
            var handler = NewHandler(env);

            // Action.
            await env.ExecuteSwarmApiAsync(() => handler.DownloadBytesAsync(reference, RedundancyLevel.None, RedundancyStrategy.None, false));

            // Assert.
            //the first read of the body fails before any byte is written: answered, naming the root chunk and the child it couldn't fetch
            Assert.Equal(StatusCodes.Status404NotFound, env.HttpContext.Response.StatusCode);
            var message = ReadErrorMessage(env);
            Assert.Contains(reference.Hash.ToString(), message, StringComparison.Ordinal);
            Assert.Contains(dataChunkHashes[0].ToString(), message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task DownloadAnswersNotModifiedToAClientHoldingTheContent()
        {
            // Setup.
            //beehive holds the root chunk of a content, and no healthy node can be asked; the client holds the content
            //tagged with its reference
            var chunks = new MemoryChunkStore();
            var (reference, _) = await HandlerTestEnvironment.NewContentAsync(10 * 1024, chunks);
            var env = new HandlerTestEnvironment();
            env.DbChunks.Add(HandlerTestEnvironment.DocumentOf(chunks.AllChunks[reference.Hash]));
            env.HttpContext.Request.Headers.IfNoneMatch = $"\"{reference}\"";
            var handler = NewHandler(env);

            // Action.
            await env.ExecuteSwarmApiAsync(() => handler.DownloadBytesAsync(reference, RedundancyLevel.None, RedundancyStrategy.None, false));

            // Assert.
            var response = env.HttpContext.Response;
            Assert.Equal(StatusCodes.Status304NotModified, response.StatusCode);
            Assert.Equal($"\"{reference}\"", response.Headers.ETag);
            Assert.Contains(HeaderNames.ETag, response.Headers.AccessControlExposeHeaders.ToArray());
            Assert.Empty(env.GetResponseBody());
        }

        [Theory]
        [InlineData(RedundancyStrategy.None, false)]
        [InlineData(RedundancyStrategy.None, true)]
        [InlineData(RedundancyStrategy.Data, false)]
        [InlineData(RedundancyStrategy.Data, true)]
        [InlineData(RedundancyStrategy.Prox, false)]
        [InlineData(RedundancyStrategy.Prox, true)]
        [InlineData(RedundancyStrategy.Race, false)]
        [InlineData(RedundancyStrategy.Race, true)]
        public async Task DownloadAnswersServiceUnavailableWhenNoNodeCanReadItsChunks(
            RedundancyStrategy redundancyStrategy,
            bool isNodeAlive)
        {
            // Setup.
            //beehive holds the root chunk of a content and none of its children: no healthy node can be asked for
            //them, or the one asked fails its reads. Nobody said the chunks don't exist. The content has parities, or
            //the sdk would read it with the Data strategy whichever is asked
            var chunks = new MemoryChunkStore();
            var (reference, _) = await HandlerTestEnvironment.NewContentAsync(10 * 1024, chunks, RedundancyLevel.Medium);
            var env = new HandlerTestEnvironment(isNodeAlive ?
                HandlerTestEnvironment.NewAliveNode(new MemoryChunkStore(), StatusCodes.Status500InternalServerError) :
                null);
            env.DbChunks.Add(HandlerTestEnvironment.DocumentOf(chunks.AllChunks[reference.Hash]));
            var handler = NewHandler(env);

            // Action.
            await env.ExecuteSwarmApiAsync(() => handler.DownloadBytesAsync(reference, RedundancyLevel.Medium, redundancyStrategy, false));

            // Assert.
            //whichever way the sdk reads the children: together, one by one, or the nearest to the nodes there are
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, env.HttpContext.Response.StatusCode);
            Assert.StartsWith(
                isNodeAlive ? "chunk " : "No node can read the chunk", //the reason of the node, or why none can
                ReadErrorMessage(env),
                StringComparison.Ordinal);
        }

        [Fact]
        public async Task DownloadOfARangeAnswersNotFoundWhenItsFirstChunkIsMissing()
        {
            // Setup.
            //beehive holds the root chunk and the first two data chunks of a 10 KiB content, not the third, and the healthy node doesn't find it
            var chunks = new MemoryChunkStore();
            var (reference, _) = await HandlerTestEnvironment.NewContentAsync(10 * 1024, chunks);
            var dataChunkHashes = HandlerTestEnvironment.ChildHashesOf(reference, chunks);
            var env = new HandlerTestEnvironment(HandlerTestEnvironment.NewAliveNode(new MemoryChunkStore()));
            foreach (var hash in new[] { reference.Hash, dataChunkHashes[0], dataChunkHashes[1] })
                env.DbChunks.Add(HandlerTestEnvironment.DocumentOf(chunks.AllChunks[hash]));
            env.HttpContext.Request.Headers.Range = "bytes=9000-"; //starts inside the third chunk
            var handler = NewHandler(env);

            // Action.
            await env.ExecuteSwarmApiAsync(() => handler.DownloadBytesAsync(reference, RedundancyLevel.None, RedundancyStrategy.None, false));

            // Assert.
            //the first read of the range fails before any byte is written: answered, naming the root chunk and the missing child only
            Assert.Equal(StatusCodes.Status404NotFound, env.HttpContext.Response.StatusCode);
            var message = ReadErrorMessage(env);
            Assert.Contains(reference.Hash.ToString(), message, StringComparison.Ordinal);
            Assert.Contains(dataChunkHashes[2].ToString(), message, StringComparison.Ordinal);
            Assert.DoesNotContain(dataChunkHashes[0].ToString(), message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task DownloadRecoversAChunkLostEverywhereFromTheParitiesNearestToTheNodes()
        {
            // Setup.
            //a 10 KiB content uploaded with redundancy, three data chunks and three parities under its root: beehive
            //holds the root and the data chunks but one, lost on the node too, and the node holds the parities. The
            //Prox strategy reads as many shards as the data ones, the nearest to the nodes, and allows no failure:
            //the lost chunk is the data one farthest from the node, and not among the shards the strategy reads
            var nodeOverlay = HandlerTestEnvironment.NewAliveNode(new MemoryChunkStore()).Status.Addresses!.Overlay; //of every node of the environment
            MemoryChunkStore nodeChunks;
            byte[] content;
            SwarmReference reference;
            SwarmHash lostChunkHash;
            SwarmShardReference[] childrenByDistance;
            do
            {
                nodeChunks = new MemoryChunkStore();
                content = RandomNumberGenerator.GetBytes(10 * 1024);
                using (var hasherPipeline = HasherPipelineBuilder.BuildNewHasherPipeline(
                           nodeChunks,
                           new FakePostageStamper(),
                           RedundancyLevel.Medium,
                           false,
                           0,
                           null))
                    reference = await hasherPipeline.HashDataAsync(content, TestContext.Current.CancellationToken);
                childrenByDistance = [.. ((SwarmDecodedIntermediateCac)((SwarmCac)nodeChunks.AllChunks[reference.Hash])
                        .Decode(reference, new Hasher())).ChildReferences
                    .OrderBy(r => Convert.ToHexString(r.Reference.Hash.GetDistanceBytesFrom(nodeOverlay)), StringComparer.Ordinal)];
                lostChunkHash = childrenByDistance.Last(r => !r.IsParity).Reference.Hash;
            } while (Array.FindIndex(childrenByDistance, r => r.Reference.Hash == lostChunkHash) < childrenByDistance.Count(r => !r.IsParity));
            await nodeChunks.RemoveAsync(lostChunkHash, TestContext.Current.CancellationToken);
            var env = new HandlerTestEnvironment(HandlerTestEnvironment.NewAliveNode(nodeChunks));
            env.DbChunks.Add(HandlerTestEnvironment.DocumentOf(nodeChunks.AllChunks[reference.Hash]));
            foreach (var child in childrenByDistance.Where(r => !r.IsParity && r.Reference.Hash != lostChunkHash))
                env.DbChunks.Add(HandlerTestEnvironment.DocumentOf(nodeChunks.AllChunks[child.Reference.Hash]));
            var handler = NewHandler(env);

            // Action.
            //the Prox strategy alone, as a bee client can ask: the shards nearest to the nodes beehive reads through
            await env.ExecuteSwarmApiAsync(() => handler.DownloadBytesAsync(reference, RedundancyLevel.Medium, RedundancyStrategy.Prox, false));

            // Assert.
            Assert.Equal(StatusCodes.Status200OK, env.HttpContext.Response.StatusCode);
            Assert.Equal(content, env.GetResponseBody());
        }

        [Fact]
        public async Task DownloadServesTheChunksReadFromTheNodesWhileTheResponseIsWritten()
        {
            // Setup.
            //beehive holds the root chunk of a 600 KiB content and none of its other chunks; a healthy node holds them all
            var nodeChunks = new MemoryChunkStore();
            var (reference, content) = await HandlerTestEnvironment.NewContentAsync(600 * 1024, nodeChunks);
            var env = new HandlerTestEnvironment(HandlerTestEnvironment.NewAliveNode(nodeChunks));
            env.DbChunks.Add(HandlerTestEnvironment.DocumentOf(nodeChunks.AllChunks[reference.Hash]));
            var handler = NewHandler(env);

            // Action.
            //the handler returns the stream result, then the host writes the body: the chunks are read from the node now
            var result = await handler.DownloadBytesAsync(reference, RedundancyLevel.None, RedundancyStrategy.None, false);
            await result.ExecuteAsync(env.HttpContext);

            // Assert.
            Assert.Equal(StatusCodes.Status200OK, env.HttpContext.Response.StatusCode);
            Assert.Equal(content, env.GetResponseBody());
            Assert.All(nodeChunks.AllChunks.Keys, h => Assert.Contains(env.DbChunks, d => d.Id == h)); //every chunk read from the node was saved
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task HeadAnswersTheHeadersOfTheDownloadWithoutReadingTheContent(bool encrypt)
        {
            // Setup.
            //beehive holds the root chunk of a 10 KiB content and none of its data chunks, and no healthy node can be asked
            var chunks = new MemoryChunkStore();
            var content = RandomNumberGenerator.GetBytes(10 * 1024);
            SwarmReference reference;
            using (var hasherPipeline = HasherPipelineBuilder.BuildNewHasherPipeline(
                       chunks,
                       new FakePostageStamper(),
                       RedundancyLevel.None,
                       encrypt,
                       0,
                       null))
                reference = await hasherPipeline.HashDataAsync(content, TestContext.Current.CancellationToken);
            var env = new HandlerTestEnvironment();
            env.DbChunks.Add(HandlerTestEnvironment.DocumentOf(chunks.AllChunks[reference.Hash]));
            env.HttpContext.Request.Method = HttpMethods.Head;
            var handler = NewHandler(env);

            // Action.
            await env.ExecuteSwarmApiAsync(() => handler.DownloadBytesAsync(reference, RedundancyLevel.None, RedundancyStrategy.None, false));

            // Assert.
            //the headers of the download, its length read from the root chunk, decrypted when the reference carries a
            //key, and no body
            var response = env.HttpContext.Response;
            Assert.Equal(StatusCodes.Status200OK, response.StatusCode);
            Assert.Equal(content.Length, response.ContentLength);
            Assert.Equal(BeehiveHttpConsts.ApplicationOctetStreamContentType, response.ContentType);
            Assert.Equal("bytes", response.Headers.AcceptRanges);
            Assert.Equal($"\"{reference}\"", response.Headers.ETag);
            Assert.Empty(env.GetResponseBody());
        }

        // Helpers.
        private static BytesApiHandler NewHandler(HandlerTestEnvironment env) =>
            new(
                env.BeeNodeLiveManager,
                new Mock<IDataService>().Object,
                env.DbContext,
                env.HttpContextAccessor,
                NullLogger<BytesApiHandler>.Instance,
                new Mock<ISerializerModifierAccessor>().Object);

        /// <summary>
        /// The message of the error body answered
        /// </summary>
        private static string ReadErrorMessage(HandlerTestEnvironment env) =>
            JsonDocument.Parse(env.GetResponseBody()).RootElement.GetProperty("message").GetString()!;
    }
}
