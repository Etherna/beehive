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
using Etherna.SwarmSdk.Hashing;
using Etherna.SwarmSdk.Models;
using Etherna.SwarmSdk.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using Nethereum.Hex.HexConvertors.Extensions;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Etherna.Beehive.Areas.Api.SwarmApiHandlers
{
    public sealed class FeedsApiHandler(
        IBeeNodeLiveManager beeNodeLiveManager,
        IDataService dataService,
        IBeehiveDbContext dbContext,
        IFeedService feedService,
        IHttpContextAccessor httpContextAccessor,
        ILogger<FeedsApiHandler> logger,
        ISerializerModifierAccessor serializerModifierAccessor)
        : IFeedsApiHandler
    {
        public Task<IResult> CreateFeedRootManifestAsync(
            EthAddress owner,
            SwarmFeedTopic topic,
            SwarmFeedType type,
            PostageBatchId batchId,
            ushort compactLevel,
            bool pinContent) =>
            ExceptionHandler.RunAsync(ApiVersion.Swarm, async () =>
            {
                var reference = await dataService.UploadAsync(
                    batchId,
                    null,
                    compactLevel > 0,
                    pinContent,
                    async (chunkStore, postageStamper, cancellationToken) =>
                    {
                        SwarmFeedBase swarmFeed = type switch
                        {
                            SwarmFeedType.Epoch => new SwarmEpochFeed(owner, topic),
                            SwarmFeedType.Sequence => new SwarmSequenceFeed(owner, topic),
                            _ => throw new InvalidOperationException(),
                        };
                    
                        return await feedService.UploadFeedManifestAsync(
                            swarmFeed,
                            new Hasher(),
                            compactLevel,
                            postageStamper,
                            chunkStore,
                            cancellationToken);
                    });

                return Results.Json(
                    new ChunkReferenceDto(reference),
                    CommonConsts.SwarmJsonSerializerOptions,
                    statusCode: StatusCodes.Status201Created);
            });

        public Task<IResult> FindFeedUpdateAsync(
            EthAddress owner,
            SwarmFeedTopic topic,
            long? at,
            ulong? after,
            byte? afterLevel,
            SwarmFeedType type,
            bool onlyRootChunk,
            RedundancyStrategy redundancyStrategy,
            bool redundancyStrategyFallback) =>
            ExceptionHandler.RunAsync(ApiVersion.Swarm, async () =>
            {
                // Init.
                at ??= DateTimeOffset.UtcNow.ToUnixTimeSeconds();

                // Build feed.
                SwarmFeedBase feed = type switch
                {
                    SwarmFeedType.Epoch => new SwarmEpochFeed(owner, topic),
                    SwarmFeedType.Sequence => new SwarmSequenceFeed(owner, topic),
                    _ => throw new InvalidOperationException()
                };
                SwarmFeedIndexBase? afterFeedIndex = after is null
                    ? null
                    : type switch
                    {
                        SwarmFeedType.Epoch => new SwarmEpochFeedIndex(after.Value,
                            afterLevel ?? SwarmEpochFeedIndex.MaxLevel, new Hasher()),
                        SwarmFeedType.Sequence => new SwarmSequenceFeedIndex(after.Value),
                        _ => throw new InvalidOperationException(),
                    };

                // Find feed chunk at given moment. The store lives as long as the response: the data stream of the
                // wrapped content reads the chunks through it, and the store saves the ones read from the nodes,
                // while the body is written.
                var httpContext = httpContextAccessor.HttpContext!;
                var chunkStore = new BeehiveChunkStore(beeNodeLiveManager, dbContext, logger, serializerModifierAccessor);
                httpContext.Response.RegisterForDisposeAsync(chunkStore);
                var feedChunk = await feed.TryFindFeedChunkAtAsync(
                    at.Value,
                    afterFeedIndex,
                    chunkStore,
                    new Hasher());
                if (feedChunk is null)
                    throw new KeyNotFoundException("No feed update found");

                // Keep compatibility with Bee, and return next feed index if it's a sequence feed.
                // Otherwise, it wouldn't be required because returning the current sequence index
                // to find the next is trivial (prev+1). Instead, in case of an epoch feed, we would need
                // an actual "at" value to compose it. In both cases better to do client side.
                var nextFeedIndex = type == SwarmFeedType.Sequence ? feedChunk.Index.GetNext(0) : null;

                // Resolve wrapped chunk from feed chunk, auto-detecting legacy (v1) vs current (v2) payload.
                var resolvedChunk = await feedChunk.ResolveWrappedChunkAsync(new SwarmChunkBmt(), chunkStore);
                var wrappedChunk = resolvedChunk.Chunk;

                // Build response headers.
                var currentIndexBytes = feedChunk.Index.MarshalBinary();
                var nextIndexBytes = nextFeedIndex?.MarshalBinary();
                var signature = feedChunk.Signature!.Value;

                var response = httpContext.Response;
                response.Headers.Append(SwarmHttpConsts.SwarmFeedIndexHeader, currentIndexBytes.ToHex());
                if (nextIndexBytes != null)
                    response.Headers.Append(SwarmHttpConsts.SwarmFeedIndexNextHeader, nextIndexBytes.ToHex());
                response.Headers.Append(SwarmHttpConsts.SwarmFeedResolvedVersionHeader, resolvedChunk.Version.ToHeaderValue());
                response.Headers.Append(SwarmHttpConsts.SwarmSocSignatureHeader, signature.ToString());
                response.Headers.ExposeHeaders(
                    SwarmHttpConsts.SwarmFeedIndexHeader,
                    SwarmHttpConsts.SwarmFeedIndexNextHeader,
                    SwarmHttpConsts.SwarmFeedResolvedVersionHeader,
                    SwarmHttpConsts.SwarmSocSignatureHeader);
                response.Headers.SetNoCache(); //disable cache

                // Return content.
                //if only root, returns the wrapped chunk as it is, span and data, as bee does
                if (onlyRootChunk)
                    return Results.File(
                        wrappedChunk.GetFullPayloadToByteArray(),
                        contentType: BeehiveHttpConsts.ApplicationOctetStreamContentType);

                //else return joined data, tagged with the reference of the wrapped content as bee does: the file
                //result answers the preconditions on the entity tag. Range processing emits non-safelisted
                //Accept-Ranges (and Content-Range on partial responses).
                response.Headers.ExposeHeaders(HeaderNames.AcceptRanges, HeaderNames.ContentRange, HeaderNames.ETag);
                var dataStream = ChunkDataStream.BuildNew(
                    wrappedChunk,
                    chunkStore,
                    redundancyStrategy,
                    redundancyStrategyFallback);
                return Results.File(
                    dataStream,
                    BeehiveHttpConsts.ApplicationOctetStreamContentType,
                    entityTag: dataStream.Reference.ToEntityTag(),
                    enableRangeProcessing: true);
            });
    }
}