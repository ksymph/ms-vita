// InputMapper and the input-action/behaviour types.
//
// The options screen opens its "Press Key" popup, locks the menu and waits for InputMappedEvent
// or StoppedEvent (OptionsMenu.OnInputMapped/OnInputStopped). The state machine below is driven
// from ShimInput.Tick, which runs once per frame on the main thread.
//
//   Start     stores the action, range and the slot to replace, and arms the timeout
//   Pump      samples the pad for a new press or a stick deflection, and assigns it;
//             Options.timeout (5 s, set by OptionsMenu.Awake) closes the popup on its own
//   assign    writes the element into the map slot (or appends a new one) and raises
//             InputMappedEvent
//
// Conflicts are never raised. The game itself configures Rewired's answer as "Add"
// (defaultActionWhenConflictFound = 2) and already has two actions on Cross (Confirm and Jump),
// so a second action on the same button is normal.

using System;
using System.Collections.Generic;
using UnityEngine;

namespace Rewired
{
    public class InputAction
    {
        internal InputAction(int id, string name)
        {
            this.id = id;
            this.name = name;
        }

        public int id { get; private set; }

        public string name { get; private set; }
    }

    public class InputMapper
    {
        private static InputMapper _default;
        private static bool _stopPending;

        private sealed class ActiveRebind
        {
            internal string actionName;
            internal AxisRange range;
            internal ControllerMap map;
            internal ActionElementMap replace;
            internal float startTime;
            internal float timeout;
        }

        private ActiveRebind _active;
        private readonly bool[] _wasDown = new bool[20];
        private readonly bool[] _down = new bool[20];
        private readonly float[] _axis = new float[29];
        // Per-axis latch: false until the axis has been near centre since the rebind started,
        // so a stick that was already held cannot assign itself, and a normal push registers no
        // matter how slowly it crosses the threshold.
        private readonly bool[] _axisArmed = new bool[29];

        public static InputMapper Default
        {
            get
            {
                if (_default == null) _default = new InputMapper();
                return _default;
            }
        }

        private readonly Options _options = new Options();

        public Options options
        {
            get { return _options; }
        }

        public bool Start(Context context)
        {
            if (context == null || string.IsNullOrEmpty(context.actionName))
            {
                // Nothing to bind: report "not started" and let the caller close its popup.
                _stopPending = true;
                return false;
            }

            _active = new ActiveRebind
            {
                actionName = context.actionName,
                range = context.actionRange,
                map = context.controllerMap ?? ShimMaps.Keyboard,
                replace = context.actionElementMapToReplace,
                startTime = Time.unscaledTime,
                timeout = _options.timeout > 0f ? _options.timeout : 5f,
            };

            int[] axes = ShimInput.StickAxes;
            for (int i = 0; i < axes.Length; i++)
            {
                _axisArmed[axes[i]] = Math.Abs(ShimInput.AxisRaw("Joy1Axis" + axes[i])) < 0.4f;
            }

            ShimInput.Log("rebind started: " + context.actionName + " " + context.actionRange);
            return true;
        }

        /// <summary>Called once per frame from ShimInput.Tick, before the input cache rotates.</summary>
        internal static void PumpEvents()
        {
            InputMapper mapper = _default;
            if (mapper != null) mapper.Pump();
        }

        private void Pump()
        {
            // Sampled on every frame, even without an active rebind: the press that opens the
            // popup must be recorded as "already down" so it cannot become the new binding.
            for (int i = 0; i < _down.Length; i++) _down[i] = ShimInput.PadButtonDown(i);
            int[] axes = ShimInput.StickAxes;
            for (int i = 0; i < axes.Length; i++) _axis[axes[i]] = ShimInput.AxisRaw("Joy1Axis" + axes[i]);

            if (_active == null)
            {
                if (_stopPending)
                {
                    _stopPending = false;
                    Remember();
                    RaiseStopped();
                    return;
                }
                Remember();
                return;
            }

            if (Time.unscaledTime - _active.startTime > _active.timeout)
            {
                Remember();
                Stop("timeout");
                return;
            }

            for (int i = 0; i < _down.Length; i++)
            {
                if (!_down[i] || _wasDown[i]) continue;
                Remember();
                AssignButton(i);
                return;
            }

            for (int i = 0; i < axes.Length; i++)
            {
                int axis = axes[i];
                float value = _axis[axis];
                float magnitude = Math.Abs(value);

                if (!_axisArmed[axis])
                {
                    // Wait for the stick to come back near centre once; after that any push counts.
                    if (magnitude < 0.3f) _axisArmed[axis] = true;
                    continue;
                }
                if (magnitude < 0.5f) continue;

                Remember();
                AssignAxis(axis, value > 0f ? 1 : -1);
                return;
            }

            Remember();
        }

