using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace StealthSpike;

/// <summary>A BGRA32 capture with its top-left in screen coordinates.</summary>
internal sealed class Frame(int originX, int originY, int width, int height, byte[] bgra)
{
    public int OriginX { get; } = originX;
    public int OriginY { get; } = originY;
    public int Width { get; } = width;
    public int Height { get; } = height;
    public byte[] Bgra { get; } = bgra;

    public bool Contains(int sx, int sy) => sx >= OriginX && sy >= OriginY && sx < OriginX + Width && sy < OriginY + Height;

    public (byte R, byte G, byte B) Pixel(int sx, int sy)
    {
        int x = sx - OriginX, y = sy - OriginY;
        int i = (y * Width + x) * 4;
        return (Bgra[i + 2], Bgra[i + 1], Bgra[i]);
    }

    public void SaveCrop(string path, int sx, int sy, int w, int h)
    {
        int x0 = Math.Max(0, sx - OriginX), y0 = Math.Max(0, sy - OriginY);
        w = Math.Min(w, Width - x0); h = Math.Min(h, Height - y0);
        if (w <= 0 || h <= 0) return;
        var crop = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            Buffer.BlockCopy(Bgra, ((y0 + y) * Width + x0) * 4, crop, y * w * 4, w * 4);
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, crop, w * 4);
        bmp.Freeze();
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    public static Frame FromBitmapSource(BitmapSource src, int originX, int originY)
    {
        var conv = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        int w = conv.PixelWidth, h = conv.PixelHeight;
        var buf = new byte[w * h * 4];
        conv.CopyPixels(buf, w * 4, 0);
        return new Frame(originX, originY, w, h, buf);
    }
}

internal static unsafe class Capture
{
    // ---------- GDI: BitBlt from the screen DC (what PrintScreen, older Zoom/Teams/Slack paths, many recorders use) ----------
    public static Frame GdiScreen(int x, int y, int w, int h)
    {
        IntPtr screen = Native.GetDC(IntPtr.Zero);
        IntPtr mem = Native.CreateCompatibleDC(screen);
        IntPtr bmp = Native.CreateCompatibleBitmap(screen, w, h);
        IntPtr old = Native.SelectObject(mem, bmp);
        Native.BitBlt(mem, 0, 0, w, h, screen, x, y, Native.SRCCOPY | Native.CAPTUREBLT);
        Native.SelectObject(mem, old);
        var buf = ReadBitmap(mem, bmp, w, h);
        Native.DeleteObject(bmp); Native.DeleteDC(mem); Native.ReleaseDC(IntPtr.Zero, screen);
        return new Frame(x, y, w, h, buf);
    }

    // ---------- PrintWindow on the HUD itself (per-window capture APIs) ----------
    public static Frame PrintWindowOf(IntPtr hwnd)
    {
        Native.GetWindowRect(hwnd, out var r);
        IntPtr screen = Native.GetDC(IntPtr.Zero);
        IntPtr mem = Native.CreateCompatibleDC(screen);
        IntPtr bmp = Native.CreateCompatibleBitmap(screen, r.Width, r.Height);
        IntPtr old = Native.SelectObject(mem, bmp);
        Native.PrintWindow(hwnd, mem, Native.PW_RENDERFULLCONTENT);
        Native.SelectObject(mem, old);
        var buf = ReadBitmap(mem, bmp, r.Width, r.Height);
        Native.DeleteObject(bmp); Native.DeleteDC(mem); Native.ReleaseDC(IntPtr.Zero, screen);
        return new Frame(r.Left, r.Top, r.Width, r.Height, buf);
    }

