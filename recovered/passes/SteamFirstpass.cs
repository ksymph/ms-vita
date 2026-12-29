// Strip every P/Invoke out of Assembly-CSharp-firstpass (Steamworks.NET), leaving ordinary managed
// methods that return their result type's default instead of calling into steam_api64.
//
// dn2cpp cannot marshal some of Steamworks.NET's native signatures (UTF8StringHandle parameters)
// and the native store library does not exist on the target, so the native layer is removed while
// the managed Steamworks types stay exactly as shipped (serialized field layouts and game code
// keep working). The game also avoids the Steam startup path via the SteamOff pass.
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class StubPInvokes
{
    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        int n = 0;
        var removedModules = new HashSet<string>();
        foreach (TypeDefinition type in AssemblyRefs.AllTypes(module.Types).ToArray())
        {
            foreach (MethodDefinition method in type.Methods.ToArray())
            {
                bool pinvoke = method.HasPInvokeInfo || (method.Attributes & (MethodAttributes)0x2000) != 0;
                if (!pinvoke) continue;
                if (method.IsConstructor || !method.IsStatic)
                {
                    errors.Add("stub pinvoke " + type.FullName + "::" + method.Name + ": expected a static extern method");
                    continue;
                }
                if (method.ReturnType.IsByReference)
                {
                    errors.Add("stub pinvoke " + type.FullName + "::" + method.Name + ": returns by reference");
                    continue;
                }
                if (method.PInvokeInfo != null) removedModules.Add(method.PInvokeInfo.Module.Name);

                // Cecil's PInvokeInfo setter also updates the PInvokeImpl flag, so clear the
                // flag after the info.
                method.PInvokeInfo = null;
                method.Attributes &= ~(MethodAttributes)0x2000;
                method.Body = new MethodBody(method) { InitLocals = true };
                ILProcessor il = method.Body.GetILProcessor();
                foreach (ParameterDefinition parameter in method.Parameters)
                {
                    if (!parameter.IsOut || !(parameter.ParameterType is ByReferenceType)) continue;
                    il.Emit(OpCodes.Ldarg, parameter);
                    il.Emit(OpCodes.Initobj, ((ByReferenceType)parameter.ParameterType).ElementType);
                }
                foreach (Instruction i in PlatformStubs.Default(method.Body, method.ReturnType)) il.Append(i);
                il.Emit(OpCodes.Ret);
                log.Add("stub pinvoke " + type.FullName + "::" + method.Name);
                n++;
            }
        }
        foreach (ModuleReference reference in module.ModuleReferences.ToArray())
        {
            if (!removedModules.Contains(reference.Name)) continue;
            module.ModuleReferences.Remove(reference);
            log.Add("drop native module " + reference.Name);
        }
        if (n == 0) errors.Add("stub pinvoke: no P/Invoke methods found");
        return n;
    }
}
