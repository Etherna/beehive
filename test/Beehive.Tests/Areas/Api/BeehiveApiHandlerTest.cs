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

using Etherna.Beehive.Areas.Api.InputModels;
using Etherna.Beehive.Domain.Models;
using Etherna.Beehive.Persistence;
using Etherna.Beehive.Services.Domain;
using Etherna.Beehive.Services.Utilities;
using Etherna.Beehive.Services.Utilities.Models;
using Etherna.Scrinium.Core;
using Etherna.SwarmSdk;
using Etherna.SwarmSdk.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Etherna.Beehive.Areas.Api
{
    public class BeehiveApiHandlerTest
    {
        // Consts.
        private const string CheckId = "check-1";

        // Fields.
        private readonly Mock<IBeeNodeLiveManager> beeNodeLiveManagerMock = new();
        private readonly BeehiveApiHandler handler;
        private readonly Mock<INodePinsImportService> nodePinsImportServiceMock = new();
        private readonly Mock<IPinsCheckService> pinsCheckServiceMock = new();

        // Constructor.
        public BeehiveApiHandlerTest()
        {
            handler = new BeehiveApiHandler(
                new Mock<IBeehiveDbContext>().Object,
                beeNodeLiveManagerMock.Object,
                new Mock<IChunksMigrationService>().Object,
                NullLogger<BeehiveApiHandler>.Instance,
                nodePinsImportServiceMock.Object,
                pinsCheckServiceMock.Object);
        }

        // Tests.

        [Theory]
        [InlineData(null)]
        [InlineData(true)]
        [InlineData(false)]
        public async Task DeletePinsChecksAnswersTheNumberOfDeletedChecks(bool? failed)
        {
            // Setup.
            pinsCheckServiceMock.Setup(s => s.DeleteChecksAsync(failed, It.IsAny<CancellationToken>()))
                .ReturnsAsync(3);

            // Action.
            var result = await handler.DeletePinsChecksAsync(failed, CancellationToken.None);
            var (statusCode, body) = await ExecuteResultAsync(result);

            // Assert.
            Assert.Equal(StatusCodes.Status200OK, statusCode);
            Assert.Equal("3", body);
        }

        [Theory]
        [InlineData(false, null)]
        [InlineData(true, NodePinImportOutcome.Failed)]
        public async Task GetNodePinImportsAnswersTheRecordsOfTheImportOfTheAskedOutcomeAndPage(
            bool failedOnly,
            NodePinImportOutcome? expectedOutcome)
        {
            // Setup.
            //the node is not alive: whether a content is on it is not known
            var import = new NodePinsImport("node-1", false);
            ReflectionHelper.SetValue(import, i => i.Id, "import-1");
            var record = new NodePinImport(import, "node-1", Reference(1));
            ReflectionHelper.SetValue(record, r => r.Id, "record-1");
            record.SetFailed("1 chunks missing on the node");
            nodePinsImportServiceMock.Setup(s => s.GetPinImportsAsync("node-1", "import-1", expectedOutcome, 2, 50))
                .ReturnsAsync([record]);
            beeNodeLiveManagerMock.Setup(m => m.GetBeeNodeLiveInstanceAsync("node-1"))
                .ReturnsAsync(new BeeNodeLiveInstance("node-1", new Mock<ISwarmClient>().Object, true, NullLogger.Instance));

            // Action.
            var result = await handler.GetNodePinImportsAsync("node-1", "import-1", failedOnly, 2, 50);
            var (statusCode, body) = await ExecuteResultAsync(result);

            // Assert.
            Assert.Equal(StatusCodes.Status200OK, statusCode);
            var answeredRecord = Assert.Single(JsonDocument.Parse(body).RootElement.EnumerateArray());
            Assert.Equal("record-1", answeredRecord.GetProperty("id").GetString());
            Assert.Equal(JsonValueKind.Null, answeredRecord.GetProperty("isOnNode").ValueKind);
        }

        [Fact]
        public async Task GetPinsCheckAnswersNotFoundForACheckBeehiveDoesNotHave()
        {
            // Setup.
            pinsCheckServiceMock.Setup(s => s.GetCheckAsync("unknown", It.IsAny<CancellationToken>()))
                .ThrowsAsync(new KeyNotFoundException());

            // Action.
            var result = await handler.GetPinsCheckAsync("unknown", CancellationToken.None);
            var (statusCode, _) = await ExecuteResultAsync(result);

            // Assert.
            Assert.Equal(StatusCodes.Status404NotFound, statusCode);
        }

        [Fact]
        public async Task GetPinsCheckAnswersTheCheckOfTheId()
        {
            // Setup.
            var check = NewCheck(CheckId);
            check.Start(7, [PinCheckOutcome.Complete, PinCheckOutcome.Incomplete]);
            pinsCheckServiceMock.Setup(s => s.GetCheckAsync(CheckId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(check);

            // Action.
            var result = await handler.GetPinsCheckAsync(CheckId, CancellationToken.None);
            var (statusCode, body) = await ExecuteResultAsync(result);

            // Assert.
            Assert.Equal(StatusCodes.Status200OK, statusCode);
            var json = JsonDocument.Parse(body).RootElement;
            Assert.Equal(CheckId, json.GetProperty("id").GetString());
            Assert.Equal("Running", json.GetProperty("state").GetString());
            Assert.Equal(1, json.GetProperty("completePins").GetInt64());
            Assert.Equal(1, json.GetProperty("incompletePins").GetInt64());
            Assert.Equal(2, json.GetProperty("checkedPins").GetInt64());
            Assert.Equal(7, json.GetProperty("totalPins").GetInt64());
        }

        [Fact]
        public async Task GetPinsChecksAnswersTheAskedPageOfChecksAsTheServiceOrdersThem()
        {
            // Setup.
            pinsCheckServiceMock.Setup(s => s.GetChecksAsync(2, 5, It.IsAny<CancellationToken>()))
                .ReturnsAsync([NewCheck("check-2"), NewCheck("check-1")]);

            // Action.
            var result = await handler.GetPinsChecksAsync(2, 5, CancellationToken.None);
            var (statusCode, body) = await ExecuteResultAsync(result);

            // Assert.
            Assert.Equal(StatusCodes.Status200OK, statusCode);
            Assert.Equal(
                ["check-2", "check-1"],
                JsonDocument.Parse(body).RootElement.EnumerateArray().Select(c => c.GetProperty("id").GetString()));
        }

        [Fact]
        public async Task GetPinsCheckPinsAnswersARecordInReadingOrder()
        {
            // Setup.
            var record = NewPinCheck(NewCheck(CheckId), 1, r => r.SetChecked(153, 2, 1));
            pinsCheckServiceMock.Setup(s => s.GetPinChecksAsync(CheckId, null, 0, 100, It.IsAny<CancellationToken>()))
                .ReturnsAsync([record]);

            // Action.
            var result = await handler.GetPinsCheckPinsAsync(CheckId, null, 0, 100, CancellationToken.None);
            var (statusCode, body) = await ExecuteResultAsync(result);

            // Assert.
            Assert.Equal(StatusCodes.Status200OK, statusCode);
            Assert.Equal(
                $$$"""[{"id":"{{{record.Id}}}","checkId":"check-1","reference":"{{{Reference(1)}}}","outcome":"Invalid","missing":2,"invalid":1,"total":153,"failureReason":null,"creationDateTime":"2026-11-23T10:01:00Z"}]""",
                body);
        }

        [Fact]
        public async Task GetPinsCheckPinsAnswersTheRecordsOfTheAskedRunOutcomeAndPage()
        {
            // Setup.
            var check = NewCheck(CheckId);
            pinsCheckServiceMock.Setup(s => s.GetPinChecksAsync(CheckId, PinCheckOutcome.Incomplete, 2, 50, It.IsAny<CancellationToken>()))
                .ReturnsAsync([
                    NewPinCheck(check, 2, r => r.SetChecked(153, 2, 0)),
                    NewPinCheck(check, 1, r => r.SetChecked(153, 1, 0))]);

            // Action.
            var result = await handler.GetPinsCheckPinsAsync(CheckId, PinCheckOutcome.Incomplete, 2, 50, CancellationToken.None);
            var (statusCode, body) = await ExecuteResultAsync(result);

            // Assert.
            Assert.Equal(StatusCodes.Status200OK, statusCode);
            Assert.Equal(
                ["record-2", "record-1"], //as the service answers them
                JsonDocument.Parse(body).RootElement.EnumerateArray().Select(r => r.GetProperty("id").GetString()));
        }

        [Fact]
        public async Task StartPinsCheckAnswersAcceptedWithTheCheckInReadingOrder()
        {
            // Setup.
            ChunkPinState[] pinStates = [ChunkPinState.Incomplete, ChunkPinState.Unprocessed];
            var check = NewCheck(CheckId, pinStates);
            check.SetJobId("job-1");
            pinsCheckServiceMock.Setup(s => s.StartCheckAsync(
                    pinStates,
                    It.Is<IEnumerable<SwarmReference>>(r => !r.Any()),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(check);

            // Action.
            var result = await handler.StartPinsCheckAsync(pinStates, null, CancellationToken.None);
            var (statusCode, body) = await ExecuteResultAsync(result);

            // Assert.
            Assert.Equal(StatusCodes.Status202Accepted, statusCode);
            Assert.Equal(
                """{"id":"check-1","state":"Pending","requestedPinStates":["Incomplete","Unprocessed"],"requestedReferences":[],"runningReference":null,"completePins":0,"incompletePins":0,"invalidPins":0,"failedPins":0,"checkedPins":0,"totalPins":null,"error":null,"jobId":"job-1","creationDateTime":"2026-11-23T10:00:00Z","startedDateTime":null,"stopRequestedDateTime":null,"completedDateTime":null}""",
                body);
        }

        [Fact]
        public async Task StartPinsCheckPassesTheRequestedReferences()
        {
            // Setup.
            pinsCheckServiceMock.Setup(s => s.StartCheckAsync(
                    It.IsAny<IEnumerable<ChunkPinState>>(),
                    It.IsAny<IEnumerable<SwarmReference>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(NewCheck(CheckId));

            // Action.
            var result = await handler.StartPinsCheckAsync(
                null,
                new PinsCheckInput { References = [Reference(1).ToString(), Reference(2).ToString()] },
                CancellationToken.None);
            var (statusCode, _) = await ExecuteResultAsync(result);

            // Assert.
            Assert.Equal(StatusCodes.Status202Accepted, statusCode);
            pinsCheckServiceMock.Verify(s => s.StartCheckAsync(
                    null,
                    It.Is<IEnumerable<SwarmReference>>(r => r.SequenceEqual(new[] { Reference(1), Reference(2) })),
                    It.IsAny<CancellationToken>()),
                Times.Once);
        }

        [Fact]
        public async Task StartPinsCheckRefusesAReferenceThatIsNotOne()
        {
            // Action.
            var result = await handler.StartPinsCheckAsync(
                null,
                new PinsCheckInput { References = ["not a reference"] },
                CancellationToken.None);
            var (statusCode, _) = await ExecuteResultAsync(result);

            // Assert.
            Assert.Equal(StatusCodes.Status400BadRequest, statusCode);
            pinsCheckServiceMock.Verify(s => s.StartCheckAsync(
                    It.IsAny<IEnumerable<ChunkPinState>>(),
                    It.IsAny<IEnumerable<SwarmReference>>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Fact]
        public async Task StopPinsCheckAnswersTheCheckAskedToStop()
        {
            // Setup.
            var check = NewCheck(CheckId);
            check.Start(7, []);
            check.RequestStop();
            pinsCheckServiceMock.Setup(s => s.StopCheckAsync(CheckId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(check);

            // Action.
            var result = await handler.StopPinsCheckAsync(CheckId, CancellationToken.None);
            var (statusCode, body) = await ExecuteResultAsync(result);

            // Assert.
            Assert.Equal(StatusCodes.Status200OK, statusCode);
            var json = JsonDocument.Parse(body).RootElement;
            Assert.Equal(CheckId, json.GetProperty("id").GetString());
            Assert.Equal(JsonValueKind.String, json.GetProperty("stopRequestedDateTime").ValueKind);
        }

        // Helpers.
        private static async Task<(int StatusCode, string Body)> ExecuteResultAsync(IResult result)
        {
            var httpContext = new DefaultHttpContext
            {
                RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider()
            };
            await using var bodyStream = new MemoryStream();
            httpContext.Response.Body = bodyStream;

            await result.ExecuteAsync(httpContext);

            return (httpContext.Response.StatusCode, Encoding.UTF8.GetString(bodyStream.ToArray()));
        }

        private static PinsCheck NewCheck(string id, IEnumerable<ChunkPinState>? requestedPinStates = null)
        {
            var check = new PinsCheck(requestedPinStates);
            ReflectionHelper.SetValue(check, c => c.Id, id);
            ReflectionHelper.SetValue(check, c => c.CreationDateTime, new DateTime(2026, 11, 23, 10, 0, 0, DateTimeKind.Utc));
            return check;
        }

        /// <summary>
        /// The record of a pin, each one a minute after the previous
        /// </summary>
        private static PinCheck NewPinCheck(PinsCheck check, int seed, Action<PinCheck> setOutcome)
        {
            var record = new PinCheck(check, Reference(seed));
            ReflectionHelper.SetValue(record, r => r.Id, $"record-{seed}");
            ReflectionHelper.SetValue(record, r => r.CreationDateTime, new DateTime(2026, 11, 23, 10, seed, 0, DateTimeKind.Utc));
            setOutcome(record);
            return record;
        }

        private static SwarmReference Reference(int seed) => $"cc{seed:x62}";
    }
}
