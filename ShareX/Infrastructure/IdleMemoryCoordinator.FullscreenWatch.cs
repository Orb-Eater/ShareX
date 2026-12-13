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
using System;
using System.Threading;

namespace ShareX;

internal static partial class IdleMemoryCoordinator
{
    // The fullscreen watch: one answer, for the current idle period, to "was a fullscreen window seen in front, and when
    // was it first found gone". Every path that holds memory work back for a fullscreen window writes it: the deferred
    // release (which keeps its own state for its own decisions and writes here too), the release while ShareX windows stay
    // open, the auto-hide sweep, the release that comes back after the last window goes, and the quiet GPU maintenance for
    // image windows. The paths other than the deferred release wait on it, so none of them starts the 45 s settle after a
    // fullscreen window from scratch, or skips it because it was not the one looking while the game ran.
    // A new idle period (activity, a new release, shutdown) ends the watch, as it ends the deferred release's wait.
    // Written under Sync.
    private static bool _fullscreenWatchSeen;
    // The first look that found none in front since one was (null: one was in front at the last look, or a look was held
    // back by a mouse hook and the next one comes only after the retry delay).
    private static long? _fullscreenWatchGoneAt;
    // One line names the program in front, once per watch.
    private static bool _fullscreenWatchLogged;

    // Must be called while holding Sync.
    private static void EndFullscreenWatchLocked()
    {
        _fullscreenWatchSeen = false;
        _fullscreenWatchGoneAt = null;
        _fullscreenWatchLogged = false;
    }

    // A look found a fullscreen window in front. writeLine: the first time in this watch, one line names the program in
    // front (its file name only), since these waits have no limit. lineWrittenElsewhere: the deferred release, which writes
    // its own line.
    private static void NoteFullscreenWatchInFront(bool writeLine, bool lineWrittenElsewhere = false)
    {
        bool log;
        lock (Sync)
        {
            if (Volatile.Read(ref _shutdown) != 0 || ApplicationLifecycle.IsClosing) return;
            _fullscreenWatchSeen = true;
            _fullscreenWatchGoneAt = null;
            log = writeLine && !_fullscreenWatchLogged;
            _fullscreenWatchLogged |= log || lineWrittenElsewhere;
        }

        if (log)
        {
            DebugHelper.WriteLine(
                $"Idle memory release with a ShareX window open held back ({FullscreenWaitReason}; in front: {ForegroundProcessNameForLog()}); " +
                $"looking again every {Math.Max(0, TidyRetryDelayMilliseconds)} ms while one is in front, released once none has been for " +
                $"{FullscreenSettleMilliseconds} ms.");
        }
    }

    // A look found none in front and nothing else held it back: how much longer the settle after the window runs (0: none
    // was seen in this watch, or none has been in front for FullscreenSettleMilliseconds, which ends the watch).
    private static long FullscreenWatchSettleLeftMilliseconds()
    {
        lock (Sync)
        {
            if (!_fullscreenWatchSeen) return 0;
            long now = Environment.TickCount64;
            _fullscreenWatchGoneAt ??= now;
            long left = FullscreenSettleMilliseconds - (now - _fullscreenWatchGoneAt.Value);
            if (left > 0) return left;
            EndFullscreenWatchLocked();
            return 0;
        }
    }

    // A look held back by a mouse hook (the next one comes only after the retry delay): the settle starts over at the next
    // look that finds none, as the deferred release's does (the stretch with none in front must be seen unbroken).
    private static void RestartFullscreenWatch()
    {
        lock (Sync)
        {
            if (_fullscreenWatchSeen)
            {
                _fullscreenWatchGoneAt = null;
            }
        }
    }

    // One look for the paths that wait on the watch alone (they ask about a mouse hook themselves where it matters): true
    // while a fullscreen window is in front or the settle after one runs; settleLeftMs is how long it still runs (0 while
    // one is in front).
    private static bool IsHeldByFullscreenWatch(bool writeLine, out bool inFront, out long settleLeftMs)
    {
        if (IsForegroundFullscreenForTidy())
        {
            NoteFullscreenWatchInFront(writeLine);
            inFront = true;
            settleLeftMs = 0;
            return true;
        }

        inFront = false;
        settleLeftMs = FullscreenWatchSettleLeftMilliseconds();
        return settleLeftMs > 0;
    }

    private static bool IsHeldByFullscreenWatch() => IsHeldByFullscreenWatch(writeLine: false, out _, out _);

    // A ShareX window was activated: is a fullscreen wait running (the watch, or the deferred release's own wait)? Windows
    // activates the next window when a game closes, and a ShareX window left open can be it, so that activation must not
    // end the wait. A ShareX window in front means none is: the settle runs from now at the latest.
    private static bool IsFullscreenWaitRunningOnActivation()
    {
        lock (Sync)
        {
            bool deferredReleaseWaits = Volatile.Read(ref _tidyDeferred) && _fullscreenSeenInDeferral;
            if (_fullscreenWatchSeen)
            {
                long now = Environment.TickCount64;
                _fullscreenWatchGoneAt ??= now;
                if (now - _fullscreenWatchGoneAt.Value < FullscreenSettleMilliseconds)
                {
                    return true;
                }

                EndFullscreenWatchLocked();
            }

            return deferredReleaseWaits;
        }
    }
}
