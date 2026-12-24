using System.Security.Cryptography;
using System.Text;

namespace RhinoSpatial.Core;

/// <summary>
/// File cache keyed by an arbitrary string (hashed to a file name). A cached
/// file is valid by presence and length; entries beyond the file budget are
/// trimmed oldest-first. A full or read-only cache directory never fails the
/// caller.
/// </summary>
internal sealed class TileDiskCache
{
    private const int MaxDiskFiles = 4096;
    private readonly string _directory;
    private readonly string _extension;

    internal TileDiskCache(string directory, string extension = ".pbf")
    {
        _directory = directory;
        _extension = extension;
    }

    private string PathFor(string key) => Path.Combine(_directory,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + _extension);

    internal bool TryRead(string key, int maxBytes, out byte[] bytes)
    {
        bytes = null!;
        try
        {
            var path = PathFor(key);
            if (!File.Exists(path)) return false;
            var length = new FileInfo(path).Length;
            if (length <= 0 || length > maxBytes) return false;
            bytes = File.ReadAllBytes(path);
            return true;
        }
        catch (IOException) { return false; }
    }

    internal void Store(string key, byte[] bytes)
    {
        try
        {
            Directory.CreateDirectory(_directory);
            var path = PathFor(key);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".partial";
            try
            {
                File.WriteAllBytes(temporary, bytes);
                File.Move(temporary, path, true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            Trim();
        }
        catch (IOException) { /* A full or read-only cache directory must not fail the load. */ }
    }

    private void Trim()
    {
        var files = new DirectoryInfo(_directory).GetFiles("*" + _extension);
        if (files.Length <= MaxDiskFiles) return;
        foreach (var file in files.OrderBy(f => f.LastWriteTimeUtc).Take(files.Length - MaxDiskFiles))
            try { file.Delete(); } catch (IOException) { }
    }
}
