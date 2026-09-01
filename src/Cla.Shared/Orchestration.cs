using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cla.Shared;

/// <summary>
/// Durable, append-only state for browser commands. The supervisor and worker are separate
/// processes, so every mutation reloads the journal under a cross-process lock. This makes the
/// registry safe across supervisor/worker/extension restarts without introducing a database.
/// </summary>
public sealed class BrowserCommandStore
{
    private readonly DurableStateJournal<BrowserCommandRecord> _journal;

    public BrowserCommandStore(AppPaths paths) => _journal = new(paths.BrowserCommandsPath);

    public BrowserCommandRecord Create(string type, string idempotencyKey, string? workId, JsonElement payload)
    {
        if (string.IsNullOrWhiteSpace(type) || type.Length > 80) throw new ProtocolException("BAD_COMMAND_TYPE", "Browser command type must be 1..80 characters.");
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 256) throw new ProtocolException("BAD_IDEMPOTENCY_KEY", "idempotency_key must be 1..256 characters.");
        return _journal.Mutate(records =>
        {
            var existing = records.FirstOrDefault(x => string.Equals(x.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
            if (existing is not null) return (existing.Clone(), false);
            var now = DateTimeOffset.UtcNow;
            var record = new BrowserCommandRecord
            {
                CommandId = $"cmd-{Guid.NewGuid():N}", Type = type, IdempotencyKey = idempotencyKey,
                WorkId = workId, State = "QUEUED", Payload = payload.Clone(), CreatedAt = now, UpdatedAt = now
            };
            return (record, true);
        });
    }

    public IReadOnlyList<BrowserCommandRecord> Pending(int limit = 16)
    {
        var now = DateTimeOffset.UtcNow;
        return _journal.Snapshot()
            .Where(x => x.State is "QUEUED" or "INTERRUPTED" ||
                        x.State is "CLAIMED" or "RUNNING" && x.LeaseExpiresAt is not null && x.LeaseExpiresAt <= now)
            .OrderBy(x => x.CreatedAt).Take(Math.Clamp(limit, 1, 100)).Select(x => x.Clone()).ToList();
    }

    public BrowserCommandRecord? Get(string commandId) => _journal.Find(x => x.CommandId == commandId)?.Clone();

    public BrowserCommandRecord? Claim(string commandId, string sessionId, int? tabId = null, string? conversationUrl = null)
    {
        ValidateSession(sessionId);
        return _journal.Mutate(records =>
        {
            var current = records.FirstOrDefault(x => x.CommandId == commandId);
            if (current is null) return (null, false);
            var now = DateTimeOffset.UtcNow;
            var leaseAlive = current.LeaseExpiresAt is { } expiry && expiry > now;
            if (leaseAlive && !string.Equals(current.ClaimSessionId, sessionId, StringComparison.Ordinal)) return (null, false);
            if (current.State is not ("QUEUED" or "INTERRUPTED" or "CLAIMED" or "RUNNING")) return (null, false);
            var next = current.Clone();
            next.State = "CLAIMED"; next.ClaimSessionId = sessionId; next.LeaseExpiresAt = now.AddMinutes(5);
            next.Attempts++; next.UpdatedAt = now;
            if (tabId is not null) next.TabId = tabId;
            if (!string.IsNullOrWhiteSpace(conversationUrl)) next.ConversationUrl = Clip(conversationUrl!, 2048);
            return (next, true);
        });
    }

    public BrowserCommandRecord? Bind(string commandId, string sessionId, int? tabId, string? conversationUrl)
    {
        ValidateSession(sessionId);
        return _journal.Mutate(records =>
        {
            var current = records.FirstOrDefault(x => x.CommandId == commandId);
            if (current is null || !string.Equals(current.ClaimSessionId, sessionId, StringComparison.Ordinal)) return (null, false);
            var next = current.Clone(); next.TabId = tabId ?? next.TabId; next.ConversationUrl = string.IsNullOrWhiteSpace(conversationUrl) ? next.ConversationUrl : Clip(conversationUrl!, 2048); next.State = "RUNNING"; next.UpdatedAt = DateTimeOffset.UtcNow; return (next, true);
        });
    }

    public BrowserCommandRecord? Complete(string commandId, string sessionId, JsonElement? result = null, int? tabId = null, string? conversationUrl = null)
    {
        ValidateSession(sessionId);
        return _journal.Mutate(records =>
        {
            var current = records.FirstOrDefault(x => x.CommandId == commandId);
            if (current is null || !string.Equals(current.ClaimSessionId, sessionId, StringComparison.Ordinal)) return (null, false);
            var next = current.Clone(); next.State = "COMPLETED"; next.Result = result?.Clone(); next.ClaimSessionId = null; next.LeaseExpiresAt = null; next.UpdatedAt = DateTimeOffset.UtcNow;
            if (tabId is not null) next.TabId = tabId; if (!string.IsNullOrWhiteSpace(conversationUrl)) next.ConversationUrl = Clip(conversationUrl!, 2048);
            return (next, true);
        });
    }

    public BrowserCommandRecord? Fail(string commandId, string sessionId, string error, bool retryable)
    {
        ValidateSession(sessionId);
        return _journal.Mutate(records =>
        {
            var current = records.FirstOrDefault(x => x.CommandId == commandId);
            if (current is null || !string.Equals(current.ClaimSessionId, sessionId, StringComparison.Ordinal)) return (null, false);
            var next = current.Clone(); next.State = retryable ? "INTERRUPTED" : "FAILED"; next.Error = Clip(error, 4096); next.ClaimSessionId = null; next.LeaseExpiresAt = null; next.UpdatedAt = DateTimeOffset.UtcNow; return (next, true);
        });
    }

    public IReadOnlyList<BrowserCommandRecord> Snapshot() => _journal.Snapshot().Select(x => x.Clone()).ToList();

    public int ReconcileForSession(string sessionId)
    {
        ValidateSession(sessionId); var changed = 0; var now = DateTimeOffset.UtcNow;
        foreach (var current in _journal.Snapshot())
        {
            if (current.State is not ("CLAIMED" or "RUNNING") || string.Equals(current.ClaimSessionId, sessionId, StringComparison.Ordinal)) continue;
            var next = current.Clone(); next.State = "INTERRUPTED"; next.Error = "Extension session restarted before command completion; command is retryable."; next.ClaimSessionId = null; next.LeaseExpiresAt = null; next.UpdatedAt = now; _journal.Append(next); changed++;
        }
        return changed;
    }

    private static void ValidateSession(string sessionId) { if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > 256) throw new ProtocolException("BAD_COMMAND_SESSION", "command session must be 1..256 characters."); }
    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];
}

