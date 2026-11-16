// Dev-only diagnostics (MS-002): particle dump, loaded-asset inventory, scene warp.
//
// Everything in this file is compiled only when `code` is run with MS_DEV_BUILD=1 (or
// MS_DEV_DIAG=1), which adds `-define:MS_DEV_DIAG` to the Roslyn command line. A normal build
// contains none of these strings or keys, so the release player cannot be warped by a button
// chord and pays nothing for `Resources.FindObjectsOfTypeAll`.
//
// What it is for: the presentation tasks need to ask "what is on screen / what is resident?"
// without writing a new probe per bug, and the coverage work needs to load an arbitrary packed
// scene without a save.
//
// Controls (dev builds only):
//   L + R + Select        warp to the next packed scene (cycles; wraps)
//   L + R + Start         dump scene list + particles + asset inventory
//   ux0:data/MonsterSanctuary/warp.txt   first line = a scene name or 1-based index; the dev
//                                        build warps there once, as soon as the game is playable.
//                                        Works for any scene in the packed list, without a save.
//
// The packed list is written by `package` as Media/scenes.txt (one Assets/Scenes path per
// line) because Unity has no runtime API for the build-settings scene list.

#if MS_DEV_DIAG
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace MS.Vita
{
    public static class DevDiag
    {
        private const string DataDirectory = "ux0:data/MonsterSanctuary";
        private const int MaxParticleLines = 40;

        private static string[] _scenes;          // scene names, no path, no extension
        private static int _index = -1;
        private static bool _chordLatch;
        private static bool _fileWarpDone;
        private static bool _warped;
        private static string _fileTarget;
        private static bool _fileRead;

        /// <summary>Per frame: key chords and the one-shot file warp. Cheap (two Input reads).</summary>
        public static void Tick()
        {
            LoadScenes();
            FileWarp();

            bool chord = Input.GetKey(KeyCode.Joystick1Button4) &&
                         Input.GetKey(KeyCode.Joystick1Button5);
            bool next = chord && Input.GetKey(KeyCode.Joystick1Button6);   // L+R+Select
            bool dump = chord && Input.GetKey(KeyCode.Joystick1Button7);   // L+R+Start
            if (!chord)
            {
                _chordLatch = false;
                return;
            }
            if (_chordLatch) return;   // one action per press
            _chordLatch = true;
            if (dump)
            {
                DumpSceneList();
                DumpParticles("key L+R+Start");
                DumpAssets("key L+R+Start");
            }
            else if (next)
            {
                Cycle(1);
            }
        }

        /// <summary>Called ~2 s after every additively loaded gameplay scene.</summary>
        public static void OnSceneSettled(string sceneName)
        {
            DumpParticles("settled " + sceneName);
            DumpAssets("settled " + sceneName);
        }

        // ----------------------------------------------------------------------------------
        // Scene list and warp
        // ----------------------------------------------------------------------------------

        private static void LoadScenes()
        {
            if (_scenes != null) return;
            var names = new List<string>();
            try
            {
                string path = Path.Combine(Application.dataPath, "scenes.txt");
                if (File.Exists(path))
                {
                    foreach (string raw in File.ReadAllLines(path))
                    {
                        string line = raw.Trim();
                        if (line.Length == 0 || line.StartsWith("#")) continue;
                        int slash = line.LastIndexOf('/');
                        if (slash >= 0) line = line.Substring(slash + 1);
                        if (line.EndsWith(".unity")) line = line.Substring(0, line.Length - 6);
                        if (!names.Contains(line)) names.Add(line);
                    }
                }
            }
            catch (Exception e)
            {
                BootLog.Log("[dev] scene list failed: " + e.GetType().Name);
            }
            _scenes = names.ToArray();
            BootLog.Log("[dev] packed scenes n=" + _scenes.Length);
        }

        private static void DumpSceneList()
        {
            LoadScenes();
            StringBuilder sb = new StringBuilder("[dev] scenes");
            for (int i = 0; i < _scenes.Length; i++)
            {
                sb.Append(" [").Append(i + 1).Append("]").Append(_scenes[i]);
            }
            BootLog.Log(sb.ToString());
        }

        private static void Cycle(int step)
        {
            LoadScenes();
            if (_scenes.Length == 0)
            {
                BootLog.Log("[dev] warp: no packed scene list (Media/scenes.txt missing)");
                return;
            }
            if (_index < 0) _index = IndexOf(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name);
            _index = ((_index + step) % _scenes.Length + _scenes.Length) % _scenes.Length;
            Warp(_scenes[_index]);
        }

        private static int IndexOf(string name)
        {
            for (int i = 0; i < _scenes.Length; i++) if (_scenes[i] == name) return i;
            return 0;
        }

        /// <summary>Warp once to the scene named in warp.txt, as soon as the game is playable.</summary>
        private static void FileWarp()
        {
            if (_fileWarpDone) return;
            if (!_fileRead)
            {
                _fileRead = true;
                try
                {
                    string path = Path.Combine(DataDirectory, "warp.txt");
                    if (File.Exists(path))
                    {
                        foreach (string raw in File.ReadAllLines(path))
                        {
                            string line = raw.Trim();
                            if (line.Length > 0 && !line.StartsWith("#")) { _fileTarget = line; break; }
                        }
                    }
                }
                catch (Exception e)
                {
                    BootLog.Log("[dev] warp.txt read failed: " + e.GetType().Name);
                }
            }
            string target = _fileTarget;
            if (target == null)
            {
                _fileWarpDone = true;
                return;
            }

            string state = BootHeartbeat.GameStateName();
            if (Time.frameCount % 30 != 0) return;                       // 2 Hz is plenty
            if (state != "Exploring" && state != "IngameMenu") return;   // wait for the world
            _fileWarpDone = true;

            LoadScenes();
            int asIndex;
            if (int.TryParse(target, out asIndex))
            {
                if (asIndex >= 1 && asIndex <= _scenes.Length) { _index = asIndex - 1; Warp(_scenes[_index]); }
                else BootLog.Log("[dev] warp.txt index out of range: " + asIndex);
                return;
            }
            int slash = target.LastIndexOf('/');
            if (slash >= 0) target = target.Substring(slash + 1);
            if (target.EndsWith(".unity")) target = target.Substring(0, target.Length - 6);
            _index = IndexOf(target);
            Warp(target);
        }

        /// <summary>
        /// `GameController.StartSceneChange(target, origin, ToStartScene, timer)` — the same entry
        /// point the game's own doors and scripts use. `ToStartScene` is the only change type that
        /// neither runs a transition lookup nor writes a save, so a warp cannot corrupt a save.
        /// </summary>
        private static void Warp(string scene)
        {
            if (_warped) return;
            string state = BootHeartbeat.GameStateName();
            if (state != "Exploring" && state != "IngameMenu")
            {
                BootLog.Log("[dev] warp deferred: state=" + state);
                return;
            }
            try
            {
                Type controllerType = BootHeartbeat.FindType("GameController");
                if (controllerType == null) { BootLog.Log("[dev] warp: no GameController type"); return; }
                UnityEngine.Object controller = UnityEngine.Object.FindObjectOfType(controllerType);
                if (controller == null) { BootLog.Log("[dev] warp: no GameController instance"); return; }

                Type changeType = controllerType.GetNestedType("SceneChangeType");
                if (changeType == null) { BootLog.Log("[dev] warp: no SceneChangeType"); return; }
                object toStart = Enum.Parse(changeType, "ToStartScene");

                var method = controllerType.GetMethod("StartSceneChange");
                if (method == null) { BootLog.Log("[dev] warp: no StartSceneChange"); return; }

                _warped = true;
                BootLog.Log("[dev] warp -> '" + scene + "' (" + (_index + 1) + "/" + _scenes.Length +
                            ") from state=" + state);
                method.Invoke(controller, new object[] { scene, new Vector2(0f, 0f), toStart, 0.4f, "", false });
            }
            catch (Exception e)
            {
                _warped = false;
                BootLog.Log("[dev] warp failed: " + e.GetType().Name + ": " + e.Message);
            }
        }

        // ----------------------------------------------------------------------------------
        // Particle dump
        // ----------------------------------------------------------------------------------

        public static void DumpParticles(string why)
        {
            try
            {
                ParticleSystem[] systems = UnityEngine.Object.FindObjectsOfType<ParticleSystem>();
                int playing = 0;
                int particles = 0;
                for (int i = 0; i < systems.Length; i++)
                {
                    if (systems[i].isPlaying) playing++;
                    particles += systems[i].particleCount;
                }
                BootLog.Log("[dev] particles why='" + why + "' count=" + systems.Length +
                            " playing=" + playing + " live=" + particles);

                int shown = 0;
                for (int i = 0; i < systems.Length && shown < MaxParticleLines; i++)
                {
                    ParticleSystem ps = systems[i];
                    if (!ps.isPlaying && ps.particleCount == 0) continue;
                    Vector3 position = ps.transform.position;
                    ParticleSystem.MainModule main = ps.main;
                    Renderer renderer = ps.GetComponent<Renderer>();
                    BootLog.Log("[dev]   p" + shown + " '" + ps.name + "'" +
                                " pos=" + position.x.ToString("0.0") + "," + position.y.ToString("0.0") +
                                "," + position.z.ToString("0.0") +
                                " sim=" + main.simulationSpace +
                                " playing=" + ps.isPlaying +
                                " n=" + ps.particleCount +
                                " layer=" + ps.gameObject.layer +
                                " order=" + (renderer == null ? 0 : renderer.sortingOrder) +
                                " active=" + ps.gameObject.activeInHierarchy +
                                " parent=" + ParentChain(ps.transform));
                    shown++;
                }
                if (systems.Length > shown && shown == MaxParticleLines)
                {
                    BootLog.Log("[dev]   … " + (systems.Length - shown) + " more particle systems");
                }
            }
            catch (Exception e)
            {
                BootLog.Log("[dev] particle dump failed: " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static string ParentChain(Transform transform)
        {
            StringBuilder sb = new StringBuilder(48);
            Transform current = transform.parent;
            int depth = 0;
            while (current != null && depth < 6)
            {
                if (sb.Length > 0) sb.Insert(0, '/');
                sb.Insert(0, current.name);
                current = current.parent;
                depth++;
            }
            return sb.Length == 0 ? "<root>" : sb.ToString();
        }

        // ----------------------------------------------------------------------------------
        // Loaded-asset inventory
        // ----------------------------------------------------------------------------------

        /// <summary>
        /// Counts and runtime sizes of the assets each loaded scene actually references, plus the
        /// process totals. `Resources.FindObjectsOfTypeAll` walks every loaded object, so this runs
        /// only on the settled probe or a key press — never per frame, never in a release build.
        /// </summary>
        public static void DumpAssets(string why)
        {
            try
            {
                BootLog.Log("[dev] assets why='" + why + "' total " + Totals());
                for (int s = 0; s < UnityEngine.SceneManagement.SceneManager.sceneCount; s++)
                {
                    UnityEngine.SceneManagement.Scene scene =
                        UnityEngine.SceneManagement.SceneManager.GetSceneAt(s);
                    if (!scene.IsValid() || !scene.isLoaded) continue;
                    BootLog.Log("[dev] assets scene='" + scene.name + "' " + SceneAssets(scene));
                }
            }
            catch (Exception e)
            {
                BootLog.Log("[dev] asset dump failed: " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static string Totals()
        {
            Texture2D[] textures = Resources.FindObjectsOfTypeAll<Texture2D>();
            Material[] materials = Resources.FindObjectsOfTypeAll<Material>();
            Mesh[] meshes = Resources.FindObjectsOfTypeAll<Mesh>();
            AudioClip[] clips = Resources.FindObjectsOfTypeAll<AudioClip>();
            long textureBytes = 0;
            long clipBytes = 0;
            for (int i = 0; i < textures.Length; i++) textureBytes += Size(textures[i]);
            for (int i = 0; i < clips.Length; i++) clipBytes += Size(clips[i]);
            return "tex=" + textures.Length + "/" + Mb(textureBytes) +
                   " mat=" + materials.Length +
                   " mesh=" + meshes.Length +
                   " audio=" + clips.Length + "/" + Mb(clipBytes);
        }

        private static string SceneAssets(UnityEngine.SceneManagement.Scene scene)
        {
            var textures = new HashSet<int>();
            var materials = new HashSet<int>();
            var meshes = new HashSet<int>();
            var clips = new HashSet<int>();
            long bytes = 0;

            GameObject[] roots = scene.GetRootGameObjects();
            for (int r = 0; r < roots.Length; r++)
            {
                Renderer[] renderers = roots[r].GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < renderers.Length; i++)
                {
                    Material[] shared = renderers[i].sharedMaterials;
                    if (shared == null) continue;
                    for (int m = 0; m < shared.Length; m++)
                    {
                        if (shared[m] == null || !materials.Add(shared[m].GetInstanceID())) continue;
                        bytes += Size(shared[m]);
                        Texture main = shared[m].mainTexture;
                        if (main != null && textures.Add(main.GetInstanceID())) bytes += Size(main);
                    }
                }

                MeshFilter[] filters = roots[r].GetComponentsInChildren<MeshFilter>(true);
                for (int i = 0; i < filters.Length; i++)
                {
                    Mesh mesh = filters[i].sharedMesh;
                    if (mesh != null && meshes.Add(mesh.GetInstanceID())) bytes += Size(mesh);
                }

                AudioSource[] sources = roots[r].GetComponentsInChildren<AudioSource>(true);
                for (int i = 0; i < sources.Length; i++)
                {
                    AudioClip clip = sources[i].clip;
                    if (clip != null && clips.Add(clip.GetInstanceID())) bytes += Size(clip);
                }
            }

            return "tex=" + textures.Count +
                   " mat=" + materials.Count +
                   " mesh=" + meshes.Count +
                   " audio=" + clips.Count +
                   " bytes=" + Mb(bytes);
        }

        private static long Size(UnityEngine.Object asset)
        {
            try
            {
                return UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(asset);
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static string Mb(long bytes)
        {
            return (bytes / (1024.0 * 1024.0)).ToString("0.0") + "MB";
        }
    }
}
#endif
