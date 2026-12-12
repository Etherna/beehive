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
    /// The label values of the outcome of a chunk push
    /// </summary>
    internal static class ChunkPushResults
    {
        /// <summary>
        /// The owner node answered 404: the postage batch is gone
        /// </summary>
        public const string Failed404 = "failed_404";

        /// <summary>
        /// The owner node failed the push, or didn't answer: nothing says the chunk is at fault
        /// </summary>
        public const string FailedNode = "failed_node";

        /// <summary>
        /// The chunk failed on its own: beehive couldn't read it, or the node refused it with a 4xx other than 404
        /// </summary>
        public const string FailedOther = "failed_other";

        public const string Pushed = "pushed";
    }
}
