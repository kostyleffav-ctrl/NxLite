using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using NxLite.Protocol;

namespace NxLite.Server;

static class Program
{
    static int Main(string[] args)
    {
        var opt = ServerOptions.Parse(args);
        if (opt == null) return 1;

        Native.MakeDpiAware();

        X509Certificate2? cert = null;
        if (!opt.NoTls)
        {
            try
            {
                cert = ServerCertificate.Load(opt, out var origin);
                Console.WriteLine($"TLS: сертификат «{cert.Subject}», {origin}");
                Console.WriteLine("Отпечаток SHA-256 (сверьте с тем, что покажет клиент при первом подключении):");
                Console.WriteLine("  " + Tls.FingerprintMultiline(cert).Replace(Environment.NewLine, Environment.NewLine + "  "));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Не удалось загрузить сертификат: {ex.Message}");
                return 2;
            }
        }

        var listener = new TcpListener(IPAddress.Parse(opt.Bind), opt.Port);
        listener.Start();
        Console.WriteLine($"NxLite сервер слушает {opt.Bind}:{opt.Port}");
        if (opt.NoTls)
            Console.WriteLine("ВНИМАНИЕ: запущен с --no-tls — трафик и пароль идут открытым текстом.");
        if (opt.Password == null)
            Console.WriteLine("ВНИМАНИЕ: пароль не задан — подключиться может любой, кто достучится до порта.");

        // Как в бесплатном NoMachine: одно подключение за раз.
        while (true)
        {
            var tcp = listener.AcceptTcpClient();
            string remote = tcp.Client.RemoteEndPoint?.ToString() ?? "?";

            Connection conn;
            try
            {
                conn = cert != null ? Connection.AcceptTls(tcp, cert) : Connection.AcceptPlain(tcp);
            }
            catch (Exception ex) when (ex is AuthenticationException or IOException or SocketException)
            {
                Log($"{remote}: TLS-рукопожатие не удалось ({ex.GetBaseException().Message}). " +
                    "Возможно, клиент подключается без шифрования.");
                tcp.Dispose();
                continue;
            }

            using (conn)
            {
                Log($"Подключение от {remote} ({conn.SecurityInfo})");
                try
                {
                    new Session(conn, opt).Run();
                }
                catch (UnauthorizedAccessException ex)
                {
                    Log($"Отказ: {ex.Message}");
                }
                catch (Exception ex) when (ex is IOException or SocketException or EndOfStreamException or ObjectDisposedException or InvalidDataException)
                {
                    // клиент отключился
                }
                catch (Exception ex)
                {
                    Log($"Ошибка: {ex}");
                }
                Log($"Клиент {remote} отключён");
            }
        }
    }

    private static void Log(string s) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {s}");
}
