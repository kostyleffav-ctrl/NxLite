using NxLite.Protocol;

namespace NxLite.Client;

static class Program
{
    /// <summary>
    /// NxLite.Client                                  — окно подключения
    /// NxLite.Client host [port] [пароль] [--no-tls]  — подключиться сразу
    /// </summary>
    [STAThread]
    static void Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        string host;
        int port = ProtocolInfo.DefaultPort;
        string password = "";
        bool tls = true;

        if (args.Length > 0)
        {
            tls = !args.Contains("--no-tls", StringComparer.OrdinalIgnoreCase);
            var pos = args.Where(a => !a.StartsWith("--")).ToArray();
            if (pos.Length == 0)
            {
                MessageBox.Show("Не указан адрес сервера", "NxLite", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            host = pos[0];
            if (pos.Length > 1 && !int.TryParse(pos[1], out port))
            {
                MessageBox.Show($"Некорректный порт: {pos[1]}", "NxLite", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            if (pos.Length > 2) password = pos[2];
        }
        else
        {
            using var dlg = new ConnectForm();
            if (dlg.ShowDialog() != DialogResult.OK) return;
            host = dlg.Host;
            port = dlg.Port;
            password = dlg.Password;
            tls = !dlg.NoTls;
        }

        Connection? conn = null;
        bool userRejectedCert = false;
        try
        {
            // Проверка сертификата идёт в этом же (UI) потоке — окна с вопросом показываются нормально.
            conn = Connection.Connect(host, port, tls,
                (_, cert, _, errors) =>
                {
                    bool trusted = KnownHosts.Validate(null, host, port, cert, errors);
                    userRejectedCert = !trusted;
                    return trusted;
                });

            conn.Send(MsgType.Auth, new PacketWriter().Int(ProtocolInfo.Version).String(password));
            var res = conn.Receive();
            if (res.Type != MsgType.AuthResult) throw new InvalidDataException("Ожидался AuthResult");
            var rr = res.Reader();
            bool ok = rr.Bool();
            string msg = rr.String();
            if (!ok) throw new UnauthorizedAccessException(msg);

            var hello = conn.Receive();
            if (hello.Type != MsgType.Hello) throw new InvalidDataException("Ожидался Hello");
            var hr = hello.Reader();
            int version = hr.Int(), width = hr.Int(), height = hr.Int(), slots = hr.Int();
            if (width <= 0 || height <= 0 || width > 16384 || height > 16384 || slots <= 0 || slots > 65536)
                throw new InvalidDataException("Некорректные параметры экрана от сервера");

            conn.EnterSessionMode();
            Application.Run(new ViewerForm(conn, $"{host}:{port}", width, height, slots));
        }
        catch (Exception ex)
        {
            conn?.Dispose();
            if (userRejectedCert) return; // пользователь сам отказался доверять — без лишних сообщений
            string text = ex is EndOfStreamException
                ? "Сервер закрыл соединение. Если сервер работает с шифрованием, снимите флажок «Без шифрования»."
                : ex.Message;
            MessageBox.Show(text, "NxLite — ошибка подключения", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
