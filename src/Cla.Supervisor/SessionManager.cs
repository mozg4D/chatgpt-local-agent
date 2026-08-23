using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Cla.Supervisor;

public sealed class SessionManager
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _tokens = new(StringComparer.Ordinal);
    public string Issue()
    {
        Cleanup(); var token=Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(); _tokens[token]=DateTimeOffset.UtcNow.AddHours(12); return token;
    }
    public bool Validate(string? token)
    {
        if(string.IsNullOrWhiteSpace(token))return false; Cleanup(); return _tokens.TryGetValue(token,out var exp)&&exp>DateTimeOffset.UtcNow;
    }
    private void Cleanup(){var now=DateTimeOffset.UtcNow;foreach(var kv in _tokens)if(kv.Value<=now)_tokens.TryRemove(kv.Key,out _);}
}
