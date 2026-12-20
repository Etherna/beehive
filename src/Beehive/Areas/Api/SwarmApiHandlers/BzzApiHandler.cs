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

using Etherna.Beehive.Areas.Api.DtoModels;
using Etherna.Beehive.Configs;
using Etherna.Beehive.Extensions;
using Etherna.Beehive.Persistence;
using Etherna.Beehive.Services.Domain;
using Etherna.Beehive.Services.Utilities;
using Etherna.Scrinium.Core.Serialization.Modifiers;
using Etherna.SwarmSdk.Chunks;
using Etherna.SwarmSdk.Exceptions;
using Etherna.SwarmSdk.Extensions;
using Etherna.SwarmSdk.Hashing;
using Etherna.SwarmSdk.Manifest;
using Etherna.SwarmSdk.Models;
using Etherna.SwarmSdk.Services;
using ICSharpCode.SharpZipLib.Tar;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Net.Mime;
using System.Text;
using System.Threading.Tasks;

namespace Etherna.Beehive.Areas.Api.SwarmApiHandlers
{
    public sealed class BzzApiHandler(
        IBeeNodeLiveManager beeNodeLiveManager,
        IChunkService beeNetChunkService,
        IDataService dataService,
        IBeehiveDbContext dbContext,
        IFeedService feedService,
        IHttpContextAccessor httpContextAccessor,
        ILogger<BzzApiHandler> logger,
        ISerializerModifierAccessor serializerModifierAccessor)
        : IBzzApiHandler
    {
        // Consts.
        private const int FormReadBufferSize = 81920; //as a stream copy

        // Methods.
        [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The chunk store is disposed with the response, which streams through it")]
        public async Task<IResult> DownloadBzzAsync(
            string address,
            RedundancyLevel redundancyLevel,
            RedundancyStrategy redundancyStrategy,
            bool redundancyStrategyFallback)
        {
            var httpContext = httpContextAccessor.HttpContext!;

            // Normalize address and redirect to it:
            // - append '/' if address is only a hash, and a final slash is missing
            var swarmAddress = SwarmAddress.FromString(address);
            if (swarmAddress.ToString() != address)
                return NewPermanentRedirectResult(swarmAddress, httpContext.Request.QueryString);

            // Decode manifest. The store lives as long as the response: the data stream of the content reads the
            // chunks through it, and the store saves the ones read from the nodes, while the body is written.
            var chunkStore = new BeehiveChunkStore(beeNodeLiveManager, dbContext, logger, serializerModifierAccessor);
            httpContext.Response.RegisterForDisposeAsync(chunkStore);
#pragma warning disable CA1849
            var manifest = ReferencedMantarayManifest.BuildNew(
                swarmAddress.Reference,
                chunkStore,
                redundancyLevel,
                redundancyStrategy,
                redundancyStrategyFallback);
#pragma warning restore CA1849

            // Try to dereference feed manifest first.
            var feedManifest = await feedService.TryDecodeFeedManifestAsync(manifest);
            if (feedManifest != null)
            {
                //dereference feed
                var feedChunk = await feedManifest.TryFindFeedChunkAtAsync(
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    null,
                    chunkStore,
                    new Hasher());
                if (feedChunk == null)
                    throw new KeyNotFoundException("Can't find feed updates");

                var resolvedChunk = await feedChunk.ResolveWrappedChunkAsync(new SwarmChunkBmt(), chunkStore);
                var wrappedChunk = resolvedChunk.Chunk;
                swarmAddress = new SwarmAddress(wrappedChunk.Hash, swarmAddress.Path);
#pragma warning disable CA1849
                manifest = ReferencedMantarayManifest.BuildNew(
                    wrappedChunk,
                    wrappedChunk.Hash,
                    chunkStore,
                    redundancyLevel,
                    redundancyStrategy,
                    redundancyStrategyFallback);
#pragma warning restore CA1849

                //report feed index and resolved version headers
                var feedIndex = feedChunk.Index;
                var binaryFeedIndex = feedIndex.MarshalBinary();
                httpContext.Response.Headers[SwarmHttpConsts.SwarmFeedIndexHeader] = binaryFeedIndex.ToArray().ToHex();
                httpContext.Response.Headers[SwarmHttpConsts.SwarmFeedResolvedVersionHeader] = resolvedChunk.Version.ToHeaderValue();
                httpContext.Response.Headers.ExposeHeaders(
                    SwarmHttpConsts.SwarmFeedIndexHeader,
                    SwarmHttpConsts.SwarmFeedResolvedVersionHeader);

                //report no cache headers
                httpContext.Response.Headers.SetNoCache();
            }

            // Serve content or redirect if required.
            try
            {
                // Get content chunk reference with metadata.
                var resourceInfo = await manifest.GetResourceInfoAsync(
                    swarmAddress.Path,
                    ManifestPathResolver.BrowserResolver);

                // Read metadata.
                if (!resourceInfo.Result.Metadata.TryGetValue(ManifestEntry.ContentTypeKey, out var mimeType))
                    mimeType = FileContentTypeProvider.DefaultContentType;
                if (!resourceInfo.Result.Metadata.TryGetValue(ManifestEntry.FilenameKey, out var filename))
                    filename = resourceInfo.Result.Reference.ToString();

                // Set custom headers.
                var contentDisposition = new ContentDisposition
                {
                    FileName = filename,
                    Inline = true
                };
                httpContext.Response.Headers.ContentDisposition = contentDisposition.ToString();
                httpContext.Response.Headers.ExposeHeaders(HeaderNames.ContentDisposition);

                // Return content. A HEAD takes this path too: the file result writes no body on HEAD, and answers
                // the headers, the preconditions and the ranges of the GET.
                var dataStream = await ChunkDataStream.BuildNewAsync(
                    resourceInfo.Result.Reference,
                    chunkStore,
                    redundancyLevel,
                    redundancyStrategy,
                    redundancyStrategyFallback);

                //the error document answers not found, where neither the preconditions nor the ranges apply
                if (resourceInfo.IsFromErrorDoc)
                {
                    httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
                    return Results.File(dataStream, contentType: mimeType);
                }

                //the file result answers the preconditions on the entity tag. Range processing emits non-safelisted
                //Accept-Ranges (and Content-Range on partial responses).
                httpContext.Response.Headers.ExposeHeaders(
                    HeaderNames.AcceptRanges,
                    HeaderNames.ContentRange,
                    HeaderNames.ETag);
                return Results.File(
                    dataStream,
                    contentType: mimeType,
                    entityTag: dataStream.Reference.ToEntityTag(),
                    enableRangeProcessing: true);
            }
            catch (ManifestExplicitRedirectException e)
            {
                // Permanent redirect.
                var redirectAddress = new SwarmAddress(swarmAddress.Reference, e.RedirectToPath);
                return NewPermanentRedirectResult(redirectAddress, httpContext.Request.QueryString);
            }
        }

        public async Task<IResult> UploadBzzAsync(
            string? name,
            PostageBatchId batchId,
            ushort compactLevel,
            bool encrypt,
            bool pinContent,
            RedundancyLevel redundancyLevel,
            string contentType,
            bool isDirectory,
            string? indexDocument,
            string? errorDocument)
        {
            var request = httpContextAccessor.HttpContext!.Request;

            // Read the media type without its parameters, in any case: a form always carries its boundary there.
            // A content type that is no media type is the one of a single file, as in bee.
            var mediaType = MediaTypeHeaderValue.TryParse(contentType, out var contentTypeValue) ?
                contentTypeValue.MediaType :
                default;
            var isMultiPart = mediaType.Equals(
                BeehiveHttpConsts.MultiPartFormDataContentType,
                StringComparison.OrdinalIgnoreCase);

            var reference = await dataService.UploadAsync(
                batchId,
                null,
                compactLevel > 0,
                pinContent,
                async (chunkStore, postageStamper, cancellationToken) =>
                {
                    //upload directory. A form is always one, as in bee
                    if (isDirectory || isMultiPart)
                    {
                        var tempDirectory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
                        try
                        {
                            // Extract files in temp directory.
                            Directory.CreateDirectory(tempDirectory);
                            if (isMultiPart)
                            {
                                // Read the form a part at a time by its boundary, each part to its file. The
                                // form of the request (request.Form) would write every file to disk a first
                                // time, refuse a file over 128 MB, and take a part without a filename as a
                                // text value, never as a file.
                                var boundary = HeaderUtilities.RemoveQuotes(contentTypeValue!.Boundary);
                                if (StringSegment.IsNullOrEmpty(boundary))
                                    throw new InvalidDataException("The content type of the form has no boundary");

                                var formReader = new MultipartReader(boundary.ToString(), request.Body);
                                var buffer = new byte[FormReadBufferSize];
                                while (await ReadFormAsync(formReader.ReadNextSectionAsync(cancellationToken)) is { } section)
                                {
                                    // The name of the file carries the directory structure: it is the filename
                                    // of the part, or its name when it has none, as bee is given a file in a
                                    // folder.
                                    var filePath = GetUploadedFilePath(
                                        tempDirectory,
                                        section.AsFileSection()?.FileName ?? section.AsFormDataSection()?.Name ?? "");

                                    // Ensure directory structure exists.
                                    var parentDirPath = Path.GetDirectoryName(filePath);
                                    if (!string.IsNullOrEmpty(parentDirPath))
                                        Directory.CreateDirectory(parentDirPath);

                                    // Save file content to the determined path. The part is read apart from the
                                    // write of its file: a failed read is a form that is not valid, a failed
                                    // write a failure of beehive.
                                    await using var fileStream = new FileStream(filePath, FileMode.Create,
                                        FileAccess.Write);
                                    int read;
                                    while ((read = await ReadFormAsync(section.Body.ReadAsync(buffer, cancellationToken).AsTask())) > 0)
                                        await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                                }
                            }
                            else if (mediaType.Equals(
                                         BeehiveHttpConsts.ApplicationTarContentType,
                                         StringComparison.OrdinalIgnoreCase))
                            {
                                await using (var tarInput = new TarInputStream(request.Body, Encoding.UTF8))
                                {
                                    while (await tarInput.GetNextEntryAsync(cancellationToken) is
                                           { } entry)
                                    {
                                        // A hard link is a file whose content is in another entry: refuse it,
                                        // or the upload would silently miss a file.
                                        if (entry.TarHeader.TypeFlag is TarHeader.LF_LINK)
                                            throw new InvalidDataException(
                                                $"The uploaded file \"{entry.Name}\" is a hard link, its content is not in its entry");

                                        // Take the regular files only: a directory is created by the files it
                                        // holds, a symbolic link or a device has no content to upload.
                                        if (entry.IsDirectory ||
                                            entry.TarHeader.TypeFlag is not (TarHeader.LF_NORMAL or TarHeader.LF_OLDNORM))
                                            continue;

                                        var outputPath = GetUploadedFilePath(tempDirectory, entry.Name);
                                        var parentDir = Path.GetDirectoryName(outputPath);
                                        if (parentDir != null && !Directory.Exists(parentDir))
                                            Directory.CreateDirectory(parentDir);

                                        await using var outputStream = File.Create(outputPath);
                                        await tarInput.CopyEntryContentsAsync(outputStream, cancellationToken);
                                    }
                                }
                            }
                            else
                                throw new ArgumentException(
                                    "Invalid content-type for directory upload",
                                    nameof(contentType));

                            // Upload directory.
                            return (await beeNetChunkService.UploadDirectoryAsync(
                                tempDirectory,
                                new Hasher(),
                                indexDocument,
                                errorDocument,
                                compactLevel,
                                encrypt,
                                redundancyLevel,
                                postageStamper,
                                null,
                                chunkStore,
                                cancellationToken)).Reference;
                        }
                        finally
                        {
                            Directory.Delete(tempDirectory, true);
                        }
                    }

                    //upload file
                    return (await beeNetChunkService.UploadSingleFileAsync(
                        request.Body,
                        contentType,
                        name,
                        new Hasher(),
                        compactLevel,
                        encrypt,
                        redundancyLevel,
                        postageStamper,
                        null,
                        chunkStore,
                        cancellationToken)).Reference;
                });

            //tag the response with the reference of the content, as bee does
            var responseHeaders = request.HttpContext.Response.Headers;
            responseHeaders.ETag = reference.ToEntityTag().ToString();
            responseHeaders.ExposeHeaders(HeaderNames.ETag);

            return Results.Json(
                new ChunkReferenceDto(reference),
                CommonConsts.SwarmJsonSerializerOptions,
                statusCode: StatusCodes.Status201Created);
        }

        // Helpers.
        /// <summary>
        /// The path of an uploaded file in the directory of its upload, from the name the client gives it: a name
        /// that resolves to anything but a path inside the directory is refused
        /// </summary>
        internal static string GetUploadedFilePath(string directoryPath, string fileName)
        {
            var directoryFullPath = Path.GetFullPath(directoryPath);
            var filePath = Path.GetFullPath(fileName, directoryFullPath);
            if (!filePath.StartsWith(directoryFullPath + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidDataException($"The uploaded file \"{fileName}\" is not inside the directory of its upload");
            return filePath;
        }

        private static IResult NewPermanentRedirectResult(SwarmAddress address, QueryString queryString) =>
            Results.Redirect("/bzz/" + address + queryString, permanent: true, preserveMethod: true);

        /// <summary>
        /// The outcome of a read of the form of an upload. A form that ends before its closing boundary fails the
        /// read with the plain <see cref="IOException"/> of its reader: the request is not valid. A connection
        /// that broke off fails it with an exception of its own type, left as it is
        /// </summary>
        private static async Task<T> ReadFormAsync<T>(Task<T> read)
        {
            try
            {
                return await read;
            }
            catch (IOException e) when (e.GetType() == typeof(IOException))
            {
                throw new InvalidDataException("The form of the upload ends before its closing boundary", e);
            }
        }
    }
}