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
    // The fullscreen record: one answer for the whole process, not for one idle period: was a fullscreen window in front at
    // the last look, and if not, when did a look first find none after one was. Every look writes it
    // (IsForegroundFullscreenForTidy: the look-out below, the screen-link keeper and every path's own look), and the places
    // where memory work starts read it. So whether a game counts as seen no longer depends on which path happened to be
    // awake while it was in front, and a new idle period (a toast closing, a task or capture ending, a context loss) does
    // not forget it. Only ResetForTesting clears it.
    // Its own lock: never take Sync while holding it (the order is always Sync, then this one).
    private static readonly object FullscreenRecordSync = new();
    private static bool _fullscreenRecordInFront;
    private static long? _fullscreenRecordGoneAt;

    // The look-out: one look for a fullscreen window every FullscreenLookoutMilliseconds, from start-up to exit, in every
    // state (idle or busy, paged out or not, ShareX windows open or not, a mouse hook installed or not), so a game that
    // starts while nothing else looks is still seen. A fullscreen window in front for less than one period may go unseen
    // (the same resolution the settle check has). A timer that polls, not a foreground-change hook: a hook is blind to a
    // window that becomes fullscreen without a focus change (F11, a game switching to exclusive mode, a video) and needs a
    // thread with a message loop; polling uses the exact check every path already uses.
    internal const int DefaultFullscreenLookoutMilliseconds = 2_000;
    // 0 or less: no look-out (a kill switch, and a test knob; tests start it with StartFullscreenLookout).
    internal static int FullscreenLookoutMilliseconds { get; set; } = DefaultFullscreenLookoutMilliseconds;
    // Looks the look-out has taken (test seam).
    internal static int FullscreenLookoutLookCount => Volatile.Read(ref _fullscreenLookoutLookCount);
    private static int _fullscreenLookoutLookCount;
    private static int _fullscreenLookoutFailureLogged;
    private static Timer? _fullscreenLookout;

    // A look found a fullscreen window in front (inFront) or none. The first look that finds one while the record holds
    // nothing writes one line naming the program in front (its file name only).
    private static void NoteFullscreenLook(bool inFront)
    {
        bool episodeStarts = false;
        lock (FullscreenRecordSync)
        {
            if (inFront)
            {
                episodeStarts = FullscreenRecordHoldLeftLocked(Environment.TickCount64, out _) == 0;
                _fullscreenRecordInFront = true;
                _fullscreenRecordGoneAt = null;
            }
            else if (_fullscreenRecordInFront)
            {
                _fullscreenRecordInFront = false;
                _fullscreenRecordGoneAt = Environment.TickCount64;
            }
        }

        if (episodeStarts && Volatile.Read(ref _shutdown) == 0 && !ApplicationLifecycle.IsClosing)
        {
            DebugHelper.WriteLine(
                $"Fullscreen window in front ({ForegroundProcessNameForLog()}): idle memory work waits until none has been for " +
                $"{FullscreenSettleMilliseconds} ms.");
        }
    }

    // How much longer the record holds memory work back (0: no hold). A fullscreen window in front at the last look: the
    // whole settle (inFront). Otherwise what is left of the settle after the first look that found none. Reads only; never
    // looks.
    private static long FullscreenRecordHoldLeftMilliseconds(long now, out bool inFront)
    {
        lock (FullscreenRecordSync)
        {
            return FullscreenRecordHoldLeftLocked(now, out inFront);
        }
    }

    // Must be called while holding FullscreenRecordSync.
    private static long FullscreenRecordHoldLeftLocked(long now, out bool inFront)
    {
        inFront = _fullscreenRecordInFront;
        if (inFront)
        {
            return Math.Max(1, FullscreenSettleMilliseconds);
        }

        return _fullscreenRecordGoneAt is long goneAt ? Math.Max(0, FullscreenSettleMilliseconds - (now - goneAt)) : 0;
    }

    private static bool FullscreenRecordHolds(long now) => FullscreenRecordHoldLeftMilliseconds(now, out _) > 0;

    // When a look first found none in front after one was (null: one was in front at the last look, or none was seen).
    private static long? FullscreenRecordGoneAt
    {
        get
        {
            lock (FullscreenRecordSync)
            {
                return _fullscreenRecordGoneAt;
            }
        }
    }

    private static void ClearFullscreenRecord()
    {
        lock (FullscreenRecordSync)
        {
            _fullscreenRecordInFront = false;
            _fullscreenRecordGoneAt = null;
        }
    }

    // Starts the look-out (replacing a running one); the first look comes one full period after this.
    internal static void StartFullscreenLookout()
    {
        Timer? previous;
        lock (Sync)
        {
            previous = _fullscreenLookout;
            _fullscreenLookout = null;
            int periodMs = FullscreenLookoutMilliseconds;
            if (Volatile.Read(ref _shutdown) == 0 && periodMs > 0)
            {
                _fullscreenLookout = new Timer(static _ => LookOutForFullscreenWindow(), null, periodMs, periodMs);
            }
        }

        previous?.Dispose();
    }

    private static void StopFullscreenLookout()
    {
        Timer? previous;
        lock (Sync)
        {
            previous = _fullscreenLookout;
            _fullscreenLookout = null;
        }

        previous?.Dispose();
    }

    private static void LookOutForFullscreenWindow()
    {
        if (Volatile.Read(ref _shutdown) != 0 || ApplicationLifecycle.IsClosing)
        {
            return;
        }

        try
        {
            // The look writes the record (see IsForegroundFullscreenForTidy).
            IsForegroundFullscreenForTidy();
            Interlocked.Increment(ref _fullscreenLookoutLookCount);
        }
        catch (Exception e)
        {
            // A timer callback must never throw; one line the first time.
            if (Interlocked.Exchange(ref _fullscreenLookoutFailureLogged, 1) == 0)
            {
                DebugHelper.WriteException(e, "Fullscreen look-out failed.");
            }
        }
    }

    private static void ResetFullscreenLookoutForTesting()
    {
        StopFullscreenLookout();
        FullscreenLookoutMilliseconds = DefaultFullscreenLookoutMilliseconds;
        ClearFullscreenRecord();
        Volatile.Write(ref _fullscreenLookoutLookCount, 0);
        Volatile.Write(ref _fullscreenLookoutFailureLogged, 0);
    }
}
