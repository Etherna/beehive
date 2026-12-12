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
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Etherna.Beehive.Services.Utilities
{
    internal sealed class PushChunksSignaler : IPushChunksSignaler
    {
        // Fields.
        //one signal at most, kept until a wait takes it: the ones raised meanwhile are dropped into it
        private readonly Channel<bool> signals = Channel.CreateBounded<bool>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

        // Methods.
        public void Signal() => signals.Writer.TryWrite(true);

        public async Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            using var timeoutCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCancellation.CancelAfter(timeout);
            try
            {
                await signals.Reader.WaitToReadAsync(timeoutCancellation.Token);
                signals.Reader.TryRead(out _);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { } //the timeout passed
        }
    }
}
