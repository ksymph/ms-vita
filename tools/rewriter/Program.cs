// msrewriter — assembly transform utility for the Monster Sanctuary Vita port.
//
// Stage: `code`. Kept deliberately small and explicit: every transformation is a named
// command with a log line, so the pipeline can record exactly what changed.
//
// Commands
//   rename <inDir> <outDir> [--map Old=new]...
//       Rewrites each assembly's internal name and updates AssemblyReferences between the
//       assemblies being rewritten. Needed because Unity binds plugin MonoScripts by the
//       assembly's *internal* name: a plugin called "Assembly-CSharp" collides with the
//       assembly Unity generates itself and every script in it fails to bind.
//   stub --out <file.dll> --assembly <name> --type <Namespace.Type> --method <Name>
//       Emits a minimal mscorlib-only assembly (used for Rewired_Windows).
//   trim <in.dll> <out.dll> [--first N] [--skip N]
//       Keeps a prefix/suffix of the top-level types and drops the rest. Debug tool for the
//       Mono AOT crash bisection; it is not used by the pipeline stages.
//   info <assembly.dll>
//       Prints assembly name, references and type count.
//   redirect-field-get <in.dll> <out.dll> --method Type::Name --field name --then Type::Getter
//       Replace `this.<field>` loads with a chain of property getters. Used to drop the
//       asset -> scene reference in `NameMonstersAction.gameObject`, which makes Unity's build
//       dependency walker loop forever.
//   ret-concat <in.dll> <out.dll> --prefix <string> --method Type::Name [--method ...]
//       Replace each instance `string Method(string)` body with `prefix + arg`. Used to route
//       SaveGameManager's save paths to the Vita's writable data partition.
//   set-call-bool <in.dll> <out.dll> --method Type::Name [--method ...] --call Type::Name --value true
//       Replace the constant boolean argument of a call, e.g. `UIOpeningAnim.Close(false)` ->
//       `Close(true)`, so a closed menu panel is deactivated instead of left alive off-screen.
//   append-deactivate <in.dll> <out.dll> --method Type::Name [--method ...]
//       Append `this.gameObject.SetActive(false)` before the final `ret`. Used for screens that
//       close by tweening off-screen without ever deactivating (the pre-combat overlay).
//   append-helper-call <in.dll> <out.dll> --method Type::Name --field FieldName
//                     --helper <helper.dll> --helper-type Namespace.Type --helper-method Name
//                     [--position start|end]
//       Insert `Helper.Method(this.FieldName)` at the start (default) or before the final `ret`.
//       The helper lives in another assembly (MS.Vita.Boot), so its reference is imported with
//       the target module. Used for MS-202: clear menu preview particles at the start of
//       UIOpeningAnim.Close and resume them at the end of UIOpeningAnim.Open.
//
// Exit code 0 on success, 1 on error.
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace MsVita.Rewriter;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("usage: msrewriter <rename|stub|trim|info> ...");
            return 1;
        }

        try
        {
            switch (args[0])
            {
                case "rename":
                    return Rename(args.Skip(1).ToArray());
                case "stub":
                    return Stub(args.Skip(1).ToArray());
                case "trim":
                    return Trim(args.Skip(1).ToArray());
                case "drop-types":
                    return DropTypes(args.Skip(1).ToArray());
                case "blank":
                    return Blank(args.Skip(1).ToArray());
                case "info":
                    return Info(args.Skip(1).ToArray());
                case "methods":
                    return Methods(args.Skip(1).ToArray());
                case "il":
                    return Il(args.Skip(1).ToArray());
                case "setrefs":
                    return SetRefs(args.Skip(1).ToArray());
                case "resolve":
                    return ResolveCheck(args.Skip(1).ToArray());
                case "vtable-fix":
                    return VtableFix(args.Skip(1).ToArray());
                case "vtable-drop":
                    return VtableDrop(args.Skip(1).ToArray());
                case "normalize-overrides":
                    return NormalizeOverrides(args.Skip(1).ToArray());
                case "seal-abstract":
                    return SealAbstract(args.Skip(1).ToArray());
                case "iface-fix":
                    return IfaceFix(args.Skip(1).ToArray());
                case "retarget-facade":
                    return RetargetFacade(args.Skip(1).ToArray());
                case "type":
                    return TypeInfo(args.Skip(1).ToArray());
                case "deps":
                    return Deps(args.Skip(1).ToArray());
                case "refs-to":
                    return RefsTo(args.Skip(1).ToArray());
                case "field-type":
                    return FieldType(args.Skip(1).ToArray());
                case "redirect-field-get":
                    return RedirectFieldGet(args.Skip(1).ToArray());
                case "find-call":
                    return FindCall(args.Skip(1).ToArray());
                case "method-calls":
                    return MethodCalls(args.Skip(1).ToArray());
                case "ret-concat":
                    return RetConcat(args.Skip(1).ToArray());
                case "options-persist":
                    return OptionsPersist(args.Skip(1).ToArray());
                case "replace-field":
                    return ReplaceField(args.Skip(1).ToArray());
                case "replace-float":
                    return ReplaceFloat(args.Skip(1).ToArray());
                case "replace-gray":
                    return ReplaceGray(args.Skip(1).ToArray());
                case "append-call":
                    return AppendCall(args.Skip(1).ToArray());
                case "append-helper-call":
                    return AppendHelperCall(args.Skip(1).ToArray());
                case "set-call-bool":
                    return SetCallBool(args.Skip(1).ToArray());
                case "set-call-float":
                    return SetCallFloat(args.Skip(1).ToArray());
                case "replace-call-bool":
                    return ReplaceCallBool(args.Skip(1).ToArray());
                case "append-deactivate":
                    return AppendDeactivate(args.Skip(1).ToArray());
                case "guard":
                    return Guard(args.Skip(1).ToArray());
                case "method-return":
                    return MethodReturn(args.Skip(1).ToArray());
                case "skip-option-rows":
                    return SkipOptionRows(args.Skip(1).ToArray());
                case "options-row-confirm":
                    return OptionsRowConfirm(args.Skip(1).ToArray());
                case "lint-generic-members":
                    return LintGenericMembers(args.Skip(1).ToArray());
                case "guard-horizontal-nav":
                    return GuardHorizontalNav(args.Skip(1).ToArray());
                case "slowdown-restore-on-disable":
                    return SlowDownRestoreOnDisable(args.Skip(1).ToArray());
                case "inject-pinvoke":
                    return InjectPInvoke(args.Skip(1).ToArray());
                case "drop-menu-item":
                    return DropMenuItem(args.Skip(1).ToArray());
                case "replace-int-const":
                    return ReplaceIntConst(args.Skip(1).ToArray());
                case "glyph-log-off":
                    return GlyphLogOff(args.Skip(1).ToArray());
                case "redirect-call":
                    return RedirectCall(args.Skip(1).ToArray());
                default:
                    Console.Error.WriteLine($"unknown command {args[0]}");
                    return 1;
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"ERROR {e.GetType().Name}: {e.Message}");
            return 1;
        }
    }

    /// <summary>
    /// Emit a minimal assembly exposing one static type with one static method returning null.
    ///
    /// This is deliberately written with Cecil rather than a C# compiler: the target project
    /// is a .NET 4.x Unity 2018.2 project, and a `netstandard2.0` assembly is rejected
    /// ("The Assembly netstandard is referenced by ... But the dll is not allowed to be
    /// included or could not be found"). Cecil emits an assembly that references mscorlib
    /// only, with no framework profile to get wrong.
    /// </summary>
    private static int Stub(string[] args)
    {
        // stub --out <file.dll> --assembly <name> --type <Namespace.Type> --method <Name>
        string outPath = null, assemblyName = null, typeName = null, methodName = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--out": outPath = args[++i]; break;
                case "--assembly": assemblyName = args[++i]; break;
                case "--type": typeName = args[++i]; break;
                case "--method": methodName = args[++i]; break;
            }
        }

        if (outPath == null || assemblyName == null || typeName == null || methodName == null)
        {
            Console.Error.WriteLine("usage: msrewriter stub --out <file.dll> --assembly <name> --type <Namespace.Type> --method <Name>");
            return 1;
        }

        int split = typeName.LastIndexOf('.');
        string ns = split > 0 ? typeName[..split] : string.Empty;
        string cls = split > 0 ? typeName[(split + 1)..] : typeName;

        var assembly = AssemblyDefinition.CreateAssembly(
            new AssemblyNameDefinition(assemblyName, new Version(0, 0, 0, 0)),
            assemblyName + ".dll",
            ModuleKind.Dll);

        var module = assembly.MainModule;
        var type = new TypeDefinition(
            ns,
            cls,
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            module.TypeSystem.Object);

        var method = new MethodDefinition(
            methodName,
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            module.TypeSystem.Object);

        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(method);
        module.Types.Add(type);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        assembly.Write(outPath);
        Console.WriteLine($"stub {outPath}: {assemblyName}!{typeName}.{methodName}() -> null");
        return 0;
    }

    /// <summary>
    /// Keep a prefix or suffix of the module's top-level types. Debug aid for bisecting the
    /// mono-xcompiler crash: it is fast to rebuild and the compiler either crashes or it does
    /// not, so the smallest crashing subset names the trigger.
    ///
    /// References to dropped types are left dangling on purpose; Cecil writes them and Mono
    /// resolves (or skips) them at AOT time, which is fine for an experiment.
    /// </summary>
    private static int Trim(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: msrewriter trim <in.dll> <out.dll> [--first N] [--skip N]");
            return 1;
        }

        string inPath = args[0];
        string outPath = args[1];
        int first = -1, skip = 0;
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--first": first = int.Parse(args[++i]); break;
                case "--skip": skip = int.Parse(args[++i]); break;
            }
        }

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        var types = module.Types.ToList();   // [0] is <Module>; always kept
        int removed = 0;
        for (int i = types.Count - 1; i >= 1; i--)
        {
            bool keep = true;
            if (first >= 0 && i > first) keep = false;
            if (i <= skip) keep = false;
            if (!keep)
            {
                module.Types.Remove(types[i]);
                removed++;
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"trim {Path.GetFileName(inPath)} -> {Path.GetFileName(outPath)}: " +
                          $"kept={types.Count - removed - 1} removed={removed} (top-level, excl. <Module>)");
        return 0;
    }

    /// <summary>
    /// Remove named top-level types, with the same "leave dangling references" contract as
    /// `trim`. The Rewired compatibility shim replaces Rewired_Core wholesale, so the vendored
    /// Rewired integration that ships inside Assembly-CSharp (input manager, controller
    /// templates, user-data stores, UnityUI module) would otherwise force the shim to
    /// reproduce every virtual and interface those types override. The POC only builds the
    /// title scene, which uses none of them.
    ///
    /// Names are exact (`--name`) or namespace/type prefixes (`--prefix`); nested types go
    /// with their declaring type.
    /// </summary>
    private static int DropTypes(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: msrewriter drop-types <in.dll> <out.dll> --name X [--prefix N]");
            return 1;
        }

        string inPath = args[0];
        string outPath = args[1];
        var names = new HashSet<string>(StringComparer.Ordinal);
        var prefixes = new List<string>();
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--name": names.Add(args[++i]); break;
                case "--prefix": prefixes.Add(args[++i]); break;
            }
        }

        if (names.Count == 0 && prefixes.Count == 0)
        {
            Console.Error.WriteLine("drop-types: nothing to drop (pass --name or --prefix)");
            return 1;
        }

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        var doomed = module.Types
            .Where(t => t.Name != "<Module>")
            .Where(t => names.Contains(t.FullName) || prefixes.Any(p => t.FullName.StartsWith(p, StringComparison.Ordinal)))
            .ToList();

        foreach (var type in doomed) module.Types.Remove(type);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"drop-types {Path.GetFileName(inPath)} -> {Path.GetFileName(outPath)}: removed={doomed.Count}");
        foreach (var type in doomed) Console.WriteLine($"  - {type.FullName}");
        return 0;
    }

    /// <summary>
    /// Blank method bodies while keeping every type, field, attribute and reference intact.
    /// Used to tell a code-generation crash apart from a metadata-loading crash, and then to
    /// bisect the offending method. A blanked body is `ldnull; throw`, which is valid IL for
    /// any return type and needs no new references.
    /// </summary>
    private static int Blank(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: msrewriter blank <in.dll> <out.dll> [--first N]");
            return 1;
        }

        string inPath = args[0];
        string outPath = args[1];
        int first = 0, only = -1, typesFirst = int.MaxValue;
        var typePrefixes = new List<string>();
        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] == "--first") first = int.Parse(args[++i]);
            else if (args[i] == "--only") only = int.Parse(args[++i]);
            else if (args[i] == "--types-first") typesFirst = int.Parse(args[++i]);
            else if (args[i] == "--type-prefix") typePrefixes.Add(args[++i]);
        }

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        int total = 0, blanked = 0;
        int typeIndex = 0;
        foreach (var type in module.Types)
        {
            if (type.Name == "<Module>") continue;
            typeIndex++;
            bool prefixMatch = false;
            foreach (var prefix in typePrefixes)
            {
                if (type.FullName.StartsWith(prefix, StringComparison.Ordinal)) { prefixMatch = true; break; }
            }
            foreach (var method in TypeMethods(type))
            {
                total++;
                bool blank;
                if (only >= 0) blank = total == only;
                else if (typePrefixes.Count > 0) blank = prefixMatch;
                else if (typesFirst != int.MaxValue) blank = typeIndex > typesFirst;
                else blank = total > first;
                if (blank) { BlankBody(method); blanked++; }
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"blank {Path.GetFileName(inPath)} -> {Path.GetFileName(outPath)}: " +
                          $"kept={total - blanked} blanked={blanked} of {total} method(s)");
        return 0;
    }

    private static IEnumerable<MethodDefinition> AllMethods(ModuleDefinition module)
    {
        foreach (var type in module.Types)
        {
            foreach (var method in TypeMethods(type))
            {
                yield return method;
            }
        }
    }

    private static IEnumerable<MethodDefinition> TypeMethods(TypeDefinition type)
    {
        foreach (var method in type.Methods)
        {
            yield return method;
        }
        foreach (var nested in type.NestedTypes)
        {
            foreach (var method in TypeMethods(nested))
            {
                yield return method;
            }
        }
    }

    private static IEnumerable<TypeDefinition> AllTypes(IEnumerable<TypeDefinition> types)
    {
        foreach (var type in types)
        {
            yield return type;
            foreach (var nested in AllTypes(type.NestedTypes))
            {
                yield return nested;
            }
        }
    }

    private static void BlankBody(MethodDefinition method)
    {
        if (!method.HasBody || method.IsAbstract || method.IsPInvokeImpl || method.IsRuntime)
        {
            return;
        }
        var body = new MethodBody(method);
        body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        body.Instructions.Add(Instruction.Create(OpCodes.Throw));
        method.Body = body;
    }

    /// <summary>
    /// List every method in the same walk order `blank` uses (top-level types, then nested),
    /// with the index used by `--first`. Diagnostic aid for the AOT bisection.
    /// </summary>
    private static int Methods(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("usage: msrewriter methods <assembly.dll> [--from N] [--count M]");
            return 1;
        }

        int from = 1, count = int.MaxValue;
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] == "--from") from = int.Parse(args[++i]);
            else if (args[i] == "--count") count = int.Parse(args[++i]);
        }

        using var module = ModuleDefinition.ReadModule(args[0]);
        int index = 0, shown = 0;
        foreach (var method in AllMethods(module))
        {
            index++;
            if (index < from || shown >= count) continue;
            int il = method.HasBody ? method.Body.Instructions.Count : -1;
            Console.WriteLine($"{index}\t{method.DeclaringType.FullName}\t{method.Name}\til={il}\tattrs={method.Attributes}");
            shown++;
        }

        return 0;
    }

    /// <summary>
    /// Dump the IL of one method: `il <assembly.dll> <Declaring.Type/Full.Name> <method>`.
    /// </summary>
    private static int Il(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("usage: msrewriter il <assembly.dll> <type> <method> [--all]");
            return 1;
        }

        bool all = args.Contains("--all");
        using var module = ModuleDefinition.ReadModule(args[0]);
        var type = module.GetType(args[1]);
        if (type == null)
        {
            Console.Error.WriteLine($"type not found: {args[1]}");
            return 1;
        }

        int found = 0;
        foreach (var method in TypeMethods(type))
        {
            if (!all && method.Name != args[2]) continue;
            found++;
            Console.WriteLine($"// {method.DeclaringType.FullName}::{method.Name} -> {method.ReturnType}");
            if (!method.HasBody)
            {
                Console.WriteLine("// no body");
                continue;
            }
            foreach (var v in method.Body.Variables)
            {
                Console.WriteLine($"// local {v.Index}: {v.VariableType}");
            }
            foreach (var ins in method.Body.Instructions)
            {
                Console.WriteLine($"  {ins.Offset:D4} {ins.OpCode,-12} {ins.Operand}");
            }
        }

        if (found == 0)
        {
            Console.Error.WriteLine("method not found");
            return 1;
        }
        return 0;
    }

    /// <summary>
    /// Rewrite AssemblyReference versions: `setrefs <in.dll> <out.dll> Name=Version ...`.
    /// The PSP2 Mono profile ships mscorlib 2.0.0.0 while 2018.4-era assemblies reference
    /// 4.0.0.0; this pins references to the versions the target profile actually has.
    /// </summary>
    private static int SetRefs(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("usage: msrewriter setrefs <in.dll> <out.dll> <Name=Version>...");
            return 1;
        }

        string inPath = args[0], outPath = args[1];
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 2; i < args.Length; i++)
        {
            var parts = args[i].Split('=', 2);
            if (parts.Length == 2) map[parts[0]] = parts[1];
        }

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        int changed = 0;
        foreach (var reference in module.AssemblyReferences)
        {
            if (map.TryGetValue(reference.Name, out var version))
            {
                Console.WriteLine($"{reference.Name}: {reference.Version} -> {version}");
                reference.Version = new Version(version);
                changed++;
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"setrefs {Path.GetFileName(inPath)} -> {Path.GetFileName(outPath)}: {changed} reference(s) retargeted");
        return 0;
    }

    /// <summary>
    /// Check every TypeReference in an assembly against a set of search paths and report the
    /// ones that do not resolve. `resolve <assembly.dll> [--path DIR]...`
    ///
    /// This is how a "missing type in the target profile" is told apart from a compiler bug:
    /// mono's AOT loader dereferences a null MonoClass when a referenced type cannot be
    /// resolved, which is what the mono-xcompiler page fault looks like.
    /// </summary>
    private static int ResolveCheck(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("usage: msrewriter resolve <assembly.dll> [--path DIR]...");
            return 1;
        }

        string inPath = args[0];
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(inPath))!);
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] == "--path") resolver.AddSearchDirectory(args[++i]);
        }

        using var module = ModuleDefinition.ReadModule(inPath,
            new ReaderParameters { AssemblyResolver = resolver, InMemory = true });

        int total = 0, bad = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var typeRef in module.GetTypeReferences())
        {
            string key = typeRef.Scope + "|" + typeRef.FullName;
            if (!seen.Add(key)) continue;
            total++;
            try
            {
                var def = typeRef.Resolve();
                if (def == null)
                {
                    bad++;
                    Console.WriteLine($"UNRESOLVED {typeRef.FullName} (scope={typeRef.Scope}) -> null");
                }
            }
            catch (Exception e)
            {
                bad++;
                Console.WriteLine($"UNRESOLVED {typeRef.FullName} (scope={typeRef.Scope}) -> {e.GetType().Name}: {e.Message}");
            }
        }

        Console.WriteLine($"resolve {Path.GetFileName(inPath)}: {total} distinct type reference(s), {bad} unresolved");

        if (args.Length > 0 && args.Contains("--members"))
        {
            int mTotal = 0, mBad = 0;
            foreach (var member in module.GetMemberReferences())
            {
                mTotal++;
                try
                {
                    var def = member.Resolve();
                    if (def == null)
                    {
                        mBad++;
                        Console.WriteLine($"UNRESOLVED-MEMBER {member.DeclaringType.FullName}::{member.Name}");
                    }
                }
                catch (Exception e)
                {
                    mBad++;
                    Console.WriteLine($"UNRESOLVED-MEMBER {member.DeclaringType.FullName}::{member.Name} -> " +
                                      $"{e.GetType().Name}: {e.Message}");
                }
            }
            Console.WriteLine($"resolve members {Path.GetFileName(inPath)}: {mTotal} member reference(s), {mBad} unresolved");
            if (mBad != 0) return 2;
        }

        return bad == 0 ? 0 : 2;
    }

    /// <summary>
    /// Work around the IL2CPP 2018.2 VTable collision in obfuscated Rewired code.
    ///
    /// il2cpp.exe aborts with
    ///   "The base method ...::jlQWW...() is implemented both by ...::jlQWW...() and by
    ///    ...::tfEAa....get_jlQWW...()"
    /// because obfuscation left, in every derived class, both a normal override of the abstract
    /// method and an explicit-interface-implementation property getter whose name normalises to
    /// the same method. The getter only forwards to the real override (3 IL instructions), so
    /// renaming the *accessor* is behaviour-preserving: the property keeps its MethodSemantics
    /// link, and the plain override still provides the base slot.
    ///
    /// `vtable-fix <in.dll> <out.dll>` renames exactly those accessors (idempotent).
    /// </summary>
    private static int VtableFix(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: msrewriter vtable-fix <in.dll> <out.dll>");
            return 1;
        }

        string inPath = args[0], outPath = args[1];
        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        int renamed = 0, overridesRemoved = 0, keptInterface = 0;
        foreach (var type in AllTypes(module))
        {
            var names = new HashSet<string>(type.Methods.Select(m => m.Name), StringComparer.Ordinal);

            foreach (var method in type.Methods)
            {
                int dot = method.Name.LastIndexOf('.');
                if (dot <= 0) continue;
                string suffix = method.Name.Substring(dot + 1);
                if (!suffix.StartsWith("get_", StringComparison.Ordinal) &&
                    !suffix.StartsWith("set_", StringComparison.Ordinal)) continue;

                string target = suffix.Substring(suffix.IndexOf('_') + 1);
                if (!names.Contains(target)) continue;

                MethodReference ov = null;
                foreach (var o in method.Overrides)
                {
                    if (o.Name == target) { ov = o; break; }
                }
                if (ov == null) continue;

                // Only the *class* override is the obfuscation bug. A MethodImpl that maps an
                // explicit implementation onto an *interface* method is the only thing that
                // makes that interface member implemented — removing it breaks the build.
                bool isInterface = false;
                try { isInterface = ov.DeclaringType.Resolve()?.IsInterface ?? false; }
                catch { isInterface = false; }
                if (isInterface) { keptInterface++; continue; }

                Console.WriteLine($"vtable-fix {type.FullName}: {method.Name} -> " +
                                  $"{method.Name}_msVita; removed duplicate MethodImpl -> " +
                                  $"{ov.DeclaringType}::{ov.Name}");
                method.Overrides.Remove(ov);
                method.Name = method.Name + "_msVita";
                method.IsNewSlot = true;
                overridesRemoved++;
                renamed++;
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"vtable-fix {Path.GetFileName(inPath)} -> {Path.GetFileName(outPath)}: " +
                          $"{renamed} class-override accessor(s) rewritten, " +
                          $"{keptInterface} interface implementation(s) left alone");
        return 0;
    }

    private static IEnumerable<TypeDefinition> AllTypes(ModuleDefinition module)
    {
        foreach (var type in module.Types)
        {
            foreach (var nested in WalkType(type))
            {
                yield return nested;
            }
        }
    }

    private static IEnumerable<TypeDefinition> WalkType(TypeDefinition type)
    {
        yield return type;
        foreach (var nested in type.NestedTypes)
        {
            foreach (var inner in WalkType(nested))
            {
                yield return inner;
            }
        }
    }

    /// <summary>
    /// Dump one type's shape: `type <assembly.dll> <Full.Type.Name>`.
    /// </summary>
    /// <summary>
    /// Drop-in alternative to `vtable-fix`: delete the duplicated property and its forwarding
    /// getter outright instead of unmapping the MethodImpl row. The plain override stays and
    /// still owns the vtable slot, and no orphan virtual method is left for IL2CPP to trip on.
    /// </summary>
    private static int VtableDrop(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: msrewriter vtable-drop <in.dll> <out.dll>");
            return 1;
        }

        string inPath = args[0], outPath = args[1];
        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        int dropped = 0, keptInterface = 0;
        foreach (var type in AllTypes(module))
        {
            var names = new HashSet<string>(type.Methods.Select(m => m.Name), StringComparer.Ordinal);
            var doomed = new List<MethodDefinition>();
            foreach (var method in type.Methods)
            {
                int dot = method.Name.LastIndexOf('.');
                if (dot <= 0) continue;
                string suffix = method.Name.Substring(dot + 1);
                if (!suffix.StartsWith("get_", StringComparison.Ordinal) &&
                    !suffix.StartsWith("set_", StringComparison.Ordinal)) continue;
                string target = suffix.Substring(suffix.IndexOf('_') + 1);
                if (!names.Contains(target)) continue;

                MethodReference ov = null;
                foreach (var o in method.Overrides)
                {
                    if (o.Name == target) { ov = o; break; }
                }
                if (ov == null) continue;

                bool isInterface = false;
                try { isInterface = ov.DeclaringType.Resolve()?.IsInterface ?? false; }
                catch { isInterface = false; }
                if (isInterface) { keptInterface++; continue; }
                doomed.Add(method);
            }

            foreach (var method in doomed)
            {
                foreach (var property in type.Properties.ToList())
                {
                    if (property.GetMethod == method || property.SetMethod == method)
                    {
                        Console.WriteLine($"vtable-drop {type.FullName}: property {property.Name}");
                        type.Properties.Remove(property);
                    }
                }
                Console.WriteLine($"vtable-drop {type.FullName}: method {method.Name} (forwarder)");
                type.Methods.Remove(method);
                dropped++;
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"vtable-drop {Path.GetFileName(inPath)} -> {Path.GetFileName(outPath)}: " +
                          $"{dropped} duplicate forwarder(s) dropped, {keptInterface} interface implementation(s) left alone");
        return 0;
    }

    /// <summary>
    /// Give a default body to abstract class methods that nothing in the assembly implements.
    ///
    /// Rewired's obfuscator renamed some property getters (`get_Foo` -> `Foo`), so an abstract
    /// `get_Foo` can survive with its implementation now called something else entirely. A
    /// sealed subclass then has an unfillable vtable slot and IL2CPP aborts with
    /// "Invalid method 'null' found in vtable for X". Sealing such methods with a default body
    /// keeps the slot resolvable; they can never be called meaningfully anyway.
    /// </summary>
    private static int SealAbstract(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: msrewriter seal-abstract <in.dll> <out.dll>");
            return 1;
        }

        string inPath = args[0], outPath = args[1];
        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });

        // A slot only has to be fillable for a *non-abstract* type. Seal an abstract method
        // when some concrete subclass inherits it without an implementation anywhere on its
        // chain - that is exactly the case IL2CPP rejects with a null vtable slot.
        var types = AllTypes(module).ToList();

        List<TypeDefinition> ChainTo(TypeDefinition type, string ancestor)
        {
            var chain = new List<TypeDefinition>();
            for (var t = type; t != null;)
            {
                chain.Add(t);
                if (t.FullName == ancestor) return chain;
                TypeDefinition resolved = null;
                try { resolved = t.BaseType?.Resolve(); } catch { }
                t = resolved;
            }
            return null;
        }

        bool ImplementedBelow(TypeDefinition concrete, TypeDefinition declaring, string sig)
        {
            var chain = ChainTo(concrete, declaring.FullName);
            if (chain == null) return true;   // not a subclass, not our business
            // chain[0] is the concrete type, last is `declaring` itself
            for (int i = 0; i < chain.Count - 1; i++)
            {
                foreach (var m in chain[i].Methods)
                {
                    if (Signature(m) == sig) return true;
                }
            }
            return false;
        }

        int sealedCount = 0;
        foreach (var type in types)
        {
            if (type.IsInterface) continue;
            foreach (var m in type.Methods)
            {
                if (!m.IsAbstract) continue;
                string sig = Signature(m);
                bool needed = false;
                foreach (var concrete in types)
                {
                    if (concrete.IsAbstract || concrete.IsInterface) continue;
                    if (concrete.FullName == type.FullName) continue;
                    if (ChainTo(concrete, type.FullName) == null) continue;
                    if (!ImplementedBelow(concrete, type, sig)) { needed = true; break; }
                }
                if (!needed) continue;

                Console.WriteLine($"seal-abstract {type.FullName}::{m.Name}{SigText(m)} " +
                                  "(concrete subclass has no implementation)");
                // Keep the slot: an abstract method made non-virtual disappears from the
                // vtable, which turns an "unimplemented abstract" into a *null* vtable slot
                // ("Invalid method 'null' found in vtable"). Give it a default body but leave
                // it virtual and newslot so callers dispatch to something valid.
                m.IsAbstract = false;
                m.IsVirtual = true;
                m.IsNewSlot = true;
                m.IsFinal = false;
                var body = new MethodBody(m);
                body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
                body.Instructions.Add(Instruction.Create(OpCodes.Throw));
                m.Body = body;
                sealedCount++;
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"seal-abstract {Path.GetFileName(inPath)} -> {Path.GetFileName(outPath)}: " +
                          $"{sealedCount} unimplemented abstract method(s) sealed");
        return 0;
    }

    private static string Signature(MethodDefinition m)
    {
        var sb = new StringBuilder();
        sb.Append(m.Name).Append('(');
        for (int i = 0; i < m.Parameters.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(m.Parameters[i].ParameterType.FullName);
        }
        sb.Append("):").Append(m.ReturnType.FullName);
        return sb.ToString();
    }

    private static string SigText(MethodDefinition m)
    {
        var sb = new StringBuilder("(");
        for (int i = 0; i < m.Parameters.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(m.Parameters[i].ParameterType.Name);
        }
        sb.Append(')');
        return sb.ToString();
    }

    /// <summary>
    /// Repair interface implementations lost to obfuscation.
    ///
    /// Rewired's obfuscator renamed explicit interface implementations so that a public
    /// interface method (`IControllerTemplateElement.get_exists`) is only implemented via a
    /// renamed twin interface (`ControllerTemplate/zGbnKpr....get_exists`). IL2CPP then aborts
    /// with "Interface X method Y not implemented on non-abstract class Z".
    ///
    /// For every type that declares an interface, this adds the missing link: find a method on
    /// the type's chain whose last dotted segment equals the interface method's name (same
    /// parameter list) and register it as the implementation.
    /// </summary>
    private static int IfaceFix(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: msrewriter iface-fix <in.dll> <out.dll>");
            return 1;
        }

        string inPath = args[0], outPath = args[1];
        var resolver = BuildResolver(inPath, args);
        using var module = ModuleDefinition.ReadModule(inPath,
            new ReaderParameters { AssemblyResolver = resolver, InMemory = true });
        int added = 0, unresolved = 0;

        // Attach the MethodImpl where IL2CPP evaluates it: on the concrete type itself. A
        // mapping declared on an abstract ancestor is not picked up when a sealed subclass's
        // vtable is built, which is the "not implemented on non-abstract class" failure.
        foreach (var type in AllTypes(module).ToList())
        {
            if (type.IsInterface || type.IsAbstract) continue;
            foreach (var iface in AllInterfacesOf(type))
            {
                foreach (var im in AllInterfaceMethods(iface))
                {
                    if (HasImplementation(type, im))
                {
                    if (Environment.GetEnvironmentVariable("MS_IFACE_DEBUG") != null)
                        Console.WriteLine($"  has-impl {type.FullName} :: {iface.FullName}::{im.Name}");
                    continue;
                }
                    var candidate = FindByName(type, im);
                    if (candidate == null)
                    {
                        Console.WriteLine($"iface-fix {type.FullName}: no implementation for " +
                                          $"{iface.FullName}::{im.Name} (left as is)");
                        unresolved++;
                        continue;
                    }
                    try
                    {
                        AddForwarder(module, type, im, candidate);
                        Console.WriteLine($"iface-fix {type.FullName}: {iface.FullName}::{im.Name} " +
                                          $"<- {candidate.DeclaringType.FullName}::{candidate.Name} (forwarder)");
                        added++;
                    }
                    catch (Exception e)
                    {
                        Console.WriteLine($"iface-fix {type.FullName}: could not forward " +
                                          $"{iface.FullName}::{im.Name}: {e.GetType().Name}: {e.Message}");
                        unresolved++;
                    }
                }
            }
        }

        // Resolving through Cecil's default resolver can pick up the running .NET runtime's
        // System.Private.CoreLib. Every imported type is a BCL type that the Unity profile has
        // in mscorlib, so fold that reference back onto the module's existing mscorlib identity
        // (Unity refuses a plugin that references System.Private.CoreLib at all).
        var mscorlib = module.AssemblyReferences.FirstOrDefault(r => r.Name == "mscorlib");
        int folded = 0;
        foreach (var reference in module.AssemblyReferences.ToList())
        {
            if (reference.Name != "System.Private.CoreLib" && reference.Name != "netstandard") continue;
            Console.WriteLine($"iface-fix: folding reference {reference.Name} {reference.Version} onto mscorlib");
            if (mscorlib != null)
            {
                reference.Name = mscorlib.Name;
                reference.Version = mscorlib.Version;
                reference.PublicKeyToken = mscorlib.PublicKeyToken;
                reference.Culture = mscorlib.Culture;
            }
            else
            {
                reference.Name = "mscorlib";
                reference.Version = new Version(2, 0, 0, 0);
            }
            // Re-point everything that used the folded reference at the canonical mscorlib and
            // drop the now-unused duplicate row, so the metadata has exactly one mscorlib.
            if (mscorlib != null && reference != mscorlib)
            {
                foreach (var typeRef in module.GetTypeReferences().ToList())
                {
                    if (typeRef.Scope == reference) typeRef.Scope = mscorlib;
                }
                module.AssemblyReferences.Remove(reference);
            }
            folded++;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"iface-fix {Path.GetFileName(inPath)} -> {Path.GetFileName(outPath)}: " +
                          $"{added} interface implementation(s) linked, {unresolved} unresolved, " +
                          $"{folded} runtime reference(s) folded");
        return added > 0 || unresolved == 0 ? 0 : 0;
    }

    /// <summary>
    /// Emit, on `type`, a real override with the interface member's name that forwards to
    /// `target`. Cecil cannot create a MethodImpl row whose body method lives on a base type,
    /// and IL2CPP only evaluates mappings declared on the concrete type, so a forwarding
    /// override is the portable way to restore the missing implementation.
    /// </summary>
    private static void AddForwarder(ModuleDefinition module, TypeDefinition type,
                                     MethodDefinition ifaceMethod, MethodDefinition target)
    {
        if (ifaceMethod.DeclaringType == null) throw new InvalidOperationException("no declaring type");
        if (ifaceMethod.HasGenericParameters) throw new InvalidOperationException("generic method");
        if (ifaceMethod.DeclaringType.HasGenericParameters)
            throw new InvalidOperationException("generic interface");
        var attributes = MethodAttributes.Public | MethodAttributes.Virtual |
                         MethodAttributes.Final | MethodAttributes.HideBySig;
        if (ifaceMethod.IsSpecialName) attributes |= MethodAttributes.SpecialName;

        var method = new MethodDefinition(ifaceMethod.Name, attributes,
                                          module.ImportReference(ifaceMethod.ReturnType));
        // A normal C# interface implementation is `virtual final newslot`; without newslot
        // IL2CPP treats it as a class override and looks for a base slot that is not there.
        method.IsNewSlot = true;

        var il = method.Body.Instructions;
        il.Add(Instruction.Create(OpCodes.Ldarg_0));
        for (int i = 0; i < ifaceMethod.Parameters.Count; i++)
        {
            var parameter = ifaceMethod.Parameters[i];
            method.Parameters.Add(new ParameterDefinition(module.ImportReference(parameter.ParameterType)));
            il.Add(Instruction.Create(OpCodes.Ldarg, method.Parameters[i]));
        }

        var call = module.ImportReference(target);
        il.Add(Instruction.Create(target.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, call));
        il.Add(Instruction.Create(OpCodes.Ret));

        type.Methods.Add(method);
    }

    /// <summary>
    /// Resolver that searches the assembly's own folder plus any `--path` directories, so
    /// UnityEngine interfaces and the Mono profile resolve instead of silently failing.
    /// </summary>
    private static DefaultAssemblyResolver BuildResolver(string modulePath, string[] args)
    {
        var resolver = new DefaultAssemblyResolver();
        var dir = Path.GetDirectoryName(Path.GetFullPath(modulePath));
        if (!string.IsNullOrEmpty(dir)) resolver.AddSearchDirectory(dir);
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--path" && i + 1 < args.Length)
            {
                resolver.AddSearchDirectory(args[++i]);
            }
        }
        return resolver;
    }

    private static IEnumerable<TypeDefinition> AllInterfacesOf(TypeDefinition type)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<TypeDefinition>();
        for (var t = type; t != null && !t.IsInterface;)
        {
            foreach (var impl in t.Interfaces)
            {
                TypeDefinition iface = null;
                try { iface = impl.InterfaceType.Resolve(); }
                catch (Exception e) { if (Environment.GetEnvironmentVariable("MS_IFACE_DEBUG") != null) Console.WriteLine($"  resolve-fail {type.FullName}: {impl.InterfaceType} :: {e.GetType().Name}"); }
                if (iface == null) { if (Environment.GetEnvironmentVariable("MS_IFACE_DEBUG") != null) Console.WriteLine($"  resolve-null {type.FullName}: {impl.InterfaceType}"); continue; }
                if (Environment.GetEnvironmentVariable("MS_IFACE_DEBUG") != null) Console.WriteLine($"  iface {type.FullName} -> {iface.FullName} methods={iface.Methods.Count} ifaces={iface.Interfaces.Count}");
                foreach (var found in FlattenInterface(iface))
                {
                    if (seen.Add(found.FullName)) result.Add(found);
                }
            }
            TypeDefinition parent = null;
            try { parent = t.BaseType?.Resolve(); } catch { }
            t = parent;
        }
        return result;
    }

    private static IEnumerable<TypeDefinition> FlattenInterface(TypeDefinition iface)
    {
        yield return iface;
        foreach (var impl in iface.Interfaces)
        {
            TypeDefinition parent = null;
            try { parent = impl.InterfaceType.Resolve(); } catch { }
            if (parent == null) continue;
            foreach (var found in FlattenInterface(parent)) yield return found;
        }
    }

    private static IEnumerable<MethodDefinition> AllInterfaceMethods(TypeDefinition iface)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in iface.Methods)
        {
            if (seen.Add(m.FullName)) yield return m;
        }
        foreach (var impl in iface.Interfaces)
        {
            TypeDefinition parent = null;
            try { parent = impl.InterfaceType.Resolve(); } catch { }
            if (parent == null) continue;
            foreach (var m in AllInterfaceMethods(parent))
            {
                if (seen.Add(m.FullName)) yield return m;
            }
        }
    }

    private static bool HasImplementation(TypeDefinition type, MethodDefinition im)
    {
        string shortName = ShortName(im.Name);
        for (var t = type; t != null && !t.IsInterface;)
        {
            foreach (var m in t.Methods)
            {
                // A dotted ("explicit interface implementation") method with a MethodImpl row
                // is what the CLR understands, but IL2CPP's vtable builder fails to pair it
                // with the interface when the declaration resolves through Unity's facade
                // assemblies. Treat only plainly-named methods as sufficient, so a forwarding
                // implicit implementation is emitted alongside.
                if (m.Overrides.Any(o => o.Name == im.Name &&
                                         InterfaceDefName(o.DeclaringType) == im.DeclaringType.FullName))
                {
                    return true;
                }
                // A plain (non-dotted) public virtual method with the same name and arguments
                // is the implicit implementation.
                if (m.Name == im.Name && m.IsVirtual && m.IsPublic && SameParams(m, im))
                {
                    return true;
                }
            }
            TypeDefinition parent = null;
            try { parent = t.BaseType?.Resolve(); } catch { }
            t = parent;
        }
        return false;
    }

    private static MethodDefinition FindByName(TypeDefinition type, MethodDefinition im)
    {
        string shortName = ShortName(im.Name);
        for (var t = type; t != null && !t.IsInterface;)
        {
            foreach (var m in t.Methods)
            {
                if (ShortName(m.Name) == shortName && SameParams(m, im) && m.HasBody)
                {
                    return m;
                }
            }
            TypeDefinition parent = null;
            try { parent = t.BaseType?.Resolve(); } catch { }
            t = parent;
        }
        return null;
    }

    private static string InterfaceDefName(TypeReference type)
    {
        if (type is GenericInstanceType generic) return generic.ElementType.FullName;
        return type.FullName;
    }

    private static string ShortName(string name)
    {
        int dot = name.LastIndexOf('.');
        return dot >= 0 ? name.Substring(dot + 1) : name;
    }

    private static bool SameParams(MethodDefinition a, MethodDefinition b)
    {
        if (a.Parameters.Count != b.Parameters.Count) return false;
        for (int i = 0; i < a.Parameters.Count; i++)
        {
            if (a.Parameters[i].ParameterType.FullName != b.Parameters[i].ParameterType.FullName)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Normalise obfuscator-produced class MethodImpl rows.
    ///
    /// The obfuscator turned ordinary overrides into explicit MethodImpl rows with dotted
    /// names (`BaseType.get_exists`). IL2CPP's VTableBuilder iterates those rows and looks each
    /// declaration up in the slot map, which throws KeyNotFoundException for the rows whose
    /// declaration is not a real vtable entry. Interface rows are legitimate and are kept.
    ///
    /// For every class-method row: drop the row, and rename the method to the base method's
    /// short name when that name exists on the base chain (so it stays an implicit override);
    /// otherwise mark it `newslot` so it is a plain virtual method with its own slot.
    /// </summary>
    private static int NormalizeOverrides(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: msrewriter normalize-overrides <in.dll> <out.dll>");
            return 1;
        }

        string inPath = args[0], outPath = args[1];
        var resolver = BuildResolver(inPath, args);
        using var module = ModuleDefinition.ReadModule(inPath,
            new ReaderParameters { AssemblyResolver = resolver, InMemory = true });
        int rows = 0, renamed = 0, newslot = 0, unresolved = 0;

        foreach (var type in AllTypes(module))
        {
            if (type.IsInterface) continue;
            var methodNames = new HashSet<string>(type.Methods.Select(m => m.Name), StringComparer.Ordinal);
            foreach (var method in type.Methods)
            {
                if (method.Overrides.Count == 0) continue;
                foreach (var declaration in method.Overrides.ToList())
                {
                    TypeDefinition declarationType = null;
                    try { declarationType = declaration.DeclaringType.Resolve(); } catch { }
                    if (declarationType == null)
                    {
                        // Cannot tell whether this is an interface mapping; never drop blind.
                        unresolved++;
                        continue;
                    }
                    if (declarationType.IsInterface) continue;

                    Console.WriteLine($"normalize-overrides {type.FullName}: drop MethodImpl " +
                                      $"{method.Name} -> {declaration.DeclaringType}::{declaration.Name}");
                    method.Overrides.Remove(declaration);
                    rows++;

                    string shortName = ShortName(method.Name);
                    if (shortName != method.Name && !methodNames.Contains(shortName) &&
                        BaseHasMethod(type, shortName, method))
                    {
                        Console.WriteLine($"  rename {method.Name} -> {shortName} (implicit override)");
                        method.Name = shortName;
                        methodNames.Add(shortName);
                        renamed++;
                    }
                    else if (method.IsVirtual)
                    {
                        method.IsNewSlot = true;
                        newslot++;
                    }
                }
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"normalize-overrides {Path.GetFileName(inPath)} -> {Path.GetFileName(outPath)}: " +
                          $"{rows} class MethodImpl row(s) dropped, {renamed} renamed, {newslot} marked newslot, " +
                          $"{unresolved} left (declaration not resolvable)");
        return 0;
    }

    private static bool BaseHasMethod(TypeDefinition type, string name, MethodDefinition signature)
    {
        for (var t = type.BaseType; t != null;)
        {
            TypeDefinition resolved = null;
            try { resolved = t.Resolve(); } catch { }
            if (resolved == null) return false;
            foreach (var m in resolved.Methods)
            {
                if (m.Name == name && SameParams(m, signature)) return true;
            }
            t = resolved.BaseType;
        }
        return false;
    }

    /// <summary>
    /// Re-scope TypeReferences from a facade assembly to the module that really defines them.
    ///
    /// Rewired_Core was compiled against `UnityEngine.dll` (the facade), so every type ref has
    /// scope `UnityEngine`. UnityLinker/IL2CPP rewrite the interface lists but not always the
    /// MethodImpl declarations, which is what produces
    ///   "Interface UnityEngine.ISerializationCallbackReceiver method ... not implemented on
    ///    non-abstract class Rewired.ControllerSetSelector".
    /// Doing the retarget ourselves makes both sides agree before the linker runs.
    ///
    ///   retarget-facade [in.dll] [out.dll] --from UnityEngine --to UnityEngine.CoreModule --path DIR
    /// </summary>
    private static int RetargetFacade(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: msrewriter retarget-facade [in.dll] [out.dll] --from A --to B --path DIR");
            return 1;
        }

        string inPath = args[0], outPath = args[1];
        string from = "UnityEngine", to = "UnityEngine.CoreModule";
        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] == "--from") from = args[++i];
            else if (args[i] == "--to") to = args[++i];
        }

        var resolver = BuildResolver(inPath, args);
        using var module = ModuleDefinition.ReadModule(inPath,
            new ReaderParameters { AssemblyResolver = resolver, InMemory = true });

        AssemblyDefinition targetAssembly = null;
        try { targetAssembly = resolver.Resolve(AssemblyNameReference.Parse(to)); }
        catch { }
        if (targetAssembly == null)
        {
            Console.Error.WriteLine($"cannot resolve target assembly {to}");
            return 1;
        }

        var targetRef = module.AssemblyReferences.FirstOrDefault(r => r.Name == targetAssembly.Name.Name);
        if (targetRef == null)
        {
            targetRef = new AssemblyNameReference(targetAssembly.Name.Name, targetAssembly.Name.Version)
            {
                PublicKeyToken = targetAssembly.Name.PublicKeyToken,
                Culture = targetAssembly.Name.Culture,
            };
            module.AssemblyReferences.Add(targetRef);
        }

        var targetTypes = new HashSet<string>(
            targetAssembly.MainModule.Types.Select(t => t.FullName), StringComparer.Ordinal);

        int moved = 0, kept = 0;
        foreach (var typeRef in module.GetTypeReferences().ToList())
        {
            TypeReference root = typeRef;
            while (root.DeclaringType != null) root = root.DeclaringType;
            if (root.Scope?.Name != from) continue;
            if (!targetTypes.Contains(root.FullName)) { kept++; continue; }
            root.Scope = targetRef;
            moved++;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"retarget-facade {Path.GetFileName(inPath)} -> {Path.GetFileName(outPath)}: " +
                          $"{moved} type reference(s) {from} -> {to}, {kept} left (not in {to})");
        return 0;
    }

    /// <summary>
    /// List everything an assembly uses from another assembly:
    ///   deps <assembly.dll> <scopeAssemblyName>
    /// Prints the referenced types and every member (with signature) plus the AssemblyRef
    /// identity, which is exactly what a replacement shim has to provide.
    /// </summary>
    private static int Deps(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: msrewriter deps <assembly.dll> <scopeName>");
            return 1;
        }

        using var module = ModuleDefinition.ReadModule(args[0], new ReaderParameters { InMemory = true });
        string scope = args[1];

        var reference = module.AssemblyReferences.FirstOrDefault(r => r.Name == scope);
        if (reference != null)
        {
            Console.WriteLine($"assemblyref {reference.Name} {reference.Version} " +
                              $"token={BitConverter.ToString(reference.PublicKeyToken ?? Array.Empty<byte>()).Replace("-", "")} " +
                              $"culture='{reference.Culture}'");
        }

        string ScopeOf(TypeReference t)
        {
            var root = t;
            while (root.DeclaringType != null) root = root.DeclaringType;
            if (root is TypeSpecification spec) return ScopeOf(spec.ElementType);
            return root.Scope?.Name ?? "";
        }

        var types = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var t in module.GetTypeReferences())
        {
            if (ScopeOf(t) == scope) types.Add(t.FullName);
        }
        Console.WriteLine($"-- types ({types.Count})");
        foreach (var t in types) Console.WriteLine(t);

        var members = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var m in module.GetMemberReferences())
        {
            if (ScopeOf(m.DeclaringType) != scope) continue;
            var sb = new StringBuilder();
            switch (m)
            {
                case MethodReference method:
                    sb.Append(method.ReturnType.FullName).Append(' ')
                      .Append(method.DeclaringType.FullName).Append("::").Append(method.Name).Append('(');
                    for (int i = 0; i < method.Parameters.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        sb.Append(method.Parameters[i].ParameterType.FullName);
                    }
                    sb.Append(')');
                    break;
                case FieldReference field:
                    sb.Append(field.FieldType.FullName).Append(' ')
                      .Append(field.DeclaringType.FullName).Append("::").Append(field.Name);
                    break;
                default:
                    sb.Append(m.FullName);
                    break;
            }
            members.Add(sb.ToString());
        }
        Console.WriteLine($"-- members ({members.Count})");
        foreach (var m in members) Console.WriteLine(m);
        return 0;
    }

    /// <summary>
    /// Report every place a module mentions a given type name: base types, interfaces, fields,
    /// properties, events, method signatures, IL operand types and custom attributes. Used to
    /// prove that a type can be dropped from an assembly before `drop-types` tries it.
    /// </summary>
    private static int RefsTo(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: msrewriter refs-to <assembly.dll> <Type.FullName>");
            return 1;
        }

        using var module = ModuleDefinition.ReadModule(args[0], new ReaderParameters { InMemory = true });
        string target = args[1];
        int hits = 0;

        void Mention(string where, TypeReference type)
        {
            if (type == null) return;
            var root = type;
            while (root.DeclaringType != null) root = root.DeclaringType;
            if (root is TypeSpecification spec) { Mention(where, spec.ElementType); return; }
            if (root.FullName != target) return;
            hits++;
            Console.WriteLine($"{where}: {type.FullName}");
        }

        foreach (var type in module.Types)
        {
            Mention(type.FullName + " (base)", type.BaseType);
            foreach (var i in type.Interfaces) Mention(type.FullName + " (interface)", i.InterfaceType);
            foreach (var f in type.Fields) Mention($"{type.FullName}::{f.Name} (field)", f.FieldType);
            foreach (var p in type.Properties) Mention($"{type.FullName}::{p.Name} (property)", p.PropertyType);
            foreach (var e in type.Events) Mention($"{type.FullName}::{e.Name} (event)", e.EventType);
            foreach (var m in type.Methods)
            {
                if (!m.HasBody) continue;
                foreach (var v in m.Body.Variables) Mention($"{type.FullName}::{m.Name} (local)", v.VariableType);
                foreach (var ins in m.Body.Instructions)
                {
                    if (ins.Operand is TypeReference t) Mention($"{type.FullName}::{m.Name} (il {ins.OpCode})", t);
                    else if (ins.Operand is MethodReference mr)
                    {
                        Mention($"{type.FullName}::{m.Name} (il {ins.OpCode} return)", mr.ReturnType);
                        foreach (var p in mr.Parameters) Mention($"{type.FullName}::{m.Name} (il {ins.OpCode} param)", p.ParameterType);
                    }
                }
            }
        }

        Console.WriteLine($"refs-to {target}: {hits} mention(s)");
        return 0;
    }

    /// <summary>
    /// Re-type a single field: `--field Type::field --type Namespace.Type`. Used to detach a
    /// field from a dropped type without touching the rest of the assembly. The replacement
    /// must be a type the module already references (or a core type), so no new reference is
    /// invented.
    /// </summary>
    private static int FieldType(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: msrewriter field-type <in.dll> <out.dll> --field Type::name --type Namespace.Type");
            return 1;
        }

        string inPath = args[0], outPath = args[1], fieldSpec = null, typeName = null;
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--field": fieldSpec = args[++i]; break;
                case "--type": typeName = args[++i]; break;
            }
        }

        if (fieldSpec == null || typeName == null)
        {
            Console.Error.WriteLine("field-type: need --field and --type");
            return 1;
        }

        int split = fieldSpec.LastIndexOf("::", StringComparison.Ordinal);
        if (split < 0)
        {
            Console.Error.WriteLine($"field-type: --field must be Type::name, got '{fieldSpec}'");
            return 1;
        }

        string owner = fieldSpec[..split], name = fieldSpec[(split + 2)..];

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        var type = module.GetType(owner);
        if (type == null)
        {
            Console.Error.WriteLine($"field-type: type not found: {owner}");
            return 1;
        }

        var field = type.Fields.FirstOrDefault(f => f.Name == name);
        if (field == null)
        {
            Console.Error.WriteLine($"field-type: field not found: {owner}::{name}");
            return 1;
        }

        var reference = module.GetTypeReferences().FirstOrDefault(t => t.FullName == typeName);
        TypeReference replacement = reference;
        if (replacement == null)
        {
            switch (typeName)
            {
                case "System.Object": replacement = module.TypeSystem.Object; break;
                case "System.String": replacement = module.TypeSystem.String; break;
                case "System.Int32": replacement = module.TypeSystem.Int32; break;
                case "System.Single": replacement = module.TypeSystem.Single; break;
                case "System.Boolean": replacement = module.TypeSystem.Boolean; break;
                case "System.Void": replacement = module.TypeSystem.Void; break;
            }
        }

        if (replacement == null)
        {
            Console.Error.WriteLine($"field-type: replacement type not referenced by the module: {typeName}");
            return 1;
        }

        Console.WriteLine($"field-type {owner}::{name}: {field.FieldType.FullName} -> {typeName}");
        field.FieldType = replacement;

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        return 0;
    }

    /// <summary>
    /// Replace `this.<field>` loads inside one method with a chain of instance calls.
    ///
    /// The motivating case is `NameMonstersAction.gameObject`: AssetRipper exported it as a
    /// reference to a GameObject in the scene that owns the node asset, and Unity's build
    /// dependency walker never finishes on that scene -> asset -> scene cycle (measured: 40+
    /// minutes, 6.6 GB, killed). The field is only the host for the `Timer` between name
    /// prompts, so the reference is nulled and the method reads
    /// `ScriptOwner.gameObject` instead - a live object in the same scene, no asset reference.
    ///
    /// `--then Type::Property` may be repeated; each is called on the value produced so far.
    /// Only parameterless instance methods are supported, which is what property getters are.
    /// </summary>
    private static int RedirectFieldGet(string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine(
                "usage: msrewriter redirect-field-get <in.dll> <out.dll> --method Type::Name " +
                "--field name --then Type::Property [--then ...]");
            return 1;
        }

        string inPath = args[0], outPath = args[1], methodSpec = null, fieldName = null;
        var chain = new List<string>();
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--method": methodSpec = args[++i]; break;
                case "--field": fieldName = args[++i]; break;
                case "--then": chain.Add(args[++i]); break;
                default:
                    Console.Error.WriteLine($"redirect-field-get: unknown option {args[i]}");
                    return 1;
            }
        }

        if (methodSpec == null || fieldName == null || chain.Count == 0)
        {
            Console.Error.WriteLine("redirect-field-get: need --method, --field and at least one --then");
            return 1;
        }

        int split = methodSpec.LastIndexOf("::", StringComparison.Ordinal);
        if (split < 0)
        {
            Console.Error.WriteLine($"redirect-field-get: --method must be Type::Name, got '{methodSpec}'");
            return 1;
        }

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        var type = module.GetType(methodSpec[..split]);
        var method = type?.Methods.FirstOrDefault(
            m => m.Name == methodSpec[(split + 2)..] && m.HasBody);
        if (method == null)
        {
            Console.Error.WriteLine($"redirect-field-get: method not found: {methodSpec}");
            return 1;
        }

        var calls = new List<MethodReference>();
        foreach (string spec in chain)
        {
            int colon = spec.LastIndexOf("::", StringComparison.Ordinal);
            if (colon < 0)
            {
                Console.Error.WriteLine($"redirect-field-get: --then must be Type::Name, got '{spec}'");
                return 1;
            }
            string ownerName = spec[..colon], getterName = spec[(colon + 2)..];
            var owner = module.GetType(ownerName);
            if (owner != null)
            {
                var target = owner.Methods.FirstOrDefault(
                    m => m.Name == getterName && m.Parameters.Count == 0 && !m.IsStatic);
                if (target == null)
                {
                    Console.Error.WriteLine($"redirect-field-get: parameterless instance method not found: {spec}");
                    return 1;
                }
                calls.Add(target);
                continue;
            }

            // External property getters cannot be enumerated without resolving the reference
            // assembly, so the two Unity getters this pipeline needs are spelled out.
            var ownerRef = module.GetTypeReferences().FirstOrDefault(t => t.FullName == ownerName);
            MethodReference external = null;
            if (ownerRef != null && ownerName == "UnityEngine.Component" && getterName == "get_gameObject")
            {
                var gameObject = module.GetTypeReferences().FirstOrDefault(t => t.FullName == "UnityEngine.GameObject");
                if (gameObject != null)
                {
                    external = new MethodReference(getterName, gameObject, ownerRef) { HasThis = true };
                }
            }
            if (external == null)
            {
                Console.Error.WriteLine($"redirect-field-get: cannot resolve getter: {spec}");
                return 1;
            }
            calls.Add(external);
        }

        var field = type.Fields.FirstOrDefault(f => f.Name == fieldName);
        if (field == null)
        {
            Console.Error.WriteLine($"redirect-field-get: field not found: {type.FullName}::{fieldName}");
            return 1;
        }

        var il = method.Body.GetILProcessor();
        var instructions = method.Body.Instructions;
        int replaced = 0;
        for (int i = 0; i < instructions.Count - 1; i++)
        {
            var load = instructions[i];
            var get = instructions[i + 1];
            if (load.OpCode != OpCodes.Ldarg_0 || get.OpCode != OpCodes.Ldfld) continue;
            if (!(get.Operand is FieldReference reference) || reference.Name != fieldName) continue;

            // `ldarg.0` stays (the instance for the first getter); the field load becomes the
            // first call, and the rest of the chain is inserted after it.
            var first = Instruction.Create(OpCodes.Call, calls[0]);
            il.Replace(get, first);
            var anchor = first;
            for (int c = 1; c < calls.Count; c++)
            {
                var call = Instruction.Create(OpCodes.Call, calls[c]);
                il.InsertAfter(anchor, call);
                anchor = call;
            }
            replaced++;
        }

        if (replaced == 0)
        {
            Console.Error.WriteLine(
                $"redirect-field-get: no `this.{fieldName}` load in {methodSpec}");
            return 1;
        }

        Console.WriteLine(
            $"redirect-field-get {methodSpec}: this.{fieldName} -> " +
            string.Join(" -> ", chain) + $" ({replaced} load(s))");

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        return 0;
    }

    /// <summary>
    /// Replace a method body with a short sequence of calls on `this`, then return.
    ///
    /// Used to take Steam out of the boot path: `PCSteamPlatform.Awake` runs
    /// `SteamAPI.RestartAppIfNecessary`, catches `DllNotFoundException` and calls
    /// `Application.Quit()`, so on Vita the game exits before the title screen when
    /// `steam_api64` is absent. Rewriting the body to `base.Awake(); InitialisePlatform();`
    /// leaves the platform in exactly the "Steam not initialised" state its own guards expect
    /// (`Update`, `OnEnable`, `OnDestroy` all test `initialized` and then do nothing).
    ///
    /// `--call base::X` walks the base chain; `--call self::X` looks on the declaring type.
    /// Only parameterless methods are supported, which is enough for lifecycle hooks.
    /// </summary>
    /// <summary>
    /// find-call — print every method that calls a given member.
    ///
    /// Finding a call site used to mean guessing which class might have it and dumping methods
    /// one at a time. That is how MS-104 started: LoadInputMaps has no obviously named caller.
    /// </summary>
    private static int FindCall(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("usage: msrewriter find-call <in.dll> --method Type::Name");
            return 1;
        }
        string assemblyPath = args[0], target = null;
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] == "--method") target = args[++i];
            else
            {
                Console.Error.WriteLine($"find-call: unknown option {args[i]}");
                return 1;
            }
        }
        if (target == null || !target.Contains("::"))
        {
            Console.Error.WriteLine("find-call: --method must be Type::Name");
            return 1;
        }
        int split = target.IndexOf("::", StringComparison.Ordinal);
        string typeName = target[..split];
        string methodName = target[(split + 2)..];

        using var module = ModuleDefinition.ReadModule(assemblyPath);
        int found = 0;
        foreach (TypeDefinition type in module.GetTypes())
        {
            foreach (MethodDefinition method in type.Methods)
            {
                if (!method.HasBody) continue;
                foreach (Instruction instruction in method.Body.Instructions)
                {
                    if (instruction.OpCode != OpCodes.Call &&
                        instruction.OpCode != OpCodes.Callvirt &&
                        instruction.OpCode != OpCodes.Newobj) continue;
                    if (!(instruction.Operand is MethodReference callee)) continue;
                    if (callee.Name != methodName) continue;
                    if (callee.DeclaringType == null) continue;
                    if (callee.DeclaringType.Name != typeName &&
                        callee.DeclaringType.FullName != typeName) continue;
                    Console.WriteLine($"{type.FullName}::{method.Name}  IL_{instruction.Offset:x4}");
                    found++;
                }
            }
        }
        Console.WriteLine($"{found} call site(s)");
        return found > 0 ? 0 : 1;
    }

    private static int MethodCalls(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: msrewriter method-calls <in.dll> <out.dll> --method Type::Name --call base::X --call self::Y");
            return 1;
        }

        string inPath = args[0], outPath = args[1], methodSpec = null;
        var calls = new List<string>();
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--method": methodSpec = args[++i]; break;
                case "--call": calls.Add(args[++i]); break;
            }
        }

        if (methodSpec == null || calls.Count == 0)
        {
            Console.Error.WriteLine("method-calls: need --method and at least one --call");
            return 1;
        }

        int split = methodSpec.LastIndexOf("::", StringComparison.Ordinal);
        if (split < 0)
        {
            Console.Error.WriteLine($"method-calls: --method must be Type::Name, got '{methodSpec}'");
            return 1;
        }

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        var type = module.GetType(methodSpec[..split]);
        var method = type?.Methods.FirstOrDefault(m => m.Name == methodSpec[(split + 2)..] && m.Parameters.Count == 0);
        if (method == null)
        {
            Console.Error.WriteLine($"method-calls: method not found: {methodSpec}");
            return 1;
        }

        var body = new MethodBody(method);
        method.Body = body;
        body.InitLocals = false;

        foreach (string spec in calls)
        {
            var parts = spec.Split(new[] { "::" }, StringSplitOptions.None);
            if (parts.Length != 2)
            {
                Console.Error.WriteLine($"method-calls: --call must be base::X or self::X, got '{spec}'");
                return 1;
            }

            string scope = parts[0], name = parts[1];
            MethodDefinition target = null;
            if (scope == "self")
            {
                target = type.Methods.FirstOrDefault(m => m.Name == name && m.Parameters.Count == 0);
            }
            else if (scope == "base")
            {
                for (var cursor = type.BaseType; cursor != null && target == null;)
                {
                    var resolved = cursor.Resolve();
                    if (resolved == null) break;
                    target = resolved.Methods.FirstOrDefault(m => m.Name == name && m.Parameters.Count == 0);
                    cursor = resolved.BaseType;
                }
            }
            else
            {
                Console.Error.WriteLine($"method-calls: unknown scope '{scope}' (use base or self)");
                return 1;
            }

            if (target == null)
            {
                Console.Error.WriteLine($"method-calls: could not resolve {spec} on {type.FullName}");
                return 1;
            }

            body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, module.ImportReference(target)));
            if (target.ReturnType.MetadataType != MetadataType.Void)
            {
                body.Instructions.Add(Instruction.Create(OpCodes.Pop));
            }
        }

        body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        Console.WriteLine($"method-calls {methodSpec}: body -> " + string.Join(", ", calls));

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        return 0;
    }

    private static int TypeInfo(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: msrewriter type <assembly.dll> <type>");
            return 1;
        }

        using var module = ModuleDefinition.ReadModule(args[0]);
        var type = module.GetType(args[1]);
        if (type == null)
        {
            Console.Error.WriteLine($"type not found: {args[1]}");
            return 1;
        }

        Console.WriteLine($"type={type.FullName} attrs={type.Attributes} base={type.BaseType}");
        foreach (var i in type.Interfaces)
        {
            Console.WriteLine($"interface={i.InterfaceType} scope={i.InterfaceType.Scope?.Name}");
        }
        foreach (var p in type.Properties)
        {
            Console.WriteLine($"property={p.Name} get={p.GetMethod?.Name ?? "-"} set={p.SetMethod?.Name ?? "-"} " +
                              $"attrs={p.Attributes}");
        }
        foreach (var m in type.Methods)
        {
            Console.WriteLine($"method={m.Name} virtual={m.IsVirtual} newSlot={m.IsNewSlot} " +
                              $"final={m.IsFinal} hidebysig={m.IsHideBySig} special={m.IsSpecialName} " +
                              $"overrides={m.Overrides.Count}");
            foreach (var o in m.Overrides)
            {
                Console.WriteLine($"  override-of={o.DeclaringType}::{o.Name} scope={o.DeclaringType.Scope?.Name}");
            }
        }
        return 0;
    }

    private static int Info(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("usage: msrewriter info <assembly.dll>");
            return 1;
        }

        using var module = ModuleDefinition.ReadModule(args[0]);
        var asm = module.Assembly;
        Console.WriteLine($"file={Path.GetFileName(args[0])}");
        Console.WriteLine($"assembly={asm.Name.Name} {asm.Name.Version}");
        Console.WriteLine($"module={module.Name}");
        Console.WriteLine($"types={module.Types.Count}");
        foreach (var r in module.AssemblyReferences)
        {
            Console.WriteLine($"ref={r.Name} {r.Version}");
        }

        return 0;
    }

    private static int Rename(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: msrewriter rename <inDir> <outDir> [--map Old=new]...");
            return 1;
        }

        string inDir = args[0];
        string outDir = args[1];
        var map = new Dictionary<string, string>(StringComparer.Ordinal);

        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] == "--map" && i + 1 < args.Length)
            {
                var parts = args[++i].Split('=', 2);
                if (parts.Length != 2)
                {
                    Console.Error.WriteLine($"bad --map value {args[i]} (want Old=new)");
                    return 1;
                }

                map[parts[0]] = parts[1];
            }
        }

        Directory.CreateDirectory(outDir);
        var files = Directory.GetFiles(inDir, "*.dll", SearchOption.TopDirectoryOnly)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();

        if (files.Length == 0)
        {
            Console.Error.WriteLine($"no .dll files in {inDir}");
            return 1;
        }

        // Cecil resolves references while writing; point it at the input folder so the
        // game's own sibling assemblies are found.
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(inDir);
        var readerParameters = new ReaderParameters { AssemblyResolver = resolver, InMemory = true };

        int renamed = 0, refs = 0;
        foreach (var file in files)
        {
            using var module = ModuleDefinition.ReadModule(file, readerParameters);
            var asm = module.Assembly;
            string original = asm.Name.Name;

            if (map.TryGetValue(original, out var newName) && newName != original)
            {
                asm.Name.Name = newName;
                module.Name = newName + ".dll";
                Console.WriteLine($"rename {Path.GetFileName(file)}: {original} -> {newName}");
                renamed++;
            }

            // Point every AssemblyReference at the new names, in this and every assembly.
            foreach (var reference in module.AssemblyReferences)
            {
                if (map.TryGetValue(reference.Name, out var target) && target != reference.Name)
                {
                    Console.WriteLine($"  ref {Path.GetFileName(file)}: {reference.Name} -> {target}");
                    reference.Name = target;
                    refs++;
                }
            }

            // Preserve the file name: the pipeline relies on the exported .meta GUID for
            // asset references, and Unity keys plugins by file for import purposes.
            var outPath = Path.Combine(outDir, Path.GetFileName(file));
            module.Write(outPath);
        }

        Console.WriteLine($"done assemblies={files.Length} renamed={renamed} refsUpdated={refs}");
        return 0;
    }

    /// <summary>
    /// Wrap whole method bodies in `try { … } catch (Exception e) { Debug.LogError(e); }`.
    ///
    /// Unity skips a MonoBehaviour's Start() when its Awake() throws, so a single init-time
    /// exception can stall the boot with no scene change and an empty stack trace (IL2CPP
    /// release builds). A guarded method records the failure and lets its caller carry on,
    /// which turns "stuck with a black screen" into a named method plus a message in log.txt.
    /// </summary>
    private static int Guard(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("usage: msrewriter guard <in.dll> <out.dll> --method Type::Name [--method …]");
            return 1;
        }

        string inPath = args[0], outPath = args[1];
        var specs = new List<string>();
        bool monobehaviours = false;
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--method": specs.Add(args[++i]); break;
                case "--monobehaviours": monobehaviours = true; break;
                default:
                    Console.Error.WriteLine($"guard: unknown option {args[i]}");
                    return 1;
            }
        }
        if (specs.Count == 0 && !monobehaviours)
        {
            Console.Error.WriteLine("guard: need --method Type::Name or --monobehaviours");
            return 1;
        }

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });

        // Reuse the module's own UnityEngine.Debug reference: importing one from the rewriter's
        // own runtime would scope it to the wrong assembly.
        var log = module.GetMemberReferences().OfType<MethodReference>().FirstOrDefault(
            m => m.DeclaringType != null && m.DeclaringType.FullName == "UnityEngine.Debug" &&
                 (m.Name == "LogError" || m.Name == "Log") && m.Parameters.Count == 1);
        if (log == null)
        {
            Console.Error.WriteLine("guard: the module has no UnityEngine.Debug.LogError(object|string) reference");
            return 1;
        }

        var exception = module.GetTypeReferences().FirstOrDefault(t => t.FullName == "System.Exception")
                        ?? new TypeReference("System", "Exception", module, module.TypeSystem.CoreLibrary);

        int wrapped = 0;
        foreach (string spec in specs)
        {
            int split = spec.LastIndexOf("::", StringComparison.Ordinal);
            if (split < 0)
            {
                Console.Error.WriteLine($"guard: --method must be Type::Name, got '{spec}'");
                return 1;
            }
            var type = module.GetType(spec[..split]);
            var method = type?.Methods.FirstOrDefault(m => m.Name == spec[(split + 2)..] &&
                                                          m.Parameters.Count == 0 &&
                                                          m.ReturnType.MetadataType == MetadataType.Void);
            if (method == null || !method.HasBody)
            {
                Console.Error.WriteLine($"guard: void, parameterless method not found: {spec}");
                return 1;
            }
            // Existing handlers (a `foreach` over List<T> emits try/finally) stay nested inside
            // the new region: the new try starts before every original instruction, so both the
            // old try and its handler blocks remain fully enclosed.
            WrapInGuard(module, method, log, exception, spec);
            Console.WriteLine($"guard {spec}: body wrapped in try/catch");
            wrapped++;
        }

        if (monobehaviours)
        {
            // Every type in the module is scanned, not only MonoBehaviour subclasses: deciding
            // inheritance needs a resolver (UnityEngine.CoreModule is a reference, not a file
            // next to the assembly), while `Awake`/`OnEnable`/`Start` with no parameters are a
            // strong enough signal on their own.
            int scanned = 0;
            foreach (var type in AllTypes(module.Types))
            {
                scanned++;
                foreach (var method in TypeMethods(type))
                {
                    if (method.Name != "Awake" && method.Name != "OnEnable" && method.Name != "Start") continue;
                    if (!method.HasBody || method.Parameters.Count != 0 ||
                        method.ReturnType.MetadataType != MetadataType.Void) continue;
                    WrapInGuard(module, method, log, exception, type.FullName + "::" + method.Name);
                    wrapped++;
                }
            }
            Console.WriteLine($"guard: {scanned} type(s) scanned");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"guard {Path.GetFileName(inPath)} -> {Path.GetFileName(outPath)}: {wrapped} method(s)");
        return 0;
    }

    private static void WrapInGuard(ModuleDefinition module, MethodDefinition method, MethodReference log,
                                    TypeReference exception, string label)
    {
        var body = method.Body;
        var il = body.Instructions;

        var local = new VariableDefinition(module.ImportReference(exception));
        body.Variables.Add(local);
        body.InitLocals = true;
        if (body.MaxStackSize < 8) body.MaxStackSize = 8;

        var tryStart = Instruction.Create(OpCodes.Nop);
        var handlerStart = Instruction.Create(OpCodes.Stloc, local);
        var end = Instruction.Create(OpCodes.Nop);

        il.Insert(0, tryStart);
        // `ret` inside the new try block must leave it, or the handler never gets a chance to
        // differentiate a normal return from a throw.
        foreach (var instruction in il)
        {
            if (instruction.OpCode != OpCodes.Ret) continue;
            instruction.OpCode = OpCodes.Leave;
            instruction.Operand = end;
        }

        il.Add(handlerStart);
        il.Add(Instruction.Create(OpCodes.Ldstr, "[vita] guard " + label + " threw:"));
        il.Add(Instruction.Create(OpCodes.Call, log));
        il.Add(Instruction.Create(OpCodes.Ldloc, local));
        il.Add(Instruction.Create(OpCodes.Call, log));
        il.Add(Instruction.Create(OpCodes.Leave, end));
        il.Add(end);
        il.Add(Instruction.Create(OpCodes.Ret));

        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            CatchType = module.ImportReference(exception),
            TryStart = tryStart,
            TryEnd = handlerStart,
            HandlerStart = handlerStart,
            HandlerEnd = end,
        });
    }

    /// <summary>
    /// Replace a parameterless method body with a constant return (``false``/``true``/``0``/
    /// ``null``/nothing for ``void``).
    ///
    /// Used for code paths that cannot work under IL2CPP at all: ``new XmlSerializer(type)``
    /// generates its serializer through ``System.Reflection.Emit``, which IL2CPP does not
    /// implement, and the game constructs it *outside* its try/catch — so one settings load
    /// aborts ``GameController.Awake`` and the boot never reloads the main menu.
    /// </summary>
    private static int OptionsPersist(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine(
                "usage: msrewriter options-persist <in.dll> <out.dll> [--helper MS.Vita.Boot.dll]");
            return 1;
        }

        string inPath = args[0], outPath = args[1], helperPath = null;
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--helper": helperPath = args[++i]; break;
                default:
                    Console.Error.WriteLine($"options-persist: unknown option {args[i]}");
                    return 1;
            }
        }

        helperPath ??= Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(inPath))!, "MS.Vita.Boot.dll");
        if (!File.Exists(helperPath))
        {
            Console.Error.WriteLine($"options-persist: helper assembly not found: {helperPath}");
            return 1;
        }

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        using var helper = ModuleDefinition.ReadModule(helperPath, new ReaderParameters { InMemory = true });

        var helperType = helper.GetType("MS.Vita.OptionsCompat");
        var helperSave = helperType?.Methods.FirstOrDefault(
            m => m.Name == "Save" && m.IsStatic && m.Parameters.Count == 2);
        var helperLoad = helperType?.Methods.FirstOrDefault(
            m => m.Name == "Load" && m.IsStatic && m.Parameters.Count == 1);
        if (helperSave == null || helperLoad == null)
        {
            Console.Error.WriteLine("options-persist: MS.Vita.OptionsCompat.Save/Load not found");
            return 1;
        }

        // Build the references by hand against this module's mscorlib. Importing the helper
        // methods would carry MS.Vita.Boot's own mscorlib reference (2.0.0.0) into the game
        // assembly, which already targets mscorlib 4.0.0.0 — two corlib versions in one
        // assembly is exactly the kind of thing IL2CPP resolves wrong.
        var helperAssembly = new AssemblyNameReference(
            helper.Assembly.Name.Name, helper.Assembly.Name.Version);
        if (!module.AssemblyReferences.Any(a => a.Name == helperAssembly.Name))
        {
            module.AssemblyReferences.Add(helperAssembly);
        }
        var helperTypeRef = new TypeReference("MS.Vita", "OptionsCompat", module, helperAssembly);
        var saveRef = new MethodReference("Save", module.TypeSystem.Boolean, helperTypeRef)
        {
            HasThis = false,
        };
        saveRef.Parameters.Add(new ParameterDefinition(
            "path", ParameterAttributes.None, module.TypeSystem.String));
        saveRef.Parameters.Add(new ParameterDefinition(
            "data", ParameterAttributes.None, module.TypeSystem.Object));
        var loadRef = new MethodReference("Load", module.TypeSystem.Object, helperTypeRef)
        {
            HasThis = false,
        };
        loadRef.Parameters.Add(new ParameterDefinition(
            "path", ParameterAttributes.None, module.TypeSystem.String));

        var saveManager = module.GetType("SaveGameManager");
        var gameController = module.GetType("GameController");
        var optionsManager = module.GetType("OptionsManager");
        var optionsData = module.GetType("OptionsSaveGameData");
        var videoData = module.GetType("VideoOptionsSaveGameData");
        if (saveManager == null || gameController == null || optionsManager == null ||
            optionsData == null || videoData == null)
        {
            Console.Error.WriteLine("options-persist: expected game types not found");
            return 1;
        }

        var getSavePath = saveManager.Methods.FirstOrDefault(
            m => m.Name == "GetSavegamePath" && m.Parameters.Count == 1);
        var getReadPath = saveManager.Methods.FirstOrDefault(
            m => m.Name == "GetSavegameReadPath" && m.Parameters.Count == 1);
        var getInstance = gameController.Methods.FirstOrDefault(
            m => m.Name == "get_Instance" && m.IsStatic && m.Parameters.Count == 0);
        var gcOptionsField = gameController.Fields.FirstOrDefault(f => f.Name == "OptionsManager");
        var optionsField = optionsManager.Fields.FirstOrDefault(f => f.Name == "OptionsData");
        var videoField = optionsManager.Fields.FirstOrDefault(f => f.Name == "VideoOptionsData");
        var saveOptionsMethod = saveManager.Methods.FirstOrDefault(m => m.Name == "SaveOptions" && m.Parameters.Count == 0);
        var loadOptionsMethod = saveManager.Methods.FirstOrDefault(m => m.Name == "LoadOptions" && m.Parameters.Count == 0);
        var saveVideoMethod = saveManager.Methods.FirstOrDefault(m => m.Name == "SaveVideoOptions" && m.Parameters.Count == 0);
        var loadVideoMethod = saveManager.Methods.FirstOrDefault(m => m.Name == "LoadVideoOptions" && m.Parameters.Count == 0);
        if (getSavePath == null || getReadPath == null || getInstance == null ||
            gcOptionsField == null || optionsField == null || videoField == null ||
            saveOptionsMethod == null || loadOptionsMethod == null ||
            saveVideoMethod == null || loadVideoMethod == null)
        {
            Console.Error.WriteLine("options-persist: expected SaveGameManager members not found");
            return 1;
        }

        EmitOptionsSave(saveOptionsMethod, "Settings.bin", getSavePath, getInstance, gcOptionsField,
                        optionsField, saveRef);
        EmitOptionsLoad(loadOptionsMethod, "Settings.bin", getReadPath, getInstance, gcOptionsField,
                        optionsField, optionsData, loadRef);
        EmitOptionsSave(saveVideoMethod, "VideoSettings.bin", getSavePath, getInstance, gcOptionsField,
                        videoField, saveRef);
        EmitOptionsLoad(loadVideoMethod, "VideoSettings.bin", getReadPath, getInstance, gcOptionsField,
                        videoField, videoData, loadRef);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        return 0;
    }

    private static void EmitOptionsSave(MethodDefinition method, string fileName,
        MethodDefinition getSavePath, MethodDefinition getInstance, FieldDefinition gcOptionsField,
        FieldDefinition dataField, MethodReference saveRef)
    {
        var body = new MethodBody(method);
        method.Body = body;
        body.InitLocals = false;
        var il = body.Instructions;
        il.Add(Instruction.Create(OpCodes.Ldarg_0));
        il.Add(Instruction.Create(OpCodes.Ldstr, fileName));
        il.Add(Instruction.Create(OpCodes.Call, getSavePath));
        il.Add(Instruction.Create(OpCodes.Call, getInstance));
        il.Add(Instruction.Create(OpCodes.Ldfld, gcOptionsField));
        il.Add(Instruction.Create(OpCodes.Ldfld, dataField));
        il.Add(Instruction.Create(OpCodes.Call, saveRef));
        il.Add(Instruction.Create(OpCodes.Pop));
        il.Add(Instruction.Create(OpCodes.Ret));
        Console.WriteLine($"options-persist {method.Name} -> BinaryFormatter {fileName}");
    }

    private static void EmitOptionsLoad(MethodDefinition method, string fileName,
        MethodDefinition getReadPath, MethodDefinition getInstance, FieldDefinition gcOptionsField,
        FieldDefinition dataField, TypeDefinition dataType, MethodReference loadRef)
    {
        var body = new MethodBody(method);
        method.Body = body;
        body.InitLocals = true;
        var local = new VariableDefinition(method.Module.TypeSystem.Object);
        body.Variables.Add(local);

        var il = body.Instructions;
        var assign = Instruction.Create(OpCodes.Nop);
        il.Add(Instruction.Create(OpCodes.Ldarg_0));
        il.Add(Instruction.Create(OpCodes.Ldstr, fileName));
        il.Add(Instruction.Create(OpCodes.Call, getReadPath));
        il.Add(Instruction.Create(OpCodes.Call, loadRef));
        il.Add(Instruction.Create(OpCodes.Stloc, local));
        il.Add(Instruction.Create(OpCodes.Ldloc, local));
        il.Add(Instruction.Create(OpCodes.Brtrue, assign));
        il.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        il.Add(Instruction.Create(OpCodes.Ret));
        il.Add(assign);
        il.Add(Instruction.Create(OpCodes.Call, getInstance));
        il.Add(Instruction.Create(OpCodes.Ldfld, gcOptionsField));
        il.Add(Instruction.Create(OpCodes.Ldloc, local));
        il.Add(Instruction.Create(OpCodes.Castclass, dataType));
        il.Add(Instruction.Create(OpCodes.Stfld, dataField));
        il.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        il.Add(Instruction.Create(OpCodes.Ret));
        Console.WriteLine($"options-persist {method.Name} -> BinaryFormatter {fileName}");
    }

    /// <summary>
    /// Replace one static field load with another in the named methods. Used to lift the
    /// player/follower normal colour from GameDefines.Gray (0.5) to GameDefines.White while
    /// leaving menu/disabled/overlay effects on their authored colours.
    /// </summary>
    private static int ReplaceField(string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine(
                "usage: msrewriter replace-field <in.dll> <out.dll> --method Type::Name [--method ...] --from Type::Field --to Type::Field");
            return 1;
        }

        string inPath = args[0], outPath = args[1], fromSpec = null, toSpec = null;
        var methodSpecs = new List<string>();
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--method": methodSpecs.Add(args[++i]); break;
                case "--from": fromSpec = args[++i]; break;
                case "--to": toSpec = args[++i]; break;
                default:
                    Console.Error.WriteLine($"replace-field: unknown option {args[i]}");
                    return 1;
            }
        }
        if (fromSpec == null || toSpec == null || methodSpecs.Count == 0)
        {
            Console.Error.WriteLine("replace-field: need --from, --to and at least one --method");
            return 1;
        }

        static (string type, string field) Split(string spec)
        {
            int split = spec.LastIndexOf("::", StringComparison.Ordinal);
            if (split < 0) throw new ArgumentException($"expected Type::Field: {spec}");
            return (spec[..split], spec[(split + 2)..]);
        }

        var (fromType, fromName) = Split(fromSpec);
        var (toType, toName) = Split(toSpec);
        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        var target = module.GetType(toType)?.Fields.FirstOrDefault(f => f.Name == toName);
        if (target == null)
        {
            Console.Error.WriteLine($"replace-field: target field not found: {toSpec}");
            return 1;
        }

        int total = 0;
        foreach (string spec in methodSpecs)
        {
            int split = spec.LastIndexOf("::", StringComparison.Ordinal);
            var type = split < 0 ? null : module.GetType(spec[..split]);
            var method = type?.Methods.FirstOrDefault(m => m.Name == spec[(split + 2)..] && m.HasBody);
            if (method == null)
            {
                Console.Error.WriteLine($"replace-field: method not found: {spec}");
                return 1;
            }
            int count = 0;
            foreach (var instruction in method.Body.Instructions)
            {
                if (instruction.OpCode != OpCodes.Ldsfld) continue;
                if (instruction.Operand is not FieldReference field) continue;
                if (field.DeclaringType.FullName != fromType || field.Name != fromName) continue;
                instruction.Operand = target;
                count++;
            }
            total += count;
            Console.WriteLine($"replace-field {spec}: {count} {fromName} -> {toName}");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"replace-field total {total}");
        return 0;
    }

    /// <summary>
    /// Replace float constants in one method. Used for the title logo's grey pulse (0.46-0.56)
    /// so it keeps pulsing but around a bright value.
    /// </summary>
    private static int ReplaceFloat(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine(
                "usage: msrewriter replace-float <in.dll> <out.dll> --method Type::Name --from N --to N [--from N --to N ...]");
            return 1;
        }

        string inPath = args[0], outPath = args[1], spec = null;
        var pairs = new List<(float from, float to)>();
        float? pending = null;
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--method": spec = args[++i]; break;
                case "--from": pending = float.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
                case "--to":
                    if (pending == null) { Console.Error.WriteLine("replace-float: --to without --from"); return 1; }
                    pairs.Add((pending.Value, float.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture)));
                    pending = null;
                    break;
                default:
                    Console.Error.WriteLine($"replace-float: unknown option {args[i]}");
                    return 1;
            }
        }
        if (spec == null || pairs.Count == 0 || pending != null)
        {
            Console.Error.WriteLine("replace-float: need --method and complete --from/--to pairs");
            return 1;
        }

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        int split = spec.LastIndexOf("::", StringComparison.Ordinal);
        var type = split < 0 ? null : module.GetType(spec[..split]);
        var method = type?.Methods.FirstOrDefault(m => m.Name == spec[(split + 2)..] && m.HasBody);
        if (method == null)
        {
            Console.Error.WriteLine($"replace-float: method not found: {spec}");
            return 1;
        }

        int total = 0;
        foreach (var instruction in method.Body.Instructions)
        {
            if (instruction.OpCode != OpCodes.Ldc_R4 || instruction.Operand is not float value) continue;
            foreach (var (from, to) in pairs)
            {
                if (Math.Abs(value - from) < 0.0001f)
                {
                    instruction.Operand = to;
                    total++;
                    break;
                }
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"replace-float {spec}: {total} constant(s)");
        return 0;
    }

    /// <summary>
    /// Replace Color.gray (the selection pulse's dark end) with new Color(value,value,value,1)
    /// in one method. Used to lift the SelectionView pulse above the normal menu-item colour.
    /// </summary>
    private static int ReplaceGray(string[] args)
    {
        string inPath = args.Length > 0 ? args[0] : null;
        string outPath = args.Length > 1 ? args[1] : null;
        string spec = null;
        float value = 0.8f;
        if (inPath == null || outPath == null)
        {
            Console.Error.WriteLine("usage: msrewriter replace-gray <in.dll> <out.dll> --method Type::Name --value N");
            return 1;
        }
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--method": spec = args[++i]; break;
                case "--value": value = float.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
                default:
                    Console.Error.WriteLine($"replace-gray: unknown option {args[i]}");
                    return 1;
            }
        }
        if (spec == null)
        {
            Console.Error.WriteLine("replace-gray: need --method");
            return 1;
        }

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        int split = spec.LastIndexOf("::", StringComparison.Ordinal);
        var type = split < 0 ? null : module.GetType(spec[..split]);
        var method = type?.Methods.FirstOrDefault(m => m.Name == spec[(split + 2)..] && m.HasBody);
        if (method == null)
        {
            Console.Error.WriteLine($"replace-gray: method not found: {spec}");
            return 1;
        }

        // Use the three-float Color constructor (alpha defaults to 1). The methods also
        // contain a four-float constructor; matching on arity is essential, otherwise the
        // emitted stack has one value too few for the constructor.
        MethodReference colorCtor = method.Body.Instructions
            .Select(i => i.Operand).OfType<MethodReference>()
            .FirstOrDefault(m => m.Name == ".ctor" && m.DeclaringType.FullName == "UnityEngine.Color"
                                 && m.Parameters.Count == 3);
        if (colorCtor == null)
        {
            foreach (var candidate in module.GetTypes())
            {
                foreach (var candidateMethod in candidate.Methods)
                {
                    if (!candidateMethod.HasBody) continue;
                    colorCtor = candidateMethod.Body.Instructions
                        .Select(i => i.Operand).OfType<MethodReference>()
                        .FirstOrDefault(m => m.Name == ".ctor" && m.DeclaringType.FullName == "UnityEngine.Color"
                                             && m.Parameters.Count == 3);
                    if (colorCtor != null) break;
                }
                if (colorCtor != null) break;
            }
        }
        if (colorCtor == null)
        {
            Console.Error.WriteLine("replace-gray: UnityEngine.Color constructor not found");
            return 1;
        }

        var il = method.Body.GetILProcessor();
        int replaced = 0;
        foreach (var instruction in method.Body.Instructions.ToList())
        {
            if (instruction.OpCode != OpCodes.Call || instruction.Operand is not MethodReference getter) continue;
            if (getter.Name != "get_gray" || getter.DeclaringType.FullName != "UnityEngine.Color") continue;

            // The constructor found in the original body is Color(float,float,float); alpha is 1.
            var emitted = new[]
            {
                Instruction.Create(OpCodes.Ldc_R4, value),
                Instruction.Create(OpCodes.Ldc_R4, value),
                Instruction.Create(OpCodes.Ldc_R4, value),
                Instruction.Create(OpCodes.Newobj, colorCtor),
            };
            il.Replace(instruction, emitted[0]);
            for (int i = 1; i < emitted.Length; i++) il.InsertAfter(emitted[i - 1], emitted[i]);
            replaced++;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"replace-gray {spec}: {replaced} Color.gray -> Color({value})");
        return 0;
    }

    /// <summary>
    /// Append `this.Call()` just before the final ret of a method. Used on
    /// MenuListItem::set_IsSelected so the normal colour is re-applied whenever the selection
    /// changes; otherwise the old item can keep the selection tween's end colour.
    /// </summary>
    private static int AppendCall(string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine(
                "usage: msrewriter append-call <in.dll> <out.dll> --method Type::Name --call Type::Name");
            return 1;
        }

        string inPath = args[0], outPath = args[1], methodSpec = null, callSpec = null;
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--method": methodSpec = args[++i]; break;
                case "--call": callSpec = args[++i]; break;
                default:
                    Console.Error.WriteLine($"append-call: unknown option {args[i]}");
                    return 1;
            }
        }
        if (methodSpec == null || callSpec == null)
        {
            Console.Error.WriteLine("append-call: need --method and --call");
            return 1;
        }

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        static (TypeDefinition type, string name) FindType(ModuleDefinition mod, string spec)
        {
            int split = spec.LastIndexOf("::", StringComparison.Ordinal);
            if (split < 0) throw new ArgumentException($"expected Type::Method: {spec}");
            return (mod.GetType(spec[..split]), spec[(split + 2)..]);
        }

        var (type, methodName) = FindType(module, methodSpec);
        var method = type?.Methods.FirstOrDefault(m => m.Name == methodName && m.HasBody);
        var (callType, callName) = FindType(module, callSpec);
        var call = callType?.Methods.FirstOrDefault(m => m.Name == callName && m.Parameters.Count == 0);
        if (method == null || call == null)
        {
            Console.Error.WriteLine($"append-call: method/call not found ({methodSpec}, {callSpec})");
            return 1;
        }

        var ret = method.Body.Instructions.LastOrDefault(i => i.OpCode == OpCodes.Ret);
        if (ret == null)
        {
            Console.Error.WriteLine($"append-call: {methodSpec} has no ret");
            return 1;
        }
        var il = method.Body.GetILProcessor();
        il.InsertBefore(ret, Instruction.Create(OpCodes.Ldarg_0));
        il.InsertBefore(ret, Instruction.Create(call.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, call));

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"append-call {methodSpec} += {callSpec}");
        return 0;
    }

    /// <summary>
    /// Prepend a call to a static helper in another assembly, passing a field of `this`.
    ///
    /// Unlike append-call (which only finds methods in the same module), this imports a
    /// MethodReference from a second module, so the game assembly can call code in
    /// MS.Vita.Boot. Used for MS-202: UIOpeningAnim.Close must clear the monster-preview
    /// particles under its RootElement *before* it starts the close tween. The helper is
    /// compiled before the game assembly is patched (shim.install runs first in code.py).
    ///
    ///     append-helper-call <in.dll> <out.dll> --method Type::Name --field FieldName
    ///                       --helper <helper.dll> --helper-type Namespace.Type --helper-method Name
    ///                       [--position start|end]
    ///
    /// `--self` passes `this` instead of a field; the helper's single parameter must be a base
    /// type of the declaring type (e.g. `UnityEngine.Component` for a MonoBehaviour). Used by
    /// MS-123 for `StartCombatMenu.Close` (there is no field holding the component itself).
    /// </summary>
    private static int AppendHelperCall(string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine("usage: msrewriter append-helper-call <in.dll> <out.dll> "
                + "--method Type::Name (--field FieldName | --self) --helper <helper.dll> "
                + "--helper-type Namespace.Type --helper-method Name [--position start|end]");
            return 1;
        }
        string inPath = args[0], outPath = args[1];
        string methodSpec = null, fieldName = null, helperPath = null, helperType = null, helperMethodName = null;
        bool passSelf = false;
        bool atStart = true;
        bool allRets = false;
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--method": methodSpec = args[++i]; break;
                case "--field": fieldName = args[++i]; break;
                case "--self": passSelf = true; break;
                case "--helper": helperPath = args[++i]; break;
                case "--helper-type": helperType = args[++i]; break;
                case "--helper-method": helperMethodName = args[++i]; break;
                case "--position":
                    string pos = args[++i];
                    if (pos == "start") atStart = true;
                    else if (pos == "end") atStart = false;
                    else if (pos == "all-rets") { atStart = false; allRets = true; }
                    else { Console.Error.WriteLine($"append-helper-call: --position must be start, end or all-rets, got {pos}"); return 1; }
                    break;
                default:
                    Console.Error.WriteLine($"append-helper-call: unknown option {args[i]}");
                    return 1;
            }
        }
        if (methodSpec == null || helperPath == null ||
            helperType == null || helperMethodName == null ||
            (fieldName == null && !passSelf))
        {
            Console.Error.WriteLine("append-helper-call: need --method, (--field or --self), --helper, "
                + "--helper-type and --helper-method");
            return 1;
        }

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        using var helperModule = ModuleDefinition.ReadModule(helperPath, new ReaderParameters { InMemory = true });

        int split = methodSpec.LastIndexOf("::", StringComparison.Ordinal);
        if (split < 0)
        {
            Console.Error.WriteLine($"append-helper-call: bad --method {methodSpec}");
            return 1;
        }
        var type = module.GetType(methodSpec[..split]);
        var method = type?.Methods.FirstOrDefault(m => m.Name == methodSpec[(split + 2)..] && m.HasBody);
        if (method == null)
        {
            Console.Error.WriteLine($"append-helper-call: method not found {methodSpec}");
            return 1;
        }

        var field = passSelf ? null : type.Fields.FirstOrDefault(f => f.Name == fieldName);
        if (!passSelf && field == null)
        {
            Console.Error.WriteLine($"append-helper-call: field {fieldName} not found on {type.FullName}");
            return 1;
        }

        var hType = helperModule.GetType(helperType);
        var hMethod = hType?.Methods.FirstOrDefault(m => m.Name == helperMethodName && m.IsStatic && m.Parameters.Count == 1);
        if (hMethod == null)
        {
            Console.Error.WriteLine($"append-helper-call: helper not found {helperType}::{helperMethodName}");
            return 1;
        }

        var helperRef = module.ImportReference(hMethod);
        var il = method.Body.GetILProcessor();
        List<Instruction> anchors;
        if (atStart)
        {
            anchors = new List<Instruction> { method.Body.Instructions[0] };
        }
        else if (allRets)
        {
            // Insert before *every* return, not just the last one. ScaleBehaviour has two
            // returns (the num2<1 and num2>=1 branches); "end" would only patch one of them.
            anchors = method.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList();
            if (anchors.Count == 0)
            {
                Console.Error.WriteLine($"append-helper-call: {methodSpec} has no ret");
                return 1;
            }
        }
        else
        {
            Instruction anchor = method.Body.Instructions.LastOrDefault(i => i.OpCode == OpCodes.Ret);
            if (anchor == null)
            {
                Console.Error.WriteLine($"append-helper-call: {methodSpec} has no ret");
                return 1;
            }
            anchors = new List<Instruction> { anchor };
        }
        foreach (Instruction anchor in anchors)
        {
            il.InsertBefore(anchor, Instruction.Create(OpCodes.Ldarg_0));
            if (field != null) il.InsertBefore(anchor, Instruction.Create(OpCodes.Ldfld, field));
            il.InsertBefore(anchor, Instruction.Create(OpCodes.Call, helperRef));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"append-helper-call {methodSpec} += {helperType}::{helperMethodName}("
            + (passSelf ? "this" : fieldName) + ")"
            + (atStart ? "" : allRets ? $" ({anchors.Count} ret(s))" : " (end)"));
        return 0;
    }

    /// <summary>
    /// Set the boolean argument of one call inside a method body.
    ///
    /// A menu closed with `OpeningAnim.Close()` keeps its panel GameObject alive: the default
    /// `disableGameObject: false` only tweens the panel off-screen. Those panels hang off the
    /// `DontDestroyOnLoad` `UIController`, so the first open of Skills/Equipment/Status/... keeps
    /// 76-192 objects updating for the rest of the process (MS-401). `Close(true)` is the call
    /// MapMenu already makes; here the `ldc.i4.0` immediately before the call becomes
    /// `ldc.i4.1` (same instruction size, so branch offsets stay valid). The callee is matched
    /// explicitly, so no other constant in the method can be hit, and the command fails if the
    /// shape or the call site drifts.
    ///
    ///     set-call-bool <in.dll> <out.dll> --method Type::Name [--method ...]
    ///                   --call Type::Name --value true|false
    /// </summary>
    private static int SetCallBool(string[] args)
    {
        if (args.Length < 5)
        {
            Console.Error.WriteLine("usage: msrewriter set-call-bool <in.dll> <out.dll> "
                                    + "--method Type::Name [--method ...] "
                                    + "--call Type::Name --value true|false");
            return 1;
        }

        string inPath = args[0], outPath = args[1], callSpec = null;
        bool value = false;
        var methodSpecs = new List<string>();
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--method": methodSpecs.Add(args[++i]); break;
                case "--call": callSpec = args[++i]; break;
                case "--value":
                    string raw = args[++i];
                    if (!bool.TryParse(raw, out value))
                    {
                        Console.Error.WriteLine($"set-call-bool: --value must be true or false, got {raw}");
                        return 1;
                    }
                    break;
                default:
                    Console.Error.WriteLine($"set-call-bool: unknown option {args[i]}");
                    return 1;
            }
        }
        if (methodSpecs.Count == 0 || callSpec == null)
        {
            Console.Error.WriteLine("set-call-bool: need at least one --method and --call");
            return 1;
        }

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        int callSplit = callSpec.LastIndexOf("::", StringComparison.Ordinal);
        if (callSplit < 0)
        {
            Console.Error.WriteLine($"set-call-bool: expected Type::Method in --call: {callSpec}");
            return 1;
        }
        string callTypeName = callSpec[..callSplit], callName = callSpec[(callSplit + 2)..];

        int patched = 0;
        foreach (string methodSpec in methodSpecs)
        {
            int split = methodSpec.LastIndexOf("::", StringComparison.Ordinal);
            if (split < 0)
            {
                Console.Error.WriteLine($"set-call-bool: expected Type::Method in --method: {methodSpec}");
                return 1;
            }
            var type = module.GetType(methodSpec[..split]);
            var method = type?.Methods.FirstOrDefault(
                m => m.Name == methodSpec[(split + 2)..] && m.HasBody);
            if (method == null)
            {
                Console.Error.WriteLine($"set-call-bool: method not found: {methodSpec}");
                return 1;
            }

            var calls = method.Body.Instructions
                .Where(i => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt)
                            && i.Operand is MethodReference mr
                            && mr.Name == callName
                            && mr.DeclaringType.FullName == callTypeName)
                .ToList();
            if (calls.Count == 0)
            {
                Console.Error.WriteLine(
                    $"set-call-bool: {methodSpec} does not call {callSpec}");
                return 1;
            }

            foreach (var call in calls)
            {
                var prev = call.Previous;
                if (prev == null)
                {
                    Console.Error.WriteLine($"set-call-bool: no argument load before {callSpec} in {methodSpec}");
                    return 1;
                }
                if (prev.OpCode == OpCodes.Ldc_I4_0 || prev.OpCode == OpCodes.Ldc_I4_1)
                {
                    // 1-byte opcodes: swapping them cannot move any branch target.
                    prev.OpCode = value ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0;
                }
                else if (prev.OpCode == OpCodes.Ldarg_0 || prev.OpCode == OpCodes.Ldarg_1
                         || prev.OpCode == OpCodes.Ldarg_2 || prev.OpCode == OpCodes.Ldarg_3)
                {
                    // The caller forwards its own bool parameter (MenuList::Close passes
                    // `disableGameObject` straight through). `ldarg.N` and `ldc.i4.N` are both
                    // one byte, so this is still an in-place swap with no offset change.
                    prev.OpCode = value ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0;
                }
                else if (prev.OpCode == OpCodes.Ldc_I4 && prev.Operand is int n && (n == 0 || n == 1))
                {
                    prev.Operand = value ? 1 : 0;
                }
                else
                {
                    Console.Error.WriteLine(
                        $"set-call-bool: argument before {callSpec} in {methodSpec} is not a constant "
                        + $"({prev.OpCode})");
                    return 1;
                }
                patched++;
            }
            Console.WriteLine($"set-call-bool {methodSpec}: {callSpec}({(value ? "true" : "false")})");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"set-call-bool: {patched} call(s) patched");
        return 0;
    }

    /// <summary>
    /// Set the float argument of one call inside a method body.
    ///
    /// `UIOpeningAnim::Close(true)` schedules the panel's deactivation with a 0.1 s Timer on
    /// the panel's own GameObject. Several screens start a *second* Timer on that same
    /// GameObject in the very frame they close: ChooseCharacterMenu waits 0.5 s before its
    /// callback opens name entry, and CostumeMenu waits 1 s / 2 s to apply the new look.
    /// Unity does not run Update on an inactive GameObject, so deactivating at 0.1 s kills
    /// those callbacks -- the name-entry keyboard stopped appearing after the menu-close
    /// deactivation patch (MS-111). Pushing only the deactivation Timer out past the longest
    /// such callback keeps every close tween at 0.1 s and lets the callbacks fire first.
    ///
    /// The float constant is located as the nearest `ldc.r4` before the call, so no other
    /// float in the method (the two 0.1 s tweens) can be hit. The command fails if the call
    /// or the constant shape drifts.
    ///
    ///     set-call-float <in.dll> <out.dll> --method Type::Name --call Type::Name --value N
    /// </summary>
    private static int SetCallFloat(string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine(
                "usage: msrewriter set-call-float <in.dll> <out.dll> "
                + "--method Type::Name --call Type::Name --value N");
            return 1;
        }
        string inPath = args[0], outPath = args[1], methodSpec = null, callSpec = null;
        float value = 0f;
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--method": methodSpec = args[++i]; break;
                case "--call": callSpec = args[++i]; break;
                case "--value":
                    if (!float.TryParse(args[++i],
                            System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out value))
                    {
                        Console.Error.WriteLine($"set-call-float: bad --value '{args[i]}'");
                        return 1;
                    }
                    break;
                default:
                    Console.Error.WriteLine($"set-call-float: unknown option {args[i]}");
                    return 1;
            }
        }
        if (methodSpec == null || callSpec == null)
        {
            Console.Error.WriteLine("set-call-float: need --method and --call");
            return 1;
        }
        int callSplit = callSpec.LastIndexOf("::", StringComparison.Ordinal);
        int methodSplit = methodSpec.LastIndexOf("::", StringComparison.Ordinal);
        if (callSplit < 0 || methodSplit < 0)
        {
            Console.Error.WriteLine("set-call-float: expected Type::Method in --call and --method");
            return 1;
        }
        string callTypeName = callSpec[..callSplit], callName = callSpec[(callSplit + 2)..];
        string typeName = methodSpec[..methodSplit], methodName = methodSpec[(methodSplit + 2)..];

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        var type = module.GetType(typeName);
        var method = type?.Methods.FirstOrDefault(m => m.Name == methodName && m.HasBody);
        if (method == null)
        {
            Console.Error.WriteLine($"set-call-float: method not found: {methodSpec}");
            return 1;
        }
        var calls = method.Body.Instructions
            .Where(i => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt)
                        && i.Operand is MethodReference mr
                        && mr.Name == callName
                        && mr.DeclaringType.FullName == callTypeName)
            .ToList();
        if (calls.Count == 0)
        {
            Console.Error.WriteLine($"set-call-float: {methodSpec} does not call {callSpec}");
            return 1;
        }

        int patched = 0;
        foreach (var call in calls)
        {
            Instruction floatIns = null;
            // Walk back through this call's argument pushes only; the delegate construction
            // (ldarg/ldftn/newobj) and the trailing bool load carry no float, so the nearest
            // ldc.r4 is the argument we want. Stop at a prior call/ret so a different
            // statement's constant can never be picked up.
            for (var p = call.Previous; p != null; p = p.Previous)
            {
                if (p.OpCode == OpCodes.Ldc_R4) { floatIns = p; break; }
                if (p.OpCode == OpCodes.Call || p.OpCode == OpCodes.Callvirt
                    || p.OpCode == OpCodes.Ret) break;
            }
            if (floatIns == null || !(floatIns.Operand is float))
            {
                Console.Error.WriteLine(
                    $"set-call-float: no float argument before {callSpec} in {methodSpec}");
                return 1;
            }
            floatIns.Operand = value;
            patched++;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"set-call-float {methodSpec}: {callSpec} -> {value} ({patched} site(s))");
        return 0;
    }

    /// <summary>
    /// Append `this.gameObject.SetActive(false)` just before the final `ret` of a method.
    ///
    /// For a screen that closes by tweening itself off-screen but never deactivates. The
    /// pre-combat overlay is the case that matters: `StartCombatMenu.Open()` activates the
    /// object, `Close()` only tweens the VS sprite and each summary off-screen, so the first
    /// battle leaves ~150-250 renderers active for the rest of the session (MS-401).
    ///
    /// The `Component.get_gameObject` and `GameObject.SetActive` references are taken from the
    /// module itself (both are used all over the game), so no new assembly reference is needed.
    ///
    ///     append-deactivate <in.dll> <out.dll> --method Type::Name [--method ...]
    /// </summary>
    private static int AppendDeactivate(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("usage: msrewriter append-deactivate <in.dll> <out.dll> "
                                    + "--method Type::Name [--method ...]");
            return 1;
        }

        string inPath = args[0], outPath = args[1];
        var methodSpecs = new List<string>();
        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] == "--method") methodSpecs.Add(args[++i]);
            else
            {
                Console.Error.WriteLine($"append-deactivate: unknown option {args[i]}");
                return 1;
            }
        }
        if (methodSpecs.Count == 0)
        {
            Console.Error.WriteLine("append-deactivate: need at least one --method");
            return 1;
        }

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });

        MethodReference getGameObject = null, setActive = null;
        foreach (var type in module.GetTypes())
        {
            foreach (var m in type.Methods)
            {
                if (!m.HasBody) continue;
                foreach (var ins in m.Body.Instructions)
                {
                    if (ins.Operand is not MethodReference mr) continue;
                    if (mr.DeclaringType.FullName == "UnityEngine.Component"
                        && mr.Name == "get_gameObject")
                    {
                        getGameObject ??= mr;
                    }
                    else if (mr.DeclaringType.FullName == "UnityEngine.GameObject"
                             && mr.Name == "SetActive" && mr.Parameters.Count == 1)
                    {
                        setActive ??= mr;
                    }
                }
            }
        }
        if (getGameObject == null || setActive == null)
        {
            Console.Error.WriteLine("append-deactivate: could not find "
                                    + "Component.get_gameObject / GameObject.SetActive in the module");
            return 1;
        }

        foreach (string methodSpec in methodSpecs)
        {
            int split = methodSpec.LastIndexOf("::", StringComparison.Ordinal);
            if (split < 0)
            {
                Console.Error.WriteLine($"append-deactivate: expected Type::Method: {methodSpec}");
                return 1;
            }
            var type = module.GetType(methodSpec[..split]);
            var method = type?.Methods.FirstOrDefault(
                m => m.Name == methodSpec[(split + 2)..] && m.HasBody);
            if (method == null)
            {
                Console.Error.WriteLine($"append-deactivate: method not found: {methodSpec}");
                return 1;
            }
            if (!method.HasThis)
            {
                Console.Error.WriteLine($"append-deactivate: {methodSpec} has no `this`");
                return 1;
            }
            var ret = method.Body.Instructions.LastOrDefault(i => i.OpCode == OpCodes.Ret);
            if (ret == null)
            {
                Console.Error.WriteLine($"append-deactivate: {methodSpec} has no ret");
                return 1;
            }
            var il = method.Body.GetILProcessor();
            il.InsertBefore(ret, Instruction.Create(OpCodes.Ldarg_0));
            il.InsertBefore(ret, Instruction.Create(OpCodes.Call, getGameObject));
            il.InsertBefore(ret, Instruction.Create(OpCodes.Ldc_I4_0));
            il.InsertBefore(ret, Instruction.Create(OpCodes.Callvirt, setActive));
            Console.WriteLine($"append-deactivate {methodSpec}: gameObject.SetActive(false)");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        return 0;
    }

    private static int RetConcat(string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine(
                "usage: msrewriter ret-concat <in.dll> <out.dll> --prefix <string> --method Type::Name [--method ...]");
            return 1;
        }

        string inPath = args[0], outPath = args[1], prefix = null;
        var methodSpecs = new List<string>();
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--prefix": prefix = args[++i]; break;
                case "--method": methodSpecs.Add(args[++i]); break;
                default:
                    Console.Error.WriteLine($"ret-concat: unknown option {args[i]}");
                    return 1;
            }
        }

        if (prefix == null || methodSpecs.Count == 0)
        {
            Console.Error.WriteLine("ret-concat: need --prefix and at least one --method");
            return 1;
        }

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        var concat = new MethodReference("Concat", module.TypeSystem.String, module.TypeSystem.String)
        {
            HasThis = false,
        };
        concat.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        concat.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

        foreach (string spec in methodSpecs)
        {
            int split = spec.LastIndexOf("::", StringComparison.Ordinal);
            var type = split < 0 ? null : module.GetType(spec[..split]);
            var method = type?.Methods.FirstOrDefault(m =>
                m.Name == spec[(split + 2)..] &&
                m.HasBody &&
                m.Parameters.Count == 1 &&
                m.Parameters[0].ParameterType.FullName == "System.String" &&
                m.ReturnType.FullName == "System.String");
            if (method == null)
            {
                Console.Error.WriteLine(
                    $"ret-concat: method not found or not (string) -> string: {spec}");
                return 1;
            }

            var body = new MethodBody(method);
            method.Body = body;
            body.InitLocals = false;
            var il = body.Instructions;
            il.Add(Instruction.Create(OpCodes.Ldstr, prefix));
            il.Add(Instruction.Create(method.HasThis ? OpCodes.Ldarg_1 : OpCodes.Ldarg_0));
            il.Add(Instruction.Create(OpCodes.Call, concat));
            il.Add(Instruction.Create(OpCodes.Ret));
            Console.WriteLine($"ret-concat {spec} -> \"{prefix}\" + arg");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        return 0;
    }

    // ----------------------------------------------------------------------------------------
    // Options menu (MS-103) and call redirection (MS-105)
    // ----------------------------------------------------------------------------------------

    /// <summary>
    /// skip-option-rows — make `OptionsMenu`'s row builders ignore named rows.
    ///
    /// The rows are added by `AddOption("Controller Icons", …)`, `AddOption("FPS Cap", …)` and
    /// `AddInputLine("Keyboard", …)`. Removing the call sites with a backward stack walk is
    /// fragile (the builders branch), but skipping *inside* the builder is exact: the early return
    /// happens before `optionCounter++`/`optionNames.Add`, so every later row keeps its index and
    /// the `Captions.Lists[0][optionCounter-1]` lookups still point at the row just added.
    ///
    ///     skip-option-rows <in> <out> --method Type::Name --row "Text" --row "Other" [--method …]
    /// </summary>
    private static int SkipOptionRows(string[] args)
    {
        if (args.Length < 5)
        {
            Console.Error.WriteLine("usage: msrewriter skip-option-rows <in.dll> <out.dll> "
                                    + "--method Type::Name --row \"Text\" [--row …] [--method …]");
            return 1;
        }

        string inPath = args[0], outPath = args[1];
        var plan = new List<(string Method, List<string> Rows)>();
        List<string>? current = null;
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--method":
                    current = new List<string>();
                    plan.Add((args[++i], current));
                    break;
                case "--row":
                    if (current == null)
                    {
                        Console.Error.WriteLine("skip-option-rows: --row before --method");
                        return 1;
                    }
                    current.Add(args[++i]);
                    break;
                default:
                    Console.Error.WriteLine($"skip-option-rows: unknown option {args[i]}");
                    return 1;
            }
        }
        if (plan.Count == 0 || plan.Any(p => p.Rows.Count == 0))
        {
            Console.Error.WriteLine("skip-option-rows: every --method needs at least one --row");
            return 1;
        }

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        var stringType = module.TypeSystem.String;
        var equality = new MethodReference("op_Equality", module.TypeSystem.Boolean, stringType)
        {
            HasThis = false,
        };
        equality.Parameters.Add(new ParameterDefinition(stringType));
        equality.Parameters.Add(new ParameterDefinition(stringType));

        foreach (var (methodSpec, rows) in plan)
        {
            int split = methodSpec.LastIndexOf("::", StringComparison.Ordinal);
            var type = split < 0 ? null : module.GetType(methodSpec[..split]);
            var method = type?.Methods.FirstOrDefault(m => m.Name == methodSpec[(split + 2)..]);
            if (method == null || !method.HasBody)
            {
                Console.Error.WriteLine($"skip-option-rows: method not found: {methodSpec}");
                return 1;
            }
            if (method.Parameters.Count < 1 || method.Parameters[0].ParameterType.MetadataType != MetadataType.String)
            {
                Console.Error.WriteLine($"skip-option-rows: {methodSpec} does not start with a string parameter");
                return 1;
            }

            var il = method.Body.GetILProcessor();
            var first = method.Body.Instructions[0];
            var returnBlock = new List<Instruction>();
            if (method.ReturnType.MetadataType != MetadataType.Void)
            {
                returnBlock.Add(Instruction.Create(OpCodes.Ldnull));
            }
            returnBlock.Add(Instruction.Create(OpCodes.Ret));

            var inserted = new List<Instruction>();
            foreach (string row in rows)
            {
                inserted.Add(Instruction.Create(OpCodes.Ldarg_1));
                inserted.Add(Instruction.Create(OpCodes.Ldstr, row));
                inserted.Add(Instruction.Create(OpCodes.Call, equality));
                inserted.Add(Instruction.Create(OpCodes.Brtrue, returnBlock[0]));
            }
            inserted.Add(Instruction.Create(OpCodes.Br, first));
            inserted.AddRange(returnBlock);

            foreach (var instruction in inserted)
            {
                il.InsertBefore(first, instruction);
            }
            Console.WriteLine($"skip-option-rows {methodSpec}: skips {string.Join(", ", rows.Select(r => $"'{r}'"))}");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        return 0;
    }

    /// <summary>
    /// Resolver for the lint: indexes every `*.dll` in the search directories by **assembly
    /// name**, not file name. The staging folder is renamed late (`Assembly-CSharp.dll` holds the
    /// assembly `MS.Vita.Game`, `Assembly-CSharp-firstpass.dll` holds `MS.Vita.Firstpass`), so
    /// Cecil's file-name-based default resolver cannot find the second one mid-stage.
    /// </summary>
    private sealed class DirectoryAssemblyResolver : BaseAssemblyResolver
    {
        private readonly Dictionary<string, string> _map =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public void Index(string directory)
        {
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return;
            foreach (var file in Directory.GetFiles(directory, "*.dll"))
            {
                try
                {
                    using var probe = AssemblyDefinition.ReadAssembly(
                        file, new ReaderParameters { ReadSymbols = false });
                    _map[probe.Name.Name] = file;
                }
                catch (Exception)
                {
                    // Not a managed assembly (or a corrupt one); the resolver will report it if
                    // the module actually needs it.
                }
            }
        }

        public override AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
        {
            if (_map.TryGetValue(name.Name, out var path))
            {
                return AssemblyDefinition.ReadAssembly(path, parameters);
            }
            return base.Resolve(name, parameters);
        }
    }

    /// <summary>
    /// slowdown-restore-on-disable — a slow-down must never outlive its owner (MS-117).
    ///
    /// `ActionSlowDown` is the only sub-1 `Time.timeScale` writer in the game. `SlowDown()` stores
    /// the scale and multiplies it (0.1 for the wall/tackle impact), and `FastenUp()` — driven by
    /// the component's own `Update` — puts it back. When the effect GameObject is deactivated or
    /// destroyed before that `Update` gets there, nothing restores the scale and the whole game
    /// stays at 0.1x with the frame rate untouched (run 106).
    ///
    /// This adds the missing lifecycle restore:
    ///
    ///     private void OnDisable() {
    ///         if (!isSlowedDown) return;
    ///         isSlowedDown = false;
    ///         if (Time.timeScale >= 0.999f) return;   // already normal: do not resurrect it
    ///         Time.timeScale = scaleBeforeSlowdown;
    ///     }
    ///
    /// Unity calls `OnDisable` for `Destroy`, `SetActive(false)` and scene unload, which are the
    /// paths that used to leak the scale. `FastenUp()` disables the component *after* writing the
    /// same value, so its `OnDisable` write is skipped by the normal-scale test; that test also
    /// keeps a combat slow-down (captured at the combat speed, ≥ 1) from writing its captured
    /// value back after the exit has already set normal speed.
    ///
    ///     slowdown-restore-on-disable <in> <out> --type ActionSlowDown
    /// </summary>
    private static int SlowDownRestoreOnDisable(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("usage: msrewriter slowdown-restore-on-disable <in.dll> <out.dll> "
                                    + "--type ActionSlowDown");
            return 1;
        }
        string inPath = args[0], outPath = args[1], typeName = "ActionSlowDown";
        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] == "--type") typeName = args[++i];
            else
            {
                Console.Error.WriteLine($"slowdown-restore-on-disable: unknown option {args[i]}");
                return 1;
            }
        }

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        var type = module.GetType(typeName);
        if (type == null)
        {
            Console.Error.WriteLine($"slowdown-restore-on-disable: type not found: {typeName}");
            return 1;
        }

        var slowed = type.Fields.FirstOrDefault(f => f.Name == "isSlowedDown" && f.FieldType.MetadataType == MetadataType.Boolean);
        var before = type.Fields.FirstOrDefault(f => f.Name == "scaleBeforeSlowdown" && f.FieldType.MetadataType == MetadataType.Single);
        // Reuse the references FastenUp/SlowDown already emit instead of constructing them: the
        // module's own MemberRefs are what the game assembly resolves to.
        var setScale = module.GetMemberReferences()
            .OfType<MethodReference>()
            .FirstOrDefault(m => m.Name == "set_timeScale" && m.DeclaringType?.FullName == "UnityEngine.Time");
        var getScale = module.GetMemberReferences()
            .OfType<MethodReference>()
            .FirstOrDefault(m => m.Name == "get_timeScale" && m.DeclaringType?.FullName == "UnityEngine.Time");
        if (slowed == null || before == null || setScale == null || getScale == null)
        {
            Console.Error.WriteLine("slowdown-restore-on-disable: cannot resolve isSlowedDown / "
                                    + "scaleBeforeSlowdown / UnityEngine.Time::get|set_timeScale");
            return 1;
        }

        var existing = type.Methods.FirstOrDefault(m => m.Name == "OnDisable" && m.Parameters.Count == 0);
        if (existing != null && existing.HasBody)
        {
            Console.WriteLine($"slowdown-restore-on-disable {typeName}: already applied");
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
            module.Write(outPath);
            return 0;
        }

        var method = new MethodDefinition("OnDisable",
            MethodAttributes.Private | MethodAttributes.HideBySig, module.TypeSystem.Void);
        method.Body = new MethodBody(method);
        var il = method.Body.GetILProcessor();
        var ret = Instruction.Create(OpCodes.Ret);
        var write = Instruction.Create(OpCodes.Ldarg_0);
        // if (!isSlowedDown) return;
        il.Append(Instruction.Create(OpCodes.Ldarg_0));
        il.Append(Instruction.Create(OpCodes.Ldfld, slowed));
        il.Append(Instruction.Create(OpCodes.Brfalse, ret));
        // isSlowedDown = false;
        il.Append(Instruction.Create(OpCodes.Ldarg_0));
        il.Append(Instruction.Create(OpCodes.Ldc_I4_0));
        il.Append(Instruction.Create(OpCodes.Stfld, slowed));
        // if (Time.timeScale >= 0.999f) return;   // already restored by FastenUp or by a state change
        il.Append(Instruction.Create(OpCodes.Call, getScale));
        il.Append(Instruction.Create(OpCodes.Ldc_R4, 0.999f));
        il.Append(Instruction.Create(OpCodes.Bge_Un, ret));
        // Time.timeScale = scaleBeforeSlowdown;
        il.Append(write);
        il.Append(Instruction.Create(OpCodes.Ldfld, before));
        il.Append(Instruction.Create(OpCodes.Call, setScale));
        il.Append(ret);
        type.Methods.Add(method);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"slowdown-restore-on-disable {typeName}: OnDisable restores the scale "
                          + "when the owner is deactivated or destroyed");
        return 0;
    }

    /// <summary>
    /// guard-horizontal-nav — a `MenuList` must not swallow D-pad Left/Right it cannot use.
    ///
    /// `MenuList.Update` unconditionally reads the horizontal edge
    /// (`InputController.GetHorizontalAxisContinuous()`), and `InputEntry.GetKeyDown` marks the
    /// crossing `InputConsumed`, so any screen that reads the same edge in its own `Update` loses
    /// it whenever the list's `Update` runs first. That was the options menu: `BaseOptions` has no
    /// `ConnectedMenuLeft`/`Right`, `SpecialBehaviorOnHorizontalBounds` is false and it is a
    /// single-list menu, so `ChangeSelectionHorizontaly` provably does nothing — yet it ate the
    /// press, and `OptionsMenu.Update` could never change a value with the pad (MS-116).
    ///
    /// Skip the whole horizontal block when the list has nothing to do with the edge:
    ///
    ///     if (ConnectedMenuLeft != null || ConnectedMenuRight != null ||
    ///         SpecialBehaviorOnHorizontalBounds || ActiveListCount > 1) {
    ///         …original GetHorizontalAxisContinuous block…
    ///     }
    ///
    /// The controls are unchanged: `StatusMenu` sets the neighbours, `PagedMenuList` and the
    /// ingame summary set the special behaviour, and multi-list screens (input page, skills) have
    /// `ActiveListCount > 1`. Screens that read the edge themselves (Options, Map, Trade) now get
    /// it, which is what the PC build does.
    ///
    ///     guard-horizontal-nav <in> <out> --method MenuList::Update
    /// </summary>
    private static int GuardHorizontalNav(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("usage: msrewriter guard-horizontal-nav <in.dll> <out.dll> "
                                    + "--method Type::Name");
            return 1;
        }
        string inPath = args[0], outPath = args[1], methodSpec = null;
        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] == "--method") methodSpec = args[++i];
            else
            {
                Console.Error.WriteLine($"guard-horizontal-nav: unknown option {args[i]}");
                return 1;
            }
        }
        if (methodSpec == null)
        {
            Console.Error.WriteLine("guard-horizontal-nav: need --method");
            return 1;
        }

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        int split = methodSpec.LastIndexOf("::", StringComparison.Ordinal);
        var type = split < 0 ? null : module.GetType(methodSpec[..split]);
        var method = type?.Methods.FirstOrDefault(m => m.Name == methodSpec[(split + 2)..] && m.HasBody);
        if (type == null || method == null)
        {
            Console.Error.WriteLine($"guard-horizontal-nav: method not found: {methodSpec}");
            return 1;
        }

        var instructions = method.Body.Instructions;
        int horizontal = -1;
        for (int i = 0; i < instructions.Count; i++)
        {
            if (instructions[i].Operand is MethodReference callee &&
                callee.Name == "GetHorizontalAxisContinuous")
            {
                if (horizontal >= 0)
                {
                    Console.Error.WriteLine($"guard-horizontal-nav: {methodSpec} has two "
                                            + "GetHorizontalAxisContinuous calls");
                    return 1;
                }
                horizontal = i;
            }
        }
        if (horizontal < 1 || instructions[horizontal - 1].Operand is not MethodReference owner ||
            owner.Name != "get_Instance")
        {
            Console.Error.WriteLine($"guard-horizontal-nav: {methodSpec} has no horizontal block");
            return 1;
        }

        // The block must end with `callvirt ChangeSelectionHorizontaly; ret` — the guard jumps
        // straight to that ret when the list cannot use the edge.
        int change = -1;
        for (int i = horizontal + 1; i < instructions.Count; i++)
        {
            if (instructions[i].Operand is MethodReference changed &&
                changed.Name == "ChangeSelectionHorizontaly")
            {
                change = i;
                break;
            }
        }
        if (change < 0 || change + 1 >= instructions.Count ||
            instructions[change + 1].OpCode != OpCodes.Ret)
        {
            Console.Error.WriteLine($"guard-horizontal-nav: {methodSpec} does not end its "
                                    + "horizontal block with ChangeSelectionHorizontaly; ret");
            return 1;
        }

        var leftGetter = type.Methods.FirstOrDefault(m => m.Name == "get_ConnectedMenuLeft");
        var rightGetter = type.Methods.FirstOrDefault(m => m.Name == "get_ConnectedMenuRight");
        var listCountGetter = type.Methods.FirstOrDefault(m => m.Name == "get_ActiveListCount");
        var special = type.Fields.FirstOrDefault(f => f.Name == "SpecialBehaviorOnHorizontalBounds");
        if (leftGetter == null || rightGetter == null || listCountGetter == null || special == null)
        {
            Console.Error.WriteLine("guard-horizontal-nav: cannot resolve "
                                    + "ConnectedMenuLeft/ConnectedMenuRight/ActiveListCount/"
                                    + "SpecialBehaviorOnHorizontalBounds");
            return 1;
        }

        var start = instructions[horizontal - 1];
        var end = instructions[change + 1];
        // Idempotent: the guard's own field read sits right before the block.
        for (int i = Math.Max(0, horizontal - 20); i < horizontal; i++)
        {
            if (instructions[i].Operand is FieldReference f && f.Name == "SpecialBehaviorOnHorizontalBounds")
            {
                Console.WriteLine($"guard-horizontal-nav {methodSpec}: already applied");
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
                module.Write(outPath);
                return 0;
            }
        }

        var il = method.Body.GetILProcessor();
        var allowed = start;   // branch target: the original block
        var guardStart = Instruction.Create(OpCodes.Ldarg_0);
        var inserted = new List<Instruction>
        {
            guardStart,
            Instruction.Create(OpCodes.Call, leftGetter),
            Instruction.Create(OpCodes.Brtrue, allowed),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Call, rightGetter),
            Instruction.Create(OpCodes.Brtrue, allowed),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldfld, special),
            Instruction.Create(OpCodes.Brtrue, allowed),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Call, listCountGetter),
            Instruction.Create(OpCodes.Ldc_I4_1),
            Instruction.Create(OpCodes.Cgt),
            Instruction.Create(OpCodes.Brtrue, allowed),
            Instruction.Create(OpCodes.Br, end),
        };

        // Retarget every *existing* branch that entered the horizontal block so it enters the
        // guard instead. Without this the "vertical == 0" fall-through (`brfalse start`) jumps
        // past the guard and the block runs unconditionally, which is exactly the bug being fixed
        // — the guard has to run on the ordinary no-vertical-edge frame.
        int retargeted = 0;
        foreach (var instruction in instructions)
        {
            if (!(instruction.Operand is Instruction target) || !ReferenceEquals(target, start)) continue;
            instruction.Operand = guardStart;
            retargeted++;
        }
        if (retargeted == 0)
        {
            Console.Error.WriteLine($"guard-horizontal-nav: {methodSpec} has no branch into the "
                                    + "horizontal block; the guard would never run");
            return 1;
        }

        foreach (var instruction in inserted)
        {
            il.InsertBefore(start, instruction);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"guard-horizontal-nav {methodSpec}: skips the horizontal edge when the "
                          + $"list has no neighbours, no special behaviour and one list "
                          + $"({retargeted} entry branch(es) moved)");
        return 0;
    }

    /// <summary>
    /// lint-generic-members — reject member references that IL2CPP cannot resolve.
    ///
    /// A `MemberRef` whose declaring type is a generic **instance** (`List<string>`) must carry
    /// the generic parameter form in its signature (`!0 get_Item(int32)`), which is what every
    /// C# compiler emits and what IL2CPP instantiates. A hand-built Cecil reference that writes
    /// the *concrete* type instead (`string get_Item(int32)`) resolves fine at build time and
    /// then throws on device: `Error: called non-existent method
    /// List`1<string>::get_Item(System.Int32)` (run 103, `MS-114`).
    ///
    /// The check: for every method reference on a generic instance, resolve the method on the
    /// generic type definition and require that any position the definition declares as a generic
    /// parameter is also a generic parameter in the reference. `GenericInstanceMethod` refs
    /// (`Enumerable.Any<T>`) legitimately carry concrete arguments and are skipped.
    ///
    ///     msrewriter lint-generic-members <in.dll> [--path DIR]...
    /// </summary>
    private static int LintGenericMembers(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("usage: msrewriter lint-generic-members <in.dll> [--path DIR]...");
            return 1;
        }

        var resolver = new DirectoryAssemblyResolver();
        resolver.Index(Path.GetDirectoryName(Path.GetFullPath(args[0]))!);
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] == "--path" && i + 1 < args.Length) resolver.Index(args[i + 1]);
        }
        using var module = ModuleDefinition.ReadModule(
            args[0], new ReaderParameters { InMemory = true, AssemblyResolver = resolver });
        int checkedRefs = 0, findings = 0;
        foreach (var reference in module.GetMemberReferences())
        {
            if (!(reference is MethodReference mr) || mr is GenericInstanceMethod) continue;
            if (!(mr.DeclaringType is GenericInstanceType instance)) continue;
            var definitionType = instance.ElementType.Resolve();
            if (definitionType == null) continue;
            var definition = definitionType.Methods.FirstOrDefault(
                m => m.Name == mr.Name && m.Parameters.Count == mr.Parameters.Count);
            if (definition == null)
            {
                Console.Error.WriteLine($"UNDEFINED {mr.FullName} (no matching method on "
                                        + $"{definitionType.FullName})");
                findings++;
                continue;
            }
            checkedRefs++;
            if (IsMismatch(definition.ReturnType, mr.ReturnType))
            {
                Console.Error.WriteLine($"CONCRETE {mr.FullName}: return type is a generic parameter "
                                        + $"in {definitionType.Name}.{definition.Name}");
                findings++;
                continue;
            }
            for (int i = 0; i < definition.Parameters.Count; i++)
            {
                if (IsMismatch(definition.Parameters[i].ParameterType, mr.Parameters[i].ParameterType))
                {
                    Console.Error.WriteLine($"CONCRETE {mr.FullName}: parameter {i} is a generic "
                                            + $"parameter in {definitionType.Name}.{definition.Name}");
                    findings++;
                    break;
                }
            }
        }

        if (findings > 0)
        {
            Console.Error.WriteLine($"lint-generic-members: {findings} unresolvable member "
                                    + $"reference(s) in {Path.GetFileName(args[0])}");
            return 1;
        }
        Console.WriteLine($"lint-generic-members: {checkedRefs} generic-instance member "
                          + "reference(s) are compiler-shaped");
        return 0;

        // A reference type is wrong when the definition declares a generic parameter but the
        // reference substituted a concrete (or differently-shaped) type. Arrays/byrefs of a
        // generic parameter are fine too.
        static bool IsMismatch(TypeReference definition, TypeReference reference)
        {
            if (definition is GenericParameter)
            {
                return !(reference is GenericParameter);
            }
            return false;
        }
    }

    /// <summary>
    /// options-row-confirm — give a value row that has no confirm handler a Confirm path.
    ///
    /// `OptionsMenu.Update` changes a value row with Left/Right only, and `ChangeCurrentValue`
    /// already has a case for every row it shows. `OnOptionsSelected` (the Confirm handler) has a
    /// case for every boolean except `NGOptions` ("Advanced Game Modes"), so that row is the only
    /// one a pad cannot change on this port: the horizontal edge is consumed by the options
    /// `MenuList` before `OptionsMenu.Update` sees it (device report 2026-11-23, MS-114).
    ///
    /// This prepends the exact toggle the Left/Right path performs, so Confirm works on that row
    /// like it does on Screen Shake / Preview Dodge Chance / Timer. Nothing else changes: the
    /// NG+ branch still disables the row (`MenuList.ItemSelected` returns before this code), and
    /// the row keeps its Left/Right path for builds where horizontal input reaches it.
    ///
    /// The row name is read from the method's **own first local** (`string text =
    /// optionNames[GetCurrentOptionIndex()];`, emitted as `... callvirt get_Item; stloc.0`).
    /// Do not re-read the list here: a hand-built `MethodReference` to
    /// `List<string>::get_Item` resolves at build time but IL2CPP then throws
    /// "called non-existent method List`1<string>::get_Item" at runtime (run 103), because the
    /// compiler emits `!0 get_Item(int32)` on the generic *instance* and a concrete
    /// `string get_Item(int32)` is not the same method. `ldloc.0` + `string::op_Equality` has no
    /// generic surface at all.
    ///
    ///     if (text == row) {
    ///         OptionsManager.Instance.OptionsData.AlternateGameModes = !…;
    ///         RefreshPage();
    ///         return;
    ///     }
    ///
    ///     options-row-confirm <in> <out> --method Type::Name --row "NGOptions" --field Field
    /// </summary>
    private static int OptionsRowConfirm(string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine("usage: msrewriter options-row-confirm <in.dll> <out.dll> "
                                    + "--method Type::Name --row \"NGOptions\" --field FieldName");
            return 1;
        }

        string inPath = args[0], outPath = args[1], methodSpec = null, row = null, fieldName = null;
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--method": methodSpec = args[++i]; break;
                case "--row": row = args[++i]; break;
                case "--field": fieldName = args[++i]; break;
                default:
                    Console.Error.WriteLine($"options-row-confirm: unknown option {args[i]}");
                    return 1;
            }
        }
        if (methodSpec == null || row == null || fieldName == null)
        {
            Console.Error.WriteLine("options-row-confirm: need --method, --row and --field");
            return 1;
        }

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        int split = methodSpec.LastIndexOf("::", StringComparison.Ordinal);
        var type = split < 0 ? null : module.GetType(methodSpec[..split]);
        var method = type?.Methods.FirstOrDefault(m => m.Name == methodSpec[(split + 2)..] && m.HasBody);
        if (type == null || method == null)
        {
            Console.Error.WriteLine($"options-row-confirm: method not found: {methodSpec}");
            return 1;
        }
        if (method.Parameters.Count != 1 || method.ReturnType.MetadataType != MetadataType.Void)
        {
            Console.Error.WriteLine($"options-row-confirm: {methodSpec} is not void(MenuListItem)");
            return 1;
        }
        if (method.Body.Variables.Count == 0 ||
            method.Body.Variables[0].VariableType.MetadataType != MetadataType.String)
        {
            Console.Error.WriteLine($"options-row-confirm: {methodSpec} local 0 is not a string");
            return 1;
        }
        if (method.Body.HasExceptionHandlers)
        {
            // Inserting before the body cannot disturb handler boundaries: Cecil keeps them tied
            // to instruction objects, so a try/finally (the Resolution foreach) simply starts
            // after this prologue. Note it so the build log says why.
            Console.WriteLine($"options-row-confirm {methodSpec}: {method.Body.ExceptionHandlers.Count} "
                              + "exception handler(s); inserting before the try region");
        }

        var managerType = module.GetType(type.Namespace == null || type.Namespace.Length == 0
            ? "OptionsManager" : $"{type.Namespace}.OptionsManager");
        var instanceGetter = managerType?.Properties.FirstOrDefault(p => p.Name == "Instance")?.GetMethod;
        var optionsData = managerType?.Fields.FirstOrDefault(f => f.Name == "OptionsData");
        var dataType = optionsData?.FieldType.Resolve();
        var flagField = dataType?.Fields.FirstOrDefault(f => f.Name == fieldName);
        var refresh = type.Methods.FirstOrDefault(m => m.Name == "RefreshPage"
                                                     && m.Parameters.Count == 0
                                                     && m.ReturnType.MetadataType == MetadataType.Void);
        if (refresh == null || instanceGetter == null || optionsData == null || flagField == null ||
            flagField.FieldType.MetadataType != MetadataType.Boolean)
        {
            Console.Error.WriteLine($"options-row-confirm: cannot resolve the members "
                                    + $"(RefreshPage={refresh != null}, OptionsManager.Instance={instanceGetter != null}, "
                                    + $"OptionsData={optionsData != null}, {fieldName}={flagField != null})");
            return 1;
        }
        // The row name must be the one the value-change path switches on, or the injected branch
        // would silently never match.
        var changeMethod = type.Methods.FirstOrDefault(m => m.Name == "ChangeCurrentValue");
        if (changeMethod == null || !changeMethod.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == row))
        {
            Console.Error.WriteLine($"options-row-confirm: ChangeCurrentValue has no '{row}' case");
            return 1;
        }

        var textLocal = method.Body.Variables[0];
        // Anchor on the original store of the row name, and require the compiler shape in front
        // of it: ldarg.0; ldfld optionNames; …; callvirt get_Item; stloc.0 (`stloc.0` is its own
        // single-byte opcode with no operand).
        int storeIndex = -1;
        for (int i = 0; i < method.Body.Instructions.Count; i++)
        {
            var candidate = method.Body.Instructions[i];
            bool storesText = candidate.OpCode == OpCodes.Stloc_0 ||
                              ((candidate.OpCode == OpCodes.Stloc || candidate.OpCode == OpCodes.Stloc_S) &&
                               ReferenceEquals(candidate.Operand, textLocal));
            if (!storesText) continue;
            storeIndex = i;
            break;
        }
        if (storeIndex < 4 ||
            method.Body.Instructions[storeIndex - 1].OpCode != OpCodes.Callvirt ||
            !(method.Body.Instructions[storeIndex - 1].Operand is MethodReference getItem) ||
            getItem.Name != "get_Item")
        {
            Console.Error.WriteLine($"options-row-confirm: {methodSpec} does not start with "
                                    + "`text = optionNames[GetCurrentOptionIndex()]`");
            return 1;
        }

        // Idempotent: look for the row literal our branch adds.
        if (method.Body.Instructions.Take(storeIndex + 24).Any(
                i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == row))
        {
            Console.WriteLine($"options-row-confirm {methodSpec}: already applied");
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
            module.Write(outPath);
            return 0;
        }

        var stringType = module.TypeSystem.String;
        var equality = new MethodReference("op_Equality", module.TypeSystem.Boolean, stringType)
        {
            HasThis = false,
        };
        equality.Parameters.Add(new ParameterDefinition(stringType));
        equality.Parameters.Add(new ParameterDefinition(stringType));

        var il = method.Body.GetILProcessor();
        var after = method.Body.Instructions[storeIndex + 1];
        var inserted = new List<Instruction>
        {
            Instruction.Create(OpCodes.Ldloc, textLocal),
            Instruction.Create(OpCodes.Ldstr, row),
            Instruction.Create(OpCodes.Call, equality),
            Instruction.Create(OpCodes.Brfalse, after),
            // Same objects the NG+ branch reads: OptionsManager.Instance.OptionsData.
            Instruction.Create(OpCodes.Call, instanceGetter),
            Instruction.Create(OpCodes.Ldfld, optionsData),
            Instruction.Create(OpCodes.Dup),
            Instruction.Create(OpCodes.Ldfld, flagField),
            Instruction.Create(OpCodes.Ldc_I4_0),
            Instruction.Create(OpCodes.Ceq),
            Instruction.Create(OpCodes.Stfld, flagField),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Call, refresh),
            Instruction.Create(OpCodes.Ret),
        };
        foreach (var instruction in inserted)
        {
            il.InsertBefore(after, instruction);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"options-row-confirm {methodSpec}: '{row}' also toggles on confirm");
        return 0;
    }

    /// <summary>
    /// inject-pinvoke — add a static P/Invoke method to the game assembly.
    ///
    /// A call from game IL into the separately built compat assembly crashed the 2018.2 IL2CPP
    /// converter (`AccessViolationException` in ConvertAssemblies), so when a native call has to
    /// be reachable from game IL it is emitted here instead: no AssemblyRef is added and IL2CPP
    /// writes the P/Invoke wrapper for the module it already converts. Use `__Internal` as the
    /// library so the symbol links against the stub library already in the module's link line; a
    /// library name is a runtime module load (`DllNotFoundException: 'SceKernel'`, run 48).
    ///
    /// The shape is the common `int function(int)`: static, one `int`, returns `void`.
    /// Unused since the Exit bridge was dropped (`MS-105`); kept for the touch bridge (`MS-107`),
    /// which needs `sceTouchPeek` reachable from the game.
    ///
    ///     inject-pinvoke <in> <out> --type MS.Vita.Native --method TouchPeek
    ///                    --library __Internal --entry sceTouchPeek
    /// </summary>
    private static int InjectPInvoke(string[] args)
    {
        if (args.Length < 6)
        {
            Console.Error.WriteLine("usage: msrewriter inject-pinvoke <in.dll> <out.dll> "
                                    + "--type NS.Type --method Name --library Lib --entry Entry");
            return 1;
        }
        string inPath = args[0], outPath = args[1];
        string typeName = null, methodName = null, library = null, entry = null;
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--type": typeName = args[++i]; break;
                case "--method": methodName = args[++i]; break;
                case "--library": library = args[++i]; break;
                case "--entry": entry = args[++i]; break;
                default:
                    Console.Error.WriteLine($"inject-pinvoke: unknown option {args[i]}");
                    return 1;
            }
        }
        if (typeName == null || methodName == null || library == null || entry == null)
        {
            Console.Error.WriteLine("inject-pinvoke: need --type, --method, --library and --entry");
            return 1;
        }

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        if (module.GetType(typeName) != null)
        {
            Console.Error.WriteLine($"inject-pinvoke: {typeName} already exists");
            return 1;
        }

        int dot = typeName.LastIndexOf('.');
        string ns = dot < 0 ? "" : typeName[..dot];
        string name = dot < 0 ? typeName : typeName[(dot + 1)..];
        var type = new TypeDefinition(ns, name,
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed |
            TypeAttributes.BeforeFieldInit, module.TypeSystem.Object);
        module.Types.Add(type);

        var moduleRef = module.ModuleReferences.FirstOrDefault(m => m.Name == library);
        if (moduleRef == null)
        {
            moduleRef = new ModuleReference(library);
            module.ModuleReferences.Add(moduleRef);
        }

        var method = new MethodDefinition(methodName,
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.PInvokeImpl,
            module.TypeSystem.Void);
        method.Parameters.Add(new ParameterDefinition("status", ParameterAttributes.None,
                                                     module.TypeSystem.Int32));
        method.PInvokeInfo = new PInvokeInfo(PInvokeAttributes.CallConvCdecl, entry, moduleRef);
        method.ImplAttributes |= MethodImplAttributes.PreserveSig;
        type.Methods.Add(method);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"inject-pinvoke {typeName}::{methodName}(int) -> {library}!{entry}");
        return 0;
    }

    /// <summary>
    /// drop-menu-item — leave one item out of a runtime-built menu list.
    ///
    /// `MainMenu::Start` builds the title menu by calling `MenuList::AddMenuItem(item, -1)` once
    /// per item. The PC build has an Exit item; a Vita game is left through the PS button's
    /// LiveArea menu, and a native exit from this player tears the process down inside Unity's
    /// `pthread.suprx` (runs 50–52), so the port has no Exit item. Removing a call site in IL is
    /// not possible with a source-level edit, and the call is the only place that decides the
    /// item is in the navigation list: `project` (scene_rules) switches the authored GameObject
    /// off, and this turns the four-instruction add sequence into `nop`s so the item is never
    /// added (an inactive item that is still in `Lists` would be selectable and invisible).
    ///
    ///     drop-menu-item <in> <out> --method Type::Name --field Field
    ///
    /// The method body is patched in place, so instruction offsets and branch targets do not
    /// move. The op fails if the field or the add call is not there, so a game update cannot
    /// silently bring the item back.
    /// </summary>
    private static int DropMenuItem(string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine("usage: msrewriter drop-menu-item <in.dll> <out.dll> "
                                    + "--method Type::Name --field Field");
            return 1;
        }
        string inPath = args[0], outPath = args[1], methodSpec = null, fieldName = null;
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--method": methodSpec = args[++i]; break;
                case "--field": fieldName = args[++i]; break;
                default:
                    Console.Error.WriteLine($"drop-menu-item: unknown option {args[i]}");
                    return 1;
            }
        }
        if (methodSpec == null || fieldName == null)
        {
            Console.Error.WriteLine("drop-menu-item: need --method and --field");
            return 1;
        }

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        int split = methodSpec.LastIndexOf("::", StringComparison.Ordinal);
        var type = split < 0 ? null : module.GetType(methodSpec[..split]);
        var method = type?.Methods.FirstOrDefault(m => m.Name == methodSpec[(split + 2)..]);
        if (method == null || !method.HasBody)
        {
            Console.Error.WriteLine($"drop-menu-item: method not found: {methodSpec}");
            return 1;
        }
        var field = type!.Fields.FirstOrDefault(f => f.Name == fieldName);
        if (field == null)
        {
            Console.Error.WriteLine($"drop-menu-item: field not found: {type.FullName}::{fieldName}");
            return 1;
        }

        static bool IsIntConst(Instruction ins) => ins.OpCode == OpCodes.Ldc_I4_M1
            || ins.OpCode == OpCodes.Ldc_I4_0 || ins.OpCode == OpCodes.Ldc_I4_1
            || ins.OpCode == OpCodes.Ldc_I4_2 || ins.OpCode == OpCodes.Ldc_I4_3
            || ins.OpCode == OpCodes.Ldc_I4_4 || ins.OpCode == OpCodes.Ldc_I4_5
            || ins.OpCode == OpCodes.Ldc_I4_6 || ins.OpCode == OpCodes.Ldc_I4_7
            || ins.OpCode == OpCodes.Ldc_I4_8 || ins.OpCode == OpCodes.Ldc_I4_S
            || ins.OpCode == OpCodes.Ldc_I4;

        // The call shape is
        //     ldarg.0; ldfld MenuList; ldarg.0; ldfld <field>; ldc.i4 -1; callvirt AddMenuItem
        // so the sequence pushes the list, the item and the list index; six instructions, and all
        // six become `nop` or the stack is left unbalanced.
        var body = method.Body.Instructions;
        int patched = 0;
        for (int i = 5; i < body.Count; i++)
        {
            var call = body[i];
            if ((call.OpCode != OpCodes.Callvirt && call.OpCode != OpCodes.Call)
                || call.Operand is not MethodReference target
                || target.Name != "AddMenuItem"
                || target.DeclaringType?.Name != "MenuList")
            {
                continue;
            }
            var index = body[i - 1];
            var load = body[i - 2];
            var itemSelf = body[i - 3];
            var list = body[i - 4];
            var listSelf = body[i - 5];
            if (!IsIntConst(index) || load.OpCode != OpCodes.Ldfld
                || itemSelf.OpCode != OpCodes.Ldarg_0
                || list.OpCode != OpCodes.Ldfld
                || listSelf.OpCode != OpCodes.Ldarg_0)
            {
                continue;
            }
            if (load.Operand is not FieldReference loaded
                || loaded.Name != field.Name
                || loaded.DeclaringType?.FullName != field.DeclaringType.FullName)
            {
                continue;
            }
            // In place: `nop` keeps the body length and every branch target valid.
            foreach (var ins in new[] { listSelf, list, itemSelf, load, index, call })
            {
                ins.OpCode = OpCodes.Nop;
                ins.Operand = null;
            }
            patched++;
        }

        if (patched == 0)
        {
            Console.Error.WriteLine($"drop-menu-item: no AddMenuItem({type.FullName}::{field.Name}) "
                                    + $"call in {methodSpec}");
            return 1;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"drop-menu-item {methodSpec}: {field.Name} left out ({patched} call site(s))");
        return 0;
    }

    /// <summary>
    /// replace-int-const — replace one integer constant in a method body.
    ///
    /// `OptionsMenu::SetVSync` disables the FPS Cap row at `Captions.Lists[0][4]`/`BaseOptions…[4]`.
    /// With the Screen Mode row removed the video page has four rows, so the FPS Cap row is index
    /// 3; the two `ldc.i4.4` immediates become `ldc.i4.3` and the original behaviour (disable the
    /// cap while VSync is on) is preserved. Selected by value, so an unrelated constant cannot be
    /// hit by accident, and the op fails if the constant is gone.
    ///
    ///     replace-int-const <in> <out> --method Type::Name --from 4 --to 3
    /// </summary>
    private static int ReplaceIntConst(string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine("usage: msrewriter replace-int-const <in.dll> <out.dll> "
                                    + "--method Type::Name --from N --to M");
            return 1;
        }
        string inPath = args[0], outPath = args[1], methodSpec = null;
        int? from = null, to = null;
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--method": methodSpec = args[++i]; break;
                case "--from": from = int.Parse(args[++i]); break;
                case "--to": to = int.Parse(args[++i]); break;
                default:
                    Console.Error.WriteLine($"replace-int-const: unknown option {args[i]}");
                    return 1;
            }
        }
        if (methodSpec == null || !from.HasValue || !to.HasValue)
        {
            Console.Error.WriteLine("replace-int-const: need --method, --from and --to");
            return 1;
        }

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        int split = methodSpec.LastIndexOf("::", StringComparison.Ordinal);
        var type = split < 0 ? null : module.GetType(methodSpec[..split]);
        var method = type?.Methods.FirstOrDefault(m => m.Name == methodSpec[(split + 2)..]);
        if (method == null || !method.HasBody)
        {
            Console.Error.WriteLine($"replace-int-const: method not found: {methodSpec}");
            return 1;
        }

        var il = method.Body.GetILProcessor();
        int replaced = 0;
        foreach (var instruction in method.Body.Instructions.ToList())
        {
            int? value = null;
            if (instruction.OpCode == OpCodes.Ldc_I4_0) value = 0;
            else if (instruction.OpCode == OpCodes.Ldc_I4_1) value = 1;
            else if (instruction.OpCode == OpCodes.Ldc_I4_2) value = 2;
            else if (instruction.OpCode == OpCodes.Ldc_I4_3) value = 3;
            else if (instruction.OpCode == OpCodes.Ldc_I4_4) value = 4;
            else if (instruction.OpCode == OpCodes.Ldc_I4_5) value = 5;
            else if (instruction.OpCode == OpCodes.Ldc_I4_6) value = 6;
            else if (instruction.OpCode == OpCodes.Ldc_I4_7) value = 7;
            else if (instruction.OpCode == OpCodes.Ldc_I4_8) value = 8;
            else if (instruction.OpCode == OpCodes.Ldc_I4_M1) value = -1;
            else if ((instruction.OpCode == OpCodes.Ldc_I4_S || instruction.OpCode == OpCodes.Ldc_I4)
                     && instruction.Operand != null) value = Convert.ToInt32(instruction.Operand);
            if (value != from) continue;
            il.Replace(instruction, Instruction.Create(OpCodes.Ldc_I4, to.Value));
            replaced++;
        }
        if (replaced == 0)
        {
            Console.Error.WriteLine($"replace-int-const: {methodSpec} has no ldc.i4 {from}");
            return 1;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"replace-int-const {methodSpec}: {from} -> {to} ({replaced} site(s))");
        return 0;
    }

    /// <summary>
    /// redirect-call — point every call to one method at another, e.g. `Application.Quit()` at the
    /// native exit (MS-105).
    ///
    /// The replacement is resolved from the helper assembly and referenced by hand against this
    /// module's mscorlib, the same way `options-persist` does it: importing the helper's own
    /// MethodDefinition would drag its 2.0.0.0 mscorlib reference into a 4.0.0.0 assembly.
    ///
    ///     redirect-call <in> <out> [--method Type::Name] --call Type::Name
    ///                   --to Type::Name [--helper MS.Vita.Boot.dll]
    /// </summary>
    /// <summary>
    ///     replace-call-bool &lt;in.dll&gt; &lt;out.dll&gt; --call Type::Name --value true|false
    ///                       [--method Type::Name ...]
    ///     Replace a call returning bool with a constant. Used to force Application.isFocused
    ///     true in the menu-input methods: on PSP2 the property returns false, so
    ///     InputController.Update and MouseEventHandler.Update drop every mouse/touch click while
    ///     PlayerController (world movement) and MapMenu (edge-scroll) keep working.
    /// </summary>
    private static int ReplaceCallBool(string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine("usage: msrewriter replace-call-bool <in.dll> <out.dll> "
                                    + "--call Type::Name --value true|false [--method Type::Name ...]");
            return 1;
        }
        string inPath = args[0], outPath = args[1], callSpec = null;
        bool value = false;
        var methodSpecs = new List<string>();
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--call": callSpec = args[++i]; break;
                case "--method": methodSpecs.Add(args[++i]); break;
                case "--value":
                    string raw = args[++i];
                    if (raw != "true" && raw != "false")
                    {
                        Console.Error.WriteLine($"replace-call-bool: --value must be true or false, got {raw}");
                        return 1;
                    }
                    value = raw == "true";
                    break;
                default:
                    Console.Error.WriteLine($"replace-call-bool: unknown option {args[i]}");
                    return 1;
            }
        }
        if (callSpec == null)
        {
            Console.Error.WriteLine("replace-call-bool: need --call");
            return 1;
        }
        int split = callSpec.LastIndexOf("::", StringComparison.Ordinal);
        if (split < 0)
        {
            Console.Error.WriteLine($"replace-call-bool: expected Type::Method in --call: {callSpec}");
            return 1;
        }
        string callTypeName = callSpec[..split], callName = callSpec[(split + 2)..];

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        int sites = 0;
        foreach (var type in module.GetTypes())
        {
            foreach (var method in type.Methods)
            {
                if (!method.HasBody) continue;
                if (methodSpecs.Count > 0)
                {
                    string fullName = $"{type.FullName}::{method.Name}";
                    if (!methodSpecs.Contains(fullName)) continue;
                }
                var il = method.Body.GetILProcessor();
                foreach (var instruction in method.Body.Instructions.ToList())
                {
                    if (instruction.OpCode != OpCodes.Call && instruction.OpCode != OpCodes.Callvirt) continue;
                    if (instruction.Operand is not MethodReference target) continue;
                    if (target.Name != callName) continue;
                    if (target.DeclaringType.Name != callTypeName &&
                        target.DeclaringType.FullName != callTypeName) continue;
                    il.Replace(instruction, Instruction.Create(value ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
                    sites++;
                    Console.WriteLine($"replace-call-bool {type.FullName}::{method.Name}: "
                                      + $"{callSpec} -> {(value ? "true" : "false")}");
                }
            }
        }
        if (sites == 0)
        {
            Console.Error.WriteLine($"replace-call-bool: no call to {callSpec} found");
            return 1;
        }
        if (methodSpecs.Count > 0)
        {
            foreach (string spec in methodSpecs)
            {
                int s = spec.LastIndexOf("::", StringComparison.Ordinal);
                string typeName = s < 0 ? spec : spec[..s];
                string methodName = s < 0 ? "" : spec[(s + 2)..];
                bool found = false;
                foreach (var type in module.GetTypes())
                {
                    if (type.FullName != typeName) continue;
                    foreach (var method in type.Methods)
                        if (method.Name == methodName) { found = true; break; }
                }
                if (!found) Console.Error.WriteLine($"replace-call-bool: warning: method not found: {spec}");
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"replace-call-bool: {sites} site(s) {callSpec} -> {(value ? "true" : "false")}");
        return 0;
    }

    private static int RedirectCall(string[] args)
    {
        if (args.Length < 6)
        {
            Console.Error.WriteLine("usage: msrewriter redirect-call <in.dll> <out.dll> "
                                    + "[--method Type::Name] --call Type::Name --to Type::Name "
                                    + "[--helper MS.Vita.Boot.dll]");
            return 1;
        }
        string inPath = args[0], outPath = args[1], scope = null, callSpec = null, toSpec = null, helperPath = null;
        int? pushInt = null;
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--method": scope = args[++i]; break;
                case "--call": callSpec = args[++i]; break;
                case "--to": toSpec = args[++i]; break;
                case "--helper": helperPath = args[++i]; break;
                case "--push-int": pushInt = int.Parse(args[++i]); break;
                default:
                    Console.Error.WriteLine($"redirect-call: unknown option {args[i]}");
                    return 1;
            }
        }
        if (callSpec == null || toSpec == null)
        {
            Console.Error.WriteLine("redirect-call: need --call and --to");
            return 1;
        }
        static (string Type, string Name) Split(string spec, string what)
        {
            int split = spec.LastIndexOf("::", StringComparison.Ordinal);
            if (split < 0) throw new ArgumentException($"{what} must be Type::Name: {spec}");
            return (spec[..split], spec[(split + 2)..]);
        }

        var (callTypeName, callName) = Split(callSpec, "--call");
        var (toTypeName, toName) = Split(toSpec, "--to");

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });

        // A target that already exists in this module needs no AssemblyRef at all. MS-105 uses
        // this: the P/Invoke is injected into the game assembly, because a call from game IL into
        // the separately-built compat assembly crashed the 2018.2 IL2CPP converter.
        int wantParams = pushInt.HasValue ? 1 : 0;
        MethodReference methodRef;
        var localType = module.GetType(toTypeName);
        if (localType != null)
        {
            var localMethod = localType.Methods.FirstOrDefault(
                m => m.Name == toName && m.IsStatic && m.Parameters.Count == wantParams);
            if (localMethod == null)
            {
                Console.Error.WriteLine($"redirect-call: {toSpec} is not a static {wantParams}-param method "
                                        + "in this assembly");
                return 1;
            }
            if (wantParams == 1 && localMethod.Parameters[0].ParameterType.MetadataType != MetadataType.Int32)
            {
                Console.Error.WriteLine("redirect-call: --push-int target parameter must be int");
                return 1;
            }
            methodRef = localMethod;
        }
        else
        {
            helperPath ??= Path.Combine(
                Path.GetDirectoryName(Path.GetFullPath(inPath))!, "MS.Vita.Boot.dll");
            if (!File.Exists(helperPath))
            {
                Console.Error.WriteLine($"redirect-call: helper assembly not found: {helperPath}");
                return 1;
            }
            using var helper = ModuleDefinition.ReadModule(helperPath, new ReaderParameters { InMemory = true });
            var helperType = helper.GetType(toTypeName);
            var helperMethod = helperType?.Methods.FirstOrDefault(
                m => m.Name == toName && m.IsStatic && m.Parameters.Count == 0);
            if (helperMethod == null)
            {
                Console.Error.WriteLine($"redirect-call: {toSpec} not found in {helperPath} (static, 0 params)");
                return 1;
            }

            var helperAssembly = new AssemblyNameReference(
                helper.Assembly.Name.Name, helper.Assembly.Name.Version);
            if (!module.AssemblyReferences.Any(a => a.Name == helperAssembly.Name))
            {
                module.AssemblyReferences.Add(helperAssembly);
            }
            int dot = toTypeName.LastIndexOf('.');
            var typeRef = dot < 0
                ? new TypeReference("", toTypeName, module, helperAssembly)
                : new TypeReference(toTypeName[..dot], toTypeName[(dot + 1)..], module, helperAssembly);
            methodRef = new MethodReference(toName, module.TypeSystem.Void, typeRef) { HasThis = false };
        }

        int sites = 0;
        foreach (var type in module.GetTypes())
        {
            foreach (var method in type.Methods)
            {
                if (scope != null && $"{type.FullName}::{method.Name}" != scope) continue;
                if (!method.HasBody) continue;
                var il = method.Body.GetILProcessor();
                foreach (var instruction in method.Body.Instructions.ToList())
                {
                    if (instruction.OpCode != OpCodes.Call && instruction.OpCode != OpCodes.Callvirt) continue;
                    if (instruction.Operand is not MethodReference target) continue;
                    if (target.Name != callName) continue;
                    if (target.DeclaringType.Name != callTypeName &&
                        target.DeclaringType.FullName != callTypeName) continue;
                    if (pushInt.HasValue)
                    {
                        il.InsertBefore(instruction, Instruction.Create(OpCodes.Ldc_I4, pushInt.Value));
                    }
                    il.Replace(instruction, Instruction.Create(OpCodes.Call, methodRef));
                    sites++;
                    Console.WriteLine($"redirect-call {type.FullName}::{method.Name}: "
                                        + $"{callSpec} -> {toSpec}");
                }
            }
        }
        if (sites == 0)
        {
            Console.Error.WriteLine($"redirect-call: no call to {callSpec} found"
                                    + (scope == null ? "" : $" in {scope}"));
            return 1;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"redirect-call: {sites} site(s) {callSpec} -> {toSpec}");
        return 0;
    }

    private static int MethodReturn(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("usage: msrewriter method-return <in.dll> <out.dll> --method Type::Name [--value false|true|0|1|null]");
            return 1;
        }

        string inPath = args[0], outPath = args[1], spec = null, value = null;
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--method": spec = args[++i]; break;
                case "--value": value = args[++i]; break;
                default:
                    Console.Error.WriteLine($"method-return: unknown option {args[i]}");
                    return 1;
            }
        }
        if (spec == null)
        {
            Console.Error.WriteLine("method-return: need --method Type::Name");
            return 1;
        }

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        int split = spec.LastIndexOf("::", StringComparison.Ordinal);
        var type = split < 0 ? null : module.GetType(spec[..split]);
        var method = type?.Methods.FirstOrDefault(m => m.Name == spec[(split + 2)..] && m.Parameters.Count == 0);
        if (method == null || !method.HasBody)
        {
            Console.Error.WriteLine($"method-return: parameterless method not found: {spec}");
            return 1;
        }

        var body = new MethodBody(method);
        method.Body = body;
        body.InitLocals = false;
        var il = body.Instructions;
        var returnType = method.ReturnType.MetadataType;

        if (returnType == MetadataType.Void)
        {
            // nothing to push
        }
        else if (returnType == MetadataType.Boolean)
        {
            bool truthy = value == "true" || value == "1";
            il.Add(Instruction.Create(truthy ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
        }
        else if (returnType == MetadataType.Int32 || returnType == MetadataType.Int16 ||
                 returnType == MetadataType.Int64 || returnType == MetadataType.Byte)
        {
            int number = 0;
            if (value != null) int.TryParse(value, out number);
            il.Add(Instruction.Create(OpCodes.Ldc_I4, number));
            if (returnType == MetadataType.Int64) il.Add(Instruction.Create(OpCodes.Conv_I8));
        }
        else
        {
            il.Add(Instruction.Create(OpCodes.Ldnull));
        }
        il.Add(Instruction.Create(OpCodes.Ret));

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"method-return {spec} -> {(returnType == MetadataType.Void ? "void" : value ?? "null")}");
        return 0;
    }

    /// <summary>
    /// MS-402: remove the hot per-call Debug.Log in ButtonView::GetSpriteIDMapForGUID and cache
    /// the chosen map per controller GUID. The log prefix is five instructions
    /// (ldstr/ldarg.1/box/Call Concat/call Debug.Log); removing all five keeps the stack balanced
    /// because Debug.Log consumes the string and returns void. The original lookup is renamed to
    /// ...Uncached and a wrapper with the original name does the cache lookup, so the game's single
    /// call site is unchanged. The cache is lazily allocated on the first call only.
    /// </summary>
    private static int GlyphLogOff(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("usage: msrewriter glyph-log-off <in.dll> <out.dll> --method Type::Name");
            return 1;
        }
        string inPath = args[0], outPath = args[1], spec = null;
        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] == "--method") spec = args[++i];
            else { Console.Error.WriteLine($"glyph-log-off: unknown option {args[i]}"); return 1; }
        }
        if (spec == null || !spec.Contains("::"))
        {
            Console.Error.WriteLine("glyph-log-off: --method must be Type::Name");
            return 1;
        }

        using var module = ModuleDefinition.ReadModule(inPath, new ReaderParameters { InMemory = true });
        int split = spec.LastIndexOf("::", StringComparison.Ordinal);
        var type = module.GetType(spec[..split]);
        string originalName = spec[(split + 2)..];
        var method = type?.Methods.FirstOrDefault(m => m.Name == originalName && m.HasBody);
        if (method == null)
        {
            Console.Error.WriteLine($"glyph-log-off: method not found: {spec}");
            return 1;
        }
        if (type.Fields.Any(f => f.Name == "s_GUIDSpriteMapCache"))
        {
            Console.Error.WriteLine("glyph-log-off: cache field already present; refusing to apply twice");
            return 1;
        }

        var body = method.Body;
        var ins = body.Instructions;
        bool IsLogCall(Instruction i) => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr
            && mr.Name == "Log" && mr.DeclaringType?.FullName == "UnityEngine.Debug";
        bool IsConcat(Instruction i) => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr
            && mr.Name == "Concat" && mr.DeclaringType?.FullName == "System.String";
        if (ins.Count < 6 || ins[0].OpCode != OpCodes.Ldstr
            || (string)ins[0].Operand != "GetSpriteIDMapForGUID: "
            || ins[1].OpCode != OpCodes.Ldarg_1
            || ins[2].OpCode != OpCodes.Box || ins[2].Operand?.ToString() != "System.Guid"
            || !IsConcat(ins[3]) || !IsLogCall(ins[4]))
        {
            Console.Error.WriteLine($"glyph-log-off: {spec} no longer starts with the expected log prefix");
            return 1;
        }
        var prefix = new HashSet<Instruction>(ins.Take(5));
        foreach (var i in ins)
        {
            if (i.Operand is Instruction target && prefix.Contains(target)
                || i.Operand is Instruction[] targets && targets.Any(prefix.Contains))
            {
                Console.Error.WriteLine($"glyph-log-off: a branch targets the log prefix in {spec}");
                return 1;
            }
        }
        if (body.ExceptionHandlers.Count > 0)
        {
            Console.Error.WriteLine($"glyph-log-off: {spec} has exception handlers; refusing to rewrite");
            return 1;
        }
        for (int k = 0; k < 5; k++) ins.RemoveAt(0);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        module.Write(outPath);
        Console.WriteLine($"glyph-log-off {spec}: removed the per-call Debug.Log prefix "
                          + $"({ins.Count} instructions left)");
        return 0;
    }
}
