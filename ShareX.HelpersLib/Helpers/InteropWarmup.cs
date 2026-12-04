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
using System.Reflection;
using System.Runtime.InteropServices;

namespace ShareX.HelpersLib;

/// <summary>
/// Builds the marshalling stubs of P/Invoke methods ahead of their first call.
/// <para>
/// A [DllImport] with a bool return, a string or SetLastError gets its stub compiled by the JIT the first time it is
/// called; ReadyToRun does not precompile those. On the region capture path that meant about ten full-optimization
/// JIT compilations (focus, the Escape hook, the cursor) on the UI thread while the first capture opened.
/// <see cref="Marshal.Prelink(MethodInfo)"/> does the same work at start-up, off the UI thread, without calling
/// the native function.
/// </para>
/// </summary>
public static class InteropWarmup
{
    private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    /// <summary>Prelinks every overload named in <paramref name="names"/> declared on <paramref name="type"/>. Never throws.</summary>
    public static int Prelink(Type? type, params string[] names)
    {
        if (type == null || !OperatingSystem.IsWindows())
        {
            return 0;
        }

        int count = 0;
        try
        {
            foreach (MethodInfo method in type.GetMethods(AnyStatic))
            {
                if ((method.Attributes & MethodAttributes.PinvokeImpl) == 0 || Array.IndexOf(names, method.Name) < 0)
                {
                    continue;
                }

                try
                {
                    Marshal.Prelink(method);
                    count++;
                }
                catch
                {
                    // A missing export only means that call would fail later as well; warming is best effort.
                }
            }
        }
        catch
        {
        }

        return count;
    }

    /// <summary>Prelinks every P/Invoke declared on <paramref name="type"/>. For small classes on a hot path only.</summary>
    public static int PrelinkAll(Type? type)
    {
        if (type == null || !OperatingSystem.IsWindows())
        {
            return 0;
        }

        int count = 0;
        try
        {
            foreach (MethodInfo method in type.GetMethods(AnyStatic))
            {
                if ((method.Attributes & MethodAttributes.PinvokeImpl) == 0)
                {
                    continue;
                }

                try
                {
                    Marshal.Prelink(method);
                    count++;
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        return count;
    }
}
