using System.Text.Json;
using Cla.Shared;

var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.ClearProviders();
builder.WebHost.UseUrls($"http://127.0.0.1:{ClaConstants.WorkerPort}");
var app = builder.Build();

var token = Environment.GetEnvironmentVariable("CLA_WORKER_TOKEN");
if (string.IsNullOrWhiteSpace(token) || token.Length < 32) throw new InvalidOperationException("CLA_WORKER_TOKEN is required.");
var paths = new AppPaths();
paths.EnsureAll();
var log = new SimpleLog(paths.WorkerLogPath);
log.Info($"Worker starting pid={Environment.ProcessId} protocol=3.");
using var instanceLock = new FileStream(paths.WorkerLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
var engine = new WorkerEngine(paths, fatalHandler: ex => { log.Error($"Fatal worker engine error: {ex}"); Environment.FailFast("Fatal worker engine error; restart recovery required.", ex); }, trace: log.Info);
app.Lifetime.ApplicationStopping.Register(() => engine.DisposeAsync().AsTask().GetAwaiter().GetResult());

bool Auth(HttpContext c) => string.Equals(c.Request.Headers["X-CLA-Worker-Token"], token, StringComparison.Ordinal);
IResult Unauthorized() => Results.Json(new { error = "unauthorized" }, statusCode: 401);

app.MapGet("/internal/v3/health", (HttpContext c) => Auth(c) ? Results.Ok(new { ok=true, protocol=3, pid=Environment.ProcessId }) : Unauthorized());
app.MapGet("/internal/v3/status", (HttpContext c) => Auth(c) ? Results.Ok(engine.RuntimeStatus()) : Unauthorized());
app.MapGet("/internal/v3/tasks/recent", (HttpContext c, int? limit) => Auth(c) ? Results.Ok(engine.RecentTasks(limit ?? 32)) : Unauthorized());

app.MapPost("/internal/v3/jobs", async (HttpContext c, JobSubmit req, CancellationToken ct) =>
{
    if (!Auth(c)) return Unauthorized();
    try { return Results.Ok(await engine.SubmitDownloadedJobAsync(req.job_id, req.path, req.chat_identity, ct)); }
    catch (JobConflictException ex) { return Results.Json(new { error="JOB_ID_CONFLICT", job_id=ex.JobId }, statusCode:409); }
    catch (WorkerBusyException ex) { return Results.Json(new { error="WORKER_BUSY", message=ex.Message }, statusCode:503); }
    catch (ProtocolException ex) { return Results.Json(new { error=ex.Code, message=ex.Message }, statusCode:400); }
    catch (FileNotFoundException ex) { return Results.Json(new { error="FILE_NOT_FOUND", message=ex.Message }, statusCode:400); }
});

app.MapPost("/internal/v3/jobs/{id}/cancel", async (HttpContext c, string id, CancellationToken ct) => Auth(c) ? Results.Ok(new { ok=await engine.CancelAsync(id,ct) }) : Unauthorized());
app.MapGet("/internal/v3/results/deliverable", (HttpContext c) => Auth(c) ? Results.Ok(engine.Deliverable()) : Unauthorized());
app.MapPost("/internal/v3/results/{id}/claim", async (HttpContext c,string id,DeliveryClaim req,CancellationToken ct) =>
{
    if(!Auth(c))return Unauthorized(); var r=await engine.ClaimDeliveryAsync(id,req.session_id,req.lease_ms,ct); return r is null?Results.Json(new{error="LEASE_UNAVAILABLE"},statusCode:409):Results.Ok(new{ok=true,job_id=id,status=r.Status,result_filename=ProtocolValidator.ResultFilename(id)});
});
app.MapGet("/internal/v3/results/{id}", (HttpContext c,string id) =>
{
    if(!Auth(c))return Unauthorized(); var r=engine.GetRecord(id); return r is null?Results.NotFound():Results.Ok(r);
});
app.MapGet("/internal/v3/results/{id}/raw", (HttpContext c,string id) =>
{
    if(!Auth(c))return Unauthorized(); try{return Results.Text(engine.GetResultRaw(id),"application/json; charset=utf-8");}catch(FileNotFoundException){return Results.NotFound();}catch(KeyNotFoundException){return Results.NotFound();}
});
app.MapPost("/internal/v3/results/{id}/ack", async (HttpContext c,string id,DeliveryAck req,CancellationToken ct) => Auth(c)?Results.Ok(new{ok=await engine.AckDeliveryAsync(id,req.session_id,req.visible_proof,ct)}):Unauthorized());
app.MapPost("/internal/v3/results/{id}/release", async (HttpContext c,string id,DeliveryRelease req,CancellationToken ct) => Auth(c)?Results.Ok(new{ok=await engine.ReleaseDeliveryAsync(id,req.session_id,ct)}):Unauthorized());

await app.RunAsync();

record JobSubmit(string job_id, string path, string? chat_identity);
record DeliveryClaim(string session_id, long lease_ms);
record DeliveryAck(string session_id, bool visible_proof);
record DeliveryRelease(string session_id);
