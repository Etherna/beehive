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
using Etherna.Beehive.Persistence.Helpers;
using Etherna.DomainEvents;
using Etherna.MongoDB.Bson;
using Etherna.MongoDB.Bson.IO;
using Etherna.MongoDB.Bson.Serialization;
using Etherna.MongoDB.Driver;
using Etherna.Scrinium.Core.Serialization.Serializers;
using Etherna.Scrinium.Core.Utility;
using Etherna.SwarmSdk.Models;
using Moq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;
using PostageStamp = Etherna.Beehive.Domain.Models.PostageStamp;

namespace Etherna.Beehive.Persistence.ModelMaps
{
    public class BeehiveDbContextDeserializationTest
    {
        // Fields.
        private readonly BeehiveDbContext dbContext;
        private readonly Mock<IMongoDatabase> mongoDatabaseMock = new();

        // Constructor.
        public BeehiveDbContextDeserializationTest()
        {
            // Setup dbContext.
            var eventDispatcherMock = new Mock<IEventDispatcher>();
            dbContext = new BeehiveDbContext(eventDispatcherMock.Object, null);

            DbContextMockHelper.InitializeDbContextMock(dbContext, mongoDatabaseMock);
        }

        // Data.
        public static IEnumerable<object[]> BeeNodeDeserializationTests
        {
            get
            {
                var tests = new List<DeserializationTestElement<BeeNode>>();

                // "6b94df32-034f-46f9-a5c1-239905ad5d07" - v0.4.0
                {
                    var sourceDocument =
                        """
                        {
                            "_id" : ObjectId("62d9e1ab5b300b294022c2c6"),
                            "_m" : "6b94df32-034f-46f9-a5c1-239905ad5d07",
                            "CreationDateTime" : ISODate("2022-07-21T23:47:54.036+0000"),
                            "ConnectionString" : "http://127.0.0.1:1633",
                            "IsBatchCreationEnabled" : true
                        }
                        """;

                    var expectedNodeMock = new Mock<BeeNode>();
                    expectedNodeMock.Setup(n => n.Id).Returns("62d9e1ab5b300b294022c2c6");
                    expectedNodeMock.Setup(n => n.CreationDateTime).Returns(new DateTime(2022, 07, 21, 23, 47, 54, 036));
                    expectedNodeMock.Setup(n => n.ConnectionString).Returns(new Uri("http://127.0.0.1:1633", UriKind.Absolute));
                    expectedNodeMock.Setup(n => n.IsBatchCreationEnabled).Returns(true);

                    tests.Add(new DeserializationTestElement<BeeNode>(sourceDocument, expectedNodeMock.Object));
                }

                return tests.Select(t => new object[] { t });
            }
        }

        public static IEnumerable<object[]> ChunkDeserializationTests
        {
            get
            {
                var tests = new List<DeserializationTestElement<Chunk>>();

                // "2886eaeb-2177-40af-8df4-090c9a74f9ca" - v0.4.12
                {
                    var sourceDocument =
                        """
                        {
                            "_id" : "fd06a035dcba7c912eb76db8ba696a63b01c7253614f28ee975f1bb60fbb222d",
                            "_s" : "2886eaeb-2177-40af-8df4-090c9a74f9ca",
                            "CreationDateTime" : ISODate("2026-11-19T17:00:36.480+0000"),
                            "IsSoc" : true,
                            "Payload" : BinData(0, "ABAAAAAAAABcnoa45zctbM5JJJklV1unLHANcvM2dNtAqyLpyOhrW7Rm20FRG7kB"),
                            "Pins" : [
                                {
                                    "_s" : "d04090e8-1246-4ab8-bd6b-a37d9339c638",
                                    "_id" : ObjectId("6aff2b340d57dfaa8a27644c")
                                }
                            ]
                        }
                        """;
                    
                    var expectedChunkMock = new Mock<Chunk>();
                    expectedChunkMock.Setup(c => c.Id).Returns("fd06a035dcba7c912eb76db8ba696a63b01c7253614f28ee975f1bb60fbb222d");
                    expectedChunkMock.Setup(c => c.CreationDateTime).Returns(new DateTime(2026, 11, 19, 17, 00, 36, 480));
                    expectedChunkMock.Setup(c => c.IsSoc).Returns(true);
                    expectedChunkMock.Setup(c => c.Payload).Returns(new byte[]
                    {
                        0, 16, 0, 0, 0, 0, 0, 0, 92, 158, 134, 184, 231, 55, 45, 108, 206, 73, 36, 153, 37, 87, 91, 167,
                        44, 112, 13, 114, 243, 54, 116, 219, 64, 171, 34, 233, 200, 232, 107, 91, 180, 102, 219, 65, 81,
                        27, 185, 1
                    });
                    {
                        var pinMock = new Mock<ChunkPin>();
                        pinMock.Setup(p => p.Id).Returns("6aff2b340d57dfaa8a27644c");
                        expectedChunkMock.Setup(c => c.Pins).Returns([pinMock.Object]);
                    }

                    tests.Add(new DeserializationTestElement<Chunk>(sourceDocument, expectedChunkMock.Object));
                }

                return tests.Select(t => new object[] { t });
            }
        }

        public static IEnumerable<object[]> ChunkPinDeserializationTests
        {
            get
            {
                var tests = new List<DeserializationTestElement<ChunkPin>>();
                
                // "63e584f0-2298-4c8f-bbc2-a84b90d836c2" - v0.4.1
                {
                    var sourceDocument =
                        """
                        {
                            "_id" : ObjectId("68b1d83ee745e3c427e2ff1b"),
                            "_m" : "63e584f0-2298-4c8f-bbc2-a84b90d836c2",
                            "CreationDateTime" : ISODate("2025-08-29T16:41:34.971+0000"),
                            "Reference" : "fec916246ac6f124c9d9ae2488e05311cda2e25e7e5cac2fdbe4f14914b29b9128ee51c12f9b4934756b5608d01451777788eea5df2770f36e6bc780e5f44f58",
                            "IsProcessed" : true,
                            "MissingChunks" : [

                            ],
                            "TotPinnedChunks" : NumberLong(392)
                        }
                        """;
                
                    var expectedNodeMock = new Mock<ChunkPin>();
                    expectedNodeMock.Setup(n => n.Id).Returns("68b1d83ee745e3c427e2ff1b");
                    expectedNodeMock.Setup(n => n.CreationDateTime).Returns(new DateTime(2025, 08, 29, 16, 41, 34, 971));
                    expectedNodeMock.Setup(n => n.Reference).Returns("fec916246ac6f124c9d9ae2488e05311cda2e25e7e5cac2fdbe4f14914b29b9128ee51c12f9b4934756b5608d01451777788eea5df2770f36e6bc780e5f44f58");
                    expectedNodeMock.Setup(n => n.IsProcessed).Returns(true);
                    expectedNodeMock.Setup(n => n.MissingChunks).Returns([]);
                    expectedNodeMock.Setup(n => n.TotPinnedChunks).Returns(392);
                    
                    tests.Add(new DeserializationTestElement<ChunkPin>(sourceDocument, expectedNodeMock.Object));
                }

                // "832d06b1-ed82-4f4f-9df9-ad24565df38d" - v0.4.0 - succeeded
                {
                    var sourceDocument =
                        """
                        {
                            "_id" : ObjectId("683834b4fd678b310f161d22"),
                            "_m" : "832d06b1-ed82-4f4f-9df9-ad24565df38d",
                            "CreationDateTime" : ISODate("2025-05-29T10:19:32.774+0000"),
                            "EncKey" : null,
                            "Hash" : "999ed1f9419ed5f5a410172e1a437fa83bd480942361ca73c511feb4736aed28",
                            "IsProcessed" : true,
                            "MissingChunks" : [

                            ],
                            "RecEnc" : false,
                            "TotPinnedChunks" : NumberLong(392)
                        }
                        """;
                
                    var expectedNodeMock = new Mock<ChunkPin>();
                    expectedNodeMock.Setup(n => n.Id).Returns("683834b4fd678b310f161d22");
                    expectedNodeMock.Setup(n => n.CreationDateTime).Returns(new DateTime(2025, 05, 29, 10, 19, 32, 774));
                    expectedNodeMock.Setup(n => n.Reference).Returns("999ed1f9419ed5f5a410172e1a437fa83bd480942361ca73c511feb4736aed28");
                    expectedNodeMock.Setup(n => n.IsProcessed).Returns(true);
                    expectedNodeMock.Setup(n => n.MissingChunks).Returns([]);
                    expectedNodeMock.Setup(n => n.TotPinnedChunks).Returns(392);
                    
                    tests.Add(new DeserializationTestElement<ChunkPin>(sourceDocument, expectedNodeMock.Object));
                }

                // "832d06b1-ed82-4f4f-9df9-ad24565df38d" - v0.4.0 - missing chunks
                {
                    var sourceDocument =
                        """
                        {
                            "_id" : ObjectId("683836940549de109dc450bb"),
                            "_m" : "832d06b1-ed82-4f4f-9df9-ad24565df38d",
                            "CreationDateTime" : ISODate("2025-05-29T10:27:32.106+0000"),
                            "EncKey" : "12345678919ed5f5a410172e1a437fa83bd480942361ca72c511feb4736aed28",
                            "Hash" : "999ed1f9419ed5f5a410172e1a437fa83bd480942361ca72c511feb4736aed28",
                            "IsProcessed" : true,
                            "MissingChunks" : [
                                "999ed1f9419ed5f5a410172e1a437fa83bd480942361ca72c511feb4736aed28"
                            ],
                            "RecEnc" : true,
                            "TotPinnedChunks" : NumberLong(0)
                        }
                        """;
                
                    var expectedNodeMock = new Mock<ChunkPin>();
                    expectedNodeMock.Setup(n => n.Id).Returns("683836940549de109dc450bb");
                    expectedNodeMock.Setup(n => n.CreationDateTime).Returns(new DateTime(2025, 05, 29, 10, 27, 32, 106));
                    expectedNodeMock.Setup(n => n.Reference).Returns("999ed1f9419ed5f5a410172e1a437fa83bd480942361ca72c511feb4736aed2812345678919ed5f5a410172e1a437fa83bd480942361ca72c511feb4736aed28");
                    expectedNodeMock.Setup(n => n.IsProcessed).Returns(true);
                    expectedNodeMock.Setup(n => n.MissingChunks).Returns(["999ed1f9419ed5f5a410172e1a437fa83bd480942361ca72c511feb4736aed28"]);
                    expectedNodeMock.Setup(n => n.TotPinnedChunks).Returns(0);
                    
                    tests.Add(new DeserializationTestElement<ChunkPin>(sourceDocument, expectedNodeMock.Object));
                }

                return tests.Select(t => new object[] { t });
            }
        }

