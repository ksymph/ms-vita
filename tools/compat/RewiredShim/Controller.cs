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
        private readonly ControllerType _type;

        internal Controller(ControllerType type, int id)
        {
            _type = type;
            this.id = id;
        }

        public int id;

        public ControllerType type
        {
            get { return _type; }
        }

        public Guid hardwareTypeGuid
        {
            get { return Guid.Empty; }
        }

        public IList<IControllerTemplate> Templates
        {
            get { return EmptyTemplates; }
        }

        public int templateCount
        {
            get { return 0; }
        }

        private static readonly List<IControllerTemplate> EmptyTemplates = new List<IControllerTemplate>();
    }

    public sealed class Keyboard : Controller
    {
        internal Keyboard() : base(ControllerType.Keyboard, 0)
        {
        }
    }
}
