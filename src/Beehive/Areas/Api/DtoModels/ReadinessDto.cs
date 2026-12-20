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

namespace Etherna.Beehive.Areas.Api.DtoModels
{
    /// <summary>
    /// The readiness of beehive, in the body a bee node answers: with status 200 when ready, 400 when not
    /// </summary>
    public sealed class ReadinessDto(string status, string version, string apiVersion)
    {
        /// <summary>
        /// "ready" when beehive can serve: at least a bee node alive, and its db answering with no migration holding
        /// it. "notReady" otherwise
        /// </summary>
        public string Status { get; } = status;

        /// <summary>
        /// The version of beehive: "beehive-" followed by the semver of its release, as "beehive-0.4.12". The prefix
        /// tells a beehive from a bee node, which answers the version of its build with no prefix
        /// </summary>
        public string Version { get; } = version;

        /// <summary>
        /// The version of the Swarm api beehive implements: a plain semver, the version of the api definition of
        /// the bee release it follows, as a bee node answers it
        /// </summary>
        public string ApiVersion { get; } = apiVersion;
    }
}