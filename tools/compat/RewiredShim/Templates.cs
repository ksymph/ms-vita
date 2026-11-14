// Controller-template surface. The game only walks templates to translate an action into the
// controller element that produces it (used by the glyph/button-hint UI). Real Rewired builds
// these from per-device template definitions; here there are no templates, and the two target
// structs exist so the calls type-check and report "no elements".

using System.Collections.Generic;
using UnityEngine;

namespace Rewired
{
    public interface IControllerTemplate
    {
        int GetElementTargets(ControllerElementTarget target, IList<ControllerTemplateElementTarget> results);
    }

    public interface IControllerTemplateElement
    {
        string descriptiveName { get; }
    }

    public struct ControllerElementTarget
    {
        internal ControllerElementTarget(ActionElementMap elementMap)
        {
            _elementMap = elementMap;
        }

        public static implicit operator ControllerElementTarget(ActionElementMap elementMap)
        {
            return new ControllerElementTarget(elementMap);
        }

        public ActionElementMap elementMap
        {
            get { return _elementMap; }
        }

        private readonly ActionElementMap _elementMap;
    }

    public struct ControllerTemplateElementTarget
    {
        internal ControllerTemplateElementTarget(IControllerTemplateElement element)
        {
            _element = element;
        }

        public IControllerTemplateElement element
        {
            get { return _element; }
        }

        private readonly IControllerTemplateElement _element;
    }
}
