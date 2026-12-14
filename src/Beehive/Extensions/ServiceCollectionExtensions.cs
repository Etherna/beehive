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

using Etherna.Beehive.Configs;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.TagHelpers;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.DependencyInjection;

namespace Etherna.Beehive.Extensions
{
    internal static class ServiceCollectionExtensions
    {
        /// <summary>
        /// Add the Razor Pages, working across the instances of beehive with no data protection key shared by them: a
        /// page served by an instance can post its form to another one, and show the outcome served by a third
        /// </summary>
        public static void AddBeehivePages(this IServiceCollection services)
        {
            services.AddRazorPages()
                .AddMvcOptions(options =>
                {
                    /* No antiforgery, as on the Hangfire dashboard: its tokens are encrypted with the keys of the
                     * instance that served the page, so the other ones refuse them, and beehive, which authenticates
                     * nobody, asks for none on its api either. The framework validates the tokens on every page with
                     * a filter of order 1000, and the last filter wins: this one follows it, on the pages of the
                     * Scrinium dashboard too. */
                    options.Filters.Add(new IgnoreAntiforgeryTokenAttribute { Order = 1001 });
                })
                //nor the tokens in the forms, which nothing would read
                .InitializeTagHelper<FormTagHelper>((form, _) => form.Antiforgery = false);

            // The outcome of an action is shown after its redirect, by TempData: its cookie carries a message of the page.
            services.AddSingleton<ITempDataProvider>(serviceProvider =>
                ActivatorUtilities.CreateInstance<CookieTempDataProvider>(serviceProvider, new PlainTextDataProtector()));
        }
    }
}
