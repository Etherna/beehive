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

using Etherna.Beehive.JsonConverters;
using Etherna.SwarmSdk.JsonConverters;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Etherna.Beehive.Configs
{
    internal static class CommonConsts
    {
        // Consts.
        public const string ChunksMigrationAdminPath = "/admin/chunks-migration";
        public const string DatabaseAdminPath = "/admin/db";
        public const string HangfireAdminPath = "/admin/hangfire";
        public const string NodesAdminPath = "/admin/nodes";
        public const string PinsAdminPath = "/admin/pins";
        public const string ScalarPath = "/scalar";

        /// <summary>
        /// The version of the Swarm api the Swarm surface implements, answered as <c>apiVersion</c> by <c>/health</c>
        /// and <c>/readiness</c>: the version of bee's <c>openapi/Swarm.yaml</c> at the bee release the SwarmSdk
        /// client is generated from, bee 2.8.3. A plain semver as bee's, with no prefix: a client compares its major
        /// with the one it supports
        /// </summary>
        public const string SwarmApiVersion = "8.2.1";
        
        // Fields.
        public static readonly JsonSerializerOptions BeehiveV04JsonSerializerOptions = new()
        {
            Converters =
            {
                new BzzValueJsonConverter(NumericFormat.AsString),
                new EncryptionKey256JsonConverter(),
                new EthAddressJsonConverter(),
                new JsonStringEnumConverter(),
                new PostageBatchIdJsonConverter(),
                new SwarmHashJsonConverter(),
                new SwarmReferenceJsonConverter(),
                new TimeSpanAsSecondsJsonConverter(),
                new XDaiValueJsonConverter(NumericFormat.AsString)
            },
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver()
        };

        /// <summary>
        /// The version of beehive, answered as <c>version</c> by <c>/health</c> and <c>/readiness</c>: the semver of
        /// the release in three parts, after the <c>beehive-</c> prefix that tells a beehive from a bee node
        /// </summary>
        public static readonly string BeehiveVersion =
            $"beehive-{typeof(CommonConsts).Assembly.GetName().Version!.ToString(3)}";

        public static readonly JsonSerializerOptions SwarmJsonSerializerOptions = new()
        {
            Converters =
            {
                new BzzValueJsonConverter(NumericFormat.AsString),
                new DateTimeOffsetAsUnixSecondsJsonConverter(),
                new EncryptionKey256JsonConverter(),
                new EthAddressJsonConverter(),
                new EthTxHashJsonConverter(),
                new JsonStringEnumConverter(),
                new PostageBatchIdJsonConverter(),
                new PostageStampJsonConverter(),
                new SwarmAddressJsonConverter(),
                new SwarmFeedTopicJsonConverter(),
                new SwarmHashJsonConverter(),
                new SwarmOverlayAddressJsonConverter(),
                new SwarmReferenceJsonConverter(),
                new SwarmSocIdentifierJsonConverter(),
                new SwarmSocSignatureJsonConverter(),
                new SwarmUriJsonConverter(),
                new TagIdJsonConverter(),
                new TimeSpanAsSecondsJsonConverter(),
                new XDaiValueJsonConverter(NumericFormat.AsString)
            },
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver()
        };
        
        // Constructors.
        static CommonConsts()
        {
            //read-only before any use: Results.Json gives a resolver to options that aren't, writing on the shared
            //instance, and a request serializing with it at that moment makes the write throw
            BeehiveV04JsonSerializerOptions.MakeReadOnly();
            SwarmJsonSerializerOptions.MakeReadOnly();
        }
    }
}
