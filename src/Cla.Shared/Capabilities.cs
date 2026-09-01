using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Cla.Shared;

public interface ICapability
{
    string Type { get; }
    void Validate(ActionSpec action);
    Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct);
}

public sealed class CapabilityContext(AppPaths paths, string jobId, OrchestrationServices? services = null)
{
    public AppPaths Paths { get; } = paths;
    public string JobId { get; } = jobId;
    public OrchestrationServices Services { get; } = services ?? new OrchestrationServices(paths);
    public string ArtifactDir => Paths.JobArtifactDir(JobId);

    public ArtifactRef WriteArtifact(string name, string content, string mime = "text/plain; charset=utf-8")
    {
        var safe = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        if (string.IsNullOrWhiteSpace(safe)) safe = "artifact";
        var path = Path.Combine(ArtifactDir, safe);
        AtomicFile.WriteUtf8Durable(path, content);
        var bytes = Encoding.UTF8.GetBytes(content);
        return new ArtifactRef { Name = safe, Path = path, Mime = mime, SizeBytes = bytes.Length, Sha256 = HashUtil.Sha256Hex(bytes) };
    }
}

public sealed class CapabilityRegistry
{
    private readonly Dictionary<string, ICapability> _caps = new(StringComparer.Ordinal);

    public CapabilityRegistry(IEnumerable<ICapability>? caps = null) : this(new OrchestrationServices(new AppPaths()), caps) { }

    public CapabilityRegistry(OrchestrationServices services, IEnumerable<ICapability>? caps = null)
    {
        foreach (var capability in caps ?? BuiltIns(services)) _caps.Add(capability.Type, capability);
    }

    public void Validate(ActionSpec action)
    {
        if (!_caps.TryGetValue(action.Type, out var capability))
            throw new ProtocolException("UNKNOWN_CAPABILITY", $"Unknown capability: {action.Type}");
        capability.Validate(action);
    }

    public Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct)
        => _caps[action.Type].ExecuteAsync(action, context, ct);

    public IReadOnlyCollection<string> Types => _caps.Keys;

    private static IEnumerable<ICapability> BuiltIns(OrchestrationServices services) =>
    [
        new SleepCapability(), new ReadTextCapability(), new WriteTextCapability(), new ListCapability(),
        new MkdirCapability(), new DeleteCapability(), new CopyCapability(), new MoveCapability(),
        new ProcessRunCapability(), new GitRunCapability(),
        new WorkSpawnCapability(services), new WorkStatusCapability(services), new WorkSendCapability(services),
        new WorkWaitCapability(services), new WorkCollectCapability(services), new WorkStopCapability(services),
        new WorkCloseCapability(services), new WorkspaceCreateCapability(services), new WorkspaceStatusCapability(services),
        new WorkspaceDiffCapability(services), new WorkspaceCheckpointCapability(services), new WorkspaceRollbackCapability(services),
        new WorkspaceDisposeCapability(services)
    ];
}

internal static class P
{
    public static void Strict(JsonElement p, params string[] allowed)
    {
        var set = allowed.ToHashSet(StringComparer.Ordinal);
        foreach (var property in p.EnumerateObject())
            if (!set.Contains(property.Name)) throw new ProtocolException("UNKNOWN_PARAM", $"Unknown parameter: {property.Name}");
    }

    public static string Str(JsonElement p, string name, bool required = true, int max = 1_048_576)
    {
        if (!p.TryGetProperty(name, out var element))
        {
            if (required) throw new ProtocolException("MISSING_PARAM", $"Missing parameter: {name}");
            return "";
        }
        if (element.ValueKind != JsonValueKind.String) throw new ProtocolException("BAD_PARAM", $"{name} must be string");
        var value = element.GetString()!;
        if (value.Length > max) throw new ProtocolException("BAD_PARAM", $"{name} too long");
        return value;
    }

    public static bool Bool(JsonElement p, string name, bool defaultValue)
    {
        if (!p.TryGetProperty(name, out var element)) return defaultValue;
        if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ProtocolException("BAD_PARAM", $"{name} must be boolean");
        return element.GetBoolean();
    }

