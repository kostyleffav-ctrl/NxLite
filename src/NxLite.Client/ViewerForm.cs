using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using NxLite.Protocol;

namespace NxLite.Client;

/// <summary>
/// Окно просмотра удалённого экрана. Поток приёма собирает кадр из тайлов
/// в локальный буфер (_fb), UI-поток его рисует и пересылает ввод.
/// </summary>
sealed class ViewerForm : Form
{
    private const int WM_SYSCOMMAND = 0x0112;
    private const int SC_KEYMENU = 0xF100;

    private readonly Connection _conn;
    private readonly string _title;
    private volatile int _rw, _rh;        // размер удалённого экрана (может смениться — повторный Hello)

    private Bitmap _fb;                   // кадровый буфер удалённого экрана, доступ под _fbLock
    private Graphics _fbG;
    private Bitmap?[] _cache;             // кэш тайлов, индексы назначает сервер; только поток приёма
    private readonly object _fbLock = new();

    private readonly PacketWriter _inputPw = new(); // только UI-поток
    private readonly PacketWriter _ackPw = new();   // только поток приёма
    private readonly HashSet<Keys> _pressed = new();
    private readonly System.Windows.Forms.Timer _statsTimer = new() { Interval = 1000 };

    private Rectangle _view;              // куда на форме выводится _fb
    private Point _lastMouse = new(-1, -1);
    private int _framesThisSecond;
    private long _bytesAtLastTick;
    private volatile bool _closing;

    public ViewerForm(Connection conn, string title, int remoteWidth, int remoteHeight, int cacheSlots)
    {
        _conn = conn;
        _title = title;
        _rw = remoteWidth;
        _rh = remoteHeight;
        _fb = new Bitmap(_rw, _rh, PixelFormat.Format32bppRgb);
        _fbG = Graphics.FromImage(_fb);
        _fbG.CompositingMode = CompositingMode.SourceCopy;
        _fbG.Clear(Color.Black);
        _cache = new Bitmap?[cacheSlots];

        Text = $"NxLite — {title} — {conn.ShortSecurityInfo}";
        BackColor = Color.Black;
        KeyPreview = true;
        StartPosition = FormStartPosition.CenterScreen;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.Opaque, true);

        // Окно 1:1, если влезает в рабочую область, иначе — пропорционально уменьшенное.
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        double scale = Math.Min(1.0, Math.Min((area.Width - 40) / (double)_rw, (area.Height - 80) / (double)_rh));
        ClientSize = new Size((int)(_rw * scale), (int)(_rh * scale));

