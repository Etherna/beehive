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
using Etherna.SwarmSdk.Hashing.Pipeline;
using Etherna.SwarmSdk.Hashing.Postage;
using Etherna.SwarmSdk.Hashing.Signer;
using Etherna.SwarmSdk.Models;
using Etherna.SwarmSdk.Services;
using Etherna.SwarmSdk.Stores;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Net.Http.Headers;
using Moq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Etherna.Beehive.Areas.Api.SwarmApiHandlers
{
    public class BzzApiHandlerTest
    {
        // Consts.
        private const string ErrorDocument = "<h1>Not found</h1>";
        private const string ErrorDocumentName = "404.html";
        private const string IndexDocument = "<h1>Hello Swarm</h1>";
        private const string IndexDocumentName = "index.html";
        private const string OwnerPrivateKey = "0x4f3edf983ac636a65a842ce7c78d9aa706d3b113bce9c46f30d7d21715b23b1d";

        // Tests.

        [Fact]
        public async Task DownloadAnswersNotModifiedToAClientHoldingTheFile()
        {
            // Setup.
            //beehive holds a website; the client holds its index document tagged with the reference of the document
            var chunks = new MemoryChunkStore();
            var siteReference = await NewSiteAsync(chunks);
            var env = NewEnvironmentHolding(chunks);
            var indexReference = await ReferenceOfAsync(IndexDocument);
            env.HttpContext.Request.Headers.IfNoneMatch = $"\"{indexReference}\"";
            var handler = NewHandler(env);

            // Action.
            await env.ExecuteSwarmApiAsync(() => handler.DownloadBzzAsync(
                $"{siteReference}/{IndexDocumentName}",
                RedundancyLevel.None,
                RedundancyStrategy.None,
                false));

            // Assert.
            //the tag is the reference of the file, not the one of the manifest
            var response = env.HttpContext.Response;
            Assert.Equal(StatusCodes.Status304NotModified, response.StatusCode);
            Assert.Equal($"\"{indexReference}\"", response.Headers.ETag);
            Assert.Contains(HeaderNames.ETag, response.Headers.AccessControlExposeHeaders.ToArray());
            Assert.Empty(env.GetResponseBody());
        }

        [Fact]
        public async Task DownloadOfTheErrorDocumentAnswersNotFoundWithNeitherValidatorNorRange()
        {
            // Setup.
            //beehive holds a website with an error document; the client asks for a range of a missing file, if it holds
            //no version of it
            var chunks = new MemoryChunkStore();
            var siteReference = await NewSiteAsync(chunks);
            var env = NewEnvironmentHolding(chunks);
            env.HttpContext.Request.Headers.Range = "bytes=0-3";
            env.HttpContext.Request.Headers.IfNoneMatch = "*";
            var handler = NewHandler(env);

            // Action.
            await env.ExecuteSwarmApiAsync(() => handler.DownloadBzzAsync(
                $"{siteReference}/missing.html",
                RedundancyLevel.None,
                RedundancyStrategy.None,
                false));

            // Assert.
            //the whole error document, untagged: the preconditions and the ranges apply to a 2xx response only
            var response = env.HttpContext.Response;
            Assert.Equal(StatusCodes.Status404NotFound, response.StatusCode);
            Assert.Equal(ErrorDocument, Encoding.UTF8.GetString(env.GetResponseBody()));
            Assert.False(response.Headers.ContainsKey(HeaderNames.ETag));
            Assert.False(response.Headers.ContainsKey(HeaderNames.AcceptRanges));
            Assert.False(response.Headers.ContainsKey(HeaderNames.ContentRange));
        }

        [Fact]
        public async Task DownloadThroughAFeedAnswersNotModifiedToAClientHoldingTheFileItResolvesTo()
        {
            // Setup.
            //a feed manifest whose sequence feed has one update, wrapping the root chunk of a website: beehive holds
            //them all, the node is asked for the next update; the client holds the index document of the website tagged
            //with the reference of the document
            var chunks = new MemoryChunkStore();
            var siteReference = await NewSiteAsync(chunks);
            var feedManifestReference = await NewFeedManifestAsync(chunks, siteReference);
            var env = NewEnvironmentHolding(chunks);
            var indexReference = await ReferenceOfAsync(IndexDocument);
            env.HttpContext.Request.Headers.IfNoneMatch = $"\"{indexReference}\"";
            var handler = NewHandler(env, feedService: new FeedService());

            // Action.
            await env.ExecuteSwarmApiAsync(() => handler.DownloadBzzAsync(
                $"{feedManifestReference}/{IndexDocumentName}",
                RedundancyLevel.None,
                RedundancyStrategy.None,
                false));

            // Assert.
            //the tag is the reference of the file the feed resolves to: it changes with the update the feed points to
            var response = env.HttpContext.Response;
            Assert.Equal(StatusCodes.Status304NotModified, response.StatusCode);
            Assert.Equal($"\"{indexReference}\"", response.Headers.ETag);
            Assert.Empty(env.GetResponseBody());
        }

        [Fact]
        public async Task DownloadThroughAFeedOfAMissingPathAnswersNotFoundWithTheHeadersOfTheFeed()
        {
            // Setup.
            //the one update of the feed wraps a manifest without the asked path, nor an error document
            var chunks = new MemoryChunkStore();
            var upload = await new ChunkService().UploadSingleFileAsync(
                new byte[42],
                "text/plain",
                "file.txt",
                new Hasher(),
                postageStamper: new FakePostageStamper(),
                chunkStore: chunks,
                cancellationToken: TestContext.Current.CancellationToken);
            var feedManifestReference = await NewFeedManifestAsync(chunks, upload.Reference);
            var env = NewEnvironmentHolding(chunks);
            var handler = NewHandler(env, feedService: new FeedService());

            // Action.
            await env.ExecuteSwarmApiAsync(() => handler.DownloadBzzAsync(
                $"{feedManifestReference}/missing.txt",
                RedundancyLevel.None,
                RedundancyStrategy.None,
                false));

            // Assert.
            //the next update can have the path: no cache keeps the answer, which tells the update it was searched in
            var response = env.HttpContext.Response;
            Assert.Equal(StatusCodes.Status404NotFound, response.StatusCode);
            Assert.Contains("no-store", response.Headers.CacheControl.ToArray());
            Assert.Equal("0000000000000000", response.Headers[SwarmHttpConsts.SwarmFeedIndexHeader]);
        }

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

        [Fact]
        public async Task HeadOfAFileAnswersTheHeadersOfItsDownloadWithoutItsBody()
        {
            // Setup.
            //beehive holds a website
            var chunks = new MemoryChunkStore();
            var siteReference = await NewSiteAsync(chunks);
            var env = NewEnvironmentHolding(chunks);
            env.HttpContext.Request.Method = HttpMethods.Head;
            var handler = NewHandler(env);

            // Action.
            await env.ExecuteSwarmApiAsync(() => handler.DownloadBzzAsync(
                $"{siteReference}/{IndexDocumentName}",
                RedundancyLevel.None,
                RedundancyStrategy.None,
                false));

            // Assert.
            var response = env.HttpContext.Response;
            Assert.Equal(StatusCodes.Status200OK, response.StatusCode);
            Assert.Equal(Encoding.UTF8.GetByteCount(IndexDocument), response.ContentLength);
            Assert.Equal("text/html", response.ContentType);
            Assert.Equal("bytes", response.Headers.AcceptRanges);
            Assert.Equal($"\"{await ReferenceOfAsync(IndexDocument)}\"", response.Headers.ETag);
            Assert.Empty(env.GetResponseBody());
        }

        [Fact]
        public async Task UploadTagsTheResponseWithTheReferenceOfTheContent()
        {
            // Setup.
            var reference = new SwarmReference(SwarmHash.FromByteArray(RandomNumberGenerator.GetBytes(32)), null);
            var dataServiceMock = new Mock<IDataService>();
            dataServiceMock.Setup(s => s.UploadAsync(
                    It.IsAny<PostageBatchId>(),
                    It.IsAny<EthAddress?>(),
                    It.IsAny<bool>(),
                    It.IsAny<bool>(),
                    It.IsAny<Func<IChunkStore, IPostageStamper, CancellationToken, Task<SwarmReference>>>(),
                    It.IsAny<IDictionary<SwarmHash, PostageStamp>?>()))
                .ReturnsAsync(reference);
            var env = new HandlerTestEnvironment();
            var handler = NewHandler(env, dataService: dataServiceMock.Object);

            // Action.
            await env.ExecuteSwarmApiAsync(() => handler.UploadBzzAsync(
                "file.txt",
                PostageBatchId.Zero,
                0,
                false,
                false,
                RedundancyLevel.None,
                "text/plain",
                false,
                null,
                null));

            // Assert.
            var response = env.HttpContext.Response;
            Assert.Equal(StatusCodes.Status201Created, response.StatusCode);
            Assert.Equal($"\"{reference}\"", response.Headers.ETag);
            Assert.Contains(HeaderNames.ETag, response.Headers.AccessControlExposeHeaders.ToArray());
        }

        // Helpers.
        /// <summary>
        /// An environment whose db holds every chunk of the given store, beside a healthy node holding none
        /// </summary>
        private static HandlerTestEnvironment NewEnvironmentHolding(MemoryChunkStore chunks)
        {
            var env = new HandlerTestEnvironment(HandlerTestEnvironment.NewAliveNode(new MemoryChunkStore()));
            foreach (var chunk in chunks.AllChunks.Values)
                env.DbChunks.Add(HandlerTestEnvironment.DocumentOf(chunk));
            return env;
        }

        /// <summary>
        /// The manifest of a sequence feed with one update, wrapping the root chunk of the given content: its chunks
        /// go in the given store, which holds the ones of the content
        /// </summary>
        private static async Task<SwarmReference> NewFeedManifestAsync(MemoryChunkStore chunks, SwarmReference contentReference)
        {
            var signer = new PrivateKeySigner(new EthPrivateKey(OwnerPrivateKey));
            var feed = new SwarmSequenceFeed(signer.PublicAddress, SwarmFeedTopic.FromByteArray(new byte[32]));
            var feedChunk = SwarmSequenceFeedChunk.BuildNew(
                feed,
                new SwarmSequenceFeedIndex(0),
                ((SwarmCac)chunks.AllChunks[contentReference.Hash]).SpanData, //a v2 update embeds the wrapped chunk
                new SwarmChunkBmt());
            feedChunk.Sign(signer, new Hasher());
            await chunks.AddAsync(feedChunk);
            return await new FeedService().UploadFeedManifestAsync(
                feed,
                new Hasher(),
                postageStamper: new FakePostageStamper(),
                chunkStore: chunks);
        }

        private static BzzApiHandler NewHandler(
            HandlerTestEnvironment env,
            IDataService? dataService = null,
            IFeedService? feedService = null) =>
            new(
                env.BeeNodeLiveManager,
                new ChunkService(),
                dataService ?? new Mock<IDataService>().Object,
                env.DbContext,
                feedService ?? new Mock<IFeedService>().Object,
                env.HttpContextAccessor,
                NullLogger<BzzApiHandler>.Instance,
                new Mock<ISerializerModifierAccessor>().Object);

        /// <summary>
        /// A website of an index and an error document, its chunks in the given store
        /// </summary>
        private static async Task<SwarmReference> NewSiteAsync(MemoryChunkStore chunks) =>
            (await new ChunkService().UploadDirectoryAsync(
                [IndexDocumentName, ErrorDocumentName],
                f => new MemoryStream(Encoding.UTF8.GetBytes(f == IndexDocumentName ? IndexDocument : ErrorDocument)),
                new Hasher(),
                IndexDocumentName,
                ErrorDocumentName,
                postageStamper: new FakePostageStamper(),
                chunkStore: chunks)).Reference;

        /// <summary>
        /// The reference of a document, as the upload of a website hashes it
        /// </summary>
        private static async Task<SwarmReference> ReferenceOfAsync(string document)
        {
            using var hasherPipeline = HasherPipelineBuilder.BuildNewHasherPipeline(
                new MemoryChunkStore(),
                new FakePostageStamper(),
                RedundancyLevel.None,
                false,
                0,
                null);
            return await hasherPipeline.HashDataAsync(Encoding.UTF8.GetBytes(document));
        }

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
