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
using Etherna.Beehive.Persistence;
using Etherna.Beehive.Services.Domain;
using Etherna.Beehive.Services.Utilities;
using Etherna.Scrinium.Core.Serialization.Modifiers;
using Etherna.SwarmSdk.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Etherna.Beehive.Areas.Api.SwarmApiHandlers
{
    public sealed class ChunksApiHandler(
        IBeeNodeLiveManager beeNodeLiveManager,
        IDataService dataService,
        IBeehiveDbContext dbContext,
        ILogger<ChunksApiHandler> logger,
        ISerializerModifierAccessor serializerModifierAccessor)
        : IChunksApiHandler
    {
        public Task<IResult> DownloadChunkAsync(SwarmHash hash) =>
            ExceptionHandler.RunAsync(ApiVersion.Swarm, async () =>
            {
                await using var chunkStore = new BeehiveChunkStore(
                    beeNodeLiveManager,
                    dbContext,
                    logger,
                    serializerModifierAccessor);

                var chunk = await chunkStore.GetAsync(hash);

                return Results.File(
                    chunk.GetFullPayload().ToArray(),
                    BeehiveHttpConsts.BinaryOctetStreamContentType);
            });

        public Task<IResult> GetChunkHeadersAsync(SwarmHash hash) =>
            ExceptionHandler.RunAsync(ApiVersion.Swarm, async () =>
            {
                await using var chunkStore = new BeehiveChunkStore(
                    beeNodeLiveManager,
                    dbContext,
                    logger,
                    serializerModifierAccessor);

                var hasChunk = await chunkStore.HasChunkAsync(hash);
                return hasChunk ? Results.Ok() : Results.NotFound();
            });

        public Task<IResult> BulkUploadChunksAsync(Stream dataStream, PostageBatchId batchId) =>
            ExceptionHandler.RunAsync(ApiVersion.Swarm, async () =>
            {
                ArgumentNullException.ThrowIfNull(dataStream);
                
                // Read payload.
                byte[] payload;
                await using (var memoryStream = new MemoryStream())
                {
                    await dataStream.CopyToAsync(memoryStream);
                    payload = memoryStream.ToArray();
                }
                
                // Try to consume data from request.
                var chunkBmt = new SwarmChunkBmt();
                List<SwarmCac> chunks = [];
                for (int i = 0; i < payload.Length;)
                {
                    //read chunk size
                    var chunkSize = ReadUshort(payload.AsSpan()[i..(i + sizeof(ushort))]);
                    i += sizeof(ushort);
                    if (chunkSize > SwarmCac.SpanDataSize)
                        throw new InvalidOperationException("Invalid chunk size");

                    //read and hash chunk payload
                    var chunkPayload = payload[i..(i + chunkSize)];
                    i += chunkSize;
                    
                    var hash = chunkBmt.Hash(chunkPayload);
                    chunkBmt.Clear();
                    var chunk = new SwarmCac(hash, chunkPayload);
                    chunks.Add(chunk);
                    
                    //verify hash
                    var checkHash = ReadSwarmHash(payload.AsSpan()[i..(i + SwarmHash.HashSize)]);
                    i += SwarmHash.HashSize;
                    if (checkHash != hash)
                        throw new InvalidDataException("Invalid hash with provided data");
                }
                
                // Store chunk.
                await dataService.UploadAsync(
                    batchId,
                    null,
                    false,
                    false,
                    async (chunkStore, postageStamper, cancellationToken) =>
                    {
                        foreach (var chunk in chunks)
                        {
                            postageStamper.Stamp(chunk.Hash);
                            await chunkStore.AddAsync(chunk, cancellationToken);
                        }

                        return new SwarmReference(SwarmHash.Zero, null);
                    });

                // Reply.
                return Results.Created();
            });

        public Task<IResult> UploadChunkAsync(Stream dataStream, PostageBatchId? batchId, PostageStamp? postageStamp) =>
            ExceptionHandler.RunAsync(ApiVersion.Swarm, async () =>
            {
                ArgumentNullException.ThrowIfNull(dataStream);
            
                // Read payload.
                byte[] payload;
                await using (var memoryStream = new MemoryStream())
                {
                    await dataStream.CopyToAsync(memoryStream);
                    payload = memoryStream.ToArray();
                }
            
                if (payload.Length < SwarmCac.SpanSize)
                    throw new ArgumentOutOfRangeException(nameof(dataStream), payload.Length, $"Data is smaller than {SwarmCac.SpanSize} bytes");

                // Build chunk. As Bee, data within cac size limits is a cac, larger data can only be a soc.
                var chunkBmt = new SwarmChunkBmt();
                SwarmChunk chunk;
                if (payload.Length <= SwarmCac.SpanDataSize)
                {
                    //hash content addressed chunk
                    var hash = chunkBmt.Hash(
                        payload[..SwarmCac.SpanSize].ToArray(),
                        payload[SwarmCac.SpanSize..].ToArray());
                    chunk = new SwarmCac(hash, payload);
                }
                else
                {
                    //parse and validate single owner chunk
                    var soc = SwarmSoc.BuildFromBytes(null, payload, chunkBmt);
                    if (!soc.ValidateSoc(chunkBmt.Hasher))
                        throw new ArgumentException("Invalid single owner chunk");
                    chunk = soc;
                }

                // Recover batch owner, if required.
                EthAddress? owner = null;
                if (postageStamp != null)
                    owner = postageStamp.Value.RecoverBatchOwner(chunk.Hash, chunkBmt.Hasher);
            
                // Store chunk.
                var reference = await dataService.UploadAsync(
                    batchId ?? postageStamp?.BatchId ?? throw new InvalidOperationException(),
                    owner,
                    false,
                    false,
                    async (chunkStore, postageStamper, cancellationToken) =>
                    {
                        postageStamper.Stamp(chunk.Hash);
                        await chunkStore.AddAsync(chunk, cancellationToken);

                        return new SwarmReference(chunk.Hash, null);
                    },
                    postageStamp is null
                        ? null
                        : new Dictionary<SwarmHash, PostageStamp>
                        {
                            [chunk.Hash] = postageStamp.Value
                        });
            
                return Results.Json(
                    new ChunkReferenceDto(reference),
                    CommonConsts.SwarmJsonSerializerOptions,
                    statusCode: StatusCodes.Status201Created);
            });
        
        // Helpers.
        private static SwarmHash ReadSwarmHash(Span<byte> payload)
        {
            if (payload.Length != SwarmHash.HashSize)
                throw new ArgumentOutOfRangeException(nameof(payload));
            
            var valueByteArray = new byte[SwarmHash.HashSize];
            for (int i = 0; i < valueByteArray.Length; i++)
                valueByteArray[i] = payload[i];
            return SwarmHash.FromByteArray(valueByteArray);
        }
        
        private static ushort ReadUshort(Span<byte> payload)
        {
            if (payload.Length != sizeof(ushort))
                throw new ArgumentOutOfRangeException(nameof(payload));
            
            var valueByteArray = new byte[sizeof(ushort)];
            for (int i = 0; i < valueByteArray.Length; i++)
                valueByteArray[i] = payload[i];
            return BitConverter.ToUInt16(valueByteArray);
        }
    }
}