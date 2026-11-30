using System.Net.Http.Headers;
using System.Text;
using System.Threading.RateLimiting;
using Asp.Versioning;
using DevHabit.Api.Database;
using DevHabit.Api.DTOs.Entries;
using DevHabit.Api.DTOs.Habits;
using DevHabit.Api.Entities;
using DevHabit.Api.Extensions;
using DevHabit.Api.Jobs;
using DevHabit.Api.Middleware;
using DevHabit.Api.Services;
using DevHabit.Api.Services.Sorting;
using DevHabit.Api.Settings;
using FluentValidation;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.IdentityModel.Tokens;
using Newtonsoft.Json.Serialization;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Polly;
using Quartz;
using Refit;
using Scrima.OData.AspNetCore;

namespace DevHabit.Api;

public static class DependencyInjection
{
    public static WebApplicationBuilder AddApiServices(this WebApplicationBuilder builder)
    {
        builder.Services
            .AddControllers(options =>
            {
                options.ReturnHttpNotAcceptable = true;
            })
            .AddNewtonsoftJson(options => options.SerializerSettings.ContractResolver = new CamelCasePropertyNamesContractResolver())
            .AddXmlSerializerFormatters();

        builder.Services.Configure<MvcOptions>(options =>
        {
            NewtonsoftJsonOutputFormatter formatter = options.OutputFormatters.OfType<NewtonsoftJsonOutputFormatter>().First();

            formatter.SupportedMediaTypes.Add(CustomMediaTypeNames.Application.JsonV1);
            formatter.SupportedMediaTypes.Add(CustomMediaTypeNames.Application.JsonV2);
            formatter.SupportedMediaTypes.Add(CustomMediaTypeNames.Application.HateoasJson);
            formatter.SupportedMediaTypes.Add(CustomMediaTypeNames.Application.HateoasJsonV1);
            formatter.SupportedMediaTypes.Add(CustomMediaTypeNames.Application.HateoasJsonV2);
        });

        builder.Services
            .AddApiVersioning(options =>
            {
                options.DefaultApiVersion = new ApiVersion(1.0);
                options.AssumeDefaultVersionWhenUnspecified = true;
                options.ReportApiVersions = true;
                options.ApiVersionSelector = new DefaultApiVersionSelector(options);

                // defines the versioning strategy:
                // - new UrlSegmentApiVersionReader() => /api/v1/habits
                // - new QueryStringApiVersionReader("api-version") => /api/habits?api-version=1.0
                // - new HeaderApiVersionReader("x-api-version") => x-api-version: 1.0
                // - new MediaTypeApiVersionReader("v") => Accept: application/json; v=1.0
                options.ApiVersionReader = ApiVersionReader.Combine(
                    new MediaTypeApiVersionReader(),
                    new MediaTypeApiVersionReaderBuilder()
                        .Template("application/vnd.dev-habit.hateoas.{version}+json")
                        .Build());
            })
            .AddMvc()
            // groups endpoints by version: 'v'VVV => v1, v2
            .AddApiExplorer(options => options.GroupNameFormat = "'v'VVV")
            .AddOpenApi();

        return builder;
    }

    public static WebApplicationBuilder AddErrorHandling(this WebApplicationBuilder builder)
    {

        builder.Services.AddProblemDetails(options =>
        {
            options.CustomizeProblemDetails = context =>
            {
                context.ProblemDetails.Extensions.TryAdd("requestId", context.HttpContext.TraceIdentifier);
            };
        });
        builder.Services.AddExceptionHandler<ValidationExceptionHandler>();
        builder.Services.AddExceptionHandler<ODataQueryExceptionHandler>();
        builder.Services.AddExceptionHandler<GlobalExceptionHandler>();

        return builder;
    }

    public static WebApplicationBuilder AddODataQuerying(this WebApplicationBuilder builder)
    {
        // Scrima: binds ODataQuery<T> ($filter, $orderby, $top, $skip, $count, $search)
        builder.Services.AddODataQuery(options =>
        {
            options.DefaultTop = 10;
            options.MaxTop = 100;
            // pagination metadata needs the total count: compute it as if $count=true were always passed
            options.AlwaysShowCount = true;
        });
        return builder;
    }

