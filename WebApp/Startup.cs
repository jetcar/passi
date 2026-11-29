using ConfigurationManager;
using GoogleTracer;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Services;
using System;
using System.Net.Http;
using Google.Cloud.Diagnostics.Common;
using WebApp.Services;
using WebApp.Middleware;
using WebApp.News;
using WebApp.BoardGames;

namespace WebApp
{
    public class Startup
    {
        public Startup(IConfiguration configuration)
        {
            Configuration = configuration;
        }

        public IConfiguration Configuration { get; }

        // This method gets called by the runtime. Use this method to add services to the container.
        public void ConfigureServices(IServiceCollection services)
        {
            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (message, cert, chain, errors) => true
            };
            var projectId = Environment.GetEnvironmentVariable("projectId") ?? Configuration.GetValue<string>("AppSetting:projectId");

            Tracer.SetupTracer(services, projectId, "PassiWebApp");

            services.AddSingleton<AppSetting>();
            services.AddScoped<WebAppDbContext>();
            services.AddSingleton<IMyRestClient, MyRestClient>();
            services.AddSingleton<IOidcClient, OidcClient>();
            services.AddSingleton<IStartupFilter, MigrationStartupFilter<WebAppDbContext>>();
            services.AddScoped<NewsService>();
            services.AddSingleton<NewsAdmins>();
            services.AddSingleton<NewsReactionRateLimiter>();
            services.AddSingleton<BoardGameInterestRateLimiter>();

            // Use PostgreSQL only for long-term static data (DataProtectionKeys)
            services.AddDataProtection()
                .SetApplicationName("WebApp")
                .AddKeyManagementOptions(options =>
                {
                    options.AutoGenerateKeys = true;
                    options.NewKeyLifetime = TimeSpan.FromDays(7);
                })
                .PersistKeysToDbContext<WebAppDbContext>();

            // Register an HttpClient for outgoing requests.
            services.AddHttpClient("tracesOutgoing")
                // The next call guarantees that trace information is propagated for outgoing
                // requests that are already being traced.
                .AddOutgoingGoogleTraceHandler();

            services.AddSession(options =>
            {
                options.IdleTimeout = TimeSpan.FromMinutes(10);
                options.Cookie.HttpOnly = true;
                options.Cookie.IsEssential = true;
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            });

            services.AddAuthentication(options =>
                {
                    options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                    options.DefaultChallengeScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                })
              .AddCookie(options =>
                {
                    options.LoginPath = "/login";
                    options.LogoutPath = "/logout";
                    options.ExpireTimeSpan = TimeSpan.FromMinutes(50);
                    options.SlidingExpiration = false;
                });

            // Internal hop to OpenIDC, same trust model as MyRestClient.
            services.AddNewsMcp(new AppSetting(Configuration), handler);


            services.AddHttpContextAccessor();
            services.AddHttpClient();
            services.AddHttpClient<SmartHomeClient>(client => client.Timeout = TimeSpan.FromSeconds(10))
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
                {
                    AllowAutoRedirect = false,
                    UseCookies = false,
                })
                .RedactLoggedHeaders(new[] { "Authorization" });
            services.AddHealthChecks()
                .AddDbContextCheck<WebAppDbContext>("database", tags: new[] { "db", "ready" });
            services.AddAntiforgery();
            services.AddMvc(options =>
            {
                options.EnableEndpointRouting = false;
                options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute());
            });

            services.AddSwaggerGen(c =>
            {
                c.SwaggerDoc("v1", new OpenApiInfo { Title = "My API", Version = "v1" });
            });
        }

        // This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
        public void Configure(IApplicationBuilder app)
        {
            app.Map(new PathString(""), (applicationBuilder) =>
            {
                applicationBuilder.UseCurrentTracerPerRequest();

                // Resolve this static directory before routing selects the SPA fallback.
                applicationBuilder.Use(async (context, next) =>
                {
                    if (context.Request.Path.Equals("/board-games", StringComparison.OrdinalIgnoreCase))
                    {
                        context.Response.Redirect("/board-games/" + context.Request.QueryString.ToString());
                        return;
                    }
                    if (context.Request.Path.Equals("/board-games/", StringComparison.OrdinalIgnoreCase))
                        context.Request.Path = "/board-games/index.html";
                    await next();
                });

                applicationBuilder.UseRouting();
                applicationBuilder.UseMiddleware<RequestLoggingMiddleware>();

                applicationBuilder.UseForwardedHeaders();
                applicationBuilder.UseCookiePolicy(
                            new CookiePolicyOptions
                            {
                                Secure = CookieSecurePolicy.Always
                            });

                applicationBuilder.UseSession();
                applicationBuilder.UseDefaultFiles();
                var contentTypeProvider = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
                contentTypeProvider.Mappings[".md"] = "text/markdown";
                applicationBuilder.UseStaticFiles(new StaticFileOptions()
                {
                    ContentTypeProvider = contentTypeProvider,
                    OnPrepareResponse = (context) =>
                    {
                        // Disable caching for all static files.
                        context.Context.Response.Headers["Cache-Control"] = "no-cache, no-store";
                        context.Context.Response.Headers["Pragma"] = "no-cache";
                        context.Context.Response.Headers["Expires"] = "-1";
                    }
                });

                applicationBuilder.UseAuthentication();
                applicationBuilder.UseAuthorization();
                applicationBuilder.UseCorrelationId(); // Add correlation ID tracking for all requests

                // Authorization server metadata for MCP clients that look for it on this host instead of /openidc.
                applicationBuilder.UseNewsMcpDiscovery();

                // Other OAuth discovery probes must get a real 404, not the SPA's index.html. The MCP
                // protected-resource document is served by UseAuthentication above and ACME challenges by UseStaticFiles.
                applicationBuilder.Use(async (context, next) =>
                {
                    if (context.Request.Path.StartsWithSegments("/.well-known"))
                    {
                        context.Response.StatusCode = StatusCodes.Status404NotFound;
                        return;
                    }
                    await next();
                });

                applicationBuilder.UseHealthChecks("/health");
                applicationBuilder.UseSwagger();
                applicationBuilder.UseSwaggerUI(c => { c.SwaggerEndpoint("v1/swagger.json", "My API V1"); });

                applicationBuilder.UseMvc(routes =>
                            {
                                routes.MapRoute(
                                    name: "default",
                                    template: "{controller}/{action}/{id?}");
                            });
                applicationBuilder.UseEndpoints(endpoints =>
                {
                    endpoints.MapNewsMcp();

                    endpoints.MapFallbackToFile("/index.html");
                });
            });
        }
    }
}
