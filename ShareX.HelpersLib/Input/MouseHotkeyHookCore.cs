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

namespace ShareX.HelpersLib;

/// <summary>
/// Everything the mouse-button hotkey hook decides, without any Windows calls of its own, so tests can drive it
/// with made-up events. Owned by the hook thread: every member is called on that one thread.
/// </summary>
public sealed unsafe class MouseHotkeyHookCore
{
    public const int WM_XBUTTONDOWN = 0x020B, WM_XBUTTONUP = 0x020C;

    /// <summary>Offset of mouseData in MSLLHOOKSTRUCT (after the POINT).</summary>
    private const int MouseDataOffset = 8;

    /// <summary>A hidden press whose release never came is forgotten after this long, so the hook cannot stay on for good.</summary>
    public const int PendingReleaseTimeoutMs = 10_000;

    private readonly Func<Modifiers> readModifiers;
    private readonly Func<int> readModifierKeys;
    private readonly Func<bool> pressesIgnored;
    private readonly Action<MouseHotkeyBinding> fire;
    private readonly Action pressStateChanged;
    private readonly MouseHotkeyPressState press = new();
    private int pendingReleaseSince;

    public MouseHotkeyMatcher Matcher { get; private set; } = MouseHotkeyMatcher.Empty;
    public ModifierKeyTracker HeldKeys { get; } = new();

    /// <summary>Tick of the last event the hook or the raw keyboard saw (the dropped-hook check compares it with Windows' last input).</summary>
    public int LastEventTick { get; set; }

    /// <summary>Exceptions caught inside the hook callback (they are logged later, never from inside the callback).</summary>
    public int CallbackErrors { get; private set; }

    /// <param name="readModifiers">Modifiers held right now (GetAsyncKeyState); only read when a side button is pressed.</param>
    /// <param name="readModifierKeys">Physical modifier keys held right now, as <see cref="ModifierKeyTracker"/> bits.</param>
    /// <param name="fire">Runs a matched hotkey (posts it to the UI thread).</param>
    /// <param name="pressStateChanged">Called after a press or release was hidden, so the hook can be re-armed or removed.</param>
    /// <param name="pressesIgnored">True while a hotkey press would be ignored anyway (fullscreen app with the fullscreen rule on);
    /// the hook then does not arm for modifiers and leaves matching clicks alone. Null: never.</param>
    public MouseHotkeyHookCore(Func<Modifiers> readModifiers, Func<int> readModifierKeys, Action<MouseHotkeyBinding> fire, Action pressStateChanged,
        Func<bool> pressesIgnored = null)
    {
        this.readModifiers = readModifiers;
        this.readModifierKeys = readModifierKeys;
        this.pressesIgnored = pressesIgnored ?? (static () => false);
        this.fire = fire;
        this.pressStateChanged = pressStateChanged;
    }

    /// <summary>
    /// The hook is worth having: a hidden press still waits for its release, a binding has no modifier (always on), or a
    /// binding matches the keys held now and its press would not be ignored (fullscreen rule).
    /// </summary>
    public bool WantsHook => !Matcher.IsEmpty && (press.HasPendingRelease || Matcher.NeedsHookAlways
        || (Matcher.ShouldArm(HeldKeys.Held) && !pressesIgnored()));

    public bool HasPendingRelease => press.HasPendingRelease;

    public void SetMatcher(MouseHotkeyMatcher matcher)
    {
        Matcher = matcher ?? MouseHotkeyMatcher.Empty;
        if (Matcher.IsEmpty) press.Clear();
    }

    /// <summary>
    /// The low-level mouse hook callback body. Returns true when the event must be hidden.
    /// <paramref name="lParam"/> points at an MSLLHOOKSTRUCT; it is only read for side-button events.
    /// Anything that is not a side button costs a tick store and two compares.
    /// </summary>
    public bool OnHookEvent(int nCode, nint wParam, nint lParam)
    {
        LastEventTick = Environment.TickCount;
        if (nCode < 0 || (wParam != WM_XBUTTONDOWN && wParam != WM_XBUTTONUP)) return false;
        return OnSideButton(wParam == WM_XBUTTONDOWN, *(uint*)(lParam + MouseDataOffset) >> 16);
    }

    private bool OnSideButton(bool isDown, uint xButton)
    {
        try
        {
            bool hadPending = press.HasPendingRelease;
            MouseHookAction action = press.OnButton(Matcher, isDown, (int)xButton, readModifiers, pressesIgnored, out MouseHotkeyBinding match);
            if (press.HasPendingRelease && !hadPending) pendingReleaseSince = LastEventTick;
            if (action == MouseHookAction.SwallowAndFire) fire(match);
            if (action != MouseHookAction.Pass || hadPending != press.HasPendingRelease) pressStateChanged();
            return action != MouseHookAction.Pass;
        }
        catch
        {
            // Never let an exception leave a native callback; let the event through instead.
            CallbackErrors++;
            return false;
        }
    }

    /// <summary>One Raw Input keyboard event. Returns true if it changed which modifiers are held.</summary>
    public bool OnRawKeyboard(ushort vKey, ushort makeCode, ushort flags)
    {
        LastEventTick = Environment.TickCount;
        Modifiers before = HeldKeys.Held;
        return HeldKeys.OnRawKey(vKey, makeCode, flags, readModifierKeys) && HeldKeys.Held != before;
    }

    /// <summary>
    /// Periodic guard while the hook is on: re-reads the modifier keys (a missed key-up cannot keep it armed) and forgets
    /// a hidden press whose release never came. Returns true if anything changed.
    /// </summary>
    public bool OnGuardTick(int now)
    {
        bool changed = HeldKeys.Resync(readModifierKeys());
        if (press.HasPendingRelease && unchecked(now - pendingReleaseSince) > PendingReleaseTimeoutMs)
        {
            press.Clear();
            changed = true;
        }
        return changed;
    }

    public void ClearPressState() => press.Clear();
}
