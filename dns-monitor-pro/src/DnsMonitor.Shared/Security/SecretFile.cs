using System.Security.Cryptography;
using System.Text;

namespace DnsMonitor.Shared.Security;

/// <summary>
/// Przechowywanie materiału kryptograficznego na dysku. W systemie Windows zawartość jest szyfrowana
/// przez DPAPI (zakres komputera), a dostęp do pliku ogranicza lista ACL katalogu ustawiana przez instalator.
/// Poza Windows (wyłącznie testy i narzędzia deweloperskie) plik dostaje uprawnienia 0600.
/// </summary>
public static class SecretFile
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DnsMonitorPro/v1/secret");
    private static readonly byte[] Header = "DMPS1"u8.ToArray();

    public static void Write(string path, byte[] secret)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        byte[] payload = OperatingSystem.IsWindows()
            ? ProtectedData.Protect(secret, Entropy, DataProtectionScope.LocalMachine)
            : secret;
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            fs.Write(Header);
            fs.WriteByte(OperatingSystem.IsWindows() ? (byte)1 : (byte)0);
            fs.Write(payload);
            fs.Flush(true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    public static byte[] Read(string path)
    {
        var all = File.ReadAllBytes(path);
        if (all.Length < Header.Length + 1 || !all.AsSpan(0, Header.Length).SequenceEqual(Header))
            throw new InvalidDataException($"Plik {path} nie jest prawidłowym plikiem sekretu.");
        byte mode = all[Header.Length];
        var payload = all.AsSpan(Header.Length + 1).ToArray();
        if (mode == 0) return payload;
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Plik zaszyfrowany przez DPAPI można odczytać tylko w systemie Windows.");
        return ProtectedData.Unprotect(payload, Entropy, DataProtectionScope.LocalMachine);
    }
}