        public static IEnumerable<object[]> ChunksMigrationDeserializationTests
        {
            get
            {
                var tests = new List<DeserializationTestElement<ChunksMigration>>();

                // "a12faa1d-ea6e-4f09-ab6f-0768a3de866d" - v0.4.12, stopped on request
                {
                    var sourceDocument =
                        """
                        {
                            "_id" : ObjectId("6b007ce2603ad1675b016794"),
                            "_s" : "a12faa1d-ea6e-4f09-ab6f-0768a3de866d",
                            "CreationDateTime" : ISODate("2026-11-20T17:01:22.352Z"),
                            "CompletedDateTime" : ISODate("2026-11-20T17:01:24.472Z"),
                            "FailureReason" : null,
                            "GridFsFilesFailed" : NumberLong(0),
                            "GridFsFilesInserted" : NumberLong(0),
                            "GridFsFilesMerged" : NumberLong(0),
                            "GridFsFilesRead" : NumberLong(0),
                            "GridFsFilesTotal" : NumberLong(1),
                            "IsStopped" : true,
                            "JobId" : "6b007ce264330bc91b6b3134",
                            "LegacyChunksFailed" : NumberLong(1),
                            "LegacyChunksInserted" : NumberLong(5999),
                            "LegacyChunksMerged" : NumberLong(0),
                            "LegacyChunksRead" : NumberLong(6000),
                            "LegacyChunksTotal" : NumberLong(30001),
                            "StartedDateTime" : ISODate("2026-11-20T17:01:22.444Z"),
                            "StopRequestedDateTime" : ISODate("2026-11-20T17:01:24.469Z")
                        }
                        """;

                    var expectedMigrationMock = new Mock<ChunksMigration>();
                    expectedMigrationMock.Setup(m => m.Id).Returns("6b007ce2603ad1675b016794");
                    expectedMigrationMock.Setup(m => m.CreationDateTime).Returns(new DateTime(2026, 11, 20, 17, 01, 22, 352));
                    expectedMigrationMock.Setup(m => m.CompletedDateTime).Returns(new DateTime(2026, 11, 20, 17, 01, 24, 472));
                    expectedMigrationMock.Setup(m => m.FailureReason).Returns((string?)null);
                    expectedMigrationMock.Setup(m => m.GridFsFilesFailed).Returns(0);
                    expectedMigrationMock.Setup(m => m.GridFsFilesInserted).Returns(0);
                    expectedMigrationMock.Setup(m => m.GridFsFilesMerged).Returns(0);
                    expectedMigrationMock.Setup(m => m.GridFsFilesRead).Returns(0);
                    expectedMigrationMock.Setup(m => m.GridFsFilesTotal).Returns(1);
                    expectedMigrationMock.Setup(m => m.IsStopped).Returns(true);
                    expectedMigrationMock.Setup(m => m.JobId).Returns("6b007ce264330bc91b6b3134");
                    expectedMigrationMock.Setup(m => m.LegacyChunksFailed).Returns(1);
                    expectedMigrationMock.Setup(m => m.LegacyChunksInserted).Returns(5999);
                    expectedMigrationMock.Setup(m => m.LegacyChunksMerged).Returns(0);
                    expectedMigrationMock.Setup(m => m.LegacyChunksRead).Returns(6000);
                    expectedMigrationMock.Setup(m => m.LegacyChunksTotal).Returns(30001);
                    expectedMigrationMock.Setup(m => m.StartedDateTime).Returns(new DateTime(2026, 11, 20, 17, 01, 22, 444));
                    expectedMigrationMock.Setup(m => m.StopRequestedDateTime).Returns(new DateTime(2026, 11, 20, 17, 01, 24, 469));

                    tests.Add(new DeserializationTestElement<ChunksMigration>(sourceDocument, expectedMigrationMock.Object));
                }

                return tests.Select(t => new object[] { t });
            }
        }

        public static IEnumerable<object[]> LegacyChunkDeserializationTests
        {
            get
            {
                var tests = new List<DeserializationTestElement<LegacyChunk>>();

                // "06aaf593-07af-4fca-99a9-bdc3718547d8" - v0.4.0
                {
                    var sourceDocument =
                        """
                        {
                            "_id" : ObjectId("683834b4fd678b310f161d23"),
                            "_m" : "06aaf593-07af-4fca-99a9-bdc3718547d8",
                            "CreationDateTime" : ISODate("2025-05-29T10:19:32.890+0000"),
                            "Hash" : "fd06a035dcba7c912eb76db8ba696a63b01c7253614f28ee975f1bb60fbb222d",
                            "IsSoc" : true,
                            "Payload" : BinData(0, "ABAAAAAAAABcnoa45zctbM5JJJklV1unLHANcvM2dNtAqyLpyOhrW7Rm20FRG7kB"),
                            "Pins" : [
                                {
                                    "_m" : "d04090e8-1246-4ab8-bd6b-a37d9339c638",
                                    "_id" : ObjectId("683834b4fd678b310f161d22")
                                }
                            ]
                        }
                        """;
                    
                    var expectedNodeMock = new Mock<LegacyChunk>();
                    expectedNodeMock.Setup(n => n.Id).Returns("683834b4fd678b310f161d23");
                    expectedNodeMock.Setup(n => n.CreationDateTime).Returns(new DateTime(2025, 05, 29, 10, 19, 32, 890));
                    expectedNodeMock.Setup(n => n.Hash).Returns("fd06a035dcba7c912eb76db8ba696a63b01c7253614f28ee975f1bb60fbb222d");
                    expectedNodeMock.Setup(n => n.IsSoc).Returns(true);
                    expectedNodeMock.Setup(n => n.Payload).Returns(new byte[]
                    {
                        0, 16, 0, 0, 0, 0, 0, 0, 92, 158, 134, 184, 231, 55, 45, 108, 206, 73, 36, 153, 37, 87, 91, 167,
                        44, 112, 13, 114, 243, 54, 116, 219, 64, 171, 34, 233, 200, 232, 107, 91, 180, 102, 219, 65, 81,
                        27, 185, 1
                    });
                    {
                        var pinMock = new Mock<ChunkPin>();
                        pinMock.Setup(p => p.Id).Returns("683834b4fd678b310f161d22");
                        expectedNodeMock.Setup(n => n.Pins).Returns([pinMock.Object]);
                    }

                    tests.Add(new DeserializationTestElement<LegacyChunk>(sourceDocument, expectedNodeMock.Object));
                }

                return tests.Select(t => new object[] { t });
            }
        }

