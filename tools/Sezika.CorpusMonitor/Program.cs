using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;

if (args is ["check"])
{
    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    ProgressChecks.Run(limit.Token);
    return;
}
if (args is ["check-input", var fixture])
{
    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
    Collector.Check(fixture, limit.Token);
    return;
}
if (args is ["check-series", var mirror, var config])
{
    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
    var binding = SeriesBinding.Load(config, mirror, replay: true, limit.Token);
    Collector.CheckSeries(mirror, binding, limit.Token);
    return;
}
if (args is ["collect", var root, var destination, ..] && args.Length <= 4)
{
    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
    var binding = args.Length == 4 ? SeriesBinding.Load(args[3], root, replay: false, limit.Token) : SeriesBinding.Original;
    var host = Host.CreateApplicationBuilder();
    host.Services.AddHostedService(_ => new Collector(root, destination, binding));
    await host.Build().RunAsync();
    return;
}
if (args is not ["serve", var status, var port] || port is not ("15837" or "15838"))
    throw new ArgumentException("check | check-input root | check-series root config.json | collect root status [config.json] | serve status 15837|15838");

var builder = WebApplication.CreateBuilder();
builder.WebHost.UseUrls("http://127.0.0.1:" + port);
builder.WebHost.ConfigureKestrel(o => o.AddServerHeader = false);
builder.Configuration["TrainingStatusFile"] = status;
builder.Configuration["TrainingStartedUtc"] = "2026-12-18T08:37:45Z";
builder.Services.AddSingleton<HostTelemetry>();
builder.Services.AddHostedService(s => s.GetRequiredService<HostTelemetry>());
builder.Services.AddSingleton<TrainingTimeline>();
builder.Services.AddHostedService(s => s.GetRequiredService<TrainingTimeline>());
var app = builder.Build();
app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers.ContentSecurityPolicy =
        "default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
    await next(context);
});
TrainingStatus? Read()
{
    try
    {
        using var input = new FileStream(status, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (input.Length is <= 0 or > 65536) return null;
        var data = JsonSerializer.Deserialize(input, MonitorJson.Default.TrainingStatus);
        if (data is null || data.Global != 1_824_090 || data.Records != data.Updates * 8 ||
            data.Recent is not { Length: <= 120 } || data.Updates < data.Saved || data.Saved < data.Verified) return null;
        return data.Fresh(DateTimeOffset.UtcNow);
    }
    catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
}
// The existing TCP forwarder preserves the old bookmark and all relative API paths.
void Routes(string prefix)
{
    app.MapGet(prefix + "/", (HostTelemetry telemetry, int? points) =>
    {
        var data = Read();
        return Results.Content(Board.Render(data, telemetry.Read(2).Samples.LastOrDefault(), points),
            "text/html; charset=utf-8", statusCode: data == null ? 503 : 200);
    });
    app.MapGet(prefix + "/status", () => Read() is { } data
        ? Results.Json(data, MonitorJson.Default.TrainingStatus) : Results.StatusCode(503));
    app.MapGet(prefix + "/telemetry", (HostTelemetry telemetry, int? minutes) =>
        Results.Json(telemetry.Read(minutes ?? 60), HostTelemetryJson.Default.HostTelemetryResponse));
    app.MapGet(prefix + "/training-history", (TrainingTimeline timeline, int? minutes) =>
        Results.Json(timeline.Read(minutes ?? 60), TrainingTimelineJson.Default.TrainingTimelineResponse));
}
Routes("");
Routes("/sezika-training");
await app.RunAsync();

internal sealed record TrainingStatus(string State, DateTimeOffset UpdatedUtc, long Updates, long Saved, long Verified,
    long Goal, long Global, long Records, long TotalRecords, long StageStart, long StageEnd, int Attempt,
    double? Rate, double? Loss, int? Tokens, double? ElapsedSeconds, int? HealthMs, long? FreeGiB,
    Sample[] Recent, Quality? Development)
{
    public string Version => "v5";
    public int BatchSize => 8;

    public TrainingStatus Fresh(DateTimeOffset now) =>
        State is not ("complete" or "stopped" or "failed" or "unavailable") &&
        (UpdatedUtc < now.AddSeconds(-90) || UpdatedUtc > now.AddSeconds(5))
        ? this with { State = "stale", Rate = null, HealthMs = null } : this;

    internal static TrainingStatus Create(Snapshot snapshot, Quality? quality)
    {
        var last = snapshot.Recent.LastOrDefault();
        var state = snapshot.State switch { "running" => "training", "completed" => "complete", _ => snapshot.State };
        return new(state, snapshot.UpdatedUtc, snapshot.Updates, snapshot.Saved, snapshot.Verified,
            1_824_090, 1_824_090, snapshot.Updates * 8, 14_592_720, snapshot.StageStart, snapshot.StageEnd,
            snapshot.Stage, snapshot.Rate, last?.Loss, last?.Tokens, last?.Seconds,
            snapshot.HealthMs, snapshot.FreeGiB, snapshot.Recent, quality);
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(TrainingStatus))]
internal sealed partial class MonitorJson : JsonSerializerContext;