public sealed class WorkSessionRegistry
{
    private readonly DurableStateJournal<WorkSessionRecord> _journal;
    public WorkSessionRegistry(AppPaths paths) => _journal = new(paths.WorkSessionsPath);

    public WorkSessionRecord CreateOrGet(WorkSessionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey)) throw new ProtocolException("BAD_IDEMPOTENCY_KEY", "work idempotency_key is required.");
        return _journal.Mutate(records =>
        {
            var existing = records.FirstOrDefault(x => x.IdempotencyKey == request.IdempotencyKey);
            if (existing is not null) return (existing.Clone(), false);
            var now = DateTimeOffset.UtcNow;
            var record = new WorkSessionRecord
            {
                WorkId = $"work-{Guid.NewGuid():N}", IdempotencyKey = request.IdempotencyKey, State = "CREATING",
                Prompt = request.Prompt, Goal = request.Goal, Role = request.Role, Title = request.Title,
                Model = request.Model, Reasoning = request.Reasoning, WorkspaceId = request.WorkspaceId,
                StartedAt = now, LastActivityAt = now, UpdatedAt = now, HandoffFiles = request.HandoffFiles.ToList()
            };
            return (record, true);
        });
    }

    public WorkSessionRecord? Get(string workId) => _journal.Find(x => x.WorkId == workId)?.Clone();
    public IReadOnlyList<WorkSessionRecord> Snapshot() => _journal.Snapshot().OrderByDescending(x => x.UpdatedAt).Select(x => x.Clone()).ToList();

    public WorkSessionRecord? Update(string workId, Func<WorkSessionRecord, WorkSessionRecord> update)
        => _journal.Mutate(records =>
        {
            var current = records.FirstOrDefault(x => x.WorkId == workId);
            if (current is null) return (null, false);
            var next = update(current.Clone()); next.UpdatedAt = DateTimeOffset.UtcNow; next.LastActivityAt ??= next.UpdatedAt; return (next, true);
        });

    public WorkSessionRecord? MarkFromCommand(BrowserCommandRecord command, string state, string? error = null)
    {
        if (string.IsNullOrWhiteSpace(command.WorkId)) return null;
        return Update(command.WorkId, record =>
        {
            record.State = NormalizeState(state); record.Error = error; record.TabId = command.TabId ?? record.TabId; record.ConversationUrl = command.ConversationUrl ?? record.ConversationUrl; record.LastActivityAt = DateTimeOffset.UtcNow; return record;
        });
    }

    public WorkSessionRecord? Report(string workId, string state, int? tabId, string? conversationUrl, string? resultPath, string? error)
        => Update(workId, record => { record.State = NormalizeState(state); record.TabId = tabId ?? record.TabId; record.ConversationUrl = string.IsNullOrWhiteSpace(conversationUrl) ? record.ConversationUrl : Clip(conversationUrl!, 2048); record.ResultPath = string.IsNullOrWhiteSpace(resultPath) ? record.ResultPath : Clip(resultPath!, 4096); record.Error = error is null ? record.Error : Clip(error, 4096); record.LastActivityAt = DateTimeOffset.UtcNow; return record; });

    public WorkSessionRecord? FindByIdempotency(string key) => _journal.Find(x => x.IdempotencyKey == key)?.Clone();
    private static string NormalizeState(string state) => state switch { "CREATING" or "RUNNING" or "WAITING_FOR_USER" or "COMPLETED" or "FAILED" or "STOPPED" or "CLOSED" or "UNKNOWN" => state, _ => "UNKNOWN" };
    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];
}

