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

using System.Collections.Generic;

namespace ShareX.HelpersLib;

/// <summary>A registered hotkey that is a mouse side button, with the modifiers that must be held.</summary>
public readonly record struct MouseHotkeyBinding(ushort Id, InputKey Button, Modifiers Modifiers);

/// <summary>What the mouse hook does with one event.</summary>
public enum MouseHookAction
{
    /// <summary>Hand the event on unchanged.</summary>
    Pass,
    /// <summary>Hide the event (the release of a press that started a hotkey).</summary>
    Swallow,
    /// <summary>Hide the event and run the hotkey.</summary>
    SwallowAndFire
}

/// <summary>Immutable set of mouse-button hotkeys. Built on the UI thread, read on the hook thread.</summary>
public sealed class MouseHotkeyMatcher
{
    public static readonly MouseHotkeyMatcher Empty = new([]);

    private readonly MouseHotkeyBinding[] bindings;

    /// <summary>A binding without modifiers exists, so the hook has to stay installed.</summary>
    public bool NeedsHookAlways { get; }

    public bool IsEmpty => bindings.Length == 0;

    public int Count => bindings.Length;

    public MouseHotkeyMatcher(IEnumerable<MouseHotkeyBinding> source)
    {
        List<MouseHotkeyBinding> list = [];
        foreach (MouseHotkeyBinding binding in source)
        {
            if (!IsMouseButton(binding.Button)) continue;
            list.Add(binding);
            if (binding.Modifiers == Modifiers.None) NeedsHookAlways = true;
        }
        bindings = list.ToArray();
    }

    /// <summary>Only the two side buttons can be hotkeys; left, right and middle stay ordinary clicks.</summary>
    public static bool IsMouseButton(InputKey keyCode) => keyCode is InputKey.XButton1 or InputKey.XButton2;

    /// <summary>The hook is worth having while these modifiers are held.</summary>
    public bool ShouldArm(Modifiers held)
    {
        if (NeedsHookAlways) return true;
        foreach (MouseHotkeyBinding binding in bindings)
        {
            if (binding.Modifiers == held) return true;
        }
        return false;
    }

    /// <summary>Finds the binding for a side button (1 = back, 2 = forward) with exactly these modifiers held.</summary>
    public bool TryMatch(int xButton, Modifiers held, out MouseHotkeyBinding match)
    {
        InputKey button = xButton == 1 ? InputKey.XButton1 : xButton == 2 ? InputKey.XButton2 : InputKey.None;
        foreach (MouseHotkeyBinding binding in bindings)
        {
            if (binding.Button == button && binding.Modifiers == held)
            {
                match = binding;
                return true;
            }
        }
        match = default;
        return false;
    }
}

/// <summary>
/// The per-press state of the mouse hook. One instance lives on the hook thread and is only touched there.
/// A press that starts a hotkey is hidden, and so is its release, so the app under the pointer does not also
/// go back or forward (Windows turns a side-button release into a back/forward command).
/// </summary>
public sealed class MouseHotkeyPressState
{
    private int pendingReleaseMask;

    /// <summary>A hidden press whose release has not been seen yet; the hook must stay installed until it is.</summary>
    public bool HasPendingRelease => pendingReleaseMask != 0;

    /// <summary>
    /// Decides one side-button event. <paramref name="readModifiers"/> is only called for a press, and
    /// <paramref name="pressesIgnored"/> only for a press that matches (true: the hotkey would be ignored, so the click is left alone).
    /// </summary>
    public MouseHookAction OnButton(MouseHotkeyMatcher matcher, bool isDown, int xButton, System.Func<Modifiers> readModifiers,
        System.Func<bool> pressesIgnored, out MouseHotkeyBinding match)
    {
        match = default;
        if (xButton is not (1 or 2)) return MouseHookAction.Pass;
        int bit = 1 << xButton;
        if (isDown)
        {
            if (matcher.TryMatch(xButton, readModifiers(), out match) && !pressesIgnored())
            {
                pendingReleaseMask |= bit;
                return MouseHookAction.SwallowAndFire;
            }
            // A new press that is not a hotkey: any release we were still waiting for was lost, so stop waiting.
            match = default;
            pendingReleaseMask &= ~bit;
            return MouseHookAction.Pass;
        }
        if ((pendingReleaseMask & bit) != 0)
        {
            pendingReleaseMask &= ~bit;
            return MouseHookAction.Swallow;
        }
        return MouseHookAction.Pass;
    }

