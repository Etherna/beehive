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
using Etherna.SwarmSdk.Exceptions;
using Etherna.SwarmSdk.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Etherna.Beehive.Areas.Api
{
    [Collection("Static Serilog logger")] //both classes swap Log.Logger: run them one at a time
    public class ApiExceptionMiddlewareTest
    {
        // Test data.
        public static TheoryData<object, string> ApiBodyShapeTests => new()
        {
            //the message as a json string, the body of the etherna services
            { new BeehiveApiMarker(), "\"Not found\"" },

            //bee's status
            { new SwarmApiMarker(), """{"code":404,"message":"Not found"}""" },
            { new SwarmV1ApiMarker(), """{"code":404,"message":"Not found"}""" }
        };

        // Tests.

        [Fact]
        public async Task AbortsTheConnectionWhenTheResponseHasStarted()
        {
            // Setup.
            //the body was being written when a chunk failed: the client already has part of a 200
            var context = NewContext(new SwarmApiMarker());
            context.Features.Set<IHttpResponseFeature>(new StartedResponseFeature());
            var lifetime = new RecordingLifetimeFeature();
            context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
            var exception = NewChunksNotFoundException();
            var middleware = new ApiExceptionMiddleware(_ => throw exception);
            var sink = new ListSink();
            var originalLogger = Log.Logger;
            Log.Logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
            try
            {
                // Action.
                await middleware.InvokeAsync(context);

                // Assert.
                Assert.True(lifetime.Aborted);
                var logEvent = Assert.Single(sink.Events);
                Assert.Equal(LogEventLevel.Warning, logEvent.Level); //a 404 answers at debug; a body cut short is a warning
                Assert.Same(exception, logEvent.Exception);
                Assert.Equal(StatusCodes.Status404NotFound, Assert.IsType<ScalarValue>(logEvent.Properties["StatusCode"]).Value);
                Assert.Contains("/bytes/abc", logEvent.RenderMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            }
            finally
            {
                Log.Logger = originalLogger;
            }
        }

        [Fact]
        public async Task AnswersACancellationOfARequestItsClientWaitsFor()
        {
            // Setup.
            //a call to a node that was cancelled, with the client still there: a node failure, not a client gone
            var context = NewContext(new SwarmApiMarker());
            var middleware = new ApiExceptionMiddleware(_ => throw new TaskCanceledException());

            // Action.
            await middleware.InvokeAsync(context);

            // Assert.
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
            Assert.NotEmpty(ReadBody(context));
        }

        [Fact]
        public async Task AnswersAFailureOfARequestItsClientAbandoned()
        {
            // Setup.
            //the client went away while the endpoint searched a chunk nobody has: the failure isn't the client's leaving
            var context = NewContext(new SwarmApiMarker());
            context.Features.Set<IHttpRequestLifetimeFeature>(
                new RecordingLifetimeFeature { RequestAborted = new CancellationToken(canceled: true) });
            var exception = new KeyNotFoundException();
            var middleware = new ApiExceptionMiddleware(_ => throw exception);
            var sink = new ListSink();
            var originalLogger = Log.Logger;
            Log.Logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
            try
            {
                // Action.
                await middleware.InvokeAsync(context);

                // Assert.
                //escaping the middleware, it would be an error of the host
                Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
                var logEvent = Assert.Single(sink.Events);
                Assert.Equal(LogEventLevel.Debug, logEvent.Level);
                Assert.Same(exception, logEvent.Exception);
            }
            finally
            {
                Log.Logger = originalLogger;
            }
        }

        [Theory, MemberData(nameof(ApiBodyShapeTests))]
        public async Task AnswersEachApiInItsOwnBodyShape(object apiMarker, string expectedBody)
        {
            // Setup.
            var context = NewContext(apiMarker);
            var middleware = new ApiExceptionMiddleware(_ => throw new KeyNotFoundException());

            // Action.
            await middleware.InvokeAsync(context);

            // Assert.
            Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
            Assert.Equal(expectedBody, Encoding.UTF8.GetString(ReadBody(context)));
        }

        [Fact]
        public async Task AnswersTheMappedResultWhenTheResponseHasNotStarted()
        {
            // Setup.
            //the content of a feed: the handler set the headers of the feed, then the result its status and the headers of
            //the content, and it failed before writing: a chunk missing at the first read of the body
            var context = NewContext(new SwarmApiMarker());
            var exception = NewChunksNotFoundException();
            var middleware = new ApiExceptionMiddleware(ctx =>
            {
                ctx.Response.Headers[SwarmHttpConsts.SwarmFeedIndexHeader] = "0000000000000000";
                ctx.Response.Headers.CacheControl = "no-store";
                ctx.Response.StatusCode = StatusCodes.Status206PartialContent;
                ctx.Response.ContentLength = 10;
                ctx.Response.Headers.AcceptRanges = "bytes";
                ctx.Response.Headers.ContentDisposition = "inline; filename=index.html";
                ctx.Response.Headers.ContentRange = "bytes 0-9/100";
                ctx.Response.Headers.ETag = "\"abc\"";
                ctx.Response.Headers.LastModified = "Sat, 19 Dec 2026 10:00:00 GMT";
                throw exception;
            });
            var sink = new ListSink();
            var originalLogger = Log.Logger;
            Log.Logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
            try
            {
                // Action.
                await middleware.InvokeAsync(context);

                // Assert.
                Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
                //of the replaced response stay the headers of the feed, and none of its content
                Assert.Equal(
                    [HeaderNames.CacheControl, HeaderNames.ContentType, SwarmHttpConsts.SwarmFeedIndexHeader],
                    context.Response.Headers.Keys.Order(StringComparer.OrdinalIgnoreCase));
                Assert.StartsWith("application/json", context.Response.ContentType, StringComparison.Ordinal);
                var body = JsonElement.Parse(ReadBody(context));
                Assert.Equal(404, body.GetProperty("code").GetInt32());
                Assert.Equal(exception.Message, body.GetProperty("message").GetString());
                var logEvent = Assert.Single(sink.Events);
                Assert.Equal(LogEventLevel.Debug, logEvent.Level); //as a 404 answered by the handler
                Assert.Same(exception, logEvent.Exception);
            }
            finally
            {
                Log.Logger = originalLogger;
            }
        }

        [Theory]
        [InlineData(typeof(IOException))] //a body broken off, as a connection reset
        [InlineData(typeof(OperationCanceledException))]
        [InlineData(typeof(TaskCanceledException))]
        public async Task EndsARequestItsClientAbandonedWithNoAnswer(Type exceptionType)
        {
            // Setup.
            //the client went away, and the read the endpoint was waiting for ended with it
            var context = NewContext(new SwarmApiMarker());
            context.Features.Set<IHttpRequestLifetimeFeature>(
                new RecordingLifetimeFeature { RequestAborted = new CancellationToken(canceled: true) });
            var exception = (Exception)Activator.CreateInstance(exceptionType)!;
            var middleware = new ApiExceptionMiddleware(_ => throw exception);
            var sink = new ListSink();
            var originalLogger = Log.Logger;
            Log.Logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
            try
            {
                // Action.
                await middleware.InvokeAsync(context);

                // Assert.
                Assert.Equal(StatusCodes.Status499ClientClosedRequest, context.Response.StatusCode); //for the metrics
                Assert.Empty(ReadBody(context));
                var logEvent = Assert.Single(sink.Events);
                Assert.Equal(LogEventLevel.Debug, logEvent.Level);
                Assert.Same(exception, logEvent.Exception);
            }
            finally
            {
                Log.Logger = originalLogger;
            }
        }

        [Fact]
        public async Task PassesTheExceptionThroughOutsideTheApi()
        {
            // Setup.
            //an endpoint without an api marker, as the pages
            var context = NewContext(null);
            var exception = new InvalidOperationException();
            var middleware = new ApiExceptionMiddleware(_ => throw exception);

            // Action & assert.
            Assert.Same(exception, await Assert.ThrowsAsync<InvalidOperationException>(() => middleware.InvokeAsync(context)));
            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
            Assert.Empty(ReadBody(context));
        }

        // Helpers.
        private static DefaultHttpContext NewContext(object? apiMarker)
        {
            var context = new DefaultHttpContext
            {
                RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider()
            };
            context.Request.Path = "/bytes/abc";
            context.Response.Body = new MemoryStream();
            object[] metadata = apiMarker is null ? [] : [apiMarker];
            context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(metadata), "test"));
            return context;
        }

        /// <summary>
        /// The sdk's not found of a read: a child of the root chunk could not be fetched
        /// </summary>
        private static SwarmChunkChildrenNotFoundException NewChunksNotFoundException() =>
            new(
                new SwarmReference(SwarmHash.Zero, null),
                new SwarmChunksNotFoundException([new SwarmShardReference(
                    new SwarmReference("2222222222222222222222222222222222222222222222222222222222222222", null),
                    false)]));

        private static byte[] ReadBody(HttpContext context) => ((MemoryStream)context.Response.Body).ToArray();

        private sealed class ListSink : ILogEventSink
        {
            //the tests of the other classes write on the static logger too, in parallel: keep the events of the test
            //that created the sink, the flow its value is set in
            private readonly AsyncLocal<bool> isTestFlow = new() { Value = true };

            public List<LogEvent> Events { get; } = [];

            public void Emit(LogEvent logEvent)
            {
                if (isTestFlow.Value)
                    Events.Add(logEvent);
            }
        }

        private sealed class RecordingLifetimeFeature : IHttpRequestLifetimeFeature
        {
            public bool Aborted { get; private set; }
            public CancellationToken RequestAborted { get; set; }

            public void Abort() => Aborted = true;
        }

        /// <summary>
        /// A response whose first bytes went out already
        /// </summary>
        private sealed class StartedResponseFeature : HttpResponseFeature
        {
            public override bool HasStarted => true;
        }
    }
}
