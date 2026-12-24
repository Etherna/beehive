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
using System.Collections.Generic;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;

namespace Etherna.Beehive.Services.Helpers
{
    /// <summary>
    /// Applies an update definition of the driver to in-memory models, so the update a flow asks to a mocked
    /// repository changes the test data as the db would: the set and the increment of a member selected by a lambda,
    /// and the increment of an element of an array member selected by its path (<c>Buckets.5</c>), alone or
    /// combined. The driver keeps the operator, the member and the value of a definition in private fields, read
    /// here by reflection: a definition built in any other way is refused
    /// </summary>
    internal static class InMemoryUpdate
    {
        // Methods.
        public static void Apply<TModel>(UpdateDefinition<TModel> update, IEnumerable<TModel> models)
            where TModel : class
        {
            ArgumentNullException.ThrowIfNull(update);
            ArgumentNullException.ThrowIfNull(models);

            // A combined definition holds the ones it combines.
            if (ReadField(update, "_updates") is IEnumerable<UpdateDefinition<TModel>> combinedUpdates)
            {
                foreach (var combinedUpdate in combinedUpdates)
                    Apply(combinedUpdate, models);
                return;
            }

            var field = ReadField(update, "_field") ??
                throw new NotSupportedException($"Update definition {update.GetType().Name} is not supported");
            var value = ReadField(update, "_value");

            // An element of an array member, selected by its path. An increment its type can't hold is refused.
            if (ReadField(field, "_fieldName") is string fieldName)
            {
                if (ReadField(update, "_operatorName") is not "$inc" ||
                    fieldName.Split('.') is not [var arrayName, var indexText] ||
                    typeof(TModel).GetProperty(arrayName) is not { } arrayMember)
                    throw new NotSupportedException($"Update of {fieldName} is not supported");

                var index = int.Parse(indexText, CultureInfo.InvariantCulture);
                foreach (var model in models)
                {
                    var array = (Array)arrayMember.GetValue(model)!;
                    array.SetValue(
                        Convert.ChangeType(
                            Convert.ToInt64(array.GetValue(index), CultureInfo.InvariantCulture) +
                            Convert.ToInt64(value, CultureInfo.InvariantCulture),
                            array.GetType().GetElementType()!,
                            CultureInfo.InvariantCulture),
                        index);
                }
                return;
            }

            var member = field.GetType().GetProperty("Expression")?.GetValue(field) is LambdaExpression { Body: MemberExpression { Member: PropertyInfo property } }
                ? property
                : throw new NotSupportedException("Only the update of a member selected by a lambda is supported");

            foreach (var model in models)
                member.SetValue(model, ReadField(update, "_operatorName") switch
                {
                    "$inc" => Convert.ChangeType(
                        Convert.ToInt64(member.GetValue(model), CultureInfo.InvariantCulture) +
                        Convert.ToInt64(value, CultureInfo.InvariantCulture),
                        member.PropertyType,
                        CultureInfo.InvariantCulture),
                    "$set" => value,
                    var operatorName => throw new NotSupportedException($"Update operator {operatorName} is not supported")
                });
        }

        // Helpers.
        private static object? ReadField(object instance, string name) =>
            instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(instance);
    }
}
