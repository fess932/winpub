using System.Security.Cryptography;
using System.Text;

namespace WinPub;

/// <summary>Everything the site has sent, kept for 30 days.</summary>
public class DiskCache(string folder)
{
    static readonly TimeSpan Life = TimeSpan.FromDays(30);

    string PathOf(string key) => Path.Combine(folder, Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key))));

    public (byte[] Data, DateTime Written)? Read(string key)
    {
        var file = new FileInfo(PathOf(key));
        try
        {
            return file.Exists && DateTime.UtcNow - file.LastWriteTimeUtc < Life ? (File.ReadAllBytes(file.FullName), file.LastWriteTimeUtc) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Write(string key, byte[] data)
    {
        var temp = $"{PathOf(key)}.{Guid.NewGuid():N}";
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(temp, data);
            File.Move(temp, PathOf(key), true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // a full disk only means no cache
        }
    }

    public void DeleteOld()
    {
        if (!Directory.Exists(folder)) return;
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles())
            if (DateTime.UtcNow - file.LastWriteTimeUtc >= Life) file.Delete();
    }

    public void Clear()
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
