using System.Text;
using GooberBox.Api.Data;
using GooberBox.Api.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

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

if (app.Environment.IsDevelopment())
    app.MapOpenApi();

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

app.Run();
