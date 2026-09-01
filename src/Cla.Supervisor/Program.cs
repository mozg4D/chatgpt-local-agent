using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Cla.Shared;
using Cla.Supervisor;

var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.ClearProviders();
builder.WebHost.UseUrls($"http://127.0.0.1:{ClaConstants.SupervisorPort}");
var app = builder.Build();

var paths = new AppPaths();
paths.EnsureAll();
var log = new SimpleLog(paths.SupervisorLogPath);
log.Info($"Supervisor starting pid={Environment.ProcessId} protocol=3.");
using var instanceLock = new FileStream(paths.SupervisorLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
var control = new ControlStateStore(paths);
var sessions = new SessionManager();
var heartbeat = new HeartbeatState();
var orchestration = new OrchestrationServices(paths);
var browserCommands = orchestration.BrowserCommands;
var workSessions = orchestration.WorkSessions;
var worker = new WorkerHost(paths, log);
var coordinator = new SupervisorCoordinator(control, worker);
using var consoleViewCts = new CancellationTokenSource();
var consoleView = new ConsoleTaskView(worker, Path.Combine(AppContext.BaseDirectory, "extension"));
var consoleViewTask = consoleView.RunAsync(consoleViewCts.Token);
app.Lifetime.ApplicationStopping.Register(() =>
{
    consoleViewCts.Cancel();
    try { consoleViewTask.GetAwaiter().GetResult(); } catch { }
    coordinator.StopAsync().GetAwaiter().GetResult();
});

bool GoodOrigin(HttpContext c) => string.Equals(c.Request.Headers["Origin"], ClaConstants.ExtensionOrigin, StringComparison.Ordinal);
bool Auth(HttpContext c)
{
    // Origin is a CORS/browser signal, not the authentication primitive.
    // Chrome extension GET requests may omit Origin even though POST/session requests include it.
    // The unguessable session token is authoritative after issuance. If an Origin header is
    // present, still require it to be the fixed extension origin as defense in depth.
    var origin = c.Request.Headers["Origin"].ToString();
    return sessions.Validate(c.Request.Headers["X-CLA-Session"]) &&
           (string.IsNullOrWhiteSpace(origin) || GoodOrigin(c));
}
IResult Deny() => Results.Json(new { error = "unauthorized" }, statusCode: 401);
IResult Disarmed() => Results.Json(new { error = "DISARMED" }, statusCode: 409);
IResult WorkerOffline(string? message = null) => Results.Json(new { error = "WORKER_OFFLINE", message }, statusCode: 503);
void Cors(HttpContext c)
{
    if (!GoodOrigin(c)) return;
    c.Response.Headers["Access-Control-Allow-Origin"] = ClaConstants.ExtensionOrigin;
    c.Response.Headers["Vary"] = "Origin";
    c.Response.Headers["Access-Control-Allow-Headers"] = "Content-Type, X-CLA-Session";
    c.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
}

async Task<IResult> ProxyWorkerJson(Func<Task<HttpResponseMessage>> send, CancellationToken ct)
{
    try
    {
        using var response = await send();
        var text = await response.Content.ReadAsStringAsync(ct);
        var contentType = response.Content.Headers.ContentType?.ToString();
        return Results.Text(text, string.IsNullOrWhiteSpace(contentType) ? "application/json" : contentType, Encoding.UTF8, (int)response.StatusCode);
    }
    catch (HttpRequestException ex) { return WorkerOffline(ex.Message); }
    catch (InvalidOperationException ex) { return WorkerOffline(ex.Message); }
    catch (TaskCanceledException ex) when (!ct.IsCancellationRequested) { return WorkerOffline(ex.Message); }
}

async Task<IResult> ProxyWorkerRaw(Func<Task<HttpResponseMessage>> send, CancellationToken ct)
{
    try
    {
        using var response = await send();
        var text = await response.Content.ReadAsStringAsync(ct);
        return Results.Text(text, "application/json; charset=utf-8", Encoding.UTF8, (int)response.StatusCode);
    }
    catch (HttpRequestException ex) { return WorkerOffline(ex.Message); }
    catch (InvalidOperationException ex) { return WorkerOffline(ex.Message); }
    catch (TaskCanceledException ex) when (!ct.IsCancellationRequested) { return WorkerOffline(ex.Message); }
}

app.Use(async (ctx, next) =>
{
    Cors(ctx);
    if (ctx.Request.Method == "OPTIONS") { ctx.Response.StatusCode = 204; return; }
    await next();
});

app.MapGet("/health", () => Results.Ok(new
{
    ok = true,
    protocol = 3,
    armed = coordinator.Armed,
    worker = worker.IsRunning,
    version = ClaConstants.Version,
    extension = heartbeat.Snapshot()
}));

app.MapPost("/api/v3/session", (HttpContext c) =>
    GoodOrigin(c) ? Results.Ok(new { token = sessions.Issue(), expires_in_seconds = 43200 }) : Deny());

app.MapPost("/api/v3/heartbeat", (HttpContext c, HeartbeatRequest req) =>
{
    if (!Auth(c)) return Deny();
    heartbeat.Touch(req.url);
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/v3/arm", async (HttpContext c, ArmRequest req, CancellationToken ct) =>
{
    if (!Auth(c)) return Deny();
    try
    {
        var state = await coordinator.SetArmedAsync(req.armed, ct);
        log.Info($"ARM requested={req.armed} armed={state.Armed} worker={state.Worker}");
        return Results.Ok(new { armed = state.Armed, worker = state.Worker });
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
    catch (Exception ex) { log.Error($"ARM_FAILED: {ex.Message}"); return Results.Json(new { error = "ARM_FAILED", message = ex.Message, armed = coordinator.Armed, worker = worker.IsRunning }, statusCode: 503); }
});

app.MapPost("/api/v3/stop", async (HttpContext c) =>
{
    if (!Auth(c)) return Deny();
    try
    {
        await coordinator.StopAsync(); // deliberately independent of client cancellation
        log.Info("STOP completed; agent disarmed.");
        return Results.Ok(new { ok = true, armed = false, worker = worker.IsRunning });
    }
    catch (Exception ex)
    {
        // State was persisted DISARMED before the kill attempt. Never report a failed hard stop as success.
        log.Error($"STOP_FAILED: {ex.Message}");
        return Results.Json(new { error = "STOP_FAILED", message = ex.Message, armed = false, worker = worker.IsRunning }, statusCode: 500);
    }
});

app.MapGet("/api/v3/status", async (HttpContext c, CancellationToken ct) =>
{
    if (!Auth(c)) return Deny();
    object? workerStatus = null;
    string? workerError = null;
    if (coordinator.Armed)
    {
        try
        {
            if (await coordinator.EnsureWorkerIfArmedAsync(ct))
            {
                using var response = await worker.SendAsync(HttpMethod.Get, "/internal/v3/status", null, ct);
                if (response.IsSuccessStatusCode) workerStatus = await response.Content.ReadFromJsonAsync<object>(cancellationToken: ct);
                else workerError = $"worker status HTTP {(int)response.StatusCode}";
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { workerError = ex.Message; }
    }
    return Results.Ok(new { armed = coordinator.Armed, worker = workerStatus, worker_error = workerError, extension = heartbeat.Snapshot() });
});

// Browser/session control plane. The extension is the only component allowed to execute these
// commands against Chrome; the worker only creates durable commands through work capabilities.
app.MapGet("/api/v3/browser/commands/pending", (HttpContext c, int? limit) =>
    Auth(c) ? Results.Ok(browserCommands.Pending(limit ?? 16)) : Deny());

app.MapPost("/api/v3/browser/commands/{id}/claim", (HttpContext c, string id, BrowserCommandClaim req) =>
{
    if (!Auth(c)) return Deny();
    try
    {
        var command = browserCommands.Claim(id, req.session_id, req.tab_id, req.conversation_url);
        return command is null ? Results.Json(new { error = "COMMAND_UNAVAILABLE" }, statusCode: 409) : Results.Ok(command);
    }
    catch (ProtocolException ex) { return Results.Json(new { error = ex.Code, message = ex.Message }, statusCode: 400); }
});

app.MapPost("/api/v3/browser/commands/{id}/bind", (HttpContext c, string id, BrowserCommandBind req) =>
{
    if (!Auth(c)) return Deny();
    try
    {
        var command = browserCommands.Bind(id, req.session_id, req.tab_id, req.conversation_url);
        return command is null ? Results.Json(new { error = "COMMAND_UNAVAILABLE" }, statusCode: 409) : Results.Ok(command);
    }
    catch (ProtocolException ex) { return Results.Json(new { error = ex.Code, message = ex.Message }, statusCode: 400); }
});

app.MapPost("/api/v3/browser/commands/{id}/complete", (HttpContext c, string id, BrowserCommandComplete req) =>
{
    if (!Auth(c)) return Deny();
    try
    {
        var command = browserCommands.Complete(id, req.session_id, req.result, req.tab_id, req.conversation_url);
        if (command is not null && command.WorkId is not null) workSessions.MarkFromCommand(command, req.work_state ?? (command.Type == "work.close" ? "CLOSED" : "RUNNING"));
        return command is null ? Results.Json(new { error = "COMMAND_UNAVAILABLE" }, statusCode: 409) : Results.Ok(command);
    }
    catch (ProtocolException ex) { return Results.Json(new { error = ex.Code, message = ex.Message }, statusCode: 400); }
});

app.MapPost("/api/v3/browser/commands/{id}/fail", (HttpContext c, string id, BrowserCommandFail req) =>
{
    if (!Auth(c)) return Deny();
    try
    {
        var command = browserCommands.Fail(id, req.session_id, req.error ?? "Browser command failed.", req.retryable);
        if (command is not null && command.WorkId is not null) workSessions.MarkFromCommand(command, req.retryable ? "UNKNOWN" : "FAILED", req.error);
        return command is null ? Results.Json(new { error = "COMMAND_UNAVAILABLE" }, statusCode: 409) : Results.Ok(command);
    }
    catch (ProtocolException ex) { return Results.Json(new { error = ex.Code, message = ex.Message }, statusCode: 400); }
});

app.MapPost("/api/v3/browser/commands/reconcile", (HttpContext c, BrowserCommandReconcile req) =>
{
    if (!Auth(c)) return Deny();
    try { return Results.Ok(new { ok = true, interrupted = browserCommands.ReconcileForSession(req.session_id) }); }
    catch (ProtocolException ex) { return Results.Json(new { error = ex.Code, message = ex.Message }, statusCode: 400); }
});

app.MapGet("/api/v3/work", (HttpContext c) => Auth(c) ? Results.Ok(workSessions.Snapshot()) : Deny());
app.MapGet("/api/v3/work/{id}", (HttpContext c, string id) =>
{
    if (!Auth(c)) return Deny(); var work = workSessions.Get(id); return work is null ? Results.NotFound() : Results.Ok(work);
});

app.MapPost("/api/v3/work/{id}/report", (HttpContext c, string id, WorkReport req) =>
{
    if (!Auth(c)) return Deny();
    var work = workSessions.Report(id, req.state, req.tab_id, req.conversation_url, req.result_path, req.error);
    return work is null ? Results.NotFound() : Results.Ok(work);
});

app.MapPost("/api/v3/work/files/read", (HttpContext c, WorkFileRead req) =>
{
    if (!Auth(c)) return Deny();
    var work = workSessions.Get(req.work_id);
    if (work is null || !work.HandoffFiles.Contains(req.path, StringComparer.OrdinalIgnoreCase)) return Results.Json(new { error = "FILE_NOT_AUTHORIZED" }, statusCode: 403);
    try
    {
        var path = Path.GetFullPath(req.path); var info = new FileInfo(path);
        if (!info.Exists) return Results.NotFound(); if (info.Length > 16 * 1024 * 1024) return Results.Json(new { error = "FILE_TOO_LARGE" }, statusCode: 413);
        var bytes = File.ReadAllBytes(path); return Results.Ok(new { name = info.Name, mime = "application/octet-stream", size_bytes = bytes.LongLength, content_base64 = Convert.ToBase64String(bytes) });
    }
    catch (IOException ex) { return Results.Json(new { error = "FILE_READ_FAILED", message = ex.Message }, statusCode: 400); }
    catch (UnauthorizedAccessException ex) { return Results.Json(new { error = "FILE_READ_FAILED", message = ex.Message }, statusCode: 403); }
});

app.MapPost("/api/v3/jobs/download-complete", async (HttpContext c, DownloadComplete req, CancellationToken ct) =>
{
    if (!Auth(c)) return Deny();
    if (!await coordinator.EnsureWorkerIfArmedAsync(ct)) return Disarmed();
    return await ProxyWorkerJson(() => worker.PostJsonAsync("/internal/v3/jobs", req, ct), ct);
});

app.MapPost("/api/v3/jobs/{id}/cancel", async (HttpContext c, string id, CancellationToken ct) =>
{
    if (!Auth(c)) return Deny();
    if (!await coordinator.EnsureWorkerIfArmedAsync(ct)) return Disarmed();
    return await ProxyWorkerJson(() => worker.PostJsonAsync($"/internal/v3/jobs/{Uri.EscapeDataString(id)}/cancel", new { }, ct), ct);
});

app.MapGet("/api/v3/results/deliverable", async (HttpContext c, CancellationToken ct) =>
{
    if (!Auth(c)) return Deny();
    if (!coordinator.Armed) return Results.Ok(Array.Empty<object>());
    if (!await coordinator.EnsureWorkerIfArmedAsync(ct)) return Results.Ok(Array.Empty<object>());
    return await ProxyWorkerJson(() => worker.SendAsync(HttpMethod.Get, "/internal/v3/results/deliverable", null, ct), ct);
});

app.MapPost("/api/v3/results/{id}/claim", async (HttpContext c, string id, DeliveryClaim req, CancellationToken ct) =>
{
    if (!Auth(c)) return Deny();
    if (!await coordinator.EnsureWorkerIfArmedAsync(ct)) return WorkerOffline("Agent is disarmed.");
    return await ProxyWorkerJson(() => worker.PostJsonAsync($"/internal/v3/results/{Uri.EscapeDataString(id)}/claim", req, ct), ct);
});

app.MapGet("/api/v3/results/{id}", async (HttpContext c, string id, CancellationToken ct) =>
{
    if (!Auth(c)) return Deny();
    if (!await coordinator.EnsureWorkerIfArmedAsync(ct)) return WorkerOffline("Agent is disarmed.");
    return await ProxyWorkerJson(() => worker.SendAsync(HttpMethod.Get, $"/internal/v3/results/{Uri.EscapeDataString(id)}", null, ct), ct);
});

app.MapGet("/api/v3/results/{id}/raw", async (HttpContext c, string id, CancellationToken ct) =>
{
    if (!Auth(c)) return Deny();
    if (!await coordinator.EnsureWorkerIfArmedAsync(ct)) return WorkerOffline("Agent is disarmed.");
    return await ProxyWorkerRaw(() => worker.SendAsync(HttpMethod.Get, $"/internal/v3/results/{Uri.EscapeDataString(id)}/raw", null, ct), ct);
});

app.MapPost("/api/v3/results/{id}/ack", async (HttpContext c, string id, DeliveryAck req, CancellationToken ct) =>
{
    if (!Auth(c)) return Deny();
    if (!await coordinator.EnsureWorkerIfArmedAsync(ct)) return WorkerOffline("Agent is disarmed.");
    return await ProxyWorkerJson(() => worker.PostJsonAsync($"/internal/v3/results/{Uri.EscapeDataString(id)}/ack", req, ct), ct);
});

app.MapPost("/api/v3/results/{id}/release", async (HttpContext c, string id, DeliveryRelease req, CancellationToken ct) =>
{
    if (!Auth(c)) return Deny();
    if (!await coordinator.EnsureWorkerIfArmedAsync(ct)) return WorkerOffline("Agent is disarmed.");
    return await ProxyWorkerJson(() => worker.PostJsonAsync($"/internal/v3/results/{Uri.EscapeDataString(id)}/release", req, ct), ct);
});

await app.RunAsync();

record HeartbeatRequest(string? url);
record ArmRequest(bool armed);
record DownloadComplete(string job_id, long download_id, string path, string? chat_identity);
record DeliveryClaim(string session_id, long lease_ms);
record DeliveryAck(string session_id, bool visible_proof);
record DeliveryRelease(string session_id);
record BrowserCommandClaim(string session_id, int? tab_id, string? conversation_url);
record BrowserCommandBind(string session_id, int? tab_id, string? conversation_url);
record BrowserCommandComplete(string session_id, JsonElement? result, int? tab_id, string? conversation_url, string? work_state);
record BrowserCommandFail(string session_id, string? error, bool retryable);
record BrowserCommandReconcile(string session_id);
record WorkReport(string state, int? tab_id, string? conversation_url, string? result_path, string? error);
record WorkFileRead(string work_id, string path);