    public static int Int(JsonElement p, string name, int defaultValue, int min, int max)
    {
        if (!p.TryGetProperty(name, out var element)) return defaultValue;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var value) || value < min || value > max)
            throw new ProtocolException("BAD_PARAM", $"{name} must be integer {min}..{max}");
        return value;
    }

    public static string AbsPath(JsonElement p, string name)
    {
        var value = Str(p, name);
        if (!Path.IsPathFullyQualified(value)) throw new ProtocolException("BAD_PATH", $"{name} must be an absolute path");
        return Path.GetFullPath(value);
    }

    public static string[] Args(JsonElement p, string name = "args")
    {
        if (!p.TryGetProperty(name, out var element)) return [];
        if (element.ValueKind != JsonValueKind.Array) throw new ProtocolException("BAD_PARAM", $"{name} must be array");
        var list = new List<string>();
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) throw new ProtocolException("BAD_PARAM", $"{name} items must be strings");
            list.Add(item.GetString()!);
            if (list.Count > 10_000) throw new ProtocolException("BAD_PARAM", $"{name} too long");
        }
        return [.. list];
    }

    public static string[] Strings(JsonElement p, string name, int maxItems = 32, int maxLength = 4096)
    {
        if (!p.TryGetProperty(name, out var element)) return [];
        if (element.ValueKind != JsonValueKind.Array) throw new ProtocolException("BAD_PARAM", $"{name} must be array");
        var list = new List<string>();
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) throw new ProtocolException("BAD_PARAM", $"{name} items must be strings");
            var value = item.GetString() ?? ""; if (value.Length > maxLength) throw new ProtocolException("BAD_PARAM", $"{name} item too long");
            list.Add(value); if (list.Count > maxItems) throw new ProtocolException("BAD_PARAM", $"{name} has too many items");
        }
        return [.. list];
    }

    public static string Preview(string value, int max = 1200)
    {
        value = value.Replace("\r", "");
        return value.Length <= max ? value : value[..max] + " …";
    }
}

sealed class SleepCapability : ICapability
{
    public string Type => "core.sleep";
    public void Validate(ActionSpec action) { P.Strict(action.Params, "milliseconds"); P.Int(action.Params, "milliseconds", 0, 0, int.MaxValue); }
    public async Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct)
    {
        var ms = P.Int(action.Params, "milliseconds", 0, 0, int.MaxValue);
        await Task.Delay(ms, ct);
        return new CapabilityOutcome($"Slept {ms} ms.");
    }
}

sealed class ReadTextCapability : ICapability
{
    public string Type => "fs.read_text";
    public void Validate(ActionSpec action)
    {
        P.Strict(action.Params, "path", "max_bytes");
        P.AbsPath(action.Params, "path");
        P.Int(action.Params, "max_bytes", 262_144, 1, 16_777_216);
    }

    public async Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct)
    {
        var path = P.AbsPath(action.Params, "path");
        var max = P.Int(action.Params, "max_bytes", 262_144, 1, 16_777_216);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > max) throw new CapabilityException("READ_LIMIT", $"File is {stream.Length} bytes; max_bytes={max}");

        using var memory = new MemoryStream(Math.Min(max, 1_048_576));
        var buffer = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
            if (read == 0) break;
            total += read;
            if (total > max) throw new CapabilityException("READ_LIMIT", $"File grew beyond max_bytes={max} while being read.");
            await memory.WriteAsync(buffer.AsMemory(0, read), ct);
        }

        string text;
        try { text = new UTF8Encoding(false, true).GetString(memory.GetBuffer(), 0, checked((int)memory.Length)); }
        catch (DecoderFallbackException) { throw new CapabilityException("INVALID_UTF8", $"File is not valid UTF-8 text: {path}"); }
        var artifact = context.WriteArtifact($"{action.Id}-read.txt", text);
        return new CapabilityOutcome($"Read {total} bytes from {path}. Preview: {P.Preview(text)}", [artifact]);
    }
}

sealed class WriteTextCapability : ICapability
{
    public string Type => "fs.write_text";
    public void Validate(ActionSpec action)
    {
        P.Strict(action.Params, "path", "text", "overwrite", "create_parent");
        P.AbsPath(action.Params, "path");
        P.Str(action.Params, "text", true, 16_777_216);
        P.Bool(action.Params, "overwrite", false);
        P.Bool(action.Params, "create_parent", true);
    }

    public async Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = P.AbsPath(action.Params, "path");
        var text = P.Str(action.Params, "text", true, 16_777_216);
        var overwrite = P.Bool(action.Params, "overwrite", false);
        var createParent = P.Bool(action.Params, "create_parent", true);
        var bytes = Encoding.UTF8.GetBytes(text);
        await AtomicFile.WriteBytesDurableAsync(path, bytes, overwrite, createParent, ct);
        return new CapabilityOutcome($"Wrote {bytes.Length} UTF-8 bytes atomically to {path}.");
    }
}