public sealed class WorkspaceManager
{
    private readonly AppPaths _paths;
    private readonly DurableStateJournal<WorkspaceRecord> _journal;
    public WorkspaceManager(AppPaths paths) { _paths = paths; _journal = new(paths.WorkspacesPath); }
    public IReadOnlyList<WorkspaceRecord> Snapshot() => _journal.Snapshot().OrderByDescending(x => x.UpdatedAt).Select(x => x.Clone()).ToList();
    public WorkspaceRecord? Get(string id) => _journal.Find(x => x.WorkspaceId == id)?.Clone();

    public async Task<WorkspaceRecord> CreateAsync(string repoPath, string? workspaceId, string? branch, string? sourceRef, string? path, CancellationToken ct)
    {
        var repo = Path.GetFullPath(repoPath); if (!Directory.Exists(repo)) throw new CapabilityException("REPO_NOT_FOUND", $"Repository does not exist: {repo}");
        var id = string.IsNullOrWhiteSpace(workspaceId) ? $"workspace-{Guid.NewGuid():N}" : workspaceId!;
        if (!ProtocolValidator.IsValidId(id)) throw new ProtocolException("BAD_WORKSPACE_ID", "workspace_id is not a valid identifier.");
        var existing = Get(id); if (existing is not null) return existing;
        var target = Path.GetFullPath(path ?? Path.Combine(Path.GetDirectoryName(repo)!, $".cla-workspace-{id}"));
        var gitMarker = Path.Combine(repo, ".git");
        if (!File.Exists(gitMarker) && !Directory.Exists(gitMarker)) throw new CapabilityException("NOT_GIT_REPOSITORY", $"Workspace isolation requires a Git repository: {repo}");
        if (Directory.Exists(target) || File.Exists(target)) throw new CapabilityException("WORKSPACE_EXISTS", $"Workspace path already exists: {target}");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var branchName = string.IsNullOrWhiteSpace(branch) ? $"agent/{id}" : branch!;
        var source = string.IsNullOrWhiteSpace(sourceRef) ? "HEAD" : sourceRef!;
        var result = await RunGitAsync(repo, ["worktree", "add", "-b", branchName, target, source], ct);
        if (result.ExitCode != 0) throw new CapabilityException("WORKSPACE_CREATE_FAILED", P.Preview(result.Output, 2000));
        var now = DateTimeOffset.UtcNow; var record = new WorkspaceRecord { WorkspaceId = id, RepoPath = repo, Path = target, Branch = branchName, State = "ACTIVE", Head = (await RunGitAsync(target, ["rev-parse", "HEAD"], ct)).Output.Trim(), CreatedAt = now, UpdatedAt = now };
        return _journal.Mutate(records => { var again = records.FirstOrDefault(x => x.WorkspaceId == id); return again is not null ? (again.Clone(), false) : (record, true); });
    }

