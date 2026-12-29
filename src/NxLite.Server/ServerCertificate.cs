using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace NxLite.Server;

/// <summary>
/// Сертификат сервера для TLS.
///  • --cert file.pfx — свой сертификат (например, выпущенный корпоративным УЦ).
///  • иначе — самоподписанный: создаётся при первом запуске и хранится в хранилище
///    Windows «Личные» текущего пользователя (certmgr.msc → Личное → Сертификаты,
///    понятное имя «NxLite Server»). Закрытый ключ защищён профилем пользователя
///    и не лежит открытым файлом на диске. Отпечаток стабилен между запусками —
///    клиенты запоминают его при первом подключении.
/// </summary>
static class ServerCertificate
{
    private const string FriendlyName = "NxLite Server";

    public static X509Certificate2 Load(ServerOptions o, out string origin)
    {
        if (o.CertPath != null)
        {
            var c = new X509Certificate2(o.CertPath, o.CertPassword);
            if (!c.HasPrivateKey) throw new InvalidOperationException($"В {o.CertPath} нет закрытого ключа");
            origin = $"файл {o.CertPath}";
            return c;
        }

        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);

        var existing = store.Certificates
            .Where(c => c.FriendlyName == FriendlyName && c.HasPrivateKey && c.NotAfter > DateTime.Now.AddDays(30))
            .OrderByDescending(c => c.NotAfter)
            .FirstOrDefault();
        if (existing != null)
        {
            origin = "хранилище Windows (CurrentUser\\My)";
            return existing;
        }

        var created = CreateSelfSigned();
        store.Add(created);
        origin = "создан новый самоподписанный, сохранён в хранилище Windows (CurrentUser\\My)";
        return created;
    }

    private static X509Certificate2 CreateSelfSigned()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN=NxLite Server ({Environment.MachineName})", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false)); // serverAuth
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(Environment.MachineName);
        req.CertificateExtensions.Add(san.Build());

        var now = DateTimeOffset.Now;
        using var ephemeral = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));

        // Schannel (TLS в Windows) не умеет работать с «эфемерным» ключом из CreateSelfSigned —
        // переимпортируем через PFX с сохранением ключа в профиле пользователя.
        var persisted = new X509Certificate2(ephemeral.Export(X509ContentType.Pfx), (string?)null,
            X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.UserKeySet);
        if (OperatingSystem.IsWindows()) persisted.FriendlyName = FriendlyName; // по нему ищем сертификат при следующих запусках
        return persisted;
    }
}
