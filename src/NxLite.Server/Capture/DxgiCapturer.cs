using static NxLite.Server.Capture.Dx;

namespace NxLite.Server.Capture;

/// <summary>
/// Захват основного монитора через DXGI Desktop Duplication (Windows 8+).
///
/// Отличия от GDI:
///  • кадр копирует GPU, CPU читает только изменившиеся тайлы;
///  • AcquireNextFrame блокируется, пока на экране ничего не меняется (простой ≈ 0% CPU);
///  • Windows сама отдаёт dirty rects (что перерисовано) и move rects (что сдвинуто:
///    прокрутка, перетаскивание окна) — сдвиги уходят клиенту командой CopyRect без картинок.
///
/// Поток: Acquire → (копия в staging-текстуру, ReleaseFrame) → Map → кодирование → Release(Unmap).
/// </summary>
sealed unsafe class DxgiCapturer : IScreenCapturer
{
    private IntPtr _adapter, _output1, _device, _context, _dupl, _staging;
    private int _stagingW, _stagingH;
    private bool _mapped;
    private bool _needFull = true;     // после (пере)создания дублирования клиенту нужна полная сверка
    private long _retryAfter;          // когда снова пробовать DuplicateOutput после ошибки

    private RECT[] _dirtyBuf = new RECT[64];
    private DXGI_OUTDUPL_MOVE_RECT[] _moveBuf = new DXGI_OUTDUPL_MOVE_RECT[16];
    private readonly List<Rectangle> _dirty = new();
    private readonly List<MoveRect> _moves = new();

    public DxgiCapturer()
    {
        try
        {
            CreateDevice();
            Duplicate(); // при ошибке — исключение, CaptureFactory переключится на GDI
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string Name => "DXGI Desktop Duplication";
    public int Width { get; private set; }
    public int Height { get; private set; }

    // ───────────────────────── инициализация ─────────────────────────

    /// <summary>Ищем выход (монитор), расположенный в (0,0) — это основной, и создаём D3D11-устройство на его адаптере.</summary>
    private void CreateDevice()
    {
        IntPtr factory;
        Guid iid = IID_IDXGIFactory1;
        Check(CreateDXGIFactory1(&iid, &factory), "CreateDXGIFactory1");
        try
        {
            for (uint a = 0; EnumAdapters1(factory, a, out var adapter) >= 0; a++)
            {
                for (uint o = 0; EnumOutputs(adapter, o, out var output) >= 0; o++)
                {
                    bool primary = GetOutputDesc(output, out var desc) >= 0
                                   && desc.AttachedToDesktop != 0
                                   && desc.DesktopCoordinates.Left == 0
                                   && desc.DesktopCoordinates.Top == 0;
                    if (primary && QueryInterface(output, IID_IDXGIOutput1, out _output1) >= 0)
                    {
                        ComRelease(ref output);
                        _adapter = adapter;
                        goto found;
                    }
                    ComRelease(ref output);
                }
                ComRelease(ref adapter);
            }
            throw new InvalidOperationException("Не найден основной монитор среди выходов DXGI");
        }
        finally
        {
            ComRelease(ref factory);
        }

    found:
        IntPtr device, context;
        int level;
        // Устройство обязано быть создано на том же адаптере, к которому подключён монитор
        // (важно для ноутбуков с двумя GPU), поэтому драйвер UNKNOWN + явный адаптер.
        Check(D3D11CreateDevice(_adapter, D3D_DRIVER_TYPE_UNKNOWN, IntPtr.Zero, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                                IntPtr.Zero, 0, D3D11_SDK_VERSION, &device, &level, &context), "D3D11CreateDevice");
        _device = device;
        _context = context;
    }

    private void Duplicate()
    {
        Check(DuplicateOutput(_output1, _device, out _dupl), "DuplicateOutput");
        var d = GetDuplDesc(_dupl);
        if (d.Rotation != DXGI_MODE_ROTATION_UNSPECIFIED && d.Rotation != DXGI_MODE_ROTATION_IDENTITY)
        {
            ComRelease(ref _dupl);
            throw new NotSupportedException("Повёрнутый монитор не поддерживается");
        }
        Width = (int)d.ModeDesc.Width;
        Height = (int)d.ModeDesc.Height;
        EnsureStaging();
        _needFull = true;
    }

    /// <summary>Текстура в системной памяти, которую может читать CPU.</summary>
    private void EnsureStaging()
    {
        if (_staging != IntPtr.Zero && _stagingW == Width && _stagingH == Height) return;
        ComRelease(ref _staging);
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)Width,
            Height = (uint)Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM, // совпадает с BGRX у GDI — кодер не меняется
            SampleCount = 1,
            Usage = D3D11_USAGE_STAGING,
            CPUAccessFlags = D3D11_CPU_ACCESS_READ,
        };
        Check(CreateTexture2D(_device, desc, out _staging), "CreateTexture2D(staging)");
        _stagingW = Width;
        _stagingH = Height;
    }

    /// <summary>Дублирование потеряно (смена разрешения, UAC, экран блокировки, полноэкранная игра) — пересоздадим.</summary>
    private void LoseDuplication()
    {
        Release();
        ComRelease(ref _dupl);
        _needFull = true;
        _retryAfter = 0;
    }

