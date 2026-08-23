using System.Text.Json;
using Cla.Shared;

namespace Cla.Supervisor;

public sealed class ControlStateStore
{
    private readonly string _path; private readonly object _gate=new();
    public ControlStateStore(AppPaths paths){_path=paths.ControlStatePath;}
    public bool Armed { get { lock(_gate)return Load().Armed; } }
    public void SetArmed(bool value){lock(_gate){var s=Load();s.Armed=value;s.UpdatedAt=DateTimeOffset.UtcNow;AtomicFile.WriteUtf8Durable(_path,JsonSerializer.Serialize(s,JsonDefaults.Pretty)+"\n");}}
    private State Load(){try{if(File.Exists(_path))return JsonSerializer.Deserialize<State>(File.ReadAllText(_path),JsonDefaults.Options)??new();}catch{}return new();}
    private sealed class State{public bool Armed{get;set;}=false;public DateTimeOffset UpdatedAt{get;set;}=DateTimeOffset.UtcNow;}
}
