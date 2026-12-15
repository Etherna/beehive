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
using System.Net;
using System.Reflection;

namespace Etherna.Beehive.Services.Helpers
{
    internal static class MongoExceptions
    {
        // Consts.
        private static readonly ConnectionId ConnectionId =
            new(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017)));

        // Methods.
        /// <summary>
        /// The driver's refusal of an insert by a unique index. Its write error is built by reflection: the driver
        /// keeps the constructor internal
        /// </summary>
        public static MongoWriteException DuplicateKeyOnInsert(string collectionName)
        {
            var writeError = (WriteError)Activator.CreateInstance(
                typeof(WriteError),
                BindingFlags.Instance | BindingFlags.NonPublic,
                null,
                [ServerErrorCategory.DuplicateKey, 11000, $"E11000 duplicate key error collection: {collectionName}", null],
                null)!;
            return new MongoWriteException(ConnectionId, writeError, null, null);
        }

        /// <summary>
        /// The driver's refusal of an update by a unique index, through the find and modify command that saves a
        /// changed model
        /// </summary>
        public static MongoCommandException DuplicateKeyOnUpdate(string collectionName) =>
            new(
                ConnectionId,
                $"Command findAndModify failed: E11000 duplicate key error collection: {collectionName}",
                new BsonDocument("findAndModify", collectionName),
                new BsonDocument
                {
                    { "ok", 0 },
                    { "code", 11000 },
                    { "codeName", "DuplicateKey" },
                    { "errmsg", $"E11000 duplicate key error collection: {collectionName}" }
                });
    }
}
