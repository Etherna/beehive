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
using System;
using System.Linq;

namespace Etherna.Beehive.Persistence.Extensions
{
    public static class MongoExceptionExtensions
    {
        // Consts.
        /// <summary>
        /// The codes of a duplicate key error of the server, the ones the driver files under
        /// <see cref="ServerErrorCategory.DuplicateKey"/>, whose enum of the codes is internal
        /// </summary>
        private static readonly int[] DuplicateKeyCodes = [11000, 11001, 12582];

        // Methods.
        /// <summary>
        /// Whether a write was refused by a unique index, the id of the collection or another one: the exception
        /// of the driver, or one carrying it among its inner exceptions. An insert is refused with a write error, an
        /// update through a find and modify command (the save of a changed model) with a command error
        /// </summary>
        public static bool IsDuplicateKeyFailure(this Exception exception) =>
            exception switch
            {
                MongoWriteException e => e.WriteError.Category == ServerErrorCategory.DuplicateKey,
                MongoBulkWriteException e => e.WriteErrors.Any(w => w.Category == ServerErrorCategory.DuplicateKey),
                MongoCommandException e => DuplicateKeyCodes.Contains(e.Code),
                { InnerException: not null } => exception.InnerException.IsDuplicateKeyFailure(),
                _ => false
            };
    }
}
