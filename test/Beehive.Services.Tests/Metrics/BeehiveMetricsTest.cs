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
using Etherna.Beehive.Services.Utilities;
using Etherna.Beehive.Services.Utilities.Models;
using Etherna.SwarmSdk;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Prometheus;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;

namespace Etherna.Beehive.Services.Metrics
{
    [Collection("Static Prometheus counters")] //both classes use the purchases with no node, one series for the process: run them one at a time
    public class BeehiveMetricsTest
    {
        // Fields.
        private readonly Mock<IBeeNodeLiveManager> beeNodeLiveManagerMock = new();
        private readonly List<BeeNodeLiveInstance> nodes = [];
        private readonly CollectorRegistry registry = Prometheus.Metrics.NewCustomRegistry();

        // Constructor.
        public BeehiveMetricsTest()
        {
            beeNodeLiveManagerMock.Setup(m => m.AllNodes).Returns(() => [.. nodes]);
            BeehiveMetrics.ExportBeeNodes(beeNodeLiveManagerMock.Object, registry);
        }

        // Tests.
        [Fact]
        public async Task ExportsEachNodeAsItsLastHeartbeatLeftIt()
        {
            // Setup.
            //a node in the network, and one that doesn't answer: isolated at once, never read before
            var inNetwork = NewNode(isBatchCreationEnabled: true);
            inNetwork.Status.SucceededHeartbeatAttempt(DateTime.UtcNow);
            inNetwork.Status.NetworkStatusRead(NodeNetworkStatuses.New(12, true), NodeNetworkStatuses.MinConnectedPeers);
            var notAnswering = NewNode(isBatchCreationEnabled: false);
            notAnswering.Status.FailedHeartbeatAttempt(["Exception invoking node API"], DateTime.UtcNow);

            // Action.
            var samples = await MetricSamples.ScrapeAsync(registry);

            // Assert.
            //a value the status didn't give has no sample
            Dictionary<string, double> expectedSamples = new()
            {
                [$"beehive_node_alive{{node=\"{inNetwork.Id}\"}}"] = 1,
                [$"beehive_node_alive{{node=\"{notAnswering.Id}\"}}"] = 0,
                [$"beehive_node_batch_creation_enabled{{node=\"{inNetwork.Id}\"}}"] = 1,
                [$"beehive_node_batch_creation_enabled{{node=\"{notAnswering.Id}\"}}"] = 0,
                [$"beehive_node_connected_peers{{node=\"{inNetwork.Id}\"}}"] = 12,
                [$"beehive_node_isolated{{node=\"{inNetwork.Id}\"}}"] = 0,
                [$"beehive_node_isolated{{node=\"{notAnswering.Id}\"}}"] = 1,
                [$"beehive_node_reachable{{node=\"{inNetwork.Id}\"}}"] = 1,
                [$"beehive_node_warming_up{{node=\"{inNetwork.Id}\"}}"] = 0
            };
            Assert.Equal(expectedSamples, samples);
        }

        [Fact]
        public async Task ExportsTheCountersOfEachNodeFromZero()
        {
            // Setup.
            var node = NewNode(isBatchCreationEnabled: true);
            //the purchases with no node have no node id, and the purchase tests increment them: start them unexported, as
            //in a new process (CreateCounter answers the counter beehive already created)
            Prometheus.Metrics.CreateCounter("beehive_postage_batch_purchases_total", "", ["node", "result"])
                .RemoveLabelled("", PostageBatchPurchaseResults.NoNode);

            // Action.
            await MetricSamples.ScrapeAsync(registry);

            // Assert.
            //a counter born at its first increment hides that increment from a rate: the alerts read each from zero
            var counters = await MetricSamples.ScrapeAsync(Prometheus.Metrics.DefaultRegistry);
            string[] expectedSeries =
            [
                $"beehive_node_heartbeat_failures_total{{node=\"{node.Id}\"}}",
                $"beehive_postage_batch_purchases_total{{node=\"{node.Id}\",result=\"failed\"}}",
                $"beehive_postage_batch_purchases_total{{node=\"{node.Id}\",result=\"succeeded\"}}",
                "beehive_postage_batch_purchases_total{node=\"\",result=\"no_node\"}",
                $"beehive_postage_batch_usable_check_failures_total{{node=\"{node.Id}\",reason=\"node_unavailable\"}}",
                $"beehive_postage_batch_usable_check_failures_total{{node=\"{node.Id}\",reason=\"not_found\"}}",
                $"beehive_postage_batch_usable_check_failures_total{{node=\"{node.Id}\",reason=\"not_usable\"}}",
                $"beehive_push_chunks_abandoned_total{{node=\"{node.Id}\"}}",
                $"beehive_push_chunks_total{{node=\"{node.Id}\",result=\"failed_404\"}}",
                $"beehive_push_chunks_total{{node=\"{node.Id}\",result=\"failed_node\"}}",
                $"beehive_push_chunks_total{{node=\"{node.Id}\",result=\"failed_other\"}}",
                $"beehive_push_chunks_total{{node=\"{node.Id}\",result=\"pushed\"}}"
            ];
            Assert.All(expectedSeries, series => Assert.Equal(0, Assert.Contains(series, counters)));
        }

        [Fact]
        public async Task LeavesOutANodeRemovedAndTheValuesItsStatusStopsGiving()
        {
            // Setup.
            //two nodes in the network, scraped once
            var kept = NewNode(isBatchCreationEnabled: true);
            var removed = NewNode(isBatchCreationEnabled: true);
            foreach (var node in nodes)
            {
                node.Status.SucceededHeartbeatAttempt(DateTime.UtcNow);
                node.Status.NetworkStatusRead(NodeNetworkStatuses.New(12, true), NodeNetworkStatuses.MinConnectedPeers);
            }
            await MetricSamples.ScrapeAsync(registry);

            //then one is removed from beehive, and the status of the other stops answering
            nodes.Remove(removed);
            kept.Status.NetworkStatusUnavailable("its status didn't answer");

            // Action.
            var samples = await MetricSamples.ScrapeAsync(registry);

            // Assert.
            Dictionary<string, double> expectedSamples = new()
            {
                [$"beehive_node_alive{{node=\"{kept.Id}\"}}"] = 1,
                [$"beehive_node_batch_creation_enabled{{node=\"{kept.Id}\"}}"] = 1,
                [$"beehive_node_isolated{{node=\"{kept.Id}\"}}"] = 0 //a dip: isolated at two readings in a row
            };
            Assert.Equal(expectedSamples, samples);
        }

        // Helpers.
        private BeeNodeLiveInstance NewNode(bool isBatchCreationEnabled)
        {
            //an id of its own: the counters are shared by every test of the process
            var node = new BeeNodeLiveInstance(
                $"node-{Guid.NewGuid():N}",
                new Mock<ISwarmClient>().Object,
                isBatchCreationEnabled,
                NullLogger.Instance);
            nodes.Add(node);
            return node;
        }
    }
}
