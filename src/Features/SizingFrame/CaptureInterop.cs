using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace CropStage.Features.SizingFrame;

/// <summary>
/// Moves Direct3D objects between their Vortice (COM) and WinRT forms, and creates a
/// <see cref="GraphicsCaptureItem"/> for a monitor. Windows.Graphics.Capture speaks WinRT
/// (<see cref="IDirect3DDevice"/>, <see cref="IDirect3DSurface"/>) while the crop runs on raw D3D11.
/// </summary>
internal static class CaptureInterop
{
    private static readonly Guid IidDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Guid IidGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid IidGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IidD3D11Texture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    public static IDirect3DDevice CreateDirect3DDevice(ID3D11Device device)
    {
        using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
        Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out var inspectable));
        try { return MarshalInterface<IDirect3DDevice>.FromAbi(inspectable); }
        finally { Marshal.Release(inspectable); }
    }

    public static IDirect3DSurface CreateDirect3DSurface(ID3D11Texture2D texture)
    {
        using var dxgiSurface = texture.QueryInterface<IDXGISurface>();
        Marshal.ThrowExceptionForHR(CreateDirect3D11SurfaceFromDXGISurface(dxgiSurface.NativePointer, out var inspectable));
        try { return MarshalInterface<IDirect3DSurface>.FromAbi(inspectable); }
        finally { Marshal.Release(inspectable); }
    }

    /// <summary>Returns the D3D11 texture behind a WinRT surface. The caller owns the returned reference.</summary>
    public static unsafe ID3D11Texture2D GetTexture(IDirect3DSurface surface)
    {
        var surfacePtr = MarshalInterface<IDirect3DSurface>.FromManaged(surface);
        try
        {
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(surfacePtr, in IidDirect3DDxgiInterfaceAccess, out var access));
            try
            {
                // IDirect3DDxgiInterfaceAccess::GetInterface is the first method after IUnknown's three.
                var getInterface = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)(*(void***)access)[3];
                var iid = IidD3D11Texture2D;
                IntPtr texture;
                Marshal.ThrowExceptionForHR(getInterface(access, &iid, &texture));
                return new ID3D11Texture2D(texture);
            }
            finally { Marshal.Release(access); }
        }
        finally { MarshalInterface<IDirect3DSurface>.DisposeAbi(surfacePtr); }
    }

    public static unsafe GraphicsCaptureItem CreateItemForMonitor(IntPtr monitor)
    {
        var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(factory.ThisPtr, in IidGraphicsCaptureItemInterop, out var interop));
        try
        {
            // IGraphicsCaptureItemInterop: CreateForWindow is slot 3, CreateForMonitor slot 4.
            var createForMonitor = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)(*(void***)interop)[4];
            var iid = IidGraphicsCaptureItem;
            IntPtr item;
            Marshal.ThrowExceptionForHR(createForMonitor(interop, monitor, &iid, &item));
            try { return GraphicsCaptureItem.FromAbi(item); }
            finally { Marshal.Release(item); }
        }
        finally { Marshal.Release(interop); }
    }

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11SurfaceFromDXGISurface(IntPtr dxgiSurface, out IntPtr graphicsSurface);
}
