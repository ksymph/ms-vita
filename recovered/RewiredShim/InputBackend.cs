// Input backend for the Rewired shim: evaluates the map's element bindings against
// UnityEngine.Input.
//
// Measured on hardware (2026-11-14, two runs): the pad is joystick 0 ('PS Vita'), its left stick
// reports on **Joy1Axis1 (X) and Joy1Axis2 (Y)**, right stick on Axis4/Axis5, and Cross is
// joystick button 0 (logged as "joystick button 0 down"). The D-pad buttons are 8..11 and also
// appear as a hat on Axis6/Axis7; the shim binds the buttons (the hat is not an element the
// options screen can show). Diagnostics log every joystick button 0..19 and every axis crossing
// 0.5 so a re-measure is a two-minute step. The table is in docs/input-mapping.md.
//
// Nothing here is hard-coded per action any more: Sample() walks the keyboard map
// (Maps.cs), which the options screen edits. A binding is either a pad button or a stick axis
// with a direction sign, so "L Stick Left" and "D-Pad Left" are ordinary, visible, editable maps.

using System;
using System.Collections.Generic;
using UnityEngine;

// mcs warns about fields kept for the optional diagnostic build.
#pragma warning disable 0169, 0219, 0414

namespace Rewired
{
    internal static class ShimInput
    {
        // Measured on hardware 2026-11-14 (device press-order run).
        //   Cross 0   Circle 1   Square 2   Triangle 3
        //   L 4       R 5        Select 6   Start 7
        //   D-pad: Up 8, Right 9, Down 10, Left 11   (also a hat on Axis6/Axis7)
        //   Left stick:  X = Axis1 (right +), Y = Axis2 (down +)
        //   Right stick: X = Axis4 (right +), Y = Axis5 (down +)
        //   Front touch (run 84): moves Input.mousePosition, but the PSP2 backend does NOT drive
        //   Input.GetMouseButton or the "MouseAxis1/2" movement axes from it. The game reads the
        //   Rewired mouse surface, so touch could move the cursor but never hover or click.
        //   SamplePointer() therefore synthesizes MouseLeftButton from Input.touchCount and
        //   MouseHorizontal/Vertical from the Input.mousePosition delta. The game's position math
        //   (Utils.CalculateRelativeMousePos) still reads Input.mousePosition directly.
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

        // PC parity only: the Vita has no keyboard, but the two actions the PC build also accepts
        // from the keyboard keep working if a debug keyboard is ever attached.
        private static readonly Dictionary<string, KeyCode[]> KeyboardFallback =
            new Dictionary<string, KeyCode[]>(StringComparer.Ordinal)
            {
                { "Confirm", new[] { KeyCode.Return, KeyCode.KeypadEnter, KeyCode.Space } },
                { "Cancel", new[] { KeyCode.Escape, KeyCode.Backspace } },
                // The Text Input row is hidden in the pad map, but the PC build still toggles
                // direct keyboard entry for the name screen; Tab is the conventional hint key.
                { "ToggleDirectKeyboardInput", new[] { KeyCode.Tab } },
            };

        // Axes that belong to a stick. Axis6/Axis7 are the D-pad hat and Axis3 is the trigger
        // pair on some pads; none of them should be assignable as a direction.
        internal static readonly int[] StickAxes = { 1, 2, 4, 5 };

        private static readonly Dictionary<string, bool> AxisUsable = new Dictionary<string, bool>(StringComparer.Ordinal);
        private static Dictionary<string, float> Current = new Dictionary<string, float>(StringComparer.Ordinal);
        private static Dictionary<string, float> Previous = new Dictionary<string, float>(StringComparer.Ordinal);

