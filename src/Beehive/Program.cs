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

using Elastic.Ingest.Elasticsearch;
using Elastic.Ingest.Elasticsearch.DataStreams;
using Elastic.Serilog.Sinks;
using Elastic.Transport;
using Etherna.Beehive.Areas.Api;
using Etherna.Beehive.Areas.Api.SwarmApiHandlers;
using Etherna.Beehive.Configs;
using Etherna.Beehive.Configs.DebugPages;
using Etherna.Beehive.Configs.OpenApi;
using Etherna.Beehive.Configs.Scrinium;
using Etherna.Beehive.Domain.Models;
using Etherna.Beehive.Exceptions;
using Etherna.Beehive.Extensions;
using Etherna.Beehive.Options;
using Etherna.Beehive.Persistence;
using Etherna.Beehive.Services;
using Etherna.Beehive.Services.Metrics;
using Etherna.Beehive.Services.Options;
using Etherna.Beehive.Services.Tasks;
using Etherna.Beehive.Services.Tasks.Background;
using Etherna.Beehive.Services.Tasks.Cron;
using Etherna.Beehive.Services.Utilities;
using Etherna.DomainEvents;
using Etherna.Scrinium.AspNetCore.UI;
using Etherna.Scrinium.Core.ExecContext.AsyncLocal;
using Etherna.Scrinium.Core.Options;
using Etherna.Scrinium.Extensions;
using Etherna.SwarmSdk.Services;
using Hangfire;
using Hangfire.Mongo;
using Hangfire.Mongo.Migration.Strategies;
using Hangfire.Mongo.Migration.Strategies.Backup;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Prometheus;
using Scalar.AspNetCore;
using Serilog;
using Serilog.Debugging;
using System;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using DashboardOptions = Etherna.Scrinium.AspNetCore.UI.DashboardOptions;
using DomainEventsAsyncLocalContext = Etherna.ExecContext.AsyncLocal.AsyncLocalContext;

namespace Etherna.Beehive
{
    public static class Program
    {
        public static void Main(string[] args)
        {
            // Configure logging first.
            ConfigureLogging();

            // Then create the host, so that if the host fails we can log errors.
            try
            {
                Log.Information("Starting web host");

                var builder = WebApplication.CreateBuilder(args);

                // Configs.
                builder.Host.UseSerilog();
                builder.Host.UseDefaultServiceProvider(options =>
                {
                    // The db context is scoped: a singleton capturing it would silently pin its identity map
                    // for the process lifetime, so validate scopes in every environment.
                    options.ValidateScopes = true;
                });
                builder.WebHost.ConfigureKestrel(serverOptions =>
                {
                    serverOptions.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(10);
                    serverOptions.Limits.MaxRequestBodySize = null;
                });

                ConfigureServices(builder);

                var app = builder.Build();
                ConfigureApplication(app);

                // First operations.
                SeedDbContext(app);
                app.StartBeeNodeLiveManager();

                // Run application.
                app.Run();
            }
            catch (Exception ex)
            {
                Log.Fatal(ex, "Host terminated unexpectedly");
                throw;
            }
            finally
            {
                Log.CloseAndFlush();
            }
        }

        // Helpers.
        private static void ConfigureLogging()
        {
            var environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? throw new ServiceConfigurationException();
            var configuration = new ConfigurationBuilder()
                .AddJsonFile("appsettings.json", optional: false, reloadOnChange: true)
                .AddJsonFile($"appsettings.{environment}.json", optional: true)
                .AddEnvironmentVariables()
                .Build();

            var elasticNodes = (configuration.GetSection("Elastic:Urls").Get<string[]>() ?? throw new ServiceConfigurationException())
                .Select(u => new Uri(u))
                .ToArray();
            var elasticUsername = configuration["Elastic:Username"];
            var elasticPassword = configuration["Elastic:Password"];
            var assemblyName = Assembly.GetExecutingAssembly().GetName().Name!.ToLower(CultureInfo.InvariantCulture).Replace(".", "-", StringComparison.InvariantCulture);
            var envName = environment.ToLower(CultureInfo.InvariantCulture).Replace(".", "-", StringComparison.InvariantCulture);

            // The Elasticsearch sink reports its own failures (export exceptions, documents the cluster rejects)
            // only to Serilog's self log: show them on the console, or a dropped event leaves no trace.
            SelfLog.Enable(Console.Error);

            Log.Logger = new LoggerConfiguration()
                .Enrich.FromLogContext()
                .Enrich.WithBeehiveExceptionDetails()
                .Enrich.WithMachineName()
                .WriteTo.Debug(formatProvider: CultureInfo.InvariantCulture)
                .WriteTo.Console(formatProvider: CultureInfo.InvariantCulture)
                .WriteTo.Elasticsearch(elasticNodes, opts =>
                {
                    opts.BootstrapMethod = BootstrapMethod.Silent;
                    opts.DataStream = new DataStreamName("logs", assemblyName, envName);
                }, transport =>
                {
                    // Apply basic auth only when credentials are configured, so the same build
                    // runs against both the unsecured cluster (no creds) and the secured one
                    // (Elastic:Username/Password set via env).
                    if (!string.IsNullOrEmpty(elasticUsername) && !string.IsNullOrEmpty(elasticPassword))
                        transport.Authentication(new BasicAuthentication(elasticUsername, elasticPassword));
                })
                .Enrich.WithProperty("Environment", environment)
                .ReadFrom.Configuration(configuration)
                .CreateLogger();
        }

