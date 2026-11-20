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
//   L + R + Start         dump scene list + particles + asset inventory + UI census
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

        /// <summary>Menu panels whose closed state the MS-401 fix changes.</summary>
        private static readonly string[] MenuPanels =
        {
            "Skills", "Equipment", "Status", "MonsterJournal", "ExpScreen", "MapMenu",
            "OptionsMenu", "MonsterArmy", "Summary", "Main",
            "StartCombatMenu", "MonsterSelection", "CombatMenu", "ResultScreen", "VictoryScreen",
        };

        private static string[] _scenes;          // scene names, no path, no extension
        private static int _index = -1;
        private static bool _chordLatch;
        private static bool _fileWarpDone;
        private static bool _warped;
        private static int _warpFrame;
        private static string _fileTarget;
        private static bool _fileRead;
        private static int _dumpNext;
        private static int _lastKeys = -1;

        /// <summary>Per frame: key chords, the file triggers and the one-shot file warp.</summary>
        public static void Tick()
        {
            LoadScenes();
            FileWarp();
            FileDump();
            KeyEdges();

            // A warp parks the game in PreparingChangeScene/ChangingScene for a second or two.
            // Re-arm after ~4 s so the next chord warps to the next scene instead of being eaten
            // by the first one (found by inspection before run 45; the first build re-armed never).
            if (_warped && Time.frameCount - _warpFrame > 240) _warped = false;

            bool left = Input.GetKey(KeyCode.Joystick1Button4);
            bool right = Input.GetKey(KeyCode.Joystick1Button5);
            bool select = Input.GetKey(KeyCode.Joystick1Button6);
            bool start = Input.GetKey(KeyCode.Joystick1Button7);
            bool chord = left && right;
            if (!chord)
            {
                _chordLatch = false;
                return;
            }
            // Latch on the *action* button, not on L+R. Run 46 latched as soon as L+R were held,
            // so pressing Select/Start afterwards was swallowed: "the keys were registered but
            // nothing happened". Holding L+R must stay silent until the third button arrives.
            if (_chordLatch) return;   // one action per press
            if (start)
            {
                _chordLatch = true;
                DumpSceneList();
                DumpParticles("key L+R+Start");
                DumpAssets("key L+R+Start");
                DumpUi("key L+R+Start");
            }
            else if (select)
            {
                _chordLatch = true;
                Cycle(1);
            }
        }

        /// <summary>
        /// Rising/falling edges of L/R/Select/Start. One line per press proves that
        /// `Input.GetKey(KeyCode.Joystick1Button…)` sees the pad at all — without that evidence a
        /// silent chord is ambiguous between "not pressed" and "not readable".
        /// </summary>
        private static void KeyEdges()
        {
            int mask = (Input.GetKey(KeyCode.Joystick1Button4) ? 1 : 0) |
                       (Input.GetKey(KeyCode.Joystick1Button5) ? 2 : 0) |
                       (Input.GetKey(KeyCode.Joystick1Button6) ? 4 : 0) |
                       (Input.GetKey(KeyCode.Joystick1Button7) ? 8 : 0);
            if (mask == _lastKeys) return;
            _lastKeys = mask;
            if (mask == 0) return;
            BootLog.Log("[dev] keys L=" + ((mask & 1) != 0 ? 1 : 0) +
                        " R=" + ((mask & 2) != 0 ? 1 : 0) +
                        " Select=" + ((mask & 4) != 0 ? 1 : 0) +
                        " Start=" + ((mask & 8) != 0 ? 1 : 0));
        }

        /// <summary>
        /// Drop `dump.txt` into ux0:data/MonsterSanctuary and the next tick dumps once, then
        /// deletes the file. Repeatable: create it again for another dump (60-frame cooldown).
        /// </summary>
        private static void FileDump()
        {
            if (Time.frameCount < _dumpNext) return;
            if (Time.frameCount % 30 != 0) return;
            string path = Path.Combine(DataDirectory, "dump.txt");
            try
            {
                if (!File.Exists(path)) return;
                File.Delete(path);
            }
            catch (Exception e)
            {
                _dumpNext = int.MaxValue;   // cannot consume it: do not dump every tick
                BootLog.Log("[dev] dump.txt could not be consumed: " + e.GetType().Name);
                return;
            }
            _dumpNext = Time.frameCount + 60;
            BootLog.Log("[dev] dump.txt consumed");
            DumpSceneList();
            DumpParticles("dump.txt");
            DumpAssets("dump.txt");
            DumpUi("dump.txt");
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

        /// <summary>
        /// Warp once to a scene selected by a file, as soon as the game is playable.
        ///
        /// Two ways, because editing a file's *contents* on a Vita is awkward:
        ///   ux0:data/MonsterSanctuary/warp.txt          first line = scene name or 1-based index
        ///   ux0:data/MonsterSanctuary/warp-<SceneName>  an empty file whose *name* is the target
        ///                                              (VitaShell: New → File, type the name)
        /// </summary>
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
                    if (_fileTarget == null)
                    {
                        string[] markers = Directory.GetFiles(DataDirectory, "warp-*");
                        if (markers != null && markers.Length > 0)
                        {
                            string marker = Path.GetFileName(markers[0]);
                            _fileTarget = marker.Substring("warp-".Length);
                            if (_fileTarget.EndsWith(".txt"))
                                _fileTarget = _fileTarget.Substring(0, _fileTarget.Length - 4);
                        }
                    }
                    if (_fileTarget != null) BootLog.Log("[dev] warp file target='" + _fileTarget + "'");
                }
                catch (Exception e)
                {
                    BootLog.Log("[dev] warp file read failed: " + e.GetType().Name);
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
                // Run 46 used `ToStartScene`, whose OnSceneLoaded branch does
                // `PlayerController.Instance.gameObject.SetActive(false)` — the warp rendered the
                // map but left the player hidden, so the pause menu and all further input did
                // nothing. `ScriptedSceneChange` places the player on the new MapSettings and its
                // `activatePlayerAfterTeleport` flag guarantees the player is active again; it
                // does not look up a door and does not save.
                object change = Enum.Parse(changeType, "ScriptedSceneChange");

                var method = controllerType.GetMethod("StartSceneChange");
                if (method == null) { BootLog.Log("[dev] warp: no StartSceneChange"); return; }

                _warped = true;
                _warpFrame = Time.frameCount;
                BootLog.Log("[dev] warp -> '" + scene + "' (" + (_index + 1) + "/" + _scenes.Length +
                            ") from state=" + state);
                method.Invoke(controller,
                              new object[] { scene, new Vector2(0f, 0f), change, 0.4f, "", true });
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
                // `FindObjectsOfType` skips inactive objects, `FindObjectsOfTypeAll` also returns
                // prefab assets. The interesting set for a leak is: every instantiated scene
                // object, active or not. Run 45 logged count=0 in North1/North2 and that was
                // ambiguous without the resident count.
                ParticleSystem[] active = UnityEngine.Object.FindObjectsOfType<ParticleSystem>();
                ParticleSystem[] all = Resources.FindObjectsOfTypeAll<ParticleSystem>();
                var resident = new List<ParticleSystem>(all.Length);
                for (int i = 0; i < all.Length; i++)
                {
                    ParticleSystem ps = all[i];
                    if (ps == null) continue;
                    if (!ps.gameObject.scene.IsValid()) continue;   // prefab/asset, not a scene object
                    resident.Add(ps);
                }

                int playing = 0;
                int particles = 0;
                for (int i = 0; i < resident.Count; i++)
                {
                    if (resident[i].isPlaying) playing++;
                    particles += resident[i].particleCount;
                }
                BootLog.Log("[dev] particles why='" + why + "' active=" + active.Length +
                            " resident=" + resident.Count + " playing=" + playing +
                            " live=" + particles);

                int shown = 0;
                // Active systems first, then inactive ones that still hold particles (the leak
                // shape MS-202 is looking for).
                for (int i = 0; i < resident.Count && shown < MaxParticleLines; i++)
                {
                    ParticleSystem ps = resident[i];
                    bool isActive = ps.gameObject.activeInHierarchy;
                    if (!isActive && ps.particleCount == 0) continue;
                    if (isActive && !ps.isPlaying && ps.particleCount == 0) continue;
                    PrintParticle(shown, ps, isActive);
                    shown++;
                }
                if (resident.Count > shown && shown == MaxParticleLines)
                {
                    BootLog.Log("[dev]   … " + (resident.Count - shown) + " more particle systems");
                }
            }
            catch (Exception e)
            {
                BootLog.Log("[dev] particle dump failed: " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static void PrintParticle(int index, ParticleSystem ps, bool isActive)
        {
            Vector3 position = ps.transform.position;
            ParticleSystem.MainModule main = ps.main;
            Renderer renderer = ps.GetComponent<Renderer>();
            BootLog.Log("[dev]   p" + index + " '" + ps.name + "'" +
                        " pos=" + position.x.ToString("0.0") + "," + position.y.ToString("0.0") +
                        "," + position.z.ToString("0.0") +
                        " sim=" + main.simulationSpace +
                        " playing=" + ps.isPlaying +
                        " n=" + ps.particleCount +
                        " layer=" + ps.gameObject.layer +
                        " order=" + (renderer == null ? 0 : renderer.sortingOrder) +
                        " active=" + isActive +
                        " parent=" + ParentChain(ps.transform));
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
                _estimated = false;
                BootLog.Log("[dev] assets why='" + why + "' total " + Totals() + EstimatedSuffix());
                LogMeshBreakdown();
                for (int s = 0; s < UnityEngine.SceneManagement.SceneManager.sceneCount; s++)
                {
                    UnityEngine.SceneManagement.Scene scene =
                        UnityEngine.SceneManagement.SceneManager.GetSceneAt(s);
                    if (!scene.IsValid() || !scene.isLoaded) continue;
                    BootLog.Log("[dev] assets scene='" + scene.name + "' " + SceneAssets(scene) +
                                EstimatedSuffix());
                }
            }
            catch (Exception e)
            {
                BootLog.Log("[dev] asset dump failed: " + e.GetType().Name + ": " + e.Message);
            }
        }

        /// <summary>
        /// Panel state plus the renderer/particle/camera totals the frame has to service. The
        /// MS-401 fix deactivates a menu panel when it closes; this is the on-demand proof that
        /// the panel really is inactive, and it shows what is left alive when frame time does not
        /// recover. `Renderer.isVisible` is the last rendered frame's state, so it answers "is
        /// anything still being submitted?" rather than "does an object exist?".
        /// Called only from the key chord / dump.txt, never per frame, never in a release build.
        /// </summary>
        public static void DumpUi(string why)
        {
            try
            {
                int live = 0, active = 0;
                var panels = new StringBuilder();
                var transforms = Resources.FindObjectsOfTypeAll(typeof(Transform));
                for (int i = 0; i < transforms.Length; i++)
                {
                    Transform t = transforms[i] as Transform;
                    if (t == null) continue;
                    GameObject go = t.gameObject;
                    if (go == null || go.hideFlags != HideFlags.None) continue;
                    if (!go.scene.IsValid()) continue;          // prefab assets, not scene objects
                    live++;
                    if (!go.activeInHierarchy) continue;
                    active++;
                }

                int rendTotal = 0, rendActive = 0, rendVisible = 0;
                var renderers = Resources.FindObjectsOfTypeAll(typeof(MeshRenderer));
                for (int i = 0; i < renderers.Length; i++)
                {
                    MeshRenderer r = renderers[i] as MeshRenderer;
                    if (r == null || r.gameObject == null) continue;
                    if (r.gameObject.hideFlags != HideFlags.None) continue;
                    if (!r.gameObject.scene.IsValid()) continue;
                    rendTotal++;
                    if (!r.enabled || !r.gameObject.activeInHierarchy) continue;
                    rendActive++;
                    if (r.isVisible) rendVisible++;
                }

                int playing = 0;
                var particles = Resources.FindObjectsOfTypeAll(typeof(ParticleSystem));
                for (int i = 0; i < particles.Length; i++)
                {
                    ParticleSystem ps = particles[i] as ParticleSystem;
                    if (ps == null || ps.gameObject == null) continue;
                    if (ps.gameObject.activeInHierarchy && ps.isPlaying) playing++;
                }

                int cameras = 0;
                Camera[] cams = Camera.allCameras;                  // enabled cameras only
                for (int i = 0; i < cams.Length; i++)
                {
                    if (cams[i] != null) cameras++;
                }

                for (int i = 0; i < MenuPanels.Length; i++)
                {
                    GameObject go = FindSceneObject(MenuPanels[i]);
                    panels.Append(MenuPanels[i]).Append('=')
                          .Append(go == null ? "absent" : (go.activeInHierarchy ? "1" : "0"))
                          .Append(' ');
                }

                BootLog.Log("[dev] ui why='" + why + "' objects=" + live + "/" + active +
                            " renderers=" + rendTotal + "/" + rendActive + "/" + rendVisible +
                            " (total/active/visible) particles=" + playing +
                            " cameras=" + cameras + " panels=" + panels.ToString().TrimEnd());
            }
            catch (Exception e)
            {
                BootLog.Log("[dev] ui dump failed: " + e.GetType().Name + ": " + e.Message);
            }
        }

        /// <summary>First scene GameObject with this name, active or not.</summary>
        private static GameObject FindSceneObject(string name)
        {
            var transforms = Resources.FindObjectsOfTypeAll(typeof(Transform));
            for (int i = 0; i < transforms.Length; i++)
            {
                Transform t = transforms[i] as Transform;
                if (t == null) continue;
                GameObject go = t.gameObject;
                if (go == null || go.name != name) continue;
                if (go.hideFlags != HideFlags.None) continue;
                if (!go.scene.IsValid()) continue;
                return go;
            }
            return null;
        }

        /// <summary>
        /// Group resident meshes by name/hideFlags/size. tk2d sprite meshes are unnamed, dynamic
        /// and carry HideFlags 52; built-in meshes have names and flags 0. Run 69 showed the total
        /// growing 3,217 -> 4,457 while textures/materials/audio stayed flat, so the next dev run
        /// needs to know *which* meshes accumulate before a lifecycle fix can be aimed at them.
        /// Called only from the on-demand asset dump, never per frame.
        /// </summary>
        private static void LogMeshBreakdown()
        {
            Mesh[] meshes = Resources.FindObjectsOfTypeAll<Mesh>();
            var groups = new Dictionary<string, int>();
            int unnamed = 0, empty = 0, hidden = 0;
            for (int i = 0; i < meshes.Length; i++)
            {
                string name = "<gone>";
                int flags = -1, verts = -1;
                try
                {
                    name = meshes[i].name;
                    flags = (int)meshes[i].hideFlags;
                    verts = meshes[i].vertexCount;
                }
                catch (Exception)
                {
                }
                if (string.IsNullOrEmpty(name)) unnamed++;
                else name = "'" + name + "'";
                if (verts == 0) empty++;
                if ((flags & 52) == 52) hidden++;
                string size = verts < 0 ? "unknown" : verts == 0 ? "v0" : verts < 100 ? "v<100" : "v>=100";
                string key = name + " flags=" + flags + " " + size;
                int count;
                groups.TryGetValue(key, out count);
                groups[key] = count + 1;
            }
            var top = new List<KeyValuePair<string, int>>(groups);
            top.Sort((a, b) => b.Value.CompareTo(a.Value));
            BootLog.Log("[dev] mesh breakdown n=" + meshes.Length + " unnamed=" + unnamed +
                        " empty=" + empty + " flags52=" + hidden + " groups=" + groups.Count);
            for (int i = 0; i < top.Count && i < 8; i++)
                BootLog.Log("[dev] mesh group " + top[i].Key + " n=" + top[i].Value);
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
                long size = UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(asset);
                if (size > 0) return size;
            }
            catch (Exception)
            {
            }
            // The PSP2 release player reports 0 from the profiler (run 45: every size was 0.0MB
            // while the counts were correct). Estimate from the asset's own metadata instead, and
            // mark the whole line so nobody reads an estimate as a measurement.
            _estimated = true;
            return Estimate(asset);
        }

        private static long Estimate(UnityEngine.Object asset)
        {
            try
            {
                Texture2D texture = asset as Texture2D;
                if (texture != null)
                    return (long)texture.width * texture.height * BytesPerPixel(texture.format);

                AudioClip clip = asset as AudioClip;
                if (clip != null)
                    return (long)clip.samples * clip.channels * 2;   // decoded 16-bit PCM

                Mesh mesh = asset as Mesh;
                if (mesh != null)
                    return (long)mesh.vertexCount * 24L;   // position/normal/uv + indices

            }
            catch (Exception)
            {
            }
            return 0;
        }

        private static int BytesPerPixel(TextureFormat format)
        {
            switch (format)
            {
                case TextureFormat.Alpha8: return 1;
                case TextureFormat.RGB24: return 3;
                case TextureFormat.RGBA4444:
                case TextureFormat.ARGB4444:
                case TextureFormat.RGB565: return 2;
                default: return 4;   // RGBA32/ARGB32/BGRA32/compressed-atlas equivalents
            }
        }

        private static bool _estimated;

        private static string EstimatedSuffix()
        {
            return _estimated ? " (estimated)" : "";
        }

        private static string Mb(long bytes)
        {
            return (bytes / (1024.0 * 1024.0)).ToString("0.0") + "MB";
        }
    }
}
#endif
