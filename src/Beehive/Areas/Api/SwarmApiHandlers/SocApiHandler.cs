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
using Etherna.SwarmSdk.Hashing;
using Etherna.SwarmSdk.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace Etherna.Beehive.Areas.Api.SwarmApiHandlers
{
    public sealed class SocApiHandler(
        IBeeNodeLiveManager beeNodeLiveManager,
        IDataService dataService,
        IBeehiveDbContext dbContext,
        IHttpContextAccessor httpContextAccessor,
        ILogger<SocApiHandler> logger,
        ISerializerModifierAccessor serializerModifierAccessor)
        : ISocApiHandler
    {
        public Task<IResult> ResolveSocAsync(
            EthAddress owner,
            SwarmSocIdentifier id,
            bool onlyRootChunk,
            RedundancyStrategy redundancyStrategy,
            bool redundancyStrategyFallback) =>
            ExceptionHandler.RunAsync(ApiVersion.Swarm, async () =>
            {
                var httpContext = httpContextAccessor.HttpContext!;

                // Try find soc. The store lives as long as the response: the data stream of the wrapped content reads
                // the chunks through it, and the store saves the ones read from the nodes, while the body is written.
                var chunkStore = new BeehiveChunkStore(beeNodeLiveManager, dbContext, logger, serializerModifierAccessor);
                httpContext.Response.RegisterForDisposeAsync(chunkStore);
                var chunk = await chunkStore.TryGetAsync(
                    SwarmSoc.BuildHash(id, owner, new Hasher())).ConfigureAwait(false);

                // Bee's answers: a chunk nobody wrote is not found, data that isn't a soc at a soc address is a bad request.
                if (chunk is null)
                    throw new KeyNotFoundException("Single owner chunk not found");
                if (chunk is not SwarmSoc soc)
                    throw new SwarmChunkTypeException(chunk, "Chunk is not a single owner chunk");
            
                // Build response headers.
                var response = httpContext.Response;
                response.Headers.Append(SwarmHttpConsts.SwarmSocSignatureHeader, soc.Signature.ToString());
                response.Headers.ExposeHeaders(SwarmHttpConsts.SwarmSocSignatureHeader);
            
                // Return content.
                //if only root, returns the wrapped chunk as it is, span and data, as bee does
                if (onlyRootChunk)
                    return Results.File(
                        soc.InnerChunk.GetFullPayloadToByteArray(),
                        contentType: BeehiveHttpConsts.ApplicationOctetStreamContentType);

                //else return joined data, tagged with the reference of the wrapped content as bee does: the file
                //result answers the preconditions on the entity tag. Range processing emits non-safelisted
                //Accept-Ranges (and Content-Range on partial responses).
                response.Headers.ExposeHeaders(HeaderNames.AcceptRanges, HeaderNames.ContentRange, HeaderNames.ETag);
                var dataStream = ChunkDataStream.BuildNew(
                    soc.InnerChunk,
                    chunkStore,
                    redundancyStrategy,
                    redundancyStrategyFallback);
                return Results.File(
                    dataStream,
                    BeehiveHttpConsts.ApplicationOctetStreamContentType,
                    entityTag: dataStream.Reference.ToEntityTag(),
                    enableRangeProcessing: true);
            });

        public Task<IResult> UploadSocAsync(
            EthAddress owner,
            SwarmSocIdentifier id,
            string signature,
            PostageBatchId? batchId,
            PostageStamp? postageStamp,
            Stream dataStream,
            bool pinContent) =>
            ExceptionHandler.RunAsync(ApiVersion.Swarm, async () =>
            {
                if (!batchId.HasValue && postageStamp == null)
                    throw new ArgumentNullException(nameof(batchId), "Batch id or postage stamp are required");
                if (batchId.HasValue && postageStamp != null && batchId.Value != postageStamp.Value.BatchId)
                    throw new ArgumentException("Postage batch Id doesn't match with postage stamp's batch Id");
                
                // Read data.
                byte[] data;
                using (var dataMemoryStream = new MemoryStream())
                {
                    await dataStream.CopyToAsync(dataMemoryStream);
                    data = dataMemoryStream.ToArray();
                }
                
                if (data.Length < SwarmCac.SpanSize)
                    throw new ArgumentOutOfRangeException(nameof(dataStream), data.Length, $"Data is smaller than {SwarmCac.SpanSize} bytes");
                if (data.Length > SwarmCac.SpanDataSize)
                    throw new ArgumentOutOfRangeException(nameof(dataStream), data.Length, $"Data exceeds max size of {SwarmCac.SpanDataSize} bytes");
                
                // Build SOC chunk.
                var hasher = new Hasher();
                var chunkBmt = new SwarmChunkBmt(hasher);
                var soc = new SwarmSoc(
                    id,
                    owner,
                    new SwarmCac(chunkBmt.Hash(data), data),
                    null,
                    signature);
                soc.BuildHash(hasher);
                
                // Validate new SOC chunk.
                if (!soc.ValidateSoc(hasher))
                    throw new ArgumentException("Invalid chunk");

                // Stamp and store chunk.
                var chunkReference = await dataService.UploadAsync(
                    batchId ?? postageStamp?.BatchId ?? throw new InvalidOperationException(),
                    owner,
                    false,
                    pinContent,
                    async (chunkStore, postageStamper, cancellationToken) =>
                    {
                        postageStamper.Stamp(soc.Hash);
                        await chunkStore.AddAsync(soc, cancellationToken).ConfigureAwait(false);

                        return new SwarmReference(soc.Hash, null);
                    },
                    postageStamp is null
                        ? null
                        : new Dictionary<SwarmHash, PostageStamp>
                        {
                            [soc.Hash] = postageStamp.Value
                        });

                return Results.Json(
                    new ChunkReferenceDto(chunkReference),
                    CommonConsts.SwarmJsonSerializerOptions,
                    statusCode: StatusCodes.Status201Created);
            });
    }
}