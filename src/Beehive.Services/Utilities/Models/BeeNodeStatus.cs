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

using Etherna.SwarmSdk.Models;
using System;
using System.Collections.Generic;

namespace Etherna.Beehive.Services.Utilities.Models
{
    public class BeeNodeStatus
    {
        // Consts.
        private const int IsolatingNetworkReadings = 2;

        // Fields.
        private readonly List<string> _errors = new();
        private int isolatedNetworkReadings; //the readings in a row of the network of the node showing it isolated
        private bool wasNetworkRead; //whether the network of the node was ever read

        // Properties.
        public BeeNodeAddresses? Addresses { get; private set; }

        /// <summary>
        /// The peers the node is connected to, from its status: null when its status didn't answer
        /// </summary>
        public int? ConnectedPeers { get; private set; }

        public IEnumerable<string> Errors => _errors;
        public DateTime HeartbeatTimeStamp { get; private set; }
        public bool IsAlive { get; private set; }

        /// <summary>
        /// Whether the node is cut off from the network: connected to fewer peers than the minimum, not reachable, or
        /// not answering (its status, or the heartbeat at all), at its first reading or at two readings in a row. The
        /// first reading that shows it in the network clears it
        /// </summary>
        public bool IsIsolated { get; private set; }

        /// <summary>
        /// Why the node is isolated, from its last reading: null while it is not isolated
        /// </summary>
        public string? IsolationReason { get; private set; }

        /// <summary>
        /// Whether the peers can dial the node, from its status: null when its status didn't answer
        /// </summary>
        public bool? IsReachable { get; private set; }

        /// <summary>
        /// Whether the node is still warming up, from its status: null when its status didn't answer
        /// </summary>
        public bool? IsWarmingUp { get; private set; }

        /// <summary>
        /// The reason the node can't be asked, from its last heartbeat: null while it is alive
        /// </summary>
        public string? NotAliveReason
        {
            get
            {
                if (IsAlive)
                    return null;
                lock (_errors)
                {
                    return _errors.Count > 0 ? string.Join("; ", _errors) : "Node is not alive";
                }
            }
        }

        /// <summary>
        /// The storage radius of the node, from its status: null when its status didn't answer
        /// </summary>
        public int? StorageRadius { get; private set; }

        // Internal methods.
        internal void FailedHeartbeatAttempt(IEnumerable<string> errors, DateTime timestamp)
        {
            lock (_errors)
            {
                _errors.Clear();
                _errors.AddRange(errors);
            }
            HeartbeatTimeStamp = timestamp;
            IsAlive = false;
            NetworkStatusUnavailable("not alive"); //a node not answering can't be told in the network
        }

        internal void InitializeAddresses(BeeNodeAddresses addresses)
        {
            if (Addresses is not null)
                throw new InvalidOperationException();
            Addresses = addresses;
        }

        /// <summary>
        /// Record the status the node answered about its network
        /// </summary>
        /// <param name="status">The status of the node</param>
        /// <param name="minConnectedPeers">The connected peers below which the node is isolated</param>
        internal void NetworkStatusRead(StatusNode status, int minConnectedPeers)
        {
            ArgumentNullException.ThrowIfNull(status);

            ConnectedPeers = status.ConnectedPeers;
            IsReachable = status.IsReachable;
            IsWarmingUp = status.IsWarmingUp;
            StorageRadius = status.StorageRadius;

            List<string> isolationReasons = [];
            if (status.ConnectedPeers < minConnectedPeers)
                isolationReasons.Add($"{status.ConnectedPeers} connected peers (at least {minConnectedPeers} required)");
            if (!status.IsReachable)
                isolationReasons.Add("not reachable by its peers");
            RecordNetworkReading(isolationReasons.Count > 0 ? string.Join(", ", isolationReasons) : null);
        }

        /// <summary>
        /// Record that the node didn't answer about its network: it can't be told in the network
        /// </summary>
        /// <param name="reason">Why the node didn't answer</param>
        internal void NetworkStatusUnavailable(string reason)
        {
            ConnectedPeers = null;
            IsReachable = null;
            IsWarmingUp = null;
            StorageRadius = null;
            RecordNetworkReading(reason);
        }

        internal void SucceededHeartbeatAttempt(DateTime timestamp)
        {
            lock (_errors)
            {
                _errors.Clear();
            }
            HeartbeatTimeStamp = timestamp;
            IsAlive = true;
        }

        // Helpers.
        /// <summary>
        /// Count a reading of the network of the node, isolated when a reason is given. A node read in the network is
        /// isolated only by two readings in a row, not by a dip of its peers; a node never read is isolated at once, as
        /// it may have been for long
        /// </summary>
        private void RecordNetworkReading(string? isolationReason)
        {
            if (isolationReason is null)
            {
                isolatedNetworkReadings = 0;
                IsIsolated = false;
                IsolationReason = null;
            }
            else
            {
                isolatedNetworkReadings++;
                if (isolatedNetworkReadings >= IsolatingNetworkReadings || !wasNetworkRead)
                    IsIsolated = true;
                if (IsIsolated)
                    IsolationReason = isolationReason;
            }
            wasNetworkRead = true;
        }
    }
}
