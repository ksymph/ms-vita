// Input backend for the Rewired shim: maps the game's Rewired action names onto UnityEngine.Input.
//
// Measured on hardware (2026-11-14, two runs): the pad is joystick 0 ('PS Vita'), its left stick
// reports on **Joy1Axis1 (X) and Joy1Axis2 (Y)**, and Cross is joystick button 0 (logged as
// "joystick button 0 down"). One run also saw Joy1Axis4/5 move while the console was handled —
// those readings did not repeat when the stick alone was moved, so they are not the stick.
// The D-pad buttons are 8..11 and also appear as a hat on Axis6/Axis7; the diagnostics still log
// every joystick button 0..19 and every axis crossing 0.5 so a re-measure is a two-minute step.
//
// Unity's raw joystick Y is positive *down*, so Vertical is negated to match the game's
// expectation that "up" is positive (InputController compares against +0.3 / -0.3). Every
// threshold crossing logs the interpreted direction and the raw axis value, so a wrong sign is
// visible in the log instead of leaving a dead menu.

using System;
using System.Collections.Generic;
using UnityEngine;

namespace Rewired
{
    internal static class ShimInput
    {
        // Measured on hardware; the diagnostics log keeps the mapping re-checkable.

        // Measured on hardware 2026-11-14 (device press-order run). Vita pad on joystick 0,
        // "PS Vita":
        //   Cross 0   Circle 1   Square 2   Triangle 3
        //   L 4       R 5        Select 6   Start 7
        //   D-pad: Up 8, Right 9, Down 10, Left 11   (also a hat on Axis6/Axis7)
        //   Left stick:  X = Axis1 (right +), Y = Axis2 (down +)
        //   Right stick: X = Axis4 (right +), Y = Axis5 (down +)
        //   Front/rear touch: no events through UnityEngine.Input in this build.
        // The full table, and how to re-measure it, is in docs/vita-input-mapping.md.
        // The pad bindings now live in the keyboard map (Maps.cs) so the options screen can edit
        // them. Two keyboard keys are kept as a PC-parity fallback for the only two actions the
        // PC build also accepts from the keyboard; the Vita has no keyboard, so they never fire.
        private static readonly Dictionary<string, KeyCode[]> KeyboardFallback =
            new Dictionary<string, KeyCode[]>(StringComparer.Ordinal)
            {
                { "Confirm", new[] { KeyCode.Return, KeyCode.KeypadEnter, KeyCode.Space } },
                { "Cancel", new[] { KeyCode.Escape, KeyCode.Backspace } },
            };

        // D-pad directions, so the discrete buttons and the hat axis can feed the same stick
        // actions the game reads as axes.
        private static readonly KeyCode DpadUp = B(8);
        private static readonly KeyCode DpadRight = B(9);
        private static readonly KeyCode DpadDown = B(10);
        private static readonly KeyCode DpadLeft = B(11);

        private static readonly string[] ActionNames =
        {
            "Confirm", "Cancel", "Jump", "Interact", "Menu",
            "RightMonster", "LeftMonster", "BuffInfo", "Map", "ToggleDirectKeyboardInput"
        };

        /// <summary>Number of actions in <see cref="ActionNames"/>; ids are 1..ActionCount.</summary>
        internal static int ActionCount
        {
            get { return ActionNames.Length; }
        }

        // Measured twice on hardware: the left stick reports on Joy1Axis1 (X) / Joy1Axis2 (Y).
        // An earlier run also showed Joy1Axis4/5 moving while the pad was handled — those are not
        // the stick (motion/touch-like), which is why the mapping is back on 1/2 here.
        private static readonly string[] HorizontalAxes = { "Joy1Axis1" };
        private static readonly string[] VerticalAxes = { "Joy1Axis2" };

        private static readonly Dictionary<string, bool> AxisUsable = new Dictionary<string, bool>(StringComparer.Ordinal);
        private static Dictionary<string, float> Current = new Dictionary<string, float>(StringComparer.Ordinal);
        private static Dictionary<string, float> Previous = new Dictionary<string, float>(StringComparer.Ordinal);

