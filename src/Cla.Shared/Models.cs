using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cla.Shared;

public sealed record JobSpec(
    int ProtocolVersion,
    string JobId,
    long? TimeoutMs,
    IReadOnlyList<ActionSpec> Actions,
    JsonElement Metadata);

public sealed record ActionSpec(
    string Id,
    string Type,
    long? TimeoutMs,
    JsonElement Params,
    JsonElement? Metadata);

public sealed class LedgerRecord
{
    [JsonPropertyName("version")] public int Version { get; set; } = ClaConstants.LedgerVersion;
    [JsonPropertyName("job_id")] public string JobId { get; set; } = "";
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "RECEIVED";
    [JsonPropertyName("chat_identity")] public string? ChatIdentity { get; set; }
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("timestamps")] public LedgerTimestamps Timestamps { get; set; } = new();
    [JsonPropertyName("current_action"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] public int? CurrentAction { get; set; }
    [JsonPropertyName("current_action_id")] public string? CurrentActionId { get; set; }
    [JsonPropertyName("total_actions")] public int TotalActions { get; set; }
    [JsonPropertyName("result_path")] public string? ResultPath { get; set; }
    [JsonPropertyName("result_sha256")] public string? ResultSha256 { get; set; }
    [JsonPropertyName("error")] public ErrorInfo? Error { get; set; }
    [JsonPropertyName("delivery")] public DeliveryState Delivery { get; set; } = new();

    public LedgerRecord Clone() => JsonSerializer.Deserialize<LedgerRecord>(JsonSerializer.Serialize(this, JsonDefaults.Options), JsonDefaults.Options)!;
}

public sealed class LedgerTimestamps
{
    [JsonPropertyName("received_at")] public DateTimeOffset ReceivedAt { get; set; }
    [JsonPropertyName("started_at")] public DateTimeOffset? StartedAt { get; set; }
    [JsonPropertyName("finished_at")] public DateTimeOffset? FinishedAt { get; set; }
    [JsonPropertyName("updated_at")] public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class DeliveryState
{
    [JsonPropertyName("status")] public string Status { get; set; } = "NONE";
    [JsonPropertyName("attempts")] public int Attempts { get; set; }
    [JsonPropertyName("last_attempt_at")] public DateTimeOffset? LastAttemptAt { get; set; }
    [JsonPropertyName("delivered_at")] public DateTimeOffset? DeliveredAt { get; set; }
    [JsonPropertyName("session_id"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? SessionId { get; set; }
    [JsonPropertyName("lease_expires_at"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] public DateTimeOffset? LeaseExpiresAt { get; set; }
}

public sealed class ResultDocument
{
    [JsonPropertyName("protocol_version")] public int ProtocolVersion { get; set; } = 3;
    [JsonPropertyName("job_id")] public string JobId { get; set; } = "";
    [JsonPropertyName("job_sha256")] public string JobSha256 { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "FAILED";
    [JsonPropertyName("timestamps")] public ResultTimestamps Timestamps { get; set; } = new();
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
    [JsonPropertyName("actions")] public List<ActionResult> Actions { get; set; } = [];
    [JsonPropertyName("artifacts")] public List<ArtifactRef> Artifacts { get; set; } = [];
    [JsonPropertyName("error")] public ErrorInfo? Error { get; set; }
    [JsonPropertyName("metadata")] public Dictionary<string, object?> Metadata { get; set; } = [];
}

public sealed class ResultTimestamps
{
    [JsonPropertyName("received_at")] public DateTimeOffset ReceivedAt { get; set; }
    [JsonPropertyName("started_at")] public DateTimeOffset? StartedAt { get; set; }
    [JsonPropertyName("finished_at")] public DateTimeOffset FinishedAt { get; set; }
}

public sealed class ActionResult
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "PENDING";
    [JsonPropertyName("duration_ms")] public long DurationMs { get; set; }
    [JsonPropertyName("summary")] public string? Summary { get; set; }
    [JsonPropertyName("error")] public ErrorInfo? Error { get; set; }
}

public sealed class ArtifactRef
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("path")] public string? Path { get; set; }
    [JsonPropertyName("mime")] public string? Mime { get; set; }
    [JsonPropertyName("size_bytes")] public long? SizeBytes { get; set; }
    [JsonPropertyName("sha256")] public string? Sha256 { get; set; }
}

public sealed class ErrorInfo
{
    [JsonPropertyName("code")] public string Code { get; set; } = "ERROR";
    [JsonPropertyName("message")] public string Message { get; set; } = "";
    [JsonPropertyName("phase")] public string? Phase { get; set; }
    [JsonPropertyName("action_id")] public string? ActionId { get; set; }
}

public sealed record CapabilityOutcome(string Summary, IReadOnlyList<ArtifactRef>? Artifacts = null);

public sealed class CapabilityException(string code, string message, IReadOnlyList<ArtifactRef>? artifacts = null) : Exception(message)
{
    public string Code { get; } = code;
    public IReadOnlyList<ArtifactRef> Artifacts { get; } = artifacts ?? [];
}

public sealed class CapabilityCancelledException(IReadOnlyList<ArtifactRef>? artifacts, CancellationToken cancellationToken) : OperationCanceledException("Capability cancelled after preserving partial artifacts.", null, cancellationToken)
{
    public IReadOnlyList<ArtifactRef> Artifacts { get; } = artifacts ?? [];
}