sealed class ListCapability : ICapability
{
    public string Type => "fs.list";
    public void Validate(ActionSpec action)
    {
        P.Strict(action.Params, "path", "recursive", "max_entries");
        P.AbsPath(action.Params, "path");
        P.Bool(action.Params, "recursive", false);
        P.Int(action.Params, "max_entries", 1000, 1, 100_000);
    }

    public Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = P.AbsPath(action.Params, "path");
        var recursive = P.Bool(action.Params, "recursive", false);
        var max = P.Int(action.Params, "max_entries", 1000, 1, 100_000);
        var option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var list = new List<string>(Math.Min(max, 4096));
        var truncated = false;
        foreach (var entry in Directory.EnumerateFileSystemEntries(path, "*", option))
        {
            ct.ThrowIfCancellationRequested();
            if (list.Count >= max) { truncated = true; break; }
            list.Add(entry);
        }
        var text = string.Join(Environment.NewLine, list);
        var artifact = context.WriteArtifact($"{action.Id}-list.txt", text);
        return Task.FromResult(new CapabilityOutcome($"Listed {list.Count} entr{(list.Count == 1 ? "y" : "ies")} under {path}{(truncated ? " (truncated)" : "")}.", [artifact]));
    }
}

sealed class MkdirCapability : ICapability
{
    public string Type => "fs.mkdir";
    public void Validate(ActionSpec action) { P.Strict(action.Params, "path"); P.AbsPath(action.Params, "path"); }
    public Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = P.AbsPath(action.Params, "path");
        Directory.CreateDirectory(path);
        return Task.FromResult(new CapabilityOutcome($"Ensured directory {path}."));
    }
}

sealed class DeleteCapability : ICapability
{
    public string Type => "fs.delete";
    public void Validate(ActionSpec action)
    {
        P.Strict(action.Params, "path", "recursive", "require_exists");
        P.AbsPath(action.Params, "path");
        P.Bool(action.Params, "recursive", false);
        P.Bool(action.Params, "require_exists", true);
    }

    public Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = P.AbsPath(action.Params, "path");
        var recursive = P.Bool(action.Params, "recursive", false);
        var requireExists = P.Bool(action.Params, "require_exists", true);
        ct.ThrowIfCancellationRequested();
        if (File.Exists(path)) File.Delete(path);
        else if (Directory.Exists(path)) Directory.Delete(path, recursive);
        else if (requireExists) throw new FileNotFoundException("Path does not exist", path);
        return Task.FromResult(new CapabilityOutcome($"Deleted {path}."));
    }
}

sealed class CopyCapability : ICapability
{
    public string Type => "fs.copy";
    public void Validate(ActionSpec action)
    {
        P.Strict(action.Params, "source", "destination", "overwrite");
        P.AbsPath(action.Params, "source"); P.AbsPath(action.Params, "destination"); P.Bool(action.Params, "overwrite", false);
    }
    public async Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var source = P.AbsPath(action.Params, "source"); var destination = P.AbsPath(action.Params, "destination"); var overwrite = P.Bool(action.Params, "overwrite", false);
        await AtomicFile.CopyFileDurableAsync(source, destination, overwrite, ct);
        return new CapabilityOutcome($"Copied {source} -> {destination} atomically.");
    }
}

sealed class MoveCapability : ICapability
{
    public string Type => "fs.move";
    public void Validate(ActionSpec action)
    {
        P.Strict(action.Params, "source", "destination", "overwrite");
        P.AbsPath(action.Params, "source"); P.AbsPath(action.Params, "destination"); P.Bool(action.Params, "overwrite", false);
    }
    public Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var source = P.AbsPath(action.Params, "source"); var destination = P.AbsPath(action.Params, "destination"); var overwrite = P.Bool(action.Params, "overwrite", false);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        ct.ThrowIfCancellationRequested();
        File.Move(source, destination, overwrite);
        return Task.FromResult(new CapabilityOutcome($"Moved {source} -> {destination}."));
    }
}

