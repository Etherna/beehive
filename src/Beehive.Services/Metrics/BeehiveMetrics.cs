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

using Etherna.Beehive.Services.Utilities;
using Prometheus;
using System;
using System.Linq;

namespace Etherna.Beehive.Services.Metrics
{
    /// <summary>
    /// The domain metrics of beehive, beside the http ones the middleware records on every request: the bee nodes as
    /// the heartbeat reads them, the chunk pushes, the postage batch purchases and the uploads refused on their batch
    /// </summary>
    public static class BeehiveMetrics
    {
        // Fields.
        private static readonly Counter abandonedChunkPushes = Prometheus.Metrics.CreateCounter(
            "beehive_push_chunks_abandoned_total",
            "Queued chunks whose push was abandoned, by owner node: their attempts exhausted, they stay in queue and are never pushed again.",
            ["node"]);

        private static readonly Counter chunkPushes = Prometheus.Metrics.CreateCounter(
            "beehive_push_chunks_total",
            "Chunks pushed to the owner node of their postage batch, by node and outcome: pushed; failed_404, the node reports the batch gone; failed_node, the node failed or didn't answer; failed_other, the chunk failed on its own (beehive couldn't read it, or the node refused it).",
            ["node", "result"]);

        private static readonly Counter heartbeatFailures = Prometheus.Metrics.CreateCounter(
            "beehive_node_heartbeat_failures_total",
            "Heartbeats the bee node didn't answer healthy and ready, by node.",
            ["node"]);

        private static readonly Counter postageBatchPurchases = Prometheus.Metrics.CreateCounter(
            "beehive_postage_batch_purchases_total",
            "Postage batch purchases, by node and outcome: succeeded; failed, the node failed the purchase; no_node, no node could buy it (with an empty node).",
            ["node", "result"]);

        private static readonly Counter postageBatchUsableCheckFailures = Prometheus.Metrics.CreateCounter(
            "beehive_postage_batch_usable_check_failures_total",
            "Uploads refused because their postage batch isn't usable on its owner node, by node and reason: not_found, the node reports the batch gone; not_usable, not usable yet; node_unavailable, the node is not registered, not alive, or failed the check.",
            ["node", "reason"]);

