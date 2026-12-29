// Remove the vendored Rewired integration compiled into Assembly-CSharp and retype
// GameController.InputManager, matching the port's input-manager-field + rewired-drop patches.
// The pack replaces Rewired_Core with a small compatibility shim; the vendored integration
// overrides Rewired_Core virtuals and implements its interfaces, so it is dropped entirely.
// The shim owns input and nothing in the scenes activates a vendored Rewired component.
//
// One vendored type is kept: RewiredStandaloneInputModule is the scene EventSystem's input
// module. Dropping it leaves the EventSystem with no module, so uGUI selection/focus and
// InputField keyboard input stop working (the character-name screen). Retype it to Unity's
// StandaloneInputModule, which drives uGUI from the legacy Input API the shim already feeds.
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class RewiredIntegration
{
    static readonly string[] Prefixes =
    {
        "Rewired.Integration.UnityUI.",
        "Rewired.Data.UserDataStore_",
        "Rewired.Localization.",
        "Rewired.Internal.",
    };

    static readonly string[] Names =
    {
        "Rewired.InputManager",
        "Rewired.Utils.ExternalTools",
        "Rewired.GamepadTemplate",
        "Rewired.RacingWheelTemplate",
        "Rewired.HOTASTemplate",
        "Rewired.FlightYokeTemplate",
        "Rewired.FlightPedalsTemplate",
        "Rewired.SixDofControllerTemplate",
        "Rewired.IGamepadTemplate",
        "Rewired.IRacingWheelTemplate",
        "Rewired.IHOTASTemplate",
        "Rewired.IFlightYokeTemplate",
        "Rewired.IFlightPedalsTemplate",
        "Rewired.ISixDofControllerTemplate",
    };

    static bool IsDropped(string fullName)
    {
        if (Array.IndexOf(Names, fullName) >= 0) return true;
        foreach (string prefix in Prefixes)
            if (fullName.StartsWith(prefix, StringComparison.Ordinal)) return true;
        return false;
    }

    static void RetypeEmptyBehaviour(TypeDefinition type, ModuleDefinition module, TypeReference baseType,
                                     List<string> log)
    {
        type.BaseType = baseType;
        type.Interfaces.Clear();
        type.Fields.Clear();
        type.Properties.Clear();
        type.Events.Clear();
        type.NestedTypes.Clear();
        type.Methods.Clear();

        var ctor = new MethodDefinition(".ctor",
                                        MethodAttributes.Public | MethodAttributes.HideBySig |
                                            MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                                        module.TypeSystem.Void);
        var baseCtor = new MethodReference(".ctor", module.TypeSystem.Void, baseType) { HasThis = true };
        ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
        ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Call, baseCtor));
        ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(ctor);
        log.Add("retype vendored type " + type.FullName + " -> " + baseType.FullName);
    }

    static int Drop(IList<TypeDefinition> types, ModuleDefinition module, TypeReference standalone,
                    TypeReference monoBehaviour, List<string> log, List<string> dropped)
    {
        int n = 0;
        for (int i = types.Count - 1; i >= 0; i--)
        {
            TypeDefinition type = types[i];
            if (type.FullName == "Rewired.Integration.UnityUI.RewiredStandaloneInputModule")
            {
                RetypeEmptyBehaviour(type, module, standalone, log);
                n++;
                continue;
            }
            if (type.FullName == "Rewired.InputManager")
            {
                // The scene keeps a Rewired InputManager object; the shim owns input, so an inert
                // MonoBehaviour is enough to resolve its script and avoid a missing-script warning.
                RetypeEmptyBehaviour(type, module, monoBehaviour, log);
                n++;
                continue;
            }
            if (IsDropped(type.FullName))
            {
                types.RemoveAt(i);
                dropped.Add(type.FullName);
                log.Add("drop vendored type " + type.FullName);
                n++;
                continue;
            }
            n += Drop(type.NestedTypes, module, standalone, monoBehaviour, log, dropped);
        }
        return n;
    }

    static bool NamesDropped(TypeReference type, HashSet<string> dropped)
    {
        if (type == null) return false;
        var generic = type as GenericInstanceType;
        if (generic != null)
        {
            if (NamesDropped(generic.ElementType, dropped)) return true;
            foreach (TypeReference argument in generic.GenericArguments)
                if (NamesDropped(argument, dropped)) return true;
            return false;
        }
        var array = type as ArrayType;
        if (array != null) return NamesDropped(array.ElementType, dropped);
        var byRef = type as ByReferenceType;
        if (byRef != null) return NamesDropped(byRef.ElementType, dropped);
        var pointer = type as PointerType;
        if (pointer != null) return NamesDropped(pointer.ElementType, dropped);
        return dropped.Contains(type.FullName);
    }

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        // GameController::InputManager was publicly typed Rewired.InputManager, which is dropped.
        TypeDefinition controller = module.GetType("GameController");
        if (controller == null) { errors.Add("rewired-drop: no type GameController"); return 0; }
        FieldDefinition field = controller.Fields.FirstOrDefault(f => f.Name == "InputManager");
        if (field == null) { errors.Add("rewired-drop: no GameController::InputManager field"); return 0; }
        if (field.FieldType.FullName != "Rewired.InputManager")
        {
            errors.Add("rewired-drop: GameController::InputManager is " + field.FieldType.FullName + ", expected Rewired.InputManager");
            return 0;
        }
        TypeReference monoBehaviour = module.GetTypeReferences()
            .FirstOrDefault(t => t.FullName == "UnityEngine.MonoBehaviour" && t.Scope is AssemblyNameReference);
        if (monoBehaviour == null)
        {
            AssemblyNameReference engine = module.AssemblyReferences.FirstOrDefault(a => a.Name == "UnityEngine.CoreModule");
            if (engine == null) { errors.Add("rewired-drop: no UnityEngine.CoreModule reference for MonoBehaviour"); return 0; }
            monoBehaviour = new TypeReference("UnityEngine", "MonoBehaviour", module, engine);
        }
        field.FieldType = monoBehaviour;
        log.Add("retype GameController::InputManager -> UnityEngine.MonoBehaviour");

        TypeReference standalone = module.GetTypeReferences()
            .FirstOrDefault(t => t.FullName == "UnityEngine.EventSystems.StandaloneInputModule");
        if (standalone == null)
        {
            AssemblyNameReference ui = module.AssemblyReferences.FirstOrDefault(a => a.Name == "UnityEngine.UI");
            if (ui == null) { errors.Add("rewired-drop: no UnityEngine.UI reference for StandaloneInputModule"); return 0; }
            standalone = new TypeReference("UnityEngine.EventSystems", "StandaloneInputModule", module, ui);
        }

        var dropped = new List<string>();
        int n = Drop(module.Types, module, standalone, monoBehaviour, log, dropped);
        if (dropped.Count == 0) { errors.Add("rewired-drop: no vendored Rewired types matched"); return n; }
        var gone = new HashSet<string>(dropped);

        // Nothing outside the dropped types may still name one (the engine's old contract).
        foreach (TypeDefinition type in AssemblyRefs.AllTypes(module.Types))
        {
            if (type.BaseType != null && NamesDropped(type.BaseType, gone))
                errors.Add("rewired-drop: " + type.FullName + " still derives from " + type.BaseType.FullName);
            foreach (InterfaceImplementation iface in type.Interfaces)
                if (NamesDropped(iface.InterfaceType, gone))
                    errors.Add("rewired-drop: " + type.FullName + " still implements " + iface.InterfaceType.FullName);
            foreach (FieldDefinition f in type.Fields)
                if (NamesDropped(f.FieldType, gone))
                    errors.Add("rewired-drop: " + type.FullName + "::" + f.Name + " still has dropped type " + f.FieldType.FullName);
            foreach (PropertyDefinition p in type.Properties)
                if (NamesDropped(p.PropertyType, gone))
                    errors.Add("rewired-drop: " + type.FullName + "::" + p.Name + " still has dropped type " + p.PropertyType.FullName);
            foreach (MethodDefinition m in type.Methods)
            {
                if (NamesDropped(m.ReturnType, gone))
                    errors.Add("rewired-drop: " + type.FullName + "::" + m.Name + " returns dropped type " + m.ReturnType.FullName);
                foreach (ParameterDefinition p in m.Parameters)
                    if (NamesDropped(p.ParameterType, gone))
                        errors.Add("rewired-drop: " + type.FullName + "::" + m.Name + " parameter " + p.Name + " has dropped type " + p.ParameterType.FullName);
                if (!m.HasBody) continue;
                foreach (VariableDefinition v in m.Body.Variables)
                    if (NamesDropped(v.VariableType, gone))
                        errors.Add("rewired-drop: " + type.FullName + "::" + m.Name + " local has dropped type " + v.VariableType.FullName);
                foreach (Instruction i in m.Body.Instructions)
                {
                    var mr = i.Operand as MethodReference;
                    if (mr != null && (NamesDropped(mr.DeclaringType, gone) || NamesDropped(mr.ReturnType, gone) ||
                                       mr.Parameters.Any(p => NamesDropped(p.ParameterType, gone))))
                        errors.Add("rewired-drop: " + type.FullName + "::" + m.Name + " still calls " + mr.FullName);
                    var fr = i.Operand as FieldReference;
                    if (fr != null && (NamesDropped(fr.DeclaringType, gone) || NamesDropped(fr.FieldType, gone)))
                        errors.Add("rewired-drop: " + type.FullName + "::" + m.Name + " still accesses " + fr.FullName);
                    var tr = i.Operand as TypeReference;
                    if (tr != null && NamesDropped(tr, gone))
                        errors.Add("rewired-drop: " + type.FullName + "::" + m.Name + " still names " + tr.FullName);
                }
            }
        }
        n += PlatformStubs.Drop(module, new[] { "Rewired_Windows" }, new string[0], "rewired-drop", log, errors);
        return n;
    }
}