    public async Task<WorkspaceRecord> StatusAsync(string id, CancellationToken ct)
    {
        var record = Get(id) ?? throw new CapabilityException("WORKSPACE_NOT_FOUND", id); if (record.State == "DISPOSED") return record;
        var head = await RunGitAsync(record.Path, ["rev-parse", "HEAD"], ct); var status = await RunGitAsync(record.Path, ["status", "--porcelain=v1"], ct); var diff = await RunGitAsync(record.Path, ["diff", "--stat"], ct);
        var next = record.Clone(); next.Head = head.ExitCode == 0 ? head.Output.Trim() : record.Head; next.Dirty = !string.IsNullOrWhiteSpace(status.Output); next.DiffSummary = P.Preview(diff.Output.Trim(), 4096); next.UpdatedAt = DateTimeOffset.UtcNow;
        return _journal.Append(next);
    }

    public async Task<WorkspaceCheckpoint> CheckpointAsync(string id, string? label, CancellationToken ct)
    {
        var record = await StatusAsync(id, ct); var checkpointId = $"checkpoint-{Guid.NewGuid():N}"; var dir = Path.Combine(_paths.WorkspaceCheckpointDir, id); Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, checkpointId + ".json"); var checkpoint = new WorkspaceCheckpoint { CheckpointId = checkpointId, WorkspaceId = id, Head = record.Head, Branch = record.Branch, Dirty = record.Dirty, DirtySummary = record.DiffSummary, CreatedAt = DateTimeOffset.UtcNow, Label = label };
        AtomicFile.WriteUtf8Durable(path, JsonSerializer.Serialize(checkpoint, JsonDefaults.Pretty) + "\n");
        var next = record.Clone(); next.LastCheckpointId = checkpointId; next.LastCheckpointPath = path; next.UpdatedAt = DateTimeOffset.UtcNow; _journal.Append(next); return checkpoint;
    }

    public async Task<WorkspaceRecord> RollbackAsync(string id, string checkpointId, bool discardChanges, bool discardUntracked, CancellationToken ct)
    {
        var record = await StatusAsync(id, ct); if (!discardChanges && record.Dirty) throw new CapabilityException("ROLLBACK_REQUIRES_CONFIRMATION", "Workspace is dirty; set discard_changes=true for explicit rollback.");
        var path = Path.Combine(_paths.WorkspaceCheckpointDir, id, checkpointId + ".json"); if (!File.Exists(path)) throw new CapabilityException("CHECKPOINT_NOT_FOUND", checkpointId);
        var checkpoint = JsonSerializer.Deserialize<WorkspaceCheckpoint>(File.ReadAllText(path), JsonDefaults.Options) ?? throw new CapabilityException("CHECKPOINT_INVALID", checkpointId);
        if (discardChanges) { var backup = Path.Combine(_paths.WorkspaceCheckpointDir, id, $"pre-rollback-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}.json"); AtomicFile.WriteUtf8Durable(backup, JsonSerializer.Serialize(record, JsonDefaults.Pretty) + "\n"); }
        var reset = await RunGitAsync(record.Path, ["reset", "--hard", checkpoint.Head], ct); if (reset.ExitCode != 0) throw new CapabilityException("ROLLBACK_FAILED", P.Preview(reset.Output, 2000));
        if (discardUntracked) { var clean = await RunGitAsync(record.Path, ["clean", "-fd"], ct); if (clean.ExitCode != 0) throw new CapabilityException("ROLLBACK_CLEAN_FAILED", P.Preview(clean.Output, 2000)); }
        return await StatusAsync(id, ct);
    }

    public async Task<WorkspaceRecord> DisposeAsync(string id, bool confirm, CancellationToken ct)
    {
        var record = Get(id) ?? throw new CapabilityException("WORKSPACE_NOT_FOUND", id); if (!confirm) throw new CapabilityException("DISPOSE_REQUIRES_CONFIRMATION", "workspace.dispose requires confirm=true.");
        var result = await RunGitAsync(record.RepoPath, ["worktree", "remove", "--force", record.Path], ct); if (result.ExitCode != 0) throw new CapabilityException("WORKSPACE_DISPOSE_FAILED", P.Preview(result.Output, 2000));
        var next = record.Clone(); next.State = "DISPOSED"; next.UpdatedAt = DateTimeOffset.UtcNow; return _journal.Append(next);
    }

    private static async Task<GitResult> RunGitAsync(string cwd, IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(psi) ?? throw new CapabilityException("GIT_START_FAILED", "Could not start git.");
        var output = await process.StandardOutput.ReadToEndAsync(ct); var error = await process.StandardError.ReadToEndAsync(ct); await process.WaitForExitAsync(ct); return new(process.ExitCode, output + error);
    }
    private sealed record GitResult(int ExitCode, string Output);
}

