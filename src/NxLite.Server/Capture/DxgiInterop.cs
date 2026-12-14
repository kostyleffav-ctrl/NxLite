using System.Runtime.InteropServices;

namespace NxLite.Server.Capture;

/// <summary>
/// Минимальный interop с DXGI 1.2 и Direct3D 11 без сторонних пакетов: вызовы идут
/// напрямую через таблицы виртуальных методов COM (function pointers).
/// Индексы методов и IID сверены с dxgi.idl / dxgi1_2.idl / d3d11.idl.
/// </summary>
static unsafe class Dx
{
    // ── HRESULT ──
    public const int S_OK = 0;
    public const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);
    public const int DXGI_ERROR_MORE_DATA = unchecked((int)0x887A0003);
    public const int DXGI_ERROR_ACCESS_LOST = unchecked((int)0x887A0026);
    public const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);

    // ── константы ──
    public const int D3D_DRIVER_TYPE_UNKNOWN = 0;
    public const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    public const uint D3D11_SDK_VERSION = 7;
    public const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    public const uint D3D11_USAGE_STAGING = 3;
    public const uint D3D11_CPU_ACCESS_READ = 0x20000;
    public const uint D3D11_MAP_READ = 1;
    public const uint DXGI_MODE_ROTATION_UNSPECIFIED = 0;
    public const uint DXGI_MODE_ROTATION_IDENTITY = 1;

    // ── IID ──
    public static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    public static readonly Guid IID_IDXGIOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");
    public static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    // ── структуры ──
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
        public readonly Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DXGI_OUTPUT_DESC
    {
        public fixed char DeviceName[32];
        public RECT DesktopCoordinates;
        public int AttachedToDesktop;
        public uint Rotation;
        public IntPtr Monitor;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DXGI_MODE_DESC
    {
        public uint Width, Height;
        public uint RefreshNumerator, RefreshDenominator;
        public uint Format, ScanlineOrdering, Scaling;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DXGI_OUTDUPL_DESC
    {
        public DXGI_MODE_DESC ModeDesc;
        public uint Rotation;
        public int DesktopImageInSystemMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DXGI_OUTDUPL_FRAME_INFO
    {
        public long LastPresentTime;
        public long LastMouseUpdateTime;
        public uint AccumulatedFrames;
        public int RectsCoalesced;
        public int ProtectedContentMaskedOut;
        public POINT PointerPosition;
        public int PointerVisible;
        public uint TotalMetadataBufferSize;
        public uint PointerShapeBufferSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DXGI_OUTDUPL_MOVE_RECT
    {
        public POINT SourcePoint;
        public RECT DestinationRect;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_TEXTURE2D_DESC
    {
        public uint Width, Height, MipLevels, ArraySize, Format;
        public uint SampleCount, SampleQuality;
        public uint Usage, BindFlags, CPUAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_MAPPED_SUBRESOURCE
    {
        public IntPtr pData;
        public uint RowPitch;
        public uint DepthPitch;
    }

    // ── экспортируемые функции ──
    [DllImport("dxgi.dll", ExactSpelling = true)]
    public static extern int CreateDXGIFactory1(Guid* riid, IntPtr* ppFactory);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    public static extern int D3D11CreateDevice(
        IntPtr pAdapter, int driverType, IntPtr software, uint flags,
        IntPtr pFeatureLevels, uint featureLevels, uint sdkVersion,
        IntPtr* ppDevice, int* pFeatureLevel, IntPtr* ppImmediateContext);

    // ── IUnknown ──
    private static void** V(IntPtr p) => *(void***)p;

    public static int QueryInterface(IntPtr p, Guid iid, out IntPtr result)
    {
        IntPtr r;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)V(p)[0])(p, &iid, &r);
        result = r;
        return hr;
    }

    public static void ComRelease(ref IntPtr p)
    {
        if (p == IntPtr.Zero) return;
        ((delegate* unmanaged[Stdcall]<IntPtr, uint>)V(p)[2])(p);
        p = IntPtr.Zero;
    }

    // ── IDXGIFactory1 ──
    public static int EnumAdapters1(IntPtr factory, uint index, out IntPtr adapter)
    {
        IntPtr a;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)V(factory)[12])(factory, index, &a);
        adapter = a;
        return hr;
    }

    // ── IDXGIAdapter ──
    public static int EnumOutputs(IntPtr adapter, uint index, out IntPtr output)
    {
        IntPtr o;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)V(adapter)[7])(adapter, index, &o);
        output = o;
        return hr;
    }

    // ── IDXGIOutput / IDXGIOutput1 ──
    public static int GetOutputDesc(IntPtr output, out DXGI_OUTPUT_DESC desc)
    {
        DXGI_OUTPUT_DESC d;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, DXGI_OUTPUT_DESC*, int>)V(output)[7])(output, &d);
        desc = d;
        return hr;
    }

    public static int DuplicateOutput(IntPtr output1, IntPtr device, out IntPtr duplication)
    {
        IntPtr d;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)V(output1)[22])(output1, device, &d);
        duplication = d;
        return hr;
    }

    // ── IDXGIOutputDuplication ──
    public static DXGI_OUTDUPL_DESC GetDuplDesc(IntPtr dupl)
    {
        DXGI_OUTDUPL_DESC d;
        ((delegate* unmanaged[Stdcall]<IntPtr, DXGI_OUTDUPL_DESC*, void>)V(dupl)[7])(dupl, &d);
        return d;
    }

    public static int AcquireNextFrame(IntPtr dupl, uint timeoutMs, out DXGI_OUTDUPL_FRAME_INFO info, out IntPtr resource)
    {
        DXGI_OUTDUPL_FRAME_INFO i;
        IntPtr r = IntPtr.Zero;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, DXGI_OUTDUPL_FRAME_INFO*, IntPtr*, int>)V(dupl)[8])(dupl, timeoutMs, &i, &r);
        info = i;
        resource = r;
        return hr;
    }

    public static int GetFrameDirtyRects(IntPtr dupl, uint bufferBytes, RECT* buffer, out uint requiredBytes)
    {
        uint req;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, RECT*, uint*, int>)V(dupl)[9])(dupl, bufferBytes, buffer, &req);
        requiredBytes = req;
        return hr;
    }

    public static int GetFrameMoveRects(IntPtr dupl, uint bufferBytes, DXGI_OUTDUPL_MOVE_RECT* buffer, out uint requiredBytes)
    {
        uint req;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, DXGI_OUTDUPL_MOVE_RECT*, uint*, int>)V(dupl)[10])(dupl, bufferBytes, buffer, &req);
        requiredBytes = req;
        return hr;
    }

    public static int ReleaseFrame(IntPtr dupl) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, int>)V(dupl)[14])(dupl);

    // ── ID3D11Device ──
    public static int CreateTexture2D(IntPtr device, in D3D11_TEXTURE2D_DESC desc, out IntPtr texture)
    {
        IntPtr t;
        fixed (D3D11_TEXTURE2D_DESC* pd = &desc)
        {
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, D3D11_TEXTURE2D_DESC*, IntPtr, IntPtr*, int>)V(device)[5])(device, pd, IntPtr.Zero, &t);
            texture = t;
            return hr;
        }
    }

    // ── ID3D11DeviceContext ──
    public static int Map(IntPtr ctx, IntPtr resource, uint subresource, uint mapType, out D3D11_MAPPED_SUBRESOURCE mapped)
    {
        D3D11_MAPPED_SUBRESOURCE m;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, D3D11_MAPPED_SUBRESOURCE*, int>)V(ctx)[14])(ctx, resource, subresource, mapType, 0, &m);
        mapped = m;
        return hr;
    }

    public static void Unmap(IntPtr ctx, IntPtr resource, uint subresource) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)V(ctx)[15])(ctx, resource, subresource);

    public static void CopyResource(IntPtr ctx, IntPtr dst, IntPtr src) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)V(ctx)[47])(ctx, dst, src);

    public static void Check(int hr, string what)
    {
        if (hr < 0) throw new DxgiException(hr, what);
    }
}

sealed class DxgiException(int hr, string what)
    : Exception($"{what}: HRESULT 0x{hr:X8}{Explain(hr)}")
{
    private static string Explain(int hr) => (uint)hr switch
    {
        0x80070005 => " (E_ACCESSDENIED: экран блокировки, UAC или нет прав)",
        0x80070057 => " (E_INVALIDARG: устройство не на том адаптере или дублирование уже запущено)",
        0x887A0004 => " (DXGI_ERROR_UNSUPPORTED: не поддерживается, например в RDP-сеансе или на базовом видеодрайвере)",
        0x887A0022 => " (DXGI_ERROR_NOT_CURRENTLY_AVAILABLE: превышен лимит одновременных дублирований)",
        0x887A0026 => " (DXGI_ERROR_ACCESS_LOST: сменился режим экрана или рабочий стол)",
        _ => "",
    };
}