class ProcessRunCapability : ICapability
{
    public virtual string Type => "process.run";
    public virtual void Validate(ActionSpec action)
    {
        P.Strict(action.Params, "file", "args", "cwd", "max_output_bytes");
        P.Str(action.Params, "file"); P.Args(action.Params);
        if (action.Params.TryGetProperty("cwd", out _)) P.AbsPath(action.Params, "cwd");
        P.Int(action.Params, "max_output_bytes", 67_108_864, 1024, 1_073_741_824);
    }

    public virtual Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct)
        => Run(action, context, ct, P.Str(action.Params, "file"), P.Args(action.Params), action.Params.TryGetProperty("cwd", out _) ? P.AbsPath(action.Params, "cwd") : null, P.Int(action.Params, "max_output_bytes", 67_108_864, 1024, 1_073_741_824));

    protected static async Task<CapabilityOutcome> Run(ActionSpec action, CapabilityContext context, CancellationToken ct, string file, string[] args, string? cwd, int maxOutputBytes)
    {
        ct.ThrowIfCancellationRequested();
        var psi = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        if (cwd is not null) psi.WorkingDirectory = cwd;
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        foreach (var key in psi.Environment.Keys.Where(k => k.StartsWith("CLA_", StringComparison.OrdinalIgnoreCase)).ToArray()) psi.Environment.Remove(key);

        using var process = new Process { StartInfo = psi };
        ct.ThrowIfCancellationRequested();
        if (!process.Start()) throw new CapabilityException("PROCESS_START_FAILED", $"Failed to start {file}");
        var limitHit = 0;
        void KillForLimit() { if (Interlocked.Exchange(ref limitHit, 1) == 0) { try { process.Kill(true); } catch { } } }

        var stdoutPath = Path.Combine(context.ArtifactDir, $"{action.Id}-stdout.txt");
        var stderrPath = Path.Combine(context.ArtifactDir, $"{action.Id}-stderr.txt");
        // Capture must outlive action cancellation long enough to drain the redirected pipes after
        // the child tree is killed. This preserves partial forensic output on timeout/cancel.
        var stdoutTask = CaptureAsync(process.StandardOutput, stdoutPath, maxOutputBytes, KillForLimit, CancellationToken.None);
        var stderrTask = CaptureAsync(process.StandardError, stderrPath, maxOutputBytes, KillForLimit, CancellationToken.None);
        var cancelled = false;
        try { await process.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            cancelled = true;
            try { process.Kill(true); } catch { }
            try { await process.WaitForExitAsync(CancellationToken.None); } catch { }
        }

        var stdout = await stdoutTask; var stderr = await stderrTask;
        var artifacts = new List<ArtifactRef>();
        if (stdout.Artifact is not null) artifacts.Add(stdout.Artifact);
        if (stderr.Artifact is not null) artifacts.Add(stderr.Artifact);
        if (cancelled) throw new CapabilityCancelledException(artifacts, ct);

        var summary = $"Exit code {process.ExitCode}. stdout: {stdout.Preview} stderr: {stderr.Preview}";
        if (limitHit != 0) throw new CapabilityException("OUTPUT_LIMIT", $"Process output exceeded max_output_bytes={maxOutputBytes} on at least one stream. Process was terminated. {summary}", artifacts);
        if (process.ExitCode != 0) throw new CapabilityException("PROCESS_EXIT_NONZERO", summary, artifacts);
        return new CapabilityOutcome(summary, artifacts);
    }

    private static async Task<CaptureResult> CaptureAsync(StreamReader reader, string path, int maxBytes, Action onLimit, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var preview = new StringBuilder(); long written = 0; var any = false; var limit = false;
        await using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.WriteThrough))
        {
            var chars = new char[8192];
            while (true)
            {
                var count = await reader.ReadAsync(chars.AsMemory(0, chars.Length), ct);
                if (count == 0) break;
                if (preview.Length < 1200) preview.Append(chars, 0, Math.Min(count, 1200 - preview.Length));
                if (limit) continue;

                var remaining = maxBytes - written;
                if (remaining <= 0) { limit = true; onLimit(); continue; }
                var bytes = Encoding.UTF8.GetBytes(chars, 0, count);
                if (bytes.Length <= remaining)
                {
                    await stream.WriteAsync(bytes, ct); written += bytes.Length; any = true;
                }
                else
                {
                    var prefix = Utf8Prefix(chars, count, checked((int)remaining));
                    if (prefix.Length > 0) { await stream.WriteAsync(prefix, ct); written += prefix.Length; any = true; }
                    limit = true; onLimit();
                }
            }
            await stream.FlushAsync(ct); stream.Flush(true);
        }

        if (!any)
        {
            try { File.Delete(path); } catch { }
            return new CaptureResult(null, preview.ToString().Replace("\r", ""), limit);
        }
        var artifact = new ArtifactRef
        {
            Name = Path.GetFileName(path), Path = path, Mime = "text/plain; charset=utf-8",
            SizeBytes = new FileInfo(path).Length, Sha256 = await HashUtil.Sha256FileAsync(path, ct)
        };
        return new CaptureResult(artifact, preview.ToString().Replace("\r", ""), limit);
    }

    private static byte[] Utf8Prefix(char[] chars, int count, int maxBytes)
    {
        var low = 0; var high = count; var best = 0;
        while (low <= high)
        {
            var mid = low + ((high - low) / 2);
            var bytes = Encoding.UTF8.GetByteCount(chars, 0, mid);
            if (bytes <= maxBytes) { best = mid; low = mid + 1; }
            else high = mid - 1;
        }
        return best == 0 ? [] : Encoding.UTF8.GetBytes(chars, 0, best);
    }

    private sealed record CaptureResult(ArtifactRef? Artifact, string Preview, bool LimitHit);
}

