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
    /// The label values of the reason an upload's postage batch isn't usable on its owner node
    /// </summary>
    internal static class PostageBatchUsableCheckFailureReasons
    {
        /// <summary>
        /// The owner node is not registered, not alive, or failed the check
        /// </summary>
        public const string NodeUnavailable = "node_unavailable";

        /// <summary>
        /// The owner node answered 404: the batch is gone
        /// </summary>
        public const string NotFound = "not_found";

        /// <summary>
        /// The batch is not usable yet on the owner node
        /// </summary>
        public const string NotUsable = "not_usable";
    }
}
