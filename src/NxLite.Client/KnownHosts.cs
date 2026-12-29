using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using NxLite.Protocol;

namespace NxLite.Client;

/// <summary>
/// Проверка сертификата сервера по принципу SSH (TOFU — trust on first use).
/// Самоподписанный сертификат нельзя проверить через УЦ, поэтому клиент
/// запоминает его отпечаток при первом подключении в
/// %APPDATA%\NxLite\known_hosts и при следующих сравнивает с ним.
/// Сертификат, которому Windows доверяет сама (корпоративный УЦ и т. п.), принимается без вопросов.
/// </summary>
static class KnownHosts
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NxLite", "known_hosts");

    public static bool Validate(IWin32Window? owner, string host, int port, X509Certificate? cert, SslPolicyErrors errors)
    {
        if (cert == null) return false;
        if (errors == SslPolicyErrors.None) return true; // доверенная цепочка и совпадающее имя

        string key = $"{host}:{port}";
        string fp = Tls.Fingerprint(cert);
        string? known = Get(key);
        if (known == fp) return true;

        string subject = cert.Subject;
        string pretty = Tls.FingerprintMultiline(cert);

        if (known == null)
        {
            var answer = MessageBox.Show(owner,
                $"Первое подключение к {key}.\n\n" +
                $"Сертификат: {subject}\n" +
                $"Отпечаток SHA-256:\n{pretty}\n\n" +
                "Сверьте отпечаток с тем, что сервер вывел в консоль при запуске.\n" +
                "Доверять этому серверу и запомнить его?",
                "NxLite — новый сервер", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.Yes) return false;
            Set(key, fp);
            return true;
        }

        var warn = MessageBox.Show(owner,
            $"ВНИМАНИЕ! Сертификат сервера {key} ИЗМЕНИЛСЯ.\n\n" +
            $"Новый отпечаток SHA-256:\n{pretty}\n\n" +
            "Это нормально, только если сервер переустановили или сменили сертификат.\n" +
            "Иначе кто-то может перехватывать соединение (атака «человек посередине»).\n\n" +
            "Доверять НОВОМУ сертификату?",
            "NxLite — сертификат изменился", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (warn != DialogResult.Yes) return false;
        Set(key, fp);
        return true;
    }

    private static string? Get(string key)
    {
        if (!File.Exists(FilePath)) return null;
        foreach (var line in File.ReadLines(FilePath))
        {
            var parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && string.Equals(parts[0], key, StringComparison.OrdinalIgnoreCase))
                return parts[1];
        }
        return null;
    }

    private static void Set(string key, string fingerprint)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var lines = File.Exists(FilePath)
            ? File.ReadAllLines(FilePath)
                .Where(l => !l.StartsWith(key + " ", StringComparison.OrdinalIgnoreCase))
                .ToList()
            : new List<string>();
        lines.Add($"{key} {fingerprint}");
        File.WriteAllLines(FilePath, lines);
    }
}
