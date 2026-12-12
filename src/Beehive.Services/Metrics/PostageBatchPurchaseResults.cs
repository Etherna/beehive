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

namespace Etherna.Beehive.Services.Metrics
{
    /// <summary>
    /// The label values of the outcome of a postage batch purchase
    /// </summary>
    internal static class PostageBatchPurchaseResults
    {
        /// <summary>
        /// The node failed the purchase, or didn't answer
        /// </summary>
        public const string Failed = "failed";

        /// <summary>
        /// No node could buy the batch: every node is not alive, isolated, or not enabled to create batches
        /// </summary>
        public const string NoNode = "no_node";

        public const string Succeeded = "succeeded";
    }
}
