using System.Runtime.InteropServices;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Device = SharpDX.Direct3D11.Device;
using MapFlags = SharpDX.Direct3D11.MapFlags;

namespace ChatApp.Client.Services;

public class ScreenCaptureService : IDisposable
{
    private Device? _d3dDevice;
    private IDirect3DDevice? _winrtDevice;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _session;
    private GraphicsCaptureItem? _captureItem;
    private bool _isCapturing;
    private readonly object _lock = new();

    public event Action<byte[], int, int>? OnFrameCaptured;
    public bool IsCapturing => _isCapturing;

    public async Task<bool> StartCaptureAsync(nint hwnd)
    {
        if (_isCapturing) return true;

        AppLogger.Log($"[ScreenCapture] StartCaptureAsync hwnd={hwnd}");

        if (!GraphicsCaptureSession.IsSupported())
        {
            AppLogger.Log("[ScreenCapture] GraphicsCaptureSession NOT supported");
            return false;
        }

        try
        {
            var picker = new GraphicsCapturePicker();
            AppLogger.Log("[ScreenCapture] Picker created, initializing with window...");

            // Use IInitializeWithWindow via vtable
            InitializeWithWindow(picker, hwnd);
            AppLogger.Log("[ScreenCapture] InitializeWithWindow done, picking item...");

            _captureItem = await picker.PickSingleItemAsync();
            AppLogger.Log($"[ScreenCapture] PickSingleItemAsync returned: {(_captureItem != null ? _captureItem.DisplayName : "null")}");

            if (_captureItem == null) return false;

            _d3dDevice = new Device(SharpDX.Direct3D.DriverType.Hardware,
                DeviceCreationFlags.BgraSupport);
            _winrtDevice = CreateDirect3DDeviceFromSharpDX(_d3dDevice);
            AppLogger.Log($"[ScreenCapture] D3D device created, size={_captureItem.Size.Width}x{_captureItem.Size.Height}");

            _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                _winrtDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                _captureItem.Size);

            _framePool.FrameArrived += OnFrameArrived;
            _session = _framePool.CreateCaptureSession(_captureItem);
            _session.IsCursorCaptureEnabled = true;
            _session.StartCapture();
            _isCapturing = true;
            AppLogger.Log("[ScreenCapture] Capture started successfully");
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Log("ScreenCapture.Start", ex);
            StopCapture();
            return false;
        }
    }

    private static void InitializeWithWindow(object obj, nint hwnd)
    {
        var pUnk = Marshal.GetIUnknownForObject(obj);
        try
        {
            var iid = new Guid("3E68D4BD-7135-4D10-8018-9FB6D9F33FA1");
            var hr = Marshal.QueryInterface(pUnk, ref iid, out var initPtr);
            AppLogger.Log($"[ScreenCapture] IInitializeWithWindow QI hr=0x{hr:X8} ptr={initPtr}");
            if (hr == 0 && initPtr != nint.Zero)
            {
                try
                {
                    var vtable = Marshal.ReadIntPtr(initPtr);
                    var initFnPtr = Marshal.ReadIntPtr(vtable, 3 * nint.Size);
                    var initFn = Marshal.GetDelegateForFunctionPointer<InitializeDelegate>(initFnPtr);
                    initFn(initPtr, hwnd);
                    AppLogger.Log("[ScreenCapture] IInitializeWithWindow.Initialize called OK");
                }
                finally
                {
                    Marshal.Release(initPtr);
                }
            }
        }
        finally
        {
            Marshal.Release(pUnk);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int InitializeDelegate(nint thisPtr, nint hwnd);

    public void StopCapture()
    {
        lock (_lock)
        {
            _isCapturing = false;
        }

        try { _session?.Dispose(); } catch { }
        _session = null;
        try { _framePool?.Dispose(); } catch { }
        _framePool = null;
        _captureItem = null;

        Thread.Sleep(50);

        lock (_lock)
        {
            try { _winrtDevice?.Dispose(); } catch { }
            _winrtDevice = null;
            try { _d3dDevice?.Dispose(); } catch { }
            _d3dDevice = null;
        }
    }

    private int _frameCount;

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        using var frame = sender.TryGetNextFrame();
        if (frame == null) return;

        lock (_lock)
        {
            if (!_isCapturing || _d3dDevice == null) return;
            _frameCount++;
            if (_frameCount <= 3)
                AppLogger.Log($"[ScreenCapture] OnFrameArrived #{_frameCount}");
            try { ProcessFrame(frame); }
            catch (Exception ex)
            {
                if (_frameCount <= 5)
                    AppLogger.Log("ScreenCapture.ProcessFrame", ex);
            }
        }
    }

    private void ProcessFrame(Direct3D11CaptureFrame frame)
    {
        var surface = frame.Surface;
        var guidTexture = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c"); // ID3D11Texture2D

        // Get native IInspectable pointer, then QI for IDirect3DDxgiInterfaceAccess
        var inspectable = Marshal.GetIUnknownForObject(surface);
        if (_frameCount <= 3)
            AppLogger.Log($"[ScreenCapture] ProcessFrame inspectable={inspectable}");

        try
        {
            // The WinRT IDirect3DSurface wraps a DXGI surface accessible via
            // IDirect3DDxgiInterfaceAccess which is on the *native* WinRT object.
            // We need to get the native pointer via the CsWinRT IObjectReference.
            var objRef = MarshalInterface<IDirect3DSurface>.CreateMarshaler(surface);
            var nativePtr = MarshalInterface<IDirect3DSurface>.GetAbi(objRef);

            if (_frameCount <= 3)
                AppLogger.Log($"[ScreenCapture] nativePtr from MarshalInterface={nativePtr}");

            // QI on the native WinRT pointer for IDirect3DDxgiInterfaceAccess
            var guidAccess = new Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
            var hr = Marshal.QueryInterface(nativePtr, ref guidAccess, out var accessPtr);

            if (_frameCount <= 3)
                AppLogger.Log($"[ScreenCapture] QI on native hr=0x{hr:X8} accessPtr={accessPtr}");

            MarshalInterface<IDirect3DSurface>.DisposeMarshaler(objRef);

            if (hr != 0 || accessPtr == nint.Zero)
            {
                // Last resort: try getting texture directly via IUnknown QI
                hr = Marshal.QueryInterface(inspectable, ref guidTexture, out var directTexturePtr);
                if (_frameCount <= 3)
                    AppLogger.Log($"[ScreenCapture] Direct QI ID3D11Texture2D hr=0x{hr:X8} ptr={directTexturePtr}");

                if (hr != 0 || directTexturePtr == nint.Zero)
                {
                    Marshal.Release(inspectable);
                    return;
                }

                // Got texture directly
                CopyTextureAndEmit(directTexturePtr);
                Marshal.Release(inspectable);
                return;
            }

            Marshal.Release(inspectable);

            try
            {
                var texturePtr = GetInterfaceFromVtable(accessPtr, ref guidTexture);
                if (_frameCount <= 3)
                    AppLogger.Log($"[ScreenCapture] GetInterface ID3D11Texture2D ptr={texturePtr}");
                if (texturePtr == nint.Zero) return;

                CopyTextureAndEmit(texturePtr);
            }
            finally
            {
                Marshal.Release(accessPtr);
            }
        }
        catch
        {
            Marshal.Release(inspectable);
            throw;
        }
    }

    private void CopyTextureAndEmit(nint texturePtr)
    {
        using var srcTexture = new Texture2D(texturePtr);
        var desc = srcTexture.Description;

        var stagingDesc = new Texture2DDescription
        {
            Width = desc.Width,
            Height = desc.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = desc.Format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CpuAccessFlags = CpuAccessFlags.Read,
            OptionFlags = ResourceOptionFlags.None
        };

        using var staging = new Texture2D(_d3dDevice!, stagingDesc);
        _d3dDevice!.ImmediateContext.CopyResource(srcTexture, staging);

        var dataBox = _d3dDevice.ImmediateContext.MapSubresource(
            staging, 0, MapMode.Read, MapFlags.None);
        try
        {
            int width = (int)desc.Width;
            int height = (int)desc.Height;
            var bgra = new byte[width * height * 4];

            for (int y = 0; y < height; y++)
            {
                Marshal.Copy(
                    dataBox.DataPointer + y * dataBox.RowPitch,
                    bgra, y * width * 4, width * 4);
            }

            OnFrameCaptured?.Invoke(bgra, width, height);
        }
        finally
        {
            _d3dDevice.ImmediateContext.UnmapSubresource(staging, 0);
        }
    }

    private static nint GetInterfaceFromVtable(nint accessPtr, ref Guid iid)
    {
        var vtable = Marshal.ReadIntPtr(accessPtr);
        var fnPtr = Marshal.ReadIntPtr(vtable, 3 * nint.Size);
        var fn = Marshal.GetDelegateForFunctionPointer<GetInterfaceDelegate>(fnPtr);
        fn(accessPtr, ref iid, out var result);
        return result;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetInterfaceDelegate(nint thisPtr, ref Guid iid, out nint ppv);

    public void Dispose()
    {
        StopCapture();
    }

    private static IDirect3DDevice CreateDirect3DDeviceFromSharpDX(Device d3dDevice)
    {
        using var dxgiDevice = d3dDevice.QueryInterface<SharpDX.DXGI.Device>();
        CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out var graphicsDevice);
        var iid = new Guid("A37624AB-8D5F-4650-9D3E-9EAE3D9BC670"); // IDirect3DDevice
        return MarshalInterface<IDirect3DDevice>.FromAbi(graphicsDevice);
    }

    [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice",
        SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true,
        CallingConvention = CallingConvention.StdCall)]
    private static extern uint CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);
}