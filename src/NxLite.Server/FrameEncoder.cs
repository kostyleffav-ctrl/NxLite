using System.Drawing.Imaging;
using System.IO.Hashing;
using NxLite.Protocol;
using NxLite.Server.Capture;

namespace NxLite.Server;

/// <summary>
/// Идея, взятая у NX: не слать то, что не изменилось, и не слать повторно то, что клиент уже видел.
///  0. Сдвиги (move rects от DXGI) уходят командой CopyRect: клиент сам переносит пиксели.
///  1. Экран режется на тайлы; проверяются только тайлы, задетые dirty rects
///     (для GDI — все). По каждому считается хэш xxHash3.
///  2. Хэш совпал с прошлым — тайл пропускается.
///  3. Хэш есть в кэше клиента (вернулось окно, мигнул курсор) — шлём 12 байт TileCached.
///  4. Иначе тайл сжимается в JPEG/PNG и кладётся в кэш клиента в слот по кругу (FIFO).
/// Сервер хранит только индекс хэш → слот; сами картинки лежат на клиенте.
/// </summary>
sealed unsafe class FrameEncoder : IDisposable
{
    private readonly int _w, _h, _tile, _cols, _rows;
    private readonly Rectangle _bounds;
    private readonly ulong[] _prevHashes;   // что сейчас показывает клиент (0 — неизвестно, слать обязательно)
    private readonly bool[] _check;         // тайлы, которые нужно проверить в этом кадре
    private readonly bool[] _movedIn;       // тайлы, целиком накрытые CopyRect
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
        _bounds = new Rectangle(0, 0, width, height);
        _tile = o.TileSize;
        _cols = (width + _tile - 1) / _tile;
        _rows = (height + _tile - 1) / _tile;
        _prevHashes = new ulong[_cols * _rows];
        _check = new bool[_cols * _rows];
        _movedIn = new bool[_cols * _rows];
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

    public int Width => _w;
    public int Height => _h;

    public struct Stats
    {
        public int Checked, Changed, CacheHits, Encoded, Moves;
        public long EncodedBytes;
        public readonly bool Empty => Changed == 0 && Moves == 0;
    }

    /// <summary>Пишет в соединение (без flush) все изменения кадра.</summary>
    public Stats Encode(CapturedFrame f, Connection conn)
    {
        var st = new Stats();
        byte* basePtr = (byte*)f.Data;
        int stride = f.Stride;

        if (f.Full)
        {
            Array.Fill(_check, true);
        }
        else
        {
            Array.Clear(_check);
            ApplyMoves(f, conn, ref st);
            foreach (var d in f.Dirty)
                MarkTiles(d, _check);
            ResolveMovedTiles(basePtr, stride);
        }

        for (int ty = 0; ty < _rows; ty++)
        for (int tx = 0; tx < _cols; tx++)
        {
            int idx = ty * _cols + tx;
            if (!_check[idx]) continue;
            st.Checked++;

            var r = TileRect(tx, ty);
            byte* origin = basePtr + (long)r.Y * stride + r.X * 4;
            ulong hash = HashTile(origin, stride, r.Width, r.Height);
            if (_prevHashes[idx] == hash) continue;
            _prevHashes[idx] = hash;
            st.Changed++;

            if (_cache.TryGet(hash, out int slot))
            {
                _pw.Reset().Int(r.X).Int(r.Y).Int(slot);
                conn.Send(MsgType.TileCached, _pw, flush: false);
                st.CacheHits++;
                continue;
            }

            slot = _cache.Add(hash);
            var img = EncodeTile(origin, stride, r.Width, r.Height);
            _pw.Reset().Int(r.X).Int(r.Y).Int(r.Width).Int(r.Height).Int(slot).Byte((byte)_codecId).Bytes(img);
            conn.Send(MsgType.TileData, _pw, flush: false);
            st.Encoded++;
            st.EncodedBytes += img.Length;
        }
        return st;
    }

    /// <summary>
    /// Отправляет CopyRect для каждого сдвига. После сдвига у клиента в области назначения
    /// лежат «старые» пиксели из источника. Тайлы, накрытые целиком, ничего не стоят —
    /// достаточно обновить их хэш; накрытые частично придётся проверить и, скорее всего, переслать.
    /// </summary>
    private void ApplyMoves(CapturedFrame f, Connection conn, ref Stats st)
    {
        foreach (var m in f.Moves)
        {
            var dst = m.Dest;
            var src = new Rectangle(m.Source, dst.Size);
            if (dst.Width <= 0 || dst.Height <= 0) continue;
            if (!_bounds.Contains(dst) || !_bounds.Contains(src))
            {
                MarkTiles(dst, _check); // странный сдвиг за пределы экрана — просто перерисуем
                continue;
            }

            _pw.Reset().Int(src.X).Int(src.Y).Int(dst.X).Int(dst.Y).Int(dst.Width).Int(dst.Height);
            conn.Send(MsgType.CopyRect, _pw, flush: false);
            st.Moves++;

            ForEachTile(dst, (idx, tileRect) =>
            {
                if (dst.Contains(tileRect))
                {
                    _movedIn[idx] = true;
                }
                else
                {
                    _prevHashes[idx] = 0; // у клиента тайл частично сдвинут — содержимое неизвестно
                    _check[idx] = true;
                }
            });
        }
    }

    private void ResolveMovedTiles(byte* basePtr, int stride)
    {
        for (int idx = 0; idx < _movedIn.Length; idx++)
        {
            if (!_movedIn[idx]) continue;
            _movedIn[idx] = false;
            if (_check[idx])
            {
                // Тайл и сдвинут, и перерисован: прошлый хэш больше не описывает картинку клиента.
                _prevHashes[idx] = 0;
                continue;
            }
            var r = TileRect(idx % _cols, idx / _cols);
            _prevHashes[idx] = HashTile(basePtr + (long)r.Y * stride + r.X * 4, stride, r.Width, r.Height);
        }
    }

    private void MarkTiles(Rectangle rect, bool[] mask) => ForEachTile(rect, (idx, _) => mask[idx] = true);

    private void ForEachTile(Rectangle rect, Action<int, Rectangle> action)
    {
        rect.Intersect(_bounds);
        if (rect.Width <= 0 || rect.Height <= 0) return;
        int tx0 = rect.Left / _tile, tx1 = (rect.Right - 1) / _tile;
        int ty0 = rect.Top / _tile, ty1 = (rect.Bottom - 1) / _tile;
        for (int ty = ty0; ty <= ty1; ty++)
        for (int tx = tx0; tx <= tx1; tx++)
            action(ty * _cols + tx, TileRect(tx, ty));
    }

    private Rectangle TileRect(int tx, int ty)
    {
        int x = tx * _tile, y = ty * _tile;
        return new Rectangle(x, y, Math.Min(_tile, _w - x), Math.Min(_tile, _h - y));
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
        return hsh == 0 ? 1 : hsh; // 0 зарезервирован под «неизвестно»
    }

    private ReadOnlySpan<byte> EncodeTile(byte* origin, int stride, int w, int h)
    {
        // Bitmap-обёртка прямо над памятью кадра (GDI или замапленная staging-текстура) — без копирования.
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