        private static int _lastFrame = -1;
        private static bool _initialised;
        private static readonly bool[] ButtonWasDown = new bool[20];
        private static float _nextAxisLog;
        // The project's InputManager defines Joy1Axis1..29; the D-pad is nowhere in buttons
        // 0..19 (measured), so watch every axis instead of just the stick pair.
        private static readonly float[] AxisWasLogged = new float[29];

        internal static void Init()
        {
            if (_initialised) return;
            _initialised = true;
            try
            {
                string[] names = Input.GetJoystickNames();
                Log("joysticks=" + (names == null ? 0 : names.Length));
                if (names != null)
                {
                    for (int i = 0; i < names.Length; i++) Log("  [" + i + "] '" + names[i] + "'");
                }
            }
            catch (Exception e) { Log("GetJoystickNames failed: " + e.GetType().Name); }
        }

        /// <summary>Value of an action in this frame: axis range for sticks, 1/0 for buttons.</summary>
        internal static float Value(string action)
        {
            Init();
            Tick();
            float value;
            if (!Current.TryGetValue(action, out value))
            {
                value = Sample(action);
                Current[action] = value;
            }
            return value;
        }

        /// <summary>Value of an action in the previous frame; used for axis-crossing edges.</summary>
        internal static float ValuePrev(string action)
        {
            Init();
            Tick();
            float value;
            if (Previous.TryGetValue(action, out value)) return value;
            if (Current.TryGetValue(action, out value)) return value;
            return Sample(action);
        }

        /// <summary>
        /// Descriptive element name for the game's glyph lookup. ButtonView maps this string
        /// through its PlayStation dictionary, so it must match the keys exactly. A null result
        /// means the bound element has no glyph (the caller falls back to ButtonNeutral).
        ///
        /// It is derived from the map slot, not from the action: after rebinding Confirm to
        /// Circle the glyph has to move with the binding.
        /// </summary>
        internal static string TemplateNameForMap(ActionElementMap slot)
        {
            if (slot == null) return null;
            int button = PadButtonIndex(slot.keyCode);
            return button < 0 ? null : TemplateNameForPadButton(button);
        }

        private static string TemplateNameForPadButton(int button)
        {
            switch (button)
            {
                case 0: return "Action Bottom Row 1";
                case 1: return "Action Bottom Row 2";
                case 2: return "Action Top Row 1";
                case 3: return "Action Top Row 2";
                case 4: return "Left Shoulder 1";
                case 5: return "Right Shoulder 1";
                case 6: return "Center 1";
                case 7: return "Center 2";
                default: return null;
            }
        }

        /// <summary>Readable name for a bound key ("Cross", "L1", ...); empty for KeyCode.None.</summary>
        internal static string KeyLabel(KeyCode key)
        {
            int button = PadButtonIndex(key);
            if (button >= 0) return PadName(button);
            return key == KeyCode.None ? string.Empty : key.ToString();
        }

        /// <summary>Index 0..19 for a Joystick1Button key, or -1.</summary>
        internal static int PadButtonIndex(KeyCode key)
        {
            int index = key - KeyCode.Joystick1Button0;
            return index >= 0 && index < 20 ? index : -1;
        }

        /// <summary>
        /// Vita button name used by the options input list. The glyph path uses the same
        /// PlayStation identity, so the text and the icon now agree.
        /// </summary>
        internal static string PadName(int button)
        {
            switch (button)
            {
                case 0: return "Cross";
                case 1: return "Circle";
                case 2: return "Square";
                case 3: return "Triangle";
                case 4: return "L1";
                case 5: return "R1";
                case 6: return "Select";
                case 7: return "Start";
                case 8: return "Up";
                case 9: return "Right";
                case 10: return "Down";
                case 11: return "Left";
                default: return "Pad " + button;
            }
        }

