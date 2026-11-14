// InputMapper and the input-action/behaviour types.
//
// The game's options screen drives Rewired's interactive rebinding through InputMapper. The POC
// does not remap anything, so Start() reports "not started" and the events never fire; callers
// keep their generated code path but nothing blocks.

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
            ShimInput.Log("InputMapper.Start ignored (rebinding is out of POC scope)");
            // The options screen shows its "press a key" popup after Start() regardless of the
            // return value. Queue a stopped event so the popup closes on the next input tick
            // instead of locking the menu forever.
            _stopPending = true;
            return true;
        }

        /// <summary>Called once per frame from ShimInput.Tick.</summary>
        internal static void PumpEvents()
        {
            if (!_stopPending) return;
            _stopPending = false;
            InputMapper mapper = _default;
            if (mapper != null) mapper.RaiseStopped();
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
