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
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Net.Http.Headers;
using Moq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Formats.Tar;
using System.Globalization;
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
        private const string MultiPartBoundary = "upload-boundary";
        private const string MultiPartContentType = "multipart/form-data; boundary=" + MultiPartBoundary;
        private const string OwnerPrivateKey = "0x4f3edf983ac636a65a842ce7c78d9aa706d3b113bce9c46f30d7d21715b23b1d";
        private const string TarContentType = "application/x-tar";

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

        [Theory]
        [InlineData(MultiPartContentType, false)]
        [InlineData("Multipart/Form-Data; Boundary=\"" + MultiPartBoundary + "\"", false)]
        [InlineData(TarContentType, true)]
        [InlineData("Application/X-Tar; charset=binary", true)]
        public async Task UploadOfADirectoryKeepsItsNestedFiles(string contentType, bool isTar)
        {
            // Setup.
            var env = new HandlerTestEnvironment();
            SetUploadedFiles(env, isTar, "index.html", "assets/css/site.css", "./assets/../about.html");

            // Action.
            var (reference, chunks) = await UploadDirectoryAsync(env, contentType);

            // Assert.
            Assert.Equal(StatusCodes.Status201Created, env.HttpContext.Response.StatusCode);
            foreach (var path in new[] { "index.html", "assets/css/site.css", "about.html" })
                Assert.Equal(StatusCodes.Status200OK, await DownloadStatusOfAsync(chunks, $"{reference}/{path}"));
        }

        [Fact]
        public async Task UploadOfAFormIsADirectoryWithoutItsHeader()
        {
            // Setup.
            var env = new HandlerTestEnvironment();
            SetUploadedFiles(env, false, "index.html");

            // Action.
            var (reference, chunks) = await UploadDirectoryAsync(env, MultiPartContentType, isDirectory: false);

            // Assert.
            //the file of the form, not the form as a file
            Assert.Equal(StatusCodes.Status201Created, env.HttpContext.Response.StatusCode);
            Assert.Equal(StatusCodes.Status200OK, await DownloadStatusOfAsync(chunks, $"{reference}/index.html"));
        }

        [Theory]
        [InlineData("form-data; name=\"assets/site.css\"")] //no filename: the name, as bee is given a file in a folder
        [InlineData("form-data; name=file; filename=other.css; filename*=utf-8''assets%2Fsite.css")] //the encoded filename first
        public async Task UploadOfAFormTakesThePathOfAFileFromItsPart(string contentDisposition)
        {
            // Setup.
            var env = new HandlerTestEnvironment();
            SetUploadedForm(env, "form-data; name=\"file\"; filename=\"index.html\"", contentDisposition);

            // Action.
            var (reference, chunks) = await UploadDirectoryAsync(env, MultiPartContentType);

            // Assert.
            Assert.Equal(StatusCodes.Status201Created, env.HttpContext.Response.StatusCode);
            Assert.Equal(StatusCodes.Status200OK, await DownloadStatusOfAsync(chunks, $"{reference}/assets/site.css"));
        }

        [Fact]
        public async Task UploadOfAFormWhoseConnectionBreaksOffIsAbandoned()
        {
            // Setup.
            //the client sends the beginning of a form, then its connection is reset
            var env = new HandlerTestEnvironment();
            SetUploadedFiles(env, false, "index.html");
            var form = ((MemoryStream)env.HttpContext.Request.Body).ToArray();
            env.HttpContext.Request.Body = new ResetConnectionStream(form[..^30]);
            env.HttpContext.RequestAborted = new CancellationToken(true);

            // Action.
            var (reference, _) = await UploadDirectoryAsync(env, MultiPartContentType);

            // Assert.
            //nobody reads an answer: the request is not answered as a form that is not valid
            Assert.Equal(StatusCodes.Status499ClientClosedRequest, env.HttpContext.Response.StatusCode);
            Assert.Null(reference);
        }

        [Fact]
        public async Task UploadOfATarTakesItsRegularFilesOnly()
        {
            // Setup.
            //an archive as "tar -C <folder> ." makes it, with its directories, holding also symbolic links and a fifo
            var env = new HandlerTestEnvironment();
            SetUploadedTar(env,
                new PaxTarEntry(TarEntryType.Directory, "./"),
                new PaxTarEntry(TarEntryType.Directory, "./assets/"),
                NewTarFile("./assets/site.css"),
                new PaxTarEntry(TarEntryType.Fifo, "./fifo"),
                new PaxTarEntry(TarEntryType.SymbolicLink, "./symbolic") { LinkName = "./assets/site.css" },
                new PaxTarEntry(TarEntryType.SymbolicLink, "./folder") { LinkName = Path.GetTempPath() },
                NewTarFile("./folder/file.txt"));

            // Action.
            var (reference, chunks) = await UploadDirectoryAsync(env, TarContentType);

            // Assert.
            //the link is not followed: the file under its name is in a folder of the upload
            Assert.Equal(StatusCodes.Status201Created, env.HttpContext.Response.StatusCode);
            foreach (var path in new[] { "assets/site.css", "folder/file.txt" })
                Assert.Equal(StatusCodes.Status200OK, await DownloadStatusOfAsync(chunks, $"{reference}/{path}"));
            foreach (var path in new[] { "fifo", "symbolic" })
                Assert.Equal(StatusCodes.Status404NotFound, await DownloadStatusOfAsync(chunks, $"{reference}/{path}"));
        }

        [Theory]
        [InlineData(MultiPartContentType, false)]
        [InlineData(MultiPartContentType, true)]
        [InlineData(TarContentType, false)]
        [InlineData(TarContentType, true)]
        public async Task UploadRefusesAFileOutsideOfItsDirectory(string contentType, bool isAbsolute)
        {
            // Setup.
            //the upload is extracted in a folder of the temporary one: the file would be beside it
            var fileName = $"{nameof(UploadRefusesAFileOutsideOfItsDirectory)}-{Guid.NewGuid():N}";
            var outsidePath = Path.Combine(Path.GetTempPath(), fileName);
            var env = new HandlerTestEnvironment();
            SetUploadedFiles(env, contentType == TarContentType, "index.html", isAbsolute ? outsidePath : $"assets/../../{fileName}");

            try
            {
                // Action.
                var (reference, _) = await UploadDirectoryAsync(env, contentType);

                // Assert.
                Assert.Equal(StatusCodes.Status400BadRequest, env.HttpContext.Response.StatusCode);
                Assert.Null(reference);
                Assert.False(File.Exists(outsidePath));
            }
            finally
            {
                File.Delete(outsidePath);
            }
        }

        [Theory]
        [InlineData(MultiPartContentType, 30)] //the form ends inside its part
        [InlineData("multipart/form-data; boundary=another-boundary", 0)] //the form has not the boundary of its header
        public async Task UploadRefusesAFormEndingBeforeItsClosingBoundary(string contentType, int missingBytes)
        {
            // Setup.
            var env = new HandlerTestEnvironment();
            SetUploadedFiles(env, false, "index.html");
            env.HttpContext.Request.Body.SetLength(env.HttpContext.Request.Body.Length - missingBytes);

            // Action.
            var (reference, _) = await UploadDirectoryAsync(env, contentType);

            // Assert.
            //the request is not valid: nothing of beehive failed
            Assert.Equal(StatusCodes.Status400BadRequest, env.HttpContext.Response.StatusCode);
            Assert.Null(reference);
        }

        [Theory]
        [InlineData("multipart/form-data")]
        [InlineData("multipart/form-data; boundary=\"\"")]
        public async Task UploadRefusesAFormWithoutBoundary(string contentType)
        {
            // Setup.
            var env = new HandlerTestEnvironment();
            SetUploadedFiles(env, false, "index.html");

            // Action.
            var (reference, _) = await UploadDirectoryAsync(env, contentType);

            // Assert.
            Assert.Equal(StatusCodes.Status400BadRequest, env.HttpContext.Response.StatusCode);
            Assert.Null(reference);
        }

        [Fact]
        public async Task UploadRefusesATarHoldingAHardLink()
        {
            // Setup.
            //the second of two names of a file, which tar archives without the content
            var env = new HandlerTestEnvironment();
            SetUploadedTar(env,
                NewTarFile("./index.html"),
                new PaxTarEntry(TarEntryType.HardLink, "./home.html") { LinkName = "./index.html" });

            // Action.
            await UploadDirectoryAsync(env, TarContentType);

            // Assert.
            Assert.Equal(StatusCodes.Status400BadRequest, env.HttpContext.Response.StatusCode);
        }

        [Theory]
        [InlineData("file.txt", "file.txt")]
        [InlineData("a/b/file.txt", "a/b/file.txt")]
        [InlineData("./a/../file.txt", "file.txt")]
        [InlineData("../upload/file.txt", "file.txt")]
        [InlineData("..file", "..file")]
        public void UploadedFilePathIsInsideItsDirectory(string fileName, string expectedRelativePath)
        {
            // Setup.
            //the temporary folder comes from the environment, which can give it in any form
            var directoryPath = Path.Combine(Path.GetTempPath(), "other", "..", "upload");

            // Action.
            var filePath = BzzApiHandler.GetUploadedFilePath(directoryPath, fileName);

            // Assert.
            Assert.Equal(Path.GetFullPath(Path.Combine(directoryPath, expectedRelativePath)), filePath);
        }

        [Theory]
        [InlineData("")]
        [InlineData(".")]
        [InlineData("..")]
        [InlineData("../file.txt")]
        [InlineData("a/../../file.txt")]
        [InlineData("../upload-other/file.txt")] //the path only starts as the one of the directory
        [InlineData("/file.txt")]
        public void UploadedFilePathOutsideOfItsDirectoryIsRefused(string fileName)
        {
            // Setup.
            var directoryPath = Path.Combine(Path.GetTempPath(), "upload");

            // Assert.
            Assert.Throws<InvalidDataException>(() => BzzApiHandler.GetUploadedFilePath(directoryPath, fileName));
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
        /// The status beehive answers the download of an address with, holding the given chunks
        /// </summary>
        private static async Task<int> DownloadStatusOfAsync(MemoryChunkStore chunks, string address)
        {
            var env = NewEnvironmentHolding(chunks);
            var handler = NewHandler(env);
            await env.ExecuteSwarmApiAsync(() => handler.DownloadBzzAsync(
                address,
                RedundancyLevel.None,
                RedundancyStrategy.None,
                false));
            return env.HttpContext.Response.StatusCode;
        }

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

        private static PaxTarEntry NewTarFile(string name) =>
            new(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(name)) };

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
        /// Set the request of an upload of files with the given names: a tar, or a form as a browser sends it
        /// </summary>
        private static void SetUploadedFiles(HandlerTestEnvironment env, bool asTar, params string[] names)
        {
            if (asTar)
                SetUploadedTar(env, names.Select(NewTarFile).ToArray());
            else
                SetUploadedForm(env, names.Select(n => $"form-data; name=\"file\"; filename=\"{n}\"").ToArray());
        }

        /// <summary>
        /// Set the request of an upload of a form, a part for each given content disposition
        /// </summary>
        private static void SetUploadedForm(HandlerTestEnvironment env, params string[] contentDispositions)
        {
            var form = new StringBuilder();
            foreach (var contentDisposition in contentDispositions)
                form.Append(CultureInfo.InvariantCulture, $"--{MultiPartBoundary}\r\nContent-Disposition: {contentDisposition}\r\n\r\ncontent\r\n");
            form.Append(CultureInfo.InvariantCulture, $"--{MultiPartBoundary}--\r\n");
            env.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(form.ToString()));
        }

        private static void SetUploadedTar(HandlerTestEnvironment env, params PaxTarEntry[] entries)
        {
            var archive = new MemoryStream();
            using (var writer = new TarWriter(archive, leaveOpen: true))
                foreach (var entry in entries)
                    writer.WriteEntry(entry);
            archive.Position = 0;
            env.HttpContext.Request.Body = archive;
        }

        /// <summary>
        /// Upload the directory of the request: its reference, null when the upload failed, and the chunks it made
        /// </summary>
        private static async Task<(SwarmReference? Reference, MemoryChunkStore Chunks)> UploadDirectoryAsync(
            HandlerTestEnvironment env,
            string contentType,
            bool isDirectory = true)
        {
            SwarmReference? reference = null;
            var chunks = new MemoryChunkStore();
            var dataServiceMock = new Mock<IDataService>();
            dataServiceMock.Setup(s => s.UploadAsync(
                    It.IsAny<PostageBatchId>(),
                    It.IsAny<EthAddress?>(),
                    It.IsAny<bool>(),
                    It.IsAny<bool>(),
                    It.IsAny<Func<IChunkStore, IPostageStamper, CancellationToken, Task<SwarmReference>>>(),
                    It.IsAny<IDictionary<SwarmHash, PostageStamp>?>()))
                .Returns(async (
                    PostageBatchId _,
                    EthAddress? _,
                    bool _,
                    bool _,
                    Func<IChunkStore, IPostageStamper, CancellationToken, Task<SwarmReference>> upload,
                    IDictionary<SwarmHash, PostageStamp>? _) =>
                {
                    reference = await upload(chunks, new FakePostageStamper(), TestContext.Current.CancellationToken);
                    return reference.Value;
                });
            var handler = NewHandler(env, dataService: dataServiceMock.Object);

            await env.ExecuteSwarmApiAsync(() => handler.UploadBzzAsync(
                null,
                PostageBatchId.Zero,
                0,
                false,
                false,
                RedundancyLevel.None,
                contentType,
                isDirectory,
                null,
                null));
            return (reference, chunks);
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

        /// <summary>
        /// The body of a request whose connection is reset once the bytes received are read
        /// </summary>
        private sealed class ResetConnectionStream(byte[] received) : MemoryStream(received)
        {
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                Position < Length ?
                    base.ReadAsync(buffer, offset, count, cancellationToken) :
                    throw new ConnectionResetException("Connection reset by peer");

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                Position < Length ?
                    base.ReadAsync(buffer, cancellationToken) :
                    throw new ConnectionResetException("Connection reset by peer");
        }
    }
}