public sealed class OrchestrationServices
{
    public AppPaths Paths { get; }
    public BrowserCommandStore BrowserCommands { get; }
    public WorkSessionRegistry WorkSessions { get; }
    public WorkspaceManager Workspaces { get; }
    public OrchestrationServices(AppPaths paths) { Paths = paths; paths.EnsureAll(); BrowserCommands = new(paths); WorkSessions = new(paths); Workspaces = new(paths); }
}

public sealed record WorkSessionRequest(string Prompt, bool Goal, string? Model, string? Reasoning, string? WorkspaceId, IReadOnlyList<string> HandoffFiles, string? Title, string? Role, string IdempotencyKey);

public sealed class BrowserCommandRecord
{
    [JsonPropertyName("command_id")] public string CommandId { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("idempotency_key")] public string IdempotencyKey { get; set; } = "";
    [JsonPropertyName("work_id")] public string? WorkId { get; set; }
    [JsonPropertyName("state")] public string State { get; set; } = "QUEUED";
    [JsonPropertyName("tab_id")] public int? TabId { get; set; }
    [JsonPropertyName("conversation_url")] public string? ConversationUrl { get; set; }
    [JsonPropertyName("payload")] public JsonElement Payload { get; set; }
    [JsonPropertyName("result")] public JsonElement? Result { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("attempts")] public int Attempts { get; set; }
    [JsonPropertyName("claim_session_id")] public string? ClaimSessionId { get; set; }
    [JsonPropertyName("lease_expires_at")] public DateTimeOffset? LeaseExpiresAt { get; set; }
    [JsonPropertyName("created_at")] public DateTimeOffset CreatedAt { get; set; }
    [JsonPropertyName("updated_at")] public DateTimeOffset UpdatedAt { get; set; }
    public BrowserCommandRecord Clone() => JsonSerializer.Deserialize<BrowserCommandRecord>(JsonSerializer.Serialize(this, JsonDefaults.Options), JsonDefaults.Options)!;
}

public sealed class WorkSessionRecord
{
    [JsonPropertyName("work_id")] public string WorkId { get; set; } = "";
    [JsonPropertyName("idempotency_key")] public string IdempotencyKey { get; set; } = "";
    [JsonPropertyName("tab_id")] public int? TabId { get; set; }
    [JsonPropertyName("conversation_url")] public string? ConversationUrl { get; set; }
    [JsonPropertyName("state")] public string State { get; set; } = "CREATING";
    [JsonPropertyName("role")] public string? Role { get; set; }
    [JsonPropertyName("goal")] public bool Goal { get; set; }
    [JsonPropertyName("prompt")] public string Prompt { get; set; } = "";
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("model")] public string? Model { get; set; }
    [JsonPropertyName("reasoning")] public string? Reasoning { get; set; }
    [JsonPropertyName("workspace_id")] public string? WorkspaceId { get; set; }
    [JsonPropertyName("handoff_files")] public List<string> HandoffFiles { get; set; } = [];
    [JsonPropertyName("started_at")] public DateTimeOffset StartedAt { get; set; }
    [JsonPropertyName("last_activity_at")] public DateTimeOffset? LastActivityAt { get; set; }
    [JsonPropertyName("result_path")] public string? ResultPath { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("updated_at")] public DateTimeOffset UpdatedAt { get; set; }
    public WorkSessionRecord Clone() => JsonSerializer.Deserialize<WorkSessionRecord>(JsonSerializer.Serialize(this, JsonDefaults.Options), JsonDefaults.Options)!;
}

public sealed class WorkspaceRecord
{
    [JsonPropertyName("workspace_id")] public string WorkspaceId { get; set; } = "";
    [JsonPropertyName("repo_path")] public string RepoPath { get; set; } = "";
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("branch")] public string Branch { get; set; } = "";
    [JsonPropertyName("head")] public string Head { get; set; } = "";
    [JsonPropertyName("state")] public string State { get; set; } = "ACTIVE";
    [JsonPropertyName("dirty")] public bool Dirty { get; set; }
    [JsonPropertyName("diff_summary")] public string? DiffSummary { get; set; }
    [JsonPropertyName("last_checkpoint_id")] public string? LastCheckpointId { get; set; }
    [JsonPropertyName("last_checkpoint_path")] public string? LastCheckpointPath { get; set; }
    [JsonPropertyName("created_at")] public DateTimeOffset CreatedAt { get; set; }
    [JsonPropertyName("updated_at")] public DateTimeOffset UpdatedAt { get; set; }
    public WorkspaceRecord Clone() => JsonSerializer.Deserialize<WorkspaceRecord>(JsonSerializer.Serialize(this, JsonDefaults.Options), JsonDefaults.Options)!;
}