sealed class GitRunCapability : ProcessRunCapability
{
    public override string Type => "git.run";
    public override void Validate(ActionSpec action)
    {
        P.Strict(action.Params, "repo", "args", "max_output_bytes");
        P.AbsPath(action.Params, "repo"); P.Args(action.Params);
        P.Int(action.Params, "max_output_bytes", 67_108_864, 1024, 1_073_741_824);
    }
    public override Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct)
        => Run(action, context, ct, "git", P.Args(action.Params), P.AbsPath(action.Params, "repo"), P.Int(action.Params, "max_output_bytes", 67_108_864, 1024, 1_073_741_824));
}

abstract class WorkCapabilityBase(OrchestrationServices services) : ICapability
{
    protected OrchestrationServices Services { get; } = services;
    public abstract string Type { get; }
    public abstract void Validate(ActionSpec action);
    public abstract Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct);

    protected static void WorkId(JsonElement p) { var id = P.Str(p, "work_id", true, 120); if (!ProtocolValidator.IsValidId(id)) throw new ProtocolException("BAD_WORK_ID", "work_id is not a valid identifier."); }
    protected static int Timeout(JsonElement p, string name = "timeout_ms", int fallback = 60_000) => P.Int(p, name, fallback, 100, 604_800_000);
    protected static string Summary(object value) => P.Preview(JsonSerializer.Serialize(value, JsonDefaults.Options), 4096);

    protected async Task<WorkSessionRecord> WaitForWorkAsync(string workId, int timeoutMs, CancellationToken ct, bool interestingOnly = false)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested(); var record = Services.WorkSessions.Get(workId);
            if (record is null) throw new CapabilityException("WORK_NOT_FOUND", workId);
            if (record.State is "FAILED" or "STOPPED" or "CLOSED" or "COMPLETED" || (interestingOnly && record.State == "WAITING_FOR_USER")) return record;
            await Task.Delay(250, ct);
        }
        return Services.WorkSessions.Get(workId) ?? throw new CapabilityException("WORK_NOT_FOUND", workId);
    }

    protected async Task<BrowserCommandRecord> WaitForCommandAsync(string commandId, int timeoutMs, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested(); var record = Services.BrowserCommands.Get(commandId);
            if (record is null) throw new CapabilityException("COMMAND_NOT_FOUND", commandId);
            if (record.State is "COMPLETED" or "FAILED") return record;
            await Task.Delay(250, ct);
        }
        return Services.BrowserCommands.Get(commandId) ?? throw new CapabilityException("COMMAND_NOT_FOUND", commandId);
    }
}