        internal static int ActionId(string action)
        {
            int index = Array.IndexOf(ActionNames, action);
            return index < 0 ? -1 : index + 1;
        }

        internal static string ActionName(int actionId)
        {
            int index = actionId - 1;
            return index >= 0 && index < ActionNames.Length ? ActionNames[index] : null;
        }

        internal static IList<string> KnownActions()
        {
            return new List<string>(ActionNames);
        }

        private static float Sample(string action)
        {
            if (action == "Vertical")
                return Stick(action, VerticalAxes, DpadUp, DpadDown, KeyCode.W, KeyCode.S, invertAxis: true);
            if (action == "Horizontal")
                return Stick(action, HorizontalAxes, DpadRight, DpadLeft, KeyCode.D, KeyCode.A, invertAxis: false);
            if (action == "MouseHorizontal") return MouseAxis("MouseAxis1");
            if (action == "MouseVertical") return MouseAxis("MouseAxis2");
            if (action == "MouseLeftButton") return SafeMouseButton(0) ? 1f : 0f;

            int index = Array.IndexOf(ActionNames, action);
            if (index < 0)
            {
                // Unknown action names are silently false in Rewired; log once so a missing
                // mapping is visible in the first device log instead of a dead menu.
                LogOnce("unmapped action '" + action + "'");
                return 0f;
            }

            // The map is the binding table: the options screen edits these slots, so reading it
            // here is what makes a rebind affect gameplay immediately.
            if (MapKeyDown(action)) return 1f;

            KeyCode[] fallback;
            if (KeyboardFallback.TryGetValue(action, out fallback))
            {
                for (int i = 0; i < fallback.Length; i++)
                {
                    if (SafeKey(fallback[i])) return 1f;
                }
            }
            return 0f;
        }

        /// <summary>True when any assigned slot for the action has its key held.</summary>
        internal static bool MapKeyDown(string action)
        {
            IList<ActionElementMap> slots = ShimMaps.Keyboard.AllMaps;
            for (int i = 0; i < slots.Count; i++)
            {
                ActionElementMap slot = slots[i];
                if (slot.actionName != action || slot.keyCode == KeyCode.None) continue;
                if (SafeKey(slot.keyCode)) return true;
            }
            return false;
        }

        private static float Stick(string action, string[] axisNames, KeyCode positive, KeyCode negative,
                                   KeyCode altPositive, KeyCode altNegative, bool invertAxis)
        {
            float value = 0f;
            string source = null;
            for (int i = 0; i < axisNames.Length; i++)
            {
                float axis = Axis(axisNames[i]);
                if (Math.Abs(axis) > Math.Abs(value))
                {
                    value = axis;
                    source = axisNames[i] + "=" + axis.ToString("0.00");
                }
            }
            if (invertAxis) value = -value;

            // The Vita also reports the D-pad as a hat (Axis6 horizontal, Axis7 vertical) *and* as
            // discrete buttons 8..11; either one should steer the menu.
            string hatAxis = action == "Horizontal" ? "Joy1Axis6" : "Joy1Axis7";
            float hat = Axis(hatAxis);
            if (Math.Abs(hat) > Math.Abs(value))
            {
                value = hat;
                source = hatAxis + "=" + hat.ToString("0.00");
            }

            if (SafeKey(positive) || SafeKey(altPositive))
            {
                value = 1f;
                source = "key";
            }
            else if (SafeKey(negative) || SafeKey(altNegative))
            {
                value = -1f;
                source = "key";
            }

            // A button assigned to one half of the axis wins over the stick; the options screen
            // lets Up/Down/Left/Right be rebound like any other input.
            IList<ActionElementMap> slots = ShimMaps.Keyboard.AllMaps;
            for (int i = 0; i < slots.Count; i++)
            {
                ActionElementMap slot = slots[i];
                if (slot.actionName != action || slot.keyCode == KeyCode.None) continue;
                if (!SafeKey(slot.keyCode)) continue;
                value = slot.axisRange == AxisRange.Negative ? -1f : 1f;
                source = "key";
            }

            if (Math.Abs(value) < 0.2f) value = 0f;

            // Log the interpreted direction once per crossing: the raw axis values only say that
            // something moved, not whether the game will read it as up/down/left/right.
            float last;
            StickLast.TryGetValue(action, out last);
            if (Math.Abs(value) >= 0.5f && Math.Abs(last) < 0.5f)
            {
                Log(action + " = " + value.ToString("0.00") + " (" + (source ?? "key") + ")");
            }
            StickLast[action] = value;
            return value;
        }