        public static IEnumerable<object[]> NodePinImportDeserializationTests
        {
            get
            {
                var tests = new List<DeserializationTestElement<NodePinImport>>();

                // "529f1657-29f4-4c82-9355-6fa99750ad9d" - v0.4.11, imported and unpinned
                {
                    var sourceDocument =
                        """
                        {
                            "_id" : ObjectId("68f3a1b2c4d5e6f708192a41"),
                            "_m" : "529f1657-29f4-4c82-9355-6fa99750ad9d",
                            "CreationDateTime" : ISODate("2026-10-18T14:01:00.000+0000"),
                            "FailureReason" : null,
                            "Import" : {
                                "_m" : "a6f656c8-f1b7-4695-9c08-8ac2c380ba98",
                                "_id" : ObjectId("68f3a1b2c4d5e6f708192a3b")
                            },
                            "InvalidChunks" : [],
                            "MissingChunks" : [],
                            "NodeId" : "68311505d850b75f33146f7c",
                            "PinnedChunks" : NumberLong(4),
                            "Reference" : "496575f289a974f5888e734e36f81067f9917df636683c0b307c8c4aeba71dde",
                            "UnpinFailureReason" : null,
                            "UnpinnedByImport" : true,
                            "WasAlreadyPinned" : false
                        }
                        """;

                    var expectedMock = new Mock<NodePinImport>();
                    expectedMock.Setup(i => i.Id).Returns("68f3a1b2c4d5e6f708192a41");
                    expectedMock.Setup(i => i.CreationDateTime).Returns(new DateTime(2026, 10, 18, 14, 01, 00, 000));
                    expectedMock.Setup(i => i.FailureReason).Returns((string?)null);
                    var importMock = new Mock<NodePinsImport>();
                    importMock.Setup(i => i.Id).Returns("68f3a1b2c4d5e6f708192a3b");
                    expectedMock.Setup(i => i.Import).Returns(importMock.Object);
                    expectedMock.Setup(i => i.InvalidChunks).Returns([]);
                    expectedMock.Setup(i => i.MissingChunks).Returns([]);
                    expectedMock.Setup(i => i.NodeId).Returns("68311505d850b75f33146f7c");
                    expectedMock.Setup(i => i.PinnedChunks).Returns(4);
                    expectedMock.Setup(i => i.Reference).Returns("496575f289a974f5888e734e36f81067f9917df636683c0b307c8c4aeba71dde");
                    expectedMock.Setup(i => i.UnpinFailureReason).Returns((string?)null);
                    expectedMock.Setup(i => i.UnpinnedByImport).Returns(true);
                    expectedMock.Setup(i => i.WasAlreadyPinned).Returns(false);

                    tests.Add(new DeserializationTestElement<NodePinImport>(sourceDocument, expectedMock.Object));
                }

                // "529f1657-29f4-4c82-9355-6fa99750ad9d" - v0.4.11, failed with a missing chunk
                {
                    var sourceDocument =
                        """
                        {
                            "_id" : ObjectId("68f3a1b2c4d5e6f708192a42"),
                            "_m" : "529f1657-29f4-4c82-9355-6fa99750ad9d",
                            "CreationDateTime" : ISODate("2026-10-18T14:01:30.000+0000"),
                            "FailureReason" : "1 chunks missing on the node",
                            "Import" : {
                                "_m" : "a6f656c8-f1b7-4695-9c08-8ac2c380ba98",
                                "_id" : ObjectId("68f3a1b2c4d5e6f708192a3b")
                            },
                            "InvalidChunks" : [],
                            "MissingChunks" : ["bb00000000000000000000000000000000000000000000000000000000000009"],
                            "NodeId" : "68311505d850b75f33146f7c",
                            "PinnedChunks" : NumberLong(2),
                            "Reference" : "7518e1c0e9c1eb44f716b830753b24afff7aea42d51ae6ac94679f9aae118e9f",
                            "UnpinFailureReason" : null,
                            "UnpinnedByImport" : false,
                            "WasAlreadyPinned" : false
                        }
                        """;

                    var expectedMock = new Mock<NodePinImport>();
                    expectedMock.Setup(i => i.Id).Returns("68f3a1b2c4d5e6f708192a42");
                    expectedMock.Setup(i => i.CreationDateTime).Returns(new DateTime(2026, 10, 18, 14, 01, 30, 000));
                    expectedMock.Setup(i => i.FailureReason).Returns("1 chunks missing on the node");
                    var importMock = new Mock<NodePinsImport>();
                    importMock.Setup(i => i.Id).Returns("68f3a1b2c4d5e6f708192a3b");
                    expectedMock.Setup(i => i.Import).Returns(importMock.Object);
                    expectedMock.Setup(i => i.InvalidChunks).Returns([]);
                    expectedMock.Setup(i => i.MissingChunks).Returns(["bb00000000000000000000000000000000000000000000000000000000000009"]);
                    expectedMock.Setup(i => i.NodeId).Returns("68311505d850b75f33146f7c");
                    expectedMock.Setup(i => i.PinnedChunks).Returns(2);
                    expectedMock.Setup(i => i.Reference).Returns("7518e1c0e9c1eb44f716b830753b24afff7aea42d51ae6ac94679f9aae118e9f");
                    expectedMock.Setup(i => i.UnpinFailureReason).Returns((string?)null);
                    expectedMock.Setup(i => i.UnpinnedByImport).Returns(false);
                    expectedMock.Setup(i => i.WasAlreadyPinned).Returns(false);

                    tests.Add(new DeserializationTestElement<NodePinImport>(sourceDocument, expectedMock.Object));
                }

                return tests.Select(t => new object[] { t });
            }
        }

        public static IEnumerable<object[]> NodePinsImportDeserializationTests
        {
            get
            {
                var tests = new List<DeserializationTestElement<NodePinsImport>>();

                // "879c21f2-9ad8-4776-a904-605c26afe6dc" - v0.4.11, completed
                {
                    var sourceDocument =
                        """
                        {
                            "_id" : ObjectId("68f3a1b2c4d5e6f708192a3b"),
                            "_m" : "879c21f2-9ad8-4776-a904-605c26afe6dc",
                            "CreationDateTime" : ISODate("2026-10-18T14:00:00.000+0000"),
                            "CompletedDateTime" : ISODate("2026-10-18T14:05:30.000+0000"),
                            "FailedPins" : NumberLong(1),
                            "FailureReason" : null,
                            "ImportedPins" : NumberLong(12),
                            "JobId" : "68f3a1b2c4d5e6f708192a3c",
                            "NodeId" : "68311505d850b75f33146f7c",
                            "RequestedReferences" : [],
                            "SkippedPins" : NumberLong(3),
                            "StartedDateTime" : ISODate("2026-10-18T14:00:01.000+0000"),
                            "TotalPins" : NumberLong(16),
                            "UnpinImported" : true,
                            "UnpinnedPins" : NumberLong(15)
                        }
                        """;

                    var expectedImportMock = new Mock<NodePinsImport>();
                    expectedImportMock.Setup(i => i.Id).Returns("68f3a1b2c4d5e6f708192a3b");
                    expectedImportMock.Setup(i => i.CreationDateTime).Returns(new DateTime(2026, 10, 18, 14, 00, 00, 000));
                    expectedImportMock.Setup(i => i.CompletedDateTime).Returns(new DateTime(2026, 10, 18, 14, 05, 30, 000));
                    expectedImportMock.Setup(i => i.FailedPins).Returns(1);
                    expectedImportMock.Setup(i => i.FailureReason).Returns((string?)null);
                    expectedImportMock.Setup(i => i.ImportedPins).Returns(12);
                    expectedImportMock.Setup(i => i.JobId).Returns("68f3a1b2c4d5e6f708192a3c");
                    expectedImportMock.Setup(i => i.NodeId).Returns("68311505d850b75f33146f7c");
                    expectedImportMock.Setup(i => i.RequestedReferences).Returns([]);
                    expectedImportMock.Setup(i => i.SkippedPins).Returns(3);
                    expectedImportMock.Setup(i => i.StartedDateTime).Returns(new DateTime(2026, 10, 18, 14, 00, 01, 000));
                    expectedImportMock.Setup(i => i.TotalPins).Returns(16);
                    expectedImportMock.Setup(i => i.UnpinImported).Returns(true);
                    expectedImportMock.Setup(i => i.UnpinnedPins).Returns(15);

                    tests.Add(new DeserializationTestElement<NodePinsImport>(sourceDocument, expectedImportMock.Object));
                }

                // "879c21f2-9ad8-4776-a904-605c26afe6dc" - v0.4.11, pending, on two requested contents
                {
                    var sourceDocument =
                        """
                        {
                            "_id" : ObjectId("68f3a1b2c4d5e6f708192a3d"),
                            "_m" : "879c21f2-9ad8-4776-a904-605c26afe6dc",
                            "CreationDateTime" : ISODate("2026-10-18T15:00:00.000+0000"),
                            "CompletedDateTime" : null,
                            "FailedPins" : NumberLong(0),
                            "FailureReason" : null,
                            "ImportedPins" : NumberLong(0),
                            "JobId" : null,
                            "NodeId" : "dev-node",
                            "RequestedReferences" : [
                                "496575f289a974f5888e734e36f81067f9917df636683c0b307c8c4aeba71dde",
                                "7518e1c0e9c1eb44f716b830753b24afff7aea42d51ae6ac94679f9aae118e9f"
                            ],
                            "SkippedPins" : NumberLong(0),
                            "StartedDateTime" : null,
                            "TotalPins" : null,
                            "UnpinImported" : false,
                            "UnpinnedPins" : NumberLong(0)
                        }
                        """;

                    var expectedImportMock = new Mock<NodePinsImport>();
                    expectedImportMock.Setup(i => i.Id).Returns("68f3a1b2c4d5e6f708192a3d");
                    expectedImportMock.Setup(i => i.CreationDateTime).Returns(new DateTime(2026, 10, 18, 15, 00, 00, 000));
                    expectedImportMock.Setup(i => i.CompletedDateTime).Returns((DateTime?)null);
                    expectedImportMock.Setup(i => i.FailedPins).Returns(0);
                    expectedImportMock.Setup(i => i.FailureReason).Returns((string?)null);
                    expectedImportMock.Setup(i => i.ImportedPins).Returns(0);
                    expectedImportMock.Setup(i => i.JobId).Returns((string?)null);
                    expectedImportMock.Setup(i => i.NodeId).Returns("dev-node");
                    expectedImportMock.Setup(i => i.RequestedReferences).Returns(
                    [
                        "496575f289a974f5888e734e36f81067f9917df636683c0b307c8c4aeba71dde",
                        "7518e1c0e9c1eb44f716b830753b24afff7aea42d51ae6ac94679f9aae118e9f"
                    ]);
                    expectedImportMock.Setup(i => i.SkippedPins).Returns(0);
                    expectedImportMock.Setup(i => i.StartedDateTime).Returns((DateTime?)null);
                    expectedImportMock.Setup(i => i.TotalPins).Returns((long?)null);
                    expectedImportMock.Setup(i => i.UnpinImported).Returns(false);
                    expectedImportMock.Setup(i => i.UnpinnedPins).Returns(0);

                    tests.Add(new DeserializationTestElement<NodePinsImport>(sourceDocument, expectedImportMock.Object));
                }

                return tests.Select(t => new object[] { t });
            }
        }

