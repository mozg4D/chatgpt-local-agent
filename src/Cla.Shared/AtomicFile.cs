using System.Text;

namespace Cla.Shared;

public static class AtomicFile
{
    public static void WriteUtf8Durable(string path, string text, bool overwrite = true, bool ensureParent = true)
    {
        var bytes = new UTF8Encoding(false).GetBytes(text);
        WriteBytesDurable(path, bytes, overwrite, ensureParent);
    }

    public static void WriteBytesDurable(string path, ReadOnlySpan<byte> bytes, bool overwrite = true, bool ensureParent = true)
    {
        var full=Path.GetFullPath(path); var dir=Path.GetDirectoryName(full)!; if(ensureParent)Directory.CreateDirectory(dir);
        var tmp=Path.Combine(dir,$".{Path.GetFileName(full)}.tmp-{Guid.NewGuid():N}");
        try
        {
            using(var fs=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None,16*1024,FileOptions.WriteThrough)){fs.Write(bytes);fs.Flush(true);}
            File.Move(tmp,full,overwrite);
        }
        finally{try{if(File.Exists(tmp))File.Delete(tmp);}catch{}}
    }

    public static async Task WriteBytesDurableAsync(string path, ReadOnlyMemory<byte> bytes, bool overwrite, bool ensureParent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var full=Path.GetFullPath(path); var dir=Path.GetDirectoryName(full)!;
        if(ensureParent){ct.ThrowIfCancellationRequested();Directory.CreateDirectory(dir);}
        var tmp=Path.Combine(dir,$".{Path.GetFileName(full)}.tmp-{Guid.NewGuid():N}");
        try
        {
            await using(var fs=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None,64*1024,FileOptions.Asynchronous|FileOptions.WriteThrough)){await fs.WriteAsync(bytes,ct);fs.Flush(true);}
            ct.ThrowIfCancellationRequested();
            File.Move(tmp,full,overwrite);
        }
        finally{try{if(File.Exists(tmp))File.Delete(tmp);}catch{}}
    }

    public static async Task CopyFileDurableAsync(string source,string destination,bool overwrite,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var full=Path.GetFullPath(destination);var dir=Path.GetDirectoryName(full)!;ct.ThrowIfCancellationRequested();Directory.CreateDirectory(dir);var tmp=Path.Combine(dir,$".{Path.GetFileName(full)}.tmp-{Guid.NewGuid():N}");
        try
        {
            await using(var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,64*1024,FileOptions.Asynchronous|FileOptions.SequentialScan))
            await using(var output=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None,64*1024,FileOptions.Asynchronous|FileOptions.WriteThrough))
            {await input.CopyToAsync(output,64*1024,ct);output.Flush(true);}
            ct.ThrowIfCancellationRequested();
            File.Move(tmp,full,overwrite);
        }
        finally{try{if(File.Exists(tmp))File.Delete(tmp);}catch{}}
    }
}
