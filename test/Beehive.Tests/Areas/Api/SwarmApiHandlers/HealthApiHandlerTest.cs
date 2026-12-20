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

using Etherna.Beehive.Helpers;
using Microsoft.AspNetCore.Http;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace Etherna.Beehive.Areas.Api.SwarmApiHandlers
{
    public class HealthApiHandlerTest
    {
        // Tests.
        [Fact]
        public async Task AnswersOkWithTheVersions()
        {
            // Setup.
            var environment = new HandlerTestEnvironment();
            var handler = new HealthApiHandler();

            // Action.
            await environment.ExecuteSwarmApiAsync(handler.GetHealthStatus);

            // Assert.
            Assert.Equal(StatusCodes.Status200OK, environment.HttpContext.Response.StatusCode);
            var body = JsonElement.Parse(environment.GetResponseBody());
            Assert.Equal(["status", "version", "apiVersion"], body.EnumerateObject().Select(p => p.Name));
            Assert.Equal("ok", body.GetProperty("status").GetString());

            //the version names beehive before a semver of three parts, the api version is a plain semver as bee's
            Assert.Matches(@"^beehive-\d+\.\d+\.\d+$", body.GetProperty("version").GetString());
            Assert.Matches(@"^\d+\.\d+\.\d+$", body.GetProperty("apiVersion").GetString());
        }
    }
}