        private static void ConfigureServices(WebApplicationBuilder builder)
        {
            var config = builder.Configuration;
            var env = builder.Environment;
            var services = builder.Services;

            // Configure Asp.Net Core framework services.
            services.AddCors();
            services.AddHealthChecks(); //no check registered, see the mapping of /livez
            services.AddOpenApi("beehive04", options =>
            {
                options.AddDocumentTransformer(new BeehiveDocumentTransformer());
                options.AddDocumentTransformer(new BinaryRequestBodyDocumentTransformer());
                options.AddDocumentTransformer<MetadataFilterDocumentTransformer<BeehiveApiMarker>>();

                options.AddOperationTransformer<DeprecatedOperationTransformer>();
                options.AddOperationTransformer<EnumParametersOperationTransformer>();
                options.AddOperationTransformer<RemoveDefaultResponse200OperationTransformer>();
                options.AddOperationTransformer<BeehiveOperationTransformer>();
                
                options.AddSchemaTransformer<SwarmModelsSchemaTransformer>();
            });
            services.AddOpenApi("swarm", options =>
            {
                options.AddDocumentTransformer(new SwarmDocumentTransformer());
                options.AddDocumentTransformer(new BinaryRequestBodyDocumentTransformer());
                options.AddDocumentTransformer<MetadataFilterDocumentTransformer<SwarmApiMarker>>();

                options.AddOperationTransformer<AcceptsUnrestrictedOperationTransformer>();
                options.AddOperationTransformer<DeprecatedOperationTransformer>();
                options.AddOperationTransformer<EnumParametersOperationTransformer>();
                options.AddOperationTransformer<RemoveDefaultResponse200OperationTransformer>();
                options.AddOperationTransformer<SwarmOperationTransformer>();

                options.AddSchemaTransformer<SwarmModelsSchemaTransformer>();
            });
            services.AddOpenApi("swarmv1", options =>
            {
                options.AddDocumentTransformer(new SwarmDocumentTransformer());
                options.AddDocumentTransformer(new BinaryRequestBodyDocumentTransformer());
                options.AddDocumentTransformer<MetadataFilterDocumentTransformer<SwarmV1ApiMarker>>();

                options.AddOperationTransformer<AcceptsUnrestrictedOperationTransformer>();
                options.AddOperationTransformer<DeprecatedOperationTransformer>();
                options.AddOperationTransformer<EnumParametersOperationTransformer>();
                options.AddOperationTransformer<RemoveDefaultResponse200OperationTransformer>();
                options.AddOperationTransformer<SwarmOperationTransformer>();

                options.AddSchemaTransformer<SwarmModelsSchemaTransformer>();
            });
            services.AddBeehivePages();
            services.ConfigureHttpJsonOptions(options =>
            {
                options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower));
            });

            // Configure Hangfire server.
            if (!env.IsStaging()) //don't start server in staging
            {
                services.AddHangfireServer(options =>
                {
                    options.Queues =
                    [
                        Queues.DOMAIN_MAINTENANCE,
                        Queues.DB_MAINTENANCE,
                        Queues.PIN_CONTENTS,
                        Queues.NODE_MAINTENANCE,
                        Queues.PIN_CHECKS,
                        "default"
                    ];
                });
            }
            
            // Configure Bee.Net
            services.AddScoped<IChunkService, ChunkService>();
            services.AddScoped<IFeedService, FeedService>();

