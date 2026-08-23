namespace Cla.Supervisor;

public sealed class HeartbeatState
{
    private readonly object _gate=new();
    private DateTimeOffset? _lastSeen; private string? _url;
    public void Touch(string? url){lock(_gate){_lastSeen=DateTimeOffset.UtcNow;_url=url;}}
    public object Snapshot(){lock(_gate){var connected=_lastSeen is { } t && DateTimeOffset.UtcNow-t<TimeSpan.FromSeconds(15);return new{extension_connected=connected,last_extension_seen=_lastSeen,chat_url=_url};}}
}
