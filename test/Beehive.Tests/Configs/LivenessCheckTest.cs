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

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Xunit;

namespace Etherna.Beehive.Configs
{
    public class LivenessCheckTest
    {
        // Tests.

        [Theory]
        [InlineData("localhost", HttpStatusCode.OK)]
        [InlineData("localhost:1633", HttpStatusCode.OK)] //as the check of the container asks it
        [InlineData("beehive:1633", HttpStatusCode.NotFound)]
        public async Task AnswersOnlyTheLocalhostHostWithTheProductionConfiguration(
            string host,
            HttpStatusCode expectedStatus)
        {
            // Setup.
            //the settings of the host, copied beside the test, filter the hosts before the mapping of Program
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                ContentRootPath = AppContext.BaseDirectory,
                EnvironmentName = Environments.Production
            });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddHealthChecks();
            await using var app = builder.Build();
            app.MapHealthChecks("/livez").RequireHost("localhost");
            await app.StartAsync(TestContext.Current.CancellationToken);
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/livez", UriKind.Relative));
            request.Headers.Host = host;

            // Action.
            using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

            // Assert.
            Assert.Equal(expectedStatus, response.StatusCode);

            await app.StopAsync(TestContext.Current.CancellationToken);
        }
    }
}
