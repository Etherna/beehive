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
using Etherna.SwarmSdk.Hashing.Pipeline;
using Etherna.SwarmSdk.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using System.IO;
using System.Threading.Tasks;

namespace Etherna.Beehive.Areas.Api.SwarmApiHandlers
{
    public sealed class BytesApiHandler(
        IBeeNodeLiveManager beeNodeLiveManager,
        IDataService dataService,
        IBeehiveDbContext dbContext,
        IHttpContextAccessor httpContextAccessor,
        ILogger<BytesApiHandler> logger,
        ISerializerModifierAccessor serializerModifierAccessor)
        : IBytesApiHandler
    {
        public Task<IResult> DownloadBytesAsync(
            SwarmReference reference,
            RedundancyLevel redundancyLevel,
            RedundancyStrategy redundancyStrategy,
            bool redundancyStrategyFallback) =>
            ExceptionHandler.RunAsync(ApiVersion.Swarm, async () =>
            {
                var httpContext = httpContextAccessor.HttpContext!;

                //the store lives as long as the response: the data stream reads the chunks through it, and the store
                //saves the ones read from the nodes, while the body is written, after this handler returned.
                var chunkStore = new BeehiveChunkStore(beeNodeLiveManager, dbContext, logger, serializerModifierAccessor);
                httpContext.Response.RegisterForDisposeAsync(chunkStore);
                var dataStream = await ChunkDataStream.BuildNewAsync(
                    reference,
                    chunkStore,
                    redundancyLevel,
                    redundancyStrategy,
                    redundancyStrategyFallback);

                //the file result answers the preconditions on the entity tag, and writes no body on HEAD. Range
                //processing emits non-safelisted Accept-Ranges (and Content-Range on partial responses).
                httpContext.Response.Headers.ExposeHeaders(
                    HeaderNames.AcceptRanges,
                    HeaderNames.ContentRange,
                    HeaderNames.ETag);
                return Results.Stream(
                    dataStream,
                    BeehiveHttpConsts.ApplicationOctetStreamContentType,
                    entityTag: dataStream.Reference.ToEntityTag(),
                    enableRangeProcessing: true);
            });

        public Task<IResult> UploadBytesAsync(
            Stream dataStream,
            PostageBatchId batchId,
            ushort compactLevel,
            bool encrypt,
            bool pinContent,
            RedundancyLevel redundancyLevel) =>
            ExceptionHandler.RunAsync(ApiVersion.Swarm, async () =>
            {
                var reference = await dataService.UploadAsync(
                    batchId: batchId,
                    batchOwner: null,
                    useChunkCompaction: compactLevel > 0,
                    pinContent: pinContent,
                    chunkingFuncAsync: async (chunkStore, postageStamper, cancellationToken) =>
                    {
                        using var fileHasherPipeline = HasherPipelineBuilder.BuildNewHasherPipeline(
                            chunkStore,
                            postageStamper,
                            redundancyLevel,
                            encrypt,
                            compactLevel,
                            null);
                        return await fileHasherPipeline.HashDataAsync(dataStream, cancellationToken);
                    });

                return Results.Json(
                    new ChunkReferenceDto(reference),
                    CommonConsts.SwarmJsonSerializerOptions,
                    statusCode: StatusCodes.Status201Created);
            });
    }
}