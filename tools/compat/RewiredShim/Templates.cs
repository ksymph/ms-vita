// Controller-template surface. The game only walks templates to translate an action into the
// controller element that produces it (used by the glyph/button-hint UI). Real Rewired builds
// these from per-device template definitions; the shim needs just one PlayStation-style template
// whose element names match ButtonView's glyph dictionary.

using System.Collections.Generic;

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

    /// <summary>Template element whose name is the key ButtonView uses in its glyph map.</summary>
    internal sealed class VitaControllerTemplateElement : IControllerTemplateElement
    {
        private readonly string _name;

        internal VitaControllerTemplateElement(string name)
        {
            _name = name;
        }

        public string descriptiveName
        {
            get { return _name; }
        }
    }

    /// <summary>
    /// One template for the Vita pad. There are no physical element definitions to model; the
    /// action-to-element translation already lives in ShimInput's key table, so the template
    /// resolves the descriptive name from the ActionElementMap the game is drawing.
    /// </summary>
    internal sealed class VitaControllerTemplate : IControllerTemplate
    {
        public int GetElementTargets(ControllerElementTarget target, IList<ControllerTemplateElementTarget> results)
        {
            if (results == null) return 0;
            // Rewired clears the caller's list before adding matches, and once results are
            // present the game stops at the first template.
            results.Clear();

            ActionElementMap map = target.elementMap;
            if (map == null) return 0;

            string name = ShimInput.TemplateElementName(map.actionId);
            if (string.IsNullOrEmpty(name)) return 0;

            results.Add(new ControllerTemplateElementTarget(new VitaControllerTemplateElement(name)));
            return 1;
        }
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