        public static IEnumerable<object[]> PinCheckDeserializationTests
        {
            get
            {
                var tests = new List<DeserializationTestElement<PinCheck>>();

                // "b3e245e7-4685-4b7e-9e00-226d5e04b285" - v0.4.12, a content with missing and invalid chunks
                {
                    var sourceDocument =
                        """
                        {
                            "_id" : ObjectId("6922f1b2c4d5e6f708192b01"),
                            "_s" : "b3e245e7-4685-4b7e-9e00-226d5e04b285",
                            "CreationDateTime" : ISODate("2026-11-23T10:01:00.000+0000"),
                            "ParentCheck" : {
                                "_s" : "71627fbd-87d3-46f2-9f48-bfa786655758",
                                "_id" : ObjectId("6922f1b2c4d5e6f708192b00")
                            },
                            "FailureReason" : null,
                            "InvalidChunks" : NumberLong(1),
                            "MissingChunks" : NumberLong(2),
                            "Reference" : "496575f289a974f5888e734e36f81067f9917df636683c0b307c8c4aeba71dde",
                            "TotalChunks" : NumberLong(153)
                        }
                        """;

                    var expectedMock = new Mock<PinCheck>();
                    expectedMock.Setup(c => c.Id).Returns("6922f1b2c4d5e6f708192b01");
                    expectedMock.Setup(c => c.CreationDateTime).Returns(new DateTime(2026, 11, 23, 10, 01, 00, 000));
                    var checkMock = new Mock<PinsCheck>();
                    checkMock.Setup(c => c.Id).Returns("6922f1b2c4d5e6f708192b00");
                    expectedMock.Setup(c => c.ParentCheck).Returns(checkMock.Object);
                    expectedMock.Setup(c => c.FailureReason).Returns((string?)null);
                    expectedMock.Setup(c => c.InvalidChunks).Returns(1);
                    expectedMock.Setup(c => c.MissingChunks).Returns(2);
                    expectedMock.Setup(c => c.Outcome).Returns(PinCheckOutcome.Invalid);
                    expectedMock.Setup(c => c.Reference).Returns("496575f289a974f5888e734e36f81067f9917df636683c0b307c8c4aeba71dde");
                    expectedMock.Setup(c => c.TotalChunks).Returns(153);

                    tests.Add(new DeserializationTestElement<PinCheck>(sourceDocument, expectedMock.Object));
                }

                // "b3e245e7-4685-4b7e-9e00-226d5e04b285" - v0.4.12, a reference that could not be checked
                {
                    var sourceDocument =
                        """
                        {
                            "_id" : ObjectId("6922f1b2c4d5e6f708192b02"),
                            "_s" : "b3e245e7-4685-4b7e-9e00-226d5e04b285",
                            "CreationDateTime" : ISODate("2026-11-23T10:01:30.000+0000"),
                            "ParentCheck" : {
                                "_s" : "71627fbd-87d3-46f2-9f48-bfa786655758",
                                "_id" : ObjectId("6922f1b2c4d5e6f708192b00")
                            },
                            "FailureReason" : "The reference is not pinned",
                            "InvalidChunks" : NumberLong(0),
                            "MissingChunks" : NumberLong(0),
                            "Reference" : "7518e1c0e9c1eb44f716b830753b24afff7aea42d51ae6ac94679f9aae118e9f",
                            "TotalChunks" : NumberLong(0)
                        }
                        """;

                    var expectedMock = new Mock<PinCheck>();
                    expectedMock.Setup(c => c.Id).Returns("6922f1b2c4d5e6f708192b02");
                    expectedMock.Setup(c => c.CreationDateTime).Returns(new DateTime(2026, 11, 23, 10, 01, 30, 000));
                    var checkMock = new Mock<PinsCheck>();
                    checkMock.Setup(c => c.Id).Returns("6922f1b2c4d5e6f708192b00");
                    expectedMock.Setup(c => c.ParentCheck).Returns(checkMock.Object);
                    expectedMock.Setup(c => c.FailureReason).Returns("The reference is not pinned");
                    expectedMock.Setup(c => c.InvalidChunks).Returns(0);
                    expectedMock.Setup(c => c.MissingChunks).Returns(0);
                    expectedMock.Setup(c => c.Outcome).Returns(PinCheckOutcome.Failed);
                    expectedMock.Setup(c => c.Reference).Returns("7518e1c0e9c1eb44f716b830753b24afff7aea42d51ae6ac94679f9aae118e9f");
                    expectedMock.Setup(c => c.TotalChunks).Returns(0);

                    tests.Add(new DeserializationTestElement<PinCheck>(sourceDocument, expectedMock.Object));
                }

                return tests.Select(t => new object[] { t });
            }
        }

