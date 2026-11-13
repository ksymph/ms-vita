// Throwaway spike-only inspector. Must compile as C# 4 (no interpolation, no =>, no nameof).
// Deleted after the spike; it is not part of the port.
using System;
using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

public static class SpikeInspect
{
    static void W(string s)
    {
        Debug.Log("[SPIKE] " + s);
    }

    public static void Run()
    {
        try
        {
            W("unityVersion=" + Application.unityVersion);
            W("scenesInBuild=" + EditorBuildSettings.scenes.Length);

            string scenePath = "Assets/Scenes/MainMenu.unity";
            W("opening " + scenePath);
            Scene scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
            W("sceneLoaded=" + scene.name + " isLoaded=" + scene.isLoaded);

            GameObject[] roots = scene.GetRootGameObjects();
            int goCount = 0;
            int compCount = 0;
            int missingCount = 0;
            Dictionary<string, int> monoTypes = new Dictionary<string, int>();
            Dictionary<string, int> shaderNames = new Dictionary<string, int>();
            List<string> missingSamples = new List<string>();
            int nullShaderMats = 0;
            int rendererCount = 0;

            for (int r = 0; r < roots.Length; r++)
            {
                // Walk transforms: every GameObject has exactly one.
                Component[] transforms = roots[r].GetComponentsInChildren<Transform>(true);
                for (int t = 0; t < transforms.Length; t++)
                {
                    GameObject go = transforms[t].gameObject;
                    goCount++;
                    Component[] comps = go.GetComponents<Component>();
                    for (int c = 0; c < comps.Length; c++)
                    {
                        compCount++;
                        Component comp = comps[c];
                        if (comp == null)
                        {
                            missingCount++;
                            if (missingSamples.Count < 10)
                            {
                                missingSamples.Add(go.name);
                            }
                            continue;
                        }
                        MonoBehaviour mb = comp as MonoBehaviour;
                        if (mb != null)
                        {
                            string tn = mb.GetType().FullName;
                            if (monoTypes.ContainsKey(tn)) { monoTypes[tn] = monoTypes[tn] + 1; }
                            else { monoTypes[tn] = 1; }
                        }
                        Renderer rend = comp as Renderer;
                        if (rend != null)
                        {
                            rendererCount++;
                            Material[] mats = rend.sharedMaterials;
                            for (int m = 0; m < mats.Length; m++)
                            {
                                Material mat = mats[m];
                                if (mat == null) { nullShaderMats++; continue; }
                                Shader sh = mat.shader;
                                if (sh == null) { nullShaderMats++; continue; }
                                string sn = sh.name;
                                if (shaderNames.ContainsKey(sn)) { shaderNames[sn] = shaderNames[sn] + 1; }
                                else { shaderNames[sn] = 1; }
                            }
                        }
                    }
                }
            }

            W("gameObjects=" + goCount);
            W("components=" + compCount);
            W("renderers=" + rendererCount);
            W("missingScripts=" + missingCount);
            for (int i = 0; i < missingSamples.Count; i++) { W("missingOn=" + missingSamples[i]); }

            W("distinctMonoTypes=" + monoTypes.Count);
            List<string> keys = new List<string>(monoTypes.Keys);
            keys.Sort();
            int shown = 0;
            for (int i = 0; i < keys.Count; i++)
            {
                if (shown >= 12) break;
                W("monoType=" + keys[i] + " x" + monoTypes[keys[i]]);
                shown++;
            }

            W("nullShaderMaterials=" + nullShaderMats);
            W("distinctShaders=" + shaderNames.Count);
            List<string> sk = new List<string>(shaderNames.Keys);
            sk.Sort();
            for (int i = 0; i < sk.Count; i++) { W("shader=" + sk[i] + " x" + shaderNames[sk[i]]); }

            // Name lookups the game performs at runtime.
            string[] lookups = new string[]
            {
                "Sprites/Default",
                "16bitMonsters/BlendVertexColor",
                "16bitMonsters/AdditiveVertexColor",
                "tk2d/BlendVertexColor",
                "Particles/Standard Unlit",
                "Legacy Shaders/Particles/Alpha Blended"
            };
            for (int i = 0; i < lookups.Length; i++)
            {
                Shader found = Shader.Find(lookups[i]);
                W("shaderFind " + lookups[i] + " -> " + (found == null ? "NULL" : "ok"));
            }

            W("RESULT ok");
        }
        catch (Exception e)
        {
            W("EXCEPTION " + e.GetType().Name + ": " + e.Message);
            W("RESULT fail");
            EditorApplication.Exit(1);
        }
    }
}
