using System.ComponentModel;
using System.Drawing.Imaging;

namespace NxLite.Server;

/// <summary>Захват основного монитора через GDI (BitBlt). Просто и работает везде; для скорости можно заменить на DXGI Desktop Duplication.</summary>
sealed class ScreenCapturer : IDisposable
{
    private readonly Rectangle _bounds;
    private readonly Bitmap _bmp;
    private readonly Graphics _g;

    public ScreenCapturer()
    {
        _bounds = Screen.PrimaryScreen?.Bounds ?? throw new InvalidOperationException("Нет основного монитора");
        _bmp = new Bitmap(_bounds.Width, _bounds.Height, PixelFormat.Format32bppRgb);
        _g = Graphics.FromImage(_bmp);
    }

    public int Width => _bounds.Width;
    public int Height => _bounds.Height;

    /// <summary>Возвращает один и тот же Bitmap, обновлённый новым кадром.</summary>
    public Bitmap Capture()
    {
        try
        {
            _g.CopyFromScreen(_bounds.Location, Point.Empty, _bounds.Size, CopyPixelOperation.SourceCopy);
        }
        catch (Win32Exception)
        {
            // Экран блокировки / UAC (secure desktop) захватить нельзя — отдаём предыдущий кадр.
        }
        return _bmp;
    }

    public void Dispose()
    {
        _g.Dispose();
        _bmp.Dispose();
    }
}
