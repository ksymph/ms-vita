// ReInput: the static entry point the game uses for everything Rewired.
//
// Real Rewired has to be booted from an InputManager component. Here the state is created on
// first use, which is why the vendored Rewired.InputManager can be dropped from the game
// assembly without changing behaviour: nothing waits for it.

using System.Collections.Generic;

namespace Rewired
{
    public static class ReInput
    {
        private static PlayerHelper _players;
        private static ControllerHelper _controllers;
        private static MappingHelper _mapping;

        static ReInput()
        {
            // The game touches ReInput before it draws anything, which makes this the reliable
            // hook for the POC log sink: MS.Vita.Boot is referenced only from here, so the
            // linker keeps it (an assembly referenced by nothing is dropped, attribute or not).
            MS.Vita.BootLog.Install();
        }

        public static PlayerHelper players
        {
            get
            {
                if (_players == null)
                {
                    ShimInput.Init();
                    ShimInput.Log("shim initialised (Rewired compatibility layer)");
                    _players = new PlayerHelper();
                }
                return _players;
            }
        }

        public static ControllerHelper controllers
        {
            get
            {
                if (_controllers == null) _controllers = new ControllerHelper();
                return _controllers;
            }
        }

        public static MappingHelper mapping
        {
            get
            {
                if (_mapping == null) _mapping = new MappingHelper();
                return _mapping;
            }
        }

        public sealed class PlayerHelper
        {
            private readonly List<Player> _all = new List<Player>();

            internal PlayerHelper()
            {
                _all.Add(new Player(0));
            }

            public Player GetPlayer(int playerId)
            {
                for (int i = 0; i < _all.Count; i++)
                {
                    if (_all[i].id == playerId) return _all[i];
                }
                // Rewired has a fixed player count; anything out of range behaves as player 0
                // rather than null, so a stale index cannot null-ref the game.
                return _all[0];
            }

            public Player GetSystemPlayer()
            {
                return _all[0];
            }

            public IList<Player> AllPlayers
            {
                get { return _all; }
            }

            public int allPlayerCount
            {
                get { return _all.Count; }
            }
        }

        public sealed class ControllerHelper
        {
            private Controller _keyboard;
            private Controller _joystick;

            internal ControllerHelper()
            {
            }

            internal Controller KeyboardInstance
            {
                get
                {
                    if (_keyboard == null) _keyboard = new Keyboard();
                    return _keyboard;
                }
            }

            internal Controller JoystickInstance
            {
                get
                {
                    if (_joystick == null) _joystick = new Controller(ControllerType.Joystick, 0);
                    return _joystick;
                }
            }

            public Controller GetController(ControllerType controllerType, int controllerId)
            {
                switch (controllerType)
                {
                    case ControllerType.Keyboard:
                        return controllerId == 0 ? KeyboardInstance : null;
                    case ControllerType.Joystick:
                        return controllerId == 0 ? JoystickInstance : null;
                    default:
                        return null;
                }
            }
        }

        public sealed class MappingHelper
        {
            private readonly List<InputAction> _actions = new List<InputAction>();

            internal MappingHelper()
            {
                IList<string> names = ShimInput.KnownActions();
                for (int i = 0; i < names.Count; i++) _actions.Add(new InputAction(i + 1, names[i]));
            }

            public IList<InputAction> Actions
            {
                get { return _actions; }
            }

            public InputAction GetAction(int actionId)
            {
                for (int i = 0; i < _actions.Count; i++)
                {
                    if (_actions[i].id == actionId) return _actions[i];
                }
                return null;
            }

            public int GetActionId(string actionName)
            {
                return ShimInput.ActionId(actionName);
            }

            public ControllerMap GetControllerMapInstance(Controller controller, int categoryId, int layoutId)
            {
                return ControllerMap.Create(controller == null ? ControllerType.Keyboard : controller.type, categoryId, layoutId);
            }
        }
    }
}
