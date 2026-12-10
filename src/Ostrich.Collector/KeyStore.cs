using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ostrich.Collector;

/// <summary>The collector's identity: its id and secret key, protected with DPAPI (machine scope) on Windows.</summary>
public sealed record CollectorKey(int CollectorId, string Key, string ServerUrl);

public sealed class KeyStore(CollectorOptions options)
{
    private static readonly byte[] Entropy = "Ostrich.Collector.Key"u8.ToArray();

    public CollectorKey? Load()
    {
        if (!File.Exists(options.KeyFile)) return null;
        try
        {
            var bytes = File.ReadAllBytes(options.KeyFile);
            if (OperatingSystem.IsWindows())
                bytes = ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.LocalMachine);
            return JsonSerializer.Deserialize<CollectorKey>(bytes);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void Save(CollectorKey key)
    {
        Directory.CreateDirectory(options.CollectorDirectory);
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(key));
        if (OperatingSystem.IsWindows())
            bytes = ProtectedData.Protect(bytes, Entropy, DataProtectionScope.LocalMachine);
        var tmp = options.KeyFile + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, options.KeyFile, overwrite: true);
    }

    public void Delete()
    {
        if (File.Exists(options.KeyFile)) File.Delete(options.KeyFile);
    }
}
