// Controller maps, element maps and save data.
//
// The keyboard map **is** the shim's binding table, and it follows Rewired's model: it contains
// one element map per *assigned* binding and nothing else. Empty slots are the game's own doing —
// AddInputLine fills a line that has fewer than two maps with a "-" item and a mapID of -1 — so
// this file must not invent placeholders.
//
// Two details of the options grid drive the shape:
//
//   * AddInputLine puts slot i of a line in column (column*2 + i) and adds "-" fillers up to two
//     slots; OnOptionsSelected indexes mapIDs with (row*4 + column). A line may therefore have one
//     or two maps, and both cases stay aligned.
//   * Ids must be unique. They used to be the action id, which is -1 for Horizontal/Vertical, so
//     GetElementMap(-1) returned the first stick slot whatever was selected.
//
// An element is either a pad button (KeyCode.Joystick1ButtonN) or a stick axis
// (Joy1Axis1/2/4/5 with a direction sign), which is what lets the four direction rows show
// "L Stick Up" and "D-Pad Up" instead of one opaque "Stick".
//
// The map round-trips through ToXmlString/CreateFromXml: SaveGameManager.SaveInputMaps writes
// saves/Input1.xml at boot and when the options menu closes, LoadInputMaps restores it.

using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace Rewired
{
    /// <summary>The single keyboard map, shared by OptionsMenu, MapHelper and PlayerSaveData.</summary>
    internal static class ShimMaps
    {
        private const int FormatVersion = 2;

        private static ControllerMap _keyboard;

        internal static int XmlVersion
        {
            get { return FormatVersion; }
        }

        internal static ControllerMap Keyboard
        {
            get
            {
                if (_keyboard == null) _keyboard = ControllerMap.CreateDefaultKeyboardMap();
                return _keyboard;
            }
        }

        internal static void ResetToDefaults()
        {
            _keyboard = ControllerMap.CreateDefaultKeyboardMap();
        }

        internal static ControllerMap ApplyXml(string xml)
        {
            ControllerMap parsed = ControllerMap.ParseXml(ControllerType.Keyboard, xml);
            if (parsed != null) _keyboard = parsed;
            return parsed;
        }
    }

    public class ControllerMap
    {
        private readonly List<ActionElementMap> _elementMaps = new List<ActionElementMap>();
        private int _nextId = 1;

        internal ControllerMap(ControllerType controllerType, int categoryId, int layoutId)
        {
            this.controllerType = controllerType;
            this.categoryId = categoryId;
            this.layoutId = layoutId;
        }

        /// <summary>
        /// The default Vita map. Button actions have one binding; each direction has the left
        /// stick as its primary element and the matching D-pad button as the secondary, so both
        /// are visible and either can be rebound or unassigned.
        /// </summary>
        internal static ControllerMap CreateDefaultKeyboardMap()
        {
            ControllerMap map = new ControllerMap(ControllerType.Keyboard, 0, 0);
            map.AddButton("Confirm", AxisRange.Full, 0, "Cross");
            map.AddButton("Cancel", AxisRange.Full, 1, "Circle");
            map.AddButton("Jump", AxisRange.Full, 0, "Cross");
            map.AddButton("Interact", AxisRange.Full, 2, "Square");
            map.AddButton("Menu", AxisRange.Full, 7, "Start");
            map.AddButton("RightMonster", AxisRange.Full, 5, "R1");
            map.AddButton("LeftMonster", AxisRange.Full, 4, "L1");
            map.AddButton("BuffInfo", AxisRange.Full, 3, "Triangle");
            map.AddButton("Map", AxisRange.Full, 6, "Select");

            // Direction rows: stick element first, D-pad button second.
            map.AddAxis("Horizontal", AxisRange.Negative, 1, "L Stick Left");
            map.AddButton("Horizontal", AxisRange.Negative, 11, "D-Pad Left");
            map.AddAxis("Horizontal", AxisRange.Positive, 1, "L Stick Right");
            map.AddButton("Horizontal", AxisRange.Positive, 9, "D-Pad Right");
            map.AddAxis("Vertical", AxisRange.Positive, 2, "L Stick Up");
            map.AddButton("Vertical", AxisRange.Positive, 8, "D-Pad Up");
            map.AddAxis("Vertical", AxisRange.Negative, 2, "L Stick Down");
            map.AddButton("Vertical", AxisRange.Negative, 10, "D-Pad Down");

            // The Text Input row is hidden (MS-103), but OptionsMenu.Close checks every
            // EInputType and refuses to close when an action has no element map at all.
            map.AddSlot("ToggleDirectKeyboardInput", AxisRange.Full, KeyCode.None, 0, 0, string.Empty);
            return map;
        }

        private ActionElementMap AddSlot(string actionName, AxisRange range, KeyCode key, int axisIndex,
                                         int axisSign, string label)
        {
            ActionElementMap slot = new ActionElementMap(_nextId++, actionName, range, key, axisIndex, axisSign, label);
            _elementMaps.Add(slot);
            return slot;
        }

        internal ActionElementMap AddButton(string actionName, AxisRange range, int padButton, string label)
        {
            return AddSlot(actionName, range, ShimInput.B(padButton), 0, 0, label);
        }

        internal ActionElementMap AddAxis(string actionName, AxisRange range, int axisIndex, string label)
        {
            // Physical convention: Joy1Axis1/4 (X) are positive to the right, Joy1Axis2/5 (Y)
            // are positive downwards, so the action value is raw * sign. The range already
            // selects which half of the axis contributes.
            int sign = axisIndex == 2 || axisIndex == 5 ? -1 : 1;
            return AddAxis(actionName, range, axisIndex, sign, label);
        }

        internal ActionElementMap AddAxis(string actionName, AxisRange range, int axisIndex, int sign, string label)
        {
            return AddSlot(actionName, range, KeyCode.None, axisIndex, sign, label);
        }

        public ControllerType controllerType { get; protected set; }

        public int categoryId { get; protected set; }

        public int layoutId { get; protected set; }

        public bool enabled { get; set; }

        public IList<ActionElementMap> AllMaps
        {
            get { return _elementMaps; }
        }

        public int elementMapCount
        {
            get { return _elementMaps.Count; }
        }

        public static ControllerMap Create(ControllerType controllerType, int categoryId, int layoutId)
        {
            if (controllerType == ControllerType.Keyboard && categoryId == 0 && layoutId == 0)
            {
                return ShimMaps.Keyboard;
            }
            return new ControllerMap(controllerType, categoryId, layoutId);
        }

        /// <summary>
        /// Restores a saved map. Null for empty XML or a format this build does not understand
        /// (the caller then keeps/fills the defaults); unreadable entries fall back to the default
        /// map so a corrupt file cannot leave the player without input.
        /// </summary>
        public static ControllerMap CreateFromXml(ControllerType controllerType, string xml)
        {
            if (string.IsNullOrEmpty(xml)) return null;
            return ShimMaps.ApplyXml(xml);
        }

        internal static ControllerMap ParseXml(ControllerType controllerType, string xml)
        {
            if (string.IsNullOrEmpty(xml)) return null;
            if (xml.IndexOf("version=\"2\"", StringComparison.Ordinal) < 0) return null;

            ControllerMap map = new ControllerMap(controllerType, 0, 0);
            string[] lines = xml.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.IndexOf("<map ", StringComparison.Ordinal) < 0) continue;

                string action = Attribute(line, "action");
                if (string.IsNullOrEmpty(action)) continue;

                AxisRange range = ParseRange(Attribute(line, "range"));
                string label = Attribute(line, "name") ?? string.Empty;
                int axis = ParseInt(Attribute(line, "axis"));
                if (axis > 0)
                {
                    int sign = ParseInt(Attribute(line, "sign"));
                    map.AddSlot(action, range, KeyCode.None, axis, sign >= 0 ? 1 : -1, label);
                }
                else
                {
                    map.AddSlot(action, range, ParseKey(Attribute(line, "key")), 0, 0, label);
                }
            }

            return map._elementMaps.Count == 0 ? null : map;
        }

        private static string Attribute(string line, string name)
        {
            string prefix = name + "=\"";
            int start = line.IndexOf(prefix, StringComparison.Ordinal);
            if (start < 0) return null;
            start += prefix.Length;
            int end = line.IndexOf('"', start);
            return end < 0 ? null : line.Substring(start, end - start);
        }

        private static int ParseInt(string text)
        {
            int value;
            return int.TryParse(text, out value) ? value : 0;
        }

        private static AxisRange ParseRange(string text)
        {
            if (text == "Positive") return AxisRange.Positive;
            if (text == "Negative") return AxisRange.Negative;
            return AxisRange.Full;
        }

        /// <summary>
        /// Only the names ToXmlString writes are accepted. Enum.Parse would need reflection and
        /// the only keys the Vita can produce are the joystick buttons.
        /// </summary>
        internal static KeyCode ParseKey(string text)
        {
            if (string.IsNullOrEmpty(text) || text == "None") return KeyCode.None;
            const string prefix = "Joystick1Button";
            if (text.StartsWith(prefix, StringComparison.Ordinal))
            {
                int index = ParseInt(text.Substring(prefix.Length));
                if (index >= 0 && index < 20) return KeyCode.Joystick1Button0 + index;
            }
            return KeyCode.None;
        }

        public ActionElementMap GetElementMap(int elementMapId)
        {
            for (int i = 0; i < _elementMaps.Count; i++)
            {
                if (_elementMaps[i].id == elementMapId) return _elementMaps[i];
            }
            return null;
        }

        public ActionElementMap GetFirstElementMapWithAction(string actionName)
        {
            if (string.IsNullOrEmpty(actionName))
            {
                // OptionsMenu.Close walks every EInputType, including None (empty action name).
                return _elementMaps.Count > 0 ? _elementMaps[0] : null;
            }

            for (int i = 0; i < _elementMaps.Count; i++)
            {
                if (_elementMaps[i].actionName == actionName) return _elementMaps[i];
            }
            return null;
        }

        /// <summary>First map of a line, used when the game hands the mapper a null slot.</summary>
        internal ActionElementMap GetSlot(string actionName, AxisRange range)
        {
            for (int i = 0; i < _elementMaps.Count; i++)
            {
                ActionElementMap map = _elementMaps[i];
                if (map.actionName == actionName && map.axisRange == range) return map;
            }
            return null;
        }

        public IEnumerable<ActionElementMap> ElementMapsWithAction(string actionName)
        {
            for (int i = 0; i < _elementMaps.Count; i++)
            {
                if (_elementMaps[i].actionName == actionName) yield return _elementMaps[i];
            }
        }

        public bool ContainsAction(string actionName)
        {
            for (int i = 0; i < _elementMaps.Count; i++)
            {
                if (_elementMaps[i].actionName == actionName) return true;
            }
            return false;
        }

        public bool CreateElementMap(ElementAssignment assignment)
        {
            string actionName = ShimInput.ActionName(assignment.actionId);
            if (actionName == null) return false;

            ActionElementMap slot = AddSlot(actionName, assignment.axisRange, assignment.keyCode, 0, 0,
                                            ShimInput.KeyLabel(assignment.keyCode));
            slot.elementType = ControllerElementType.Button;
            slot.enabled = true;
            return true;
        }

        /// <summary>
        /// Removes a binding. The line then shows the game's "-" filler and can be assigned again.
        /// The game's own IsLastAssignedInput guard (counted per axis range) is what keeps the
        /// last binding of a line in place; it only counts real maps now that empty placeholder
        /// slots are gone.
        /// </summary>
        public bool DeleteElementMap(int elementMapId)
        {
            for (int i = 0; i < _elementMaps.Count; i++)
            {
                if (_elementMaps[i].id != elementMapId) continue;
                _elementMaps.RemoveAt(i);
                return true;
            }
            return false;
        }

        public bool DoesElementAssignmentConflict(ActionElementMap elementMap)
        {
            // The game configures Rewired's default conflict response as "Add" (OptionsMenu.Awake
            // sets defaultActionWhenConflictFound = 2) and two actions already share Cross by
            // default (Confirm and Jump), so duplicates are normal. Never raise
            // ConflictFoundEvent: its handler is built for keyboard modifier pairs.
            return false;
        }

        public string ToXmlString()
        {
            StringBuilder text = new StringBuilder();
            text.Append("<shim-input version=\"").Append(ShimMaps.XmlVersion).Append("\">\n");
            for (int i = 0; i < _elementMaps.Count; i++)
            {
                ActionElementMap map = _elementMaps[i];
                text.Append("<map action=\"").Append(map.actionName)
                    .Append("\" range=\"").Append(map.axisRange).Append('"');
                if (map.axisIndex > 0)
                {
                    text.Append(" type=\"Axis\" axis=\"").Append(map.axisIndex)
                        .Append("\" sign=\"").Append(map.axisSign).Append('"');
                }
                else
                {
                    text.Append(" type=\"Button\" key=\"").Append(map.keyCode).Append('"');
                }
                text.Append(" name=\"").Append(map.elementIdentifierName ?? string.Empty).Append("\"/>\n");
            }
            text.Append("</shim-input>\n");
            return text.ToString();
        }
    }

    public class ActionElementMap
    {
        public ActionElementMap()
        {
        }

        internal ActionElementMap(int id, string actionName, AxisRange range, KeyCode key, int axisIndex,
                                  int axisSign, string label)
        {
            this.id = id;
            this.actionName = actionName;
            actionId = ShimInput.ActionId(actionName);
            this.axisRange = range;
            this.axisIndex = axisIndex;
            this.axisSign = axisSign == 0 ? 1 : axisSign;
            keyCode = key;
            elementIdentifierName = label;
            elementType = axisIndex > 0 ? ControllerElementType.Axis : ControllerElementType.Button;
            axisContribution = range == AxisRange.Negative ? Pole.Negative : Pole.Positive;
            enabled = true;
        }

        public int id { get; internal set; }

        public int actionId { get; internal set; }

        /// <summary>Action name; needed for Horizontal/Vertical where ActionId is -1.</summary>
        internal string actionName;

        /// <summary>Joy1Axis&lt;N&gt; for an axis element, 0 for a button.</summary>
        internal int axisIndex;

        /// <summary>Raw axis value times this gives the action value (before the range clamp).</summary>
        internal int axisSign;

        public int elementIdentifierId { get; internal set; }

        public ControllerElementType elementType { get; internal set; }

        public AxisRange axisRange { get; internal set; }

        public bool invert { get; internal set; }

        public Pole axisContribution { get; internal set; }

        public ModifierKeyFlags modifierKeyFlags { get; internal set; }

        public KeyCode keyCode { get; internal set; }

        public string elementIdentifierName { get; internal set; }

        public bool enabled { get; set; }

        public bool ShowInField(AxisRange axisRange)
        {
            return this.axisRange == axisRange || this.axisRange == AxisRange.Full;
        }

        internal void AssignButton(KeyCode key, string label)
        {
            keyCode = key;
            axisIndex = 0;
            axisSign = 1;
            elementType = ControllerElementType.Button;
            elementIdentifierName = label;
        }

        internal void AssignAxis(int axis, int sign, string label)
        {
            keyCode = KeyCode.None;
            axisIndex = axis;
            axisSign = sign == 0 ? 1 : sign;
            elementType = ControllerElementType.Axis;
            elementIdentifierName = label;
        }
    }

    public struct ElementAssignment
    {
        public ElementAssignment(ControllerType controllerType, ControllerElementType elementType, int elementIdentifierId,
            AxisRange axisRange, KeyCode keyCode, ModifierKeyFlags modifierKeyFlags, int actionId, Pole axisContribution,
            bool invert)
        {
            this.controllerType = controllerType;
            this.elementType = elementType;
            this.elementIdentifierId = elementIdentifierId;
            this.axisRange = axisRange;
            this.keyCode = keyCode;
            this.modifierKeyFlags = modifierKeyFlags;
            this.actionId = actionId;
            this.axisContribution = axisContribution;
            this.invert = invert;
        }

        public ControllerType controllerType;
        public ControllerElementType elementType;
        public int elementIdentifierId;
        public AxisRange axisRange;
        public KeyCode keyCode;
        public ModifierKeyFlags modifierKeyFlags;
        public int actionId;
        public Pole axisContribution;
        public bool invert;
    }

    public struct ElementAssignmentConflictInfo
    {
        internal ElementAssignmentConflictInfo(ActionElementMap elementMap, int actionId)
        {
            _elementMap = elementMap;
            _actionId = actionId;
        }

        public ActionElementMap elementMap
        {
            get { return _elementMap; }
        }

        public InputAction action
        {
            get { return ReInput.mapping.GetAction(_actionId); }
        }

        private readonly ActionElementMap _elementMap;
        private readonly int _actionId;
    }

    public class ElementAssignmentInfo
    {
        internal ElementAssignmentInfo(string actionName)
        {
            _actionName = actionName;
        }

        public InputAction action
        {
            get { return ReInput.mapping.GetAction(ShimInput.ActionId(_actionName)); }
        }

        private readonly string _actionName;
    }

    public class ControllerMapSaveData
    {
        internal ControllerMapSaveData(ControllerMap map)
        {
            _map = map;
        }

        public ControllerMap map
        {
            get { return _map; }
        }

        public ControllerType controllerType
        {
            get { return _map == null ? ControllerType.Keyboard : _map.controllerType; }
        }

        private readonly ControllerMap _map;
    }

    public class KeyboardMapSaveData : ControllerMapSaveData
    {
        internal KeyboardMapSaveData(ControllerMap map) : base(map)
        {
        }
    }

    public struct PlayerSaveData
    {
        // OptionsMenu/OptionsSnapshot reads keyboardMapSaveData[0] unconditionally. An empty
        // array made IL2CPP emit an unchecked ldelem.ref, read a zero from past the array, and
        // then dereference null+8 (data abort at DFAR=0x8) when the options menu opened.
        public KeyboardMapSaveData[] keyboardMapSaveData
        {
            get { return new[] { new KeyboardMapSaveData(ShimMaps.Keyboard) }; }
        }

        /// <summary>
        /// SaveGameManager.SaveInputMaps iterates this and writes one XML file per keyboard entry
        /// (Input1.xml). Returning the live map is what makes rebinding survive a reboot.
        /// </summary>
        public IEnumerable<ControllerMapSaveData> AllControllerMapSaveData
        {
            get { return new ControllerMapSaveData[] { new KeyboardMapSaveData(ShimMaps.Keyboard) }; }
        }
    }
}
