using Narrator.Core.Hotkey;

namespace Narrator.App.Hotkey;

[Flags]
internal enum TrackedModifierKeys : uint
{
    None = 0,
    LeftControl = 1 << 0,
    RightControl = 1 << 1,
    GenericControl = 1 << 2,
    LeftShift = 1 << 3,
    RightShift = 1 << 4,
    GenericShift = 1 << 5,
    LeftAlt = 1 << 6,
    RightAlt = 1 << 7,
    GenericAlt = 1 << 8,
    LeftWin = 1 << 9,
    RightWin = 1 << 10,
}

internal sealed class KeyboardHookChordMatcher
{
    private const HotkeyModifiers ActiveModifierMask =
        HotkeyModifiers.Alt | HotkeyModifiers.Control | HotkeyModifiers.Shift | HotkeyModifiers.Win;

    private const TrackedModifierKeys ControlKeys =
        TrackedModifierKeys.LeftControl | TrackedModifierKeys.RightControl | TrackedModifierKeys.GenericControl;

    private const TrackedModifierKeys ShiftKeys =
        TrackedModifierKeys.LeftShift | TrackedModifierKeys.RightShift | TrackedModifierKeys.GenericShift;

    private const TrackedModifierKeys AltKeys =
        TrackedModifierKeys.LeftAlt | TrackedModifierKeys.RightAlt | TrackedModifierKeys.GenericAlt;

    private const TrackedModifierKeys WinKeys =
        TrackedModifierKeys.LeftWin | TrackedModifierKeys.RightWin;

    private readonly HotkeyModifiers _requiredModifiers;
    private readonly uint _triggerVirtualKey;
    private volatile uint _trackedModifierKeys;
    private volatile bool _triggerHeld;

    public KeyboardHookChordMatcher(
        HotkeyChord chord,
        TrackedModifierKeys initialModifierKeys = TrackedModifierKeys.None,
        bool initiallyHeld = false)
    {
        _requiredModifiers = chord.Modifiers & ActiveModifierMask;
        _triggerVirtualKey = chord.VirtualKey;
        _trackedModifierKeys = (uint)initialModifierKeys;
        _triggerHeld = initiallyHeld;
    }

    internal uint TriggerVirtualKey => _triggerVirtualKey;

    internal bool IsTriggerHeld => _triggerHeld;

    internal TrackedModifierKeys CurrentTrackedModifierKeys => (TrackedModifierKeys)_trackedModifierKeys;

    internal void ResetModifierKeys(TrackedModifierKeys modifierKeys)
    {
        _trackedModifierKeys = (uint)modifierKeys;
    }

    public bool ShouldTrigger(int message, uint virtualKey)
    {
        bool isKeyDown = message is NativeMethods.WmKeyDown or NativeMethods.WmSysKeyDown;
        bool isKeyUp = message is NativeMethods.WmKeyUp or NativeMethods.WmSysKeyUp;

        if (!isKeyDown && !isKeyUp)
        {
            return false;
        }

        TrackedModifierKeys modifierBit = MapModifierKey(virtualKey);
        if (modifierBit != TrackedModifierKeys.None)
        {
            TrackedModifierKeys current = (TrackedModifierKeys)_trackedModifierKeys;
            if (isKeyDown)
            {
                current |= modifierBit;
            }
            else
            {
                current &= ~modifierBit;
            }

            _trackedModifierKeys = (uint)current;
            return false;
        }

        if (virtualKey != _triggerVirtualKey)
        {
            return false;
        }

        if (isKeyDown)
        {
            if (_triggerHeld)
            {
                // Ignore auto-repeat while the trigger key remains held (equivalent to MOD_NOREPEAT),
                // including repeats after modifiers are pressed or lifted during a non-matching press.
                return false;
            }

            _triggerHeld = true;
            return ToModifiers((TrackedModifierKeys)_trackedModifierKeys) == _requiredModifiers;
        }

        _triggerHeld = false;
        return false;
    }

    private static TrackedModifierKeys MapModifierKey(uint virtualKey)
    {
        return virtualKey switch
        {
            NativeMethods.VkLControl => TrackedModifierKeys.LeftControl,
            NativeMethods.VkRControl => TrackedModifierKeys.RightControl,
            NativeMethods.VkControl => TrackedModifierKeys.GenericControl,
            NativeMethods.VkLShift => TrackedModifierKeys.LeftShift,
            NativeMethods.VkRShift => TrackedModifierKeys.RightShift,
            NativeMethods.VkShift => TrackedModifierKeys.GenericShift,
            NativeMethods.VkLMenu => TrackedModifierKeys.LeftAlt,
            NativeMethods.VkRMenu => TrackedModifierKeys.RightAlt,
            NativeMethods.VkMenu => TrackedModifierKeys.GenericAlt,
            NativeMethods.VkLWin => TrackedModifierKeys.LeftWin,
            NativeMethods.VkRWin => TrackedModifierKeys.RightWin,
            _ => TrackedModifierKeys.None,
        };
    }

    private static HotkeyModifiers ToModifiers(TrackedModifierKeys keys)
    {
        HotkeyModifiers modifiers = HotkeyModifiers.None;

        if ((keys & ControlKeys) != 0)
        {
            modifiers |= HotkeyModifiers.Control;
        }

        if ((keys & ShiftKeys) != 0)
        {
            modifiers |= HotkeyModifiers.Shift;
        }

        if ((keys & AltKeys) != 0)
        {
            modifiers |= HotkeyModifiers.Alt;
        }

        if ((keys & WinKeys) != 0)
        {
            modifiers |= HotkeyModifiers.Win;
        }

        return modifiers;
    }
}
