// GooberBox strangler-fig gateway (YARP).
// Routes each request path to the legacy PHP app or the new C# API. During the migration,
// the catch-all route sends everything to PHP; we add routes to the `api` cluster as endpoints
// move to C#. Route/cluster definitions live in appsettings.json so they can change without a rebuild.

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"));

var app = builder.Build();

// Gateway's own health (does not proxy) — lets us check the gateway itself is up.
app.MapGet("/_gateway/health", () => Results.Ok(new { status = "ok", service = "GooberBox.Gateway" }));

app.MapReverseProxy();

app.Run();
