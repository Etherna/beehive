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
using System;
using System.Threading.Tasks;

namespace Etherna.Beehive.Services.Domain
{
    public interface IBeeNodeService
    {
        /// <summary>
        /// Register a bee node by its api url: beehive reads it from the next heartbeat
        /// </summary>
        /// <param name="isBatchCreationEnabled">Whether beehive buys postage batches on the node</param>
        Task<BeeNode> AddNodeAsync(Uri connectionString, bool isBatchCreationEnabled);

        /// <summary>
        /// Remove a bee node from beehive. The postage batches it owns stay in the cache, bound to its id: they
        /// can't be used anymore, not even after registering the same node again, which gets a new id
        /// </summary>
        /// <exception cref="Etherna.Scrinium.Core.Exceptions.ScriniumEntityNotFoundException">No node has the id</exception>
        Task RemoveNodeAsync(string nodeId);

        Task<BeeNode> SelectRandomHealthyNodeAsync();

        /// <summary>
        /// Change the api url of a registered node, and whether beehive buys postage batches on it: the node is read
        /// again from its url
        /// </summary>
        /// <exception cref="Etherna.Scrinium.Core.Exceptions.ScriniumEntityNotFoundException">No node has the id</exception>
        Task UpdateNodeAsync(string nodeId, Uri connectionString, bool isBatchCreationEnabled);
    }
}