        public static IEnumerable<object[]> PinsCheckDeserializationTests
        {
            get
            {
                var tests = new List<DeserializationTestElement<PinsCheck>>();

                // "0a71148a-6fb7-4a97-8b8d-51e87b866870" - v0.4.12, completed, on the pins not succeeded
                {
                    var sourceDocument =
                        """
                        {
                            "_id" : ObjectId("6922f1b2c4d5e6f708192b00"),
                            "_s" : "0a71148a-6fb7-4a97-8b8d-51e87b866870",
                            "CreationDateTime" : ISODate("2026-11-23T10:00:00.000+0000"),
                            "CompletedDateTime" : ISODate("2026-11-23T10:30:00.000+0000"),
                            "CompletePins" : NumberLong(12),
                            "FailedPins" : NumberLong(1),
                            "FailureReason" : null,
                            "IncompletePins" : NumberLong(3),
                            "InvalidPins" : NumberLong(2),
                            "IsStopped" : false,
                            "JobId" : "6922f1b2c4d5e6f708192b0a",
                            "RequestedPinStates" : ["Incomplete", "Unprocessed"],
                            "RequestedReferences" : [],
                            "RunningReference" : null,
                            "StartedDateTime" : ISODate("2026-11-23T10:00:01.000+0000"),
                            "StopRequestedDateTime" : null,
                            "TotalPins" : NumberLong(18)
                        }
                        """;

                    var expectedMock = new Mock<PinsCheck>();
                    expectedMock.Setup(c => c.Id).Returns("6922f1b2c4d5e6f708192b00");
                    expectedMock.Setup(c => c.CreationDateTime).Returns(new DateTime(2026, 11, 23, 10, 00, 00, 000));
                    expectedMock.Setup(c => c.CompletedDateTime).Returns(new DateTime(2026, 11, 23, 10, 30, 00, 000));
                    expectedMock.Setup(c => c.CompletePins).Returns(12);
                    expectedMock.Setup(c => c.FailedPins).Returns(1);
                    expectedMock.Setup(c => c.FailureReason).Returns((string?)null);
                    expectedMock.Setup(c => c.IncompletePins).Returns(3);
                    expectedMock.Setup(c => c.InvalidPins).Returns(2);
                    expectedMock.Setup(c => c.IsStopped).Returns(false);
                    expectedMock.Setup(c => c.JobId).Returns("6922f1b2c4d5e6f708192b0a");
                    expectedMock.Setup(c => c.RequestedPinStates).Returns([ChunkPinState.Incomplete, ChunkPinState.Unprocessed]);
                    expectedMock.Setup(c => c.RequestedReferences).Returns([]);
                    expectedMock.Setup(c => c.RunningReference).Returns((SwarmReference?)null);
                    expectedMock.Setup(c => c.StartedDateTime).Returns(new DateTime(2026, 11, 23, 10, 00, 01, 000));
                    expectedMock.Setup(c => c.State).Returns(PinsCheckState.Completed);
                    expectedMock.Setup(c => c.StopRequestedDateTime).Returns((DateTime?)null);
                    expectedMock.Setup(c => c.TotalPins).Returns(18);

                    tests.Add(new DeserializationTestElement<PinsCheck>(sourceDocument, expectedMock.Object));
                }

                // "0a71148a-6fb7-4a97-8b8d-51e87b866870" - v0.4.12, running on two requested contents, asked to stop
                {
                    var sourceDocument =
                        """
                        {
                            "_id" : ObjectId("6922f1b2c4d5e6f708192b10"),
                            "_s" : "0a71148a-6fb7-4a97-8b8d-51e87b866870",
                            "CreationDateTime" : ISODate("2026-11-23T11:00:00.000+0000"),
                            "CompletedDateTime" : null,
                            "CompletePins" : NumberLong(1),
                            "FailedPins" : NumberLong(0),
                            "FailureReason" : null,
                            "IncompletePins" : NumberLong(0),
                            "InvalidPins" : NumberLong(0),
                            "IsStopped" : false,
                            "JobId" : "6922f1b2c4d5e6f708192b1a",
                            "RequestedPinStates" : [],
                            "RequestedReferences" : [
                                "496575f289a974f5888e734e36f81067f9917df636683c0b307c8c4aeba71dde",
                                "7518e1c0e9c1eb44f716b830753b24afff7aea42d51ae6ac94679f9aae118e9f"
                            ],
                            "RunningReference" : "7518e1c0e9c1eb44f716b830753b24afff7aea42d51ae6ac94679f9aae118e9f",
                            "StartedDateTime" : ISODate("2026-11-23T11:00:01.000+0000"),
                            "StopRequestedDateTime" : ISODate("2026-11-23T11:00:05.000+0000"),
                            "TotalPins" : NumberLong(2)
                        }
                        """;

                    var expectedMock = new Mock<PinsCheck>();
                    expectedMock.Setup(c => c.Id).Returns("6922f1b2c4d5e6f708192b10");
                    expectedMock.Setup(c => c.CreationDateTime).Returns(new DateTime(2026, 11, 23, 11, 00, 00, 000));
                    expectedMock.Setup(c => c.CompletedDateTime).Returns((DateTime?)null);
                    expectedMock.Setup(c => c.CompletePins).Returns(1);
                    expectedMock.Setup(c => c.FailedPins).Returns(0);
                    expectedMock.Setup(c => c.FailureReason).Returns((string?)null);
                    expectedMock.Setup(c => c.IncompletePins).Returns(0);
                    expectedMock.Setup(c => c.InvalidPins).Returns(0);
                    expectedMock.Setup(c => c.IsStopped).Returns(false);
                    expectedMock.Setup(c => c.JobId).Returns("6922f1b2c4d5e6f708192b1a");
                    expectedMock.Setup(c => c.RequestedPinStates).Returns([]);
                    expectedMock.Setup(c => c.RequestedReferences).Returns(
                    [
                        "496575f289a974f5888e734e36f81067f9917df636683c0b307c8c4aeba71dde",
                        "7518e1c0e9c1eb44f716b830753b24afff7aea42d51ae6ac94679f9aae118e9f"
                    ]);
                    expectedMock.Setup(c => c.RunningReference).Returns("7518e1c0e9c1eb44f716b830753b24afff7aea42d51ae6ac94679f9aae118e9f");
                    expectedMock.Setup(c => c.StartedDateTime).Returns(new DateTime(2026, 11, 23, 11, 00, 01, 000));
                    expectedMock.Setup(c => c.State).Returns(PinsCheckState.Running);
                    expectedMock.Setup(c => c.StopRequestedDateTime).Returns(new DateTime(2026, 11, 23, 11, 00, 05, 000));
                    expectedMock.Setup(c => c.TotalPins).Returns(2);

                    tests.Add(new DeserializationTestElement<PinsCheck>(sourceDocument, expectedMock.Object));
                }

                return tests.Select(t => new object[] { t });
            }
        }

        public static IEnumerable<object[]> PostageBatchCacheDeserializationTests
        {
            get
            {
                var tests = new List<DeserializationTestElement<PostageBatchCache>>();

                // "38f60c18-d20c-4d24-a619-2af9d7a5119f" - v0.4.0
                {
                    var sourceDocument = File.ReadAllText("TxtDocuments/38f60c18-d20c-4d24-a619-2af9d7a5119f");
                
                    var expectedNodeMock = new Mock<PostageBatchCache>();
                    expectedNodeMock.Setup(n => n.Id).Returns("68383479fd678b310f161d21");
                    expectedNodeMock.Setup(n => n.CreationDateTime).Returns(new DateTime(2025, 05, 29, 10, 18, 33, 413));
                    expectedNodeMock.Setup(n => n.BatchId).Returns("c1845f41a7935a0366c6475974f8875ea569ade8aec5d34e856f2c88c0b0695f");
                    expectedNodeMock.Setup(n => n.Depth).Returns(25);
                    expectedNodeMock.Setup(n => n.IsImmutable).Returns(true);
                    expectedNodeMock.Setup(n => n.OwnerNodeId).Returns("68311505d850b75f33146f7c");
                
                    tests.Add(new DeserializationTestElement<PostageBatchCache>(sourceDocument, expectedNodeMock.Object));
                }

                return tests.Select(t => new object[] { t });
            }
        }

        public static IEnumerable<object[]> PostageStampDeserializationTests
        {
            get
            {
                var tests = new List<DeserializationTestElement<PostageStamp>>();

                // "a7a3075b-ab81-4bd0-8a5e-a35a5a576a71" - v0.4.0
                {
                    var sourceDocument =
                        """
                        {
                            "_id" : ObjectId("683834b4fd678b310f161eaa"),
                            "_m" : "a7a3075b-ab81-4bd0-8a5e-a35a5a576a71",
                            "CreationDateTime" : ISODate("2025-05-29T10:19:32.975+0000"),
                            "BatchId" : "c1845f41a7935a0366c6475974f8875ea569ade8aec5d34e856f2c88c0b0695f",
                            "ChunkHash" : "eeb4cd7212fc58ab4362a322c25a5fb71278cba959e9c1f8f88d24bc9c2919c4",
                            "BucketId" : NumberInt(61108),
                            "BucketCounter" : NumberInt(1)
                        }
                        """;
                
                    var expectedNodeMock = new Mock<PostageStamp>();
                    expectedNodeMock.Setup(n => n.Id).Returns("683834b4fd678b310f161eaa");
                    expectedNodeMock.Setup(n => n.CreationDateTime).Returns(new DateTime(2025, 05, 29, 10, 19, 32, 975));
                    expectedNodeMock.Setup(n => n.BatchId).Returns("c1845f41a7935a0366c6475974f8875ea569ade8aec5d34e856f2c88c0b0695f");
                    expectedNodeMock.Setup(n => n.ChunkHash).Returns("eeb4cd7212fc58ab4362a322c25a5fb71278cba959e9c1f8f88d24bc9c2919c4");
                    expectedNodeMock.Setup(n => n.BucketId).Returns(61108);
                    expectedNodeMock.Setup(n => n.BucketCounter).Returns(1);
                
                    tests.Add(new DeserializationTestElement<PostageStamp>(sourceDocument, expectedNodeMock.Object));
                }

                return tests.Select(t => new object[] { t });
            }
        }

