using System.Text.Json;
using Cla.Shared;

namespace Cla.Supervisor;

/// <summary>
/// Minimal user-facing console: one extension/path line, then job lines.
/// Operational diagnostics remain in the rotating log files.
/// </summary>
public sealed class ConsoleTaskView
{
    private readonly WorkerHost _worker;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private readonly HashSet<string> _terminalPrinted = new(StringComparer.Ordinal);
    private string? _activeId;
    private int _lineWidth;

    public ConsoleTaskView(WorkerHost worker, string extensionPath)
    {
        _worker = worker;
        Console.WriteLine("chrome://extensions/");
        Console.WriteLine("Dev mode -> Load unpacked");
        Console.WriteLine(extensionPath);
        Console.WriteLine();
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_worker.IsRunning)
                {
                    using var response = await _worker.SendAsync(HttpMethod.Get, "/internal/v3/tasks/recent?limit=32", null, ct);
                    if (response.IsSuccessStatusCode)
                    {
                        var json = await response.Content.ReadAsStringAsync(ct);
                        using var doc = JsonDocument.Parse(json);
                        if (doc.RootElement.ValueKind == JsonValueKind.Array)
                        {
                            var tasks = doc.RootElement.EnumerateArray().Select(Parse).Where(x => x is not null).Cast<TaskRow>()
                                .OrderBy(x => x.ReceivedAt).ToList();
                            Render(tasks);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch { /* console view must never affect the agent */ }

            try { await Task.Delay(250, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        }
    }

    private void Render(IReadOnlyList<TaskRow> tasks)
    {
        foreach (var task in tasks)
        {
            if (task.ReceivedAt < _startedAt && IsTerminal(task.Status))
            {
                _terminalPrinted.Add(task.JobId);
                continue;
            }

            if (IsTerminal(task.Status))
            {
                if (_terminalPrinted.Contains(task.JobId)) continue;
                if (_activeId == task.JobId) FinalizeActive(task);
                else WriteFinal(task);
                _terminalPrinted.Add(task.JobId);
                continue;
            }

            if (task.Status is not ("VALIDATED" or "RUNNING")) continue;
            if (_activeId != task.JobId)
            {
                if (_activeId is not null) EndActiveLine();
                _activeId = task.JobId;
                _lineWidth = 0;
            }
            WriteActive(task);
        }
    }

    private void WriteActive(TaskRow task)
    {
        var progress = task.TotalActions > 0 && task.CurrentAction is { } current
            ? $" [{Math.Min(current + 1, task.TotalActions)}/{task.TotalActions}]"
            : task.TotalActions > 0 ? $" [0/{task.TotalActions}]" : "";
        var action = string.IsNullOrWhiteSpace(task.ActionId) ? "" : $" · {task.ActionId}";
        WriteInPlace($"{task.Title}{progress} · {task.Status}{action}");
    }

    private void FinalizeActive(TaskRow task)
    {
        WriteInPlace(FinalText(task));
        Console.WriteLine();
        _activeId = null;
        _lineWidth = 0;
    }

    private void WriteFinal(TaskRow task)
    {
        Console.WriteLine(FinalText(task));
    }

    private static string FinalText(TaskRow task)
    {
        var elapsed = task.StartedAt is { } start && task.FinishedAt is { } finish
            ? $" · {FormatDuration(finish - start)}"
            : "";
        if (task.Status == "COMPLETED") return $"{task.Title} · SUCCESS{elapsed}";
        var detail = task.Status == "FAILED" && !string.IsNullOrWhiteSpace(task.Error) ? $" · {task.Error}" : $" · {task.Status}";
        return $"{task.Title} · FAIL{detail}{elapsed}";
    }

    private void WriteInPlace(string text)
    {
        try
        {
            var clean = OneLine(text);
            var width = Math.Max(_lineWidth, clean.Length);
            Console.Write('\r');
            Console.Write(clean.PadRight(width));
            _lineWidth = clean.Length;
        }
        catch { }
    }

    private void EndActiveLine()
    {
        try { Console.WriteLine(); } catch { }
        _activeId = null;
        _lineWidth = 0;
    }

    private static TaskRow? Parse(JsonElement e)
    {
        try
        {
            var jobId = e.GetProperty("job_id").GetString() ?? "job";
            var title = e.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            var status = e.GetProperty("status").GetString() ?? "UNKNOWN";
            int? current = e.TryGetProperty("current_action", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : null;
            var total = e.TryGetProperty("total_actions", out var totalEl) && totalEl.ValueKind == JsonValueKind.Number ? totalEl.GetInt32() : 0;
            var action = e.TryGetProperty("action_id", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            var received = e.GetProperty("received_at").GetDateTimeOffset();
            DateTimeOffset? started = e.TryGetProperty("started_at", out var st) && st.ValueKind == JsonValueKind.String ? st.GetDateTimeOffset() : null;
            DateTimeOffset? finished = e.TryGetProperty("finished_at", out var fi) && fi.ValueKind == JsonValueKind.String ? fi.GetDateTimeOffset() : null;
            var error = e.TryGetProperty("error", out var er) && er.ValueKind == JsonValueKind.String ? er.GetString() : null;
            return new(jobId, OneLine(string.IsNullOrWhiteSpace(title) ? jobId : title!), status, current, total, action, received, started, finished, error);
        }
        catch { return null; }
    }

    private static bool IsTerminal(string status) => status is "COMPLETED" or "FAILED" or "TIMED_OUT" or "CANCELLED" or "INTERRUPTED";
    private static string OneLine(string value) => value.Replace('\r', ' ').Replace('\n', ' ').Trim();
    private static string FormatDuration(TimeSpan value)
    {
        if (value.TotalHours >= 1) return $"{(int)value.TotalHours}h {value.Minutes}m {value.Seconds}s";
        if (value.TotalMinutes >= 1) return $"{(int)value.TotalMinutes}m {value.Seconds}s";
        if (value.TotalSeconds >= 1) return $"{value.TotalSeconds:0.0}s";
        return $"{Math.Max(0, value.TotalMilliseconds):0}ms";
    }

    private sealed record TaskRow(string JobId, string Title, string Status, int? CurrentAction, int TotalActions, string? ActionId,
        DateTimeOffset ReceivedAt, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt, string? Error);
}
