using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;

namespace Cla.Shared;

public sealed class WorkerEngine : IAsyncDisposable
{
    public const long MaxJobBytes = 67_108_864;
    public static readonly HashSet<string> AllStatuses = ["RECEIVED","VALIDATED","RUNNING","COMPLETED","FAILED","TIMED_OUT","CANCELLED","INTERRUPTED"];
    public static bool IsTerminal(string s) => s is "COMPLETED" or "FAILED" or "TIMED_OUT" or "CANCELLED" or "INTERRUPTED";

    private readonly AppPaths _paths;
    private readonly JournalLedger _ledger;
    private readonly ResultStore _results;
    private readonly CapabilityRegistry _registry;
    private readonly OrchestrationServices _services;
    private readonly Channel<(JobSpec Job, string Sha)> _queue = Channel.CreateBounded<(JobSpec,string)>(new BoundedChannelOptions(ClaConstants.ExecutionQueueCapacity)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.Wait,
        AllowSynchronousContinuations = false
    });
    private readonly SemaphoreSlim _admission = new(ClaConstants.ExecutionQueueCapacity, ClaConstants.ExecutionQueueCapacity);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _active = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _cancelLatch = new(StringComparer.Ordinal);
    private readonly Task _loop;
    private readonly Action<Exception>? _fatalHandler;
    private readonly Action<string>? _trace;
    private volatile string? _currentJobId;

    public WorkerEngine(AppPaths paths, CapabilityRegistry? registry = null, Action<Exception>? fatalHandler = null, Action<string>? trace = null)
    {
        _paths = paths; _paths.EnsureAll(); _services = new OrchestrationServices(paths); _registry = registry ?? new CapabilityRegistry(_services); _fatalHandler = fatalHandler; _trace = trace; _ledger = new(paths.LedgerPath); _results = new(paths);
        CleanupSpool();
        RecoverStartup();
        _loop = Task.Run(ProcessLoopAsync);
    }

    public JournalLedger Ledger => _ledger;
    public string? CurrentJobId => _currentJobId;
    public WorkerRuntimeStatus RuntimeStatus()
    {
        var id=_currentJobId;
        if(id is null) return new WorkerRuntimeStatus(null,null,null,null,null,null,null);
        var r=_ledger.Get(id);
        return r is null ? new WorkerRuntimeStatus(id,null,null,null,null,null,null) : new WorkerRuntimeStatus(id,r.Status,r.CurrentAction,r.TotalActions,r.CurrentActionId,r.Timestamps.StartedAt,r.Title);
    }

    public async Task<object> SubmitDownloadedJobAsync(string jobId, string path, string? chatIdentity, CancellationToken ct = default)
    {
        // Admission happens before touching the source file or durable identity. A saturated worker
        // therefore returns retryable backpressure instead of stranding a VALIDATED job behind a full queue.
        if (!await _admission.WaitAsync(0, ct)) throw new WorkerBusyException();
        var slotOwnedBySubmit = true;
        JobSnapshot? snapshot = null;
        try
        {
            if (chatIdentity is { Length: > 1024 }) throw new ProtocolException("CHAT_IDENTITY_TOO_LONG", "chat_identity must be at most 1024 characters");
            var fileId = ProtocolValidator.ExtractJobIdFromFilename(path);
            if (!string.Equals(fileId, jobId, StringComparison.Ordinal)) throw new ProtocolException("JOB_ID_MISMATCH", "API job_id differs from filename");
            snapshot = await SnapshotIncomingJobAsync(path, jobId, ct);
            var sha = snapshot.Sha256;
            ClaimResult claim;
            try
            {
                // Identity is durably claimed before parsing/validation. This makes RECEIVED the real first ledger state.
                claim = await _ledger.ClaimAsync(jobId, sha, chatIdentity, 0, ct);
            }
            catch
            {
                snapshot.Delete(); snapshot = null;
                throw;
            }
            if (claim.Disposition == ClaimDisposition.Duplicate) { snapshot.Delete(); snapshot=null; Trace($"JOB {jobId} DUPLICATE status={claim.Record.Status}"); return new { disposition = "duplicate", job_id = jobId, status = claim.Record.Status }; }
            if (claim.Disposition == ClaimDisposition.Conflict) { snapshot.Delete(); snapshot=null; Trace($"JOB {jobId} JOB_ID_CONFLICT"); throw new JobConflictException(jobId); }
            Trace($"JOB {jobId} RECEIVED sha={sha[..12]}");
            JobSpec job;
            try
            {
                var bytes = await File.ReadAllBytesAsync(snapshot.Path, CancellationToken.None);
                job = ProtocolValidator.ParseAndValidate(bytes, jobId, _registry);
            }
            catch (ProtocolException validationError)
            {
                snapshot.Delete(); snapshot=null;
                await CommitTerminalAsync(claim.Record, "FAILED", $"Validation failed: {validationError.Message}", new ErrorInfo { Code = validationError.Code, Message = validationError.Message, Phase = "validation" }, [], CancellationToken.None);
                _cancelLatch.TryRemove(jobId, out _);
                return new { disposition = "accepted", job_id = jobId, status = "FAILED" };
            }
            catch (Exception validationError)
            {
                // Once RECEIVED has been durably claimed, no validation-path exception may strand the
                // identity in a nonterminal state. This is a validation failure, never permission to retry
                // the same identity from action 1.
                snapshot.Delete(); snapshot=null;
                var message = $"Unexpected validation error: {validationError.Message}";
                await CommitTerminalAsync(claim.Record, "FAILED", message, new ErrorInfo { Code = "VALIDATION_EXCEPTION", Message = message, Phase = "validation" }, [], CancellationToken.None);
                _cancelLatch.TryRemove(jobId, out _);
                return new { disposition = "accepted", job_id = jobId, status = "FAILED" };
            }
            snapshot.Delete(); snapshot=null;
            try
            {
                var title = JobTitle(job);
                await _ledger.MutateAsync(jobId, r => { r.Status = "VALIDATED"; r.TotalActions = job.Actions.Count; r.Title = title; }, CancellationToken.None);
                await _queue.Writer.WriteAsync((job, sha), CancellationToken.None);
                slotOwnedBySubmit = false; // ProcessLoop owns/release this slot from now on.
            }
            catch (Exception ex)
            {
                // A post-claim persistence/orchestration failure is not safe to paper over with HTTP retry:
                // request a worker restart so startup recovery resolves the durable nonterminal state.
                _fatalHandler?.Invoke(ex);
                throw;
            }
            return new { disposition = "accepted", job_id = jobId, status = "VALIDATED", title = JobTitle(job) };
        }
        finally
        {
            snapshot?.Delete();
            if (slotOwnedBySubmit) _admission.Release();
        }
    }

    public async Task<bool> CancelAsync(string jobId, CancellationToken ct = default)
    {
        var rec = _ledger.Get(jobId); if (rec is null || IsTerminal(rec.Status)) return false;
        _cancelLatch[jobId] = 1;
        if (_active.TryGetValue(jobId, out var cts)) cts.Cancel();
        await Task.CompletedTask; return true;
    }

    public IReadOnlyList<object> Deliverable() => _ledger.Deliverable().Select(r => (object)new { job_id=r.JobId, title=r.Title, status=r.Status, result_filename=ProtocolValidator.ResultFilename(r.JobId), attempts=r.Delivery.Attempts, chat_identity=r.ChatIdentity }).ToList();
    public IReadOnlyList<object> RecentTasks(int limit = 32) => _ledger.Snapshot()
        .OrderByDescending(r => r.Timestamps.UpdatedAt).Take(Math.Clamp(limit, 1, 200))
        .Select(r => (object)new { job_id=r.JobId, title=r.Title ?? r.JobId, status=r.Status, current_action=r.CurrentAction, total_actions=r.TotalActions, action_id=r.CurrentActionId, received_at=r.Timestamps.ReceivedAt, started_at=r.Timestamps.StartedAt, finished_at=r.Timestamps.FinishedAt, updated_at=r.Timestamps.UpdatedAt, error=r.Error?.Code }).ToList();
    public Task<LedgerRecord?> ClaimDeliveryAsync(string id,string session,long leaseMs,CancellationToken ct=default){ValidateDeliverySession(session);return _ledger.ClaimDeliveryAsync(id,session,TimeSpan.FromMilliseconds(Math.Clamp(leaseMs,1000,3600000)),ct);}
    public Task<bool> AckDeliveryAsync(string id,string session,bool visible,CancellationToken ct=default){ValidateDeliverySession(session);return _ledger.AckDeliveryAsync(id,session,visible,ct);}
    public Task<bool> ReleaseDeliveryAsync(string id,string session,CancellationToken ct=default){ValidateDeliverySession(session);return _ledger.ReleaseDeliveryAsync(id,session,ct);}
    public LedgerRecord? GetRecord(string id)=>_ledger.Get(id);
    public string GetResultRaw(string id)
    {
        var record=_ledger.Get(id)??throw new KeyNotFoundException(id);
        if(!IsTerminal(record.Status))throw new InvalidOperationException("Result is not terminal.");
        var canonical=_paths.ResultPath(id);
        var parsed=File.Exists(canonical)?_results.TryReadValidated(canonical,id,record.Sha256):null;
        var valid=false;
        if(parsed is not null && parsed.Status==record.Status && record.ResultSha256 is not null && string.Equals(record.ResultPath,canonical,StringComparison.OrdinalIgnoreCase))
        {
            var hash=HashUtil.Sha256FileAsync(canonical).GetAwaiter().GetResult();
            valid=string.Equals(hash,record.ResultSha256,StringComparison.Ordinal);
        }
        if(!valid)
        {
            RepairTerminalResult(record);
            record=_ledger.Get(id)??throw new KeyNotFoundException(id);
            canonical=record.ResultPath??canonical;
        }
        if(!File.Exists(canonical))throw new FileNotFoundException("Result file missing",canonical);
        return _results.ReadRaw(canonical);
    }

    private async Task<JobSnapshot> SnapshotIncomingJobAsync(string source,string jobId,CancellationToken ct)
    {
        var tmp=Path.Combine(_paths.SpoolDir,$".incoming-{Guid.NewGuid():N}.tmp"); long total=0;
        using var hasher=System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        try
        {
            await using(var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,64*1024,FileOptions.Asynchronous|FileOptions.SequentialScan))
            {
                if(input.Length>MaxJobBytes)throw new ProtocolException("JOB_TOO_LARGE",$"Job file is {input.Length} bytes; maximum is {MaxJobBytes}.");
                await using(var output=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None,64*1024,FileOptions.Asynchronous|FileOptions.WriteThrough))
                {
                    var buffer=new byte[64*1024];
                    while(true)
                    {
                        var n=await input.ReadAsync(buffer,ct);if(n==0)break;total+=n;
                        if(total>MaxJobBytes)throw new ProtocolException("JOB_TOO_LARGE",$"Job file grew beyond maximum {MaxJobBytes} bytes while being acquired.");
                        hasher.AppendData(buffer,0,n);await output.WriteAsync(buffer.AsMemory(0,n),ct);
                    }
                    output.Flush(true);
                }
            }
            var sha=Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            // The snapshot is deliberately unique per HTTP ingest. Sharing a {jobId,sha}
            // spool path creates a delete/open race between concurrent duplicate submissions.
            // Dedupe belongs only to the durable ledger; each caller owns and deletes its own snapshot.
            return new JobSnapshot(tmp,sha,total);
        }
        catch{try{if(File.Exists(tmp))File.Delete(tmp);}catch{}throw;}
    }

    private async Task ProcessLoopAsync()
    {
        try
        {
            await foreach (var item in _queue.Reader.ReadAllAsync(_shutdown.Token))
            {
                try
                {
                    try { await ExecuteJobAsync(item.Job, item.Sha, _shutdown.Token); }
                    catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { break; }
                    catch (Exception ex)
                    {
                        // An unexpected orchestration/storage failure after a durable claim is not an
                        // ordinary action failure. Continuing with a live but half-broken queue can leave
                        // nonterminal jobs stuck indefinitely. Production uses FailFast here so supervisor
                        // restart recovery deterministically converts the durable state to INTERRUPTED.
                        Console.Error.WriteLine($"Fatal worker loop error for {item.Job.JobId}: {ex}");
                        _fatalHandler?.Invoke(ex);
                        throw;
                    }
                }
                finally { _admission.Release(); }
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
    }

    private async Task ExecuteJobAsync(JobSpec job, string sha, CancellationToken shutdown)
    {
        var initial = _ledger.Get(job.JobId); if (initial is null || IsTerminal(initial.Status)) return;
        Trace($"JOB {job.JobId} START actions={job.Actions.Count}");
        _currentJobId = job.JobId;
        using var jobCts = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        _active[job.JobId] = jobCts;
        var timeoutMs = job.TimeoutMs ?? ClaConstants.DefaultJobTimeoutMs;
        var deadline = initial.Timestamps.ReceivedAt.AddMilliseconds(timeoutMs);
        var remaining = deadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) jobCts.Cancel(); else jobCts.CancelAfter(remaining);
        var sw = Stopwatch.StartNew();
        var actionResults = new List<ActionResult>(); var allArtifacts = new List<ArtifactRef>();
        try
        {
            if (_cancelLatch.ContainsKey(job.JobId)) { await FinishCancelled("Cancelled before action 1."); return; }
            if (jobCts.IsCancellationRequested) { await FinishTimedOut(null,"Overall timeout expired before action 1."); return; }
            await _ledger.MutateAsync(job.JobId, r => { r.Status="VALIDATED"; r.Timestamps.StartedAt ??= DateTimeOffset.UtcNow; }, shutdown);
            for (var i=0;i<job.Actions.Count;i++)
            {
                var a=job.Actions[i];
                if (_cancelLatch.ContainsKey(job.JobId)) { await FinishCancelled($"Cancelled before action {i+1}."); return; }
                if (jobCts.IsCancellationRequested) { await FinishTimedOut(a.Id,$"Overall timeout expired before action {i+1}."); return; }
                await _ledger.MutateAsync(job.JobId,r=>{r.Status="RUNNING";r.CurrentAction=i;r.CurrentActionId=a.Id;r.Timestamps.StartedAt??=DateTimeOffset.UtcNow;},shutdown);
                if (jobCts.IsCancellationRequested) { await FinishTimedOut(a.Id,$"Overall timeout expired before executing action {i+1}."); return; }
                var asw=Stopwatch.StartNew();
                using var actionCts=CancellationTokenSource.CreateLinkedTokenSource(jobCts.Token);
                if(a.TimeoutMs is { } atm) actionCts.CancelAfter(TimeSpan.FromMilliseconds(atm));
                try
                {
                    var outcome=await _registry.ExecuteAsync(a,new CapabilityContext(_paths,job.JobId,_services),actionCts.Token);
                    asw.Stop(); actionResults.Add(new(){Id=a.Id,Type=a.Type,Status="COMPLETED",DurationMs=asw.ElapsedMilliseconds,Summary=outcome.Summary}); if(outcome.Artifacts is not null)allArtifacts.AddRange(outcome.Artifacts);
                }
                catch(OperationCanceledException cancelled)
                {
                    asw.Stop();
                    if(cancelled is CapabilityCancelledException capabilityCancelled) allArtifacts.AddRange(capabilityCancelled.Artifacts);
                    if(shutdown.IsCancellationRequested)throw; // leave non-terminal state; startup recovery will mark INTERRUPTED.
                    if(_cancelLatch.ContainsKey(job.JobId)){actionResults.Add(new(){Id=a.Id,Type=a.Type,Status="CANCELLED",DurationMs=asw.ElapsedMilliseconds,Summary="Cancelled."});await FinishCancelled("Job cancelled.");return;}
                    actionResults.Add(new(){Id=a.Id,Type=a.Type,Status="TIMED_OUT",DurationMs=asw.ElapsedMilliseconds,Summary="Timed out."});
                    await CommitTerminalAsync(_ledger.Get(job.JobId)!,"TIMED_OUT","Job or action timeout.",new(){Code="TIMEOUT",Message="Job or action timeout.",Phase="timeout",ActionId=a.Id},actionResults,shutdown,allArtifacts,sw.ElapsedMilliseconds);return;
                }
                catch(CapabilityException ex)
                {
                    asw.Stop(); allArtifacts.AddRange(ex.Artifacts); actionResults.Add(new(){Id=a.Id,Type=a.Type,Status="FAILED",DurationMs=asw.ElapsedMilliseconds,Error=new(){Code=ex.Code,Message=ex.Message,Phase="execution",ActionId=a.Id}});
                    await CommitTerminalAsync(_ledger.Get(job.JobId)!,"FAILED",$"Action {a.Id} failed.",new(){Code=ex.Code,Message=ex.Message,Phase="execution",ActionId=a.Id},actionResults,shutdown,allArtifacts,sw.ElapsedMilliseconds);return;
                }
                catch(Exception ex)
                {
                    asw.Stop(); actionResults.Add(new(){Id=a.Id,Type=a.Type,Status="FAILED",DurationMs=asw.ElapsedMilliseconds,Error=new(){Code="ACTION_EXCEPTION",Message=ex.Message,Phase="execution",ActionId=a.Id}});
                    await CommitTerminalAsync(_ledger.Get(job.JobId)!,"FAILED",$"Action {a.Id} failed.",new(){Code="ACTION_EXCEPTION",Message=ex.Message,Phase="execution",ActionId=a.Id},actionResults,shutdown,allArtifacts,sw.ElapsedMilliseconds);return;
                }
            }
            await CommitTerminalAsync(_ledger.Get(job.JobId)!,"COMPLETED",$"{job.Actions.Count} action(s) completed.",null,actionResults,shutdown,allArtifacts,sw.ElapsedMilliseconds);
        }
        finally { _active.TryRemove(job.JobId,out _); _cancelLatch.TryRemove(job.JobId,out _); _currentJobId=null; }

        async Task FinishCancelled(string summary) => await CommitTerminalAsync(_ledger.Get(job.JobId)!,"CANCELLED",summary,new(){Code="CANCELLED",Message=summary,Phase="cancel"},actionResults,shutdown,allArtifacts,sw.ElapsedMilliseconds);
        async Task FinishTimedOut(string? actionId,string summary) => await CommitTerminalAsync(_ledger.Get(job.JobId)!,"TIMED_OUT",summary,new(){Code="TIMEOUT",Message=summary,Phase="timeout",ActionId=actionId},actionResults,shutdown,allArtifacts,sw.ElapsedMilliseconds);
    }

    private async Task CommitTerminalAsync(LedgerRecord rec,string status,string summary,ErrorInfo? error,List<ActionResult> actionResults,CancellationToken ct,IReadOnlyList<ArtifactRef>? artifacts=null,long elapsedMs=0)
    {
        var now=DateTimeOffset.UtcNow;
        NormalizeError(error);
        foreach (var a in actionResults) { if (a.Summary is not null) a.Summary=Clip(a.Summary,2048); NormalizeError(a.Error); }
        var artifactList=artifacts?.ToList()??[]; foreach(var a in artifactList) a.Name=string.IsNullOrEmpty(a.Name)?"artifact":Clip(a.Name,255);
        var result=new ResultDocument{JobId=rec.JobId,JobSha256=rec.Sha256,Status=status,Timestamps=new(){ReceivedAt=rec.Timestamps.ReceivedAt,StartedAt=rec.Timestamps.StartedAt,FinishedAt=now},Summary=Clip(summary,4096),Actions=actionResults,Artifacts=artifactList,Error=error,Metadata=new(){["elapsed_ms"]=elapsedMs,["title"]=rec.Title}};
        var stored=_results.Write(result); // durable result FIRST
        await _ledger.MutateAsync(rec.JobId,r=>{r.Status=status;r.Timestamps.FinishedAt=now;r.ResultPath=stored.Path;r.ResultSha256=stored.Sha256;r.Error=error;r.Delivery.Status="PENDING";r.Delivery.SessionId=null;r.Delivery.LeaseExpiresAt=null;},ct);
        Trace($"JOB {rec.JobId} {status} elapsed_ms={elapsedMs}");
    }

    private static string JobTitle(JobSpec job)
    {
        if (job.Metadata.ValueKind == JsonValueKind.Object && job.Metadata.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String)
        {
            var value = (title.GetString() ?? "").Trim().Replace('\r', ' ').Replace('\n', ' ');
            if (value.Length > 120) value = value[..120];
            if (value.Length > 0) return value;
        }
        return job.JobId;
    }

    private static void ValidateDeliverySession(string session)
    {
        if (string.IsNullOrWhiteSpace(session) || session.Length > 256) throw new ProtocolException("BAD_DELIVERY_SESSION", "session_id must be 1..256 characters");
    }

    private static string Clip(string value,int max)=>value.Length<=max?value:value[..max];
    private static void NormalizeError(ErrorInfo? error)
    {
        if(error is null)return;
        error.Code=string.IsNullOrEmpty(error.Code)?"ERROR":Clip(error.Code,128);
        error.Message=string.IsNullOrEmpty(error.Message)?"Unspecified error.":Clip(error.Message,4096);
    }

    private void RecoverStartup()
    {
        // Terminal ledger state is authoritative and must never be replayed. If its small result
        // file is missing/corrupt, reconstruct a forensic result while preserving the terminal state.
        foreach (var rec in _ledger.Snapshot().Where(r => IsTerminal(r.Status))) RepairTerminalResult(rec);

        foreach(var rec in _ledger.Snapshot().Where(r=>!IsTerminal(r.Status)))
        {
            var candidate=_paths.ResultPath(rec.JobId);
            var result=File.Exists(candidate)?_results.TryReadValidated(candidate,rec.JobId,rec.Sha256):null;
            if(result is not null)
            {
                var sha=HashUtil.Sha256FileAsync(candidate).GetAwaiter().GetResult();
                _ledger.MutateAsync(rec.JobId,r=>{r.Status=result.Status;r.Timestamps.FinishedAt=result.Timestamps.FinishedAt;r.ResultPath=candidate;r.ResultSha256=sha;r.Error=result.Error;r.Delivery.Status="PENDING";r.Delivery.SessionId=null;r.Delivery.LeaseExpiresAt=null;}).GetAwaiter().GetResult();
                Trace($"JOB {rec.JobId} RECOVERED terminal={result.Status} from orphan result");
                continue;
            }
            var now=DateTimeOffset.UtcNow;
            var interrupted=new ResultDocument{JobId=rec.JobId,JobSha256=rec.Sha256,Status="INTERRUPTED",Timestamps=new(){ReceivedAt=rec.Timestamps.ReceivedAt,StartedAt=rec.Timestamps.StartedAt,FinishedAt=now},Summary="Worker restarted before terminal commit; job will not be replayed.",Artifacts=CollectRecoveryArtifacts(rec.JobId),Error=new(){Code="INTERRUPTED",Message="Worker restarted before terminal commit; explicit restart/resume semantics are required.",Phase="recovery"},Metadata=new(){["recovered_on_startup"]=true,["title"]=rec.Title}};
            var stored=_results.Write(interrupted);
            _ledger.MutateAsync(rec.JobId,r=>{r.Status="INTERRUPTED";r.Timestamps.FinishedAt=now;r.ResultPath=stored.Path;r.ResultSha256=stored.Sha256;r.Error=interrupted.Error;r.Delivery.Status="PENDING";r.Delivery.SessionId=null;r.Delivery.LeaseExpiresAt=null;}).GetAwaiter().GetResult();
            Trace($"JOB {rec.JobId} RECOVERED INTERRUPTED");
        }
    }

    private void RepairTerminalResult(LedgerRecord rec)
    {
        var canonical=_paths.ResultPath(rec.JobId);
        var parsed=File.Exists(canonical)?_results.TryReadValidated(canonical,rec.JobId,rec.Sha256):null;
        var valid=false;
        if(parsed is not null && parsed.Status==rec.Status)
        {
            var sha=HashUtil.Sha256FileAsync(canonical).GetAwaiter().GetResult();
            valid=rec.ResultSha256 is not null && string.Equals(sha,rec.ResultSha256,StringComparison.Ordinal) && string.Equals(rec.ResultPath,canonical,StringComparison.OrdinalIgnoreCase);
        }
        if(valid)return;

        var now=DateTimeOffset.UtcNow;
        var reconstructed=new ResultDocument
        {
            JobId=rec.JobId,JobSha256=rec.Sha256,Status=rec.Status,
            Timestamps=new(){ReceivedAt=rec.Timestamps.ReceivedAt,StartedAt=rec.Timestamps.StartedAt,FinishedAt=rec.Timestamps.FinishedAt??now},
            Summary=$"Terminal ledger state {rec.Status} was preserved, but the original result file was missing or invalid. Actions were NOT replayed.",
            Artifacts=CollectRecoveryArtifacts(rec.JobId),Error=rec.Error,
            Metadata=new(){["reconstructed_terminal_result"]=true,["actions_replayed"]=false,["title"]=rec.Title}
        };
        var stored=_results.Write(reconstructed);
        _ledger.MutateAsync(rec.JobId,r=>
        {
            r.ResultPath=stored.Path;r.ResultSha256=stored.Sha256;
            if(r.Delivery.Status is not ("DELIVERED" or "IN_FLIGHT")){r.Delivery.Status="PENDING";r.Delivery.SessionId=null;r.Delivery.LeaseExpiresAt=null;}
        }).GetAwaiter().GetResult();
    }

    private List<ArtifactRef> CollectRecoveryArtifacts(string jobId)
    {
        var dir=Path.Combine(_paths.ArtifactsDir,jobId);var list=new List<ArtifactRef>();if(!Directory.Exists(dir))return list;
        foreach(var path in Directory.EnumerateFiles(dir,"*",SearchOption.AllDirectories).Take(1000))
        {
            try{var fi=new FileInfo(path);list.Add(new(){Name=Clip(Path.GetFileName(path),255),Path=path,Mime="application/octet-stream",SizeBytes=fi.Length});}catch{}
        }
        return list;
    }

    private void CleanupSpool()
    {
        try{foreach(var path in Directory.EnumerateFiles(_paths.SpoolDir)){try{File.Delete(path);}catch{}}}catch{}
    }

    private void Trace(string message) { try { _trace?.Invoke(message); } catch { } }

    public async ValueTask DisposeAsync(){_shutdown.Cancel();_queue.Writer.TryComplete();try{await _loop;}catch{} _shutdown.Dispose();_admission.Dispose();foreach(var c in _active.Values)c.Dispose();}
}

sealed record JobSnapshot(string Path,string Sha256,long Length)
{
    public void Delete(){try{if(File.Exists(Path))File.Delete(Path);}catch{}}
}

public sealed class JobConflictException(string jobId) : Exception($"JOB_ID_CONFLICT: {jobId}") { public string JobId { get; } = jobId; }
public sealed class WorkerBusyException() : Exception("Worker execution queue is at its admission limit; retry later.");

public sealed record WorkerRuntimeStatus(string? JobId,string? Status,int? CurrentAction,int? TotalActions,string? ActionId,DateTimeOffset? StartedAt,string? Title);
