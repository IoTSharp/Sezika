using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Encodings.Web;

NativeTrainingRequest? nativeTraining = null;

if (args is ["full-worker", var fullRoot, var statusPath, var residentTemplate, var prepareTemplate,
    var predecessor, var bridgeUnit, .. var options])
{
    if (options.Length > 1 || options.Length == 1 && options[0] is not "--manage-fuhai-gpu-services")
        throw new ArgumentException("Unknown full-worker option.");
    using var stop = new ShutdownCancellation();
    return await new FullTrainingWorker(fullRoot, statusPath, residentTemplate, prepareTemplate, predecessor,
        bridgeUnit, options.Length == 1).RunAsync(stop.Token);
}

if (args is ["worker", var runRoot, var statusFile, var stage, var predecessorReceipt])
{
    using var stop = new ShutdownCancellation();
    return await new TrainingWorker(runRoot, statusFile, stage, predecessorReceipt).RunAsync(stop.Token);
}

if (args is ["windows-native-worker", var requestPath])
{
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, signal) =>
    {
        signal.Cancel = true;
        stop.Cancel();
    };
    return await NativeTrainingWorker.RunAsync(requestPath!, stop.Token);
}

if (args is ["windows-native-host", var hostRequestPath, .. var webArgs])
{
    using var admission = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    nativeTraining = await NativeTrainingWorker.LoadValidatedRequest(hostRequestPath, admission.Token);
    args = webArgs;
}

var builder = WebApplication.CreateBuilder(args);
var status = nativeTraining?.StatusFile ?? builder.Configuration["TrainingStatusFile"] ??
    throw new InvalidOperationException("TrainingStatusFile is required.");
if (nativeTraining is not null)
{
    builder.Configuration["TrainingStatusFile"] = status;
    builder.Configuration["TrainingTelemetryDirectory"] = Path.Combine(Path.GetDirectoryName(status)!, "telemetry");
    builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(210));
}
var trainingDisplayName = builder.Configuration["TrainingDisplayName"] ?? "福海 GPU 训练";
var trainingDisplaySubtitle = builder.Configuration["TrainingDisplaySubtitle"] ?? "RTX 4090 · 全参数训练";
var gpuDisplayName = builder.Configuration["GpuDisplayName"] ?? "RTX 4090";
builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);
builder.Services.AddSingleton<HostTelemetry>();
builder.Services.AddHostedService(services => services.GetRequiredService<HostTelemetry>());
builder.Services.AddSingleton<TrainingTimeline>();
builder.Services.AddHostedService(services => services.GetRequiredService<TrainingTimeline>());
if (nativeTraining is not null)
{
    builder.Services.AddSingleton(nativeTraining);
    builder.Services.AddSingleton<NativeTrainingHostedService>();
    builder.Services.AddHostedService(services => services.GetRequiredService<NativeTrainingHostedService>());
}
var app = builder.Build();
app.UsePathBase("/sezika-training");
app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers.ContentSecurityPolicy =
        "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
    await next(context);
});
var web = Path.Combine(AppContext.BaseDirectory, "wwwroot");
app.MapGet("/", () =>
{
    var html = File.ReadAllText(Path.Combine(web, "index.html"))
        .Replace("{{TRAINING_DISPLAY_NAME}}", HtmlEncoder.Default.Encode(trainingDisplayName), StringComparison.Ordinal)
        .Replace("{{TRAINING_DISPLAY_SUBTITLE}}", HtmlEncoder.Default.Encode(trainingDisplaySubtitle), StringComparison.Ordinal)
        .Replace("{{GPU_DISPLAY_NAME}}", HtmlEncoder.Default.Encode(gpuDisplayName), StringComparison.Ordinal);
    return Results.Content(html, "text/html; charset=utf-8");
});
app.MapGet("/board.css", () => Results.File(Path.Combine(web, "board.css"), "text/css; charset=utf-8"));
app.MapGet("/board.js", () => Results.File(Path.Combine(web, "board.js"), "text/javascript; charset=utf-8"));
app.MapGet("/telemetry", (HostTelemetry telemetry, int? minutes) =>
    Results.Json(telemetry.Read(minutes ?? 60), HostTelemetryJson.Default.HostTelemetryResponse));
app.MapGet("/training-history", (TrainingTimeline timeline, int? minutes) =>
    Results.Json(timeline.Read(minutes ?? 60), TrainingTimelineJson.Default.TrainingTimelineResponse));
app.MapGet("/status", async (CancellationToken token) =>
{
    if (nativeTraining is not null)
    {
        var current = app.Services.GetRequiredService<NativeTrainingHostedService>().Current;
        return current is null ? Results.StatusCode(503) : Results.Json(current, MonitorJson.Default.TrainingStatus);
    }
    try
    {
        await using var file = new FileStream(status, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.Length > 64 * 1024)
            return Results.StatusCode(503);
        var value = await JsonSerializer.DeserializeAsync(file, MonitorJson.Default.TrainingStatus, token);
        return value is null ? Results.StatusCode(503) : Results.Json(value, MonitorJson.Default.TrainingStatus);
    }
    catch (IOException) { return Results.StatusCode(503); }
    catch (JsonException) { return Results.StatusCode(503); }
});
await app.RunAsync();
return 0;

internal sealed record TrainingStatus(string State, DateTimeOffset UpdatedUtc, long Updates, long Saved,
    long Goal, long Global, int Attempt, double? Loss, int? Tokens, double? ElapsedSeconds,
    TrainingPoint[] Recent, string Services, ServiceReadback? ServiceReadback = null,
    long? Verified = null, DateTimeOffset? DeadlineUtc = null, long? StageEnd = null);
internal sealed record TrainingPoint(long Update, double Loss, int Tokens, double ElapsedSeconds);
internal sealed record ServiceReadback(string Hearon, string Tomur, string Translation, string Asr);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(TrainingStatus))]
internal sealed partial class MonitorJson : JsonSerializerContext;
