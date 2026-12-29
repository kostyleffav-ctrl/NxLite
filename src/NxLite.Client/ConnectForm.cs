using NxLite.Protocol;

namespace NxLite.Client;

/// <summary>Окно подключения: адрес, порт, пароль.</summary>
sealed class ConnectForm : Form
{
    private readonly TextBox _host = new() { Text = "127.0.0.1", Width = 220 };
    private readonly NumericUpDown _port = new() { Minimum = 1, Maximum = 65535, Value = ProtocolInfo.DefaultPort, Width = 220 };
    private readonly TextBox _password = new() { UseSystemPasswordChar = true, Width = 220 };
    private readonly CheckBox _noTls = new() { Text = "Без шифрования (сервер запущен с --no-tls)", AutoSize = true };

    public string Host => _host.Text.Trim();
    public int Port => (int)_port.Value;
    public string Password => _password.Text;
    public bool NoTls => _noTls.Checked;

    public ConnectForm()
    {
        Text = "NxLite — подключение";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);

        var grid = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill };
        void Row(string label, Control c)
        {
            grid.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 12, 3) });
            grid.Controls.Add(c);
        }
        Row("Сервер:", _host);
        Row("Порт:", _port);
        Row("Пароль:", _password);
        grid.Controls.Add(_noTls);
        grid.SetColumnSpan(_noTls, 2);

        var ok = new Button { Text = "Подключиться", DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = "Отмена", DialogResult = DialogResult.Cancel, AutoSize = true };
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        grid.Controls.Add(buttons);
        grid.SetColumnSpan(buttons, 2);

        var warn = new Label
        {
            Text = "Соединение защищено TLS. При первом подключении\nбудет показан отпечаток сертификата сервера.",
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Margin = new Padding(3, 8, 3, 3),
        };
        _noTls.CheckedChanged += (_, _) =>
        {
            warn.Text = _noTls.Checked
                ? "Трафик и пароль пойдут ОТКРЫТЫМ текстом!"
                : "Соединение защищено TLS. При первом подключении\nбудет показан отпечаток сертификата сервера.";
            warn.ForeColor = _noTls.Checked ? Color.DarkRed : SystemColors.GrayText;
        };
        grid.Controls.Add(warn);
        grid.SetColumnSpan(warn, 2);

        Controls.Add(grid);
        AcceptButton = ok;
        CancelButton = cancel;
    }
}
