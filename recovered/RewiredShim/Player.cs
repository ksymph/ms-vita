// Player: the per-player input object. Only the members the game calls are implemented, but the
// behaviour is real: GetButton/GetAxis read the shim's input backend, so the title menu
// navigates and accepts input exactly as it would on Windows.

using System.Collections.Generic;

// mcs warns about fields kept for the optional diagnostic build.
#pragma warning disable 0169, 0219, 0414

namespace Rewired
{
    public sealed class Player
    {
        public readonly ControllerHelper controllers;

        internal Player(int id)
        {
            this.id = id;
            controllers = new ControllerHelper(this);
        }

        public int id { get; private set; }

        public string name
        {
            get { return "Player" + id; }
        }

        public bool isPlaying
        {
            get { return true; }
        }

        public bool GetButton(string actionName)
        {
            return ShimInput.Value(actionName) > 0.5f;
        }

        public bool GetButtonDown(string actionName)
        {
            return ShimInput.Value(actionName) > 0.5f && ShimInput.ValuePrev(actionName) <= 0.5f;
        }

        public bool GetButtonUp(string actionName)
        {
            return ShimInput.Value(actionName) <= 0.5f && ShimInput.ValuePrev(actionName) > 0.5f;
        }

        public bool GetNegativeButton(string actionName)
        {
            return ShimInput.Value(actionName) < -0.5f;
        }

        public bool GetNegativeButtonDown(string actionName)
        {
            return ShimInput.Value(actionName) < -0.5f && ShimInput.ValuePrev(actionName) >= -0.5f;
        }

        public float GetAxis(string actionName)
        {
            return ShimInput.Value(actionName);
        }

        public float GetAxisPrev(string actionName)
        {
            return ShimInput.ValuePrev(actionName);
        }

        public PlayerSaveData GetSaveData(bool userAssignableMapsOnly)
        {
            return new PlayerSaveData();
        }

        public sealed class ControllerHelper
        {
            private readonly Player _player;

            public readonly MapHelper maps;

            internal ControllerHelper(Player player)
            {
                _player = player;
                maps = new MapHelper(player);
            }

            public Controller GetLastActiveController()
            {
                // The Vita has no hardware keyboard, so the pad is always the controller the
                // player is using. Reporting the keyboard while the pad was idle made
                // InputController::get_CurrentlyUsingKeyboard return true: NameMenu opened the
                // direct-input text field (which waits for a physical keyboard) and ButtonView
                // drew key names such as "Pad 4" instead of controller glyphs.
                return ReInput.controllers.JoystickInstance;
            }

            public Controller GetController(ControllerType controllerType, int controllerId)
            {
                return ReInput.controllers.GetController(controllerType, controllerId);
            }

            public Keyboard Keyboard
            {
                get { return (Keyboard)ReInput.controllers.KeyboardInstance; }
            }

            public bool hasKeyboard
            {
                get { return true; }
                set { }
            }

            public bool hasMouse
            {
                get { return false; }
                set { }
            }

            public IEnumerable<Controller> Controllers
            {
                get
                {
                    yield return ReInput.controllers.KeyboardInstance;
                    yield return ReInput.controllers.JoystickInstance;
                }
            }

            public sealed class MapHelper
            {
                private readonly Player _player;
                private readonly List<ControllerMap> _maps = new List<ControllerMap>();

                internal MapHelper(Player player)
                {
                    _player = player;
                }

                public ActionElementMap GetFirstElementMapWithAction(Controller controller, string actionName, bool skipDisabledMaps)
                {
                    // The real slot, not a synthetic one: ButtonView draws its glyph from the
                    // binding, so a rebound action has to show the new button.
                    return ShimMaps.Keyboard.GetFirstElementMapWithAction(actionName);
                }

                public ControllerMap GetMap(ControllerType controllerType, int controllerId, int categoryId, int layoutId)
                {
                    for (int i = 0; i < _maps.Count; i++)
                    {
                        ControllerMap map = _maps[i];
                        if (map.controllerType == controllerType && map.categoryId == categoryId && map.layoutId == layoutId)
                        {
                            return map;
                        }
                    }
                    // Keep one map per (type, category, layout) so repeated calls from the options
                    // screen see the same element-map ids: OnOptionsSelected resolves the selected
                    // id through GetElementMap. The keyboard map is also the binding table, so it
                    // is a process-wide singleton.
                    ControllerMap created = ControllerMap.Create(controllerType, categoryId, layoutId);
                    if (!_maps.Contains(created)) _maps.Add(created);
                    return created;
                }

                public ControllerMap GetMap(ControllerType controllerType, int controllerId, string categoryName, string layoutName)
                {
                    return GetMap(controllerType, controllerId, 0, 0);
                }

                public IList<ControllerMap> GetMaps(ControllerType controllerType, int controllerId)
                {
                    List<ControllerMap> result = new List<ControllerMap>();
                    for (int i = 0; i < _maps.Count; i++)
                    {
                        if (_maps[i].controllerType == controllerType) result.Add(_maps[i]);
                    }
                    return result;
                }

                public bool AddMapFromXml(ControllerType controllerType, int controllerId, string xml)
                {
                    ControllerMap map = ControllerMap.CreateFromXml(controllerType, xml);
                    if (map == null) return false;
                    _maps.Add(map);
                    return true;
                }

                public int AddMapsFromXml(ControllerType controllerType, int controllerId, List<string> xml)
                {
                    if (xml == null) return 0;
                    int added = 0;
                    for (int i = 0; i < xml.Count; i++)
                    {
                        if (AddMapFromXml(controllerType, controllerId, xml[i])) added++;
                    }
                    return added;
                }

                public void AddMap(Controller controller, ControllerMap map)
                {
                    if (map != null) _maps.Add(map);
                }

                public void ClearMaps(ControllerType controllerType, bool userAssignableOnly)
                {
                    for (int i = _maps.Count - 1; i >= 0; i--)
                    {
                        if (_maps[i].controllerType == controllerType) _maps.RemoveAt(i);
                    }
                }

                public void LoadDefaultMaps(ControllerType controllerType)
                {
                    // The options screen's "Defaults" button. Reset the binding table as well as
                    // the map, or the old bindings would keep driving input while the screen shows
                    // the defaults.
                    if (controllerType != ControllerType.Keyboard) return;
                    ShimMaps.ResetToDefaults();
                    ClearMaps(ControllerType.Keyboard, false);
                    _maps.Add(ShimMaps.Keyboard);
                }
            }
        }
    }
}
