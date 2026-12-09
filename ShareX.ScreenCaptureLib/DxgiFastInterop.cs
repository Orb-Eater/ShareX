#region License Information (GPL v3)

/*
    ShareX - A program that allows you to take screenshots and share any file type
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

#nullable enable

using ShareX.HelpersLib;
using SharpGen.Runtime;
using System;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace ShareX.ScreenCaptureLib;

/// <summary>
/// Fast zero-reflection COM <c>QueryInterface</c> and blittable <c>GetIconInfo</c> hooks wired into
/// <see cref="DxgiDesktopCapturer"/> via module initialization. Kept in a separate file so standalone
/// <c>MockDxgi.cs</c> harnesses compile <c>DxgiDesktopCapturer.cs</c> unmodified with null hooks.
/// </summary>
internal static class DxgiFastInterop
{
    private const int E_POINTER = unchecked((int)0x80004003);
    private const int E_NOINTERFACE = unchecked((int)0x80004002);

    // Verified against Windows SDK 10.0.26100.0 (dxgi1_2.h, dxgi1_6.h, d3d11.h) and Vortice type GUIDs.
    private static readonly Guid IID_IDXGIOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");
    private static readonly Guid IID_IDXGIOutput6 = new("068346e8-aaec-4b84-add7-137f513f77a1");
    private static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32IconInfo
    {
        public int fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("user32.dll", EntryPoint = "GetIconInfo")]
    private static extern int GetIconInfoRaw(IntPtr hIcon, out Win32IconInfo piconinfo);

    [DllImport("gdi32.dll", EntryPoint = "DeleteObject")]
    private static extern int DeleteObjectRaw(IntPtr hObject);

#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Initialize()
    {
        DxgiDesktopCapturer.FastQueryOutput1Hook = FastQueryOutput1;
        DxgiDesktopCapturer.FastQueryOutput6Hook = FastQueryOutput6;
        DxgiDesktopCapturer.FastQueryTexture2DHook = FastQueryTexture2D;
        DxgiDesktopCapturer.TryGetIconInfoExtentHook = TryGetIconInfoExtent;
    }

    private static IDXGIOutput1 FastQueryOutput1(IDXGIOutput output)
    {
        IntPtr ptr = QueryInterfaceChecked(output.NativePointer, in IID_IDXGIOutput1);
        // Marshal.QueryInterface already AddRef'd ptr; ComObject(IntPtr) adopts ownership without another AddRef.
        return new IDXGIOutput1(ptr);
    }

    private static IDXGIOutput6 FastQueryOutput6(IDXGIOutput output)
    {
        IntPtr ptr = QueryInterfaceChecked(output.NativePointer, in IID_IDXGIOutput6);
        // Marshal.QueryInterface already AddRef'd ptr; ComObject(IntPtr) adopts ownership without another AddRef.
        return new IDXGIOutput6(ptr);
    }

    private static ID3D11Texture2D FastQueryTexture2D(IDXGIResource resource)
    {
        IntPtr ptr = QueryInterfaceChecked(resource.NativePointer, in IID_ID3D11Texture2D);
        // Marshal.QueryInterface already AddRef'd ptr; ComObject(IntPtr) adopts ownership without another AddRef.
        return new ID3D11Texture2D(ptr);
    }

    private static IntPtr QueryInterfaceChecked(IntPtr nativePtr, in Guid iid)
    {
        if (nativePtr == IntPtr.Zero)
        {
            new Result(E_POINTER).CheckError();
        }

        int hr = Marshal.QueryInterface(nativePtr, in iid, out IntPtr ptr);
        new Result(hr).CheckError();
        if (ptr == IntPtr.Zero)
        {
            new Result(E_NOINTERFACE).CheckError();
        }

        return ptr;
    }

    private static bool TryGetIconInfoExtent(IntPtr cursorHandle, out int xHotspot, out int yHotspot, out int width, out int height)
    {
        xHotspot = 0;
        yHotspot = 0;
        width = 0;
        height = 0;

        if (GetIconInfoRaw(cursorHandle, out Win32IconInfo info) == 0)
        {
            return false;
        }

        try
        {
            IntPtr bitmap = info.hbmColor != IntPtr.Zero ? info.hbmColor : info.hbmMask;
            if (bitmap == IntPtr.Zero)
            {
                return false;
            }

            Size size = WindowsImageInterop.GetBitmapSize(bitmap);
            // A monochrome cursor stores its AND and XOR masks stacked in one bitmap of twice the height.
            int h = info.hbmColor != IntPtr.Zero ? size.Height : size.Height / 2;
            if (size.Width <= 0 || h <= 0)
            {
                return false;
            }

            xHotspot = info.xHotspot;
            yHotspot = info.yHotspot;
            width = size.Width;
            height = h;
            return true;
        }
        finally
        {
            if (info.hbmColor != IntPtr.Zero) DeleteObjectRaw(info.hbmColor);
            if (info.hbmMask != IntPtr.Zero) DeleteObjectRaw(info.hbmMask);
        }
    }
}