        _statsTimer.Tick += (_, _) => UpdateStats();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        new Thread(ReceiveLoop) { IsBackground = true, Name = "receive" }.Start();
        _statsTimer.Start();
    }

    // ───────────────────────── приём изображения ─────────────────────────

    private void ReceiveLoop()
    {
        try
        {
            while (!_closing)
            {
                var p = _conn.Receive();
                switch (p.Type)
                {
                    case MsgType.TileData: OnTileData(p); break;
                    case MsgType.TileCached: OnTileCached(p); break;
                    case MsgType.CopyRect: OnCopyRect(p); break;
                    case MsgType.FrameEnd: OnFrameEnd(p); break;
                    case MsgType.Hello: OnHello(p); break;
                }
            }
        }
        catch (Exception ex)
        {
            if (_closing) return;
            UI(() =>
            {
                MessageBox.Show(this, $"Соединение разорвано: {ex.Message}", "NxLite", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                Close();
            });
        }
    }

    private void OnTileData(Packet p)
    {
        var r = p.Reader();
        int x = r.Int(), y = r.Int(), w = r.Int(), h = r.Int(), slot = r.Int();
        r.Byte(); // кодек: GDI+ сам распознаёт JPEG/PNG по заголовку
        var bytes = r.Rest().ToArray();
        if ((uint)slot >= (uint)_cache.Length) throw new InvalidDataException($"Слот {slot} вне кэша");

        Bitmap tile;
        using (var ms = new MemoryStream(bytes))
        using (var img = Image.FromStream(ms))
        {
            // Копируем, чтобы Bitmap не зависел от потока, и приводим к формату буфера.
            tile = new Bitmap(w, h, PixelFormat.Format32bppRgb);
            using var g = Graphics.FromImage(tile);
            g.CompositingMode = CompositingMode.SourceCopy;
            g.DrawImageUnscaled(img, 0, 0);
        }

        _cache[slot]?.Dispose();
        _cache[slot] = tile;
        lock (_fbLock) _fbG.DrawImageUnscaled(tile, x, y);
    }

    private void OnTileCached(Packet p)
    {
        var r = p.Reader();
        int x = r.Int(), y = r.Int(), slot = r.Int();
        if ((uint)slot >= (uint)_cache.Length) throw new InvalidDataException($"Слот {slot} вне кэша");
        var tile = _cache[slot] ?? throw new InvalidDataException($"Пустой слот кэша {slot}");
        lock (_fbLock) _fbG.DrawImageUnscaled(tile, x, y);
    }

    /// <summary>Сдвиг области внутри картинки (прокрутка, перетаскивание окна) — без передачи пикселей.</summary>
    private void OnCopyRect(Packet p)
    {
        var r = p.Reader();
        int sx = r.Int(), sy = r.Int(), dx = r.Int(), dy = r.Int(), w = r.Int(), h = r.Int();
        var bounds = new Rectangle(0, 0, _rw, _rh);
        var src = new Rectangle(sx, sy, w, h);
        if (w <= 0 || h <= 0 || !bounds.Contains(src) || !bounds.Contains(new Rectangle(dx, dy, w, h)))
            throw new InvalidDataException("CopyRect вне экрана");

        lock (_fbLock)
        {
            // Clone делает копию — так корректно работают и перекрывающиеся области.
            using var piece = _fb.Clone(src, _fb.PixelFormat);
            _fbG.DrawImageUnscaled(piece, dx, dy);
        }
    }

    /// <summary>Повторный Hello: на сервере сменилось разрешение. Новая картинка и пустой кэш.</summary>
    private void OnHello(Packet p)
    {
        var r = p.Reader();
        r.Int(); // версия
        int w = r.Int(), h = r.Int(), slots = r.Int();
        if (w <= 0 || h <= 0 || w > 16384 || h > 16384 || slots <= 0 || slots > 65536)
            throw new InvalidDataException("Некорректные параметры экрана от сервера");

        lock (_fbLock)
        {
            _fbG.Dispose();
            _fb.Dispose();
            _fb = new Bitmap(w, h, PixelFormat.Format32bppRgb);
            _fbG = Graphics.FromImage(_fb);
            _fbG.CompositingMode = CompositingMode.SourceCopy;
            _fbG.Clear(Color.Black);
            _rw = w;
            _rh = h;
        }
        foreach (var b in _cache) b?.Dispose();
        _cache = new Bitmap?[slots];
        UI(() =>
        {
            _view = ComputeView();
            Invalidate();
        });
    }

    private void OnFrameEnd(Packet p)
    {
        int frame = p.Reader().Int();
        _conn.Send(MsgType.FrameAck, _ackPw.Reset().Int(frame)); // подтверждение → сервер шлёт следующий кадр
        Interlocked.Increment(ref _framesThisSecond);
        UI(Invalidate);
    }

    // ───────────────────────── отрисовка ─────────────────────────

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Color.Black);
        g.PixelOffsetMode = PixelOffsetMode.Half;
        lock (_fbLock)
        {
            _view = ComputeView();
            g.InterpolationMode = _view.Width == _rw && _view.Height == _rh
                ? InterpolationMode.NearestNeighbor
                : InterpolationMode.Bilinear;
            g.DrawImage(_fb, _view);
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        _view = ComputeView();
        Invalidate();
    }

    /// <summary>Вписываем экран в окно с сохранением пропорций; крупнее 1:1 не растягиваем.</summary>
    private Rectangle ComputeView()
    {
        var c = ClientSize;
        if (c.Width <= 0 || c.Height <= 0) return Rectangle.Empty;
        double s = Math.Min(1.0, Math.Min(c.Width / (double)_rw, c.Height / (double)_rh));
        int w = (int)(_rw * s), h = (int)(_rh * s);
        return new Rectangle((c.Width - w) / 2, (c.Height - h) / 2, w, h);
    }

    private void UpdateStats()
    {
        long bytes = _conn.BytesReceived;
        int fps = Interlocked.Exchange(ref _framesThisSecond, 0);
        Text = $"NxLite — {_title} — {_conn.ShortSecurityInfo} — {_rw}x{_rh} — {fps} fps — {(bytes - _bytesAtLastTick) / 1024} КБ/с";
        _bytesAtLastTick = bytes;
    }

    // ───────────────────────── мышь ─────────────────────────

    private Point ToRemote(Point p)
    {
        if (_view.Width <= 0 || _view.Height <= 0) return Point.Empty;
        int x = (int)((p.X - _view.X) * (long)_rw / _view.Width);
        int y = (int)((p.Y - _view.Y) * (long)_rh / _view.Height);
        return new Point(Math.Clamp(x, 0, _rw - 1), Math.Clamp(y, 0, _rh - 1));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        // Вне картинки шлём движение, только если зажата кнопка (перетаскивание).
        if (!_view.Contains(e.Location) && e.Button == MouseButtons.None) return;
        var rp = ToRemote(e.Location);
        if (rp == _lastMouse) return;
        _lastMouse = rp;
        Send(MsgType.MouseMove, _inputPw.Reset().Int(rp.X).Int(rp.Y));
    }

    protected override void OnMouseDown(MouseEventArgs e) => MouseButton(e, true);
    protected override void OnMouseUp(MouseEventArgs e) => MouseButton(e, false);

    private void MouseButton(MouseEventArgs e, bool down)
    {
        MouseBtn? b = e.Button switch
        {
            MouseButtons.Left => MouseBtn.Left,
            MouseButtons.Right => MouseBtn.Right,
            MouseButtons.Middle => MouseBtn.Middle,
            _ => null,
        };
        if (b == null) return;
        var rp = ToRemote(e.Location);
        _lastMouse = rp;
        Send(MsgType.MouseMove, _inputPw.Reset().Int(rp.X).Int(rp.Y));
        Send(MsgType.MouseButton, _inputPw.Reset().Byte((byte)b.Value).Bool(down));
    }

    protected override void OnMouseWheel(MouseEventArgs e) =>
        Send(MsgType.MouseWheel, _inputPw.Reset().Int(e.Delta));

    // ───────────────────────── клавиатура ─────────────────────────

    // Стрелки, Tab и т. п. должны доходить до OnKeyDown, а не уходить на навигацию по контролам.
    protected override bool IsInputKey(Keys keyData) => true;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        e.Handled = e.SuppressKeyPress = true;
        _pressed.Add(e.KeyCode);
        SendKey(e.KeyCode, true);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        e.Handled = true;
        _pressed.Remove(e.KeyCode);
        SendKey(e.KeyCode, false);
    }

    // Окно потеряло фокус — «отпускаем» всё, иначе на сервере залипнет Alt/Ctrl.
    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        foreach (var k in _pressed) SendKey(k, false);
        _pressed.Clear();
    }

    private void SendKey(Keys key, bool down) =>
        Send(MsgType.Key, _inputPw.Reset().UShort((ushort)(key & Keys.KeyCode)).Bool(down));

    protected override void WndProc(ref Message m)
    {
        // Одиночный Alt не должен открывать системное меню локального окна.
        if (m.Msg == WM_SYSCOMMAND && ((int)m.WParam & 0xFFF0) == SC_KEYMENU) return;
        base.WndProc(ref m);
    }

    // ───────────────────────── служебное ─────────────────────────

    private void Send(MsgType type, PacketWriter w)
    {
        try
        {
            _conn.Send(type, w);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // разрыв обработает поток приёма
        }
    }

    private void UI(Action a)
    {
        if (_closing || IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(a); }
        catch (InvalidOperationException) { }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _closing = true;
        _statsTimer.Stop();
        _conn.Dispose();
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _statsTimer.Dispose();
            lock (_fbLock)
            {
                _fbG.Dispose();
                _fb.Dispose();
            }
            foreach (var b in _cache) b?.Dispose();
        }
        base.Dispose(disposing);
    }
}
