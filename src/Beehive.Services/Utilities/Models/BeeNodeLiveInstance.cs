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

using Etherna.Beehive.Domain.Models;
using Etherna.Beehive.Services.Extensions;
using Etherna.Beehive.Services.Metrics;
using Etherna.Beehive.Services.Utilities.DevNode;
using Etherna.SwarmSdk;
using Etherna.SwarmSdk.Models;
using Etherna.SwarmSdk.Stores;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;

namespace Etherna.Beehive.Services.Utilities.Models
{
    public class BeeNodeLiveInstance
    {
        // Fields.
        private readonly ILogger logger;
        private bool? wasStatusReadable; //whether the status of the node answered at its last reading, null before the first one

        // Constructors.
        [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The client lives as long as the node instance")]
        internal BeeNodeLiveInstance(BeeNode beeNode, ILogger logger)
            : this(
                beeNode.Id,
                new SwarmClient(beeNode.ConnectionString, apiCompatibility: SwarmClients.Bee),
                beeNode.IsBatchCreationEnabled,
                logger)
        { }

        internal BeeNodeLiveInstance(DevNodeClient devNodeClient, ILogger logger)
            : this(DevNodeClient.NodeId, devNodeClient, true, logger)
        { }

        internal BeeNodeLiveInstance(
            string id,
            ISwarmClient client,
            bool isBatchCreationEnabled,
            ILogger logger)
        {
            Id = id;
            Client = client;
            ChunkStore = new SwarmClientChunkStore(client);
            IsBatchCreationEnabled = isBatchCreationEnabled;
            this.logger = logger;
            Status = new BeeNodeStatus();
        }

        // Properties.
        public string Id { get; }
        public SwarmClientChunkStore ChunkStore { get; }
        public ISwarmClient Client { get; }
        public bool IsBatchCreationEnabled { get; set; }

        /// <summary>
        /// Whether the node is the emulated dev node, standing in while no node is registered: not being registered, it
        /// can't be changed nor removed
        /// </summary>
        public bool IsDevNode => Client is DevNodeClient;

        public BeeNodeStatus Status { get; }

        // Public methods.
        public Task<EthTxHash> DilutePostageBatchAsync(
            PostageBatchId batchId,
            int depth,
            ulong? gasLimit,
            XDaiValue? gasPrice) =>
            Client.DilutePostageBatchAsync(batchId, depth, gasPrice, gasLimit);

        public async Task<PostageBatch> GetPostageBatchAsync(PostageBatchId batchId) =>
            (await Client.GetPostageBatchAsync(batchId)).PostageBatch; //a bee node answers no error beside the batch

        public async Task<(IEnumerable<uint> collisions, int depth)> GetPostageBatchBucketsCollisionsAsync(
            PostageBatchId batchId)
        {
            var buckets = await Client.GetPostageBatchBucketsAsync(batchId);
            return (buckets.Collisions, buckets.Depth);
        }

        public Task<EthTxHash> TopUpPostageBatchAsync(
            PostageBatchId batchId,
            BzzValue amount,
            ulong? gasLimit,
            XDaiValue? gasPrice) =>
            Client.TopUpPostageBatchAsync(batchId, amount, gasPrice, gasLimit);

        /// <summary>
        /// Try to refresh node live status: whether it is alive, and whether it is isolated
        /// </summary>
        /// <param name="minConnectedPeers">The connected peers below which the node is isolated</param>
        /// <returns>True if node was alive</returns>
        public async Task<bool> TryRefreshStatusAsync(int minConnectedPeers)
        {
            var heartbeatTimeStamp = DateTime.UtcNow;

            // The state is logged on the first heartbeat, then only when it changes.
            var isFirstHeartbeat = Status.HeartbeatTimeStamp == default;
            var wasAlive = Status.IsAlive;
            var wasIsolated = Status.IsIsolated;

            // Verify node health and readiness: the client bounds each call by its operation, a node not answering within
            // its bound is not alive.
            string? failureReason = null;
            Exception? failureException = null;
            try
            {
                var healthResult = await Client.GetHealthAsync(); //health
                if (!healthResult.IsStatusOk)
                    failureReason = "Node is not healthy";
                else if (!await Client.GetReadinessAsync()) //readiness
                    failureReason = "Node is not ready";
            }
            catch (Exception e) when (e.IsBeeNodeCallFailure())
            {
                failureReason = e is TimeoutException ? e.Message : "Exception invoking node API";
                failureException = e;
            }

            if (failureReason is not null)
            {
                Status.FailedHeartbeatAttempt([failureReason], heartbeatTimeStamp);
                BeehiveMetrics.RecordHeartbeatFailure(Id);
                if (isFirstHeartbeat || wasAlive)
                    logger.BeeNodeNotAlive(Id, failureReason, failureException);
                LogIsolationChange(wasIsolated);
                return false;
            }
            
            /***
             * If here, node is Alive
             ***/
            Status.SucceededHeartbeatAttempt(heartbeatTimeStamp);
            if (isFirstHeartbeat || !wasAlive)
                logger.BeeNodeAlive(Id);

            // Verify addresses initialization.
#pragma warning disable CA1031 // Do not catch general exception types
            if (Status.Addresses is null)
            {
                try
                {
                    var response = await Client.GetNodeAddressesAsync();
                    Status.InitializeAddresses(new BeeNodeAddresses(
                        response.Ethereum,
                        response.Overlay,
                        response.PssPublicKey,
                        response.PublicKey));
                }
                catch (Exception e)
                {
                    logger.BeeNodeAddressesUnavailable(Id, e);
                }
            }

            // Read the status of the node: its peers and its reachability tell whether it is isolated. A status that
            // doesn't answer leaves the node alive, but it can't be told in the network: it counts as isolated.
            try
            {
                Status.NetworkStatusRead(await Client.StatusNodeAsync(), minConnectedPeers);
                wasStatusReadable = true;
            }
            catch (Exception e)
            {
                if (wasStatusReadable != false) //logged at the first reading that fails, until one answers again
                    logger.BeeNodeStatusUnavailable(Id, e);
                wasStatusReadable = false;
                Status.NetworkStatusUnavailable("its status didn't answer");
            }
#pragma warning restore CA1031 // Do not catch general exception types
            LogIsolationChange(wasIsolated);

            return true;
        }

        // Helpers.
        private void LogIsolationChange(bool wasIsolated)
        {
            if (Status.IsIsolated == wasIsolated)
                return;

            if (Status.IsIsolated)
                logger.BeeNodeIsolated(Id, Status.IsolationReason!);
            else
                logger.BeeNodeNoLongerIsolated(Id, Status.ConnectedPeers!.Value, Status.IsReachable!.Value);
        }
    }
}
