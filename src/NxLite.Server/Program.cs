using System.Net;
using System.Net.Sockets;
using NxLite.Protocol;

namespace NxLite.Server;

static class Program
{
    static int Main(string[] args)
    {
        var opt = ServerOptions.Parse(args);
        if (opt == null) return 1;

        Native.MakeDpiAware();

        var listener = new TcpListener(IPAddress.Parse(opt.Bind), opt.Port);
        listener.Start();
        Console.WriteLine($"NxLite сервер слушает {opt.Bind}:{opt.Port}");
        Console.WriteLine("ВНИМАНИЕ: трафик и пароль не шифруются. Используйте только в доверенной сети или через VPN/SSH-туннель.");
        if (opt.Password == null) Console.WriteLine("ВНИМАНИЕ: пароль не задан — подключиться может любой, кто достучится до порта.");

        // Как в бесплатном NoMachine: одно подключение за раз.
        while (true)
        {
            var tcp = listener.AcceptTcpClient();
            using var conn = new Connection(tcp);
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] Подключение от {conn.RemoteEndPoint}");
            try
            {
                new Session(conn, opt).Run();
            }
            catch (UnauthorizedAccessException ex)
            {
                Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] Отказ: {ex.Message}");
            }
            catch (Exception ex) when (ex is IOException or SocketException or EndOfStreamException or ObjectDisposedException or InvalidDataException)
            {
                // клиент отключился
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] Ошибка: {ex}");
            }
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] Клиент {conn.RemoteEndPoint} отключён");
        }
    }
}
