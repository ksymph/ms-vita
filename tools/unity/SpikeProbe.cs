// Spike probe: dump the authoritative MonoScript local file IDs Unity 2018.2 assigns to the
// types inside Assets/Plugins/Assembly-CSharp.dll, plus assembly load status.
// Must compile as C# 4.
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEngine;

public static class SpikeProbe
{
    static readonly string[] Lookups = new string[]
    {
        "tk2dSpriteAnimator",
        "tk2dSprite",
        "tk2dTextMesh",
        "tk2dUILayout",
    };

    public static void Run()
    {
        try
        {
            string outPath = Environment.GetEnvironmentVariable("MS_PROBE_OUT");
            if (string.IsNullOrEmpty(outPath))
            {
                outPath = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "probe-ids.txt"));
            }
            Debug.Log("[PROBE] unity=" + Application.unityVersion);
            Debug.Log("[PROBE] out=" + outPath);

            // 1. Is the exported assembly loaded at all?
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            bool found = false;
            for (int i = 0; i < assemblies.Length; i++)
            {
                string n = assemblies[i].GetName().Name;
                if (n == "Assembly-CSharp")
                {
                    found = true;
                    Debug.Log("[PROBE] AppDomain has Assembly-CSharp: " + assemblies[i].Location);
                }
            }
            Debug.Log("[PROBE] AppDomainHasAssemblyCSharp=" + found);

            for (int i = 0; i < Lookups.Length; i++)
            {
                Type t = Type.GetType(Lookups[i] + ", Assembly-CSharp", false);
                Debug.Log("[PROBE] type " + Lookups[i] + " -> " + (t == null ? "NULL" : t.FullName));
            }

            // 2. Ask the Asset Database for the local file IDs it expects.
            string dllPath = "Assets/Plugins/Assembly-CSharp.dll";
            UnityEngine.Object[] objs = AssetDatabase.LoadAllAssetsAtPath(dllPath);
            Debug.Log("[PROBE] LoadAllAssetsAtPath count=" + (objs == null ? -1 : objs.Length));

            StringBuilder sb = new StringBuilder();
            int written = 0;
            if (objs != null)
            {
                for (int i = 0; i < objs.Length; i++)
                {
                    MonoScript ms = objs[i] as MonoScript;
                    if (ms == null) continue;
                    string guid;
                    long localId;
                    if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(ms, out guid, out localId)) continue;
                    Type cls = ms.GetClass();
                    string clsName = cls == null ? "" : cls.FullName;
                    sb.Append(localId).Append('\t').Append(ms.name).Append('\t').Append(clsName).Append('\n');
                    written++;
                }
            }
            File.WriteAllText(outPath, sb.ToString());
            Debug.Log("[PROBE] monoScripts=" + written + " written to " + outPath);
            Debug.Log("[PROBE] RESULT ok");
        }
        catch (Exception e)
        {
            Debug.Log("[PROBE] EXCEPTION " + e.GetType().Name + ": " + e.Message);
            Debug.Log("[PROBE] RESULT fail");
            EditorApplication.Exit(1);
        }
    }
}
