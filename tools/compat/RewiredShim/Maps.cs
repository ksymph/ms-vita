// Controller maps, element maps and save data.
//
// The keyboard map **is** the shim's binding table. OptionsMenu draws one line per input, fills
// it from ElementMapsWithAction, remembers every slot's id in mapIDs, and hands the selected id
// back to InputMapper as actionElementMapToReplace. Two details follow from that:
//
//   * AddInputLine puts slot i of a line in column (column*2 + i), and OnOptionsSelected indexes
//     mapIDs with (row*4 + column). A line with one slot would leave a hole in the grid and shift
//     every later line by one, so each line always has two slots (Rewired's primary and
//     secondary binding).
//   * The ids must be unique and stable. They used to be the action id, which is -1 for
//     Horizontal/Vertical; GetElementMap(-1) then returned the first stick slot no matter which
//     direction was selected.
//
// The same map is what SaveGameManager serializes: ToXmlString writes saves/Input1.xml at boot
// and when the options menu closes, and LoadInputMaps restores it through CreateFromXml.

using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace Rewired
{
    /// <summary>
    /// The single keyboard map instance. OptionsMenu, MapHelper and PlayerSaveData all have to
    /// see the same object: the options screen edits it, Undo/Defaults replace it, and the save
    /// path serializes it.
    /// </summary>
    internal static class ShimMaps
    {
        private static ControllerMap _keyboard;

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
            _keyboard = ControllerMap.ParseXml(ControllerType.Keyboard, xml);
            if (_keyboard == null) _keyboard = ControllerMap.CreateDefaultKeyboardMap();
            return _keyboard;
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
        /// The default Vita map. One bound slot per input plus an empty second slot; the stick
        /// halves are labels because the axes are sampled directly (the slots exist so the grid
        /// stays full and so a button can be assigned to a direction).
        /// </summary>
        internal static ControllerMap CreateDefaultKeyboardMap()
        {
            ControllerMap map = new ControllerMap(ControllerType.Keyboard, 0, 0);
            map.AddLine("Confirm", AxisRange.Full, KeyCode.Joystick1Button0, "Cross");
            map.AddLine("Cancel", AxisRange.Full, KeyCode.Joystick1Button1, "Circle");
            map.AddLine("Jump", AxisRange.Full, KeyCode.Joystick1Button0, "Cross");
            map.AddLine("Interact", AxisRange.Full, KeyCode.Joystick1Button2, "Square");
            map.AddLine("Menu", AxisRange.Full, KeyCode.Joystick1Button7, "Start");
            map.AddLine("RightMonster", AxisRange.Full, KeyCode.Joystick1Button5, "R1");
            map.AddLine("LeftMonster", AxisRange.Full, KeyCode.Joystick1Button4, "L1");
            map.AddLine("BuffInfo", AxisRange.Full, KeyCode.Joystick1Button3, "Triangle");
            map.AddLine("Map", AxisRange.Full, KeyCode.Joystick1Button6, "Select");
            map.AddLine("Horizontal", AxisRange.Negative, KeyCode.None, "Stick");
            map.AddLine("Horizontal", AxisRange.Positive, KeyCode.None, "Stick");
            map.AddLine("Vertical", AxisRange.Positive, KeyCode.None, "Stick");
            map.AddLine("Vertical", AxisRange.Negative, KeyCode.None, "Stick");
            // Hidden slot: the Text Input row (MS-103) is skipped, but OptionsMenu.Close checks
            // every EInputType and refuses to close when an action has no element map at all.
            // One slot, not a line, so the options grid is untouched.
            map.AddSlot("ToggleDirectKeyboardInput", AxisRange.Full, KeyCode.None, string.Empty);
            return map;
        }

        private void AddLine(string actionName, AxisRange range, KeyCode key, string label)
        {
            AddSlot(actionName, range, key, label);
            AddSlot(actionName, range, KeyCode.None, string.Empty);
        }

        private ActionElementMap AddSlot(string actionName, AxisRange range, KeyCode key, string label)
        {
            ActionElementMap slot = new ActionElementMap(_nextId++, actionName, range, key, label);
            _elementMaps.Add(slot);
            return slot;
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
        /// Restores a saved map. Returns null only for empty XML; unreadable XML falls back to the
        /// default map so a corrupt or PC-format file cannot leave the player without input.
        /// </summary>
        public static ControllerMap CreateFromXml(ControllerType controllerType, string xml)
        {
            if (string.IsNullOrEmpty(xml)) return null;
            return ShimMaps.ApplyXml(xml);
        }

        internal static ControllerMap ParseXml(ControllerType controllerType, string xml)
        {
            if (string.IsNullOrEmpty(xml)) return null;

            ControllerMap map = new ControllerMap(controllerType, 0, 0);
            string[] lines = xml.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.IndexOf("<map ", StringComparison.Ordinal) < 0) continue;

                string action = Attribute(line, "action");
                if (string.IsNullOrEmpty(action)) continue;
                string keyText = Attribute(line, "key");
                string label = Attribute(line, "name");

                KeyCode key = ParseKey(keyText);
                AxisRange range = ParseRange(Attribute(line, "range"));
                if (key == KeyCode.None) label = string.Empty;
                map.AddSlot(action, range, key, label ?? string.Empty);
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

        private static AxisRange ParseRange(string text)
        {
            if (text == "Positive") return AxisRange.Positive;
            if (text == "Negative") return AxisRange.Negative;
            return AxisRange.Full;
        }

        /// <summary>
        /// Only the names ToXmlString writes are accepted. Enum.Parse would need reflection and
        /// the only keys the Vita can produce are the twenty joystick buttons.
        /// </summary>
        internal static KeyCode ParseKey(string text)
        {
            if (string.IsNullOrEmpty(text) || text == "None") return KeyCode.None;
            const string prefix = "Joystick1Button";
            if (text.StartsWith(prefix, StringComparison.Ordinal))
            {
                int index;
                if (int.TryParse(text.Substring(prefix.Length), out index) && index >= 0 && index < 20)
                {
                    return KeyCode.Joystick1Button0 + index;
                }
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
                // Returning a placeholder keeps its "no key assigned" guard from locking the
                // menu; the placeholder is never used for a real binding.
                return _elementMaps.Count > 0 ? _elementMaps[0] : null;
            }

            ActionElementMap first = null;
            for (int i = 0; i < _elementMaps.Count; i++)
            {
                ActionElementMap map = _elementMaps[i];
                if (map.actionName != actionName) continue;
                if (map.keyCode != KeyCode.None) return map;
                if (first == null) first = map;
            }
            return first;
        }

        /// <summary>First slot of a line, used when the game passes a null replace target.</summary>
        internal ActionElementMap GetSlot(string actionName, AxisRange range)
        {
            for (int i = 0; i < _elementMaps.Count; i++)
            {
                ActionElementMap map = _elementMaps[i];
                if (map.actionName == actionName && map.axisRange == range) return map;
            }
            return null;
        }

        internal int CountAssigned(string actionName, AxisRange range)
        {
            int count = 0;
            for (int i = 0; i < _elementMaps.Count; i++)
            {
                ActionElementMap map = _elementMaps[i];
                if (map.actionName == actionName && map.keyCode != KeyCode.None && map.ShowInField(range)) count++;
            }
            return count;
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
                if (_elementMaps[i].actionName == actionName && _elementMaps[i].keyCode != KeyCode.None) return true;
            }
            return false;
        }

        public bool CreateElementMap(ElementAssignment assignment)
        {
            string actionName = ShimInput.ActionName(assignment.actionId);
            if (actionName == null) return false;

            ActionElementMap slot = GetSlot(actionName, assignment.axisRange);
            if (slot == null) slot = AddSlot(actionName, assignment.axisRange, KeyCode.None, string.Empty);
            slot.keyCode = assignment.keyCode;
            slot.elementIdentifierName = ShimInput.KeyLabel(assignment.keyCode);
            slot.elementType = ControllerElementType.Button;
            slot.enabled = true;
            return true;
        }

        /// <summary>
        /// "Unassign" clears the slot instead of removing it. Deleting the map would leave the
        /// options grid one column short and shift every later line's id (see the file header);
        /// the last assigned key of a line is never cleared, which is the same guard the game
        /// applies with IsLastAssignedInput.
        /// </summary>
        public bool DeleteElementMap(int elementMapId)
        {
            ActionElementMap slot = GetElementMap(elementMapId);
            if (slot == null) return false;
            if (slot.keyCode == KeyCode.None) return true;
            if (CountAssigned(slot.actionName, slot.axisRange) <= 1) return false;

            slot.keyCode = KeyCode.None;
            slot.elementIdentifierName = string.Empty;
            return true;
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
            text.Append("<shim-input version=\"1\">\n");
            for (int i = 0; i < _elementMaps.Count; i++)
            {
                ActionElementMap map = _elementMaps[i];
                text.Append("<map action=\"").Append(map.actionName)
                    .Append("\" range=\"").Append(map.axisRange)
                    .Append("\" key=\"").Append(map.keyCode)
                    .Append("\" name=\"").Append(map.elementIdentifierName ?? string.Empty)
                    .Append("\"/>\n");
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

        internal ActionElementMap(int id, string actionName, AxisRange range, KeyCode key, string label)
        {
            this.id = id;
            this.actionName = actionName;
            actionId = ShimInput.ActionId(actionName);
            this.keyCode = key;
            elementIdentifierName = label;
            axisRange = range;
            elementType = ControllerElementType.Button;
            axisContribution = range == AxisRange.Negative ? Pole.Negative : Pole.Positive;
            enabled = true;
        }

        public int id { get; internal set; }

        public int actionId { get; internal set; }

        /// <summary>Action name; needed for Horizontal/Vertical where ActionId is -1.</summary>
        internal string actionName;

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