        public static IEnumerable<object[]> PushingChunkRefDeserializationTests
        {
            get
            {
                var tests = new List<DeserializationTestElement<PushingChunkRef>>();

                // "30e3473f-5d56-4821-9c66-aa8922b46942" - v0.4.0
                {
                    var sourceDocument =
                        """
                        {
                            "_id" : ObjectId("683834b5fd678b310f16202f"),
                            "_m" : "30e3473f-5d56-4821-9c66-aa8922b46942",
                            "CreationDateTime" : ISODate("2025-05-29T10:19:32.890+0000"),
                            "BatchId" : "c1845f41a7935a0366c6475974f8875ea569ade8aec5d34e856f2c88c0b0695f",
                            "FailedAttempts" : NumberInt(10),
                            "HandledDateTime" : ISODate("2025-05-29T10:22:33.892+0000"),
                            "Hash" : "038f0b1c228f83058bf0fb5cc4b572a01d67c2eb0fd81a197b944970b48d8428"
                        }
                        """;
                
                    var expectedNodeMock = new Mock<PushingChunkRef>();
                    expectedNodeMock.Setup(n => n.Id).Returns("683834b5fd678b310f16202f");
                    expectedNodeMock.Setup(n => n.CreationDateTime).Returns(new DateTime(2025, 05, 29, 10, 19, 32, 890));
                    expectedNodeMock.Setup(n => n.BatchId).Returns("c1845f41a7935a0366c6475974f8875ea569ade8aec5d34e856f2c88c0b0695f");
                    expectedNodeMock.Setup(n => n.FailedAttempts).Returns(10);
                    expectedNodeMock.Setup(n => n.HandledDateTime).Returns(new DateTime(2025, 05, 29, 10, 22, 33, 892));
                    expectedNodeMock.Setup(n => n.Hash).Returns("038f0b1c228f83058bf0fb5cc4b572a01d67c2eb0fd81a197b944970b48d8428");
                
                    tests.Add(new DeserializationTestElement<PushingChunkRef>(sourceDocument, expectedNodeMock.Object));
                }

                // "30e3473f-5d56-4821-9c66-aa8922b46942" - v0.4.12, pushed
                {
                    var sourceDocument =
                        """
                        {
                            "_id" : ObjectId("6b1802e0e441ace2eb1c8159"),
                            "_m" : "30e3473f-5d56-4821-9c66-aa8922b46942",
                            "CreationDateTime" : ISODate("2026-12-08T13:14:40.120+0000"),
                            "BatchId" : "c1845f41a7935a0366c6475974f8875ea569ade8aec5d34e856f2c88c0b0695f",
                            "FailedAttempts" : NumberInt(0),
                            "HandledDateTime" : ISODate("2026-12-08T13:14:43.310+0000"),
                            "Hash" : "038f0b1c228f83058bf0fb5cc4b572a01d67c2eb0fd81a197b944970b48d8428",
                            "PushedDateTime" : ISODate("2026-12-08T13:14:43.452+0000")
                        }
                        """;

                    var expectedNodeMock = new Mock<PushingChunkRef>();
                    expectedNodeMock.Setup(n => n.Id).Returns("6b1802e0e441ace2eb1c8159");
                    expectedNodeMock.Setup(n => n.CreationDateTime).Returns(new DateTime(2026, 12, 08, 13, 14, 40, 120));
                    expectedNodeMock.Setup(n => n.BatchId).Returns("c1845f41a7935a0366c6475974f8875ea569ade8aec5d34e856f2c88c0b0695f");
                    expectedNodeMock.Setup(n => n.FailedAttempts).Returns(0);
                    expectedNodeMock.Setup(n => n.HandledDateTime).Returns(new DateTime(2026, 12, 08, 13, 14, 43, 310));
                    expectedNodeMock.Setup(n => n.Hash).Returns("038f0b1c228f83058bf0fb5cc4b572a01d67c2eb0fd81a197b944970b48d8428");
                    expectedNodeMock.Setup(n => n.PushedDateTime).Returns(new DateTime(2026, 12, 08, 13, 14, 43, 452));

                    tests.Add(new DeserializationTestElement<PushingChunkRef>(sourceDocument, expectedNodeMock.Object));
                }

                return tests.Select(t => new object[] { t });
            }
        }
        
        // Tests.
        [Theory, MemberData(nameof(BeeNodeDeserializationTests))]
        public void BeeNodeDeserialization(DeserializationTestElement<BeeNode> testElement)
        {
            ArgumentNullException.ThrowIfNull(testElement);

            // Setup.
            using var documentReader = new JsonReader(testElement.SourceDocument);
            var modelMapSerializer = new ModelMapSerializer<BeeNode>(dbContext.Engine);
            var deserializationContext = BsonDeserializationContext.CreateRoot(documentReader);
            testElement.SetupAction(mongoDatabaseMock, dbContext);

            // Action.
            using var dbExecutionContext = new DbExecutionContextHandler(dbContext); //run into a db execution context
            var result = modelMapSerializer.Deserialize(deserializationContext);

            // Assert.
            Assert.Equal(testElement.ExpectedModel.Id, result.Id);
            Assert.Equal(testElement.ExpectedModel.CreationDateTime, result.CreationDateTime);
            Assert.Equal(testElement.ExpectedModel.ConnectionString, result.ConnectionString);
            Assert.Equal(testElement.ExpectedModel.IsBatchCreationEnabled, result.IsBatchCreationEnabled);
            Assert.NotNull(result.Id);
            Assert.NotNull(result.ConnectionString);
        }
        
        [Theory, MemberData(nameof(ChunkDeserializationTests))]
        public void ChunkDeserialization(DeserializationTestElement<Chunk> testElement)
        {
            ArgumentNullException.ThrowIfNull(testElement);

            // Setup.
            using var documentReader = new JsonReader(testElement.SourceDocument);
            var modelMapSerializer = new ModelMapSerializer<Chunk>(dbContext.Engine);
            var deserializationContext = BsonDeserializationContext.CreateRoot(documentReader);
            testElement.SetupAction(mongoDatabaseMock, dbContext);

            // Action.
            using var dbExecutionContext = new DbExecutionContextHandler(dbContext); //run into a db execution context
            var result = modelMapSerializer.Deserialize(deserializationContext);

            // Assert.
            Assert.Equal(testElement.ExpectedModel.Id, result.Id);
            Assert.Equal(testElement.ExpectedModel.CreationDateTime, result.CreationDateTime);
            Assert.Equal(testElement.ExpectedModel.IsSoc, result.IsSoc);
            Assert.Equal(testElement.ExpectedModel.Payload, result.Payload);
            Assert.Equal(testElement.ExpectedModel.Pins, result.Pins, EntityModelEqualityComparer.Instance);
        }
        
        [Theory, MemberData(nameof(ChunkPinDeserializationTests))]
        public void ChunkPinDeserialization(DeserializationTestElement<ChunkPin> testElement)
        {
            ArgumentNullException.ThrowIfNull(testElement);

            // Setup.
            using var documentReader = new JsonReader(testElement.SourceDocument);
            var modelMapSerializer = new ModelMapSerializer<ChunkPin>(dbContext.Engine);
            var deserializationContext = BsonDeserializationContext.CreateRoot(documentReader);
            testElement.SetupAction(mongoDatabaseMock, dbContext);

            // Action.
            using var dbExecutionContext = new DbExecutionContextHandler(dbContext); //run into a db execution context
            var result = modelMapSerializer.Deserialize(deserializationContext);

            // Assert.
            Assert.Equal(testElement.ExpectedModel.Id, result.Id);
            Assert.Equal(testElement.ExpectedModel.CreationDateTime, result.CreationDateTime);
            Assert.Equal(testElement.ExpectedModel.Reference, result.Reference);
            Assert.Equal(testElement.ExpectedModel.IsProcessed, result.IsProcessed);
            Assert.Equal(testElement.ExpectedModel.MissingChunks, result.MissingChunks);
            Assert.Equal(testElement.ExpectedModel.TotPinnedChunks, result.TotPinnedChunks);
            Assert.NotNull(result.Id);
        }
        
