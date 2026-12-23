using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using MiniCam.Native;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace MiniCam.Services;

/// <summary>
/// Zero-dependency Windows.Graphics.Capture (WGC) single-window capture service using direct
/// WinRT COM vtable interop against the built-in Windows 10/11 OS runtime (no 25MB SDK projection DLL).
/// </summary>
public sealed unsafe class WgcWindowCaptureService : IDisposable
{
    private const int DirectXPixelFormatB8G8R8A8UIntNormalized = 87;

    private static readonly Guid IidGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid IidGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IidFramePoolStatics2 = new("589B103F-6BBC-5DF5-A991-02E28B3B66D5");
    private static readonly Guid IidCaptureSession2 = new("2C39AE40-7D2E-5044-804E-8B6799D4CF9E");
    private static readonly Guid IidCaptureSession3 = new("F2CDD966-22AE-5EA1-9596-3A289344C3BE");
    private static readonly Guid IidClosable = new("30D5A829-7FA4-4026-83BB-D75BAE4EA99E");
    private static readonly Guid IidDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Guid IidId3d11Texture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    [StructLayout(LayoutKind.Sequential)]
    private struct SizeInt32
    {
        public int Width;
        public int Height;
    }

    [DllImport("combase.dll", PreserveSig = false)]
    private static extern void WindowsCreateString(
        [MarshalAs(UnmanagedType.LPWStr)] string sourceString,
        uint length,
        out nint hstring);

    [DllImport("combase.dll", PreserveSig = false)]
    private static extern void WindowsDeleteString(nint hstring);

    [DllImport("combase.dll", PreserveSig = false)]
    private static extern void RoGetActivationFactory(
        nint activatableClassId,
        ref Guid iid,
        out nint factory);

    private nint _targetHwnd;
    private ID3D11Device? _d3dDevice;
    private ID3D11DeviceContext? _d3dContext;
    private ID3D11Texture2D? _stagingTexture;
    private int _stagingWidth;
    private int _stagingHeight;

    private nint _winrtDevicePtr;
    private nint _captureItemPtr;
    private nint _framePoolPtr;
    private nint _sessionPtr;

    private byte[]? _latestBgraFrame;
    private int _targetWidth;
    private int _targetHeight;
    private SizeInt32 _lastPoolSize;
    private CancellationTokenSource? _cts;
    private Task? _pumpTask;
    private bool _disposed;

    public int CaptureWidth => _targetWidth;
    public int CaptureHeight => _targetHeight;

    public event Action? TargetWindowClosed;

    public void Initialize(nint hwnd, bool captureCursor)
    {
        if (!Win32.IsWindow(hwnd))
            throw new InvalidOperationException("目标窗口已关闭，无法录制。");

        _targetHwnd = hwnd;
        _captureItemPtr = CreateCaptureItemForWindow(hwnd);

        var initialSize = GetCaptureItemSize(_captureItemPtr);
        if (initialSize.Width < 2 || initialSize.Height < 2)
            throw new InvalidOperationException("目标窗口尺寸无效（可能已最小化）。");

        // Lock output canvas to even dimensions for H.264/HEVC yuv420p compatibility
        _targetWidth = Math.Max(2, initialSize.Width & ~1);
        _targetHeight = Math.Max(2, initialSize.Height & ~1);
        _lastPoolSize = initialSize;
        _latestBgraFrame = new byte[_targetWidth * _targetHeight * 4];

        D3D11.D3D11CreateDevice(
            null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0],
            out _d3dDevice,
            out _d3dContext).CheckError();

