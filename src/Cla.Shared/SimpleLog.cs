using System.Text;

namespace Cla.Shared;

/// <summary>Small best-effort operational log. Logging must never become a control-plane failure.</summary>
public sealed class SimpleLog
{
    private readonly string _path;
    private readonly long _maxBytes;
    private readonly object _gate = new();

    public SimpleLog(string path, long maxBytes = 8 * 1024 * 1024)
    {
        _path = path;
        _maxBytes = Math.Max(64 * 1024, maxBytes);
        try { Directory.CreateDirectory(Path.GetDirectoryName(path)!); } catch { }
    }

    public void Info(string message) => Write("INFO", message);
    public void Error(string message) => Write("ERROR", message);

    public void Write(string level, string message)
    {
        try
        {
            lock (_gate)
            {
                RotateIfNeeded();
                var clean = (message ?? "").Replace("\0", "").Replace("\r", " ").Replace("\n", " ");
                var line = $"{DateTimeOffset.UtcNow:O} {level} {clean}\n";
                File.AppendAllText(_path, line, new UTF8Encoding(false));
            }
        }
        catch { }
    }

    private void RotateIfNeeded()
    {
        if (!File.Exists(_path) || new FileInfo(_path).Length < _maxBytes) return;
        var prior = _path + ".1";
        try { File.Move(_path, prior, true); } catch { }
    }
}
