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
using System.Threading.Tasks;
using Xunit;

namespace Etherna.Beehive.Services.Utilities
{
    public class PushChunksSignalerTest
    {
        [Fact]
        public async Task KeepsASignalRaisedWhileNobodyWaitsForTheNextWait()
        {
            // Setup.
            var signaler = new PushChunksSignaler();
            signaler.Signal(); //raised while the push service is in a cycle, not waiting

            // Action.
            var wait = signaler.WaitAsync(TimeSpan.FromHours(1), TestContext.Current.CancellationToken);
            var completed = await Task.WhenAny(wait, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

            // Assert.
            Assert.Same(wait, completed); //at once, not at its timeout
        }
    }
}
