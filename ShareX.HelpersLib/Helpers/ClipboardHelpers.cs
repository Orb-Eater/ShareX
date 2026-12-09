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

using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ShareX.AvaloniaUI.Integration;
using Bitmap = SkiaSharp.SKBitmap;
using Image = SkiaSharp.SKBitmap;
using ImageFormat = SkiaSharp.SKEncodedImageFormat;

namespace ShareX.HelpersLib
{
    public static class ClipboardHelpers
    {
        public const string FORMAT_PNG = "PNG";
        public const string FORMAT_17 = "Format17";

        // Test-only hooks so automated tests can verify clipboard paths without touching the host OS clipboard.
        internal static Func<string[], bool> CopyFileOverrideForTests;
        internal static Func<string, bool> CopyImageOverrideForTests;

        public static bool Clear()
        {
            try { return AvaloniaClipboard.Clear(); }
            catch (Exception e) { DebugHelper.WriteException(e, "Clipboard clear failed."); return false; }
        }

        public static ClipboardData CaptureData() => AvaloniaClipboard.Capture();

        public static Bitmap ConvertClipboardDibToBitmap(byte[] data)
        {
            return ClipboardHelpersEx.ImageFromClipboardDib(data);
        }

        public static Bitmap ConvertClipboardDibV5ToBitmap(byte[] data)
        {
            return ClipboardHelpersEx.DIBV5ToBitmap(data);
        }

        public static bool CopyText(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            try { return AvaloniaClipboard.SetText(text); }
            catch (Exception e) { DebugHelper.WriteException(e, "Clipboard copy text failed."); return false; }
        }

        public static bool CopyImage(Image img, string fileName = null) => CopyImage(img, fileName, out _);

        public static bool CopyImage(Image img, string fileName, out ArraySegment<byte> png)
        {
            if (img == null) { png = default; return false; }
            if (CopyImageOverrideForTests != null)
            {
                png = default;
                return CopyImageOverrideForTests($"{img.Width}x{img.Height}");
            }
            string size = "unknown size";
            try
            {
                size = $"{img.Width}x{img.Height}";
                if (!OperatingSystem.IsWindows())
                {
                    png = DesktopServices.Run(() => CopyImageAsync(img, fileName));
                    return png.Count != 0;
                }

                // Never pump a nested DispatcherFrame while background threads read raw pixels from img:
                // UI-thread callers can be re-entered and dispose img mid-encode, and background worker threads
                // can encode directly without hopping onto or pumping the UI dispatcher.
                AvaloniaBootstrapper.EnsureInitialized();
                if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
                {
                    IntPtr window = WindowsClipboardOwner.EnsureOnCurrentUiThread();
                    if (window == IntPtr.Zero) { png = default; return false; }
                    WindowsClipboard.Intent intent;
                    try
                    {
                        intent = WindowsClipboard.Register(window);
                    }
                    catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == WindowsClipboard.ErrorInvalidWindowHandle)
                    {
                        WindowsClipboardOwner.InvalidateHandle(window);
                        if (WindowsClipboardOwner.IsExiting) { png = default; return false; }
                        window = WindowsClipboardOwner.EnsureOnCurrentUiThread();
                        if (window == IntPtr.Zero) { png = default; return false; }
                        intent = WindowsClipboard.Register(window);
                    }
                    using PreparedClipboardImage image = PrepareImageHandles(img, fileName);
                    bool copied = CommitOnUiThreadWithRetry(intent, image);
                    LogImageCopy(image, copied);
                    png = copied && image.ReusableForDefaultSave ? image.Png : default;
                    return copied;
                }
                else
                {
                    WindowsClipboard.Intent intent = WindowsClipboard.RegisterFast();
                    using PreparedClipboardImage image = PrepareImageHandles(img, fileName);
                    bool copied = CommitPreparedImage(intent, image);
                    png = copied && image.ReusableForDefaultSave ? image.Png : default;
                    return copied;
                }
            }
            catch (Exception e) { DebugHelper.WriteException(e, $"Clipboard copy image failed ({size})."); png = default; return false; }
        }

        internal static WindowsClipboard.Intent RegisterFastIntent() => WindowsClipboard.RegisterFast();

        internal static bool CommitPreparedImage(WindowsClipboard.Intent intent, PreparedClipboardImage image) =>
            CommitPreparedImageCore(intent, image, deferPrewarm: false);

