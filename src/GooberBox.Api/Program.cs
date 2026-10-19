using System.Text;
using GooberBox.Api.Data;
using GooberBox.Api.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Serilog;
using Serilog.Events;

var builder = WebApplication.CreateBuilder(args);

// Server-side logging to rolling files (logs/gooberbox-YYYYMMDD.log): a new file each day or when
// the current one reaches 10 MB, keeping the last 7 files (older ones auto-deleted) so logs stay
// bounded. Noisy framework categories (EF SQL, HttpClient) are quieted so the file is readable.
builder.Host.UseSerilog((ctx, cfg) => cfg
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
    .MinimumLevel.Override("System.Net.Http.HttpClient", LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .WriteTo.File(
        path: Path.Combine(ctx.HostingEnvironment.ContentRootPath, "logs", "gooberbox-.log"),
        rollingInterval: RollingInterval.Day,
        fileSizeLimitBytes: 10_000_000,
        rollOnFileSizeLimit: true,
        retainedFileCountLimit: 7,
        shared: true,
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}"));

// Dev only: load a local .env (gitignored) so you can supply AWS keys for S3 without putting
// them in appsettings or committing them. Mirrors how the legacy PHP app reads its .env.
// Walks up from the content root / cwd so it finds a repo-root .env no matter where the app runs.
if (builder.Environment.IsDevelopment())
{
    static string? FindEnv(string start)
    {
        for (var d = new DirectoryInfo(start); d is not null; d = d.Parent)
        {
            var p = Path.Combine(d.FullName, ".env");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    var envPath = FindEnv(builder.Environment.ContentRootPath) ?? FindEnv(Directory.GetCurrentDirectory());
    if (envPath is not null)
    {
        foreach (var raw in File.ReadAllLines(envPath))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var name = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim().Trim('"');
            if (value.Length > 0) Environment.SetEnvironmentVariable(name, value);
        }
        // builder.Configuration already snapshotted the process env when the builder was created
        // (before this .env load), so re-add the env-var provider now that the .env values are set —
        // otherwise anything read through IConfiguration (e.g. Features:AutoNarrationMusic) never sees
        // them. Added last, so it also overrides appsettings. Prod/EB sets these before boot, so this
        // is purely a dev-.env fix.
        builder.Configuration.AddEnvironmentVariables();
    }
}

// On Elastic Beanstalk (.NET on Linux) the platform sets PORT and nginx forwards to it.
// Locally PORT is unset, so we keep ASPNETCORE_URLS / launchSettings.
var port = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrEmpty(port))
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

builder.Services.AddControllers();
builder.Services.AddOpenApi();

// Shared MySQL (same DB as legacy PHP). Fixed server version avoids a startup DB connection.
var conn = builder.Configuration.GetConnectionString("GooberBox");
builder.Services.AddDbContext<GooberBoxDbContext>(o =>
    o.UseMySql(conn, new MySqlServerVersion(new Version(8, 4, 0))));

builder.Services.AddScoped<JwtService>();

// Image generation (OpenAI gpt-image-2). Long timeout: generating several frames is slow.
builder.Services.AddHttpClient<ImageGenService>(c => c.Timeout = TimeSpan.FromSeconds(180));
// Dream -> scene breakdown (OpenAI gpt-4 chat).
builder.Services.AddHttpClient<SceneBreakdownService>(c => c.Timeout = TimeSpan.FromSeconds(120));
// ffmpeg video assembly (stateless shell-out).
builder.Services.AddSingleton<FfmpegService>();
// Audio: ElevenLabs narration + Stability music.
builder.Services.AddHttpClient<TtsService>(c => c.Timeout = TimeSpan.FromSeconds(120));
builder.Services.AddHttpClient<MusicService>(c => c.Timeout = TimeSpan.FromSeconds(180));
// Finalize + upload the mp4 to S3 and insert the items row (save_video_item).
builder.Services.AddScoped<VideoStoreService>();
// Tracks in-flight generations so they survive client reloads and can be cancelled (Tier A).
builder.Services.AddSingleton<GenerationJobs>();
// Sends the profile "Contact GooberBox" request/feedback emails via Gmail SMTP.
builder.Services.AddSingleton<EmailService>();
// Issues/verifies stateless password-reset tokens (no DB table).
builder.Services.AddSingleton<PasswordResetService>();
// Local profanity/slur filter for public + external-API-bound text (not private messages).
builder.Services.AddSingleton<TextModerationService>();

// S3 for video streaming (presigned GET redirects). Mirrors the legacy src/s3_client.php:
// explicit ACCESS_KEY/SECRET_ACCESS_KEY env vars if present (local dev), otherwise the default
// AWS chain (EB instance role in prod). The signing creds need s3:GetObject on the bucket.
builder.Services.AddSingleton<Amazon.S3.IAmazonS3>(_ =>
{
    var region = Amazon.RegionEndpoint.GetBySystemName(builder.Configuration["S3:Region"] ?? "us-east-1");
    var key = Environment.GetEnvironmentVariable("ACCESS_KEY");
    var secret = Environment.GetEnvironmentVariable("SECRET_ACCESS_KEY");
    return (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(secret))
        ? new Amazon.S3.AmazonS3Client(new Amazon.Runtime.BasicAWSCredentials(key, secret), region)
        : new Amazon.S3.AmazonS3Client(region);
});

// Validate the JWT from the `gb_auth` cookie (so [Authorize] endpoints like /auth/me work).
var jwtSecret = builder.Configuration["Jwt:Secret"]!;
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false; // keep "sub"/"role" claim names as-is
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = builder.Configuration["Jwt:Issuer"],
            ValidateAudience = false,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret)),
            ValidateLifetime = true,
        };
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = ctx =>
            {
                if (ctx.Request.Cookies.TryGetValue("gb_auth", out var token))
                    ctx.Token = token;
                return Task.CompletedTask;
            }
        };
    });
builder.Services.AddAuthorization();

var app = builder.Build();

// Behind CloudFront in prod the SPA calls /api/*; strip that one prefix so the same bare controller
// routes (/auth, /items, /generate…) serve both the local YARP gateway (which already rewrites) and
// prod CloudFront without a separate rewrite layer. Requests without /api (EB health checks, direct
// calls) pass through unchanged.
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api", out var rest))
        context.Request.Path = rest.HasValue ? rest : "/";
    await next();
});

// One concise line per HTTP request (method, path, status, elapsed) instead of the framework's verbose logs.
app.UseSerilogRequestLogging();

if (app.Environment.IsDevelopment())
    app.MapOpenApi();

// Explicit UseRouting so the /api-strip middleware above runs BEFORE route matching. Without this,
// WebApplication auto-inserts routing at the very start of the pipeline — it would match the original
// /api/... path (no endpoint → 404) before the rewrite ever ran.
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

app.Run();
