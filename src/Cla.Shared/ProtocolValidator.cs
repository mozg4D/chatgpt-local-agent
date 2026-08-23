using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cla.Shared;

public static partial class ProtocolValidator
{
    private static readonly HashSet<string> JobKeys = ["protocol_version", "job_id", "timeout_ms", "actions", "metadata"];
    private static readonly HashSet<string> ActionKeys = ["id", "type", "timeout_ms", "params", "metadata"];

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,79}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdRegex();
    [GeneratedRegex("^[a-z][a-z0-9_.-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex TypeRegex();

    public static bool IsValidId(string value) => IdRegex().IsMatch(value);
    public static string JobFilename(string jobId) => $"cla-job--{jobId}.aijob";
    public static string ResultFilename(string jobId) => $"cla-result--{jobId}.airesult";

    public static JobSpec ParseAndValidate(ReadOnlyMemory<byte> bytes, string expectedJobId, CapabilityRegistry registry)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(bytes); }
        catch (JsonException ex) { throw new ProtocolException("BAD_JSON", ex.Message); }
        using (doc)
        {
            var root = doc.RootElement;
            RequireObject(root, "job");
            RejectUnknown(root, JobKeys, "job");
            RequireProperties(root, ["protocol_version", "job_id", "actions", "metadata"], "job");

            if (root.GetProperty("protocol_version").ValueKind != JsonValueKind.Number || !root.GetProperty("protocol_version").TryGetInt32(out var pv) || pv != 3)
                throw new ProtocolException("BAD_PROTOCOL", "protocol_version must be integer 3");
            var jobId = RequireString(root.GetProperty("job_id"), "job_id", 1, 80);
            if (!IsValidId(jobId)) throw new ProtocolException("BAD_JOB_ID", "job_id does not match the v3 identifier syntax");
            if (!string.Equals(jobId, expectedJobId, StringComparison.Ordinal)) throw new ProtocolException("JOB_ID_MISMATCH", "filename job id and payload job_id differ");

            long? timeout = null;
            if (root.TryGetProperty("timeout_ms", out var timeoutEl)) timeout = RequireTimeout(timeoutEl, "timeout_ms");

            var metadata = root.GetProperty("metadata");
            RequireObject(metadata, "metadata");
            if (metadata.TryGetProperty("title", out var title))
            {
                if (title.ValueKind != JsonValueKind.String) throw new ProtocolException("BAD_TITLE", "metadata.title must be a string");
                var value = title.GetString() ?? "";
                if (value.Length < 1 || value.Length > 120) throw new ProtocolException("BAD_TITLE", "metadata.title length must be 1..120");
                if (value.Contains('\r') || value.Contains('\n')) throw new ProtocolException("BAD_TITLE", "metadata.title must be a single line");
            }

            var actionsEl = root.GetProperty("actions");
            if (actionsEl.ValueKind != JsonValueKind.Array) throw new ProtocolException("BAD_ACTIONS", "actions must be an array");
            var count = actionsEl.GetArrayLength();
            if (count < 1 || count > 10_000) throw new ProtocolException("BAD_ACTIONS", "actions length must be 1..10000");
            var actions = new List<ActionSpec>(count);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var a in actionsEl.EnumerateArray())
            {
                RequireObject(a, "action");
                RejectUnknown(a, ActionKeys, "action");
                RequireProperties(a, ["id", "type", "params"], "action");
                var id = RequireString(a.GetProperty("id"), "action.id", 1, 80);
                if (!IsValidId(id)) throw new ProtocolException("BAD_ACTION_ID", $"Invalid action id: {id}");
                if (!ids.Add(id)) throw new ProtocolException("DUPLICATE_ACTION_ID", $"Duplicate action id: {id}");
                var type = RequireString(a.GetProperty("type"), "action.type", 1, 128);
                if (!TypeRegex().IsMatch(type)) throw new ProtocolException("BAD_ACTION_TYPE", $"Invalid action type: {type}");
                long? actionTimeout = null;
                if (a.TryGetProperty("timeout_ms", out var at)) actionTimeout = RequireTimeout(at, $"action {id}.timeout_ms");
                var p = a.GetProperty("params");
                RequireObject(p, $"action {id}.params");
                JsonElement? am = null;
                if (a.TryGetProperty("metadata", out var ame)) { RequireObject(ame, $"action {id}.metadata"); am = ame.Clone(); }
                var spec = new ActionSpec(id, type, actionTimeout, p.Clone(), am);
                registry.Validate(spec);
                actions.Add(spec);
            }
            return new JobSpec(3, jobId, timeout, actions, metadata.Clone());
        }
    }

    public static string ExtractJobIdFromFilename(string path)
    {
        var name = Path.GetFileName(path);
        const string p = "cla-job--"; const string s = ".aijob";
        if (!name.StartsWith(p, StringComparison.Ordinal) || !name.EndsWith(s, StringComparison.Ordinal))
            throw new ProtocolException("BAD_FILENAME", "Job filename must be cla-job--<job-id>.aijob");
        var id = name[p.Length..^s.Length];
        if (!IsValidId(id)) throw new ProtocolException("BAD_FILENAME", "Filename contains invalid job id");
        return id;
    }

    private static void RequireObject(JsonElement e, string name) { if (e.ValueKind != JsonValueKind.Object) throw new ProtocolException("BAD_TYPE", $"{name} must be an object"); }
    private static void RejectUnknown(JsonElement e, HashSet<string> allowed, string name)
    {
        foreach (var p in e.EnumerateObject()) if (!allowed.Contains(p.Name)) throw new ProtocolException("UNKNOWN_FIELD", $"Unknown {name} field: {p.Name}");
    }
    private static void RequireProperties(JsonElement e, string[] required, string name)
    {
        foreach (var r in required) if (!e.TryGetProperty(r, out _)) throw new ProtocolException("MISSING_FIELD", $"Missing {name}.{r}");
    }
    private static string RequireString(JsonElement e, string name, int min, int max)
    {
        if (e.ValueKind != JsonValueKind.String) throw new ProtocolException("BAD_TYPE", $"{name} must be a string");
        var s = e.GetString()!; if (s.Length < min || s.Length > max) throw new ProtocolException("BAD_LENGTH", $"{name} length must be {min}..{max}"); return s;
    }
    private static long RequireTimeout(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Number || !e.TryGetInt64(out var v) || v < 1 || v > ClaConstants.MaxTimeoutMs)
            throw new ProtocolException("BAD_TIMEOUT", $"{name} must be integer 1..{ClaConstants.MaxTimeoutMs}");
        return v;
    }
}

public sealed class ProtocolException(string code, string message) : Exception(message) { public string Code { get; } = code; }