        private void Remember()
        {
            for (int i = 0; i < _wasDown.Length; i++) _wasDown[i] = _down[i];
        }

        private void Stop(string why)
        {
            ShimInput.Log("rebind stopped: " + why);
            _active = null;
            RaiseStopped();
        }

        private void AssignButton(int button)
        {
            ActiveRebind active = _active;
            _active = null;
            if (active == null) return;

            string label = ShimInput.PadName(button);
            ControllerMap map = active.map ?? ShimMaps.Keyboard;
            ActionElementMap slot = Target(active);
            if (slot != null) slot.AssignButton(ShimInput.B(button), label);
            else map.AddButton(active.actionName, active.range, button, label);

            ShimInput.Log("rebind " + active.actionName + " " + active.range + " -> " + label);
            Action<InputMappedEventData> handler = InputMappedEvent;
            if (handler != null) handler(new InputMappedEventData());
        }

        private void AssignAxis(int axis, int rawSign)
        {
            ActiveRebind active = _active;
            _active = null;
            if (active == null) return;

            // Positive slots take the push as the action's positive direction; negative slots as
            // negative. A push against the slot's half therefore inverts the axis, which is what
            // Rewired does and keeps the assignment usable instead of dead.
            int polarity = active.range == AxisRange.Negative ? -1 : 1;
            string label = ShimInput.AxisLabel(axis, rawSign);

            ControllerMap map = active.map ?? ShimMaps.Keyboard;
            ActionElementMap slot = Target(active);
            if (slot != null) slot.AssignAxis(axis, polarity * rawSign, label);
            else map.AddAxis(active.actionName, active.range, axis, polarity * rawSign, label);

            ShimInput.Log("rebind " + active.actionName + " " + active.range + " -> " + label);
            Action<InputMappedEventData> handler = InputMappedEvent;
            if (handler != null) handler(new InputMappedEventData());
        }

        /// <summary>
        /// The slot the game selected, or null when the selection was the "-" filler. A stale id
        /// (map replaced by Undo/Defaults) is treated as a filler so the assignment still lands.
        /// </summary>
        private static ActionElementMap Target(ActiveRebind active)
        {
            ActionElementMap slot = active.replace;
            if (slot == null) return null;
            if (slot.actionName != active.actionName) return null;
            return slot;
        }

        private void RaiseStopped()
        {
            Action<StoppedEventData> handler = StoppedEvent;
            if (handler != null) handler(new StoppedEventData());
        }

        public event Action<ConflictFoundEventData> ConflictFoundEvent;

        public event Action<InputMappedEventData> InputMappedEvent;

        public event Action<StoppedEventData> StoppedEvent;

        // Referenced through add_/remove_ by the options screen; kept empty so the compiler emits
        // the same accessor shape the game expects.
        internal void RaiseUnused()
        {
            if (ConflictFoundEvent != null) { }
            if (InputMappedEvent != null) { }
            if (StoppedEvent != null) { }
        }

        public enum ConflictResponse
        {
            Cancel,
            Replace,
            Add,
            Ignore,
            Swap
        }

        public class EventData
        {
        }

        public class ConflictFoundEventData : EventData
        {
            public ElementAssignmentInfo assignment;

            public IList<ElementAssignmentConflictInfo> conflicts;

            public Action<ConflictResponse> responseCallback;
        }

        public class InputMappedEventData : EventData
        {
        }

        public class StoppedEventData : EventData
        {
        }

        public class Context
        {
            public string actionName { get; set; }

            public AxisRange actionRange { get; set; }

            public ControllerMap controllerMap { get; set; }

            public ActionElementMap actionElementMapToReplace { get; set; }
        }

        public class Options
        {
            public bool allowKeyboardKeysWithModifiers { get; set; }

            public bool allowKeyboardModifierKeyAsPrimary { get; set; }

            public bool ignoreMouseXAxis { get; set; }

            public bool ignoreMouseYAxis { get; set; }

            public ConflictResponse defaultActionWhenConflictFound { get; set; }

            public float timeout { get; set; }
        }
    }
}
