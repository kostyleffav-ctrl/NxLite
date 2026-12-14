namespace NxLite.Server.Capture;

/// <summary>Перемещённая область: пиксели из Source (прошлый кадр) теперь лежат в Dest.</summary>
public readonly record struct MoveRect(Point Source, Rectangle Dest);

/// <summary>
/// Захваченный кадр. Память (Data) действительна до вызова <see cref="IScreenCapturer.Release"/>.
/// Формат пикселей — BGRX, 4 байта на пиксель.
/// </summary>
/// <param name="Full">true — что изменилось, неизвестно, нужно проверить весь экран.</param>
/// <param name="Moves">Сдвиги, их нужно применить ДО Dirty (порядок как в DXGI).</param>
/// <param name="Dirty">Изменённые прямоугольники (только если Full == false).</param>
public sealed record CapturedFrame(
    IntPtr Data,
    int Stride,
    int Width,
    int Height,
    bool Full,
    IReadOnlyList<MoveRect> Moves,
    IReadOnlyList<Rectangle> Dirty);

public interface IScreenCapturer : IDisposable
{
    string Name { get; }
    int Width { get; }
    int Height { get; }

    /// <summary>Ждёт новый кадр не дольше timeoutMs. null — ничего не изменилось или экран сейчас недоступен.</summary>
    CapturedFrame? Acquire(int timeoutMs);

    /// <summary>Освобождает кадр, полученный из Acquire.</summary>
    void Release();
}

public static class CaptureFactory
{
    /// <param name="mode">auto | dxgi | gdi</param>
    public static IScreenCapturer Create(string mode)
    {
        if (mode == "gdi") return new GdiCapturer();
        try
        {
            return new DxgiCapturer();
        }
        catch (Exception ex) when (mode == "auto")
        {
            // Например: сеанс RDP, виртуальная машина без GPU, Windows 7, повёрнутый монитор.
            Console.WriteLine($"DXGI Desktop Duplication недоступен: {ex.Message}. Переключаюсь на GDI.");
            return new GdiCapturer();
        }
    }
}
