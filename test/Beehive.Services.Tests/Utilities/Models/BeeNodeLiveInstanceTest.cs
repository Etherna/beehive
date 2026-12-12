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
using Etherna.Beehive.Services.Utilities.DevNode;
using Etherna.SwarmSdk;
using Etherna.SwarmSdk.Exceptions;
using Etherna.SwarmSdk.Models;
using Microsoft.Extensions.Logging;
using Moq;
using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Etherna.Beehive.Services.Utilities.Models
{
    public class BeeNodeLiveInstanceTest
    {
        // Consts.
        private const string NodeId = "nodeA";

        // Fields.
        private readonly Mock<ISwarmClient> clientMock = new();
        private int connectedPeers = 100;
        private readonly BeeNodeLiveInstance instance;
        private bool isHealthy = true;
        private bool isReachable = true;
        private readonly CapturingLogger logger = new();
        private Exception? statusFailure;

        // Constructor.
        public BeeNodeLiveInstanceTest()
        {
            // The node answers its health and its network status from the switches of the test, the other heartbeat
            // calls succeed.
            clientMock.Setup(c => c.GetHealthAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new Health(isHealthy, "2.8.1", "7.3.0"));
            clientMock.Setup(c => c.GetReadinessAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            clientMock.Setup(c => c.GetNodeAddressesAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new SwarmNodeAddresses(
                    "0000000000000000000000000000000000000000000000000000000000000001",
                    [],
                    "0x0000000000000000000000000000000000000001",
                    "0x0000000000000000000000000000000000000001",
                    "020000000000000000000000000000000000000000000000000000000000000001",
                    "030000000000000000000000000000000000000000000000000000000000000001"));
            clientMock.Setup(c => c.StatusNodeAsync(It.IsAny<CancellationToken>()))
                .Returns(() => statusFailure is null ?
                    Task.FromResult(NodeNetworkStatuses.New(connectedPeers, isReachable)) :
                    Task.FromException<StatusNode>(statusFailure));

            instance = new BeeNodeLiveInstance(NodeId, clientMock.Object, true, logger);
        }

        // Tests.
        [Fact]
        public async Task CountsTheDevNodeAliveInTheNetwork()
        {
            // Setup.
            var devNode = new BeeNodeLiveInstance(new DevNodeClient(), logger);

            // Action.
            var isAlive = await devNode.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers);

            // Assert.
            //the dev node stands for a node in the network: an isolated one would take no push and sell no batch
            Assert.True(isAlive);
            Assert.False(devNode.Status.IsIsolated);
            Assert.True(devNode.Status.ConnectedPeers >= NodeNetworkStatuses.MinConnectedPeers);
        }

        [Fact]
        public async Task CountsTheHeartbeatsTheNodeDoesNotAnswer()
        {
            // Setup.
            //an id of its own: the counter is shared by every test of the process
            var node = new BeeNodeLiveInstance($"node-{Guid.NewGuid():N}", clientMock.Object, true, logger);

            // Action.
            await node.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers); //alive
            isHealthy = false;
            await node.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers); //not alive
            await node.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers); //still not alive
            isHealthy = true;
            statusFailure = new HttpRequestException("Connection reset by peer");
            await node.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers); //alive, its status not answering

            // Assert.
            Assert.Equal(2, await MetricSamples.ReadAsync($"beehive_node_heartbeat_failures_total{{node=\"{node.Id}\"}}"));
        }

        [Theory]
        [InlineData(4, true, "4 connected peers (at least 5 required)")]
        [InlineData(0, false, "0 connected peers (at least 5 required), not reachable by its peers")]
        [InlineData(100, false, "not reachable by its peers")]
        [InlineData(5, true, null)] //the minimum of peers, reachable
        public async Task IsolatesAtItsFirstStatusANodeBelowTheMinimumOfPeersOrNotReachable(
            int peers,
            bool reachable,
            string? expectedIsolationReason)
        {
            // Setup.
            connectedPeers = peers;
            isReachable = reachable;

            // Action.
            await instance.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers);

            // Assert.
            Assert.Equal(expectedIsolationReason is not null, instance.Status.IsIsolated);
            Assert.Equal(expectedIsolationReason, instance.Status.IsolationReason);
            Assert.True(instance.Status.IsAlive); //an isolated node is alive: it answers
            Assert.Equal(peers, instance.Status.ConnectedPeers);
            Assert.Equal(reachable, instance.Status.IsReachable);
            Assert.False(instance.Status.IsWarmingUp);
            Assert.Equal(8, instance.Status.StorageRadius);
        }

        [Fact]
        public async Task IsolatesANodeInTheNetworkOnlyAtTwoStatusesInARowAndLogsTheTransitionsOnly()
        {
            // Action.
            await instance.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers); //the first heartbeat, in the network
            connectedPeers = 0;
            await instance.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers); //isolated once
            connectedPeers = 100;
            await instance.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers); //back in the network
            connectedPeers = 0;
            await instance.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers); //isolated once again
            var isIsolatedAfterTwoStatusesNotInARow = instance.Status.IsIsolated;
            await instance.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers); //isolated twice in a row
            await instance.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers); //still isolated
            var isIsolatedAfterTwoStatusesInARow = instance.Status.IsIsolated;
            connectedPeers = 100;
            await instance.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers); //back in the network

            // Assert.
            Assert.False(isIsolatedAfterTwoStatusesNotInARow);
            Assert.True(isIsolatedAfterTwoStatusesInARow);
            Assert.False(instance.Status.IsIsolated);
            Assert.Null(instance.Status.IsolationReason);
            (LogLevel Level, string EventName)[] expectedEvents =
            [
                (LogLevel.Information, "BeeNodeAlive"),
                (LogLevel.Error, "BeeNodeIsolated"),
                (LogLevel.Information, "BeeNodeNoLongerIsolated")
            ];
            Assert.Equal(expectedEvents, logger.Events.Select(e => (e.Level, e.EventName)));
            Assert.Contains("isolated: 0 connected peers (at least 5 required)", logger.Events[1].Message, StringComparison.Ordinal);
            Assert.Contains("100 connected peers", logger.Events[2].Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task IsolatesANodeThatStopsAnsweringUntilItIsBackInTheNetwork()
        {
            // Setup.
            await instance.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers); //in the network
            isHealthy = false;

            // Action.
            await instance.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers); //not alive once
            var isIsolatedAfterOneHeartbeat = instance.Status.IsIsolated;
            await instance.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers); //not alive twice in a row
            var (isIsolatedAfterTwoHeartbeats, isolationReason, peersWhileNotAlive, reachableWhileNotAlive) =
                (instance.Status.IsIsolated, instance.Status.IsolationReason, instance.Status.ConnectedPeers, instance.Status.IsReachable);
            isHealthy = true;
            await instance.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers); //back in the network

            // Assert.
            Assert.False(isIsolatedAfterOneHeartbeat);
            Assert.True(isIsolatedAfterTwoHeartbeats);
            Assert.Equal("not alive", isolationReason);
            Assert.Null(peersWhileNotAlive); //a node not answering has no status to read
            Assert.Null(reachableWhileNotAlive);
            Assert.False(instance.Status.IsIsolated);
            Assert.Equal(100, instance.Status.ConnectedPeers);
        }

        [Fact]
        public async Task IsolatesANodeWhoseStatusDoesNotAnswer()
        {
            // Setup.
            //a node in the network whose status then fails: the dev node answers 501, a node may fail the call
            await instance.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers);
            statusFailure = new HttpRequestException("Connection reset by peer");

            // Action.
            var isAlive = await instance.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers);
            var isIsolatedAfterOneFailure = instance.Status.IsIsolated;
            await instance.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers);

            // Assert.
            Assert.True(isAlive); //it answers, but not about its network
            Assert.False(isIsolatedAfterOneFailure);
            Assert.True(instance.Status.IsIsolated);
            Assert.Equal("its status didn't answer", instance.Status.IsolationReason);
            Assert.Null(instance.Status.ConnectedPeers);
            Assert.Null(instance.Status.IsReachable);
            Assert.Null(instance.Status.IsWarmingUp);
            Assert.Null(instance.Status.StorageRadius);
            var logged = Assert.Single(logger.Events, e => e.EventName == "BeeNodeStatusUnavailable"); //at the first failure only
            Assert.Equal(LogLevel.Warning, logged.Level);
            Assert.Single(logger.Events, e => e.EventName == "BeeNodeIsolated");
        }

        [Fact]
        public async Task LogsTheFirstHeartbeatAndTheAliveTransitionsOnly()
        {
            // Action.
            await instance.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers); //the first heartbeat, alive
            await instance.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers); //still alive
            isHealthy = false;
            await instance.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers); //not alive anymore
            await instance.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers); //still not alive, so isolated
            isHealthy = true;
            await instance.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers); //alive again, in the network

            // Assert.
            Assert.True(instance.Status.IsAlive);
            (LogLevel Level, string EventName)[] expectedEvents =
            [
                (LogLevel.Information, "BeeNodeAlive"),
                (LogLevel.Warning, "BeeNodeNotAlive"),
                (LogLevel.Error, "BeeNodeIsolated"),
                (LogLevel.Information, "BeeNodeAlive"),
                (LogLevel.Information, "BeeNodeNoLongerIsolated")
            ];
            Assert.Equal(expectedEvents, logger.Events.Select(e => (e.Level, e.EventName)));
            Assert.Contains("Node is not healthy", logger.Events[1].Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task LogsTheFirstHeartbeatOfANodeNotAnswering()
        {
            // Setup.
            clientMock.Setup(c => c.GetHealthAsync(It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException("Connection refused"));

            // Action.
            await instance.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers);
            await instance.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers);

            // Assert.
            //a node never read that doesn't answer is isolated at once
            Assert.False(instance.Status.IsAlive);
            Assert.True(instance.Status.IsIsolated);
            (LogLevel Level, string EventName)[] expectedEvents =
            [
                (LogLevel.Warning, "BeeNodeNotAlive"),
                (LogLevel.Error, "BeeNodeIsolated")
            ];
            Assert.Equal(expectedEvents, logger.Events.Select(e => (e.Level, e.EventName)));
            Assert.Contains("Exception invoking node API", logger.Events[0].Message, StringComparison.Ordinal);
            Assert.Contains("isolated: not alive", logger.Events[1].Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task ReportsNotAliveANodeNotAnsweringWithinItsBound()
        {
            // Setup.
            //the client bounds the call by its operation: a node not answering within the bound throws the timeout
            clientMock.Setup(c => c.GetHealthAsync(It.IsAny<CancellationToken>()))
                .ThrowsAsync(new SwarmClientTimeoutException("SwarmClient.GetHealthAsync", TimeSpan.FromSeconds(5), null));

            // Action.
            var isAlive = await instance.TryRefreshStatusAsync(NodeNetworkStatuses.MinConnectedPeers);

            // Assert.
            Assert.False(isAlive);
            Assert.Equal("SwarmClient.GetHealthAsync did not complete within 5 s", instance.Status.NotAliveReason);
            var logged = Assert.Single(logger.Events, e => e.EventName == "BeeNodeNotAlive");
            Assert.Equal(LogLevel.Warning, logged.Level);
            Assert.Contains("SwarmClient.GetHealthAsync did not complete within 5 s", logged.Message, StringComparison.Ordinal);
        }
    }
}