    // ───────────────────────── захват ─────────────────────────

    public CapturedFrame? Acquire(int timeoutMs)
    {
        Release();

        if (_dupl == IntPtr.Zero)
        {
            if (Environment.TickCount64 < _retryAfter)
            {
                Thread.Sleep(timeoutMs);
                return null;
            }
            try
            {
                Duplicate();
            }
            catch (Exception ex) when (ex is DxgiException or NotSupportedException)
            {
                // Например, secure desktop (UAC/Ctrl+Alt+Del) доступен только процессу LocalSystem.
                _retryAfter = Environment.TickCount64 + 500;
                Thread.Sleep(timeoutMs);
                return null;
            }
        }

        int hr = AcquireNextFrame(_dupl, (uint)timeoutMs, out var info, out var resource);
        if (hr == DXGI_ERROR_WAIT_TIMEOUT) return null; // экран не менялся
        if (hr < 0)
        {
            LoseDuplication();
            return null;
        }

        bool haveImage = false, full = false;
        try
        {
            // LastPresentTime == 0 — изменился только курсор, картинка та же.
            if (info.LastPresentTime != 0)
            {
                full = _needFull || !ReadMetadata(info);
                if (QueryInterface(resource, IID_ID3D11Texture2D, out var texture) >= 0)
                {
                    CopyResource(_context, _staging, texture); // GPU → staging, без участия CPU
                    ComRelease(ref texture);
                    haveImage = true;
                }
            }
        }
        finally
        {
            ComRelease(ref resource);
            hr = ReleaseFrame(_dupl);
        }
        // Кадр с картинкой, который не удалось забрать: следующие сдвиги будут относительно
        // него, а клиент его не видел — значит, в следующий раз сверяем весь экран.
        if (info.LastPresentTime != 0 && !haveImage) _needFull = true;
        if (hr == DXGI_ERROR_ACCESS_LOST)
        {
            LoseDuplication();
            return null;
        }
        if (!haveImage) return null;

        if (Map(_context, _staging, 0, D3D11_MAP_READ, out var mapped) < 0)
        {
            LoseDuplication();
            return null;
        }
        _mapped = true;
        _needFull = false;

        return new CapturedFrame(mapped.pData, (int)mapped.RowPitch, Width, Height, full,
            full ? Array.Empty<MoveRect>() : _moves,
            full ? Array.Empty<Rectangle>() : _dirty);
    }

    /// <summary>Читает move/dirty rects. false — метаданных нет или они не годятся, нужна полная сверка.</summary>
    private bool ReadMetadata(in DXGI_OUTDUPL_FRAME_INFO info)
    {
        _moves.Clear();
        _dirty.Clear();
        if (info.TotalMetadataBufferSize == 0) return false;

        // ── move rects ──
        uint required;
        int hr;
        while (true)
        {
            fixed (DXGI_OUTDUPL_MOVE_RECT* p = _moveBuf)
                hr = GetFrameMoveRects(_dupl, (uint)(_moveBuf.Length * sizeof(DXGI_OUTDUPL_MOVE_RECT)), p, out required);
            if (hr != DXGI_ERROR_MORE_DATA) break;
            _moveBuf = new DXGI_OUTDUPL_MOVE_RECT[required / sizeof(DXGI_OUTDUPL_MOVE_RECT) + 1];
        }
        if (hr < 0) return false;
        int moveCount = (int)(required / sizeof(DXGI_OUTDUPL_MOVE_RECT));

        // Если с прошлого Acquire накопилось несколько кадров (мы ждали подтверждения от
        // медленного клиента) или Windows объединила прямоугольники, сдвиги могут не
        // соответствовать картинке клиента. Тогда считаем область назначения просто изменённой.
        bool movesReliable = info.AccumulatedFrames <= 1 && info.RectsCoalesced == 0;
        for (int i = 0; i < moveCount; i++)
        {
            var m = _moveBuf[i];
            var dst = m.DestinationRect.ToRectangle();
            if (movesReliable)
                _moves.Add(new MoveRect(new Point(m.SourcePoint.X, m.SourcePoint.Y), dst));
            else
                _dirty.Add(dst);
        }

        // ── dirty rects ──
        while (true)
        {
            fixed (RECT* p = _dirtyBuf)
                hr = GetFrameDirtyRects(_dupl, (uint)(_dirtyBuf.Length * sizeof(RECT)), p, out required);
            if (hr != DXGI_ERROR_MORE_DATA) break;
            _dirtyBuf = new RECT[required / sizeof(RECT) + 1];
        }
        if (hr < 0) return false;
        int dirtyCount = (int)(required / sizeof(RECT));
        for (int i = 0; i < dirtyCount; i++)
            _dirty.Add(_dirtyBuf[i].ToRectangle());

        return true;
    }

    public void Release()
    {
        if (!_mapped) return;
        Unmap(_context, _staging, 0);
        _mapped = false;
    }

    public void Dispose()
    {
        Release();
        ComRelease(ref _dupl);
        ComRelease(ref _staging);
        ComRelease(ref _context);
        ComRelease(ref _device);
        ComRelease(ref _output1);
        ComRelease(ref _adapter);
    }
}
