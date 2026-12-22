using System.Text;
using Npgsql;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Serilog;
using Serilog.Events;
using WellSpent.Api;
using WellSpent.Api.Endpoints;
using WellSpent.Api.Errors;
using WellSpent.Api.Json;
using WellSpent.Application;
using WellSpent.Application.AppAttest;
using WellSpent.Application.Configuration;
using WellSpent.Infrastructure;
using WellSpent.Infrastructure.Configuration;

// Process start to first managed line is runtime + assembly loading; everything after is ours. Logged once, at ready.
var processStarted = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime();
var mainEnteredMs = (long)(DateTime.UtcNow - processStarted).TotalMilliseconds;
var phase = System.Diagnostics.Stopwatch.StartNew();

var config = AppConfig.Load();
var configMs = phase.ElapsedMilliseconds;

Log.Logger = new LoggerConfiguration()
    .Enrich.WithProperty("application", config.ApplicationName)
    .WriteTo.Console()
    .CreateLogger();

try
{
    // First thing in the try: a suspended database wakes while the host boots rather than on the first request.
    var dataSource = DatabaseWarmUp.CreateDataSource(config.DatabaseUrl, config.ApplicationName);
    _ = DatabaseWarmUp.StartAsync(dataSource, new Serilog.Extensions.Logging.SerilogLoggerFactory(Log.Logger).CreateLogger("DatabaseWarmUp"));

    var builder = WebApplication.CreateBuilder(args);
    builder.Host.UseSerilog();

    phase.Restart();
    builder.Services.AddInfrastructure(config, dataSource: dataSource);
    builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, ApiJsonContext.Default));
    builder.Services.AddApplication();
    var servicesMs = phase.ElapsedMilliseconds;

    // The slice of AppConfig the Application layer needs — see
    // AuthOptions's doc comment for why this indirection exists.
    builder.Services.Configure<AuthOptions>(o =>
    {
        o.FrontendUrl = config.FrontendUrl;
        o.ResendFromEmail = config.ResendFromEmail;
        o.CaptchaEnforcementEnabled = config.CaptchaEnforcementEnabled;
        o.OwnTransferPairingEnabled = config.OwnTransferPairingEnabled;
        o.EmailVerificationEnabled = config.EmailVerificationEnabled;
        o.EncryptionKey = config.EncryptionKey;
    });
    builder.Services.Configure<AppVersionOptions>(o =>
    {
        o.IosMinimumBuild = config.AppMinBuildIos;
        o.IosUpdateUrl = config.AppUpdateUrlIos;
    });
    builder.Services.Configure<AppAttestOptions>(o =>
    {
        o.EnforcementEnabled = config.AppAttestEnforcementEnabled;
        o.AppId = config.AppAttestAppId;
        o.AllowDevelopment = config.AppAttestAllowDevelopment;
    });

    // Cloud Run's front end appends the caller's address to X-Forwarded-For; trust only that last hop.
    builder.Services.Configure<ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
        o.ForwardLimit = 1;
        o.KnownIPNetworks.Clear();
        o.KnownProxies.Clear();
    });

    // Restores the Go backend's per-IP token bucket. Only the bare /health probe is exempt; Plaid webhooks get their own, roomier bucket.
    builder.Services.AddRateLimiter(o =>
    {
        o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(http =>
        {
            var ip = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            switch (RateLimitPolicy.Classify(http.Request.Path))
            {
                case RateLimitPolicy.Kind.Exempt:
                    return RateLimitPartition.GetNoLimiter("exempt");
                case RateLimitPolicy.Kind.Webhook:
                    return RateLimitPartition.GetTokenBucketLimiter($"webhook:{ip}", _ => new TokenBucketRateLimiterOptions
                    {
                        TokenLimit = RateLimitPolicy.WebhookBurst,
                        TokensPerPeriod = RateLimitPolicy.WebhookPerSecond,
                        ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                        QueueLimit = 0,
                    });
                default:
                    return RateLimitPartition.GetTokenBucketLimiter(ip, _ => new TokenBucketRateLimiterOptions
                    {
                        TokenLimit = config.RateLimitBurst,
                        TokensPerPeriod = config.RateLimitRps,
                        ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                        QueueLimit = 0,
                    });
            }
        });
        o.OnRejected = async (ctx, ct) =>
        {
            Log.Warning("http.rate_limited ip={Ip} path={Path}", ctx.HttpContext.Connection.RemoteIpAddress, ctx.HttpContext.Request.Path);
            ctx.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            ctx.HttpContext.Response.Headers.RetryAfter = "1";
            await ctx.HttpContext.Response.WriteAsJsonAsync(new ErrorBody("resource_exhausted", "too many requests"), ApiJsonContext.Default.ErrorBody, contentType: null, ct);
        };
    });

    builder.Services
        .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(options =>
        {
            // Keeps inbound claim types exactly as the Go backend's tokens
            // carry them ("sub", not a remapped URI claim type) — both
            // backends must read the same JWT the same way while both are
            // live during the strangler-fig cutover.
            options.MapInboundClaims = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = false,
                ValidateAudience = false,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                // Same secret, same HS256 algorithm as internal/auth/jwt.go —
                // a token either backend issues must validate on both.
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(config.JwtSecret)),
            };
        });
    builder.Services.AddAuthorization();

    // Mirrors the Go backend's CORS policy exactly, so a browser cutting a domain over mid-transition sees the same cross-origin behavior either way.
    const string corsPolicy = "default";
    builder.Services.AddCors(options => options.AddPolicy(corsPolicy, policy => policy
        .WithOrigins(config.CorsAllowedOrigins)
        .WithMethods("GET", "POST", "PUT", "DELETE", "OPTIONS")
        .WithHeaders("Authorization", "Content-Type", "If-None-Match")
        .WithExposedHeaders("ETag")
        .AllowCredentials()));

    phase.Restart();
    var app = builder.Build();
    var buildMs = phase.ElapsedMilliseconds;

    // Cold-start timing for Cloud Run logs: where start-up went, and how the first few requests fared.
    long mapMs = 0, runCalledMs = 0;
    app.Lifetime.ApplicationStarted.Register(() =>
        app.Logger.LogInformation("startup.ready elapsed_since_process_start_ms={ElapsedMs} before_main_ms={BeforeMainMs} config_ms={ConfigMs} services_ms={ServicesMs} build_ms={BuildMs} pipeline_and_routes_ms={MapMs} run_called_at_ms={RunCalledMs}",
            (long)(DateTime.UtcNow - processStarted).TotalMilliseconds, mainEnteredMs, configMs, servicesMs, buildMs, mapMs, runCalledMs));
    var requestsLogged = 0;
    app.Use(async (context, next) =>
    {
        if (Volatile.Read(ref requestsLogged) >= 5) { await next(context); return; }
        var started = System.Diagnostics.Stopwatch.StartNew();
        await next(context);
        var seq = Interlocked.Increment(ref requestsLogged);
        if (seq <= 5)
        {
            app.Logger.LogInformation("startup.request seq={Seq} path={Path} status={Status} request_ms={RequestMs} elapsed_since_process_start_ms={ElapsedMs}",
                seq, context.Request.Path.Value, context.Response.StatusCode, started.ElapsedMilliseconds, (long)(DateTime.UtcNow - processStarted).TotalMilliseconds);
        }
    });

    phase.Restart();
    app.UseForwardedHeaders();
    app.UseMiddleware<ErrorHandlingMiddleware>();
    app.UseSerilogRequestLogging();
    app.UseCors(corsPolicy);
    app.UseRateLimiter();
    app.UseAuthentication();
    app.UseAuthorization();

    // Liveness only — no dependencies. Cloud Run's own health probe target.
    app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

    // Proves the Npgsql pool actually reaches the real schema. Needs a login: it opens a connection per call, so a public one could keep the database awake.
    app.MapGet("/health/db", async (NpgsqlDataSource dataSource, ILogger<Program> logger) =>
    {
        try
        {
            await using var conn = await dataSource.OpenConnectionAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "select 1";
            await cmd.ExecuteScalarAsync();
            return Results.Ok(new { status = "ok" });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "health.db_unreachable");
            return Results.Problem("Database unreachable", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }).RequireAuthorization();

    app.MapAuthEndpoints();
    app.MapAppAttestEndpoints();
    app.MapUserEndpoints();
    app.MapCountryEndpoints();
    app.MapStatusEndpoints();
    app.MapAppVersionEndpoints();
    app.MapChangelogEndpoints();
    app.MapNotificationEndpoints();
    app.MapInviteEndpoints();
    app.MapBudgetEndpoints();
    app.MapCategoryEndpoints();
    app.MapPaymentMethodEndpoints();
    app.MapTransactionEndpoints();
    app.MapTransferSuggestionEndpoints();
    app.MapPlaidEndpoints();
    app.MapWebhookEndpoints();
    mapMs = phase.ElapsedMilliseconds;

    // ready minus this is Kestrel binding plus hosted-service start.
    runCalledMs = (long)(DateTime.UtcNow - processStarted).TotalMilliseconds;
    app.Run();
}
finally
{
    Log.CloseAndFlush();
}

// Top-level statements generate an internal Program class by default; making
// it public/partial here is what lets WebApplicationFactory<Program> in the
// test project construct this app in-process.
public partial class Program;
