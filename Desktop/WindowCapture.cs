using System.Runtime.InteropServices;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using WinRT;

namespace NexoLoL.Desktop;

// Captura de uma única janela pela API do Windows (Windows.Graphics.Capture, a mesma do OBS).
// Só o conteúdo da janela entra: notificações e janelas por cima não aparecem.
// Cada quadro chega como BGRA na memória, no máximo 30 por segundo.
internal sealed class WindowCapture : IDisposable
{
    public delegate void FrameHandler(nint pixels, int width, int height, int stride);

    readonly GraphicsCaptureItem item;
    readonly Direct3D11CaptureFramePool pool;
    readonly GraphicsCaptureSession session;
    readonly FrameHandler frame;
    readonly IDirect3DDevice device;
    Windows.Graphics.SizeInt32 poolSize;
    long lastTicks;
    int busy;
    bool disposed;
    public bool Paused { get; set; }
    public event Action? Closed;

    static readonly TimeSpan FrameInterval = TimeSpan.FromSeconds(1.0 / 30);

    WindowCapture(nint window, FrameHandler frame)
    {
        this.frame = frame;
        device = CreateDevice();
        item = CreateItem(window);
        poolSize = item.Size;
        pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, poolSize);
        session = pool.CreateCaptureSession(item);
        session.IsCursorCaptureEnabled = true;
        item.Closed += (_, _) => Closed?.Invoke();
        pool.FrameArrived += OnFrame;
        session.StartCapture();
    }

    public static bool Supported => GraphicsCaptureSession.IsSupported();
    public static WindowCapture Start(nint window, FrameHandler frame) => new(window, frame);

    void OnFrame(Direct3D11CaptureFramePool sender, object args)
    {
        using var captured = sender.TryGetNextFrame();
        if (captured is null || disposed) return;
        var size = captured.ContentSize;
        if (size.Width != poolSize.Width || size.Height != poolSize.Height)
        {
            // A janela mudou de tamanho: recria o pool no tamanho novo e espera o próximo quadro.
            poolSize = size;
            sender.Recreate(device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, size);
            return;
        }
        long now = DateTime.UtcNow.Ticks;
        if (Paused || now - lastTicks < FrameInterval.Ticks || Interlocked.Exchange(ref busy, 1) == 1) return;
        lastTicks = now;
        try
        {
            using var bitmap = SoftwareBitmap.CreateCopyFromSurfaceAsync(captured.Surface).AsTask().GetAwaiter().GetResult();
            using var buffer = bitmap.LockBuffer(BitmapBufferAccessMode.Read);
            using var reference = buffer.CreateReference();
            var plane = buffer.GetPlaneDescription(0);
            unsafe
            {
                reference.As<IMemoryBufferByteAccess>().GetBuffer(out byte* data, out _);
                // O codificador de vídeo pede largura e altura pares.
                int width = Math.Min(size.Width, plane.Width) & ~1, height = Math.Min(size.Height, plane.Height) & ~1;
                if (width >= 2 && height >= 2) frame((nint)(data + plane.StartIndex), width, height, plane.Stride);
            }
        }
        catch (Exception e) when (e is COMException or ObjectDisposedException or InvalidOperationException) { }
        finally { Volatile.Write(ref busy, 0); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        pool.FrameArrived -= OnFrame;
        session.Dispose();
        pool.Dispose();
    }

    // ---------- interop: dispositivo Direct3D e item de captura a partir do HWND ----------

    static IDirect3DDevice CreateDevice()
    {
        const int Hardware = 1, BgraSupport = 0x20, SdkVersion = 7;
        int hr = D3D11CreateDevice(0, Hardware, 0, BgraSupport, 0, 0, SdkVersion, out nint d3d, out _, out nint context);
        if (hr < 0) hr = D3D11CreateDevice(0, 5 /* WARP */, 0, BgraSupport, 0, 0, SdkVersion, out d3d, out _, out context);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            var dxgiId = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(d3d, in dxgiId, out nint dxgi));
            try
            {
                Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out nint inspectable));
                try { return MarshalInterface<IDirect3DDevice>.FromAbi(inspectable); }
                finally { Marshal.Release(inspectable); }
            }
            finally { Marshal.Release(dxgi); }
        }
        finally { Marshal.Release(d3d); if (context != 0) Marshal.Release(context); }
    }

    static GraphicsCaptureItem CreateItem(nint window)
    {
        var interop = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
        var itemId = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        nint pointer = interop.CreateForWindow(window, in itemId);
        try { return GraphicsCaptureItem.FromAbi(pointer); }
        finally { Marshal.Release(pointer); }
    }

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IGraphicsCaptureItemInterop
    {
        nint CreateForWindow(nint window, in Guid iid);
        nint CreateForMonitor(nint monitor, in Guid iid);
    }

    [ComImport, Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    unsafe interface IMemoryBufferByteAccess
    {
        void GetBuffer(out byte* buffer, out uint capacity);
    }

    [DllImport("d3d11")] static extern int D3D11CreateDevice(nint adapter, int driverType, nint software, int flags, nint levels, int levelCount, int sdk, out nint device, out int level, out nint context);
    [DllImport("d3d11")] static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);
}