        [Theory, MemberData(nameof(ChunksMigrationDeserializationTests))]
        public void ChunksMigrationDeserialization(DeserializationTestElement<ChunksMigration> testElement)
        {
            ArgumentNullException.ThrowIfNull(testElement);

            // Setup.
            using var documentReader = new JsonReader(testElement.SourceDocument);
            var modelMapSerializer = new ModelMapSerializer<ChunksMigration>(dbContext.Engine);
            var deserializationContext = BsonDeserializationContext.CreateRoot(documentReader);
            testElement.SetupAction(mongoDatabaseMock, dbContext);

            // Action.
            using var dbExecutionContext = new DbExecutionContextHandler(dbContext); //run into a db execution context
            var result = modelMapSerializer.Deserialize(deserializationContext);

            // Assert.
            Assert.Equal(testElement.ExpectedModel.Id, result.Id);
            Assert.Equal(testElement.ExpectedModel.CreationDateTime, result.CreationDateTime);
            Assert.Equal(testElement.ExpectedModel.CompletedDateTime, result.CompletedDateTime);
            Assert.Equal(testElement.ExpectedModel.FailureReason, result.FailureReason);
            Assert.Equal(testElement.ExpectedModel.GridFsFilesFailed, result.GridFsFilesFailed);
            Assert.Equal(testElement.ExpectedModel.GridFsFilesInserted, result.GridFsFilesInserted);
            Assert.Equal(testElement.ExpectedModel.GridFsFilesMerged, result.GridFsFilesMerged);
            Assert.Equal(testElement.ExpectedModel.GridFsFilesRead, result.GridFsFilesRead);
            Assert.Equal(testElement.ExpectedModel.GridFsFilesTotal, result.GridFsFilesTotal);
            Assert.Equal(testElement.ExpectedModel.IsStopped, result.IsStopped);
            Assert.Equal(testElement.ExpectedModel.JobId, result.JobId);
            Assert.Equal(testElement.ExpectedModel.LegacyChunksFailed, result.LegacyChunksFailed);
            Assert.Equal(testElement.ExpectedModel.LegacyChunksInserted, result.LegacyChunksInserted);
            Assert.Equal(testElement.ExpectedModel.LegacyChunksMerged, result.LegacyChunksMerged);
            Assert.Equal(testElement.ExpectedModel.LegacyChunksRead, result.LegacyChunksRead);
            Assert.Equal(testElement.ExpectedModel.LegacyChunksTotal, result.LegacyChunksTotal);
            Assert.Equal(testElement.ExpectedModel.StartedDateTime, result.StartedDateTime);
            Assert.Equal(testElement.ExpectedModel.StopRequestedDateTime, result.StopRequestedDateTime);
            Assert.Equal(ChunksMigrationState.Stopped, result.State);
        }

        [Theory, MemberData(nameof(LegacyChunkDeserializationTests))]
        public void LegacyChunkDeserialization(DeserializationTestElement<LegacyChunk> testElement)
        {
            ArgumentNullException.ThrowIfNull(testElement);

            // Setup.
            using var documentReader = new JsonReader(testElement.SourceDocument);
            var modelMapSerializer = new ModelMapSerializer<LegacyChunk>(dbContext.Engine);
            var deserializationContext = BsonDeserializationContext.CreateRoot(documentReader);
            testElement.SetupAction(mongoDatabaseMock, dbContext);

            // Action.
            using var dbExecutionContext = new DbExecutionContextHandler(dbContext); //run into a db execution context
            var result = modelMapSerializer.Deserialize(deserializationContext);

            // Assert.
            Assert.Equal(testElement.ExpectedModel.Id, result.Id);
            Assert.Equal(testElement.ExpectedModel.CreationDateTime, result.CreationDateTime);
            Assert.Equal(testElement.ExpectedModel.Hash, result.Hash);
            Assert.Equal(testElement.ExpectedModel.IsSoc, result.IsSoc);
            Assert.Equal(testElement.ExpectedModel.Payload, result.Payload);
            Assert.Equal(testElement.ExpectedModel.Pins, result.Pins, EntityModelEqualityComparer.Instance);
            Assert.NotNull(result.Id);
        }
        
        [Theory, MemberData(nameof(NodePinImportDeserializationTests))]
        public void NodePinImportDeserialization(DeserializationTestElement<NodePinImport> testElement)
        {
            ArgumentNullException.ThrowIfNull(testElement);

            // Setup.
            using var documentReader = new JsonReader(testElement.SourceDocument);
            var modelMapSerializer = new ModelMapSerializer<NodePinImport>(dbContext.Engine);
            var deserializationContext = BsonDeserializationContext.CreateRoot(documentReader);
            testElement.SetupAction(mongoDatabaseMock, dbContext);

            // Action.
            using var dbExecutionContext = new DbExecutionContextHandler(dbContext); //run into a db execution context
            var result = modelMapSerializer.Deserialize(deserializationContext);

            // Assert.
            Assert.Equal(testElement.ExpectedModel.Id, result.Id);
            Assert.Equal(testElement.ExpectedModel.CreationDateTime, result.CreationDateTime);
            Assert.Equal(testElement.ExpectedModel.FailureReason, result.FailureReason);
            Assert.Equal(testElement.ExpectedModel.Import.Id, result.Import.Id);
            Assert.Equal(testElement.ExpectedModel.InvalidChunks, result.InvalidChunks);
            Assert.Equal(testElement.ExpectedModel.MissingChunks, result.MissingChunks);
            Assert.Equal(testElement.ExpectedModel.NodeId, result.NodeId);
            Assert.Equal(testElement.ExpectedModel.PinnedChunks, result.PinnedChunks);
            Assert.Equal(testElement.ExpectedModel.Reference, result.Reference);
            Assert.Equal(testElement.ExpectedModel.UnpinFailureReason, result.UnpinFailureReason);
            Assert.Equal(testElement.ExpectedModel.UnpinnedByImport, result.UnpinnedByImport);
            Assert.Equal(testElement.ExpectedModel.WasAlreadyPinned, result.WasAlreadyPinned);
            Assert.NotNull(result.Id);
        }

        [Theory, MemberData(nameof(NodePinsImportDeserializationTests))]
        public void NodePinsImportDeserialization(DeserializationTestElement<NodePinsImport> testElement)
        {
            ArgumentNullException.ThrowIfNull(testElement);

            // Setup.
            using var documentReader = new JsonReader(testElement.SourceDocument);
            var modelMapSerializer = new ModelMapSerializer<NodePinsImport>(dbContext.Engine);
            var deserializationContext = BsonDeserializationContext.CreateRoot(documentReader);
            testElement.SetupAction(mongoDatabaseMock, dbContext);

            // Action.
            using var dbExecutionContext = new DbExecutionContextHandler(dbContext); //run into a db execution context
            var result = modelMapSerializer.Deserialize(deserializationContext);

            // Assert.
            Assert.Equal(testElement.ExpectedModel.Id, result.Id);
            Assert.Equal(testElement.ExpectedModel.CreationDateTime, result.CreationDateTime);
            Assert.Equal(testElement.ExpectedModel.CompletedDateTime, result.CompletedDateTime);
            Assert.Equal(testElement.ExpectedModel.FailedPins, result.FailedPins);
            Assert.Equal(testElement.ExpectedModel.FailureReason, result.FailureReason);
            Assert.Equal(testElement.ExpectedModel.ImportedPins, result.ImportedPins);
            Assert.Equal(testElement.ExpectedModel.JobId, result.JobId);
            Assert.Equal(testElement.ExpectedModel.NodeId, result.NodeId);
            Assert.Equal(testElement.ExpectedModel.RequestedReferences, result.RequestedReferences);
            Assert.Equal(testElement.ExpectedModel.SkippedPins, result.SkippedPins);
            Assert.Equal(testElement.ExpectedModel.StartedDateTime, result.StartedDateTime);
            Assert.Equal(testElement.ExpectedModel.TotalPins, result.TotalPins);
            Assert.Equal(testElement.ExpectedModel.UnpinImported, result.UnpinImported);
            Assert.Equal(testElement.ExpectedModel.UnpinnedPins, result.UnpinnedPins);
            Assert.NotNull(result.Id);
        }

