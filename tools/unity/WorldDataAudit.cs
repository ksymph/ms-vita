// Editor-side audit of the WorldData prefab: the runtime caches that GameController.Awake
// builds are keyed by loca key (Dictionary<string, LocaDataEntry>) and by Referenceable.ID
// (Dictionary<int, Referenceable>), and both are filled with `Add`, so a duplicate aborts the
// whole Awake — which then silently skips Start() and the additive MainMenu load.
//
// Load the prefab exactly as the player does (same build target, so the same platform
// overrides) and report what Unity actually deserialises, instead of trusting a YAML scan.
//
// Run: wine Unity.exe -batchmode -nographics -quit -accept-apiupdate -buildTarget PSP2 \
//        -projectPath <project> -executeMethod WorldDataAudit.Run -logFile <log>
// then grep the log for AUDIT.

using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

public static class WorldDataAudit
{
    private const string PrefabPath = "Assets/GameObject/WorldData.prefab";

    public static void Run()
    {
        GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
        if (prefab == null)
        {
            Debug.Log("AUDIT FAIL no prefab at " + PrefabPath);
            return;
        }

        WorldData world = prefab.GetComponent<WorldData>();
        if (world == null)
        {
            Debug.Log("AUDIT FAIL no WorldData component on " + PrefabPath);
            return;
        }

        Debug.Log("AUDIT loca=" + (world.LocaData == null ? -1 : world.LocaData.Count) +
                  " referenceables=" + (world.Referenceables == null ? -1 : world.Referenceables.Count));

        if (world.LocaData != null)
        {
            var firstSeen = new Dictionary<string, int>();
            var duplicates = new List<string>();
            for (int i = 0; i < world.LocaData.Count; i++)
            {
                LocaDataEntry entry = world.LocaData[i];
                string key = entry == null ? "<null entry>" : (entry.Key ?? "<null key>");
                int first;
                if (firstSeen.TryGetValue(key, out first)) duplicates.Add(key + " @" + i + " (first @" + first + ")");
                else firstSeen.Add(key, i);
            }
            Debug.Log("AUDIT duplicate loca keys=" + duplicates.Count);
            foreach (string duplicate in duplicates) Debug.Log("AUDIT   " + duplicate);
        }

        if (world.Referenceables != null)
        {
            var firstSeen = new Dictionary<int, int>();
            var duplicates = new List<string>();
            for (int i = 0; i < world.Referenceables.Count; i++)
            {
                Referenceable referenceable = world.Referenceables[i];
                if (referenceable == null) continue;
                int first;
                if (firstSeen.TryGetValue(referenceable.ID, out first))
                    duplicates.Add(referenceable.ID + " '" + referenceable.name + "' @" + i + " (first @" + first + ")");
                else firstSeen.Add(referenceable.ID, i);
            }
            Debug.Log("AUDIT duplicate referenceable ids=" + duplicates.Count);
            foreach (string duplicate in duplicates) Debug.Log("AUDIT   " + duplicate);
        }
    }
}
