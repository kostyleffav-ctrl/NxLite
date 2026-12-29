using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace NxLite.Protocol;

/// <summary>
/// TCP-соединение с кадрированием сообщений, по умолчанию поверх TLS (SslStream).
/// Отправка потокобезопасна, приём — из одного потока. SslStream допускает одно
/// одновременное чтение и одну запись — ровно так он здесь и используется.
/// </summary>
public sealed class Connection : IDisposable
{
    private readonly TcpClient _tcp;
    private readonly Stream _stream;     // NetworkStream или SslStream
    private readonly BufferedStream _in;
    private readonly BufferedStream _out;
    private readonly object _writeLock = new();
    private long _bytesSent;
    private long _bytesReceived;

    private Connection(TcpClient tcp, Stream stream)
    {
        _tcp = tcp;
        _tcp.NoDelay = true; // ввод должен уходить сразу, без алгоритма Нейгла
        _stream = stream;
        _in = new BufferedStream(stream, 1 << 16);
        _out = new BufferedStream(stream, 1 << 16);
    }

    // ───────────────────────── создание ─────────────────────────

    /// <summary>Сервер: принять соединение и провести TLS-рукопожатие.</summary>
    public static Connection AcceptTls(TcpClient tcp, X509Certificate2 certificate, int handshakeTimeoutMs = 10_000)
    {
        SetTimeouts(tcp, handshakeTimeoutMs); // чтобы «молчащий» клиент не подвесил сервер на рукопожатии
        var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
        try
        {
            ssl.AuthenticateAsServer(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                ClientCertificateRequired = false,
                EnabledSslProtocols = Tls.Protocols,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            });
        }
        catch
        {
            ssl.Dispose();
            throw;
        }
        return new Connection(tcp, ssl);
    }

    /// <summary>Сервер: соединение без шифрования (--no-tls).</summary>
    public static Connection AcceptPlain(TcpClient tcp, int authTimeoutMs = 10_000)
    {
        SetTimeouts(tcp, authTimeoutMs);
        return new Connection(tcp, tcp.GetStream());
    }

    /// <summary>
    /// Клиент: подключиться. При tls == true проводится TLS-рукопожатие, сертификат
    /// сервера проверяет <paramref name="validateServer"/> (см. KnownHosts в клиенте).
    /// </summary>
    public static Connection Connect(string host, int port, bool tls,
        RemoteCertificateValidationCallback? validateServer, int timeoutMs = 10_000)
    {
        var tcp = new TcpClient();
        try
        {
            if (!tcp.ConnectAsync(host, port).Wait(timeoutMs))
                throw new TimeoutException($"Не удалось подключиться к {host}:{port} за {timeoutMs / 1000} с");
            SetTimeouts(tcp, timeoutMs);
            if (!tls) return new Connection(tcp, tcp.GetStream());

            var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            try
            {
                ssl.AuthenticateAsClient(new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    EnabledSslProtocols = Tls.Protocols,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    RemoteCertificateValidationCallback = validateServer,
                });
            }
            catch (Exception ex) when (ex is AuthenticationException or IOException)
            {
                ssl.Dispose();
                throw new AuthenticationException(
                    "Не удалось установить защищённое соединение: " + ex.Message +
                    " Если сервер запущен с --no-tls, подключайтесь без шифрования.", ex);
            }
            return new Connection(tcp, ssl);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    /// <summary>
    /// После рукопожатия и входа: чтение без таймаута (экран может долго не меняться),
    /// запись — с таймаутом, чтобы зависший собеседник не блокировал отправку навсегда.
    /// </summary>
    public void EnterSessionMode(int sendTimeoutMs = 30_000)
    {
        _tcp.Client.ReceiveTimeout = 0;
        _tcp.Client.SendTimeout = sendTimeoutMs;
    }

    private static void SetTimeouts(TcpClient tcp, int ms)
    {
        tcp.Client.ReceiveTimeout = ms;
        tcp.Client.SendTimeout = ms;
    }

    // ───────────────────────── свойства ─────────────────────────

    public string RemoteEndPoint => _tcp.Client.RemoteEndPoint?.ToString() ?? "?";
    public long BytesSent => Interlocked.Read(ref _bytesSent);
    public long BytesReceived => Interlocked.Read(ref _bytesReceived);
    public bool IsEncrypted => _stream is SslStream { IsEncrypted: true };

    /// <summary>Например «TLS 1.3, TLS_AES_256_GCM_SHA384» или «без шифрования».</summary>
    public string SecurityInfo
    {
        get
        {
            if (_stream is not SslStream s) return "без шифрования";
            try { return $"{Tls.Describe(s.SslProtocol)}, {s.NegotiatedCipherSuite}"; }
            catch (NotSupportedException) { return Tls.Describe(s.SslProtocol); }
        }
    }

    public string ShortSecurityInfo => _stream is SslStream s ? Tls.Describe(s.SslProtocol) : "без шифрования";

    // ───────────────────────── обмен ─────────────────────────

    /// <param name="flush">false — накапливать в буфере (сервер сбрасывает буфер в конце кадра).</param>
    public void Send(MsgType type, ReadOnlySpan<byte> payload, bool flush = true)
    {
        Span<byte> header = stackalloc byte[5];
        header[0] = (byte)type;
        BinaryPrimitives.WriteInt32LittleEndian(header[1..], payload.Length);
        lock (_writeLock)
        {
            _out.Write(header);
            _out.Write(payload);
            if (flush) _out.Flush();
        }
        Interlocked.Add(ref _bytesSent, header.Length + payload.Length);
    }

    public void Send(MsgType type, PacketWriter w, bool flush = true) => Send(type, w.Span, flush);

    public void Flush()
    {
        lock (_writeLock) _out.Flush();
    }

    /// <summary>Блокирующий приём одного сообщения. При разрыве бросает EndOfStreamException/IOException.</summary>
    public Packet Receive()
    {
        Span<byte> header = stackalloc byte[5];
        _in.ReadExactly(header);
        int len = BinaryPrimitives.ReadInt32LittleEndian(header[1..]);
        if (len < 0 || len > ProtocolInfo.MaxMessageSize)
            throw new InvalidDataException($"Некорректная длина сообщения: {len}");
        var payload = len == 0 ? Array.Empty<byte>() : new byte[len];
        _in.ReadExactly(payload);
        Interlocked.Add(ref _bytesReceived, header.Length + len);
        return new Packet((MsgType)header[0], payload);
    }

    public void Dispose()
    {
        try { _stream.Dispose(); } catch (IOException) { } // SslStream шлёт close_notify — собеседник мог уже уйти
        _tcp.Dispose();
    }
}