        [Theory, MemberData(nameof(PinCheckDeserializationTests))]
        public void PinCheckDeserialization(DeserializationTestElement<PinCheck> testElement)
        {
            ArgumentNullException.ThrowIfNull(testElement);

            // Setup.
            using var documentReader = new JsonReader(testElement.SourceDocument);
            var modelMapSerializer = new ModelMapSerializer<PinCheck>(dbContext.Engine);
            var deserializationContext = BsonDeserializationContext.CreateRoot(documentReader);
            testElement.SetupAction(mongoDatabaseMock, dbContext);

            // Action.
            using var dbExecutionContext = new DbExecutionContextHandler(dbContext); //run into a db execution context
            var result = modelMapSerializer.Deserialize(deserializationContext);

            // Assert.
            Assert.Equal(testElement.ExpectedModel.Id, result.Id);
            Assert.Equal(testElement.ExpectedModel.CreationDateTime, result.CreationDateTime);
            Assert.Equal(testElement.ExpectedModel.ParentCheck.Id, result.ParentCheck.Id);
            Assert.Equal(testElement.ExpectedModel.FailureReason, result.FailureReason);
            Assert.Equal(testElement.ExpectedModel.InvalidChunks, result.InvalidChunks);
            Assert.Equal(testElement.ExpectedModel.MissingChunks, result.MissingChunks);
            Assert.Equal(testElement.ExpectedModel.Outcome, result.Outcome);
            Assert.Equal(testElement.ExpectedModel.Reference, result.Reference);
            Assert.Equal(testElement.ExpectedModel.TotalChunks, result.TotalChunks);
            Assert.NotNull(result.Id);
        }

        [Theory, MemberData(nameof(PinsCheckDeserializationTests))]
        public void PinsCheckDeserialization(DeserializationTestElement<PinsCheck> testElement)
        {
            ArgumentNullException.ThrowIfNull(testElement);

            // Setup.
            using var documentReader = new JsonReader(testElement.SourceDocument);
            var modelMapSerializer = new ModelMapSerializer<PinsCheck>(dbContext.Engine);
            var deserializationContext = BsonDeserializationContext.CreateRoot(documentReader);
            testElement.SetupAction(mongoDatabaseMock, dbContext);

            // Action.
            using var dbExecutionContext = new DbExecutionContextHandler(dbContext); //run into a db execution context
            var result = modelMapSerializer.Deserialize(deserializationContext);

            // Assert.
            Assert.Equal(testElement.ExpectedModel.Id, result.Id);
            Assert.Equal(testElement.ExpectedModel.CreationDateTime, result.CreationDateTime);
            Assert.Equal(testElement.ExpectedModel.CompletedDateTime, result.CompletedDateTime);
            Assert.Equal(testElement.ExpectedModel.CompletePins, result.CompletePins);
            Assert.Equal(testElement.ExpectedModel.FailedPins, result.FailedPins);
            Assert.Equal(testElement.ExpectedModel.FailureReason, result.FailureReason);
            Assert.Equal(testElement.ExpectedModel.IncompletePins, result.IncompletePins);
            Assert.Equal(testElement.ExpectedModel.InvalidPins, result.InvalidPins);
            Assert.Equal(testElement.ExpectedModel.IsStopped, result.IsStopped);
            Assert.Equal(testElement.ExpectedModel.JobId, result.JobId);
            Assert.Equal(testElement.ExpectedModel.RequestedPinStates, result.RequestedPinStates);
            Assert.Equal(testElement.ExpectedModel.RequestedReferences, result.RequestedReferences);
            Assert.Equal(testElement.ExpectedModel.RunningReference, result.RunningReference);
            Assert.Equal(testElement.ExpectedModel.StartedDateTime, result.StartedDateTime);
            Assert.Equal(testElement.ExpectedModel.State, result.State);
            Assert.Equal(testElement.ExpectedModel.StopRequestedDateTime, result.StopRequestedDateTime);
            Assert.Equal(testElement.ExpectedModel.TotalPins, result.TotalPins);
            Assert.NotNull(result.Id);
        }

        [Fact]
        public void PinsCheckStoresTheRequestedPinStatesByName()
        {
            // Setup.
            var check = new PinsCheck([ChunkPinState.Incomplete, ChunkPinState.Unprocessed]);
            var modelMapSerializer = new ModelMapSerializer<PinsCheck>(dbContext.Engine);
            var document = new BsonDocument();
            using var documentWriter = new BsonDocumentWriter(document);

            // Action.
            using var dbExecutionContext = new DbExecutionContextHandler(dbContext); //run into a db execution context
            modelMapSerializer.Serialize(BsonSerializationContext.CreateRoot(documentWriter), check);

            // Assert.
            //by name: the members of an enum are in alphabetical order, a new one would shift the numbers stored
            Assert.Equal(new BsonArray { "Incomplete", "Unprocessed" }, document["RequestedPinStates"]);
        }

        [Theory, MemberData(nameof(PostageBatchCacheDeserializationTests))]
        public void PostageBatchCacheDeserialization(DeserializationTestElement<PostageBatchCache> testElement)
        {
            ArgumentNullException.ThrowIfNull(testElement);

            // Setup.
            using var documentReader = new JsonReader(testElement.SourceDocument);
            var modelMapSerializer = new ModelMapSerializer<PostageBatchCache>(dbContext.Engine);
            var deserializationContext = BsonDeserializationContext.CreateRoot(documentReader);
            testElement.SetupAction(mongoDatabaseMock, dbContext);

            // Action.
            using var dbExecutionContext = new DbExecutionContextHandler(dbContext); //run into a db execution context
            var result = modelMapSerializer.Deserialize(deserializationContext);

            // Assert.
            Assert.Equal(testElement.ExpectedModel.Id, result.Id);
            Assert.Equal(testElement.ExpectedModel.CreationDateTime, result.CreationDateTime);
            Assert.Equal(testElement.ExpectedModel.BatchId, result.BatchId);
            Assert.True(result.Buckets.Count() == PostageBuckets.BucketsSize);
            Assert.Equal(testElement.ExpectedModel.Depth, result.Depth);
            Assert.Equal(testElement.ExpectedModel.IsImmutable, result.IsImmutable);
            Assert.Equal(testElement.ExpectedModel.OwnerNodeId, result.OwnerNodeId);
            Assert.NotNull(result.Id);
        }
        
        [Theory, MemberData(nameof(PostageStampDeserializationTests))]
        public void PostageStampDeserialization(DeserializationTestElement<PostageStamp> testElement)
        {
            ArgumentNullException.ThrowIfNull(testElement);

            // Setup.
            using var documentReader = new JsonReader(testElement.SourceDocument);
            var modelMapSerializer = new ModelMapSerializer<PostageStamp>(dbContext.Engine);
            var deserializationContext = BsonDeserializationContext.CreateRoot(documentReader);
            testElement.SetupAction(mongoDatabaseMock, dbContext);

            // Action.
            using var dbExecutionContext = new DbExecutionContextHandler(dbContext); //run into a db execution context
            var result = modelMapSerializer.Deserialize(deserializationContext);

            // Assert.
            Assert.Equal(testElement.ExpectedModel.Id, result.Id);
            Assert.Equal(testElement.ExpectedModel.CreationDateTime, result.CreationDateTime);
            Assert.Equal(testElement.ExpectedModel.BatchId, result.BatchId);
            Assert.Equal(testElement.ExpectedModel.ChunkHash, result.ChunkHash);
            Assert.Equal(testElement.ExpectedModel.BucketId, result.BucketId);
            Assert.Equal(testElement.ExpectedModel.BucketCounter, result.BucketCounter);
            Assert.NotNull(result.Id);
        }
        
        [Theory, MemberData(nameof(PushingChunkRefDeserializationTests))]
        public void PushingChunkRefDeserialization(DeserializationTestElement<PushingChunkRef> testElement)
        {
            ArgumentNullException.ThrowIfNull(testElement);

            // Setup.
            using var documentReader = new JsonReader(testElement.SourceDocument);
            var modelMapSerializer = new ModelMapSerializer<PushingChunkRef>(dbContext.Engine);
            var deserializationContext = BsonDeserializationContext.CreateRoot(documentReader);
            testElement.SetupAction(mongoDatabaseMock, dbContext);

            // Action.
            using var dbExecutionContext = new DbExecutionContextHandler(dbContext); //run into a db execution context
            var result = modelMapSerializer.Deserialize(deserializationContext);

            // Assert.
            Assert.Equal(testElement.ExpectedModel.Id, result.Id);
            Assert.Equal(testElement.ExpectedModel.CreationDateTime, result.CreationDateTime);
            Assert.Equal(testElement.ExpectedModel.BatchId, result.BatchId);
            Assert.Equal(testElement.ExpectedModel.FailedAttempts, result.FailedAttempts);
            Assert.Equal(testElement.ExpectedModel.HandledDateTime, result.HandledDateTime);
            Assert.Equal(testElement.ExpectedModel.Hash, result.Hash);
            Assert.Equal(testElement.ExpectedModel.PushedDateTime, result.PushedDateTime);
            Assert.NotNull(result.Id);
        }
    }
}