            // Configure options.
            services.Configure<BeeNodesOptions>(config.GetSection(BeeNodesOptions.ConfigPosition));
            services.Configure<CashoutAllNodesChequesOptions>(config.GetSection(CashoutAllNodesChequesOptions.ConfigPosition));
            services.Configure<DevNodeOptions>(config.GetSection(DevNodeOptions.ConfigPosition));
            services.Configure<NodesAddressMaintainerOptions>(config.GetSection(NodesAddressMaintainerOptions.ConfigPosition));
            services.Configure<NodesChequebookMaintainerOptions>(config.GetSection(NodesChequebookMaintainerOptions.ConfigPosition));
            services.Configure<PushChunksOptions>(config.GetSection(PushChunksOptions.ConfigPosition));
            services.Configure<SeedDbOptions>(config.GetSection(SeedDbOptions.ConfigPosition));
            
            // Configure api handler.
            //beehive
            services.AddScoped<IBeehiveApiHandler, BeehiveApiHandler>();
            //swarm
            services.AddScoped<IBatchesApiHandler, BatchesApiHandler>();
            services.AddScoped<IBytesApiHandler, BytesApiHandler>();
            services.AddScoped<IBzzApiHandler, BzzApiHandler>();
            services.AddScoped<IChainstateApiHandler, ChainstateApiHandler>();
            services.AddScoped<IChunksApiHandler, ChunksApiHandler>();
            services.AddScoped<IFeedsApiHandler, FeedsApiHandler>();
            services.AddScoped<IHealthApiHandler, HealthApiHandler>();
            services.AddScoped<INodeApiHandler, NodeApiHandler>();
            services.AddScoped<IPinsApiHandler, PinsApiHandler>();
            services.AddScoped<IReadinessApiHandler, ReadinessApiHandler>();
            services.AddScoped<ISocApiHandler, SocApiHandler>();
            services.AddScoped<IStampsApiHandler, StampsApiHandler>();

            // Configure Hangfire and persistence.
            //open the domain events execution context in each job, like Scrinium does for its own
            GlobalJobFilters.Filters.Add(new Configs.Hangfire.DomainEventsExecutionContextFilter());

            services.AddScriniumWithHangfire(configureHangfireOptions: options =>
            {
                var hangfireConnectionString =
                    config["ConnectionStrings:HangfireDb"] ??
                    throw new ServiceConfigurationException("Hangfire connection string is not defined");

                /* Hangfire.Mongo keeps a fetched job with its worker by a heartbeat written every minute, one write
                 * after the other, and hands the job to another worker when 5 minutes pass without one, whatever
                 * the state of the worker performing it. The driver waits for an answer forever by default: a write
                 * on a connection a network event left dead stopped the heartbeat with no error, and a pins import
                 * ran twice at once. With a socket timeout the write fails and is retried on another connection.
                 * A connection string declaring its own socketTimeoutMS keeps it. */
                if (!hangfireConnectionString.Contains("socketTimeoutMS", StringComparison.OrdinalIgnoreCase))
                    hangfireConnectionString +=
                        (hangfireConnectionString.Contains('?', StringComparison.Ordinal) ? '&' : '?') +
                        "socketTimeoutMS=30000";

                options.ConnectionString = hangfireConnectionString;
                options.StorageOptions = new MongoStorageOptions
                {
                    MigrationOptions = new MongoMigrationOptions //don't remove, could throw exception
                    {
                        MigrationStrategy = new MigrateMongoMigrationStrategy(),
                        BackupStrategy = new CollectionMongoBackupStrategy()
                    }
                };
            }, configureScriniumOptions: options =>
            {
                options.DbMaintenanceQueueName = Queues.DB_MAINTENANCE;
            })
                .AddDbContext<IBeehiveDbContext, BeehiveDbContext>(sp =>
                {
                    var eventDispatcher = sp.GetRequiredService<IEventDispatcher>();
                    var seedDbSettings = sp.GetRequiredService<IOptions<SeedDbOptions>>().Value;
                    return new BeehiveDbContext(
                        eventDispatcher,
                        seedDbSettings.BeeNodes
                            .Select(n => new BeeNode(new Uri(n.ConnectionString, UriKind.Absolute), n.EnableBatchCreation))
                            .ToArray());
                },
                options =>
                {
                    options.ConnectionString = config["ConnectionStrings:BeehiveDb"] ??
                                               throw new ServiceConfigurationException("BeehiveDb connection string is not defined");

                    //a summary member read without a preload is a defect, not a query
                    options.ImplicitLazyLoad = ReactionMode.Throw;
                });

            services.AddScriniumAdminDashboard(new DashboardOptions
            {
                AuthFilters = [new AllowAllFilter()],
                BasePath = CommonConsts.DatabaseAdminPath
            });

