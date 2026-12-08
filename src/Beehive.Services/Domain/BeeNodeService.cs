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
using Etherna.Beehive.Persistence;
using Etherna.Beehive.Services.Extensions;
using Etherna.Beehive.Services.Utilities;
using Etherna.Beehive.Services.Utilities.Models;
using Microsoft.Extensions.Logging;
using System;
using System.Threading.Tasks;

namespace Etherna.Beehive.Services.Domain
{
    public sealed class BeeNodeService(
        IBeeNodeLiveManager beeNodeLiveManager,
        IBeehiveDbContext dbContext,
        ILogger<BeeNodeService> logger)
        : IBeeNodeService
    {
        // Methods.
        public async Task<BeeNode> AddNodeAsync(Uri connectionString, bool isBatchCreationEnabled)
        {
            var node = new BeeNode(connectionString, isBatchCreationEnabled);
            await dbContext.BeeNodes.CreateAsync(node); //its live instance is added on the created event

            logger.NodeRegistered(node.Id, node.ConnectionString, node.IsBatchCreationEnabled);

            return node;
        }

        public async Task RemoveNodeAsync(string nodeId)
        {
            ArgumentNullException.ThrowIfNull(nodeId);

            await dbContext.BeeNodes.DeleteAsync(nodeId); //its live instance is removed on the deleted event

            logger.NodeRemoved(nodeId);
        }

        public async Task<BeeNode> SelectRandomHealthyNodeAsync()
        {
            var instance = await beeNodeLiveManager.TrySelectHealthyNodeAsync(BeeNodeSelectionMode.Random) ??
                throw new InvalidOperationException("Can't select a valid healthy node");
            return await dbContext.BeeNodes.FindOneAsync(instance.Id);
        }

        public async Task UpdateNodeAsync(string nodeId, Uri connectionString, bool isBatchCreationEnabled)
        {
            ArgumentNullException.ThrowIfNull(nodeId);
            ArgumentNullException.ThrowIfNull(connectionString);

            // Update live instance and db config.
            var nodeDb = await dbContext.BeeNodes.FindOneAsync(nodeId);
            var nodeLiveInstance = await beeNodeLiveManager.GetBeeNodeLiveInstanceAsync(nodeId);

            nodeDb.ConnectionString = connectionString;

            nodeLiveInstance.IsBatchCreationEnabled = isBatchCreationEnabled;
            nodeDb.IsBatchCreationEnabled = isBatchCreationEnabled;

            // Update config.
            await dbContext.SaveChangesAsync();

            // The live instance reads the node again, from its url.
            beeNodeLiveManager.TryRemoveBeeNode(nodeId);
            beeNodeLiveManager.TryAddBeeNode(nodeDb);

            logger.NodeConfigurationUpdated(nodeId);
        }
    }
}