        private static int _lastFrame = -1;
        private static bool _initialised;
        // Pointer bridge state (front touch -> Rewired mouse surface), updated once per frame.
        private static Vector3 _lastPointer;
        private static bool _havePointer;
        private static float _pointerDx;
        private static float _pointerDy;
        private static int _lastTouchCount = -1;
        private static bool _lastPointerDown;
        private static float _nextPointerLog;
        private static readonly bool[] ButtonWasDown = new bool[20];
        private static float _nextAxisLog;
        // The project's InputManager defines Joy1Axis1..29; the D-pad is nowhere in buttons
        // 0..19 (measured), so watch every axis instead of just the stick pair.
        private static readonly float[] AxisWasLogged = new float[29];
        private static readonly Dictionary<string, float> DirectionLast = new Dictionary<string, float>(StringComparer.Ordinal);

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

            // Front touch is standard UnityEngine.Input on PSP2 (PSVitaInput only adds the rear
            // pad). Ask Unity to mirror touch onto the mouse as well, then verify what the backend
            // actually reports; the synthesis below is independent of this setting.
            try { Input.simulateMouseWithTouches = true; } catch (Exception) { }
            try
            {
                Log("pointer: touchSupported=" + Input.touchSupported
                    + " mousePresent=" + Input.mousePresent
                    + " simulateMouseWithTouches=" + Input.simulateMouseWithTouches);
            }
            catch (Exception e) { Log("pointer probe failed: " + e.GetType().Name); }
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

        /// <summary>Raw axis value; used by the rebind sampler and by axis elements.</summary>
        internal static float AxisRaw(string name)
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

        internal static bool PadButtonDown(int index)
        {
            return SafeKey(B(index));
        }

        /// <summary>Index 0..19 for a Joystick1Button key, or -1.</summary>
        internal static int PadButtonIndex(KeyCode key)
        {
            int index = key - KeyCode.Joystick1Button0;
            return index >= 0 && index < 20 ? index : -1;
        }

