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

using Etherna.Beehive.Services.Utilities.Models;
using Etherna.SwarmSdk.Models;

namespace Etherna.Beehive.Services.Helpers
{
    /// <summary>
    /// The status a bee node answers on /status, read by the heartbeat to tell whether the node is isolated
    /// </summary>
    internal static class NodeNetworkStatuses
    {
        // Consts.
        public const int MinConnectedPeers = 5;

        // Methods.
        /// <summary>
        /// Make a node isolated, as two readings in a row of a status without peers do
        /// </summary>
        public static void Isolate(BeeNodeStatus status)
        {
            status.NetworkStatusRead(New(0, false), MinConnectedPeers);
            status.NetworkStatusRead(New(0, false), MinConnectedPeers);
        }

        public static StatusNode New(int connectedPeers, bool isReachable) =>
            new(
                beeMode: StatusBeeMode.Full,
                batchCommitment: 0,
                committedDepth: 0,
                connectedPeers: connectedPeers,
                isWarmingUp: false,
                isReachable: isReachable,
                lastSyncedBlock: 0,
                neighborhoodSize: 0,
                overlay: "0000000000000000000000000000000000000000000000000000000000000001",
                proximity: 0,
                pullsyncRate: 0,
                reserveSize: 0,
                reserveSizeWithinRadius: 0,
                requestFailed: null,
                storageRadius: 8);
    }
}
