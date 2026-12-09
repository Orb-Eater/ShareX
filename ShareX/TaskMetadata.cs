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

using ShareX.HelpersLib;
using System;
using System.Threading;
using Bitmap = SkiaSharp.SKBitmap;

namespace ShareX
{
    public class TaskMetadata : IDisposable
    {
        private const int WindowInfoMaxLength = 255;

        public Bitmap Image { get; set; }

        private string windowTitle;

        public string WindowTitle
        {
            get
            {
                return windowTitle;
            }
            set
            {
                windowTitle = value.Truncate(WindowInfoMaxLength);
            }
        }

        private string processName;

        public string ProcessName
        {
            get
            {
                return processName;
            }
            set
            {
                processName = value.Truncate(WindowInfoMaxLength);
            }
        }

        internal bool ImageIsKnownOpaque { get; set; }
        internal bool ForceTiffAndCopyFile { get; set; }
        internal Func<bool> IsCurrentTiffCapture { get; set; }
        internal long ExecuteStartTimestamp { get; set; }
        internal long ExecuteEndTimestamp { get; set; }
        internal long S21LogEndTimestamp { get; set; }
        internal long TaskCreatedTimestamp { get; set; }
        internal long BeforeTaskAddedTimestamp { get; set; }
        internal long AfterTaskAddedTimestamp { get; set; }
        internal long StartEntryTimestamp { get; set; }
        internal long WorkerQueuedTimestamp { get; set; }
        internal long WorkerEntryTimestamp { get; set; }
        internal long BeforeNotifyTimestamp { get; set; }
        internal double PngEncodeAndDibMs { get; set; }
        internal double DiskFlushCloseMs { get; set; }
        internal double ClipboardBufferMs { get; set; }
        internal double ClipboardCommitMs { get; set; }
        internal int DirectWriteBandCount { get; set; }
        internal FastPngWriter.DirectWriteStageProfile LastDirectWriteProfile { get; set; }

        private int imageWidth;
        private int imageHeight;
        internal int ImageWidth => Image != null ? Image.Width : imageWidth;
        internal int ImageHeight => Image != null ? Image.Height : imageHeight;
        internal bool HasDirectRingPng => Volatile.Read(ref directRingPng) != null;
        internal bool HasImagePayload => Image != null || HasDirectRingPng;
        internal string PreResolvedFileName { get; set; }
        internal string PreResolvedFilePath { get; set; }
        internal bool HasPreResolvedFilePath { get; set; }

        internal void SetImageDimensions(int width, int height)
        {
            imageWidth = width;
            imageHeight = height;
        }

        private FastPngWriter.ProgressiveSession progressivePng;
        private FastPngWriter.DirectRingSession directRingPng;

        internal void SetDirectRingPng(FastPngWriter.DirectRingSession session)
        {
            FastPngWriter.DirectRingSession prev = Interlocked.Exchange(ref directRingPng, session);
            if (!ReferenceEquals(prev, session))
            {
                prev?.Dispose();
            }
        }

        internal FastPngWriter.DirectRingSession TakeDirectRingPng()
        {
            return Interlocked.Exchange(ref directRingPng, null);
        }

        internal void DisposeDirectRingPng()
        {
            Interlocked.Exchange(ref directRingPng, null)?.Dispose();
        }

        internal void SetProgressivePng(FastPngWriter.ProgressiveSession session)
        {
            FastPngWriter.ProgressiveSession prev = Interlocked.Exchange(ref progressivePng, session);
            if (!ReferenceEquals(prev, session))
            {
                prev?.Dispose();
            }
        }

        internal FastPngWriter.ProgressiveSession TakeProgressivePng()
        {
            return Interlocked.Exchange(ref progressivePng, null);
        }

        internal void DisposeProgressivePng()
        {
            Interlocked.Exchange(ref progressivePng, null)?.Dispose();
        }

        private Action<string, bool> fileSavedCallback;

        internal Action<string, bool> FileSavedCallback
        {
            set => fileSavedCallback = value;
        }

        internal void NotifyFileSaved(string filePath, bool copiedToClipboard)
        {
            Interlocked.Exchange(ref fileSavedCallback, null)?.Invoke(filePath, copiedToClipboard);
        }

        public TaskMetadata()
        {
        }

        public TaskMetadata(Bitmap image)
        {
            Image = image;
        }

        public void UpdateInfo(WindowInfo windowInfo)
        {
            if (windowInfo != null)
            {
                WindowTitle = windowInfo.Text;
                ProcessName = windowInfo.ProcessName;
            }
        }

        public void Dispose()
        {
            DisposeDirectRingPng();
            DisposeProgressivePng();
            Image?.Dispose();
        }
    }
}