using System.Text;
using System.Security.Cryptography;

namespace MGRemote.Core.Storage;

/// <summary>DPAPI（当前用户）口令保护。解保护失败（换用户/损坏）返回 null。</summary>
public static class SecretProtector
{
    private static readonly byte[] Entropy = "MGRemote.v1"u8.ToArray();

    public static string Protect(string plain)
    {
        var bytes = Encoding.UTF8.GetBytes(plain);
        return Convert.ToBase64String(ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser));
    }

    public static string? Unprotect(string? protectedBase64)
    {
        if (string.IsNullOrEmpty(protectedBase64)) return null;
        try
        {
            var bytes = Convert.FromBase64String(protectedBase64);
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.CurrentUser));
        }
        catch
        {
            return null;
        }
    }
}
