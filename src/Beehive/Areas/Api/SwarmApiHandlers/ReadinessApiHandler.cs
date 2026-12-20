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
using Etherna.Beehive.Services.Extensions;
using Etherna.Beehive.Services.Utilities;
using Etherna.MongoDB.Bson;
using Etherna.MongoDB.Driver;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Etherna.Beehive.Areas.Api.SwarmApiHandlers
{
    public sealed class ReadinessApiHandler(
        IBeeNodeLiveManager beeNodeLiveManager,
        IBeehiveDbContext dbContext,
        ILogger<ReadinessApiHandler> logger)
        : IReadinessApiHandler
    {
        // Consts.
        /* The time the db has to answer the ping. Below the 5 seconds the SwarmSdk client gives a node to answer its
         * readiness, so that a db not answering reads as not ready, instead of as a call that timed out. */
        private static readonly TimeSpan DbPingTimeout = TimeSpan.FromSeconds(2);

        // Methods.
        public async Task<IResult> GetReadinessStatusAsync()
        {
            // Beehive serves with at least a node alive, as the last heartbeat left them, with no migration holding
            // the db in this instance, when Scrinium refuses the requests on it, and with the db answering.
            var isReady = beeNodeLiveManager.HealthyNodes.Any() &&
                          !dbContext.Engine.IsExclusiveWriteEnabled;
            if (isReady)
            {
                try
                {
                    using var timeoutSource = new CancellationTokenSource(DbPingTimeout);
                    await dbContext.Engine.Database.RunCommandAsync(
                        new BsonDocumentCommand<BsonDocument>(new BsonDocument("ping", 1)),
                        cancellationToken: timeoutSource.Token);
                }
                catch (Exception e) when (e is MongoException or OperationCanceledException or TimeoutException)
                {
                    logger.ReadinessDbPingFailed(e);
                    isReady = false;
                }
            }

            // Bee answers a node not ready with 400 and this same body, not with its error body.
            return Results.Json(
                new ReadinessDto(
                    isReady ? "ready" : "notReady",
                    CommonConsts.BeehiveVersion,
                    CommonConsts.SwarmApiVersion),
                CommonConsts.SwarmJsonSerializerOptions,
                statusCode: isReady ? StatusCodes.Status200OK : StatusCodes.Status400BadRequest);
        }
    }
}