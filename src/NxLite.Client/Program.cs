using NxLite.Protocol;

namespace NxLite.Client;

static class Program
{
    /// <summary>
    /// NxLite.Client                      — окно подключения
    /// NxLite.Client host [port] [пароль] — подключиться сразу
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

        if (args.Length > 0)
        {
            host = args[0];
            if (args.Length > 1 && !int.TryParse(args[1], out port))
            {
                MessageBox.Show($"Некорректный порт: {args[1]}", "NxLite", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            if (args.Length > 2) password = args[2];
        }
        else
        {
            using var dlg = new ConnectForm();
            if (dlg.ShowDialog() != DialogResult.OK) return;
            host = dlg.Host;
            port = dlg.Port;
            password = dlg.Password;
        }

        Connection? conn = null;
        try
        {
            conn = Connection.Connect(host, port);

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

            Application.Run(new ViewerForm(conn, $"{host}:{port}", width, height, slots));
        }
        catch (Exception ex)
        {
            conn?.Dispose();
            MessageBox.Show(ex.Message, "NxLite — ошибка подключения", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
