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

using Etherna.MongoDB.Driver;
using Etherna.Scrinium.Core.Repositories;
using Etherna.SwarmSdk.Models;
using Moq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PostageStamp = Etherna.Beehive.Domain.Models.PostageStamp;

namespace Etherna.Beehive.Services.Helpers
{
    /// <summary>
    /// The repository of the postage stamps over an in-memory list: the query lambdas run as they are over the
    /// list, and a creation is all or nothing, refused with a duplicate key when one of its chunks has a stamp on
    /// its batch already, as the unique index of the collection refuses it
    /// </summary>
    internal sealed class InMemoryPostageStamps
    {
        // Constructor.
        public InMemoryPostageStamps()
        {
            RepositoryMock.Setup(r => r.QueryElementsAsync(
                    It.IsAny<Func<IQueryable<PostageStamp>, Task<List<PostageStamp>>>>(),
                    null))
                .Returns((Func<IQueryable<PostageStamp>, Task<List<PostageStamp>>> query, AggregateOptions? _) =>
                    query(InMemoryQueryable.Of(Stamps)));
            RepositoryMock.Setup(r => r.QueryElementsAsync(
                    It.IsAny<Func<IQueryable<PostageStamp>, Task<List<SwarmHash>>>>(),
                    null))
                .Returns((Func<IQueryable<PostageStamp>, Task<List<SwarmHash>>> query, AggregateOptions? _) =>
                    query(InMemoryQueryable.Of(Stamps)));
            RepositoryMock.Setup(r => r.CreateAsync(It.IsAny<IEnumerable<PostageStamp>>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<PostageStamp> stamps, CancellationToken _) =>
                {
                    Create(stamps);
                    return Task.CompletedTask;
                });
        }

        // Properties.
        public Mock<IRepository<PostageStamp, string>> RepositoryMock { get; } = new();
        public List<PostageStamp> Stamps { get; } = [];

        // Methods.
        /// <summary>
        /// Create the stamps, all or none of them: a chunk with a stamp on its batch already, or twice among them,
        /// refuses the creation with the duplicate key of the driver
        /// </summary>
        public void Create(IEnumerable<PostageStamp> stamps)
        {
            ArgumentNullException.ThrowIfNull(stamps);

            var createdStamps = stamps.ToArray();
            var stampedChunks = Stamps.Select(s => (s.BatchId, s.ChunkHash)).ToHashSet();
            if (!createdStamps.All(s => stampedChunks.Add((s.BatchId, s.ChunkHash))))
                throw MongoExceptions.DuplicateKeyOnInsert("postageStamps");
            Stamps.AddRange(createdStamps);
        }
    }
}
