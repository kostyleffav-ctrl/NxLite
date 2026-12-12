using System.Drawing.Imaging;
using System.IO.Hashing;
using NxLite.Protocol;

namespace NxLite.Server;

/// <summary>
/// Идея, взятая у NX: не слать то, что не изменилось, и не слать повторно то, что клиент уже видел.
///  1. Экран режется на тайлы; по каждому считается хэш xxHash3.
///  2. Хэш совпал с прошлым кадром — тайл пропускается.
///  3. Хэш есть в кэше клиента (например, вернулось окно или мигнул курсор) — шлём 8 байт TileCached.
///  4. Иначе тайл сжимается в JPEG/PNG и кладётся в кэш клиента в слот по кругу (FIFO).
/// Сервер хранит только индекс хэш → слот; сами картинки лежат в кэше клиента.
/// </summary>
sealed unsafe class FrameEncoder : IDisposable
{
    private readonly int _w, _h, _tile, _cols, _rows;
    private readonly ulong[] _prevHashes;
    private readonly SlotIndex _cache;
    private readonly XxHash3 _hasher = new();
    private readonly PacketWriter _pw = new();
    private readonly MemoryStream _ms = new();
    private readonly ImageCodecInfo _codec;
    private readonly EncoderParameters? _codecParams;
    private readonly TileCodec _codecId;

    public FrameEncoder(int width, int height, ServerOptions o)
    {
        _w = width;
        _h = height;
        _tile = o.TileSize;
        _cols = (width + _tile - 1) / _tile;
        _rows = (height + _tile - 1) / _tile;
        _prevHashes = new ulong[_cols * _rows];
        _cache = new SlotIndex(o.CacheSlots);

        var mime = o.Lossless ? "image/png" : "image/jpeg";
        _codec = ImageCodecInfo.GetImageEncoders().First(c => c.MimeType == mime);
        _codecId = o.Lossless ? TileCodec.Png : TileCodec.Jpeg;
        if (!o.Lossless)
        {
            _codecParams = new EncoderParameters(1);
            _codecParams.Param[0] = new EncoderParameter(Encoder.Quality, (long)o.Quality);
        }
    }

    public struct Stats
    {
        public int Changed, CacheHits, Encoded;
        public long EncodedBytes;
    }

    /// <summary>Пишет в соединение (без flush) все изменившиеся тайлы кадра.</summary>
    public Stats Encode(Bitmap frame, Connection conn)
    {
        var st = new Stats();
        var data = frame.LockBits(new Rectangle(0, 0, _w, _h), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            for (int ty = 0; ty < _rows; ty++)
            for (int tx = 0; tx < _cols; tx++)
            {
                int x = tx * _tile, y = ty * _tile;
                int tw = Math.Min(_tile, _w - x), th = Math.Min(_tile, _h - y);
                byte* origin = (byte*)data.Scan0 + (long)y * data.Stride + x * 4;

                ulong hash = HashTile(origin, data.Stride, tw, th);
                int idx = ty * _cols + tx;
                if (_prevHashes[idx] == hash) continue;
                _prevHashes[idx] = hash;
                st.Changed++;

                if (_cache.TryGet(hash, out int slot))
                {
                    _pw.Reset().Int(x).Int(y).Int(slot);
                    conn.Send(MsgType.TileCached, _pw, flush: false);
                    st.CacheHits++;
                    continue;
                }

                slot = _cache.Add(hash);
                var img = EncodeTile(origin, data.Stride, tw, th);
                _pw.Reset().Int(x).Int(y).Int(tw).Int(th).Int(slot).Byte((byte)_codecId).Bytes(img);
                conn.Send(MsgType.TileData, _pw, flush: false);
                st.Encoded++;
                st.EncodedBytes += img.Length;
            }
        }
        finally
        {
            frame.UnlockBits(data);
        }
        return st;
    }

    private ulong HashTile(byte* origin, int stride, int w, int h)
    {
        _hasher.Reset();
        for (int r = 0; r < h; r++)
            _hasher.Append(new ReadOnlySpan<byte>(origin + (long)r * stride, w * 4));
        Span<byte> size = stackalloc byte[8]; // размер тоже в хэше: крайние тайлы бывают меньше
        BitConverter.TryWriteBytes(size, w);
        BitConverter.TryWriteBytes(size[4..], h);
        _hasher.Append(size);
        ulong hsh = _hasher.GetCurrentHashAsUInt64();
        return hsh == 0 ? 1 : hsh; // 0 зарезервирован под «ещё не отправлялся»
    }

    private ReadOnlySpan<byte> EncodeTile(byte* origin, int stride, int w, int h)
    {
        // Bitmap-обёртка прямо над памятью кадра — без копирования пикселей.
        using var tile = new Bitmap(w, h, stride, PixelFormat.Format32bppRgb, (IntPtr)origin);
        _ms.SetLength(0);
        tile.Save(_ms, _codec, _codecParams);
        return _ms.GetBuffer().AsSpan(0, (int)_ms.Length);
    }

    public void Dispose()
    {
        _codecParams?.Dispose();
        _ms.Dispose();
    }

    /// <summary>Детерминированный кольцевой индекс слотов: клиент хранит картинки, сервер — только хэши.</summary>
    private sealed class SlotIndex(int capacity)
    {
        private readonly Dictionary<ulong, int> _map = new(capacity);
        private readonly ulong[] _slotHash = new ulong[capacity];
        private int _next;

        public bool TryGet(ulong hash, out int slot) => _map.TryGetValue(hash, out slot);

        public int Add(ulong hash)
        {
            int slot = _next;
            _next = (_next + 1) % _slotHash.Length;
            if (_slotHash[slot] != 0) _map.Remove(_slotHash[slot]); // вытесняем самый старый
            _slotHash[slot] = hash;
            _map[hash] = slot;
            return slot;
        }
    }
}
