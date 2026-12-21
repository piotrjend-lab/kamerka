using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace DnsMonitor.Shared.Security;

/// <summary>
/// Prywatna infrastruktura kluczy DNS Monitor Pro. Odbiornik jest właścicielem lokalnego CA,
/// którym podpisuje własny certyfikat serwera oraz certyfikaty klienckie kolektorów.
/// Nic nie jest instalowane w magazynach zaufania systemu Windows.
/// </summary>
public static class Pki
{
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";
    private const string ClientAuthOid = "1.3.6.1.5.5.7.3.2";

    public static X509Certificate2 CreateCa(string name, int validYears = 15)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN={name}, O=DNS Monitor Pro", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        var now = DateTimeOffset.UtcNow;
        using var cert = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(validYears));
        return Reload(cert);
    }

    public static X509Certificate2 IssueServerCertificate(X509Certificate2 ca, IEnumerable<string> hostNamesOrIps, int validYears = 5)
    {
        var san = new SubjectAlternativeNameBuilder();
        foreach (var h in hostNamesOrIps.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (IPAddress.TryParse(h, out var ip)) san.AddIpAddress(ip);
            else san.AddDnsName(h);
        }
        return Issue(ca, "CN=DNS Monitor Pro Receiver, O=DNS Monitor Pro", ServerAuthOid, san.Build(), validYears);
    }

    public static X509Certificate2 IssueClientCertificate(X509Certificate2 ca, Guid collectorId, string name, int validYears = 5)
    {
        string cn = new string(name.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.').ToArray());
        if (cn.Length == 0) cn = "collector";
        return Issue(ca, $"CN={cn}, OU={collectorId:D}, O=DNS Monitor Pro", ClientAuthOid, null, validYears);
    }

    private static X509Certificate2 Issue(X509Certificate2 ca, string subject, string ekuOid, X509Extension? san, int validYears)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(ekuOid) }, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        if (san != null) req.CertificateExtensions.Add(san);
        var now = DateTimeOffset.UtcNow;
        var notAfter = now.AddYears(validYears);
        if (notAfter > ca.NotAfter) notAfter = ca.NotAfter.AddMinutes(-1);
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        using var caKey = ca.GetECDsaPrivateKey() ?? throw new InvalidOperationException("Certyfikat CA nie zawiera klucza prywatnego.");
        using var pub = req.Create(ca.SubjectName, X509SignatureGenerator.CreateForECDsa(caKey), now.AddDays(-1), notAfter, serial);
        using var withKey = pub.CopyWithPrivateKey(key);
        return Reload(withKey);
    }

    /// <summary>
    /// Eksport/ponowny import przez PKCS#12 — wymagane, by klucz był użyteczny dla SChannel w Windows.
    /// </summary>
    private static X509Certificate2 Reload(X509Certificate2 cert) => LoadPfx(ExportPfx(cert, null), null);

    public static byte[] ExportPfx(X509Certificate2 cert, string? password) =>
        cert.ExportPkcs12(Pkcs12ExportPbeParameters.Pbes2Aes256Sha256, password);

    public static X509Certificate2 LoadPfx(byte[] pfx, string? password)
    {
        var flags = X509KeyStorageFlags.Exportable;
        if (!OperatingSystem.IsWindows())
            return X509CertificateLoader.LoadPkcs12(pfx, password, flags);
        try
        {
            return X509CertificateLoader.LoadPkcs12(pfx, password, flags);
        }
        catch (CryptographicException)
        {
            // Konto usługi bez załadowanego profilu użytkownika: użyj magazynu kluczy komputera.
            return X509CertificateLoader.LoadPkcs12(pfx, password, flags | X509KeyStorageFlags.MachineKeySet);
        }
    }

    /// <summary>
    /// Sprawdza, czy certyfikat został wystawiony przez podane CA (bez sięgania do magazynów systemowych
    /// i bez sprawdzania odwołań w sieci) oraz czy ma wymagane rozszerzone zastosowanie klucza.
    /// </summary>
    public static bool ValidateAgainstCa(X509Certificate2 cert, X509Certificate2 ca, bool serverAuth, out string error)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(serverAuth ? ServerAuthOid : ClientAuthOid));
        if (!chain.Build(cert))
        {
            error = string.Join("; ", chain.ChainStatus.Select(s => s.StatusInformation.Trim()));
            return false;
        }
        var root = chain.ChainElements[^1].Certificate;
        if (!root.RawData.AsSpan().SequenceEqual(ca.RawData))
        {
            error = "Łańcuch nie kończy się na oczekiwanym CA.";
            return false;
        }
        error = "";
        return true;
    }

    public static string Thumbprint(X509Certificate2 cert) => cert.GetCertHashString(HashAlgorithmName.SHA256);

    public static string GeneratePassphrase(int groups = 5)
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        var parts = new string[groups];
        for (int g = 0; g < groups; g++)
        {
            var chars = new char[5];
            for (int i = 0; i < chars.Length; i++) chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
            parts[g] = new string(chars);
        }
        return string.Join('-', parts);
    }
}

/// <summary>
/// Plik parowania przekazywany przez administratora z komputera z odbiornikiem na serwer DNS.
/// Klucz prywatny kolektora jest w nim zaszyfrowany (PKCS#12, AES-256) jednorazowym hasłem,
/// które administrator przekazuje osobnym kanałem.
/// </summary>
public sealed class PairingBundle
{
    public int Version { get; set; } = 1;
    public Guid CollectorId { get; set; }
    public string Name { get; set; } = "";
    public List<string> ReceiverUrls { get; set; } = new();
    /// <summary>Certyfikat CA odbiornika (DER, Base64) — jedyny korzeń, któremu kolektor zaufa.</summary>
    public string CaCertificate { get; set; } = "";
    /// <summary>Certyfikat kliencki z kluczem, PKCS#12 zaszyfrowany hasłem (Base64).</summary>
    public string ClientPfx { get; set; } = "";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static PairingBundle FromJson(string json)
    {
        var b = JsonSerializer.Deserialize<PairingBundle>(json) ?? throw new InvalidDataException("Pusty plik parowania.");
        if (b.Version != 1) throw new InvalidDataException("Nieobsługiwana wersja pliku parowania.");
        if (b.CollectorId == Guid.Empty || b.ReceiverUrls.Count == 0 || b.CaCertificate.Length == 0 || b.ClientPfx.Length == 0)
            throw new InvalidDataException("Plik parowania jest niekompletny.");
        return b;
    }
}
