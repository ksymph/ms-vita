// Keep the game from entering the Steam startup path: PCSteamPlatform.Awake becomes
// base.Awake(); InitialisePlatform(); so the platform sits in the state its own guards expect
// (initialized == false, so the Steam achievement surface stays inert). Same edit as the port's
// steam-off patch; the trigger no longer depends on SteamAPI.RestartAppIfNecessary failing.
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class SteamOff
{
    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        TypeDefinition platform = module.GetType("PCSteamPlatform");
        if (platform == null) { errors.Add("steam-off: no type PCSteamPlatform"); return 0; }
        MethodDefinition awake = platform.Methods.FirstOrDefault(m => m.Name == "Awake" && m.Parameters.Count == 0);
        if (awake == null) { errors.Add("steam-off: no PCSteamPlatform::Awake()"); return 0; }
        MethodDefinition init = platform.Methods.FirstOrDefault(m => m.Name == "InitialisePlatform" && m.Parameters.Count == 0);
        if (init == null) { errors.Add("steam-off: no PCSteamPlatform::InitialisePlatform()"); return 0; }
        // PCSteamPlatform derives from BasePCPlatform, which does not declare Awake; the
        // virtual base implementation lives on AbstractPlatform.
        TypeDefinition baseType = platform.BaseType == null ? null : platform.BaseType.Resolve();
        if (baseType == null) { errors.Add("steam-off: cannot resolve PCSteamPlatform's base type"); return 0; }
        MethodDefinition baseAwake = null;
        TypeDefinition walk = baseType;
        while (walk != null && baseAwake == null)
        {
            baseAwake = walk.Methods.FirstOrDefault(m => m.Name == "Awake" && m.Parameters.Count == 0);
            walk = walk.BaseType == null ? null : walk.BaseType.Resolve();
        }
        if (baseAwake == null) { errors.Add("steam-off: no Awake() in PCSteamPlatform's base chain"); return 0; }

        awake.Body = new MethodBody(awake) { InitLocals = false, MaxStackSize = 8 };
        ILProcessor il = awake.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, baseAwake);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, init);
        il.Emit(OpCodes.Ret);
        log.Add("steam-off PCSteamPlatform::Awake -> " + baseAwake.DeclaringType.FullName + "::Awake + InitialisePlatform");
        return 1;
    }
}
