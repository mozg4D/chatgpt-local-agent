namespace Cla.Shared;

public sealed class AppPaths
{
    public string DataRoot { get; }
    public string LedgerDir => Path.Combine(DataRoot, "ledger");
    public string LedgerPath => Path.Combine(LedgerDir, "jobs.jsonl");
    public string ResultsDir => Path.Combine(DataRoot, "results");
    public string ArtifactsDir => Path.Combine(DataRoot, "artifacts");
    public string SpoolDir => Path.Combine(DataRoot, "spool");
    public string ControlDir => Path.Combine(DataRoot, "control");
    public string LogsDir => Path.Combine(DataRoot, "logs");
    public string BrowserCommandsPath => Path.Combine(ControlDir, "browser-commands.jsonl");
    public string WorkSessionsPath => Path.Combine(ControlDir, "work-sessions.jsonl");
    public string WorkspacesPath => Path.Combine(ControlDir, "workspaces.jsonl");
    public string WorkspaceCheckpointDir => Path.Combine(ControlDir, "workspace-checkpoints");
    public string ControlStatePath => Path.Combine(ControlDir, "supervisor.json");
    public string WorkerLockPath => Path.Combine(ControlDir, "worker.lock");
    public string SupervisorLockPath => Path.Combine(ControlDir, "supervisor.lock");
    public string SupervisorLogPath => Path.Combine(LogsDir, "supervisor.log");
    public string WorkerLogPath => Path.Combine(LogsDir, "worker.log");

    public AppPaths(string? dataRoot = null)
    {
        DataRoot = dataRoot ?? Environment.GetEnvironmentVariable("CLA_DATA_ROOT") ?? DefaultDataRoot();
    }

    public void EnsureAll()
    {
        Directory.CreateDirectory(DataRoot);
        Directory.CreateDirectory(LedgerDir);
        Directory.CreateDirectory(ResultsDir);
        Directory.CreateDirectory(ArtifactsDir);
        Directory.CreateDirectory(SpoolDir);
        Directory.CreateDirectory(ControlDir);
        Directory.CreateDirectory(LogsDir);
        Directory.CreateDirectory(WorkspaceCheckpointDir);
    }

    public string ResultPath(string jobId) => Path.Combine(ResultsDir, $"cla-result--{jobId}.airesult");
    public string JobArtifactDir(string jobId)
    {
        var p = Path.Combine(ArtifactsDir, jobId);
        Directory.CreateDirectory(p);
        return p;
    }

    private static string DefaultDataRoot()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local)) local = Path.GetTempPath();
        return Path.Combine(local, "ChatGPT Local Agent", "data-v3");
    }
}