        /// <summary>Readable name for a bound button ("Cross", "D-Pad Up", ...).</summary>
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
                case 8: return "D-Pad Up";
                case 9: return "D-Pad Right";
                case 10: return "D-Pad Down";
                case 11: return "D-Pad Left";
                default: return "Pad " + button;
            }
        }

        /// <summary>Label for an axis element pushed in the given raw direction.</summary>
        internal static string AxisLabel(int axisIndex, int rawSign)
        {
            string stick = axisIndex >= 4 ? "R Stick " : "L Stick ";
            string direction;
            switch (axisIndex)
            {
                case 1:
                case 4:
                    direction = rawSign > 0 ? "Right" : "Left";
                    break;
                case 2:
                case 5:
                    direction = rawSign > 0 ? "Down" : "Up";
                    break;
                default:
                    direction = "Axis" + axisIndex;
                    break;
            }
            return stick + direction;
        }

        /// <summary>Readable name for a bound key; empty for KeyCode.None.</summary>
        internal static string KeyLabel(KeyCode key)
        {
            int button = PadButtonIndex(key);
            if (button >= 0) return PadName(button);
            return key == KeyCode.None ? string.Empty : key.ToString();
        }

        /// <summary>
        /// Descriptive element name for the glyph lookup; only buttons that ButtonView's
        /// PlayStation dictionary knows have one. Axis elements fall back to ButtonNeutral, which
        /// matches the PC build (the options list shows the element name).
        /// </summary>
        internal static string TemplateNameForMap(ActionElementMap slot)
        {
            if (slot == null || slot.elementType != ControllerElementType.Button) return null;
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

        internal static KeyCode B(int index)
        {
            // KeyCode.Joystick1Button0..19 are contiguous.
            return KeyCode.Joystick1Button0 + index;
        }

        // --- sampling ---------------------------------------------------------

        private static float Sample(string action)
        {
            if (action == "Horizontal" || action == "Vertical") return DirectionValue(action);
            // Prefer the synthesized pointer delta; fall back to the platform mouse axis if the
            // backend does report it (a real mouse or simulateMouseWithTouches doing the work).
            if (action == "MouseHorizontal")
            {
                float dx = _pointerDx;
                return dx != 0f ? dx : MouseAxis("MouseAxis1");
            }
            if (action == "MouseVertical")
            {
                float dy = _pointerDy;
                return dy != 0f ? dy : MouseAxis("MouseAxis2");
            }
            if (action == "MouseLeftButton")
                return (TouchHeld(0) || SafeMouseButton(0)) ? 1f : 0f;

            if (Array.IndexOf(ActionNames, action) < 0)
            {
                // Unknown action names are silently false in Rewired; log once so a missing
                // mapping is visible in the first device log instead of a dead menu.
                LogOnce("unmapped action '" + action + "'");
                return 0f;
            }

            // The map is the binding table: the options screen edits these elements, so reading
            // them here is what makes a rebind affect gameplay immediately.
            if (MapButtonDown(action)) return 1f;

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

        private static bool MapButtonDown(string action)
        {
            IList<ActionElementMap> slots = ShimMaps.Keyboard.AllMaps;
            for (int i = 0; i < slots.Count; i++)
            {
                ActionElementMap slot = slots[i];
                if (slot.actionName != action) continue;
                float value;
                Evaluate(slot, out value);
                if (Math.Abs(value) >= 0.5f) return true;
            }
            return false;
        }

        /// <summary>Axis actions: the largest contribution of the bound stick/button elements.</summary>
        private static float DirectionValue(string action)
        {
            float value = 0f;
            string source = null;
            IList<ActionElementMap> slots = ShimMaps.Keyboard.AllMaps;
            for (int i = 0; i < slots.Count; i++)
            {
                ActionElementMap slot = slots[i];
                if (slot.actionName != action) continue;
                float candidate;
                string label = Evaluate(slot, out candidate);
                if (Math.Abs(candidate) > Math.Abs(value))
                {
                    value = candidate;
                    source = label;
                }
            }

            if (Math.Abs(value) < 0.2f) value = 0f;

            // Log the interpreted direction once per crossing: the raw axis values only say that
            // something moved, not whether the game will read it as up/down/left/right.
            float last;
            DirectionLast.TryGetValue(action, out last);
            if (Math.Abs(value) >= 0.5f && Math.Abs(last) < 0.5f)
            {
                Log(action + " = " + value.ToString("0.00") + " (" + (source ?? "?") + ")");
            }
            DirectionLast[action] = value;
            return value;
        }

        /// <summary>
        /// Reads one element. Returns a source label, and sets value to its contribution in the
        /// action's sign convention, clamped to the slot's axis range.
        /// </summary>
        private static string Evaluate(ActionElementMap slot, out float value)
        {
            value = 0f;

            if (slot.elementType == ControllerElementType.Axis && slot.axisIndex > 0)
            {
                float raw = AxisRaw("Joy1Axis" + slot.axisIndex);
                value = raw * slot.axisSign;
                if (slot.axisRange == AxisRange.Positive) value = value > 0f ? value : 0f;
                else if (slot.axisRange == AxisRange.Negative) value = value < 0f ? value : 0f;
                return slot.elementIdentifierName;
            }

            if (slot.keyCode != KeyCode.None && SafeKey(slot.keyCode))
            {
                value = slot.axisRange == AxisRange.Negative ? -1f : 1f;
                return slot.elementIdentifierName;
            }
            return null;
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
            SamplePointer();

            // Rotate the per-action cache: current becomes previous, next frame refills it.
            var recycled = Previous;
            Previous = Current;
            Current = recycled;
            Current.Clear();

#if MS_DEV_PROFILE
            DiagButtons();
            DiagAxes();
#endif
        }

#if MS_DEV_PROFILE
        private static void DiagButtons()
        {
            for (int i = 0; i < ButtonWasDown.Length; i++)
            {
                bool down = SafeKey(B(i));
                // BootLog flushes each Debug.Log to ux0 synchronously; logging every button
                // press cost ~10 fps when the player mashed the D-pad on run 69. The first
                // press of each button still lands in the log for input-mapping evidence.
                if (down && !ButtonWasDown[i]) LogOnce("joystick button " + i + " down");
                ButtonWasDown[i] = down;
            }
        }

        private static void DiagAxes()
        {
            if (Time.unscaledTime < _nextAxisLog) return;
            _nextAxisLog = Time.unscaledTime + 0.25f;
            for (int i = 0; i < AxisWasLogged.Length; i++)
            {
                float value = AxisRaw("Joy1Axis" + (i + 1));
                if (Math.Abs(value) <= 0.5f) continue;
                if (Math.Abs(AxisWasLogged[i]) > 0.5f) continue;
                AxisWasLogged[i] = value;
                Log("axis Joy1Axis" + (i + 1) + " = " + value.ToString("0.00"));
            }
            for (int i = 0; i < AxisWasLogged.Length; i++)
            {
                if (Math.Abs(AxisWasLogged[i]) > 0.5f && Math.Abs(AxisRaw("Joy1Axis" + (i + 1))) <= 0.5f)
                {
                    AxisWasLogged[i] = 0f;
                }
            }
        }
#endif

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

        private static bool CursorVisible()
        {
            try { return Cursor.visible; }
            catch (Exception) { return false; }
        }

        private static string TouchPositionText()
        {
            try
            {
                if (Input.touchCount > 0)
                {
                    Touch touch = Input.GetTouch(0);
                    return touch.position.x.ToString("0") + "," + touch.position.y.ToString("0")
                           + "/" + touch.phase;
                }
            }
            catch (Exception) { }
            return "-";
        }

        /// <summary>
        /// Track the front touch's position and button state once per frame. The backend updates
        /// Input.mousePosition from the touch panel but not the mouse button/axes, so this is the
        /// only reliable source for hover and tap.
        /// </summary>
        private static void SamplePointer()
        {
            Vector3 pos = Input.mousePosition;
            if (_havePointer)
            {
                _pointerDx = pos.x - _lastPointer.x;
                _pointerDy = pos.y - _lastPointer.y;
            }
            _lastPointer = pos;
            _havePointer = true;

            int count = SafeTouchCount();
#if MS_DEV_PROFILE
            bool down = TouchHeld(0);
#endif
            bool mouseDown = SafeMouseButton(0);

            // The PSP2 player's simulated-mouse passthrough appears to run only while a valid
            // cursor is visible (the all-transparent cursor in run 84 disabled it entirely). The
            // cursor texture is a single pixel, so keeping the flag on during a touch is invisible
            // and keeps the engine feeding Input.mousePosition. Pad input still clears the flag
            // afterwards, so the game's edge-scroll mode stays correct when the finger is away.
            if (count > 0 || mouseDown)
            {
                try { if (!Cursor.visible) Cursor.visible = true; }
                catch (Exception) { }
            }

#if MS_DEV_PROFILE
            bool changed = count != _lastTouchCount || down != _lastPointerDown;
            bool moved = Math.Abs(_pointerDx) + Math.Abs(_pointerDy) > 1f;
            float now = Time.realtimeSinceStartup;
            if (changed || (moved && now >= _nextPointerLog))
            {
                Log("pointer: touchCount=" + count + " down=" + (down ? 1 : 0)
                    + " pos=" + pos.x.ToString("0") + "," + pos.y.ToString("0")
                    + " delta=" + _pointerDx.ToString("0") + "," + _pointerDy.ToString("0")
                    + " touch=" + TouchPositionText()
                    + " mouseButton=" + (mouseDown ? 1 : 0)
                    + " axis=" + MouseAxis("MouseAxis1").ToString("0.00")
                    + "," + MouseAxis("MouseAxis2").ToString("0.00")
                    + " visible=" + (CursorVisible() ? 1 : 0));
                _lastTouchCount = count;
                _lastPointerDown = down;
                _nextPointerLog = now + 0.5f;
            }
#endif
        }

        private static int SafeTouchCount()
        {
            try { return Input.touchCount; }
            catch (Exception) { return 0; }
        }

        private static bool TouchHeld(int index)
        {
            try
            {
                if (Input.touchCount > index)
                {
                    Touch touch = Input.GetTouch(index);
                    return touch.phase != TouchPhase.Ended && touch.phase != TouchPhase.Canceled;
                }
            }
            catch (Exception) { }
            return false;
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
