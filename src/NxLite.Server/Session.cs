using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using NxLite.Protocol;
using NxLite.Server.Capture;

namespace NxLite.Server;

/// <summary>Одна клиентская сессия: рукопожатие, цикл кадров и поток приёма ввода.</summary>
sealed class Session(Connection conn, ServerOptions opt)
{
    // Сколько кадров может быть «в полёте» без подтверждения. Так сервер сам
    // подстраивается под канал: на медленной сети кадры просто реже, без очереди.
    private const int MaxFramesInFlight = 2;

    // Сколько ждать нового кадра от DXGI. Если экран не меняется, AcquireNextFrame
    // просто спит — поэтому в простое сервер почти не нагружает CPU.
    private const int AcquireTimeoutMs = 100;

    private readonly SemaphoreSlim _ackSignal = new(0);
    private readonly PacketWriter _pw = new();
    private volatile int _lastAck;
    private volatile bool _alive = true;

    public void Run()
    {
        Authenticate();

        using var capturer = CaptureFactory.Create(opt.Capture);
        var encoder = new FrameEncoder(capturer.Width, capturer.Height, opt);
        try
        {
            var injector = new InputInjector(capturer.Width, capturer.Height);
            SendHello(encoder.Width, encoder.Height, flush: true);
            Log($"Захват: {capturer.Name}; экран {encoder.Width}x{encoder.Height}, тайл {opt.TileSize}, " +
                $"{(opt.Lossless ? "PNG" : $"JPEG q={opt.Quality}")}, до {opt.MaxFps} fps");

            var inputThread = new Thread(() => InputLoop(injector)) { IsBackground = true, Name = "input" };
            inputThread.Start();

            var clock = Stopwatch.StartNew();
            var statClock = Stopwatch.StartNew();
            long frameBudgetMs = 1000 / opt.MaxFps;
            int frame = 0;
            var period = new FrameEncoder.Stats();
            int framesInPeriod = 0;
            long sentAtPeriodStart = conn.BytesSent;

            while (_alive)
            {
                while (_alive && frame - _lastAck >= MaxFramesInFlight)
                    _ackSignal.Wait(100);
                if (!_alive) break;

                long start = clock.ElapsedMilliseconds;
                var captured = capturer.Acquire(AcquireTimeoutMs);
                if (captured == null) continue; // ничего не изменилось (или экран временно недоступен)

                FrameEncoder.Stats st;
                try
                {
                    if (captured.Width != encoder.Width || captured.Height != encoder.Height)
                    {
                        // Сменилось разрешение: новый кодер (все тайлы заново) и новый Hello клиенту.
                        encoder.Dispose();
                        encoder = new FrameEncoder(captured.Width, captured.Height, opt);
                        injector.SetScreenSize(captured.Width, captured.Height);
                        SendHello(captured.Width, captured.Height, flush: false);
                        Log($"Разрешение изменилось: {captured.Width}x{captured.Height}");
                    }
                    st = encoder.Encode(captured, conn);
                }
                finally
                {
                    capturer.Release();
                }

                if (!st.Empty)
                {
                    frame++;
                    conn.Send(MsgType.FrameEnd, _pw.Reset().Int(frame), flush: true);

                    framesInPeriod++;
                    period.Checked += st.Checked;
                    period.Encoded += st.Encoded;
                    period.CacheHits += st.CacheHits;
                    period.Moves += st.Moves;
                }

                if (statClock.ElapsedMilliseconds >= 5000)
                {
                    double sec = statClock.Elapsed.TotalSeconds;
                    long bytes = conn.BytesSent - sentAtPeriodStart;
                    if (framesInPeriod > 0)
                        Log($"{framesInPeriod / sec,5:F1} fps | {bytes / sec / 1024,8:F0} КБ/с | тайлов: проверено {period.Checked}, " +
                            $"сжато {period.Encoded}, из кэша {period.CacheHits} | сдвигов {period.Moves}");
                    framesInPeriod = 0;
                    period = new FrameEncoder.Stats();
                    sentAtPeriodStart = conn.BytesSent;
                    statClock.Restart();
                }

                long spent = clock.ElapsedMilliseconds - start;
                if (spent < frameBudgetMs) Thread.Sleep((int)(frameBudgetMs - spent));
            }
        }
        finally
        {
            encoder.Dispose();
        }
    }

    private void SendHello(int width, int height, bool flush)
    {
        _pw.Reset().Int(ProtocolInfo.Version).Int(width).Int(height).Int(opt.CacheSlots);
        conn.Send(MsgType.Hello, _pw, flush);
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
        conn.EnterSessionMode(); // вход выполнен — снимаем таймаут чтения рукопожатия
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
