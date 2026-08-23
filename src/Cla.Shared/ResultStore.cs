using System.Text;
using System.Text.Json;

namespace Cla.Shared;

public sealed class ResultStore(AppPaths paths)
{
    private static readonly HashSet<string> TopKeys = ["protocol_version","job_id","job_sha256","status","timestamps","summary","actions","artifacts","error","metadata"];

    public (string Path, string Sha256) Write(ResultDocument result)
    {
        var path = paths.ResultPath(result.JobId);
        var json = JsonSerializer.Serialize(result, JsonDefaults.Pretty) + "\n";
        AtomicFile.WriteUtf8Durable(path, json);
        var bytes = new UTF8Encoding(false).GetBytes(json);
        return (path, HashUtil.Sha256Hex(bytes));
    }

    public ResultDocument? TryReadValidated(string path, string expectedJobId, string expectedJobSha)
    {
        try
        {
            if (new FileInfo(path).Length > WorkerEngine.MaxJobBytes) return null;
            var bytes = File.ReadAllBytes(path);
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            foreach (var p in root.EnumerateObject()) if (!TopKeys.Contains(p.Name)) return null;
            foreach (var key in new[] {"protocol_version","job_id","job_sha256","status","timestamps","summary","actions","artifacts"}) if (!root.TryGetProperty(key, out _)) return null;
            if (root.GetProperty("protocol_version").ValueKind != JsonValueKind.Number || !root.GetProperty("protocol_version").TryGetInt32(out var pv) || pv != 3) return null;
            if (root.GetProperty("job_id").ValueKind != JsonValueKind.String || root.GetProperty("job_id").GetString() != expectedJobId) return null;
            if (root.GetProperty("job_sha256").ValueKind != JsonValueKind.String || root.GetProperty("job_sha256").GetString() != expectedJobSha) return null;
            if (root.GetProperty("status").ValueKind != JsonValueKind.String || !WorkerEngine.IsTerminal(root.GetProperty("status").GetString() ?? "")) return null;
            if (root.GetProperty("summary").ValueKind != JsonValueKind.String || root.GetProperty("summary").GetString()!.Length > 4096) return null;
            if (root.GetProperty("actions").ValueKind != JsonValueKind.Array || root.GetProperty("artifacts").ValueKind != JsonValueKind.Array) return null;
            var ts = root.GetProperty("timestamps");
            if (ts.ValueKind != JsonValueKind.Object || !ts.TryGetProperty("received_at", out _) || !ts.TryGetProperty("finished_at", out _)) return null;
            var result = root.Deserialize<ResultDocument>(JsonDefaults.Options);
            if (result is null || result.ProtocolVersion != 3 || result.JobId != expectedJobId || result.JobSha256 != expectedJobSha || !WorkerEngine.IsTerminal(result.Status)) return null;
            if (result.Timestamps.ReceivedAt == default || result.Timestamps.FinishedAt == default) return null;
            return result;
        }
        catch { return null; }
    }

    public string ReadRaw(string path) => File.ReadAllText(path);
}
