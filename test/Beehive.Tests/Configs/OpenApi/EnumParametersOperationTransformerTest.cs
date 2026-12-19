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
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Xunit;

namespace Etherna.Beehive.Configs.OpenApi
{
    public class EnumParametersOperationTransformerTest
    {
        // Consts.
        private const string DocumentName = "test";

        // Tests.
        [Fact]
        public async Task EnumParametersReferenceTheComponentOfTheirType()
        {
            // Setup.
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.ConfigureHttpJsonOptions(options =>
                options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(EnumApiConventions.NamingPolicy)));
            builder.Services.AddOpenApi(DocumentName, options =>
                options.AddOperationTransformer<EnumParametersOperationTransformer>());
            await using var app = builder.Build();
            app.MapGet("/content", (
                [FromHeader(Name = "Swarm-Redundancy-Level")] RedundancyLevel level = RedundancyLevel.Paranoid,
                [FromQuery(Name = "minLevel")] RedundancyLevel? minLevel = null) => $"{level} {minLevel}");
            await app.StartAsync(TestContext.Current.CancellationToken); //the api explorer sees the mapped endpoints only once the app has started

            // Action.
            var document = await app.Services
                .GetRequiredKeyedService<IOpenApiDocumentProvider>(DocumentName)
                .GetOpenApiDocumentAsync(TestContext.Current.CancellationToken);
            var json = JsonElement.Parse(await document.SerializeAsJsonAsync(
                OpenApiSpecVersion.OpenApi3_2,
                TestContext.Current.CancellationToken));

            // Assert.
            //both parameters name the same component, so that a client generator writes a single type
            var parameterSchemas = json.GetProperty("paths").GetProperty("/content").GetProperty("get")
                .GetProperty("parameters").EnumerateArray()
                .ToDictionary(p => p.GetProperty("name").GetString()!, p => p.GetProperty("schema"));
            Assert.All(
                parameterSchemas.Values,
                schema => Assert.Equal("#/components/schemas/RedundancyLevel", schema.GetProperty("$ref").GetString()));

            //the names are the documented ones, not the ones of the C# members, in the default value too
            Assert.Equal(
                ["none", "medium", "strong", "insane", "paranoid"],
                json.GetProperty("components").GetProperty("schemas").GetProperty("RedundancyLevel")
                    .GetProperty("enum").EnumerateArray().Select(v => v.GetString()));
            Assert.Equal("paranoid", parameterSchemas["Swarm-Redundancy-Level"].GetProperty("default").GetString());
            Assert.False(parameterSchemas["minLevel"].TryGetProperty("default", out _));
        }
    }
}
