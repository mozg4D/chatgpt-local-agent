using System.Text;
using System.Text.Json;

namespace Cla.Shared;

public enum ClaimDisposition { New, Duplicate, Conflict }
public sealed record ClaimResult(ClaimDisposition Disposition, LedgerRecord Record);

public sealed class JournalLedger
{
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, LedgerRecord> _records = new(StringComparer.Ordinal);
    private readonly long _minimumCompactionThresholdBytes;
    private long _nextCompactionBytes;

    public JournalLedger(string path, long compactionThresholdBytes = 67_108_864)
    {
        if (compactionThresholdBytes < 4_096) throw new ArgumentOutOfRangeException(nameof(compactionThresholdBytes));
        _path = path;
        _minimumCompactionThresholdBytes = compactionThresholdBytes;
        _nextCompactionBytes = compactionThresholdBytes;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Load();
        CompactIfNeeded(forceIfAboveThreshold: true);
    }

    public IReadOnlyList<LedgerRecord> Snapshot()
    {
        lock (_records) return _records.Values.Select(x => x.Clone()).ToList();
    }

    public LedgerRecord? Get(string id)
    {
        lock (_records) return _records.TryGetValue(id, out var r) ? r.Clone() : null;
    }

    public async Task<ClaimResult> ClaimAsync(string id, string sha, string? chatIdentity, int totalActions, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_records.TryGetValue(id, out var existing))
            {
                return new(existing.Sha256 == sha ? ClaimDisposition.Duplicate : ClaimDisposition.Conflict, existing.Clone());
            }
            var now = DateTimeOffset.UtcNow;
            var rec = new LedgerRecord
            {
                JobId = id, Sha256 = sha, Status = "RECEIVED", ChatIdentity = chatIdentity, TotalActions = totalActions,
                Timestamps = new() { ReceivedAt = now, UpdatedAt = now }, Delivery = new() { Status = "NONE" }
            };
            AppendLocked(rec); return new(ClaimDisposition.New, rec.Clone());
        }
        finally { _gate.Release(); }
    }

    public async Task<LedgerRecord> MutateAsync(string id, Action<LedgerRecord> mutate, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!_records.TryGetValue(id, out var cur)) throw new KeyNotFoundException(id);
            var next = cur.Clone(); mutate(next); next.Timestamps.UpdatedAt = DateTimeOffset.UtcNow; AppendLocked(next); return next.Clone();
        }
        finally { _gate.Release(); }
    }

    public async Task<LedgerRecord?> ClaimDeliveryAsync(string id, string sessionId, TimeSpan lease, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!_records.TryGetValue(id, out var cur) || !WorkerEngine.IsTerminal(cur.Status) || cur.Delivery.Status == "DELIVERED") return null;
            var now = DateTimeOffset.UtcNow;
            if (cur.Delivery.Status == "IN_FLIGHT" && cur.Delivery.LeaseExpiresAt > now && !string.Equals(cur.Delivery.SessionId, sessionId, StringComparison.Ordinal)) return null;
            var next = cur.Clone();
            next.Delivery.Status = "IN_FLIGHT"; next.Delivery.Attempts++; next.Delivery.LastAttemptAt = now; next.Delivery.SessionId = sessionId; next.Delivery.LeaseExpiresAt = now + lease;
            next.Timestamps.UpdatedAt = now; AppendLocked(next); return next.Clone();
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> AckDeliveryAsync(string id, string sessionId, bool visibleProof, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!_records.TryGetValue(id, out var cur) || !WorkerEngine.IsTerminal(cur.Status)) return false;
            if (cur.Delivery.Status == "DELIVERED") return true;
            var sessionMatches = cur.Delivery.Status == "IN_FLIGHT" && string.Equals(cur.Delivery.SessionId, sessionId, StringComparison.Ordinal);
            if (!sessionMatches && !(visibleProof && cur.Delivery.Attempts > 0)) return false;
            var next = cur.Clone(); var now = DateTimeOffset.UtcNow;
            next.Delivery.Status = "DELIVERED"; next.Delivery.DeliveredAt = now; next.Delivery.SessionId = null; next.Delivery.LeaseExpiresAt = null; next.Timestamps.UpdatedAt = now;
            AppendLocked(next); return true;
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> ReleaseDeliveryAsync(string id, string sessionId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!_records.TryGetValue(id, out var cur) || cur.Delivery.Status != "IN_FLIGHT" || !string.Equals(cur.Delivery.SessionId, sessionId, StringComparison.Ordinal)) return false;
            var next = cur.Clone(); next.Delivery.Status = "ERROR"; next.Delivery.SessionId = null; next.Delivery.LeaseExpiresAt = null; next.Timestamps.UpdatedAt = DateTimeOffset.UtcNow; AppendLocked(next); return true;
        }
        finally { _gate.Release(); }
    }

    public IReadOnlyList<LedgerRecord> Deliverable()
    {
        var now = DateTimeOffset.UtcNow;
        lock (_records)
        {
            return _records.Values.Where(r => WorkerEngine.IsTerminal(r.Status) && r.Delivery.Status != "DELIVERED" && (r.Delivery.Status != "IN_FLIGHT" || r.Delivery.LeaseExpiresAt <= now))
                .OrderBy(r => r.Timestamps.FinishedAt ?? r.Timestamps.UpdatedAt).Select(r => r.Clone()).ToList();
        }
    }

    private void Load()
    {
        if (!File.Exists(_path)) return;
        var bytes = File.ReadAllBytes(_path);
        if (bytes.Length == 0) return;
        if (bytes[^1] != (byte)'\n')
        {
            var lastNl = Array.LastIndexOf(bytes, (byte)'\n');
            var goodLen = lastNl + 1;
            var torn = bytes[goodLen..];
            if (torn.Length > 0)
            {
                File.WriteAllBytes(_path + $".torn-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}", torn);
                using var fs = new FileStream(_path, FileMode.Open, FileAccess.Write, FileShare.Read); fs.SetLength(goodLen); fs.Flush(true);
            }
            bytes = bytes[..goodLen];
        }
        if (bytes.Length == 0) return;
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("Ledger contains invalid UTF-8 in the durable prefix.", ex); }
        var lineNo = 0;
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            lineNo++;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.GetProperty("op").GetString() != "UPSERT") throw new InvalidDataException("unknown op");
                var rec = root.GetProperty("record").Deserialize<LedgerRecord>(JsonDefaults.Options) ?? throw new InvalidDataException("null record");
                ValidateRecord(rec); _records[rec.JobId] = rec;
            }
            catch (Exception ex) { throw new InvalidDataException($"Ledger corruption at complete line {lineNo}: {ex.Message}", ex); }
        }
    }

    private void AppendLocked(LedgerRecord rec)
    {
        ValidateRecord(rec);
        var line = JsonSerializer.Serialize(new JournalEntry { Op = "UPSERT", Record = rec }, JsonDefaults.Options) + "\n";
        var bytes = new UTF8Encoding(false).GetBytes(line);
        using (var fs = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read, 16 * 1024, FileOptions.WriteThrough)) { fs.Write(bytes); fs.Flush(true); }
        lock (_records) _records[rec.JobId] = rec.Clone();
        CompactIfNeeded(forceIfAboveThreshold: false);
    }

    private void CompactIfNeeded(bool forceIfAboveThreshold)
    {
        long length;
        try { length = File.Exists(_path) ? new FileInfo(_path).Length : 0; }
        catch { return; }
        if (length < _nextCompactionBytes && !(forceIfAboveThreshold && length >= _minimumCompactionThresholdBytes)) return;

        List<LedgerRecord> latest;
        lock (_records) latest = _records.Values.OrderBy(r => r.JobId, StringComparer.Ordinal).Select(r => r.Clone()).ToList();
        var tmp = _path + $".compact-{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.WriteThrough))
            {
                foreach (var record in latest)
                {
                    ValidateRecord(record);
                    var json = JsonSerializer.Serialize(new JournalEntry { Op = "UPSERT", Record = record }, JsonDefaults.Options) + "\n";
                    var line = new UTF8Encoding(false).GetBytes(json);
                    fs.Write(line);
                }
                fs.Flush(true);
            }
            File.Move(tmp, _path, true);
            var compacted = new FileInfo(_path).Length;
            // If the durable tombstones themselves are large, don't compact on every future UPSERT.
            _nextCompactionBytes = Math.Max(_minimumCompactionThresholdBytes, Math.Max(compacted + _minimumCompactionThresholdBytes, compacted * 2));
        }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
    }

    private static void ValidateRecord(LedgerRecord r)
    {
        if (r.Version != ClaConstants.LedgerVersion || !ProtocolValidator.IsValidId(r.JobId) || !IsLowerSha256(r.Sha256))
            throw new InvalidDataException("invalid ledger record identity");
        if (!WorkerEngine.AllStatuses.Contains(r.Status)) throw new InvalidDataException("invalid ledger status");
        if (r.ChatIdentity is { Length: > 1024 }) throw new InvalidDataException("chat_identity too long");
        if (r.Title is { Length: > 120 }) throw new InvalidDataException("title too long");
        if (r.Timestamps.ReceivedAt == default || r.Timestamps.UpdatedAt == default) throw new InvalidDataException("ledger timestamps missing");
        if (r.TotalActions < 0 || r.TotalActions > 10_000) throw new InvalidDataException("invalid total_actions");
        if (r.CurrentAction is { } current && (current < 0 || current >= r.TotalActions)) throw new InvalidDataException("invalid current_action");
        if (r.CurrentActionId is { } actionId && !ProtocolValidator.IsValidId(actionId)) throw new InvalidDataException("invalid current_action_id");
        if (r.ResultSha256 is { } resultSha && !IsLowerSha256(resultSha)) throw new InvalidDataException("invalid result_sha256");
        if (!(new[] { "NONE", "PENDING", "IN_FLIGHT", "DELIVERED", "ERROR" }).Contains(r.Delivery.Status)) throw new InvalidDataException("invalid delivery status");
        if (r.Delivery.Attempts < 0) throw new InvalidDataException("invalid delivery attempts");
        if (r.Delivery.SessionId is { Length: > 256 }) throw new InvalidDataException("delivery session_id too long");

        var terminal = WorkerEngine.IsTerminal(r.Status);
        if (terminal)
        {
            if (r.Timestamps.FinishedAt is null || string.IsNullOrWhiteSpace(r.ResultPath) || r.ResultSha256 is null)
                throw new InvalidDataException("terminal ledger record lacks durable result identity");
            if (r.Delivery.Status == "NONE") throw new InvalidDataException("terminal ledger record lacks delivery state");
        }
        else if (r.Delivery.Status != "NONE") throw new InvalidDataException("nonterminal record has delivery state");

        if (r.Delivery.Status == "IN_FLIGHT")
        {
            if (string.IsNullOrWhiteSpace(r.Delivery.SessionId) || r.Delivery.LeaseExpiresAt is null)
                throw new InvalidDataException("IN_FLIGHT delivery lacks session/lease");
        }
        else if (r.Delivery.SessionId is not null || r.Delivery.LeaseExpiresAt is not null)
            throw new InvalidDataException("non-IN_FLIGHT delivery retains session/lease");

        if (r.Delivery.Status == "DELIVERED" && r.Delivery.DeliveredAt is null)
            throw new InvalidDataException("DELIVERED state lacks delivered_at");
    }

    private static bool IsLowerSha256(string value)
    {
        if (value.Length != 64) return false;
        foreach (var c in value) if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
        return true;
    }

    private sealed class JournalEntry { public string Op { get; set; } = "UPSERT"; public LedgerRecord Record { get; set; } = new(); }
}