        private static readonly Dictionary<string, float> StickLast = new Dictionary<string, float>(StringComparer.Ordinal);

        private static float Axis(string name)
        {
            bool usable;
            if (!AxisUsable.TryGetValue(name, out usable))
            {
                try
                {
                    Input.GetAxisRaw(name);
                    usable = true;
                }
                catch (Exception)
                {
                    usable = false;
                    Log("axis '" + name + "' is not defined in this project");
                }
                AxisUsable[name] = usable;
            }

            if (!usable) return 0f;
            try { return Input.GetAxisRaw(name); }
            catch (Exception) { AxisUsable[name] = false; return 0f; }
        }

        private static float MouseAxis(string name)
        {
            try { return Input.GetAxisRaw(name); }
            catch (Exception) { return 0f; }
        }

        private static void Tick()
        {
            int frame = Time.frameCount;
            if (frame == _lastFrame) return;
            _lastFrame = frame;

            InputMapper.PumpEvents();

            // Rotate the per-action cache: current becomes previous, next frame refills it.
            var recycled = Previous;
            Previous = Current;
            Current = recycled;
            Current.Clear();

            DiagButtons();
            DiagAxes();
        }

        private static void DiagButtons()
        {
            for (int i = 0; i < ButtonWasDown.Length; i++)
            {
                bool down = SafeKey(B(i));
                if (down && !ButtonWasDown[i]) Log("joystick button " + i + " down");
                ButtonWasDown[i] = down;
            }
        }

        private static void DiagAxes()
        {
            if (Time.unscaledTime < _nextAxisLog) return;
            _nextAxisLog = Time.unscaledTime + 0.25f;
            for (int i = 0; i < AxisWasLogged.Length; i++)
            {
                float value = Axis("Joy1Axis" + (i + 1));
                if (Math.Abs(value) <= 0.5f) continue;
                if (Math.Abs(AxisWasLogged[i]) > 0.5f) continue;
                AxisWasLogged[i] = value;
                Log("axis Joy1Axis" + (i + 1) + " = " + value.ToString("0.00"));
            }
            for (int i = 0; i < AxisWasLogged.Length; i++)
            {
                if (Math.Abs(AxisWasLogged[i]) > 0.5f && Math.Abs(Axis("Joy1Axis" + (i + 1))) <= 0.5f)
                {
                    AxisWasLogged[i] = 0f;
                }
            }
        }

        private static bool SafeKey(KeyCode key)
        {
            try { return Input.GetKey(key); }
            catch (Exception) { return false; }
        }

        private static bool SafeMouseButton(int button)
        {
            try { return Input.GetMouseButton(button); }
            catch (Exception) { return false; }
        }

        internal static bool PadButtonDown(int index)
        {
            return SafeKey(B(index));
        }

        internal static KeyCode B(int index)
        {
            // KeyCode.Joystick1Button0..19 are contiguous.
            return KeyCode.Joystick1Button0 + index;
        }

        private static readonly HashSet<string> Logged = new HashSet<string>(StringComparer.Ordinal);

        private static void LogOnce(string message)
        {
            if (Logged.Add(message)) Log(message);
        }

        internal static void Log(string message)
        {
            try { Debug.Log("[ReInput] " + message); }
            catch (Exception) { }
        }
    }
}
