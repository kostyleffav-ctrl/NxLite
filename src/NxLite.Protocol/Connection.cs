using System.Buffers.Binary;
using System.Net.Sockets;

namespace NxLite.Protocol;

/// <summary>
/// TCP-соединение с кадрированием сообщений. Отправка потокобезопасна,
/// приём — из одного потока. Шифрования нет: всё идёт открытым текстом.
/// </summary>
public sealed class Connection : IDisposable
{
    private readonly TcpClient _tcp;
    private readonly BufferedStream _in;
    private readonly BufferedStream _out;
    private readonly object _writeLock = new();
    private long _bytesSent;
    private long _bytesReceived;

    public Connection(TcpClient tcp)
    {
        _tcp = tcp;
        _tcp.NoDelay = true; // ввод должен уходить сразу, без алгоритма Нейгла
        var net = tcp.GetStream();
        _in = new BufferedStream(net, 1 << 16);
        _out = new BufferedStream(net, 1 << 16);
    }

    public static Connection Connect(string host, int port, int timeoutMs = 5000)
    {
        var tcp = new TcpClient();
        if (!tcp.ConnectAsync(host, port).Wait(timeoutMs))
        {
            tcp.Dispose();
            throw new TimeoutException($"Не удалось подключиться к {host}:{port} за {timeoutMs} мс");
        }
        return new Connection(tcp);
    }

    public string RemoteEndPoint => _tcp.Client.RemoteEndPoint?.ToString() ?? "?";
    public long BytesSent => Interlocked.Read(ref _bytesSent);
    public long BytesReceived => Interlocked.Read(ref _bytesReceived);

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

    public void Dispose() => _tcp.Dispose();
}