sealed class WorkSpawnCapability(OrchestrationServices services) : WorkCapabilityBase(services)
{
    public override string Type => "work.spawn";
    public override void Validate(ActionSpec action)
    {
        P.Strict(action.Params, "prompt", "goal", "model", "reasoning", "workspace_id", "handoff_files", "title", "role", "idempotency_key", "timeout_ms");
        P.Str(action.Params, "prompt", true, 1_000_000); P.Bool(action.Params, "goal", true); P.Str(action.Params, "model", false, 120); P.Str(action.Params, "reasoning", false, 40); P.Str(action.Params, "workspace_id", false, 120); P.Strings(action.Params, "handoff_files"); P.Str(action.Params, "title", false, 120); P.Str(action.Params, "role", false, 80); P.Str(action.Params, "idempotency_key", false, 256); Timeout(action.Params);
    }
    public override async Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct)
    {
        var prompt = P.Str(action.Params, "prompt"); var key = action.Params.TryGetProperty("idempotency_key", out _) ? P.Str(action.Params, "idempotency_key") : $"{context.JobId}:{action.Id}:spawn";
        var existing = Services.WorkSessions.FindByIdempotency(key);
        if (existing is null && Services.WorkSessions.Snapshot().Count(x => x.State is "CREATING" or "RUNNING" or "WAITING_FOR_USER") >= 3)
            throw new CapabilityException("WORK_CONCURRENCY_LIMIT", "The local runtime permits at most three active Work sessions; close or stop one before spawning a replacement.");
        var request = new WorkSessionRequest(prompt, P.Bool(action.Params, "goal", true), P.Str(action.Params, "model", false, 120) is { Length: > 0 } model ? model : null, P.Str(action.Params, "reasoning", false, 40) is { Length: > 0 } reasoning ? reasoning : null, P.Str(action.Params, "workspace_id", false, 120) is { Length: > 0 } workspace ? workspace : null, P.Strings(action.Params, "handoff_files"), P.Str(action.Params, "title", false, 120) is { Length: > 0 } title ? title : null, P.Str(action.Params, "role", false, 80) is { Length: > 0 } role ? role : null, key);
        var work = Services.WorkSessions.CreateOrGet(request);
        if (work.State is "CREATING")
        {
            var payload = JsonSerializer.SerializeToElement(new { work_id = work.WorkId, prompt = request.Prompt, goal = request.Goal, model = request.Model, reasoning = request.Reasoning, workspace_id = request.WorkspaceId, handoff_files = request.HandoffFiles, title = request.Title, role = request.Role }, JsonDefaults.Options);
            Services.BrowserCommands.Create("work.spawn", key, work.WorkId, payload);
        }
        var final = await WaitForWorkAsync(work.WorkId, Timeout(action.Params), ct);
        if (final.State is "FAILED" or "STOPPED") throw new CapabilityException("WORK_SPAWN_FAILED", Summary(final));
        if (final.State == "CREATING") throw new CapabilityException("WORK_SPAWN_TIMEOUT", Summary(final));
        return new CapabilityOutcome($"Spawned {final.WorkId} state={final.State} tab_id={final.TabId?.ToString() ?? "unknown"} conversation={final.ConversationUrl ?? "unknown"}.");
    }
}

sealed class WorkStatusCapability(OrchestrationServices services) : WorkCapabilityBase(services)
{
    public override string Type => "work.status";
    public override void Validate(ActionSpec action) { P.Strict(action.Params, "work_id"); WorkId(action.Params); }
    public override Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); var workId = P.Str(action.Params, "work_id"); var work = Services.WorkSessions.Get(workId) ?? throw new CapabilityException("WORK_NOT_FOUND", workId); return Task.FromResult(new CapabilityOutcome(Summary(work)));
    }
}

sealed class WorkSendCapability(OrchestrationServices services) : WorkCapabilityBase(services)
{
    public override string Type => "work.send";
    public override void Validate(ActionSpec action) { P.Strict(action.Params, "work_id", "prompt", "idempotency_key", "timeout_ms"); WorkId(action.Params); P.Str(action.Params, "prompt", true, 1_000_000); P.Str(action.Params, "idempotency_key", false, 256); Timeout(action.Params); }
    public override async Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct)
    {
        var workId = P.Str(action.Params, "work_id"); if (Services.WorkSessions.Get(workId) is null) throw new CapabilityException("WORK_NOT_FOUND", workId); var key = P.Str(action.Params, "idempotency_key", false, 256) is { Length: > 0 } k ? k : $"{context.JobId}:{action.Id}:send"; var payload = JsonSerializer.SerializeToElement(new { work_id = workId, prompt = P.Str(action.Params, "prompt") }, JsonDefaults.Options); var command = Services.BrowserCommands.Create("work.send", key, workId, payload); var done = await WaitForCommandAsync(command.CommandId, Timeout(action.Params), ct); if (done.State == "FAILED") throw new CapabilityException("WORK_SEND_FAILED", done.Error ?? command.CommandId); return new CapabilityOutcome($"Sent follow-up to {workId}; command={done.CommandId}.");
    }
}

