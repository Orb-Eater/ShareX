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

using System;
using System.Threading;

namespace ShareX.HelpersLib;

/// <summary>
/// Counts ShareX's installed low-level mouse hooks (WH_MOUSE_LL). While one is installed, Windows holds every mouse
/// event on the PC until ShareX's hook answers, so work that pauses all of ShareX's threads (a blocking full GC)
/// waits until none is.
/// </summary>
public static class LowLevelMouseHooks
{
    private static int _installed;

    public static bool AnyInstalled => Volatile.Read(ref _installed) > 0;

    /// <summary>
    /// Raised after the last installed low-level mouse hook is removed (count drops from 1 to 0).
    /// Listeners may run on a dedicated Win32 hook thread and must return quickly without blocking.
    /// </summary>
    public static event Action? AllRemoved;

    /// <summary>Call right after SetWindowsHookEx succeeded.</summary>
    public static void NoteInstalled() => Interlocked.Increment(ref _installed);

    /// <summary>Call once for each hook noted as installed, when it is removed.</summary>
    public static void NoteRemoved()
    {
        if (Interlocked.Decrement(ref _installed) == 0)
        {
            Action? handler = AllRemoved;
            if (handler != null)
            {
                foreach (Action listener in Delegate.EnumerateInvocationList(handler))
                {
                    try
                    {
                        listener();
                    }
                    catch
                    {
                        // Hook teardown runs on a dedicated Win32 thread; never let a listener break it
                        // or prevent subsequent listeners from running.
                    }
                }
            }
        }
    }
}
