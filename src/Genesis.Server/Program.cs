using System.Net;
using Genesis.Application;
using Genesis.Contracts;
using Genesis.Server;

var builder = WebApplication.CreateBuilder(args);
int httpPort = builder.Configuration.GetValue("GENESIS_HTTP_PORT", 5077);
builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.Listen(IPAddress.Loopback, httpPort);
    kestrel.Limits.MaxRequestBodySize = 16 * 1024;
});
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.IncludeFields = true;
    options.SerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
});
builder.Services.AddSingleton<IIntentCompiler>(new OpenAiCompiler(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })));
builder.Services.AddSingleton(_ => new ContentRegistry(builder.Configuration["GENESIS_CONTENT"]
    ?? Path.Combine(AppContext.BaseDirectory, "content", "core")));
builder.Services.AddSingleton<GameLoop>();
builder.Services.AddHostedService(services => services.GetRequiredService<GameLoop>());

var app = builder.Build();
var content = app.Services.GetRequiredService<ContentRegistry>();
app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
app.MapGet("/health/ready", (GameLoop loop) => loop.Listening
    ? Results.Ok(new { status = "ready", hash = content.Active.ManifestHash })
    : Results.StatusCode(503));
app.MapGet("/api/v1/capabilities", (GameLoop loop, IIntentCompiler compiler) => Results.Ok(new
{
    protocolMajor = Protocol.Major, clientVersion = Protocol.Version, udpPort = loop.Port,
    mode = "DevelopmentLocal", manifest = content.Active.Manifest, manifestHash = content.Active.ManifestHash,
    compiler = new { model = compiler.Model, configured = compiler.Configured }
}));

app.MapPost("/api/v1/dev/session", async (HttpContext http, GameLoop loop, CancellationToken cancel) =>
{
    if (!http.Request.HasFormContentType)
        return Results.BadRequest("Ожидаются параметры локальной сессии.");
    var form = await http.Request.ReadFormAsync(cancel);
    return await Issue(loop, new JoinRequest
    {
        resumeToken = form["resumeToken"].ToString(), matchId = form["matchId"].ToString(), preset = form["preset"].ToString(),
        seed = int.TryParse(form["seed"].ToString(), out int seed) ? seed : 0,
        spectator = string.Equals(form["spectator"].ToString(), "true", StringComparison.OrdinalIgnoreCase)
    }, null, cancel);
});
app.MapPost("/api/v1/matches", (MatchRequest request, GameLoop loop, CancellationToken cancel)
    => Issue(loop, new JoinRequest { seed = request.Seed, preset = request.Preset }, request.Deck, cancel));
app.MapPost("/api/v1/matches/{id}/join-ticket", (string id, JoinRequest request, GameLoop loop, CancellationToken cancel) =>
{
    request.matchId = id;
    return Issue(loop, request, null, cancel);
});
app.MapGet("/api/v1/content/manifests/{id}", (string id) => content.Manifest(id) is { } pack
    ? Results.Bytes(pack.ManifestBytes, "application/json") : Results.NotFound());
app.MapGet("/api/v1/content/blobs/{hash}", (string hash) => content.Blob(hash) is { } bytes
    ? Results.Bytes(bytes, "application/octet-stream") : Results.NotFound());
app.MapGet("/api/v1/matches/{id}/result", async (HttpContext http, string id, GameLoop loop, CancellationToken cancel) =>
{
    string auth = http.Request.Headers.Authorization.ToString();
    if (!auth.StartsWith("Bearer ", StringComparison.Ordinal))
        return Results.Unauthorized();
    var result = await loop.ResultAsync(id, auth[7..], cancel);
    return result is null ? Results.NotFound() : Results.Ok(result);
});

await app.RunAsync();

async Task<IResult> Issue(GameLoop loop, JoinRequest request, string[]? deck, CancellationToken cancel)
{
    try
    {
        var pack = string.IsNullOrEmpty(request.resumeToken) && !request.spectator
            ? content.Refresh(app.Logger) : content.Active;
        return Results.Ok(await loop.IssueAsync(request, pack, deck, cancel));
    }
    catch (InvalidOperationException error)
    {
        return Results.Text(error.Message, statusCode: 409);
    }
}

internal sealed record MatchRequest(int Seed, string? Preset, string[]? Deck);