    public static WebApplicationBuilder AddDatabase(this WebApplicationBuilder builder)
    {

        builder.Services.AddDbContext<ApplicationDbContext>(options =>
        {
            options
                .UseNpgsql(
                    builder.Configuration.GetConnectionString("Database"),
                    npgsqlOptions => npgsqlOptions.MigrationsHistoryTable(HistoryRepository.DefaultTableName, Schemas.DevHabit)
                )
                .UseSnakeCaseNamingConvention();
        });

        builder.Services.AddDbContext<ApplicationIdentityDbContext>(options =>
        {
            options
                .UseNpgsql(
                    builder.Configuration.GetConnectionString("Database"),
                    npgsqlOptions => npgsqlOptions.MigrationsHistoryTable(HistoryRepository.DefaultTableName, Schemas.Identity)
                )
                .UseSnakeCaseNamingConvention();
        });

        return builder;
    }

    public static WebApplicationBuilder AddOpenTelemetry(this WebApplicationBuilder builder)
    {
        builder.Services
            .AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(builder.Environment.ApplicationName))
            .WithTracing(tracing => tracing
                .AddHttpClientInstrumentation()
                .AddAspNetCoreInstrumentation()
                .AddNpgsql()
            )
            .WithMetrics(metrics => metrics
                .AddHttpClientInstrumentation()
                .AddAspNetCoreInstrumentation()
                .AddRuntimeInstrumentation()
            )
            .UseOtlpExporter();

