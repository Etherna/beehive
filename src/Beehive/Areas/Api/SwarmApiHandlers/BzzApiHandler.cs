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
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Net.Mime;
using System.Text;
using System.Threading;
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
        public Task<IResult> DownloadBzzAsync(
            string address,
            RedundancyLevel redundancyLevel,
            RedundancyStrategy redundancyStrategy,
            bool redundancyStrategyFallback) =>
            ExceptionHandler.RunAsync(ApiVersion.Swarm, () =>
                ReplyToBzzReadAsync(
                    address,
                    false,
                    redundancyLevel,
                    redundancyStrategy,
                    redundancyStrategyFallback));

        public Task<IResult> GetBzzHeadersAsync(
            string address,
            RedundancyLevel redundancyLevel,
            RedundancyStrategy redundancyStrategy,
            bool redundancyStrategyFallback) =>
            ExceptionHandler.RunAsync(ApiVersion.Swarm, () =>
                ReplyToBzzReadAsync(
                    address,
                    true,
                    redundancyLevel,
                    redundancyStrategy,
                    redundancyStrategyFallback));

        public Task<IResult> UploadBzzAsync(
            string? name,
            PostageBatchId batchId,
            ushort compactLevel,
            bool encrypt,
            bool pinContent,
            RedundancyLevel redundancyLevel,
            string contentType,
            bool isDirectory,
            string? indexDocument,
            string? errorDocument) =>
            ExceptionHandler.RunAsync(ApiVersion.Swarm, async () =>
            {
                var request = httpContextAccessor.HttpContext!.Request;
                
                var reference = await dataService.UploadAsync(
                    batchId,
                    null,
                    compactLevel > 0,
                    pinContent,
                    async (chunkStore, postageStamper, cancellationToken) =>
                    {
                        //upload directory
                        if (isDirectory || contentType == BeehiveHttpConsts.MultiPartFormDataContentType)
                        {
                            var tempDirectory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
                            try
                            {
                                // Extract files in temp directory.
                                Directory.CreateDirectory(tempDirectory);
                                switch (contentType)
                                {
                                    case BeehiveHttpConsts.MultiPartFormDataContentType:
                                        foreach (var file in request.Form.Files)
                                        {
                                            // Combine tempDirectory with file path to respect directory structure.
                                            var filePath = Path.Combine(tempDirectory, file.FileName);

                                            // Ensure directory structure exists.
                                            var parentDirPath = Path.GetDirectoryName(filePath);
                                            if (!string.IsNullOrEmpty(parentDirPath))
                                                Directory.CreateDirectory(parentDirPath);

                                            // Save file content to the determined path.
                                            await using var fileStream = new FileStream(filePath, FileMode.Create,
                                                FileAccess.Write);
                                            await file.CopyToAsync(fileStream, cancellationToken);
                                        }

                                        break;

                                    case BeehiveHttpConsts.ApplicationTarContentType:
                                        await using (var tarInput = new TarInputStream(request.Body, Encoding.UTF8))
                                        {
                                            while (await tarInput.GetNextEntryAsync(cancellationToken) is
                                                   { } entry)
                                            {
                                                var outputPath = Path.Combine(tempDirectory, entry.Name);
                                                var parentDir = Path.GetDirectoryName(outputPath);
                                                if (parentDir != null && !Directory.Exists(parentDir))
                                                    Directory.CreateDirectory(parentDir);

                                                if (!entry.IsDirectory)
                                                {
                                                    await using var outputStream = File.Create(outputPath);
                                                    await tarInput.CopyEntryContentsAsync(outputStream,
                                                        cancellationToken);
                                                }
                                            }
                                        }

                                        break;

                                    default:
                                        throw new ArgumentException(
                                            "Invalid content-type for directory upload",
                                            nameof(contentType));
                                }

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

                return Results.Json(
                    new ChunkReferenceDto(reference),
                    CommonConsts.SwarmJsonSerializerOptions,
                    statusCode: StatusCodes.Status201Created);
            });

        // Helpers.
        private static IResult NewPermanentRedirectResult(SwarmAddress address, QueryString queryString) =>
            Results.Redirect("/bzz/" + address + queryString, permanent: true, preserveMethod: true);
        
        [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The chunk store is disposed with the response, which streams through it")]
        private async Task<IResult> ReplyToBzzReadAsync(
            string strAddress,
            bool onlyHeaders,
            RedundancyLevel redundancyLevel,
            RedundancyStrategy redundancyStrategy, 
            bool redundancyStrategyFallback)
        {
            var httpContext = httpContextAccessor.HttpContext!;
            
            // Normalize address and redirect to it:
            // - append '/' if strAddress is only a hash, and a final slash is missing
            var address = SwarmAddress.FromString(strAddress);
            if (address.ToString() != strAddress)
                return NewPermanentRedirectResult(address, httpContext.Request.QueryString);
            
            // Decode manifest. The store lives as long as the response: the data stream of a full content reads the
            // chunks through it, and the store saves the ones read from the nodes, while the body is written.
            var chunkStore = new BeehiveChunkStore(beeNodeLiveManager, dbContext, logger, serializerModifierAccessor);
            httpContext.Response.RegisterForDisposeAsync(chunkStore);
#pragma warning disable CA1849
            var manifest = ReferencedMantarayManifest.BuildNew(
                address.Reference,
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
                address = new SwarmAddress(wrappedChunk.Hash, address.Path);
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
                    address.Path,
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
            
                // Return result.
                //if only headers
                if (onlyHeaders)
                {
                    if (resourceInfo.IsFromErrorDoc)
                        throw new KeyNotFoundException();// return new BeeNotFoundResult();
                    
                    var chunk = await chunkStore.GetAsync(resourceInfo.Result.Reference.Hash);
                    if (chunk is not SwarmCac cac) //bzz content can only be read from cac
                        throw new KeyNotFoundException();// return new BeeBadRequestResult();
                    
                    ulong dataLength;
                    if (resourceInfo.Result.Reference.IsEncrypted)
                    {
                        ChunkEncrypter.DecryptChunk(
                            cac,
                            resourceInfo.Result.Reference.EncryptionKey!.Value,
                            new Hasher(),
                            out var decryptedSpanData);
                        dataLength = SwarmCac.SpanToLength(decryptedSpanData[..SwarmCac.SpanSize].Span);
                    }
                    else
                        dataLength = SwarmCac.SpanToLength(cac.Span.Span);
                    
                    httpContext.Response.ContentLength = (long)dataLength;
                    httpContext.Response.ContentType = mimeType;
                    return Results.Ok();
                }

                //if full content
                var dataStream = await ChunkDataStream.BuildNewAsync(
                    resourceInfo.Result.Reference,
                    chunkStore,
                    redundancyLevel,
                    redundancyStrategy,
                    redundancyStrategyFallback);

                //range processing emits non-safelisted Accept-Ranges (and Content-Range on partial responses).
                httpContext.Response.Headers.ExposeHeaders(HeaderNames.AcceptRanges, HeaderNames.ContentRange);
                httpContext.Response.StatusCode = resourceInfo.IsFromErrorDoc ? 404 : 200;
                return Results.File(dataStream, contentType: mimeType, enableRangeProcessing: true);
            }
            catch (ManifestExplicitRedirectException e)
            {
                // Permanent redirect.
                var redirectAddress = new SwarmAddress(address.Reference, e.RedirectToPath);
                return NewPermanentRedirectResult(redirectAddress, httpContext.Request.QueryString);
            }
        }
    }
}