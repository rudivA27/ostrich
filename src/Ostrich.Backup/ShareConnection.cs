using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Ostrich.Backup;

/// <summary>
/// Signs in to a network share (\\nas\backup) with the user name and password from the backup
/// settings. Without a user name the service's own identity (the computer account) is used.
/// </summary>
public static class ShareConnection
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetResource
    {
        public int Scope, Type, DisplayType, Usage;
        public string? LocalName, RemoteName, Comment, Provider;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection2(ref NetResource resource, string? password, string? user, int flags);

    public static string? Connect(string target, string user, byte[]? protectedPassword)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(user) || !target.StartsWith(@"\\")) return null;
        var parts = target.TrimStart('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return "The share path must look like \\\\server\\share\\folder.";
        var share = $@"\\{parts[0]}\{parts[1]}";
        var password = protectedPassword is null ? null : Unprotect(protectedPassword);
        var res = new NetResource { Type = 1 /* RESOURCETYPE_DISK */, RemoteName = share };
        var rc = WNetAddConnection2(ref res, password, user, 0);
        // 0 = connected; 1219 = already connected with these or other credentials.
        return rc is 0 or 1219 ? null : $"Could not connect to {share} as {user} (Windows error {rc}).";
    }

    [SupportedOSPlatform("windows")]
    public static byte[] Protect(string password) =>
        ProtectedData.Protect(Encoding.UTF8.GetBytes(password), null, DataProtectionScope.LocalMachine);

    private static string? Unprotect(byte[] data)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(data, null, DataProtectionScope.LocalMachine)); }
        catch (CryptographicException) { return null; }
    }
}
