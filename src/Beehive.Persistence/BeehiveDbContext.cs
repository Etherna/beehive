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

using Etherna.Beehive.Domain.Models;
using Etherna.Beehive.Persistence.Repositories;
using Etherna.DomainEvents;
using Etherna.MongoDB.Driver;
using Etherna.MongoDB.Driver.GridFS;
using Etherna.Scrinium.Core;
using Etherna.Scrinium.Core.Repositories;
using Etherna.Scrinium.Core.Serialization;
using Etherna.SwarmSdk.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using PostageStamp = Etherna.Beehive.Domain.Models.PostageStamp;

namespace Etherna.Beehive.Persistence
{
    public class BeehiveDbContext(
        IEventDispatcher eventDispatcher,
        BeeNode[]? seedDbBeeNodes)
        : DbContext, IBeehiveDbContext, IEventDispatcherDbContext
    {
        // Consts.
        private const string ModelMapsNamespace = "Etherna.Beehive.Persistence.ModelMaps";

        // Fields.
        private GridFSBucket? _chunksBucket;

        // Properties.
        //repositories
        public IRepository<BeeNode, string> BeeNodes { get; } = new DomainRepository<BeeNode, string>(
            new RepositoryOptions<BeeNode>("beeNodes")
            {
                IndexBuilders =
                [
                    (Builders<BeeNode>.IndexKeys.Ascending(n => n.ConnectionString), new CreateIndexOptions<BeeNode> { Unique = true })
                ]
            });
        public IRepository<ChunkPin, string> ChunkPins { get; } = new DomainRepository<ChunkPin, string>(
            new RepositoryOptions<ChunkPin>("chunkPins")
            {
                IndexBuilders =
                [
                    //the pins by age: the references of a check of every pin, the pages of the pins list
                    (Builders<ChunkPin>.IndexKeys.Ascending(p => p.CreationDateTime),
                        new CreateIndexOptions<ChunkPin>()),
                    //the lookups by reference until every deployment has built the unique index below. That one is
                    //built only once the check of the pins merged the duplicates of 0.4.11, and a dashboard migration
                    //run before would drop this one and fail the build of the other, leaving the lookups without an
                    //index: declared both, a migration run too early fails on this collection and keeps this one
                    (Builders<ChunkPin>.IndexKeys.Ascending(p => p.Reference),
                        new CreateIndexOptions<ChunkPin>()),
                    //one pin per reference. The pin an upload creates before it knows its content stores a null
                    //reference, and stays out of it: every reference stored sorts from the one of the zero hash on, a
                    //null doesn't, and a lookup of a reference falls in that range, so the planner can take the index
                    //for it (a filter on the type of the element excludes the nulls too, but no lookup would use the
                    //index). Named apart from the index above, on the same key
                    (Builders<ChunkPin>.IndexKeys.Ascending(p => p.Reference),
                        new CreateIndexOptions<ChunkPin>
                        {
                            Name = "doc_Reference_unique",
                            PartialFilterExpression = Builders<ChunkPin>.Filter.Gte(
                                p => p.Reference,
                                new SwarmReference(SwarmHash.Zero, null)),
                            Unique = true
                        })
                ]
            });
        public IRepository<PushingChunkRef, string> ChunkPushQueue { get; } =
            new Repository<PushingChunkRef, string>(new RepositoryOptions<PushingChunkRef>("chunkPushQueue")
            {
                IndexBuilders =
                [
                    //the waiting refs of a batch, its single owner chunks first, then by age: a claim reads the ones it
                    //takes, not the queue of the batch, and the search of the batch in turn reads the batches in the
                    //order of their ids, not their refs
                    (Builders<PushingChunkRef>.IndexKeys
                            .Ascending(r => r.BatchId)
                            .Ascending(r => r.PushedDateTime)
                            .Descending(r => r.IsSoc)
                            .Ascending(r => r.CreationDateTime),
                        new CreateIndexOptions<PushingChunkRef>()),
                    (Builders<PushingChunkRef>.IndexKeys.Ascending(r => r.FailedAttempts), new CreateIndexOptions<PushingChunkRef>()),
                    (Builders<PushingChunkRef>.IndexKeys.Ascending(r => r.HandledDateTime), new CreateIndexOptions<PushingChunkRef>()),
                    (Builders<PushingChunkRef>.IndexKeys.Ascending(r => r.PushedDateTime), //a pushed ref is deleted a minute after its push: until then it can go back to the queue
                        new CreateIndexOptions<PushingChunkRef> { ExpireAfter = TimeSpan.FromSeconds(60) })
                ]
            });
        public IRepository<LegacyChunk, string> Chunks { get; } =
            new Repository<LegacyChunk, string>(new RepositoryOptions<LegacyChunk>("chunks")
            {
                IndexBuilders =
                [
                    (Builders<LegacyChunk>.IndexKeys.Ascending(c => c.CreationDateTime), new CreateIndexOptions<LegacyChunk>()),
                    (Builders<LegacyChunk>.IndexKeys.Ascending(c => c.Hash), new CreateIndexOptions<LegacyChunk>())
                ]
            });
        public IGridFSBucket ChunksBucket
        {
            get
            {
                return _chunksBucket ??= new GridFSBucket(Engine.Database, new GridFSBucketOptions
                {
                    BucketName = "chunks",
                    WriteConcern = WriteConcern.WMajority,
                    ReadPreference = ReadPreference.Secondary
                });
            }
        }
        public IRepository<ChunksMigration, string> ChunksMigrations { get; } =
            new Repository<ChunksMigration, string>(new RepositoryOptions<ChunksMigration>("chunksMigrations")
            {
                IndexBuilders =
                [
                    (Builders<ChunksMigration>.IndexKeys.Descending(m => m.CreationDateTime), new CreateIndexOptions<ChunksMigration>())
                ]
            });
        public IRepository<NodePinImport, string> NodePinImports { get; } =
            new Repository<NodePinImport, string>(new RepositoryOptions<NodePinImport>("nodePinImports")
            {
                IndexBuilders =
                [
                    (Builders<NodePinImport>.IndexKeys
                            .Ascending(i => i.NodeId)
                            .Descending(i => i.CreationDateTime),
                        new CreateIndexOptions<NodePinImport>()),
                    (Builders<NodePinImport>.IndexKeys //the records of an import, newest first: in place of the automatic index of the reference
                            .Ascending(i => i.Import.Id)
                            .Descending(i => i.CreationDateTime),
                        new CreateIndexOptions<NodePinImport>()),
                    (Builders<NodePinImport>.IndexKeys.Ascending(i => i.Reference), //the imports of a content
                        new CreateIndexOptions<NodePinImport>())
                ]
            });
        public IRepository<NodePinsImport, string> NodePinsImports { get; } =
            new Repository<NodePinsImport, string>(new RepositoryOptions<NodePinsImport>("nodePinsImports")
            {
                IndexBuilders =
                [
                    (Builders<NodePinsImport>.IndexKeys
                            .Ascending(i => i.NodeId)
                            .Descending(i => i.CreationDateTime),
                        new CreateIndexOptions<NodePinsImport>())
                ]
            });
        public IRepository<PinCheck, string> PinChecks { get; } =
            new Repository<PinCheck, string>(new RepositoryOptions<PinCheck>("pinChecks")
            {
                IndexBuilders =
                [
                    (Builders<PinCheck>.IndexKeys //the records of a check, newest first: in place of the automatic index of the reference
                            .Ascending(r => r.ParentCheck.Id)
                            .Descending(r => r.CreationDateTime),
                        new CreateIndexOptions<PinCheck>())
                ]
            });
        public IRepository<PinsCheck, string> PinsChecks { get; } =
            new Repository<PinsCheck, string>(new RepositoryOptions<PinsCheck>("pinsChecks")
            {
                IndexBuilders =
                [
                    (Builders<PinsCheck>.IndexKeys.Descending(c => c.CreationDateTime), new CreateIndexOptions<PinsCheck>())
                ]
            });
        public IRepository<PostageBatchCache, string> PostageBatchesCache { get; } = new Repository<PostageBatchCache, string>(
            new RepositoryOptions<PostageBatchCache>("postageBatchesCache")
            {
                IndexBuilders =
                [
                    (Builders<PostageBatchCache>.IndexKeys.Ascending(b => b.BatchId),
                        new CreateIndexOptions<PostageBatchCache> { Unique = true }),
                ]
            });
        public IRepository<PostageStamp, string> PostageStamps { get; } = new Repository<PostageStamp, string>(
            new RepositoryOptions<PostageStamp>("postageStamps")
            {
                IndexBuilders =
                [
                    (Builders<PostageStamp>.IndexKeys
                            .Ascending(s => s.BatchId)
                            .Ascending(s => s.ChunkHash),
                        new CreateIndexOptions<PostageStamp> { Unique = true })
                ]
            });
        public ISwarmChunksRepository SwarmChunks { get; } =
            new SwarmChunksRepository(new RepositoryOptions<Chunk>("swarmChunks")
            {
                IndexBuilders =
                [
                    (Builders<Chunk>.IndexKeys.Ascending(c => c.CreationDateTime), new CreateIndexOptions<Chunk>())
                ]
            });

        //other properties
        public IEventDispatcher EventDispatcher { get; } = eventDispatcher;

        // Protected properties.
        protected override IEnumerable<IModelMapsCollector> ModelMapsCollectors =>
            from t in typeof(BeehiveDbContext).GetTypeInfo().Assembly.GetTypes()
            where t.IsClass && t.Namespace == ModelMapsNamespace
            where t.GetInterfaces().Contains(typeof(IModelMapsCollector))
            select Activator.CreateInstance(t) as IModelMapsCollector;

        // Public methods.
        public override async Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            var changedEntityModels = ChangedModelsList.OfType<EntityModelBase>().ToArray();

            // Save changes.
            await base.SaveChangesAsync(cancellationToken);
            
            // Dispatch events.
            foreach (var model in changedEntityModels)
            {
                await EventDispatcher.DispatchAsync(model.Events);
                model.ClearEvents();
            }
        }

        // Protected methods.
        protected override async Task SeedAsync()
        {
            if (seedDbBeeNodes is null)
                return;

            foreach (var node in seedDbBeeNodes)
                await BeeNodes.CreateAsync(node);
        }
    }
}