sealed class WorkWaitCapability(OrchestrationServices services) : WorkCapabilityBase(services)
{
    public override string Type => "work.wait";
    public override void Validate(ActionSpec action) { P.Strict(action.Params, "work_id", "timeout_ms"); WorkId(action.Params); Timeout(action.Params, fallback: 86_400_000); }
    public override async Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct) { var work = await WaitForWorkAsync(P.Str(action.Params, "work_id"), Timeout(action.Params, fallback: 86_400_000), ct, true); return new CapabilityOutcome($"Work {work.WorkId} reached {work.State}. {Summary(work)}"); }
}

sealed class WorkCollectCapability(OrchestrationServices services) : WorkCapabilityBase(services)
{
    public override string Type => "work.collect";
    public override void Validate(ActionSpec action) { P.Strict(action.Params, "work_id"); WorkId(action.Params); }
    public override Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); var workId = P.Str(action.Params, "work_id"); var work = Services.WorkSessions.Get(workId) ?? throw new CapabilityException("WORK_NOT_FOUND", workId); if (string.IsNullOrWhiteSpace(work.WorkspaceId)) throw new CapabilityException("WORKSPACE_NOT_ASSOCIATED", $"Work {workId} has no workspace_id."); var workspace = Services.Workspaces.Get(work.WorkspaceId!); if (workspace is null || workspace.State == "DISPOSED") throw new CapabilityException("WORKSPACE_NOT_FOUND", work.WorkspaceId!); var result = Path.Combine(workspace.Path, ".agent", "RESULT.md"); var state = Path.Combine(workspace.Path, ".agent", "STATE.json"); if (!File.Exists(result) || !File.Exists(state)) throw new CapabilityException("WORK_RESULT_MISSING", $"Expected {result} and {state}."); Services.WorkSessions.Update(workId, r => { r.ResultPath = result; r.State = r.State == "RUNNING" ? "COMPLETED" : r.State; return r; }); return Task.FromResult(new CapabilityOutcome($"Collected {workId}: RESULT.md and STATE.json are present at {result} and {state}."));
    }
}

sealed class WorkStopCapability(OrchestrationServices services) : WorkCapabilityBase(services)
{
    public override string Type => "work.stop";
    public override void Validate(ActionSpec action) { P.Strict(action.Params, "work_id", "idempotency_key", "timeout_ms"); WorkId(action.Params); P.Str(action.Params, "idempotency_key", false, 256); Timeout(action.Params); }
    public override async Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct) { var workId = P.Str(action.Params, "work_id"); var key = P.Str(action.Params, "idempotency_key", false, 256) is { Length: > 0 } k ? k : $"{context.JobId}:{action.Id}:stop"; var command = Services.BrowserCommands.Create("work.stop", key, workId, JsonSerializer.SerializeToElement(new { work_id = workId }, JsonDefaults.Options)); var done = await WaitForCommandAsync(command.CommandId, Timeout(action.Params), ct); if (done.State == "FAILED") throw new CapabilityException("WORK_STOP_FAILED", done.Error ?? command.CommandId); Services.WorkSessions.Update(workId, r => { r.State = "STOPPED"; return r; }); return new CapabilityOutcome($"Stopped {workId}."); }
}

sealed class WorkCloseCapability(OrchestrationServices services) : WorkCapabilityBase(services)
{
    public override string Type => "work.close";
    public override void Validate(ActionSpec action) { P.Strict(action.Params, "work_id", "idempotency_key", "timeout_ms"); WorkId(action.Params); P.Str(action.Params, "idempotency_key", false, 256); Timeout(action.Params); }
    public override async Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct) { var workId = P.Str(action.Params, "work_id"); var key = P.Str(action.Params, "idempotency_key", false, 256) is { Length: > 0 } k ? k : $"{context.JobId}:{action.Id}:close"; var command = Services.BrowserCommands.Create("work.close", key, workId, JsonSerializer.SerializeToElement(new { work_id = workId }, JsonDefaults.Options)); var done = await WaitForCommandAsync(command.CommandId, Timeout(action.Params), ct); if (done.State == "FAILED") throw new CapabilityException("WORK_CLOSE_FAILED", done.Error ?? command.CommandId); Services.WorkSessions.Update(workId, r => { r.State = "CLOSED"; return r; }); return new CapabilityOutcome($"Closed {workId}."); }
}

