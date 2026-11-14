// PS Vita (PSP2) player build entry point for the Monster Sanctuary POC.
// Copied into Assets/Editor/ by the `project` stage. Must compile as C# 4:
// Unity 2018.2's default scripting runtime predates C# 6 (no interpolation, no `=>`).
//
// 2018.2 API notes (learned the hard way):
//  * UnityEditor.Build.Reporting.BuildReport is NOT available here; do not annotate with it.
//  * PlayerSettings.PSP2 does not exist in 2018.2; PSP2 player settings are not scriptable
//    through that API, so the POC relies on the editor defaults (validated in Phase 0).
using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

public static class MSBuild
{
    const string LogPrefix = "[MSBUILD] ";

    static void Log(string msg)
    {
        Debug.Log(LogPrefix + msg);
        Status(msg);
    }

    // Compact progress record, independent of the (suppressed) editor log.
    static void Status(string msg)
    {
        try
        {
            string path = Environment.GetEnvironmentVariable("MS_BUILD_STATUS");
            if (string.IsNullOrEmpty(path)) return;
            File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss") + " " + msg + Environment.NewLine);
        }
        catch (Exception)
        {
            // Status reporting must never break a build.
        }
    }

    public static void Build()
    {
        int exitCode = 0;
        try
        {
            // 2018.2 emits a "Do not use ReadObjectThreaded on scene objects!" warning with a
            // full stack trace for every object it reads while packing scenes. On a 524-scene
            // project that is gigabytes of log and it throttles the build. Keep the messages,
            // drop the stack traces.
            Application.SetStackTraceLogType(LogType.Log, StackTraceLogType.None);
            Application.SetStackTraceLogType(LogType.Warning, StackTraceLogType.None);
            Application.SetStackTraceLogType(LogType.Assert, StackTraceLogType.None);
            Application.SetStackTraceLogType(LogType.Error, StackTraceLogType.ScriptOnly);

            // Even without stack traces Unity writes one line per object read while packing
            // 524 scenes. That reached multiple GB and throttled the build, so the pipeline
            // sends the editor log to NUL and follows this status file instead.
            Status("start");
            bool supported = BuildPipeline.IsBuildTargetSupported(BuildTargetGroup.PSP2, BuildTarget.PSP2);
            Log("IsBuildTargetSupported(PSP2)=" + supported);
            if (!supported)
            {
                Log("FAIL PSP2 module not installed");
                EditorApplication.Exit(2);
                return;
            }

            if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.PSP2)
            {
                Log("switching build target to PSP2");
                bool switched = EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.PSP2, BuildTarget.PSP2);
                Log("switch result=" + switched + " active=" + EditorUserBuildSettings.activeBuildTarget);
                if (!switched)
                {
                    Log("FAIL could not switch to PSP2");
                    EditorApplication.Exit(3);
                    return;
                }
            }

            ApplyPlayerSettings();

            string[] scenes = EditorBuildSettings.scenes
                .Where(s => s.enabled)
                .Select(s => s.path)
                .ToArray();

            if (scenes.Length == 0)
            {
                Log("FAIL no enabled scenes");
                EditorApplication.Exit(4);
                return;
            }
            Log("scenes=" + scenes.Length + " first=" + scenes[0]);

            string output = Environment.GetEnvironmentVariable("MS_BUILD_OUTPUT");
            if (string.IsNullOrEmpty(output))
            {
                output = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Build", "TempBuild"));
            }
            Log("output=" + output);

            BuildPlayerOptions opts = new BuildPlayerOptions();
            opts.scenes = scenes;
            opts.locationPathName = output;
            opts.target = BuildTarget.PSP2;
            opts.targetGroup = BuildTargetGroup.PSP2;
            // MS_DEV_BUILD=1 asks IL2CPP for a development build, which turns its opaque
            // "Invalid method 'null' found in vtable" errors into ones that name the member.
            opts.options = Environment.GetEnvironmentVariable("MS_DEV_BUILD") == "1"
                ? BuildOptions.Development
                : BuildOptions.None;

            // Return type differs between editor versions; call without binding it.
            BuildPipeline.BuildPlayer(opts);

            // Unity 2018.2 treats locationPathName as a *folder* for PSP2 and writes
            // <output>/<folderName>.self inside it (the earlier spike saw <output>.self, which is
            // why both shapes are accepted). Flatten it afterwards: `package` works on a player
            // directory, and builds/<target>/ should be exactly that directory.
            string self = FindPlayer(output);
            if (self != null)
            {
                string flattened = Flatten(output);
                if (flattened != null)
                {
                    self = Path.Combine(flattened, Path.GetFileName(self));
                }
            }
            bool ok = self != null && File.Exists(self);
            Log("playerExists=" + ok + " path=" + (self ?? "(none)")
                + (ok ? " size=" + new FileInfo(self).Length : ""));
            if (!ok)
            {
                exitCode = 5;
            }
        }
        catch (Exception e)
        {
            Log("EXCEPTION " + e.GetType().Name + ": " + e.Message);
            Log(e.StackTrace);
            exitCode = 6;
        }

        Log("done exitCode=" + exitCode);
        EditorApplication.Exit(exitCode);
    }

    /// <summary>Locate the player SELF for either output shape Unity may produce.</summary>
    static string FindPlayer(string output)
    {
        string flat = output + ".self";
        if (File.Exists(flat)) return flat;
        string nested = Path.Combine(output, Path.GetFileName(output) + ".self");
        if (File.Exists(nested)) return nested;
        if (Directory.Exists(output))
        {
            string[] any = Directory.GetFiles(output, "*.self", SearchOption.AllDirectories);
            if (any.Length > 0) return any[0];
        }
        return null;
    }

    /// <summary>
    /// Move everything inside a nested player folder up one level and delete the folder, so the
    /// build directory is the player directory. Returns the parent path, or null if nothing was
    /// nested.
    /// </summary>
    static string Flatten(string output)
    {
        if (!Directory.Exists(output)) return null;
        string parent = Path.GetDirectoryName(output);
        if (string.IsNullOrEmpty(parent)) return null;

        foreach (string entry in Directory.GetFileSystemEntries(output))
        {
            string dest = Path.Combine(parent, Path.GetFileName(entry));
            if (Directory.Exists(dest)) Directory.Delete(dest, true);
            else if (File.Exists(dest)) File.Delete(dest);
            if (Directory.Exists(entry)) Directory.Move(entry, dest);
            else File.Move(entry, dest);
        }
        Directory.Delete(output);
        Log("flattened player directory " + output + " -> " + parent);
        return parent;
    }

    static void ApplyPlayerSettings()
    {
        // Deterministic POC identity; asset/project stages own everything else.
        PlayerSettings.companyName = "POC";
        PlayerSettings.productName = "MonsterSanctuary";
        PlayerSettings.bundleVersion = "2.2.2.1";
        PlayerSettings.defaultScreenWidth = 960;
        PlayerSettings.defaultScreenHeight = 544;
        PlayerSettings.runInBackground = true;
        string backend = Environment.GetEnvironmentVariable("MS_SCRIPTING_BACKEND");
        if (string.IsNullOrEmpty(backend))
        {
            backend = "Mono2x";
        }
        ScriptingImplementation impl = backend == "IL2CPP"
            ? ScriptingImplementation.IL2CPP
            : ScriptingImplementation.Mono2x;
        PlayerSettings.SetScriptingBackend(BuildTargetGroup.PSP2, impl);
        Log("scriptingBackend=" + PlayerSettings.GetScriptingBackend(BuildTargetGroup.PSP2));
    }
}
