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
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ShareX.HelpersLib
{
    public class Logger
    {
        public delegate void MessageAddedEventHandler(string message);

        public event MessageAddedEventHandler MessageAdded;

        public string MessageFormat { get; set; } = "{0:yyyy-MM-dd HH:mm:ss.fff} - {1}";
        public bool AsyncWrite { get; set; } = true;
        public bool DebugWrite { get; set; } = true;
        public bool StringWrite { get; set; } = true;
        public bool FileWrite { get; set; } = false;
        public string LogFilePath { get; private set; }

        private sealed class DeferredLogEntry
        {
            public readonly DateTime Timestamp;
            public readonly string Format;
            public readonly IFormatProvider FormatProvider;
            public readonly Func<string> Factory;
            public readonly bool AppendNewLine;

            public DeferredLogEntry(DateTime timestamp, string format, IFormatProvider formatProvider, Func<string> factory, bool appendNewLine)
            {
                Timestamp = timestamp;
                Format = format;
                FormatProvider = formatProvider;
                Factory = factory;
                AppendNewLine = appendNewLine;
            }
        }

        private readonly object loggerLock = new object();
        private ConcurrentQueue<object> messageQueue = new ConcurrentQueue<object>();
        private StringBuilder sbMessages = new StringBuilder();
        private int asyncDrainScheduled;

        public Logger()
        {
        }

        public Logger(string logFilePath)
        {
            if (!string.IsNullOrEmpty(logFilePath))
            {
                FileWrite = true;
                LogFilePath = logFilePath;
                FileHelpers.CreateDirectoryFromFilePath(LogFilePath);
            }
        }

        protected void OnMessageAdded(string message)
        {
            MessageAdded?.Invoke(message);
        }

        public void ProcessMessageQueue()
        {
            lock (loggerLock)
            {
                StringBuilder fileBatch = null;
                try
                {
                    while (messageQueue.TryDequeue(out object item))
                    {
                        string message;
                        if (item is string directMessage)
                        {
                            message = directMessage;
                        }
                        else if (item is DeferredLogEntry deferred)
                        {
                            string raw;
                            try
                            {
                                raw = deferred.Factory();
                            }
                            catch (Exception e)
                            {
                                Debug.WriteLine(e);
                                continue;
                            }

                            if (raw == null)
                            {
                                continue;
                            }

                            if (deferred.AppendNewLine)
                            {
                                raw += Environment.NewLine;
                            }

                            try
                            {
                                message = string.Format(deferred.FormatProvider, deferred.Format, deferred.Timestamp, raw);
                            }
                            catch (Exception e)
                            {
                                Debug.WriteLine(e);
                                continue;
                            }
                        }
                        else
                        {
                            continue;
                        }
                        if (DebugWrite)
                        {
                            Debug.Write(message);
                        }

                        if (StringWrite && sbMessages != null)
                        {
                            sbMessages.Append(message);
                        }

                        if (FileWrite && !string.IsNullOrEmpty(LogFilePath))
                        {
                            fileBatch ??= new StringBuilder(message.Length * 2);
                            fileBatch.Append(message);
                        }

                        try
                        {
                            OnMessageAdded(message);
                        }
                        catch (Exception e)
                        {
                            Debug.WriteLine(e);
                        }
                    }
                }
                finally
                {
                    if (fileBatch != null && fileBatch.Length > 0 && FileWrite && !string.IsNullOrEmpty(LogFilePath))
                    {
                        try
                        {
                            File.AppendAllText(LogFilePath, fileBatch.ToString(), Encoding.UTF8);
                        }
                        catch (Exception e)
                        {
                            Debug.WriteLine(e);
                        }
                    }
                }
            }
        }

        private void DrainMessageQueueWorker()
        {
            try
            {
                do
                {
                    ProcessMessageQueue();
                    Interlocked.Exchange(ref asyncDrainScheduled, 0);
                }
                while (!messageQueue.IsEmpty && Interlocked.CompareExchange(ref asyncDrainScheduled, 1, 0) == 0);
            }
            catch
            {
                Interlocked.Exchange(ref asyncDrainScheduled, 0);
                if (!messageQueue.IsEmpty && Interlocked.CompareExchange(ref asyncDrainScheduled, 1, 0) == 0)
                {
                    if (!ThreadPool.UnsafeQueueUserWorkItem(static state => ((Logger)state).DrainMessageQueueWorker(), this, preferLocal: false))
                    {
                        Interlocked.Exchange(ref asyncDrainScheduled, 0);
                    }
                }
            }
        }

        private void EnqueueItem(object item)
        {
            messageQueue.Enqueue(item);

            if (AsyncWrite)
            {
                if (Interlocked.CompareExchange(ref asyncDrainScheduled, 1, 0) == 0)
                {
                    if (!ThreadPool.UnsafeQueueUserWorkItem(static state => ((Logger)state).DrainMessageQueueWorker(), this, preferLocal: false))
                    {
                        Interlocked.Exchange(ref asyncDrainScheduled, 0);
                        ProcessMessageQueue();
                    }
                }
            }
            else
            {
                ProcessMessageQueue();
            }
        }

        public void Write(string message)
        {
            if (message != null)
            {
                message = string.Format(MessageFormat, DateTime.Now, message);
                EnqueueItem(message);
            }
        }

        public void WriteDeferred(Func<string> messageFactory)
        {
            if (messageFactory != null)
            {
                EnqueueItem(new DeferredLogEntry(DateTime.Now, MessageFormat, CultureInfo.CurrentCulture, messageFactory, appendNewLine: false));
            }
        }

        public void Write(string format, params object[] args)
        {
            Write(string.Format(format, args));
        }

        public void WriteLine(string message)
        {
            Write(message + Environment.NewLine);
        }

        public void WriteLineDeferred(Func<string> messageFactory)
        {
            if (messageFactory != null)
            {
                EnqueueItem(new DeferredLogEntry(DateTime.Now, MessageFormat, CultureInfo.CurrentCulture, messageFactory, appendNewLine: true));
            }
        }

        public void WriteLine(string format, params object[] args)
        {
            WriteLine(string.Format(format, args));
        }

        public void WriteException(string exception, string message = "Exception")
        {
            WriteLine($"{message}:{Environment.NewLine}{exception}");
        }

        public void WriteException(Exception exception, string message = "Exception")
        {
            WriteException(exception.ToString(), message);
        }

        public void Clear()
        {
            lock (loggerLock)
            {
                if (sbMessages != null)
                {
                    sbMessages.Clear();
                }
            }
        }

        public override string ToString()
        {
            lock (loggerLock)
            {
                if (sbMessages != null && sbMessages.Length > 0)
                {
                    return sbMessages.ToString();
                }

                return null;
            }
        }
    }
}