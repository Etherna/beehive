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

using Etherna.Beehive.Services.Helpers;
using Etherna.Beehive.Services.Options;
using Etherna.Beehive.Services.Utilities;
using Etherna.Beehive.Services.Utilities.Models;
using Etherna.SwarmSdk;
using Etherna.SwarmSdk.Exceptions;
using Etherna.SwarmSdk.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Etherna.Beehive.Services.Tasks.Cron
{
    public class CashoutAllNodesChequesTaskTest
    {
        // Consts.
        private const string FailingNodeId = "failing-node";
        private const string HealthyNodeId = "healthy-node";
        private const string PeerA = "a000000000000000000000000000000000000000000000000000000000000001";
        private const string PeerB = "b000000000000000000000000000000000000000000000000000000000000002";
        private static readonly EthTxHash TxHashA = "0xa000000000000000000000000000000000000000000000000000000000000001";
        private static readonly EthTxHash TxHashB = "0xb000000000000000000000000000000000000000000000000000000000000002";

        // Fields.
        private readonly Mock<ISwarmClient> failingClientMock = new();
        private readonly Mock<ISwarmClient> healthyClientMock = new();
        private readonly CapturingLogger<CashoutAllNodesChequesTask> logger = new();
        private readonly CashoutAllNodesChequesTask task;

        // Constructor.
        public CashoutAllNodesChequesTaskTest()
        {
            var liveManagerMock = new Mock<IBeeNodeLiveManager>();
            liveManagerMock.Setup(m => m.AllNodes).Returns(
            [
                new BeeNodeLiveInstance(FailingNodeId, failingClientMock.Object, true, NullLogger.Instance),
                new BeeNodeLiveInstance(HealthyNodeId, healthyClientMock.Object, true, NullLogger.Instance)
            ]);

            // The healthy node, the last of the run, holds a cheque to cash out.
            SetupCheques(healthyClientMock, PeerB);
            SetupCashout(healthyClientMock, PeerB, 3, TxHashB);

            task = new CashoutAllNodesChequesTask(
                liveManagerMock.Object,
                logger,
                new OptionsWrapper<CashoutAllNodesChequesOptions>(new CashoutAllNodesChequesOptions()));
        }

        // Data.
        public static TheoryData<Exception, string> NodeFailures => new()
        {
            //the node answered an error: as bee does with its chequebook disabled
            { NewApiException(403, "Chequebook is disabled. This endpoint is unavailable."), "Chequebook is disabled. This endpoint is unavailable." },
            //the node refused the connection
            { new HttpRequestException("Connection refused"), "Connection refused" },
            //the node didn't answer in time
            {
                new SwarmClientTimeoutException("SwarmClient.GetAllChequebookChequesAsync", TimeSpan.FromSeconds(5), null),
                "SwarmClient.GetAllChequebookChequesAsync did not complete within 5 s"
            }
        };

        // Tests.
        [Theory, MemberData(nameof(NodeFailures))]
        public async Task CashesOutTheNodesAfterOneThatFails(Exception failure, string expectedReason)
        {
            // Setup.
            failingClientMock.Setup(c => c.GetAllChequebookChequesAsync(It.IsAny<CancellationToken>()))
                .ThrowsAsync(failure);

            // Action.
            await task.RunAsync();

            // Assert.
            Assert.Equal(
                [
                    (LogLevel.Warning, "BeeNodeCallFailed", $"Node {FailingNodeId} failed the call cashoutCheques: {expectedReason}"),
                    (LogLevel.Information, "NodeCashedOut", $"Node {HealthyNodeId} cashed out 3 BZZ with tx hashes {TxHashB}"),
                    (LogLevel.Information, "CashoutAllNodesChequesTaskCompleted", "Cashout all nodes cheques task completed on 1 nodes, failed on 1, 3 BZZ cashed out")
                ],
                logger.Events);
        }

        [Fact]
        public async Task ReportsTheCashoutsANodeSentBeforeFailing()
        {
            // Setup.
            //the node cashes out its first peer, then fails to read the cashout status of the second
            SetupCheques(failingClientMock, PeerA, PeerB);
            SetupCashout(failingClientMock, PeerA, 2, TxHashA);
            failingClientMock.Setup(c => c.GetChequebookCashoutForPeerAsync(PeerB, It.IsAny<CancellationToken>()))
                .ThrowsAsync(NewApiException(500, "cannot get cashout status"));

            // Action.
            await task.RunAsync();

            // Assert.
            Assert.Equal(
                [
                    (LogLevel.Warning, "BeeNodeCallFailed", $"Node {FailingNodeId} failed the call cashoutCheques: cannot get cashout status"),
                    (LogLevel.Information, "NodeCashedOut", $"Node {FailingNodeId} cashed out 2 BZZ with tx hashes {TxHashA}"),
                    (LogLevel.Information, "NodeCashedOut", $"Node {HealthyNodeId} cashed out 3 BZZ with tx hashes {TxHashB}"),
                    (LogLevel.Information, "CashoutAllNodesChequesTaskCompleted", "Cashout all nodes cheques task completed on 1 nodes, failed on 1, 5 BZZ cashed out")
                ],
                logger.Events);
        }

        // Helpers.
        private static SwarmSdkApiException NewApiException(int statusCode, string message) =>
            new(
                $"The HTTP status code of the response was not expected ({statusCode}).",
                statusCode,
                $$"""{"code":{{statusCode}},"message":"{{message}}"}""",
                new Dictionary<string, IEnumerable<string>>(),
                null);

        private static void SetupCashout(Mock<ISwarmClient> clientMock, string peer, BzzValue uncashedAmount, EthTxHash txHash)
        {
            clientMock.Setup(c => c.GetChequebookCashoutForPeerAsync(peer, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ChequebookCashout(peer, null, "", null, uncashedAmount));
            clientMock.Setup(c => c.CashoutChequeForPeerAsync(
                    peer,
                    It.IsAny<XDaiValue?>(),
                    It.IsAny<ulong?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(txHash);
        }

        private static void SetupCheques(Mock<ISwarmClient> clientMock, params string[] peers) =>
            clientMock.Setup(c => c.GetAllChequebookChequesAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync([.. peers.Select(p => new ChequebookCheque(p, null, null))]);
    }
}