        builder.Logging.AddOpenTelemetry(options =>
        {
            options.IncludeScopes = true;
            options.IncludeFormattedMessage = true;
        });
        return builder;
    }

    public static WebApplicationBuilder AddApplicationServices(this WebApplicationBuilder builder)
    {
        builder.Services.AddValidatorsFromAssemblyContaining<Program>();

        builder.Services.AddTransient<SortMappingProvider>();
        builder.Services.AddTransient<DataShapingService>();
        builder.Services.AddSingleton<ISortMappingDefinition, SortMappingDefinition<HabitDto, Habit>>(_ =>
            HabitMappings.SortMapping);
        builder.Services.AddSingleton<ISortMappingDefinition, SortMappingDefinition<EntryDto, Entry>>(_ =>
            EntryMappings.SortMapping);

        builder.Services.AddHttpContextAccessor();
        builder.Services.AddTransient<LinkService>();

        // it is transient because every request will generate a completely new access token and refresh token pair.
        builder.Services.AddTransient<TokenProvider>();

        builder.Services.AddMemoryCache();
        builder.Services.AddScoped<UserContext>();

        builder.Services.AddScoped<GitHubAccessTokenService>();
        builder.Services.AddTransient<GitHubService>();

        // global httpclient resilience configuration with default settings, custom reference setup on the refit one below
        // if a global resilience configuration exists IT WILL OVERRIDE CUSTOM ONES, check below how to avoid standard behaviour in custom ones
        builder.Services.AddHttpClient().ConfigureHttpClientDefaults(config => config.AddStandardResilienceHandler());

        builder.Services.AddTransient<RefitGitHubService>();

        builder.Services
            .AddHttpClient("github")
            .ConfigureHttpClient(client =>
            {
                client.BaseAddress = new Uri("https://api.github.com");

                client.DefaultRequestHeaders
                    .UserAgent.Add(new ProductInfoHeaderValue("DevHabit", "1.0"));

                client.DefaultRequestHeaders
                    .Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            });

        builder.Services
            // Refit custom typed http client
            .AddRefitClient<IGitHubApi>(new RefitSettings()
            {
                ContentSerializer = new NewtonsoftJsonContentSerializer()
            })
            .ConfigureHttpClient(client => client.BaseAddress = new Uri("https://api.github.com"))
            
            // adds a delay for test purposes.
            //.AddHttpMessageHandler<DelayHandler>()

            // this removes any global resilience handler configuration when APIs of this http client are called. Otherwise global pipeline would take over
            .InternalRemoveAllResilienceHandlers()

            // doc refs for me:
            // Microsoft intro to resilient apps: https://learn.microsoft.com/en-us/dotnet/core/resilience/?tabs=dotnet-cli
            // Microsoft key dev patterns in building resilient apps: https://learn.microsoft.com/en-us/dotnet/core/resilience/http-resilience?tabs=dotnet-cli
            // Milan's article about resilience: https://milanjovanovic.tech/blog/building-resilient-cloud-applications-with-dotnet
            .AddResilienceHandler("custom", pipeline =>
            {
                // ORDER: first strategy added = OUTERMOST wrapper.
                // request goes in:  TotalTimeout -> Retry -> CircuitBreaker -> AttemptTimeout -> HttpClient
                // response/exception comes back out in reverse order.

                // TOTAL (global) TIMEOUT - outermost
                // caps the whole operation: every attempt + every retry delay.
                // when exceeded, the call is cancelled and throws TimeoutRejectedException.
                // why: the caller never waits more than 15s, however many retries are left.
                pipeline.AddTimeout(TimeSpan.FromSeconds(15));

                // RETRY - runs inside the global timeout: retries must complete before it expires.
                // default ShouldHandle: HttpRequestException, TimeoutRejectedException (from the attempt timeout), 5xx, 408, 429.
                // honors Retry-After header by default.
                pipeline.AddRetry(new HttpRetryStrategyOptions()
                {
                    // 3 retries = up to 4 attempts total (1 original + 3)
                    MaxRetryAttempts = 3,
                    // delay grows each retry (~500ms, ~1s, ~2s) to give a struggling server time to recover
                    BackoffType = DelayBackoffType.Exponential,
                    // randomizes delays so many clients don't retry in sync (thundering herd)
                    UseJitter = true,
                    // base delay the exponential backoff starts from
                    Delay = TimeSpan.FromMilliseconds(500)
                });

                // CIRCUIT BREAKER - inside retry, so it observes and counts EVERY attempt.
                // when open, requests fail fast (BrokenCircuitException) without hitting the network:
                // protects the downstream service and spares our threads/sockets.
                pipeline.AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions()
                {
                    // rolling window in which failures are measured
                    SamplingDuration = TimeSpan.FromSeconds(10),
                    // opens when >= 90% of calls in the window fail (library default is 0.1)
                    FailureRatio = 0.9,
                    // at least 5 calls in the window before the ratio is evaluated (1 failure of 1 call shouldn't trip it)
                    MinimumThroughput = 5,
                    // stays open 5s, then half-open: one trial call -> success closes it, failure reopens it
                    BreakDuration = TimeSpan.FromSeconds(5)
                });

                // ATTEMPT TIMEOUT - innermost, caps each single HTTP attempt.
                // why: one hung request shouldn't burn the whole global budget;
                // its TimeoutRejectedException is caught by the retry strategy, which tries again.
                pipeline.AddTimeout(TimeSpan.FromSeconds(1));
            });

        builder.Services.Configure<EncryptionOptions>(builder.Configuration.GetSection("Encryption"));
        builder.Services.AddTransient<EncryptionService>();

        builder.Services.Configure<GitHubAutomationOptions>(builder.Configuration.GetSection(GitHubAutomationOptions.SectionName));

        builder.Services.Configure<TagsOptions>(builder.Configuration.GetSection(TagsOptions.SectionName));

        builder.Services.AddSingleton<InMemoryETagStore>();

        return builder;
    }

    public static WebApplicationBuilder AddAuthenticationServices(this WebApplicationBuilder builder)
    {
        builder.Services
            .AddIdentity<IdentityUser, IdentityRole>()
            .AddEntityFrameworkStores<ApplicationIdentityDbContext>();

        builder.Services.Configure<JwtAuthOptions>(builder.Configuration.GetSection("Jwt"));
        JwtAuthOptions jwtAuthOptions = builder.Configuration.GetSection("Jwt").Get<JwtAuthOptions>()!;

        builder.Services
            .AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            })
            .AddJwtBearer(options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters()
                {
                    ValidIssuer = jwtAuthOptions.Issuer,
                    ValidAudience = jwtAuthOptions.Audience,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtAuthOptions.Key ?? string.Empty)),

                };
            });

        builder.Services.AddAuthorization();

        return builder;
    }

    public static WebApplicationBuilder AddBackgroundJobs(this WebApplicationBuilder builder)
    {
        GitHubAutomationOptions settings = builder.Configuration
            .GetSection(GitHubAutomationOptions.SectionName)
            .Get<GitHubAutomationOptions>()!;

        builder.AddQuartz(q =>
        {
            q.ScheduleJob<GitHubAutomationSchedulerJob>(
                trigger => trigger
                    .WithIdentity("github-automation-scheduler-trigger")
                    .WithSimpleSchedule(s => s
                        .WithInterval(TimeSpan.FromMinutes(settings.ScanIntervalMinutes))
                        .RepeatForever()),
                job => job.WithIdentity("github-automation-scheduler"));
        });

        builder.AddQuartzHostedService(options => options.WaitForJobsToComplete = true);

        return builder;
    }

    public static WebApplicationBuilder AddCorsPolicy(this WebApplicationBuilder builder)
    {
        CorsOptions corsOptions = builder.Configuration.GetSection(CorsOptions.SectionName).Get<CorsOptions>()!;

        builder.Services.AddCors(options =>
        {
            options.AddPolicy(CorsOptions.PolicyName, policy =>
            {
                policy
                    .WithOrigins(corsOptions.AllowedOrigins)
                    .AllowAnyMethod()
                    .AllowAnyHeader();
            });
        });

        return builder;
    }


    // this is per INSTANCE, so in case of more instances, the rate limiter should be configured on the reverse proxy level, other wise each policy is applied PER each instance.
    // quick thought to check later: a good approach would be to have a token quota in the reverse proxy and concurrency on the single instance. Maybe separate policies for each resource / module.
    // different token weights I guess would make sense for API as a service / product
    public static WebApplicationBuilder AddRateLimiting(this WebApplicationBuilder builder)
    {
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            options.OnRejected = async (context, token) =>
            {
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retryAfter))
                {
                    context.HttpContext.Response.Headers.RetryAfter = $"{retryAfter.TotalSeconds}";

                    ProblemDetailsFactory problemDetailsFactory = context.HttpContext.RequestServices.GetRequiredService<ProblemDetailsFactory>();

                    Microsoft.AspNetCore.Mvc.ProblemDetails problemDetails = problemDetailsFactory
                        .CreateProblemDetails(
                            context.HttpContext,
                            StatusCodes.Status429TooManyRequests,
                            "Too many Requests",
                            detail: $"Too many requests. Please try again after {retryAfter.TotalSeconds} seconds."
                        );

                    await context.HttpContext.Response.WriteAsJsonAsync(problemDetails, cancellationToken: token);
                }
            };

            options.AddPolicy("default", httpContext =>
            {
                string identityId = httpContext.User.GetIdentityId() ?? string.Empty;

                if (!string.IsNullOrEmpty(identityId))
                {
                    // personal note: each endpoint has a cost of 1 token. Adding a custom DataAnnotation attribute to mark a different endpoint cost + a class that derives from RateLimitPartition.GetTokenBucketLimiter,
                    // would need an actual true use case to not be considered overengineeing. Unless specs are extremely clear from the start it is not needed, if then benchmarks highlight some kind of wanted or
                    // unwanted abuse, then it might have sense.
                    return RateLimitPartition.GetTokenBucketLimiter(identityId, 
                        _ => new TokenBucketRateLimiterOptions()
                        {
                            TokenLimit = 100,
                            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                            QueueLimit = 5,
                            ReplenishmentPeriod = TimeSpan.FromMinutes(1),
                            TokensPerPeriod = 25
                        });
                }

                return RateLimitPartition.GetFixedWindowLimiter("anonymous", 
                    _ => new FixedWindowRateLimiterOptions()
                    {
                        PermitLimit = 5,
                        Window = TimeSpan.FromMinutes(1)
                    }
                );
            });
        });

        return builder;
    }
}