sealed class WorkspaceCreateCapability(OrchestrationServices services) : WorkCapabilityBase(services)
{
    public override string Type => "workspace.create";
    public override void Validate(ActionSpec action) { P.Strict(action.Params, "repo_path", "workspace_id", "branch", "source_ref", "path"); P.AbsPath(action.Params, "repo_path"); P.Str(action.Params, "workspace_id", false, 120); P.Str(action.Params, "branch", false, 255); P.Str(action.Params, "source_ref", false, 255); P.Str(action.Params, "path", false, 2048); }
    public override async Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct) { var r = await Services.Workspaces.CreateAsync(P.AbsPath(action.Params, "repo_path"), P.Str(action.Params, "workspace_id", false, 120), P.Str(action.Params, "branch", false, 255), P.Str(action.Params, "source_ref", false, 255), P.Str(action.Params, "path", false, 2048), ct); return new CapabilityOutcome($"Created workspace {r.WorkspaceId} at {r.Path} on {r.Branch} ({r.Head})."); }
}

class WorkspaceStatusCapability(OrchestrationServices services) : WorkCapabilityBase(services)
{
    public override string Type => "workspace.status";
    public override void Validate(ActionSpec action) { P.Strict(action.Params, "workspace_id"); P.Str(action.Params, "workspace_id"); }
    public override async Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct) { var r = await Services.Workspaces.StatusAsync(P.Str(action.Params, "workspace_id"), ct); return new CapabilityOutcome(Summary(r)); }
}

sealed class WorkspaceDiffCapability(OrchestrationServices services) : WorkCapabilityBase(services)
{
    public override string Type => "workspace.diff";
    public override void Validate(ActionSpec action) { P.Strict(action.Params, "workspace_id"); P.Str(action.Params, "workspace_id"); }
    public override async Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct) { var r = await Services.Workspaces.StatusAsync(P.Str(action.Params, "workspace_id"), ct); return new CapabilityOutcome(P.Preview(r.DiffSummary ?? "", 4096)); }
}

sealed class WorkspaceCheckpointCapability(OrchestrationServices services) : WorkCapabilityBase(services)
{
    public override string Type => "workspace.checkpoint";
    public override void Validate(ActionSpec action) { P.Strict(action.Params, "workspace_id", "label"); P.Str(action.Params, "workspace_id"); P.Str(action.Params, "label", false, 200); }
    public override async Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct) { var r = await Services.Workspaces.CheckpointAsync(P.Str(action.Params, "workspace_id"), P.Str(action.Params, "label", false, 200), ct); return new CapabilityOutcome($"Checkpoint {r.CheckpointId} captured at HEAD {r.Head}; dirty={r.Dirty}."); }
}

sealed class WorkspaceRollbackCapability(OrchestrationServices services) : WorkCapabilityBase(services)
{
    public override string Type => "workspace.rollback";
    public override void Validate(ActionSpec action) { P.Strict(action.Params, "workspace_id", "checkpoint_id", "discard_changes", "discard_untracked"); P.Str(action.Params, "workspace_id"); P.Str(action.Params, "checkpoint_id"); P.Bool(action.Params, "discard_changes", false); P.Bool(action.Params, "discard_untracked", false); }
    public override async Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct) { var r = await Services.Workspaces.RollbackAsync(P.Str(action.Params, "workspace_id"), P.Str(action.Params, "checkpoint_id"), P.Bool(action.Params, "discard_changes", false), P.Bool(action.Params, "discard_untracked", false), ct); return new CapabilityOutcome($"Rolled back {r.WorkspaceId} to {r.Head}; dirty={r.Dirty}."); }
}

sealed class WorkspaceDisposeCapability(OrchestrationServices services) : WorkCapabilityBase(services)
{
    public override string Type => "workspace.dispose";
    public override void Validate(ActionSpec action) { P.Strict(action.Params, "workspace_id", "confirm"); P.Str(action.Params, "workspace_id"); P.Bool(action.Params, "confirm", false); }
    public override async Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct) { var r = await Services.Workspaces.DisposeAsync(P.Str(action.Params, "workspace_id"), P.Bool(action.Params, "confirm", false), ct); return new CapabilityOutcome($"Disposed workspace {r.WorkspaceId}; the branch remains in Git history."); }
}
