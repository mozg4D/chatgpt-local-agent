using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Cla.Shared;

namespace Cla.Supervisor;

/// <summary>
/// Owns exactly one worker process. Startup is serialized through the health barrier so callers
/// can never observe "started" before the worker is actually accepting authenticated requests.
/// STOP flips StartsAllowed before waiting for the gate, which causes an in-flight startup to abort.
/// </summary>
public sealed class WorkerHost : IAsyncDisposable
{
    private readonly AppPaths _paths;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly SimpleLog? _log;
    private Process? _process;
    private WindowsJob? _job;
    private string? _token;
    private volatile bool _startsAllowed;
    private volatile bool _hardStopFailed;

    public WorkerHost(AppPaths paths, SimpleLog? log = null) { _paths = paths; _log = log; }
    public bool IsRunning
    {
        get
        {
            var process = _process;
            if (process is null) return false;
            try { return !process.HasExited; }
            catch { return false; }
        }
    }
    public bool StartsAllowed => _startsAllowed;
    public void SetStartsAllowed(bool allowed) => _startsAllowed = allowed;

    public async Task EnsureStartedAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!_startsAllowed) throw new InvalidOperationException("Worker starts are disabled.");
            if (_hardStopFailed)
            {
                if (IsRunning) throw new InvalidOperationException("A previous hard STOP failed; refusing to reuse or replace the surviving worker process.");
                CleanupCurrent();
                _hardStopFailed = false;
            }
            if (IsRunning) return; // any non-poisoned process visible here has already passed the health barrier
            CleanupCurrent();
            if (!_startsAllowed) throw new InvalidOperationException("Worker starts are disabled.");

            _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            var exe = Environment.GetEnvironmentVariable("CLA_WORKER_EXE") ?? Path.Combine(AppContext.BaseDirectory, "Cla.Worker.exe");
            if (!File.Exists(exe)) throw new FileNotFoundException("Cla.Worker executable not found. Set CLA_WORKER_EXE for development.", exe);

            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory
            };
            psi.Environment["CLA_WORKER_TOKEN"] = _token;
            psi.Environment["CLA_DATA_ROOT"] = _paths.DataRoot;

            _process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start worker");
            _log?.Info($"Worker process started pid={_process.Id}; entering Job Object and health barrier.");
            _job = new WindowsJob();
            try { _job.Assign(_process); }
            catch
            {
                KillCurrentNoThrow();
                CleanupCurrent();
                throw;
            }

            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            Exception? last = null;
            while (DateTimeOffset.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                if (!_startsAllowed) throw new OperationCanceledException("Worker start superseded by STOP/DISARM.");
                if (!IsRunning) throw new InvalidOperationException("Worker exited during startup.", last);
                try
                {
                    using var response = await SendCurrentAsync(HttpMethod.Get, "/internal/v3/health", null, ct);
                    if (response.IsSuccessStatusCode) { _hardStopFailed = false; _log?.Info($"Worker healthy pid={_process?.Id}."); return; }
                    last = new InvalidOperationException($"Worker health returned HTTP {(int)response.StatusCode}.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { last = ex; }
                await Task.Delay(100, ct);
            }
            throw new InvalidOperationException("Worker did not become healthy.", last);
        }
        catch
        {
            // Never wait indefinitely for failed-start cleanup while holding the startup gate.
            // Issue the kill immediately. If the process has not exited yet, retain the handles and
            // poison the host; the canonical StopHardAsync path owns the bounded 5 s verification.
            _log?.Error("Worker startup failed; issuing hard kill for the candidate process.");
            KillCurrentNoThrow();
            if (IsRunning)
            {
                _hardStopFailed = true;
                _log?.Error("Failed-start worker is still alive; host poisoned pending bounded STOP cleanup.");
            }
            else
            {
                CleanupCurrent();
            }
            throw;
        }
        finally { _gate.Release(); }
    }

    public async Task StopHardAsync(CancellationToken ct = default)
    {
        // This write intentionally happens before the gate: an in-flight health loop sees it and
        // aborts instead of making emergency STOP wait for the full startup timeout.
        _startsAllowed = false;
        await _gate.WaitAsync(ct);
        try
        {
            var process = _process;
            KillCurrentNoThrow();
            if (process is not null)
            {
                var wait = WaitForExitNoThrowAsync(process);
                var completed = await Task.WhenAny(wait, Task.Delay(TimeSpan.FromSeconds(5), ct));
                if (completed != wait && IsRunning)
                {
                    _hardStopFailed = true;
                    _log?.Error("Hard STOP did not terminate worker tree within 5 seconds; host poisoned until process exits.");
                    throw new TimeoutException("Worker process tree did not exit within 5 seconds after hard STOP.");
                }
                await wait;
            }
            CleanupCurrent();
            _hardStopFailed = false;
            _log?.Info("Worker process tree stopped.");
        }
        finally { _gate.Release(); }
    }

    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken ct = default)
    {
        if (!IsRunning || _token is null) throw new InvalidOperationException("Worker is not running");
        return SendCurrentAsync(method, path, content, ct);
    }

    public Task<HttpResponseMessage> PostJsonAsync<T>(string path, T body, CancellationToken ct = default)
        => SendAsync(HttpMethod.Post, path, JsonContent.Create(body), ct);

    private async Task<HttpResponseMessage> SendCurrentAsync(HttpMethod method, string path, HttpContent? content, CancellationToken ct)
    {
        var token = _token ?? throw new InvalidOperationException("Worker token is unavailable");
        using var request = new HttpRequestMessage(method, $"http://127.0.0.1:{ClaConstants.WorkerPort}{path}") { Content = content };
        request.Headers.Add("X-CLA-Worker-Token", token);
        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private static async Task WaitForExitNoThrowAsync(Process process)
    {
        try { await process.WaitForExitAsync(CancellationToken.None); } catch { }
    }

    private void KillCurrentNoThrow()
    {
        if (_job is not null) { try { _job.Kill(); } catch { } }
        var process = _process;
        if (process is not null) { try { if (!process.HasExited) process.Kill(true); } catch { } }
    }

    private void CleanupCurrent()
    {
        _job?.Dispose(); _job = null;
        _process?.Dispose(); _process = null;
        _token = null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopHardAsync(CancellationToken.None);
        _http.Dispose();
        _gate.Dispose();
    }
}
