// Controller hierarchy. The shim only needs two concrete controllers: the keyboard (which the
// game inspects to decide whether to show keyboard glyphs) and the abstract "pad" the Vita
// reports as joystick 1. Real Rewired has dozens of subclasses; none of them is reachable from
// the code the game actually runs.

using System;
using System.Collections.Generic;

namespace Rewired
{
    public class Controller
    {
        // ButtonView compares the joystick's hardware GUID against this to choose the glyph set;
        // it is the same DualShock 4 GUID hard-coded in ButtonView.cctor. Reporting it makes the
        // default "Auto" glyph preference resolve to the PlayStation dictionary (Cross, Circle,
        // Square, Triangle, L1, R1).
        private static readonly Guid DualShock4Guid = new Guid("cd9718bf-a87a-44bc-8716-60a0def28a9f");
        private static readonly List<IControllerTemplate> NoTemplates = new List<IControllerTemplate>();

        private readonly ControllerType _type;
        private readonly IList<IControllerTemplate> _templates;

        internal Controller(ControllerType type, int id)
        {
            _type = type;
            this.id = id;
            if (type == ControllerType.Joystick)
            {
                List<IControllerTemplate> templates = new List<IControllerTemplate>();
                templates.Add(new VitaControllerTemplate());
                _templates = templates;
            }
            else
            {
                _templates = NoTemplates;
            }
        }

        public int id;

        public ControllerType type
        {
            get { return _type; }
        }

        public Guid hardwareTypeGuid
        {
            get { return _type == ControllerType.Joystick ? DualShock4Guid : Guid.Empty; }
        }

        public IList<IControllerTemplate> Templates
        {
            get { return _templates; }
        }

        public int templateCount
        {
            get { return _templates.Count; }
        }
    }

    public sealed class Keyboard : Controller
    {
        internal Keyboard() : base(ControllerType.Keyboard, 0)
        {
        }
    }
}