        // Methods.
        /// <summary>
        /// Export on a registry the bee nodes as the last heartbeat left them, read at every scrape. A node removed from
        /// beehive leaves the gauges, and a value its status didn't give (the network of a node not answering) has no
        /// sample. The counters of every node are exported from zero, so that a rate sees their first increment
        /// </summary>
        /// <param name="beeNodeLiveManager">The live manager of the nodes</param>
        /// <param name="registry">The registry the gauges are created on, and read from</param>
        public static void ExportBeeNodes(IBeeNodeLiveManager beeNodeLiveManager, CollectorRegistry registry)
        {
            ArgumentNullException.ThrowIfNull(beeNodeLiveManager);
            ArgumentNullException.ThrowIfNull(registry);

            var metricFactory = Prometheus.Metrics.WithCustomRegistry(registry);
            var alive = metricFactory.CreateGauge(
                "beehive_node_alive",
                "Whether the bee node answered the last heartbeat healthy and ready, by node.",
                ["node"]);
            var batchCreationEnabled = metricFactory.CreateGauge(
                "beehive_node_batch_creation_enabled",
                "Whether beehive buys postage batches on the bee node, by node.",
                ["node"]);
            var connectedPeers = metricFactory.CreateGauge(
                "beehive_node_connected_peers",
                "The peers the bee node is connected to, from its status, by node: no sample while its status doesn't answer.",
                ["node"]);
            var isolated = metricFactory.CreateGauge(
                "beehive_node_isolated",
                "Whether the bee node is cut off from the network, so that no chunk is pushed to it and no batch is bought on it, by node.",
                ["node"]);
            var reachable = metricFactory.CreateGauge(
                "beehive_node_reachable",
                "Whether the peers can dial the bee node, from its status, by node: no sample while its status doesn't answer.",
                ["node"]);
            var warmingUp = metricFactory.CreateGauge(
                "beehive_node_warming_up",
                "Whether the bee node is still warming up, from its status, by node: no sample while its status doesn't answer.",
                ["node"]);
            Gauge[] nodeGauges = [alive, batchCreationEnabled, connectedPeers, isolated, reachable, warmingUp];

            registry.AddBeforeCollectCallback(() =>
            {
                var nodes = beeNodeLiveManager.AllNodes.ToArray();

                //a node removed from beehive leaves the gauges
                var nodeIds = nodes.Select(n => n.Id).ToHashSet();
                foreach (var gauge in nodeGauges)
                    foreach (var labelValues in gauge.GetAllLabelValues().Where(v => !nodeIds.Contains(v[0])).ToArray())
                        gauge.RemoveLabelled(labelValues);

                foreach (var node in nodes)
                {
                    var status = node.Status;
                    ExportSample(alive, node.Id, ToSample(status.IsAlive));
                    ExportSample(batchCreationEnabled, node.Id, ToSample(node.IsBatchCreationEnabled));
                    ExportSample(connectedPeers, node.Id, status.ConnectedPeers);
                    ExportSample(isolated, node.Id, ToSample(status.IsIsolated));
                    ExportSample(reachable, node.Id, ToSample(status.IsReachable));
                    ExportSample(warmingUp, node.Id, ToSample(status.IsWarmingUp));

                    //the counters of the node, from zero
                    abandonedChunkPushes.WithLabels(node.Id).Publish();
                    foreach (var result in (string[])[
                                 ChunkPushResults.Failed404,
                                 ChunkPushResults.FailedNode,
                                 ChunkPushResults.FailedOther,
                                 ChunkPushResults.Pushed])
                        chunkPushes.WithLabels(node.Id, result).Publish();
                    heartbeatFailures.WithLabels(node.Id).Publish();
                    foreach (var result in (string[])[PostageBatchPurchaseResults.Failed, PostageBatchPurchaseResults.Succeeded])
                        postageBatchPurchases.WithLabels(node.Id, result).Publish();
                    foreach (var reason in (string[])[
                                 PostageBatchUsableCheckFailureReasons.NodeUnavailable,
                                 PostageBatchUsableCheckFailureReasons.NotFound,
                                 PostageBatchUsableCheckFailureReasons.NotUsable])
                        postageBatchUsableCheckFailures.WithLabels(node.Id, reason).Publish();
                }
                postageBatchPurchases.WithLabels("", PostageBatchPurchaseResults.NoNode).Publish();
            });
        }

        // Internal methods.
        internal static void RecordAbandonedChunkPushes(string nodeId, long count) =>
            abandonedChunkPushes.WithLabels(nodeId).Inc(count);

        internal static void RecordChunkPush(string nodeId, string result) =>
            chunkPushes.WithLabels(nodeId, result).Inc();

        internal static void RecordHeartbeatFailure(string nodeId) =>
            heartbeatFailures.WithLabels(nodeId).Inc();

        /// <param name="nodeId">The node selected for the purchase, empty when none could be</param>
        /// <param name="result">The outcome, among <see cref="PostageBatchPurchaseResults"/></param>
        internal static void RecordPostageBatchPurchase(string nodeId, string result) =>
            postageBatchPurchases.WithLabels(nodeId, result).Inc();

        internal static void RecordPostageBatchUsableCheckFailure(string nodeId, string reason) =>
            postageBatchUsableCheckFailures.WithLabels(nodeId, reason).Inc();

        // Helpers.
        /// <summary>
        /// Set the sample of a node on a gauge, or remove it when the value is unknown
        /// </summary>
        private static void ExportSample(Gauge gauge, string nodeId, double? value)
        {
            if (value is null)
                gauge.RemoveLabelled(nodeId);
            else
                gauge.WithLabels(nodeId).Set(value.Value);
        }

        private static double? ToSample(bool? value) =>
            value switch
            {
                null => null,
                true => 1,
                false => 0
            };
    }
}