    private static byte[] ReadBitmap(IntPtr dc, IntPtr bmp, int w, int h)
    {
        var buf = new byte[w * h * 4];
        var bih = new Native.BITMAPINFOHEADER { biSize = (uint)sizeof(Native.BITMAPINFOHEADER), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
        fixed (byte* p = buf) Native.GetDIBits(dc, bmp, 0, (uint)h, p, &bih, 0);
        return buf;
    }

    // ---------- D3D11 / DXGI via raw COM vtables ----------
    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags,
        IntPtr featureLevels, uint numLevels, uint sdkVersion, out IntPtr device, out int level, out IntPtr context);

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid iid, out IntPtr factory);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    private static Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static Guid IID_IDXGIOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");
    private static Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static Guid IID_IDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static Guid IID_IDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static Guid IID_IGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static Guid IID_IGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");

    private static IntPtr Slot(IntPtr obj, int i) => (*(IntPtr**)obj)[i];
    private static void Release(IntPtr p) { if (p != IntPtr.Zero) Marshal.Release(p); }
    private static void Check(int hr, string what) { if (hr < 0) throw new COMException($"{what} failed 0x{hr:X8}", hr); }

    [StructLayout(LayoutKind.Sequential)]
    private struct TEX2D_DESC
    {
        public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CPUAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MAPPED { public IntPtr pData; public uint RowPitch, DepthPitch; }

    /// <summary>Copies a GPU texture to CPU memory as BGRA.</summary>
    private static Frame ReadTexture(IntPtr device, IntPtr tex, int originX, int originY)
    {
        TEX2D_DESC d;
        ((delegate* unmanaged[Stdcall]<IntPtr, TEX2D_DESC*, void>)Slot(tex, 10))(tex, &d);
        var sd = d;
        sd.MipLevels = 1; sd.ArraySize = 1; sd.SampleCount = 1; sd.SampleQuality = 0;
        sd.Usage = 3; /* STAGING */ sd.BindFlags = 0; sd.CPUAccessFlags = 0x20000; /* READ */ sd.MiscFlags = 0;
        IntPtr staging, ctx;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, TEX2D_DESC*, IntPtr, IntPtr*, int>)Slot(device, 5))(device, &sd, IntPtr.Zero, &staging), "CreateTexture2D");
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, void>)Slot(device, 40))(device, &ctx);
        try
        {
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)Slot(ctx, 47))(ctx, staging, tex); // CopyResource
            MAPPED m;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int, uint, MAPPED*, int>)Slot(ctx, 14))(ctx, staging, 0, 1, 0, &m), "Map");
            int w = (int)d.Width, h = (int)d.Height;
            var buf = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                Marshal.Copy(m.pData + (int)(y * m.RowPitch), buf, y * w * 4, w * 4);
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)Slot(ctx, 15))(ctx, staging, 0); // Unmap
            return new Frame(originX, originY, w, h, buf);
        }
        finally { Release(staging); Release(ctx); }
    }

    /// <summary>Finds the DXGI adapter/output that drives the given monitor and creates a D3D11 device on it.</summary>
    private static (IntPtr device, IntPtr output) DeviceForMonitor(IntPtr hmon)
    {
        Check(CreateDXGIFactory1(ref IID_IDXGIFactory1, out IntPtr factory), "CreateDXGIFactory1");
        byte* desc = stackalloc byte[96];
        try
        {
            for (uint a = 0; ; a++)
            {
                IntPtr adapter;
                int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(factory, 7))(factory, a, &adapter);
                if (hr < 0) break;
                for (uint o = 0; ; o++)
                {
                    IntPtr output;
                    hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(adapter, 7))(adapter, o, &output);
                    if (hr < 0) break;
                    ((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)Slot(output, 7))(output, desc);
                    if (*(IntPtr*)(desc + 88) == hmon)
                    {
                        Check(D3D11CreateDevice(adapter, 0 /* UNKNOWN: adapter given */, IntPtr.Zero, 0x20 /* BGRA */, IntPtr.Zero, 0, 7,
                            out IntPtr dev, out _, out IntPtr ctx), "D3D11CreateDevice");
                        Release(ctx); Release(adapter);
                        return (dev, output);
                    }
                    Release(output);
                }
                Release(adapter);
            }
        }
        finally { Release(factory); }
        throw new InvalidOperationException("No DXGI output for primary monitor");
    }

    public static IntPtr PrimaryMonitor() => Native.MonitorFromPoint(new Native.POINT(0, 0), Native.MONITOR_DEFAULTTOPRIMARY);

    // ---------- DXGI Desktop Duplication (OBS "DXGI" method, many conferencing apps) ----------
    public static Frame DxgiDuplication()
    {
        var (dev, output) = DeviceForMonitor(PrimaryMonitor());
        IntPtr output1 = IntPtr.Zero, dupl = IntPtr.Zero;
        try
        {
            Check(Marshal.QueryInterface(output, in IID_IDXGIOutput1, out output1), "QI IDXGIOutput1");
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(output1, 22))(output1, dev, &dupl), "DuplicateOutput");
            byte* info = stackalloc byte[64];
            for (int attempt = 0; attempt < 20; attempt++)
            {
                IntPtr res;
                int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, byte*, IntPtr*, int>)Slot(dupl, 8))(dupl, 500, info, &res);
                if (hr == unchecked((int)0x887A0027)) continue; // DXGI_ERROR_WAIT_TIMEOUT
                Check(hr, "AcquireNextFrame");
                long lastPresent = *(long*)info;
                try
                {
                    if (lastPresent == 0 && attempt < 19) continue; // no desktop image in this frame yet
                    Check(Marshal.QueryInterface(res, in IID_ID3D11Texture2D, out IntPtr tex), "QI texture");
                    try { return ReadTexture(dev, tex, 0, 0); } finally { Release(tex); }
                }
                finally
                {
                    Release(res);
                    ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(dupl, 14))(dupl); // ReleaseFrame
                }
            }
            throw new TimeoutException("DXGI duplication produced no frame");
        }
        finally { Release(dupl); Release(output1); Release(output); Release(dev); }
    }

    // ---------- Windows.Graphics.Capture, monitor item (OBS "WGC" method, Teams/Zoom/Chrome on modern builds) ----------
    public static Frame WgcMonitor()
    {
        var (dev, output) = DeviceForMonitor(PrimaryMonitor());
        Release(output);
        IntPtr dxgiDev = IntPtr.Zero, inspectable = IntPtr.Zero, interop = IntPtr.Zero, itemPtr = IntPtr.Zero;
        try
        {
            Check(Marshal.QueryInterface(dev, in IID_IDXGIDevice, out dxgiDev), "QI IDXGIDevice");
            Check(CreateDirect3D11DeviceFromDXGIDevice(dxgiDev, out inspectable), "CreateDirect3D11DeviceFromDXGIDevice");
            var d3dDevice = MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);

            var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
            Check(Marshal.QueryInterface(factory.ThisPtr, in IID_IGraphicsCaptureItemInterop, out interop), "QI IGraphicsCaptureItemInterop");
            Guid itemIid = IID_IGraphicsCaptureItem;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)Slot(interop, 4))(
                interop, PrimaryMonitor(), &itemIid, &itemPtr), "CreateForMonitor");
            var item = GraphicsCaptureItem.FromAbi(itemPtr);

            using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(d3dDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, item.Size);
            using var session = pool.CreateCaptureSession(item);
            try { session.IsCursorCaptureEnabled = false; } catch { }
            // IsBorderRequired is not in the 19041 projection; the yellow border sits at the monitor edge, away from the HUDs.
            session.StartCapture();
            var deadline = DateTime.UtcNow.AddSeconds(3);
            Direct3D11CaptureFrame? frame = null;
            int seen = 0;
            while (DateTime.UtcNow < deadline)
            {
                var f = pool.TryGetNextFrame();
                if (f != null)
                {
                    frame?.Dispose();
                    frame = f;
                    if (++seen >= 2) break; // second frame: past any start-up transient
                }
                Thread.Sleep(30);
            }
            if (frame == null) throw new TimeoutException("WGC produced no frame");
            using (frame)
            {
                IntPtr surf = MarshalInterface<IDirect3DSurface>.FromManaged(frame.Surface);
                try
                {
                    Check(Marshal.QueryInterface(surf, in IID_IDirect3DDxgiInterfaceAccess, out IntPtr access), "QI DxgiInterfaceAccess");
                    try
                    {
                        IntPtr tex;
                        Guid texIid = IID_ID3D11Texture2D;
                        Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Slot(access, 3))(access, &texIid, &tex), "GetInterface");
                        try { return ReadTexture(dev, tex, 0, 0); } finally { Release(tex); }
                    }
                    finally { Release(access); }
                }
                finally { Release(surf); }
            }
        }
        finally { Release(itemPtr); Release(interop); Release(inspectable); Release(dxgiDev); Release(dev); }
    }
}
