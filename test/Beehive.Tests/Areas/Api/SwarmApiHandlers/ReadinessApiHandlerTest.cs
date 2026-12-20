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
using Etherna.Beehive.Persistence;
using Etherna.Beehive.Services.Utilities.Models;
using Etherna.MongoDB.Bson;
using Etherna.MongoDB.Driver;
using Etherna.Scrinium.Core;
using Etherna.SwarmSdk.Stores;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Etherna.Beehive.Areas.Api.SwarmApiHandlers
{
    public class ReadinessApiHandlerTest
    {
        // Fields.
        private readonly Mock<IMongoDatabase> databaseMock = new();
        private readonly Mock<IBeehiveDbContext> dbContextMock = new();
        private readonly Mock<IDbContextEngine> engineMock = new();

        // Constructor.
        public ReadinessApiHandlerTest()
        {
            // No migration holds the db and the db answers the ping, unless a test says otherwise.
            databaseMock.Setup(d => d.RunCommandAsync(
                    It.IsAny<Command<BsonDocument>>(),
                    It.IsAny<ReadPreference>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new BsonDocument("ok", 1));
            engineMock.Setup(e => e.Database).Returns(databaseMock.Object);
            dbContextMock.Setup(c => c.Engine).Returns(engineMock.Object);
        }

        // Data.
        public static TheoryData<Exception> DbPingFailures =>
        [
            new MongoException("The db dropped the connection"),
            new TimeoutException("The driver found no server to ask")
        ];

        // Tests.
        [Theory]
        [MemberData(nameof(DbPingFailures))]
        public async Task AnswersNotReadyWhenTheDbFailsThePing(Exception pingFailure)
        {
            // Setup.
            databaseMock.Setup(d => d.RunCommandAsync(
                    It.IsAny<Command<BsonDocument>>(),
                    It.IsAny<ReadPreference>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(pingFailure);

            // Action.
            var (statusCode, body) = await GetReadinessAsync(HandlerTestEnvironment.NewAliveNode(new MemoryChunkStore()));

            // Assert.
            AssertNotReady(statusCode, body);
        }

        [Fact]
        public async Task AnswersNotReadyWhenTheDbKeepsThePingWaiting()
        {
            // Setup.
            //a db answering after longer than a client of the readiness waits: only the bound of the handler ends the ping before
            databaseMock.Setup(d => d.RunCommandAsync(
                    It.IsAny<Command<BsonDocument>>(),
                    It.IsAny<ReadPreference>(),
                    It.IsAny<CancellationToken>()))
                .Returns(async (Command<BsonDocument> _, ReadPreference _, CancellationToken cancellationToken) =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
                    return new BsonDocument("ok", 1);
                });

            // Action.
            var (statusCode, body) = await GetReadinessAsync(HandlerTestEnvironment.NewAliveNode(new MemoryChunkStore()));

            // Assert.
            AssertNotReady(statusCode, body);
        }

        [Fact]
        public async Task AnswersNotReadyWhileAMigrationHoldsTheDb()
        {
            // Setup.
            //the exclusive access of Scrinium, open in this instance: the requests on the db are refused meanwhile
            engineMock.Setup(e => e.IsExclusiveWriteEnabled).Returns(true);

            // Action.
            var (statusCode, body) = await GetReadinessAsync(HandlerTestEnvironment.NewAliveNode(new MemoryChunkStore()));

            // Assert.
            AssertNotReady(statusCode, body);
        }

        [Fact]
        public async Task AnswersNotReadyWithNoNodeAlive()
        {
            // Action.
            var (statusCode, body) = await GetReadinessAsync(null);

            // Assert.
            AssertNotReady(statusCode, body);
        }

        [Fact]
        public async Task AnswersReadyWithANodeAliveAndTheDbAnswering()
        {
            // Action.
            var (statusCode, body) = await GetReadinessAsync(HandlerTestEnvironment.NewAliveNode(new MemoryChunkStore()));

            // Assert.
            Assert.Equal(StatusCodes.Status200OK, statusCode);
            Assert.Equal(["status", "version", "apiVersion"], body.EnumerateObject().Select(p => p.Name));
            Assert.Equal("ready", body.GetProperty("status").GetString());

            //the version names beehive before a semver of three parts, the api version is a plain semver as bee's
            Assert.Matches(@"^beehive-\d+\.\d+\.\d+$", body.GetProperty("version").GetString());
            Assert.Matches(@"^\d+\.\d+\.\d+$", body.GetProperty("apiVersion").GetString());
        }

        // Helpers.
        private static void AssertNotReady(int statusCode, JsonElement body)
        {
            //bee's answer of a node not ready: 400 with the body of the readiness, not the one of an error
            Assert.Equal(StatusCodes.Status400BadRequest, statusCode);
            Assert.Equal(["status", "version", "apiVersion"], body.EnumerateObject().Select(p => p.Name));
            Assert.Equal("notReady", body.GetProperty("status").GetString());
        }

        private async Task<(int StatusCode, JsonElement Body)> GetReadinessAsync(BeeNodeLiveInstance? aliveNode)
        {
            var environment = new HandlerTestEnvironment(aliveNode);
            var handler = new ReadinessApiHandler(
                environment.BeeNodeLiveManager,
                dbContextMock.Object,
                NullLogger<ReadinessApiHandler>.Instance);

            await environment.ExecuteSwarmApiAsync(handler.GetReadinessStatusAsync);

            return (environment.HttpContext.Response.StatusCode, JsonElement.Parse(environment.GetResponseBody()));
        }
    }
}
