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
            Console.Error.WriteLine("usage: msrewriter <rename|info> ...");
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
                case "info":
                    return Info(args.Skip(1).ToArray());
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

    private static int Info(string[] args)    {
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
}