    /// <summary>Forget waiting releases (the hook is being removed for good).</summary>
    public void Clear() => pendingReleaseMask = 0;
}

/// <summary>
/// Which modifier keys are held, kept up to date from Raw Input keyboard events (passive: nothing is delayed or hidden).
/// Left and right keys are tracked apart, so releasing one Ctrl while the other is held keeps Ctrl held.
/// </summary>
public sealed class ModifierKeyTracker
{
    public const int LShift = 1 << 0, RShift = 1 << 1, LCtrl = 1 << 2, RCtrl = 1 << 3, LAlt = 1 << 4, RAlt = 1 << 5, LWin = 1 << 6, RWin = 1 << 7;

    private const ushort VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LWIN = 0x5B, VK_RWIN = 0x5C;
    private const ushort VK_LSHIFT = 0xA0, VK_RSHIFT = 0xA1, VK_LCONTROL = 0xA2, VK_RCONTROL = 0xA3, VK_LMENU = 0xA4, VK_RMENU = 0xA5;
    private const ushort RI_KEY_BREAK = 1, RI_KEY_E0 = 2;
    private const ushort ScanRightShift = 0x36;

    /// <summary>Bit set of the physical modifier keys held (LShift..RWin).</summary>
    public int Keys { get; private set; }

    public Modifiers Held => ToModifiers(Keys);

    public static Modifiers ToModifiers(int keys)
    {
        Modifiers result = Modifiers.None;
        if ((keys & (LShift | RShift)) != 0) result |= Modifiers.Shift;
        if ((keys & (LCtrl | RCtrl)) != 0) result |= Modifiers.Control;
        if ((keys & (LAlt | RAlt)) != 0) result |= Modifiers.Alt;
        if ((keys & (LWin | RWin)) != 0) result |= Modifiers.Win;
        return result;
    }

    /// <summary>The bit for a raw keyboard event, or 0 when the key is not a modifier.</summary>
    public static int KeyBit(ushort vKey, ushort makeCode, ushort flags)
    {
        bool e0 = (flags & RI_KEY_E0) != 0;
        return vKey switch
        {
            // E0 + Shift is the "fake shift" Windows adds around navigation keys while Num Lock is on: not a real key.
            VK_SHIFT => e0 ? 0 : makeCode == ScanRightShift ? RShift : LShift,
            VK_CONTROL => e0 ? RCtrl : LCtrl,
            VK_MENU => e0 ? RAlt : LAlt,
            VK_LSHIFT => LShift,
            VK_RSHIFT => RShift,
            VK_LCONTROL => LCtrl,
            VK_RCONTROL => RCtrl,
            VK_LMENU => LAlt,
            VK_RMENU => RAlt,
            VK_LWIN => LWin,
            VK_RWIN => RWin,
            _ => 0
        };
    }

    /// <summary>
    /// Applies one raw keyboard event. Returns true if it was a modifier key.
    /// <paramref name="actualKeys"/> (optional) is the key state Windows reports right now; on a modifier press it
    /// replaces the other keys' tracked state, so a release that was missed (lock screen, UAC prompt) is corrected
    /// by the next modifier press.
    /// </summary>
    public bool OnRawKey(ushort vKey, ushort makeCode, ushort flags, System.Func<int> actualKeys = null)
    {
        int bit = KeyBit(vKey, makeCode, flags);
        if (bit == 0) return false;
        bool up = (flags & RI_KEY_BREAK) != 0;
        if (up)
        {
            Keys &= ~bit;
        }
        else
        {
            int others = actualKeys != null ? actualKeys() & ~bit : Keys & ~bit;
            Keys = others | bit;
        }
        return true;
    }

    /// <summary>Replaces the tracked state with what Windows reports (the stuck-key guard).</summary>
    public bool Resync(int actualKeys)
    {
        if (Keys == actualKeys) return false;
        Keys = actualKeys;
        return true;
    }
}
