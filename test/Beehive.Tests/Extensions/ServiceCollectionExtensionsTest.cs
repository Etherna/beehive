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

using Etherna.Beehive.Services.Domain;
using Etherna.Beehive.Services.Utilities;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Xunit;

namespace Etherna.Beehive.Extensions
{
    public class ServiceCollectionExtensionsTest
    {
        // Tests.
        [Fact]
        public async Task PagesWorkAcrossInstancesWithTheirOwnKeys()
        {
            // Setup.
            await using var instance1 = await StartInstanceAsync();
            await using var instance2 = await StartInstanceAsync();
            using var handler = new HttpClientHandler //its cookies are of the host, on any port
            {
                AllowAutoRedirect = false,
                CheckCertificateRevocationList = true
            };
            using var browser = new HttpClient(handler);
            using var form = new FormUrlEncodedContent([new("newConnectionString", "notAnUrl")]);

            // Action.
            var page = await browser.GetStringAsync(
                NodesPageUrl(instance1), TestContext.Current.CancellationToken);
            using var postResponse = await browser.PostAsync(
                NodesPageUrl(instance2, "?handler=Add"), form, TestContext.Current.CancellationToken);
            var pageAfterRedirect = await browser.GetStringAsync(
                NodesPageUrl(instance1), TestContext.Current.CancellationToken);

            // Assert.
            Assert.Contains("handler=Add", page, StringComparison.Ordinal);
            Assert.DoesNotContain("__RequestVerificationToken", page, StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.Redirect, postResponse.StatusCode);
            Assert.Contains("The node was not registered", pageAfterRedirect, StringComparison.Ordinal);
        }

        // Helpers.
        private static Uri NodesPageUrl(WebApplication instance, string query = "") =>
            new(instance.Urls.Single() + "/admin/nodes" + query);

        private static async Task<WebApplication> StartInstanceAsync()
        {
            //the name of the host, whose assembly holds the pages
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ApplicationName = "Beehive" });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton(new Mock<IBeeNodeLiveManager>().Object);
            builder.Services.AddSingleton(new Mock<IBeeNodeService>().Object);
            builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
            builder.Services.AddBeehivePages();

            var app = builder.Build();
            app.UseRouting();
            app.MapRazorPages();
            await app.StartAsync(TestContext.Current.CancellationToken);

            return app;
        }
    }
}