        using var dxgiDevice = _d3dDevice.QueryInterface<IDXGIDevice>();
        uint hr = Win32.CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out _winrtDevicePtr);
        if (hr != 0 || _winrtDevicePtr == nint.Zero)
            throw new COMException("无法初始化 Windows Graphics Capture D3D11 设备。", (int)hr);

        _framePoolPtr = CreateFramePoolFreeThreaded(_winrtDevicePtr, DirectXPixelFormatB8G8R8A8UIntNormalized, 2, initialSize);
        _sessionPtr = CreateCaptureSession(_framePoolPtr, _captureItemPtr);

        // Configure optional cursor & border properties gracefully across Win10/Win11 builds
        TrySetCursorCaptureEnabled(_sessionPtr, captureCursor);
        TrySetBorderRequired(_sessionPtr, false);

        StartCaptureSession(_sessionPtr);
    }

    public void StartStreaming(Stream outputStream, int fps, CancellationToken externalCt)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        _pumpTask = Task.Run(() => RunVideoPacer(outputStream, fps, _cts.Token), CancellationToken.None);
    }

    public void StopStreaming()
    {
        _cts?.Cancel();
        try { _pumpTask?.Wait(2500); } catch { }
    }

    private void RunVideoPacer(Stream outputStream, int fps, CancellationToken ct)
    {
        double frameDurationMs = 1000.0 / Math.Max(1, fps);
        var sw = Stopwatch.StartNew();
        long frameIndex = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!Win32.IsWindow(_targetHwnd))
                {
                    TargetWindowClosed?.Invoke();
                    break;
                }

                double nextFrameMs = frameIndex * frameDurationMs;
                double remainingMs = nextFrameMs - sw.Elapsed.TotalMilliseconds;
                if (remainingMs > 2.0)
                {
                    // Drain any ready frame while waiting so the pool never stalls
                    PollLatestFrame();
                    Thread.Sleep((int)Math.Min(10, remainingMs - 1));
                    continue;
                }
                if (remainingMs > 0)
                {
                    Thread.SpinWait(100);
                    continue;
                }

                PollLatestFrame();

                if (_latestBgraFrame != null)
                {
                    outputStream.Write(_latestBgraFrame, 0, _latestBgraFrame.Length);
                }

                frameIndex++;

                if (sw.Elapsed.TotalMilliseconds - nextFrameMs > frameDurationMs * 4)
                {
                    frameIndex = (long)(sw.Elapsed.TotalMilliseconds / frameDurationMs);
                }
            }
        }
        catch (IOException)
        {
            // FFmpeg closed stdin
        }
        catch (OperationCanceledException)
        {
            // Normal stop
        }
        finally
        {
            try { outputStream.Flush(); } catch { }
            try { outputStream.Close(); } catch { }
        }
    }

    private void PollLatestFrame()
    {
        if (_disposed || _framePoolPtr == nint.Zero || _d3dDevice == null || _d3dContext == null)
            return;

        // Drain queued frames and copy only the newest one
        nint newestFrame = nint.Zero;
        while (true)
        {
            nint next = TryGetNextFrame(_framePoolPtr);
            if (next == nint.Zero) break;

            if (newestFrame != nint.Zero)
                CloseAndRelease(newestFrame);
            newestFrame = next;
        }

        if (newestFrame == nint.Zero)
            return;

        try
        {
            var contentSize = GetFrameContentSize(newestFrame);
            bool needRecreate = contentSize.Width > 0 && contentSize.Height > 0 &&
                (contentSize.Width != _lastPoolSize.Width || contentSize.Height != _lastPoolSize.Height);

            nint surfacePtr = GetFrameSurface(newestFrame);
            if (surfacePtr != nint.Zero)
            {
                try
                {
                    using var surfaceTexture = GetTextureFromSurface(surfacePtr);
                    if (surfaceTexture != null)
                    {
                        CopyTextureToBuffer(surfaceTexture, contentSize);
                    }
                }
                finally
                {
                    Marshal.Release(surfacePtr);
                }
            }

            if (needRecreate && _winrtDevicePtr != nint.Zero && !_disposed)
            {
                _lastPoolSize = contentSize;
                TryRecreateFramePool(_framePoolPtr, _winrtDevicePtr, DirectXPixelFormatB8G8R8A8UIntNormalized, 2, contentSize);
            }
        }
        catch
        {
            // Ignore transient frame copy errors during window resize/transition
        }
        finally
        {
            CloseAndRelease(newestFrame);
        }
    }

    private void CopyTextureToBuffer(ID3D11Texture2D surfaceTexture, SizeInt32 contentSize)
    {
        var desc = surfaceTexture.Description;
        EnsureStagingTexture((int)desc.Width, (int)desc.Height, desc.Format);
        if (_stagingTexture == null || _d3dContext == null || _latestBgraFrame == null)
            return;

        _d3dContext.CopyResource(_stagingTexture, surfaceTexture);
        var mapped = _d3dContext.Map(_stagingTexture, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            if (mapped.DataPointer == nint.Zero) return;

            int srcW = Math.Min((int)desc.Width, Math.Max(1, contentSize.Width));
            int srcH = Math.Min((int)desc.Height, Math.Max(1, contentSize.Height));
            int copyW = Math.Min(srcW, _targetWidth);
            int copyH = Math.Min(srcH, _targetHeight);
            int rowBytes = copyW * 4;
            int dstStride = _targetWidth * 4;

            if (rowBytes <= 0 || copyH <= 0) return;

            if (copyW < _targetWidth || copyH < _targetHeight)
            {
                Array.Clear(_latestBgraFrame);
            }

            fixed (byte* dstBase = _latestBgraFrame)
            {
                byte* srcBase = (byte*)mapped.DataPointer;
                for (int y = 0; y < copyH; y++)
                {
                    Buffer.MemoryCopy(
                        srcBase + (long)y * mapped.RowPitch,
                        dstBase + (long)y * dstStride,
                        rowBytes,
                        rowBytes);
                }
            }
        }
        finally
        {
            _d3dContext.Unmap(_stagingTexture, 0);
        }
    }

    private void EnsureStagingTexture(int width, int height, Format format)
    {
        if (_stagingTexture != null && _stagingWidth == width && _stagingHeight == height)
            return;

        _stagingTexture?.Dispose();
        _stagingTexture = _d3dDevice!.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None
        });
        _stagingWidth = width;
        _stagingHeight = height;
    }

    // ==================== Direct WinRT COM Vtable Helpers ====================

    private static nint CreateCaptureItemForWindow(nint hwnd)
    {
        const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
        WindowsCreateString(className, (uint)className.Length, out nint hstring);
        try
        {
            Guid interopIid = IidGraphicsCaptureItemInterop;
            RoGetActivationFactory(hstring, ref interopIid, out nint factoryPtr);
            try
            {
                // IGraphicsCaptureItemInterop::CreateForWindow is slot 3 (inherits IUnknown)
                nint* vtbl = *(nint**)factoryPtr;
                var createForWindow = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)vtbl[3];
                Guid itemIid = IidGraphicsCaptureItem;
                nint itemPtr = nint.Zero;
                int hr = createForWindow(factoryPtr, hwnd, &itemIid, &itemPtr);
                if (hr != 0 || itemPtr == nint.Zero)
                    throw new COMException("无法为所选窗口创建捕获会话。", hr);
                return itemPtr;
            }
            finally
            {
                Marshal.Release(factoryPtr);
            }
        }
        finally
        {
            WindowsDeleteString(hstring);
        }
    }

    private static SizeInt32 GetCaptureItemSize(nint itemPtr)
    {
        // IGraphicsCaptureItem::get_Size is slot 7
        nint* vtbl = *(nint**)itemPtr;
        var getSize = (delegate* unmanaged[Stdcall]<nint, SizeInt32*, int>)vtbl[7];
        SizeInt32 size;
        int hr = getSize(itemPtr, &size);
        if (hr != 0) throw new COMException("无法读取目标窗口尺寸。", hr);
        return size;
    }

    private static nint CreateFramePoolFreeThreaded(nint winrtDevicePtr, int pixelFormat, int numBuffers, SizeInt32 size)
    {
        const string className = "Windows.Graphics.Capture.Direct3D11CaptureFramePool";
        WindowsCreateString(className, (uint)className.Length, out nint hstring);
        try
        {
            Guid statics2Iid = IidFramePoolStatics2;
            RoGetActivationFactory(hstring, ref statics2Iid, out nint factoryPtr);
            try
            {
                // IDirect3D11CaptureFramePoolStatics2::CreateFreeThreaded is slot 6
                nint* vtbl = *(nint**)factoryPtr;
                var createFn = (delegate* unmanaged[Stdcall]<nint, nint, int, int, SizeInt32, nint*, int>)vtbl[6];
                nint poolPtr = nint.Zero;
                int hr = createFn(factoryPtr, winrtDevicePtr, pixelFormat, numBuffers, size, &poolPtr);
                if (hr != 0 || poolPtr == nint.Zero)
                    throw new COMException("无法创建 WGC 帧缓冲池。", hr);
                return poolPtr;
            }
            finally
            {
                Marshal.Release(factoryPtr);
            }
        }
        finally
        {
            WindowsDeleteString(hstring);
        }
    }

    private static void TryRecreateFramePool(nint poolPtr, nint winrtDevicePtr, int pixelFormat, int numBuffers, SizeInt32 size)
    {
        // IDirect3D11CaptureFramePool::Recreate is slot 6
        nint* vtbl = *(nint**)poolPtr;
        var recreate = (delegate* unmanaged[Stdcall]<nint, nint, int, int, SizeInt32, int>)vtbl[6];
        _ = recreate(poolPtr, winrtDevicePtr, pixelFormat, numBuffers, size);
    }

    private static nint TryGetNextFrame(nint poolPtr)
    {
        // IDirect3D11CaptureFramePool::TryGetNextFrame is slot 7
        nint* vtbl = *(nint**)poolPtr;
        var tryGet = (delegate* unmanaged[Stdcall]<nint, nint*, int>)vtbl[7];
        nint framePtr = nint.Zero;
        int hr = tryGet(poolPtr, &framePtr);
        return hr == 0 ? framePtr : nint.Zero;
    }

    private static nint CreateCaptureSession(nint poolPtr, nint itemPtr)
    {
        // IDirect3D11CaptureFramePool::CreateCaptureSession is slot 10
        nint* vtbl = *(nint**)poolPtr;
        var createSession = (delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)vtbl[10];
        nint sessionPtr = nint.Zero;
        int hr = createSession(poolPtr, itemPtr, &sessionPtr);
        if (hr != 0 || sessionPtr == nint.Zero)
            throw new COMException("无法创建 WGC 捕获会话。", hr);
        return sessionPtr;
    }

    private static nint GetFrameSurface(nint framePtr)
    {
        // IDirect3D11CaptureFrame::get_Surface is slot 6
        nint* vtbl = *(nint**)framePtr;
        var getSurface = (delegate* unmanaged[Stdcall]<nint, nint*, int>)vtbl[6];
        nint surfacePtr = nint.Zero;
        int hr = getSurface(framePtr, &surfacePtr);
        return hr == 0 ? surfacePtr : nint.Zero;
    }

    private static SizeInt32 GetFrameContentSize(nint framePtr)
    {
        // IDirect3D11CaptureFrame::get_ContentSize is slot 8
        nint* vtbl = *(nint**)framePtr;
        var getContentSize = (delegate* unmanaged[Stdcall]<nint, SizeInt32*, int>)vtbl[8];
        SizeInt32 size;
        return getContentSize(framePtr, &size) == 0 ? size : default;
    }

    private static void StartCaptureSession(nint sessionPtr)
    {
        // IGraphicsCaptureSession::StartCapture is slot 6
        nint* vtbl = *(nint**)sessionPtr;
        var startCapture = (delegate* unmanaged[Stdcall]<nint, int>)vtbl[6];
        int hr = startCapture(sessionPtr);
        if (hr != 0) throw new COMException("无法启动 WGC 捕获。", hr);
    }

    private static void TrySetCursorCaptureEnabled(nint sessionPtr, bool enabled)
    {
        Guid iid = IidCaptureSession2;
        if (Marshal.QueryInterface(sessionPtr, in iid, out nint s2Ptr) != 0 || s2Ptr == nint.Zero)
            return;
        try
        {
            // IGraphicsCaptureSession2::put_IsCursorCaptureEnabled is slot 7
            nint* vtbl = *(nint**)s2Ptr;
            var putCursor = (delegate* unmanaged[Stdcall]<nint, byte, int>)vtbl[7];
            _ = putCursor(s2Ptr, enabled ? (byte)1 : (byte)0);
        }
        finally
        {
            Marshal.Release(s2Ptr);
        }
    }

    private static void TrySetBorderRequired(nint sessionPtr, bool required)
    {
        Guid iid = IidCaptureSession3;
        if (Marshal.QueryInterface(sessionPtr, in iid, out nint s3Ptr) != 0 || s3Ptr == nint.Zero)
            return;
        try
        {
            // IGraphicsCaptureSession3::put_IsBorderRequired is slot 7
            nint* vtbl = *(nint**)s3Ptr;
            var putBorder = (delegate* unmanaged[Stdcall]<nint, byte, int>)vtbl[7];
            _ = putBorder(s3Ptr, required ? (byte)1 : (byte)0);
        }
        finally
        {
            Marshal.Release(s3Ptr);
        }
    }

    private static ID3D11Texture2D? GetTextureFromSurface(nint surfacePtr)
    {
        Guid accessGuid = IidDirect3DDxgiInterfaceAccess;
        if (Marshal.QueryInterface(surfacePtr, in accessGuid, out nint accessPtr) != 0 || accessPtr == nint.Zero)
            return null;

        try
        {
            // IDirect3DDxgiInterfaceAccess::GetInterface is slot 3
            nint* vtbl = *(nint**)accessPtr;
            var getInterface = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)vtbl[3];
            Guid texGuid = IidId3d11Texture2D;
            nint texPtr = nint.Zero;
            int hr = getInterface(accessPtr, &texGuid, &texPtr);
            return (hr == 0 && texPtr != nint.Zero) ? new ID3D11Texture2D(texPtr) : null;
        }
        finally
        {
            Marshal.Release(accessPtr);
        }
    }

    private static void CloseAndRelease(nint comPtr)
    {
        if (comPtr == nint.Zero) return;
        try
        {
            Guid closableIid = IidClosable;
            if (Marshal.QueryInterface(comPtr, in closableIid, out nint closablePtr) == 0 && closablePtr != nint.Zero)
            {
                try
                {
                    // IClosable::Close is slot 6
                    nint* vtbl = *(nint**)closablePtr;
                    var closeFn = (delegate* unmanaged[Stdcall]<nint, int>)vtbl[6];
                    _ = closeFn(closablePtr);
                }
                finally
                {
                    Marshal.Release(closablePtr);
                }
            }
        }
        catch { }

        try { Marshal.Release(comPtr); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        StopStreaming();

        CloseAndRelease(_sessionPtr);
        _sessionPtr = nint.Zero;

        CloseAndRelease(_framePoolPtr);
        _framePoolPtr = nint.Zero;

        if (_captureItemPtr != nint.Zero)
        {
            try { Marshal.Release(_captureItemPtr); } catch { }
            _captureItemPtr = nint.Zero;
        }

        CloseAndRelease(_winrtDevicePtr);
        _winrtDevicePtr = nint.Zero;

        try { _stagingTexture?.Dispose(); } catch { }
        try { _d3dContext?.Dispose(); } catch { }
        try { _d3dDevice?.Dispose(); } catch { }
        _cts?.Dispose();
    }
}
