using System.Buffers.Binary;
using System.Text;

namespace NxLite.Protocol;

/// <summary>Принятое сообщение.</summary>
public readonly record struct Packet(MsgType Type, byte[] Payload)
{
    public PacketReader Reader() => new(Payload);
}

/// <summary>Сборщик полезной нагрузки (little-endian). Переиспользуется, чтобы не плодить аллокации.</summary>
public sealed class PacketWriter
{
    private byte[] _buf = new byte[256];
    private int _len;

    public ReadOnlySpan<byte> Span => _buf.AsSpan(0, _len);

    public PacketWriter Reset()
    {
        _len = 0;
        return this;
    }

    public PacketWriter Byte(byte v)
    {
        Ensure(1);
        _buf[_len++] = v;
        return this;
    }

    public PacketWriter Bool(bool v) => Byte(v ? (byte)1 : (byte)0);

    public PacketWriter UShort(ushort v)
    {
        Ensure(2);
        BinaryPrimitives.WriteUInt16LittleEndian(_buf.AsSpan(_len), v);
        _len += 2;
        return this;
    }

    public PacketWriter Int(int v)
    {
        Ensure(4);
        BinaryPrimitives.WriteInt32LittleEndian(_buf.AsSpan(_len), v);
        _len += 4;
        return this;
    }

    public PacketWriter String(string? s)
    {
        var bytes = Encoding.UTF8.GetBytes(s ?? "");
        Int(bytes.Length);
        return Bytes(bytes);
    }

    public PacketWriter Bytes(ReadOnlySpan<byte> data)
    {
        Ensure(data.Length);
        data.CopyTo(_buf.AsSpan(_len));
        _len += data.Length;
        return this;
    }

    private void Ensure(int extra)
    {
        if (_len + extra <= _buf.Length) return;
        Array.Resize(ref _buf, Math.Max(_buf.Length * 2, _len + extra));
    }
}

/// <summary>Чтение полезной нагрузки.</summary>
public ref struct PacketReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _pos;

    public PacketReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _pos = 0;
    }

    public byte Byte() => _data[_pos++];

    public bool Bool() => Byte() != 0;

    public ushort UShort()
    {
        var v = BinaryPrimitives.ReadUInt16LittleEndian(_data[_pos..]);
        _pos += 2;
        return v;
    }

    public int Int()
    {
        var v = BinaryPrimitives.ReadInt32LittleEndian(_data[_pos..]);
        _pos += 4;
        return v;
    }

    public string String()
    {
        int n = Int();
        if (n < 0 || n > _data.Length - _pos) throw new InvalidDataException("Некорректная длина строки");
        var s = Encoding.UTF8.GetString(_data.Slice(_pos, n));
        _pos += n;
        return s;
    }

    /// <summary>Всё, что осталось до конца сообщения.</summary>
    public ReadOnlySpan<byte> Rest()
    {
        var r = _data[_pos..];
        _pos = _data.Length;
        return r;
    }
}
