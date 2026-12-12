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

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Etherna.Beehive.Services.Utilities
{
    /// <summary>
    /// Tells the push service of this instance that chunk refs were queued, so that it doesn't wait for its next poll
    /// of the queue
    /// </summary>
    public interface IPushChunksSignaler
    {
        /// <summary>
        /// Signal that chunk refs were queued
        /// </summary>
        void Signal();

        /// <summary>
        /// Wait for a signal, or for the timeout to pass. A signal raised while nobody waits is kept for the next wait,
        /// and the signals raised before a wait takes them make one
        /// </summary>
        Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
    }
}
