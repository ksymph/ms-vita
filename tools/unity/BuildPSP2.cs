// PS Vita (PSP2) player build entry point for the Monster Sanctuary POC.
// Copied into Assets/Editor/ by the `project` stage. Must compile as C# 4:
// Unity 2018.2's default scripting runtime predates C# 6 (no interpolation, no `=>`).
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
    }

    // Set while the batch is running so a thrown exception still exits non-zero.
    static int exitCode = 0;

    public static void Build()
    {
        try
        {
            Log("unity=" + Application.unityVersion);
            Log("IsBuildTargetSupported(PSP2)=" + BuildPipeline.IsBuildTargetSupported(BuildTargetGroup.PSP2, BuildTarget.PSP2));

            if (!BuildPipeline.IsBuildTargetSupported(BuildTargetGroup.PSP2, BuildTarget.PSP2))
            {
                Log("FAIL PSP2 module not installed");
                EditorApplication.Exit(2);
                return;
            }

            if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.PSP2)
            {
                Log("switching build target to PSP2…");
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
            opts.options = BuildOptions.None;

            BuildReport report = BuildPipeline.BuildPlayer(opts);
            Log("result=" + report.summary.result
                + " errors=" + report.summary.totalErrors
                + " warnings=" + report.summary.totalWarnings
                + " size=" + report.summary.totalSize
                + " time=" + report.summary.totalTime);
            if (report.summary.result != UnityEditor.Build.Reporting.BuildResult.Succeeded)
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

    static void ApplyPlayerSettings()
    {
        // Keep the POC deterministic; the asset/project stages own everything else.
        PlayerSettings.companyName = "POC";
        PlayerSettings.productName = "MonsterSanctuary";
        PlayerSettings.bundleVersion = "2.2.2.1";
        PlayerSettings.SetScriptingBackend(BuildTargetGroup.PSP2, ScriptingImplementation.Mono2x);

        PlayerSettings.defaultScreenWidth = 960;
        PlayerSettings.defaultScreenHeight = 544;
        PlayerSettings.runInBackground = true;

        try
        {
            // PSP2-specific knobs live behind PlayerSettings.PSP2 in 2018.2.
            PlayerSettings.PSP2.TitleId = "MSVT00001";
            PlayerSettings.PSP2.MemoryBudget = PlayerSettings.PSP2.PSP2MemoryBudget.MemoryBudget_384;
            Log("PSP2 TitleId=" + PlayerSettings.PSP2.TitleId);
        }
        catch (Exception e)
        {
            Log("warning: PSP2 player settings not applied (" + e.GetType().Name + ")");
        }
    }
}
