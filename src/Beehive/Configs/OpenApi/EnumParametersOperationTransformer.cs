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

using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Etherna.Beehive.Configs.OpenApi
{
    /// <summary>
    /// Describes an enum header/query parameter with the component of its type.
    ///
    /// The built-in generator (Microsoft.AspNetCore.OpenApi) writes the enum of a parameter inline, with the names of
    /// the C# members, since these are the only ones the framework binds. Beehive binds any casing (see
    /// <see cref="CaseInsensitiveEnumBindingMiddleware"/>) and documents the names of <see cref="EnumApiConventions"/>,
    /// the ones of bee. A code generator as NSwag also writes a type for each inline enum, so the same enum would come
    /// with a different type on each operation taking it.
    /// </summary>
    public sealed class EnumParametersOperationTransformer : IOpenApiOperationTransformer
    {
        public async Task TransformAsync(
            OpenApiOperation operation,
            OpenApiOperationTransformerContext context,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(operation);
            ArgumentNullException.ThrowIfNull(context);

            foreach (var parameter in (operation.Parameters ?? []).OfType<OpenApiParameter>())
            {
                var parameterType = context.Description.ParameterDescriptions
                    .FirstOrDefault(p => p.Name == parameter.Name)?.Type;
                if (parameterType is null)
                    continue;

                var enumType = Nullable.GetUnderlyingType(parameterType) ?? parameterType;
                if (!enumType.IsEnum)
                    continue;

                context.Document!.AddComponent(
                    enumType.Name,
                    await context.GetOrCreateSchemaAsync(enumType, null, cancellationToken));
                parameter.Schema = new OpenApiSchemaReference(enumType.Name, context.Document)
                {
                    Default = parameter.Schema?.Default is { } defaultValue ?
                        EnumApiConventions.NamingPolicy.ConvertName(defaultValue.GetValue<string>()) :
                        null
                };
            }
        }
    }
}