        internal static bool CommitPreparedImageCore(WindowsClipboard.Intent intent, PreparedClipboardImage image, bool deferPrewarm)
        {
            if (image == null || !OperatingSystem.IsWindows()) return false;
            if (CopyImageOverrideForTests != null)
            {
                return CopyImageOverrideForTests(image.Size ?? "unknown size");
            }
            try
            {
                IntPtr window = WindowsClipboardOwner.GetOrCreateHandle();
                bool copied = false;
                if (window != IntPtr.Zero)
                {
                    copied = WindowsClipboard.CommitWithHandleCheck(window, intent, image, out bool invalidWindow, deferPrewarm);
                    if (!copied && invalidWindow)
                    {
                        WindowsClipboardOwner.InvalidateHandle(window);
                        if (!WindowsClipboardOwner.IsExiting)
                        {
                            IntPtr recreated = WindowsClipboardOwner.GetOrCreateHandle();
                            if (recreated != IntPtr.Zero)
                            {
                                copied = WindowsClipboard.CommitWithHandleCheck(recreated, intent, image, out _, deferPrewarm);
                            }
                        }
                    }
                }
                LogImageCopy(image, copied);
                return copied;
            }
            catch (Exception e)
            {
                DebugHelper.WriteException(e, $"Clipboard commit image failed ({image.Size ?? "unknown size"}).");
                return false;
            }
        }

        private static bool CommitOnUiThreadWithRetry(WindowsClipboard.Intent intent, PreparedClipboardImage image)
        {
            if (WindowsClipboardOwner.IsExiting) return false;
            IntPtr window = WindowsClipboardOwner.EnsureOnCurrentUiThread();
            if (window == IntPtr.Zero) return false;
            bool copied = WindowsClipboard.CommitWithHandleCheck(window, intent, image, out bool invalidWindow, deferPrewarm: false);
            if (!copied && invalidWindow)
            {
                WindowsClipboardOwner.InvalidateHandle(window);
                if (!WindowsClipboardOwner.IsExiting)
                {
                    IntPtr recreated = WindowsClipboardOwner.EnsureOnCurrentUiThread();
                    if (recreated != IntPtr.Zero)
                    {
                        copied = WindowsClipboard.CommitWithHandleCheck(recreated, intent, image, out _, deferPrewarm: false);
                    }
                }
            }
            return copied;
        }