public sealed class WorkspaceCheckpoint
{
    [JsonPropertyName("checkpoint_id")] public string CheckpointId { get; set; } = "";
    [JsonPropertyName("workspace_id")] public string WorkspaceId { get; set; } = "";
    [JsonPropertyName("head")] public string Head { get; set; } = "";
    [JsonPropertyName("branch")] public string Branch { get; set; } = "";
    [JsonPropertyName("dirty")] public bool Dirty { get; set; }
    [JsonPropertyName("dirty_summary")] public string? DirtySummary { get; set; }
    [JsonPropertyName("label")] public string? Label { get; set; }
    [JsonPropertyName("created_at")] public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Small generic journal used by state machines that must survive process restarts.</summary>
internal sealed class DurableStateJournal<T> where T : class
{
    private readonly string _path; private readonly string _lockPath; private readonly object _gate = new();
    public DurableStateJournal(string path) { _path = path; _lockPath = path + ".lock"; Directory.CreateDirectory(Path.GetDirectoryName(path)!); }
    public IReadOnlyList<T> Snapshot() { lock (_gate) using (Acquire()) return LoadLocked(); }
    public T? Find(Func<T, bool> predicate) { lock (_gate) using (Acquire()) return LoadLocked().FirstOrDefault(predicate); }
    public T Append(T value) { lock (_gate) using (Acquire()) { AppendLocked(value); return value; } }
    public T Mutate(Func<List<T>, (T? Value, bool Write)> mutation)
    {
        lock (_gate) using (Acquire()) { var records = LoadLocked(); var result = mutation(records); if (result.Write && result.Value is not null) { AppendLocked(result.Value); return result.Value; } return result.Value!; }
    }
    private List<T> LoadLocked()
    {
        var result = new List<T>(); if (!File.Exists(_path)) return result; var bytes = File.ReadAllBytes(_path); if (bytes.Length == 0) return result;
        if (bytes[^1] != (byte)'\n') { var last = Array.LastIndexOf(bytes, (byte)'\n'); var good = last + 1; if (bytes.Length > good) File.WriteAllBytes(_path + $".torn-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}", bytes[good..]); using var fs = new FileStream(_path, FileMode.Open, FileAccess.Write, FileShare.Read); fs.SetLength(good); fs.Flush(true); bytes = bytes[..good]; }
        var text = new UTF8Encoding(false, true).GetString(bytes); var lineNo = 0;
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries)) { lineNo++; try { using var doc = JsonDocument.Parse(line); if (!doc.RootElement.TryGetProperty("op", out var op) || op.GetString() != "UPSERT") throw new InvalidDataException("unknown operation"); var value = doc.RootElement.GetProperty("record").Deserialize<T>(JsonDefaults.Options) ?? throw new InvalidDataException("null record"); result.RemoveAll(x => SameIdentity(x, value)); result.Add(value); } catch (Exception ex) { throw new InvalidDataException($"Orchestration journal corruption at line {lineNo}: {ex.Message}", ex); } }
        return result;
    }
    private void AppendLocked(T value)
    {
        var line = JsonSerializer.Serialize(new JournalLine<T> { Op = "UPSERT", Record = value }, JsonDefaults.Options) + "\n"; var bytes = new UTF8Encoding(false).GetBytes(line);
        using var fs = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read, 16 * 1024, FileOptions.WriteThrough); fs.Write(bytes); fs.Flush(true);
    }
    private FileStream Acquire()
    {
        for (var i = 0; i < 500; i++) { try { return new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); } catch (IOException) { Thread.Sleep(10); } }
        throw new IOException($"Could not acquire orchestration journal lock: {_lockPath}");
    }
    private static bool SameIdentity(T left, T right)
    {
        var a = JsonSerializer.SerializeToElement(left, JsonDefaults.Options); var b = JsonSerializer.SerializeToElement(right, JsonDefaults.Options);
        foreach (var key in new[] { "command_id", "work_id", "workspace_id" }) if (a.TryGetProperty(key, out var av) && b.TryGetProperty(key, out var bv)) return av.GetString() == bv.GetString();
        throw new InvalidDataException("journal record has no stable identity");
    }
    private sealed class JournalLine<TRecord> { public string Op { get; set; } = "UPSERT"; public TRecord Record { get; set; } = default!; }
}
