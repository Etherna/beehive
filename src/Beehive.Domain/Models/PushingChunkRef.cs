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

using Etherna.SwarmSdk.Models;
using System;

namespace Etherna.Beehive.Domain.Models
{
    public class PushingChunkRef : EntityModelBase<string>
    {
        // Constructors.
        public PushingChunkRef(SwarmHash hash, PostageBatchId batchId, bool isSoc)
        {
            Hash = hash;
            BatchId = batchId;
            IsSoc = isSoc;
        }
#pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.
        protected PushingChunkRef() { }
#pragma warning restore CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.
        
        // Properties.
        public virtual PostageBatchId BatchId { get; protected set; }
        public virtual int FailedAttempts { get; protected set; }
        public virtual DateTime? HandledDateTime { get; protected set; }
        public virtual SwarmHash Hash { get; protected set; }

        /// <summary>
        /// Whether the chunk is a single owner chunk, as a feed update is: a claim of its batch takes it before the
        /// content chunks, so it doesn't wait behind the content queued before it
        /// </summary>
        public virtual bool IsSoc { get; protected set; }

        /// <summary>
        /// When the chunk was pushed to the owner node of its batch: null while it waits to be pushed. A pushed ref is
        /// kept for a minute, then deleted by the db: until then the chunk goes back to the queue if its node turns
        /// out isolated, having taken it with no peer to push it to
        /// </summary>
        public virtual DateTime? PushedDateTime { get; protected set; }
    }
}