using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using NxLite.Protocol;

namespace NxLite.Server;

/// <summary>Одна клиентская сессия: рукопожатие, цикл кадров и поток приёма ввода.</summary>
sealed class Session(Connection conn, ServerOptions opt)
{
    // Сколько кадров может быть «в полёте» без подтверждения. Так сервер сам
    // подстраивается под канал: на медленной сети кадры просто реже, без очереди.
    private const int MaxFramesInFlight = 2;

    private readonly SemaphoreSlim _ackSignal = new(0);
    private volatile int _lastAck;
    private volatile bool _alive = true;

    public void Run()
    {
        Authenticate();

        using var capturer = new ScreenCapturer();
        using var encoder = new FrameEncoder(capturer.Width, capturer.Height, opt);
        var injector = new InputInjector(capturer.Width, capturer.Height);

        var hello = new PacketWriter()
            .Int(ProtocolInfo.Version).Int(capturer.Width).Int(capturer.Height).Int(opt.CacheSlots);
        conn.Send(MsgType.Hello, hello);
        Log($"Экран {capturer.Width}x{capturer.Height}, тайл {opt.TileSize}, " +
            $"{(opt.Lossless ? "PNG" : $"JPEG q={opt.Quality}")}, до {opt.MaxFps} fps");

        var inputThread = new Thread(() => InputLoop(injector)) { IsBackground = true, Name = "input" };
        inputThread.Start();

        var pw = new PacketWriter();
        var clock = Stopwatch.StartNew();
        var statClock = Stopwatch.StartNew();
        long frameBudgetMs = 1000 / opt.MaxFps;
        int frame = 0, framesInPeriod = 0, encodedInPeriod = 0, cachedInPeriod = 0;
        long sentAtPeriodStart = conn.BytesSent;

        while (_alive)
        {
            while (_alive && frame - _lastAck >= MaxFramesInFlight)
                _ackSignal.Wait(100);
            if (!_alive) break;

            long start = clock.ElapsedMilliseconds;
            var st = encoder.Encode(capturer.Capture(), conn);
            frame++;
            conn.Send(MsgType.FrameEnd, pw.Reset().Int(frame), flush: true);

            framesInPeriod++;
            encodedInPeriod += st.Encoded;
            cachedInPeriod += st.CacheHits;
            if (statClock.ElapsedMilliseconds >= 5000)
            {
                double sec = statClock.Elapsed.TotalSeconds;
                long bytes = conn.BytesSent - sentAtPeriodStart;
                Log($"{framesInPeriod / sec,5:F1} fps | {bytes / sec / 1024,8:F0} КБ/с | " +
                    $"тайлов: сжато {encodedInPeriod}, из кэша {cachedInPeriod}");
                framesInPeriod = encodedInPeriod = cachedInPeriod = 0;
                sentAtPeriodStart = conn.BytesSent;
                statClock.Restart();
            }

            long spent = clock.ElapsedMilliseconds - start;
            if (spent < frameBudgetMs) Thread.Sleep((int)(frameBudgetMs - spent));
        }
    }

    private void Authenticate()
    {
        var p = conn.Receive();
        if (p.Type != MsgType.Auth) throw new InvalidDataException("Ожидалось сообщение Auth");
        var r = p.Reader();
        int version = r.Int();
        string password = r.String();

        string? error = null;
        if (version != ProtocolInfo.Version)
            error = $"Версия протокола клиента {version}, сервера {ProtocolInfo.Version}";
        else if (opt.Password != null && !CryptographicOperations.FixedTimeEquals(
                     Encoding.UTF8.GetBytes(password), Encoding.UTF8.GetBytes(opt.Password)))
            error = "Неверный пароль";

        conn.Send(MsgType.AuthResult, new PacketWriter().Bool(error == null).String(error ?? "OK"));
        if (error != null) throw new UnauthorizedAccessException(error);
    }

    private void InputLoop(InputInjector inj)
    {
        try
        {
            while (_alive)
            {
                var p = conn.Receive();
                var r = p.Reader();
                switch (p.Type)
                {
                    case MsgType.FrameAck:
                        _lastAck = r.Int();
                        _ackSignal.Release();
                        break;
                    case MsgType.MouseMove:
                        inj.MouseMove(r.Int(), r.Int());
                        break;
                    case MsgType.MouseButton:
                        inj.MouseButton((MouseBtn)r.Byte(), r.Bool());
                        break;
                    case MsgType.MouseWheel:
                        inj.MouseWheel(r.Int());
                        break;
                    case MsgType.Key:
                        inj.Key(r.UShort(), r.Bool());
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException or InvalidDataException)
        {
        }
        finally
        {
            _alive = false;
            _ackSignal.Release();
        }
    }

    private static void Log(string s) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {s}");
}
