using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace NxLite.Protocol;

/// <summary>Общие настройки TLS для клиента и сервера.</summary>
public static class Tls
{
    /// <summary>Только TLS 1.2 и 1.3. TLS 1.3 включится сам, если его поддерживают обе стороны (Windows 11 / Server 2022+).</summary>
    public const SslProtocols Protocols = SslProtocols.Tls12 | SslProtocols.Tls13;

    /// <summary>SHA-256 отпечаток сертификата в виде «AB:CD:…» — по нему клиент узнаёт сервер.</summary>
    public static string Fingerprint(X509Certificate cert) =>
        string.Join(':', cert.GetCertHash(HashAlgorithmName.SHA256).Select(b => b.ToString("X2")));

    /// <summary>Отпечаток, разбитый на строки — для показа человеку.</summary>
    public static string FingerprintMultiline(X509Certificate cert)
    {
        var parts = Fingerprint(cert).Split(':');
        return string.Join(Environment.NewLine,
            Enumerable.Range(0, (parts.Length + 7) / 8).Select(i => string.Join(':', parts.Skip(i * 8).Take(8))));
    }

    public static string Describe(SslProtocols p) => p switch
    {
        SslProtocols.Tls13 => "TLS 1.3",
        SslProtocols.Tls12 => "TLS 1.2",
        _ => p.ToString(),
    };
}
