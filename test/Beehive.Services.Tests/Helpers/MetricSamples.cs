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

using Prometheus;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Etherna.Beehive.Services.Helpers
{
    /// <summary>
    /// The samples of beehive's metrics as a Prometheus scrape reads them, by series: the name of the metric with its
    /// labels, as the exposition writes them (<c>beehive_node_alive{node="nodeA"}</c>)
    /// </summary>
    internal static class MetricSamples
    {
        // Methods.
        /// <summary>
        /// The value of a series of the default registry, the one the counters are recorded on: zero when it has no
        /// sample, as a counter never incremented
        /// </summary>
        public static async Task<double> ReadAsync(string series) =>
            (await ScrapeAsync(Prometheus.Metrics.DefaultRegistry)).GetValueOrDefault(series);

        public static async Task<Dictionary<string, double>> ScrapeAsync(CollectorRegistry registry)
        {
            using var stream = new MemoryStream();
            await registry.CollectAndExportAsTextAsync(stream);

            return Encoding.UTF8.GetString(stream.ToArray())
                .Split('\n')
                .Where(line => line.StartsWith("beehive_", StringComparison.Ordinal))
                .ToDictionary(
                    line => line[..line.LastIndexOf(' ', StringComparison.Ordinal)],
                    line => double.Parse(line[(line.LastIndexOf(' ', StringComparison.Ordinal) + 1)..], CultureInfo.InvariantCulture));
        }
    }
}
