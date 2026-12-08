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

using Etherna.Beehive.Services.Domain;
using Etherna.Beehive.Services.Options;
using Etherna.Beehive.Services.Utilities;
using Etherna.Beehive.Services.Utilities.Models;
using Etherna.Scrinium.Core.Exceptions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;

namespace Etherna.Beehive.Pages.Admin
{
    public class NodesModel(
        IBeeNodeLiveManager beeNodeLiveManager,
        IBeeNodeService beeNodeService,
        IOptions<BeeNodesOptions> beeNodesOptions)
        : PageModel
    {
        // Properties.
        [TempData]
        public string? Message { get; set; }

        /// <summary>
        /// The connected peers below which a node is isolated
        /// </summary>
        public int MinConnectedPeers => beeNodesOptions.Value.MinConnectedPeers;

        /// <summary>
        /// The nodes beehive manages, by id, as their last heartbeat left them
        /// </summary>
        public IReadOnlyList<BeeNodeLiveInstance> Nodes { get; private set; } = [];

        // Methods.
        public void OnGet() =>
            Nodes = [.. beeNodeLiveManager.AllNodes.OrderBy(n => n.Id, StringComparer.Ordinal)];

        /// <summary>
        /// Register a node by its api url, as <c>POST /nodes</c> does
        /// </summary>
        /// <param name="newConnectionString">The api url of the node</param>
        /// <param name="newEnableBatchCreation">Whether beehive buys postage batches on the node</param>
        public async Task<IActionResult> OnPostAddAsync(string? newConnectionString, bool newEnableBatchCreation)
        {
            if (!TryParseNodeUrl(newConnectionString, out var url))
            {
                Message = $"The node was not registered: \"{newConnectionString}\" is not an absolute url";
                return RedirectToPage();
            }

            var node = await beeNodeService.AddNodeAsync(url, newEnableBatchCreation);
            Message = $"Node {node.Id} registered at {node.ConnectionString}, " +
                $"{(node.IsBatchCreationEnabled ? "buying" : "not buying")} postage batches on it: beehive reads it from the next heartbeat";

            return RedirectToPage();
        }

        /// <summary>
        /// Remove a node, as <c>DELETE /nodes/{id}</c> does: the postage batches it owns can't be used anymore
        /// </summary>
        public async Task<IActionResult> OnPostRemoveAsync(string nodeId)
        {
            ArgumentNullException.ThrowIfNull(nodeId);

            try
            {
                await beeNodeService.RemoveNodeAsync(nodeId);
                Message = $"Node {nodeId} removed: the postage batches it owns stay bound to it, and can't be used anymore";
            }
            catch (Exception e) when (e is FormatException or ScriniumEntityNotFoundException) //an id that is not one identifies no node
            {
                Message = $"Node {nodeId} not found";
            }

            return RedirectToPage();
        }

        /// <summary>
        /// Change the api url of a node, and whether beehive buys postage batches on it, as <c>PUT /nodes/{id}</c> does
        /// </summary>
        public async Task<IActionResult> OnPostUpdateAsync(string nodeId, string? connectionString, bool enableBatchCreation)
        {
            ArgumentNullException.ThrowIfNull(nodeId);

            if (!TryParseNodeUrl(connectionString, out var url))
            {
                Message = $"Node {nodeId} was not updated: \"{connectionString}\" is not an absolute url";
                return RedirectToPage();
            }

            try
            {
                await beeNodeService.UpdateNodeAsync(nodeId, url, enableBatchCreation);
                Message = $"Node {nodeId} updated: api url {url}, " +
                    $"{(enableBatchCreation ? "buying" : "not buying")} postage batches on it";
            }
            catch (Exception e) when (e is FormatException or ScriniumEntityNotFoundException) //an id that is not one identifies no node
            {
                Message = $"Node {nodeId} not found";
            }

            return RedirectToPage();
        }

        // Helpers.
        /// <summary>
        /// The api url of a node: absolute, as the api requires it
        /// </summary>
        private static bool TryParseNodeUrl(string? value, [NotNullWhen(true)] out Uri? url) =>
            Uri.TryCreate(value?.Trim(), UriKind.Absolute, out url);
    }
}
