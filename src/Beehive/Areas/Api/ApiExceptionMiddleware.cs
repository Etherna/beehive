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
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading.Tasks;

namespace Etherna.Beehive.Areas.Api
{
    /// <summary>
    /// Answers every exception escaping an api endpoint as <see cref="ExceptionHandler"/> maps it, in the body shape of
    /// the api its route group is marked with: the handlers let their exceptions out, and a result executes after its
    /// handler returned, where a lazily read content fails at the first read of its body, whatever range was asked.
    /// Until the first byte is written the response hasn't started and is replaced by the mapped one; after, the client
    /// already has a body cut short: the failure is logged and the connection aborted. Outside the api the exception
    /// passes through
    /// </summary>
    public sealed class ApiExceptionMiddleware(RequestDelegate next)
    {
        // Fields.
        /// <summary>
        /// The headers describing the body of the replaced response. The other ones stay on the answer, as bee leaves
        /// them: the feed update a missing path was searched in, and above all the no cache of a feed, without which
        /// a cache could keep the not found of a path the next update has
        /// </summary>
        private static readonly string[] BodyHeaderNames =
        [
            HeaderNames.AcceptRanges,
            HeaderNames.ContentDisposition,
            HeaderNames.ContentLength,
            HeaderNames.ContentRange,
            HeaderNames.ContentType,
            HeaderNames.ETag,
            HeaderNames.LastModified
        ];

        // Methods.
        [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Every exception of the api has an answer in its mapping")]
        public async Task InvokeAsync(HttpContext context)
        {
            ArgumentNullException.ThrowIfNull(context);

            // The api version of the endpoint, by the marker of its route group: null outside the api.
            var metadata = context.GetEndpoint()?.Metadata;
            ApiVersion? apiVersion = metadata switch
            {
                null => null,
                _ when metadata.GetMetadata<BeehiveApiMarker>() is not null => ApiVersion.BeehiveV04,
                _ when metadata.GetMetadata<SwarmApiMarker>() is not null ||
                       metadata.GetMetadata<SwarmV1ApiMarker>() is not null => ApiVersion.Swarm,
                _ => null
            };

            try
            {
                await next(context);
            }
            catch (Exception e) when (apiVersion.HasValue)
            {
                // The client went away, and what the endpoint was waiting for was cancelled, or its body broke off:
                // nobody reads an answer. Any other failure of an abandoned request is mapped as usual.
                if (context.RequestAborted.IsCancellationRequested && e is OperationCanceledException or IOException)
                {
                    ExceptionHandler.LogAbandoned(e, context.Request.Path);
                    if (!context.Response.HasStarted)
                        context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
                    return;
                }

                var result = ExceptionHandler.GetResult(apiVersion.Value, e);
                if (context.Response.HasStarted)
                {
                    ExceptionHandler.LogAborted(e, context.Request.Path, result);
                    context.Abort();
                    return;
                }

                ExceptionHandler.LogAnswered(e, result);
                foreach (var headerName in BodyHeaderNames)
                    context.Response.Headers.Remove(headerName);
                await result.ExecuteAsync(context);
            }
        }
    }
}