        public static async Task<ArraySegment<byte>> CopyImageAsync(Image img, string fileName = null)
        {
            if (img == null) return default;
            string size = "unknown size";
            try
            {
                size = $"{img.Width}x{img.Height}";
                if (!OperatingSystem.IsWindows())
                {
                    using MemoryStream portable = new();
                    img.Save(portable, ImageFormat.Png);
                    byte[] bytes = portable.ToArray();
                    // The portable encoder has different settings. Return success only to the copy caller.
                    return AvaloniaClipboard.SetImage(bytes, CreateImageHtml(fileName)) ? bytes : default;
                }

                Avalonia.Threading.Dispatcher.UIThread.VerifyAccess();
                IntPtr window = WindowsClipboardOwner.EnsureOnCurrentUiThread();
                if (window == IntPtr.Zero) return default;
                WindowsClipboard.Intent intent = WindowsClipboard.RegisterFast();
                using PreparedClipboardImage image = await Task.Run(() => PrepareImageHandles(img, fileName));
                bool copied = await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    CommitOnUiThreadWithRetry(intent, image));
                LogImageCopy(image, copied);
                return copied ? image.Png : default;
            }
            catch (Exception e) { DebugHelper.WriteException(e, $"Clipboard copy image failed ({size})."); return default; }
        }

        /// <summary>
        /// Copies an image generated asynchronously off the UI thread (e.g., overlay Ctrl+C GPU readback) without
        /// blocking the UI thread for pixel readback or PNG/DIB encoding. Disposes the bitmap produced by <paramref name="createImage"/>.
        /// </summary>
        internal static async Task<bool> CopyDeferredImageAsync(Func<Image> createImage, string fileName = null, bool knownOpaque = false)
        {
            if (createImage == null) return false;
            try
            {
                if (!OperatingSystem.IsWindows())
                {
                    using Image img = await Task.Run(createImage);
                    if (img == null) return false;
                    return (await CopyImageAsync(img, fileName)).Count > 0;
                }

                Avalonia.Threading.Dispatcher.UIThread.VerifyAccess();
                IntPtr window = WindowsClipboardOwner.EnsureOnCurrentUiThread();
                if (window == IntPtr.Zero) return false;
                WindowsClipboard.Intent intent = WindowsClipboard.RegisterFast();
                using PreparedClipboardImage image = await Task.Run(() =>
                {
                    using Image img = createImage();
                    if (img == null) return null;
                    return PrepareImageHandlesWithSharedPng(img, default, fileName, knownOpaque);
                });
                if (image == null) return false;
                bool copied = await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    CommitOnUiThreadWithRetry(intent, image));
                LogImageCopy(image, copied);
                return copied;
            }
            catch (Exception e)
            {
                DebugHelper.WriteException(e, "Deferred clipboard copy image failed.");
                return false;
            }
        }

        internal sealed class PreparedClipboardImage : IDisposable
        {
            internal IntPtr PngHandle;
            internal int PngByteLength;
            internal IntPtr DibHandle;
            internal int DibByteLength;
            internal int CacheEpoch;
            internal IntPtr HtmlHandle;
            internal int HtmlByteLength;
            internal ArraySegment<byte> Png;
            internal bool ReusableForDefaultSave;
            // For the log line, set before Commit hands the handles to Windows: "5120x1440", "DIB 21600 KB + PNG 2391 KB + HTML".
            internal string Size;
            internal string Formats;

            internal PreparedClipboardImage()
            {
                CacheEpoch = WindowsClipboard.CurrentCacheEpoch;
            }

            internal PreparedClipboardImage(int cacheEpoch)
            {
                CacheEpoch = cacheEpoch;
            }

            public void Dispose()
            {
                if (HtmlHandle != IntPtr.Zero) { WindowsClipboard.FreeHGlobal(HtmlHandle); HtmlHandle = IntPtr.Zero; HtmlByteLength = 0; }
                if (PngHandle != IntPtr.Zero) { WindowsClipboard.FreeHGlobal(PngHandle); PngHandle = IntPtr.Zero; PngByteLength = 0; }
                if (DibHandle != IntPtr.Zero)
                {
                    WindowsClipboard.ReturnUnusedOrFreeDibHGlobal(DibHandle, DibByteLength, CacheEpoch);
                    DibHandle = IntPtr.Zero;
                    DibByteLength = 0;
                }
            }
        }

        // One line per image copy: the size and formats tell what another app could paste.
        private static void LogImageCopy(PreparedClipboardImage image, bool copied)
        {
            DebugHelper.WriteLine(copied
                ? $"Clipboard: image {image.Size} written as {image.Formats}."
                : $"Clipboard: image {image.Size} was not written ({image.Formats}): the clipboard changed while it was being prepared, or its window closed.");
        }

        private static readonly SkiaSharp.SKPngEncoderOptions FastClipboardPngOptions =
            new(SkiaSharp.SKPngEncoderFilterFlags.Sub, 1);

        internal static PreparedClipboardImage PrepareImageHandles(Image img, string fileName = null)
        {
            return PrepareImageHandlesWithSharedPng(img, default, fileName, knownOpaque: false);
        }

        internal static (PreparedClipboardImage Image, int DibBytes) PrepareDibAndHtmlHandlesOnly(
            Image img, string fileName, bool knownOpaque)
        {
            PreparedClipboardImage image = new();
            try
            {
                bool isOpaque = knownOpaque || img.AlphaType == SkiaSharp.SKAlphaType.Opaque || !SkiaImageHelpers.IsImageTransparent(img);
                // Cap DIB workers to 4 while FastPngWriter runs concurrently so PNG encoding retains >= 87% of CPU cores.
                image.DibHandle = CreateDibHGlobalCore(img, isOpaque, out int dibBytes, maxWorkersCap: 4);
                image.DibByteLength = dibBytes;
                image.CacheEpoch = WindowsClipboard.ResolveCapturedEpochForHandle(image.DibHandle);
                string html = CreateImageHtml(fileName);
                if (html != null) image.HtmlHandle = WindowsClipboard.AllocHGlobal(Encoding.UTF8.GetBytes(html + "\0"));
                image.Size = $"{img.Width}x{img.Height}";
                return (image, dibBytes);
            }
            catch
            {
                image.Dispose();
                throw;
            }
        }

        internal static PreparedClipboardImage CreateFromDirectDibAndPngHGlobalsWithEpoch(
            int width, int height, string fileName, ref IntPtr dibHandle, int dibBytes, ref IntPtr pngHandle, int pngBytes, int cacheEpoch)
        {
            PreparedClipboardImage image = new(cacheEpoch);
            image.DibHandle = dibHandle;
            image.DibByteLength = dibBytes;
            dibHandle = IntPtr.Zero;
            image.PngHandle = pngHandle;
            image.PngByteLength = pngBytes;
            pngHandle = IntPtr.Zero;
            image.ReusableForDefaultSave = true;
            try
            {
                image.Size = $"{width}x{height}";
                string html = CreateImageHtml(fileName);
                if (html != null)
                {
                    byte[] htmlUtf8 = Encoding.UTF8.GetBytes(html + "\0");
                    image.HtmlHandle = WindowsClipboard.AllocHGlobal(htmlUtf8);
                    image.HtmlByteLength = htmlUtf8.Length;
                }
                image.Formats = $"DIB {(dibBytes + 1023) / 1024} KB + PNG {(pngBytes + 1023) / 1024} KB" +
                    (image.HtmlHandle != IntPtr.Zero ? " + HTML" : "");
                return image;
            }
            catch
            {
                image.Dispose();
                throw;
            }
        }

        internal static PreparedClipboardImage CreateFromDirectDibAndPngHGlobals(
            int width, int height, string fileName, IntPtr dibHandle, int dibBytes, IntPtr pngHandle, int pngBytes)
        {
            int epoch = WindowsClipboard.ResolveCapturedEpochForHandle(dibHandle);
            return CreateFromDirectDibAndPngHGlobalsWithEpoch(width, height, fileName, ref dibHandle, dibBytes, ref pngHandle, pngBytes, epoch);
        }

        public static void PrewarmDibForSize(int width, int height)
        {
            if (OperatingSystem.IsWindows())
            {
                WindowsClipboard.PrewarmDibForSize(width, height);
            }
        }

        internal static void AttachDirectPngHGlobal(PreparedClipboardImage image, IntPtr pngHandle, int pngBytes, int dibBytes)
        {
            image.PngHandle = pngHandle;
            image.PngByteLength = pngBytes;
            image.ReusableForDefaultSave = true;
            image.Formats = $"DIB {(dibBytes + 1023) / 1024} KB + PNG {(pngBytes + 1023) / 1024} KB" +
                (image.HtmlHandle != IntPtr.Zero ? " + HTML" : "");
        }

        internal static PreparedClipboardImage PrepareImageHandlesWithSharedPng(
            Image img, ReadOnlyMemory<byte> sharedPng, string fileName = null, bool knownOpaque = false)
        {
            PreparedClipboardImage image = new();
            try
            {
                bool isOpaque = knownOpaque || img.AlphaType == SkiaSharp.SKAlphaType.Opaque || !SkiaImageHelpers.IsImageTransparent(img);
                if (!sharedPng.IsEmpty)
                {
                    if (System.Runtime.InteropServices.MemoryMarshal.TryGetArray(sharedPng, out ArraySegment<byte> seg))
                    {
                        image.Png = seg;
                    }
                    image.PngHandle = WindowsClipboard.AllocHGlobal(sharedPng.Span);
                    image.PngByteLength = sharedPng.Length;
                    image.ReusableForDefaultSave = true;
                }
                else
                {
                    using MemoryStream stream = new();
                    // Fast Sub level 1 + Automatic depth: RGB 3 bpp when opaque (faster & smaller for clipboard), RGBA when transparent.
                    SkiaImageHelpers.SavePNG(img, stream, isOpaque ? PNGBitDepth.Bit24 : PNGBitDepth.Automatic, long.MaxValue, FastClipboardPngOptions);
                    stream.TryGetBuffer(out image.Png);
                    image.PngHandle = WindowsClipboard.AllocHGlobal(image.Png.AsSpan());
                    image.PngByteLength = image.Png.Count;
                    image.ReusableForDefaultSave = false;
                }

                image.DibHandle = CreateDibHGlobalCore(img, isOpaque, out int dibBytes);
                image.DibByteLength = dibBytes;
                image.CacheEpoch = WindowsClipboard.ResolveCapturedEpochForHandle(image.DibHandle);
                string html = CreateImageHtml(fileName);
                if (html != null) image.HtmlHandle = WindowsClipboard.AllocHGlobal(Encoding.UTF8.GetBytes(html + "\0"));
                image.Size = $"{img.Width}x{img.Height}";
                // KB rounded up, so a small image never shows as 0 KB.
                image.Formats = $"DIB {(dibBytes + 1023) / 1024} KB + PNG {((!sharedPng.IsEmpty ? sharedPng.Length : image.Png.Count) + 1023) / 1024} KB" + (html != null ? " + HTML" : "");
                return image;
            }
            catch { image.Dispose(); throw; }
        }

        private static IntPtr CreateDibHGlobal(Image img, out int byteCount)
        {
            return CreateDibHGlobalCore(img, knownOpaque: false, out byteCount);
        }

        private static IntPtr CreateDibHGlobalCore(Image img, bool knownOpaque, out int byteCount, int maxWorkersCap = 8)
        {
            if (HelpersOptions.UseAlternativeClipboardCopyImage && !HelpersOptions.DefaultCopyImageFillBackground)
            {
                byte[] alt = ClipboardHelpersEx.ConvertToDib(img);
                byteCount = alt.Length;
                return WindowsClipboard.AllocHGlobal(alt);
            }

            // Fast path: write 24-bpp bottom-up DIB directly into GMEM_MOVEABLE without an intermediate LOH byte[].
            IntPtr hDib = SkiaImageHelpers.TryCreateOpaqueDibHGlobal(img, knownOpaque, out byteCount, maxWorkersCap);
            if (hDib != IntPtr.Zero) return hDib;

            using Bitmap opaque = SkiaImageHelpers.FillBackground(img, Color.White);
            hDib = SkiaImageHelpers.TryCreateOpaqueDibHGlobal(opaque, knownOpaque: true, out byteCount, maxWorkersCap);
            if (hDib != IntPtr.Zero) return hDib;

            using MemoryStream bmp = new();
            opaque.Save(bmp, ImageFormat.Bmp);
            byte[] fallback = bmp.ToArray()[14..];
            byteCount = fallback.Length;
            return WindowsClipboard.AllocHGlobal(fallback);
        }

        private static string CreateImageHtml(string fileName)
        {
            if (!HelpersOptions.UseAlternativeClipboardCopyImage || string.IsNullOrEmpty(fileName)) return null;
            string html = $"<img src=\"{fileName}\"/>";
            return OperatingSystem.IsWindows() ? GenerateHTMLFragment(html) : html;
        }

        public static bool CopyFile(string path)
        {
            if (!string.IsNullOrEmpty(path))
            {
                return CopyFile(new string[] { path });
            }

            return false;
        }

        public static bool CopyFile(string[] paths)
        {
            if (paths == null || paths.Length == 0) return false;
            if (CopyFileOverrideForTests != null)
            {
                return CopyFileOverrideForTests(paths);
            }
            try
            {
                if (!OperatingSystem.IsWindows())
                {
                    return AvaloniaClipboard.SetFiles(paths);
                }

                AvaloniaBootstrapper.EnsureInitialized();
                IntPtr window = WindowsClipboardOwner.GetOrCreateHandle();
                bool copied = false;
                int writtenCount = 0;
                string firstPath = null;
                if (window != IntPtr.Zero)
                {
                    copied = WindowsClipboard.SetFilesWithHandleCheck(window, paths, out writtenCount, out firstPath, out bool invalidWindow);
                    if (!copied && invalidWindow)
                    {
                        WindowsClipboardOwner.InvalidateHandle(window);
                        if (!WindowsClipboardOwner.IsExiting)
                        {
                            IntPtr recreated = WindowsClipboardOwner.GetOrCreateHandle();
                            if (recreated != IntPtr.Zero)
                            {
                                copied = WindowsClipboard.SetFilesWithHandleCheck(recreated, paths, out writtenCount, out firstPath, out _);
                            }
                        }
                    }
                }
                if (copied)
                {
                    DebugHelper.WriteLine($"Clipboard: {writtenCount} file(s) written as CF_HDROP ({(firstPath != null ? Path.GetFileName(firstPath) : "")}).");
                }
                return copied;
            }
            catch (Exception e) { DebugHelper.WriteException(e, "Clipboard copy file failed."); return false; }
        }

        public static bool CopyImageFromFile(string path)
        {
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                try
                {
                    using (Bitmap bmp = SkiaImageHelpers.LoadImage(path))
                    {
                        string fileName = Path.GetFileName(path);
                        return CopyImage(bmp, fileName);
                    }
                }
                catch (Exception e)
                {
                    DebugHelper.WriteException(e, "Clipboard copy image from file failed.");
                }
            }

            return false;
        }

        public static bool CopyTextFromFile(string path)
        {
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                try
                {
                    string text = File.ReadAllText(path, Encoding.UTF8);
                    return CopyText(text);
                }
                catch (Exception e)
                {
                    DebugHelper.WriteException(e, "Clipboard copy text from file failed.");
                }
            }

            return false;
        }

        public static Bitmap GetImage(bool checkContainsImage = false)
        {
            try
            {
                byte[] png = AvaloniaClipboard.GetImage();
                if (png != null) return SkiaImageHelpers.ByteArrayToBitmap(png);
                ClipboardData data = CaptureData();
                foreach (string format in new[] { FORMAT_PNG, "image/png", FORMAT_17, ClipboardDataFormats.Dib })
                {
                    if (data.GetData(format) is not byte[] bytes) continue;
                    Bitmap image = format is FORMAT_PNG or "image/png" ? SkiaImageHelpers.ByteArrayToBitmap(bytes) :
                        ClipboardHelpersEx.ImageFromClipboardDib(bytes);
                    if (image != null) return image;
                }
            }
            catch (Exception e) { DebugHelper.WriteException(e, "Clipboard get image failed."); }
            return null;
        }

        public static Bitmap GetImageAlternative2() => GetImage();

        public static string GetText(bool checkContainsText = false)
        {
            try { return AvaloniaClipboard.GetText(); }
            catch (Exception e) { DebugHelper.WriteException(e, "Clipboard get text failed."); return null; }
        }

        public static string[] GetFileDropList(bool checkContainsFileDropList = false)
        {
            try { return AvaloniaClipboard.GetFiles(); }
            catch (Exception e) { DebugHelper.WriteException(e, "Clipboard get files failed."); return null; }
        }

        public static Bitmap TryGetImage()
        {
            if (ContainsImage())
            {
                return GetImage();
            }
            else if (ContainsFileDropList())
            {
                string[] files = GetFileDropList();

                if (files != null)
                {
                    string imageFilePath = files.FirstOrDefault(x => FileHelpers.IsImageFile(x));

                    if (!string.IsNullOrEmpty(imageFilePath))
                    {
                        return SkiaImageHelpers.LoadImage(imageFilePath);
                    }
                }
            }

            return null;
        }

        private static string GenerateHTMLFragment(string html)
        {
            StringBuilder sb = new StringBuilder();

            string header = "Version:0.9\r\nStartHTML:<<<<<<<<<1\r\nEndHTML:<<<<<<<<<2\r\nStartFragment:<<<<<<<<<3\r\nEndFragment:<<<<<<<<<4\r\n";
            string startHTML = "<html>\r\n<body>\r\n";
            string startFragment = "<!--StartFragment-->";
            string endFragment = "<!--EndFragment-->";
            string endHTML = "\r\n</body>\r\n</html>";

            sb.Append(header);

            int startHTMLLength = header.Length;
            int startFragmentLength = startHTMLLength + startHTML.Length + startFragment.Length;
            int endFragmentLength = startFragmentLength + Encoding.UTF8.GetByteCount(html);
            int endHTMLLength = endFragmentLength + endFragment.Length + endHTML.Length;

            sb.Replace("<<<<<<<<<1", startHTMLLength.ToString("D10"));
            sb.Replace("<<<<<<<<<2", endHTMLLength.ToString("D10"));
            sb.Replace("<<<<<<<<<3", startFragmentLength.ToString("D10"));
            sb.Replace("<<<<<<<<<4", endFragmentLength.ToString("D10"));

            sb.Append(startHTML);
            sb.Append(startFragment);
            sb.Append(html);
            sb.Append(endFragment);
            sb.Append(endHTML);

            return sb.ToString();
        }

        public static bool ContainsImage() => Contains(ClipboardDataFormats.Bitmap);
        public static bool ContainsText() => Contains(ClipboardDataFormats.Text);
        public static bool ContainsFileDropList() => Contains(ClipboardDataFormats.FileDrop);

        private static bool Contains(string format)
        {
            try { return AvaloniaClipboard.Contains(format); }
            catch (Exception e) { DebugHelper.WriteException(e); return false; }
        }
    }
}
