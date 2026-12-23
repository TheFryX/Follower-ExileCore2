using System;
using System.Collections.Generic;
using System.Windows.Forms;
using GameOffsets2;

namespace Follower;

internal static class BannerBindings
{
    // Some Core builds report LMB, MMB, RMB as Skill2..4 instead of Skill1..3.
    // Establish the origin from the mouse bindings on this client before using any keys.
    internal static bool Read(IList<GameOffsets2.Shortcut> shortcuts, Span<Keys> slots)
    {
        slots.Clear();
        if (shortcuts == null) return false;
        Span<Keys> raw = stackalloc Keys[14];
        raw.Clear();
        int seen = 0;
        foreach (var binding in shortcuts)
        {
            int i = binding.Usage - ShortcutUsage.Skill1;
            if (binding.Usage > ShortcutUsage.Skill13 || (uint)i >= raw.Length ||
                binding.Modifier != ShortcutModifier.None) continue;
            if ((seen & (1 << i)) != 0) return false;
            seen |= 1 << i;
            raw[i] = (Keys)binding.MainKey;
        }
        int start = raw[0] == Keys.LButton ? 0 : 1;
        if (raw[start] != Keys.LButton || raw[start+1] != Keys.MButton ||
            raw[start+2] != Keys.RButton || slots.Length > raw.Length - start) return false;
        raw.Slice(start, slots.Length).CopyTo(slots);
        return true;
    }

    // The navigation scheduler owns both held keys. A banner must never release
    // them or press a stale binding that has just been remapped to movement.
    internal static bool CanPress(Keys banner, Keys heldMove, Keys heldSprint) =>
        banner != Keys.None && banner != heldMove && banner != heldSprint;

    internal static bool Safe(Keys key, int index, int enabled, ReadOnlySpan<Keys> keys,
        Keys move, Keys sprint, Keys toggle, Keys panic)
    {
        if (key <= Keys.XButton2 || key > Keys.OemClear ||
            key is Keys.Escape or Keys.Enter or Keys.Tab or Keys.ShiftKey or Keys.ControlKey or Keys.Menu
                or Keys.LShiftKey or Keys.RShiftKey or Keys.LControlKey or Keys.RControlKey or Keys.LMenu or Keys.RMenu
                or Keys.LWin or Keys.RWin or Keys.CapsLock or Keys.Pause ||
            key == move || key == sprint || key == toggle || key == panic) return false;
        for (int i = 0; i < keys.Length; i++)
            if (i != index && (enabled & (1 << i)) != 0 && keys[i] == key) return false;
        return true;
    }
}
