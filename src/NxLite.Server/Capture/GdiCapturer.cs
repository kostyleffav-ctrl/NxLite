using System.ComponentModel;
using System.Drawing.Imaging;

namespace NxLite.Server.Capture;

/// <summary>
/// Запасной захват через GDI (BitBlt). Работает везде, в том числе в RDP-сеансе,
/// но копирует весь экран каждый кадр и не знает, что изменилось.
/// </summary>
sealed class GdiCapturer : IScreenCapturer
{
    private static readonly IReadOnlyList<MoveRect> NoMoves = Array.Empty<MoveRect>();
    private static readonly IReadOnlyList<Rectangle> NoDirty = Array.Empty<Rectangle>();

    private Rectangle _bounds;
    private Bitmap _bmp;
    private Graphics _g;
    private BitmapData? _locked;

    public GdiCapturer()
    {
        _bounds = PrimaryBounds();
        _bmp = new Bitmap(_bounds.Width, _bounds.Height, PixelFormat.Format32bppRgb);
        _g = Graphics.FromImage(_bmp);
    }

    public string Name => "GDI";
    public int Width => _bounds.Width;
    public int Height => _bounds.Height;

    public CapturedFrame? Acquire(int timeoutMs)
    {
        Release();

        var b = PrimaryBounds();
        if (b != _bounds) // сменилось разрешение
        {
            _g.Dispose();
            _bmp.Dispose();
            _bounds = b;
            _bmp = new Bitmap(b.Width, b.Height, PixelFormat.Format32bppRgb);
            _g = Graphics.FromImage(_bmp);
        }

        try
        {
            _g.CopyFromScreen(_bounds.Location, Point.Empty, _bounds.Size, CopyPixelOperation.SourceCopy);
        }
        catch (Win32Exception)
        {
            // Экран блокировки / UAC (secure desktop) захватить нельзя — отдаём предыдущий кадр.
        }

        _locked = _bmp.LockBits(new Rectangle(Point.Empty, _bounds.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        return new CapturedFrame(_locked.Scan0, _locked.Stride, _bounds.Width, _bounds.Height, Full: true, NoMoves, NoDirty);
    }

    public void Release()
    {
        if (_locked == null) return;
        _bmp.UnlockBits(_locked);
        _locked = null;
    }

    public void Dispose()
    {
        Release();
        _g.Dispose();
        _bmp.Dispose();
    }

    private static Rectangle PrimaryBounds() =>
        Screen.PrimaryScreen?.Bounds ?? throw new InvalidOperationException("Нет основного монитора");
}