            // Configure domain services.
            services.AddDomainServices();
            
            // Configure background services.
            //push chunks
            if (!bool.TryParse(config["PushChunks:Enabled"], out var enablePushChunks))
                enablePushChunks = true;
            if (enablePushChunks)
                services.AddHostedService<PushChunksBackgroundService>();
        }

        private static void ConfigureApplication(WebApplication app)
        {
            var env = app.Environment;

            app.UseCors(builder =>
            {
                if (env.IsDevelopment())
                {
                    builder.SetIsOriginAllowed(_ => true)
                        .AllowAnyHeader()
                        .AllowAnyMethod()
                        .AllowCredentials();
                }
                else
                {
                    builder.WithOrigins("https://etherna.io")
                        .AllowAnyHeader()
                        .AllowAnyMethod()
                        .AllowCredentials();
                }
            });

            if (env.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
                app.UseMiddleware<DebugPagesMiddleware>();
            }

            app.UseStaticFiles();
            app.UseRouting();
            app.UseHttpMetrics(); //after the routing, so that a request is labeled by its endpoint

            app.UseAuthorization();

            // Answer the exceptions of the api endpoints, thrown by the handlers or by the results they return.
            app.UseMiddleware<ApiExceptionMiddleware>();

            // Add api and pages.
            app.UseMiddleware<CaseInsensitiveEnumBindingMiddleware>(); //swarm compatibility

            app.MapOpenApi();
            app.MapRazorPages();
            
            app.MapBeehiveApi();
            app.MapSwarmApi();

            // Add the Prometheus metrics, with the bee nodes as the heartbeat reads them.
            app.MapMetrics();
            BeehiveMetrics.ExportBeeNodes(
                app.Services.GetRequiredService<IBeeNodeLiveManager>(),
                Prometheus.Metrics.DefaultRegistry);

            // Add the liveness of the container, asked by the HEALTHCHECK of the image.
            // It answers 200 as long as the request pipeline does, and depends on nothing else: with a check on the db
            // or on the nodes, an outage of theirs would restart every replica. The clients have /health and /readiness.
            // Only the localhost host reaches it, any other one gets 404. AllowedHosts must admit localhost in every
            // environment, or the host filtering answers 400 and the container restarts in a loop.
            app.MapHealthChecks("/livez").RequireHost("localhost");

            // Add Hangfire.
            app.UseHangfireDashboard(
                CommonConsts.HangfireAdminPath,
                new Hangfire.DashboardOptions
                {
                    Authorization = [new Configs.Hangfire.AllowAllFilter()],
                    IgnoreAntiforgeryToken = true
                });

            // Add Scalar API Reference.
            app.MapScalarApiReference(options =>
            {
                options.WithTitle("Beehive API")
                    .DisableAgent()
                    .HideClientButton()
                    .HideDeveloperTools()
                    .HideOpenInAiLinks()
                    .AddDocument("swarm", "Swarm API")
                    .AddDocument("swarmv1", "Swarm V1 API")
                    .AddDocument("beehive04", "Beehive v0.4 API");
            });

            // Register cron tasks.
            RecurringJob.AddOrUpdate<ICashoutAllNodesChequesTask>(
                CashoutAllNodesChequesTask.TaskId,
                task => task.RunAsync(),
                Cron.Daily(5));
            
            RecurringJob.AddOrUpdate<ICleanupOldFailedTasksTask>(
                CleanupOldFailedTasksTask.TaskId,
                task => task.RunAsync(),
                Cron.Daily);

            RecurringJob.AddOrUpdate<INodesAddressMaintainerTask>(
                NodesAddressMaintainerTask.TaskId,
                task => task.RunAsync(),
                Cron.Hourly(5));

            RecurringJob.AddOrUpdate<INodesChequebookMaintainerTask>(
                NodesChequebookMaintainerTask.TaskId,
                task => task.RunAsync(),
                Cron.Daily(5, 15));
        }

        private static void SeedDbContext(WebApplication app)
        {
            using var scope = app.Services.CreateScope();

            // The seed runs outside any request: open the ambient contexts both libraries require.
            //scrinium: exclusive access of the seeding flow
            using var dbExecutionContext = AsyncLocalContext.Instance.InitAsyncLocalContext();
            //domain events: event dispatch of the seeded nodes
            using var domainEventsExecutionContext = DomainEventsAsyncLocalContext.Instance.InitAsyncLocalContext();

            scope.ServiceProvider.GetRequiredService<IBeehiveDbContext>().SeedIfNeededAsync().GetAwaiter().GetResult();
        }
    }
}
