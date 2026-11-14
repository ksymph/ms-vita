// Controller maps, element maps and save data.
//
// Before the shim, the game rebuilt its keyboard bindings by loading XML produced by Rewired's
// InputMapper. That remapping UI is out of POC scope, so maps are empty containers that never
// return null: the options screen renders an empty binding list instead of null-refing, and the
// title menu never touches maps except for glyph names.

using System.Collections.Generic;
using UnityEngine;

namespace Rewired
{
    public class ControllerMap
    {
        private readonly List<ActionElementMap> _elementMaps = new List<ActionElementMap>();

        internal ControllerMap(ControllerType controllerType, int categoryId, int layoutId)
        {
            this.controllerType = controllerType;
            this.categoryId = categoryId;
            this.layoutId = layoutId;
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
            return new ControllerMap(controllerType, categoryId, layoutId);
        }

        public static ControllerMap CreateFromXml(ControllerType controllerType, string xml)
        {
            // Saved bindings are accepted but not parsed: rewriting the shim's action table from
            // XML would only reintroduce the remap stack the POC does not need.
            if (string.IsNullOrEmpty(xml)) return null;
            return new ControllerMap(controllerType, 0, 0);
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
            int actionId = ShimInput.ActionId(actionName);
            for (int i = 0; i < _elementMaps.Count; i++)
            {
                if (_elementMaps[i].actionId == actionId) return _elementMaps[i];
            }
            return null;
        }

        public IEnumerable<ActionElementMap> ElementMapsWithAction(string actionName)
        {
            int actionId = ShimInput.ActionId(actionName);
            for (int i = 0; i < _elementMaps.Count; i++)
            {
                if (_elementMaps[i].actionId == actionId) yield return _elementMaps[i];
            }
        }

        public bool ContainsAction(string actionName)
        {
            return GetFirstElementMapWithAction(actionName) != null;
        }

        public bool CreateElementMap(ElementAssignment assignment)
        {
            _elementMaps.Add(new ActionElementMap(assignment.actionId));
            return true;
        }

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
            return false;
        }

        public string ToXmlString()
        {
            return string.Empty;
        }
    }

    public class ActionElementMap
    {
        public ActionElementMap()
        {
        }

        internal ActionElementMap(int actionId)
        {
            this.actionId = actionId;
            id = actionId;
        }

        public int id { get; internal set; }

        public int actionId { get; internal set; }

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

        /// <summary>Synthetic element map describing how the shim currently binds an action.</summary>
        internal static ActionElementMap ForAction(Controller controller, string actionName)
        {
            if (string.IsNullOrEmpty(actionName)) return null;

            ActionElementMap map = new ActionElementMap(ShimInput.ActionId(actionName));
            map.elementType = ControllerElementType.Button;
            map.axisRange = AxisRange.Full;
            map.axisContribution = Pole.Positive;
            map.elementIdentifierName = ShimInput.DisplayName(actionName);
            map.enabled = true;
            return map;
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
        private static readonly KeyboardMapSaveData[] NoKeyboardMaps = new KeyboardMapSaveData[0];
        private static readonly ControllerMapSaveData[] NoControllerMaps = new ControllerMapSaveData[0];

        public KeyboardMapSaveData[] keyboardMapSaveData
        {
            get { return NoKeyboardMaps; }
        }

        public IEnumerable<ControllerMapSaveData> AllControllerMapSaveData
        {
            get { return NoControllerMaps; }
        }
    }
}
