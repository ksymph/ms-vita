// Monster Sanctuary Vita — Rewired compatibility shim.
//
// The game ships Rewired 1.0.0.0 (Rewired_Core.dll). Its obfuscated metadata is the one thing
// that keeps both PS Vita scripting backends from finishing: IL2CPP cannot build vtables for
// the controller-template/contract types, and Mono's xcompiler crashes inside
// mono_class_inflate_generic_type. Rather than keep patching Rewired's metadata, this assembly
// replaces Rewired_Core with a small, clean implementation of exactly the API surface the game
// calls, backed by UnityEngine.Input.
//
// The surface is not guessed: `msrewriter deps` and `msrewriter resolve --members` derive it
// from the game assembly, and the `code` stage fails if any Rewired reference stops resolving.
//
// This file: the public enums. Values must match Rewired's serialized/int values because they
// cross the assembly boundary in game code and scene data.

namespace Rewired
{
    public enum AxisRange
    {
        Full,
        Positive,
        Negative
    }

    public enum ControllerType
    {
        Keyboard = 0,
        Mouse = 1,
        Joystick = 2,
        Custom = 20
    }

    public enum ControllerElementType
    {
        Axis = 0,
        Button = 1,
        CompoundElement = 100
    }

    public enum Pole
    {
        Positive,
        Negative
    }

    [System.Flags]
    public enum ModifierKeyFlags
    {
        None = 0,
        LeftControl = 1,
        RightControl = 2,
        LeftAlt = 4,
        RightAlt = 8,
        LeftShift = 0x10,
        RightShift = 0x20,
        LeftCommand = 0x40,
        RightCommand = 0x80
    }
}
