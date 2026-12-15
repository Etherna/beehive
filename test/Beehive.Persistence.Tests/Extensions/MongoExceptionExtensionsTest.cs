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

using Etherna.MongoDB.Bson;
using Etherna.MongoDB.Driver;
using Etherna.MongoDB.Driver.Core.Clusters;
using Etherna.MongoDB.Driver.Core.Connections;
using Etherna.MongoDB.Driver.Core.Servers;
using System;
using System.Collections.Generic;
using System.Net;
using System.Reflection;
using Xunit;

namespace Etherna.Beehive.Persistence.Extensions
{
    public class MongoExceptionExtensionsTest
    {
        // Consts.
        private static readonly ConnectionId ConnectionId =
            new(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017)));

        // Data.
        public static IEnumerable<object[]> DuplicateKeyFailureTests
        {
            get
            {
                //an insert refused by a unique index: a write error
                yield return [NewWriteException(ServerErrorCategory.DuplicateKey, 11000), true];
                yield return [NewWriteException(ServerErrorCategory.Uncategorized, 2), false];

                //the save of a changed model refused by a unique index: a find and modify command error
                yield return [NewCommandException(11000, "DuplicateKey"), true];
                yield return [NewCommandException(112, "WriteConflict"), false];

                //either one wrapped by another exception
                yield return [new InvalidOperationException("wrapper", NewCommandException(11000, "DuplicateKey")), true];
                yield return [new InvalidOperationException("no driver exception"), false];
            }
        }

        // Tests.
        [Theory, MemberData(nameof(DuplicateKeyFailureTests))]
        public void IsDuplicateKeyFailure(Exception exception, bool expected)
        {
            // Action.
            var result = exception.IsDuplicateKeyFailure();

            // Assert.
            Assert.Equal(expected, result);
        }

        // Helpers.
        private static MongoCommandException NewCommandException(int code, string codeName) =>
            new(
                ConnectionId,
                $"Command findAndModify failed: {codeName}",
                new BsonDocument("findAndModify", "chunkPins"),
                new BsonDocument
                {
                    { "ok", 0 },
                    { "code", code },
                    { "codeName", codeName }
                });

        private static MongoWriteException NewWriteException(ServerErrorCategory category, int code)
        {
            // The driver keeps the constructor of the write error internal.
            var writeError = (WriteError)Activator.CreateInstance(
                typeof(WriteError),
                BindingFlags.Instance | BindingFlags.NonPublic,
                null,
                [category, code, "write refused", null],
                null)!;
            return new MongoWriteException(ConnectionId, writeError, null, null);
        }
    }
}
