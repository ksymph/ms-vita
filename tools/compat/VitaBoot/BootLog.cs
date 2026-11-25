// MS.Vita.Boot — writes the POC log the acceptance criteria ask for.
//
// The Vita has no accessible Player.log, and Monster Sanctuary never writes one itself, so the
// port installs its own sink before the first scene loads: everything routed through
// UnityEngine.Debug (including the Rewired shim's input diagnostics) lands in
// ux0:data/MonsterSanctuary/log.txt, followed by a heartbeat that proves the title screen is
// alive and which scene is running.

using System;
using System.Collections;
using System.IO;
using System.Text;
using UnityEngine;

namespace MS.Vita
{
    public static class BootLog
    {        private static readonly object Gate = new object();
        private static StreamWriter _writer;
        private static string _path;

        public static string Path
        {
            get { return _path; }
        }

        /// <summary>Directory holding the log; the frame dumps land next to it.</summary>
        public static string LogDirectory
        {
            get
            {
                try
                {
                    return string.IsNullOrEmpty(_path) ? null
                        : System.IO.Path.GetDirectoryName(_path);
                }
                catch (Exception)
                {
                    return null;
                }
            }
        }

        private static bool _installed;

        /// <summary>
        /// Install the log sink. Called from GameLogs' RuntimeInitializeOnLoadMethod *and* from the
        /// Rewired shim's static constructor: the attribute alone is not enough, because the
        /// linker drops an assembly that nothing references (see tools/unity/link.xml).
        /// </summary>
        public static void Install()
        {
            if (_installed) return;
            _installed = true;
            InstallCore();
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void OnLoad()
        {
            Install();
        }

        private static void InstallCore()
        {
            try
            {
                _path = OpenLog();
                if (_path == null)
                {
                    // Nothing writable: keep running, Debug output still goes to the debugger.
                    return;
                }

                Application.logMessageReceivedThreaded += OnLog;

                StringBuilder banner = new StringBuilder();
                banner.AppendLine("Monster Sanctuary — PS Vita proof of concept");
                banner.AppendLine("utc        : " + DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"));
                banner.AppendLine("unity      : " + Application.unityVersion);
                banner.AppendLine("platform   : " + Application.platform);
                banner.AppendLine("device     : " + SystemInfo.deviceName + " / " + SystemInfo.deviceModel);
                banner.AppendLine("os         : " + SystemInfo.operatingSystem);
                banner.AppendLine("system     : " + SystemInfo.systemMemorySize + " MB, " + SystemInfo.processorType);
                banner.AppendLine("graphics   : " + SystemInfo.graphicsDeviceName + " (" + SystemInfo.graphicsDeviceVersion + ")");
                banner.AppendLine("screen     : " + Screen.width + "x" + Screen.height + " @" + Screen.currentResolution.refreshRate);
                banner.AppendLine("focused    : " + Application.isFocused);
                banner.AppendLine("resolutions: " + ResolutionList());
                banner.AppendLine("persistent : " + Application.persistentDataPath);
                banner.AppendLine("data path  : " + Application.dataPath);
                banner.AppendLine("--- log ---");
                Write(banner.ToString());

                GameObject host = new GameObject("MS.Vita.Boot");
                UnityEngine.Object.DontDestroyOnLoad(host);
                host.AddComponent<BootHeartbeat>();
                Log("boot sink ready: " + _path);
            }
            catch (Exception e)
            {
                // Never let diagnostics take the game down.
                try { Debug.LogError("[boot] log install failed: " + e); } catch (Exception) { }
            }
        }

        public static void Log(string message)
        {
            Write("[boot] " + message + Environment.NewLine);
        }

        /// <summary>
        /// The player's `Screen.resolutions` list, once at boot. The options Resolution row only
        /// applies a size that appears here (`ApplyVideoSettings` matches width/height first), so
        /// an empty list would make the row a no-op on this platform — MS-103 needs that answer
        /// from the device, not from the PC.
        /// </summary>
        private static string ResolutionList()
        {
            try
            {
                Resolution[] resolutions = Screen.resolutions;
                if (resolutions == null || resolutions.Length == 0) return "none (Resolution row is a no-op)";
                StringBuilder sb = new StringBuilder("n=" + resolutions.Length);
                for (int i = 0; i < resolutions.Length && i < 6; i++)
                {
                    sb.Append(" ").Append(resolutions[i].width).Append("x").Append(resolutions[i].height)
                      .Append("@").Append(resolutions[i].refreshRate);
                }
                if (resolutions.Length > 6) sb.Append(" …");
                return sb.ToString();
            }
            catch (Exception e)
            {
                return "probe failed: " + e.GetType().Name;
            }
        }

        private static string _pending;
        private static int _pendingCount;

        private static void OnLog(string condition, string stackTrace, LogType type)
        {
            string line = "[" + type + "] " + condition + Environment.NewLine;
            bool hasStack = type == LogType.Error || type == LogType.Exception || type == LogType.Assert;
            if (hasStack && !string.IsNullOrEmpty(stackTrace)) line += stackTrace + Environment.NewLine;

            // A broken audio decoder or a missing script can emit the same line hundreds of times,
            // which buries everything that matters. Collapse runs of identical lines into one entry
            // with a count; exceptions always go through untouched.
            bool severe = type == LogType.Error || type == LogType.Exception || type == LogType.Assert;
            if (type == LogType.Exception || !hasStack)
            {
                lock (Gate)
                {
                    if (_pending == line) { _pendingCount++; return; }
                    FlushPendingLocked(false);
                    _pending = line;
                    _pendingCount = 1;
                    if (severe) FlushPendingLocked(true);
                }
                return;
            }

            lock (Gate)
            {
                FlushPendingLocked(false);
                WriteLocked(line, severe);
            }
        }

        /// <summary>Emit buffered repeats and push everything to the card; the heartbeat calls this.</summary>
        public static void FlushPending()
        {
            lock (Gate)
            {
                FlushPendingLocked(true);
                if (_writer != null)
                {
                    try
                    {
                        _writer.Flush();
                        _lastFlushMs = Environment.TickCount;
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }

        private static void FlushPendingLocked(bool force)
        {
            if (_pending == null) return;
            string text = _pending;
            if (_pendingCount > 1)
            {
                text = text.TrimEnd('\r', '\n') + "   (x" + _pendingCount + ")" + Environment.NewLine;
            }
            WriteLocked(text, force);
            _pending = null;
            _pendingCount = 0;
        }

        private static void Write(string text)
        {
            lock (Gate) WriteLocked(text, false);
        }

        // `AutoFlush = true` made every single line a write+flush to the memory card, including
        // every line the game itself logs (2.6/s in combat, each a syscall on ux0:). Buffer instead
        // and flush on a timer; errors and exceptions still go straight out, because the tail of a
        // crash log is the point of having one (MS-122).
        private const int FlushIntervalMs = 250;
        private static int _lastFlushMs;

        private static void WriteLocked(string text, bool force)
        {
            if (_writer == null) return;
            try
            {
                _writer.Write(text);
                int now = Environment.TickCount;
                if (force || unchecked(now - _lastFlushMs) >= FlushIntervalMs)
                {
                    _writer.Flush();
                    _lastFlushMs = now;
                }
            }
            catch (Exception)
            {
                // A full or removed memory card must not break the game.
            }
        }

        private static string OpenLog()
        {
            foreach (string dir in CandidateDirectories())
            {
                try
                {
                    if (string.IsNullOrEmpty(dir)) continue;
                    Directory.CreateDirectory(dir);
                    string path = System.IO.Path.Combine(dir, "log.txt");
                    _writer = new StreamWriter(path, false, Encoding.UTF8);
                    _writer.AutoFlush = false;
                    return path;
                }
                catch (Exception)
                {
                }
            }
            return null;
        }

        private static IEnumerable CandidateDirectories()
        {
            // The documented POC location first, then whatever Unity considers writable.
            yield return "ux0:data/MonsterSanctuary";
            yield return Application.persistentDataPath;
            yield return Application.temporaryCachePath;
        }
    }

    /// <summary>
    /// Periodically record that the app is still running and which scene is up, and log every
    /// scene load. Both are needed to tell "still booting" from "stuck": the first device run
    /// showed one heartbeat and no scene transition, which left the boot hop ambiguous.
    /// </summary>
    /// <summary>
    /// Read-only diagnostics: heartbeat, scene transitions, and one look at the finished frame.
    ///
    /// Everything here must be non-invasive. Earlier versions disabled composite quads, re-pointed
    /// cameras and drew test geometry to find out why the screen was black; with the texture-format
    /// bug fixed (project stage, RGBA32) the game renders on its own, and any of those edits would
    /// wreck the picture.
    /// </summary>
    public sealed class BootHeartbeat : MonoBehaviour
    {
        private const double IntervalSeconds = 5.0;
        private const int IntervalFrames = 60;
        private const int ProbeFrames = 420;    // ~7 s at 60 fps, after the title screen settles
        private const int ProbeCols = 32;
        private const int ProbeRows = 16;

        private float _next;
        private float _perfNext;
        private int _frames;
        private bool _probeStarted;
        private static BootHeartbeat _instance;
        private static bool _unloading;
        private static int _lastCollectFrame = -1;

        // One settled probe (summary + PNG) per gameplay scene; the bootstrap pair is covered by
        // the one-shot title probe below.
        private static readonly System.Collections.Generic.HashSet<string> ProbedScenes =
            new System.Collections.Generic.HashSet<string>();

        private const int SceneProbeFrames = 120;   // ~2 s at 60 fps: transition fade-in is done

        private void Start()
        {
            _instance = this;
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += OnSceneLoaded;
            UnityEngine.SceneManagement.SceneManager.sceneUnloaded += OnSceneUnloaded;
        }

        private void OnDestroy()
        {
            UnityEngine.SceneManagement.SceneManager.sceneLoaded -= OnSceneLoaded;
            UnityEngine.SceneManagement.SceneManager.sceneUnloaded -= OnSceneUnloaded;
            // The sink is buffered now (MS-122): push the tail out when the object goes away.
            BootLog.FlushPending();
        }

        private void OnSceneUnloaded(UnityEngine.SceneManagement.Scene scene)
        {
            BootLog.Log("scene unloaded '" + scene.name + "' frame=" + Time.frameCount +
                        " t=" + Time.unscaledTime.ToString("0.0") + "s");
            // The game starts loading the next additive scene in the same frame it unloads the
            // old one, so both sets of scene objects/assets are briefly resident. Release the
            // old scene's unused assets as soon as Unity reports it gone.
            CollectNow("unloaded " + scene.name);
            RequestUnload("unloaded " + scene.name);
        }

        private void OnSceneLoaded(UnityEngine.SceneManagement.Scene scene,
                                   UnityEngine.SceneManagement.LoadSceneMode mode)
        {
            BootLog.Log("scene loaded '" + scene.name + "' (" + mode + ") frame=" + Time.frameCount +
                        " t=" + Time.unscaledTime.ToString("0.0") + "s");
            // This handler runs before the game's own OnSceneLoaded (it subscribed later), so
            // collect the previous scene's managed garbage before the new scene builds its
            // objects. The game's setup allocates several MB.
            CollectNow("loaded " + scene.name);
            SceneSummary(scene, "load");
            try
            {
                DumpCameras(UnityEngine.Object.FindObjectsOfType<Renderer>());
            }
            catch (Exception e)
            {
                BootLog.Log("scene[" + scene.name + "] camera probe failed: " + e.GetType().Name);
            }

            // A cutscene/level that loads but draws nothing is indistinguishable from one that
            // never loaded once the transition fade is up: the music keeps playing in both
            // cases. A per-scene frame dump answers that question from the log alone — but it is
            // a back-buffer readback plus a PNG encode of 960x544, which costs a visible stutter
            // (~1.7 s in run 99) every time the player walks into a new area. Dev builds only.
            if (scene.name == "MainMenu" || scene.name == "MainScene") return;
            if (!ProbedScenes.Add(scene.name)) return;
            StartCoroutine(SceneProbe(scene.name));
        }

        private System.Collections.IEnumerator SceneProbe(string name)
        {
            for (int i = 0; i < SceneProbeFrames; i++) yield return null;
#if MS_DEV_DIAG
            // Only the frame capture needs a finished frame. Waiting for the end of the frame in a
            // shipped build made the probe frame pay the presentation sync for nothing (MS-119).
            yield return new WaitForEndOfFrame();
#endif
            try
            {
                double started = Time.realtimeSinceStartup;
                SceneSummary(UnityEngine.SceneManagement.SceneManager.GetSceneByName(name), "settled");
                BootLog.Log("scene[" + name + "] settled probe=" +
                            ((Time.realtimeSinceStartup - started) * 1000.0).ToString("0.0") + "ms");
            }
            catch (Exception e)
            {
                BootLog.Log("scene[" + name + "] settled probe failed: " + e.GetType().Name);
            }
#if MS_DEV_DIAG
            // Dev only: the `frame[scene-…]` luminance map and PNG. The readback is the whole
            // cost of the settled probe, so it must never run in a shipped build.
            Frame("scene-" + Sanitize(name), ProbeCols, ProbeRows);
            // Dev only: what particles survived the transition and what this scene keeps resident.
            DevDiag.OnSceneSettled(name);
#endif
            // No `Resources.UnloadUnusedAssets` here (MS-118). It used to hang off this probe, and
            // because `ProbedScenes` makes the probe one-shot per scene name, the unload was too:
            // the first visit to each area paid ~1.8 s of main-thread liveness traversal *after*
            // the fade-in (run 106: 23 first visits, ~0 MB reclaimed by any of them). The old
            // scene's assets are already freed by the `RequestUnload` on `sceneUnloaded`, which
            // runs while the transition is still masked and takes ~0.4 s. Do not put an unload
            // back on a diagnostic probe: a memory operation must not depend on a log one-shot.
        }

        /// <summary>
        /// Start an unused-asset unload unless one is already running. Safe to call from a
        /// state transition: Unity only frees objects nothing references, which are reloaded
        /// on demand if the game asks for them again.
        /// </summary>
        internal static void RequestUnload(string why)
        {
            if (_instance == null || _unloading) return;
            _instance.StartCoroutine(UnloadUnused(why));
        }

        /// <summary>
        /// Force a managed collection and log what it reclaimed. The game allocates a steady
        /// stream of garbage (per-frame debug strings, UI/pathfinding temporaries) but Boehm only
        /// collects on scene transitions, so the heap climbs until an allocation fails.
        /// </summary>
        internal static void CollectNow(string why)
        {
            // A transition fires `sceneUnloaded` and `sceneLoaded` in the same frame (and a state
            // change can land there too), so this used to run two full Boehm collections
            // microseconds apart. The second one cannot free anything the first did not, but it
            // still costs ~380 ms — and it lands inside the loading frame. Measured on run 106:
            // every transition carries both (`memory: collect (unloaded …)` then
            // `(loaded …)` at boot), so one full collection per frame is the rule (MS-118).
            if (Time.frameCount == _lastCollectFrame) return;
            _lastCollectFrame = Time.frameCount;
            try
            {
                long before = GC.GetTotalMemory(false);
                double started = Time.realtimeSinceStartup;
                GC.Collect();
                double collectMs = (Time.realtimeSinceStartup - started) * 1000.0;
                long after = GC.GetTotalMemory(false);
                PerfProbe.LastCollect = Time.realtimeSinceStartup;
                if (before - after >= 256 * 1024)
                {
                    BootLog.Log("memory: collect (" + why + ") " + (before / (1024 * 1024)) + "MB -> " +
                                (after / (1024 * 1024)) + "MB gc=" + collectMs.ToString("0") + "ms");
                }
                MemoryCompat.MarkCollected(after);
            }
            catch (Exception e)
            {
                BootLog.Log("memory: collect failed (" + why + "): " + e.GetType().Name);
            }
        }

        private static System.Collections.IEnumerator UnloadUnused(string why)
        {
            _unloading = true;
            long before = MemoryAllocatedMb();
            double started = Time.realtimeSinceStartup;
            BootLog.Log("memory: unloading unused assets (" + why + ") alloc=" + before + "MB");
            AsyncOperation operation = null;
            try
            {
                operation = Resources.UnloadUnusedAssets();
            }
            catch (Exception e)
            {
                BootLog.Log("memory: unload failed (" + why + "): " + e.GetType().Name);
                _unloading = false;
                yield break;
            }
            while (operation != null && !operation.isDone) yield return null;
            double collectMs = 0.0;
            try
            {
                double collectStart = Time.realtimeSinceStartup;
                GC.Collect();
                collectMs = (Time.realtimeSinceStartup - collectStart) * 1000.0;
            }
            catch (Exception)
            {
            }
            PerfProbe.LastUnload = Time.realtimeSinceStartup;
            // `took` is wall time from request to done and spans frames (the traversal is async);
            // `gc` is the part inside the finishing frame. `took - gc` is therefore the unload's
            // own main-thread cost, which is what shows up as a `slow frame` (MS-118).
            BootLog.Log("memory: unloaded (" + why + ") alloc=" + before + "MB -> " +
                        MemoryAllocatedMb() + "MB took=" +
                        (Time.realtimeSinceStartup - started).ToString("0.00") + "s gc=" +
                        collectMs.ToString("0") + "ms");
            _unloading = false;
        }

        internal static long MemoryAllocatedMb()
        {
            try
            {
                return UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / (1024 * 1024);
            }
            catch (Exception)
            {
                return -1;
            }
        }

        internal static long MemoryReservedMb()
        {
            try
            {
                return UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong() / (1024 * 1024);
            }
            catch (Exception)
            {
                return -1;
            }
        }


        private static string Sanitize(string name)
        {
            StringBuilder sb = new StringBuilder(name.Length);
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                sb.Append((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                          (c >= '0' && c <= '9') ? c : '-');
            }
            return sb.ToString();
        }

        /// <summary>
        /// Scene/content/state facts that separate the three "black screen" causes: the scene never
        /// loaded, the scene loaded but has no map/player/camera, or the transition fade is stuck.
        /// Everything is read-only reflection; a missing member only costs one log line.
        /// </summary>
        private static void SceneSummary(UnityEngine.SceneManagement.Scene scene, string when)
        {
            try
            {
                StringBuilder sb = new StringBuilder(160);
                sb.Append("scene[").Append(scene.name).Append("] ").Append(when)
                  .Append(" active='").Append(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name)
                  .Append("' loaded=").Append(UnityEngine.SceneManagement.SceneManager.sceneCount)
                  .Append(" roots=").Append(scene.IsValid() ? scene.GetRootGameObjects().Length : -1)
                  .Append(" timeScale=").Append(Time.timeScale.ToString("0.00"));

                // The per-tag object scans are only worth it where they are free: the `load` line
                // runs inside the load frame. The `settled` line runs 2 s later in gameplay, first
                // visit only, and the seven scans were most of its cost (MS-119). `roots=` already
                // catches a scene that emptied itself; use a dev build for the tag counts.
                if (when != "settled")
                {
                    string[] tags = { "MapSettings", "Player", "IntroScript", "Tilemap", "Tilemap2", "Water", "Teleport" };
                    for (int i = 0; i < tags.Length; i++)
                    {
                        try
                        {
                            sb.Append(' ').Append(tags[i]).Append('=')
                              .Append(GameObject.FindGameObjectsWithTag(tags[i]).Length);
                        }
                        catch (Exception)
                        {
                        }
                    }
                }
                BootLog.Log(sb.ToString());

                BootLog.Log("scene[" + scene.name + "] game=" + GameStateName() +
                            " player=" + PlayerState() + " overlay=" + OverlayState());
            }
            catch (Exception e)
            {
                BootLog.Log("scene summary failed: " + e.GetType().Name + ": " + e.Message);
            }
        }

        internal const System.Reflection.BindingFlags AnyMember =
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.NonPublic;

        internal static Type FindType(string name)
        {
            try
            {
                var assemblies = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < assemblies.Length; i++)
                {
                    Type type = assemblies[i].GetType(name, false);
                    if (type != null) return type;
                }
            }
            catch (Exception)
            {
            }
            return null;
        }

        private static Type _gameStateType;
        private static UnityEngine.Object _gameStateManager;
        private static System.Reflection.PropertyInfo _stateProperty;
        private static System.Reflection.PropertyInfo _currentStateProperty;
        private static System.Reflection.PropertyInfo _idProperty;
        private static object _stateMachine;

        internal static string GameStateName()
        {
            try
            {
                // Called at 10 Hz by the memory guard, so cache every reflection lookup: the
                // type/manager/property search is what used to make this expensive.
                if (_gameStateType == null) _gameStateType = FindType("GameStateManager");
                if (_gameStateType == null) return "<no-type>";
                if (_gameStateManager == null)
                {
                    _gameStateManager = UnityEngine.Object.FindObjectOfType(_gameStateType);
                    _stateMachine = null;
                }
                if (_gameStateManager == null) return "<no-instance>";
                if (_stateMachine == null)
                {
                    if (_stateProperty == null) _stateProperty = _gameStateType.GetProperty("State", AnyMember);
                    _stateMachine = _stateProperty == null ? null : _stateProperty.GetValue(_gameStateManager, null);
                    if (_stateMachine == null) return "<no-machine>";
                }
                if (_currentStateProperty == null)
                {
                    _currentStateProperty = _stateMachine.GetType().GetProperty("CurrentState", AnyMember);
                }
                object current = _currentStateProperty == null ? null : _currentStateProperty.GetValue(_stateMachine, null);
                if (current == null) return "<no-state>";
                if (_idProperty == null) _idProperty = current.GetType().GetProperty("ID", AnyMember);
                object id = _idProperty == null ? null : _idProperty.GetValue(current, null);
                return id == null ? "<no-id>" : id.ToString();
            }
            catch (Exception e)
            {
                return "probe-failed:" + e.GetType().Name;
            }
        }

        private static Type _playerType;
        private static Component _player;

        private static string PlayerState()
        {
            try
            {
                if (_playerType == null) _playerType = FindType("PlayerController");
                if (_playerType == null) return "<no-type>";
                // Cached: `FindObjectOfType` walks Unity's object registry and the settled probe
                // paid ~100 ms for these two lookups on the device (MS-119). A destroyed object
                // compares equal to null, so a recreated player is found again on the next call.
                if (_player == null) _player = UnityEngine.Object.FindObjectOfType(_playerType) as Component;
                if (_player == null) return "<no-instance>";
                Vector3 position = _player.transform.position;
                return (_player.gameObject.activeInHierarchy ? "active" : "inactive") +
                       "@" + position.x.ToString("0.0") + "," + position.y.ToString("0.0");
            }
            catch (Exception e)
            {
                return "probe-failed:" + e.GetType().Name;
            }
        }

        private static Type _uiType;
        private static UnityEngine.Object _uiController;
        private static System.Reflection.FieldInfo _overlayField;
        private static SpriteRenderer _overlaySprite;

        /// <summary>
        /// Alpha of the full-screen fade sprite. A loaded scene behind an overlay stuck at alpha 1
        /// looks exactly like a scene that never loaded.
        /// </summary>
        private static string OverlayState()
        {
            try
            {
                if (_uiType == null) _uiType = FindType("UIController");
                if (_uiType == null) return "<no-type>";
                if (_uiController == null) _uiController = UnityEngine.Object.FindObjectOfType(_uiType);
                if (_uiController == null) return "<no-instance>";
                if (_overlayField == null) _overlayField = _uiType.GetField("Overlay", AnyMember);
                object overlay = _overlayField == null ? null : _overlayField.GetValue(_uiController);
                Component component = overlay as Component;
                if (component == null) return "<no-overlay>";
                if (_overlaySprite == null) _overlaySprite = component.gameObject.GetComponent<SpriteRenderer>();
                string alpha = _overlaySprite == null ? "<no-sprite>"
                    : _overlaySprite.color.a.ToString("0.00");
                return (component.gameObject.activeInHierarchy ? "shown" : "hidden") + " a=" + alpha;
            }
            catch (Exception e)
            {
                return "probe-failed:" + e.GetType().Name;
            }
        }

        private void Update()
        {
            _frames++;

            // One float store + one compare per frame, no allocation (MS-002). The periodic
            // `perf:`/slow-frame lines are emitted from the heartbeat block below.
            PerfProbe.Frame();
            SlowMo.Frame();

            if (!_probeStarted)
            {
                _probeStarted = true;
                StartCoroutine(Probe());
            }

#if MS_DEV_DIAG
            DevDiag.Tick();
#endif

            // Replace the game's AudioMixer crossfade (the PSP2 backend does not apply the
            // mixer volume parameters, so the old BGM kept playing over the new one) and
            // release unused assets when the player returns from combat or the pause menu
            // (the app has no memory to spare for the menu's monster/summary atlases).
            AudioCompat.Tick();
            if (_frames % 6 == 0) MemoryCompat.Tick(GameStateName());

            bool due = Time.unscaledTime >= _next || _frames % IntervalFrames == 0;
            if (!due) return;
            _next = Time.unscaledTime + (float)IntervalSeconds;
            BootLog.FlushPending();
            string state = GameStateName();
            // The `alive` line is frame-scheduled above (~1-3 s); the perf window is strictly
            // 5 s so its p50/p95/p99 describe a fixed span of time whatever the frame rate.
            if (Time.unscaledTime >= _perfNext)
            {
                _perfNext = Time.unscaledTime + (float)IntervalSeconds;
                PerfProbe.Window(state);
            }
            BootLog.Log("alive frame=" + Time.frameCount + " updates=" + _frames +
                        " t=" + Time.unscaledTime.ToString("0.0") + "s" +
                        " real=" + Time.realtimeSinceStartup.ToString("0.0") + "s" +
                        " dt=" + Time.deltaTime.ToString("0.000") +
                        " ts=" + Time.timeScale.ToString("0.000") +
                        " scene='" + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + "'" +
                        " heap=" + (GC.GetTotalMemory(false) / (1024 * 1024)) + "MB" +
                        " alloc=" + MemoryAllocatedMb() + "MB" +
                        " reserved=" + MemoryReservedMb() + "MB");
        }

        private System.Collections.IEnumerator Probe()
        {
            for (int i = 0; i < ProbeFrames; i++) yield return null;   // frame-based, ignores timeScale
            yield return new WaitForEndOfFrame();

            Renderer[] renderers = UnityEngine.Object.FindObjectsOfType<Renderer>();
            DumpCameras(renderers);
            ProbeMenuState();
#if MS_DEV_DIAG
            Frame("title", ProbeCols, ProbeRows);
#endif
        }

        /// <summary>Camera and scene facts. Read-only — nothing here changes what is rendered.</summary>
        private static void DumpCameras(Renderer[] renderers)
        {
            try
            {
                Camera[] cameras = Camera.allCameras;
                BootLog.Log("cameras=" + cameras.Length + " screen=" + Screen.width + "x" + Screen.height +
                            " activeScene='" + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + "'" +
                            " loadedScenes=" + UnityEngine.SceneManagement.SceneManager.sceneCount);
                for (int i = 0; i < cameras.Length; i++)
                {
                    Camera camera = cameras[i];
                    Vector3 position = camera.transform.position;
                    RenderTexture target = camera.targetTexture;
                    BootLog.Log("  cam " + i + " '" + camera.name + "' depth=" + camera.depth +
                                " clear=" + camera.clearFlags + " mask=" + camera.cullingMask +
                                " ortho=" + camera.orthographic +
                                (camera.orthographic ? " size=" + camera.orthographicSize.ToString("0.0")
                                                     : " fov=" + camera.fieldOfView.ToString("0.0")) +
                                " pos=" + position.x.ToString("0.0") + "," + position.y.ToString("0.0") +
                                "," + position.z.ToString("0.0") +
                                " target=" + (target == null ? "screen"
                                    : target.name + " " + target.width + "x" + target.height));
                }

                int visible = 0;
                for (int i = 0; i < renderers.Length; i++) if (renderers[i].isVisible) visible++;
                BootLog.Log("renderers=" + renderers.Length + " visible=" + visible);
                BootLog.Log("  pixelcam: " + PixelCameraInfo());
                BootLog.Log("  lights: " + LightInfo());
            }
            catch (Exception e)
            {
                BootLog.Log("camera probe failed: " + e.GetType().Name + ": " + e.Message);
            }
        }

        /// <summary>
        /// Read-only view of the pixel-camera compositor: the blur amount, the quad alphas/scales
        /// and the render-texture filter. Seams/dimness on device are diagnosed from these values.
        /// </summary>
        private static string PixelCameraInfo()
        {
            try
            {
                Type type = FindType("PixelCamera2D");
                if (type == null) return "<no-type>";
                UnityEngine.Object camera = UnityEngine.Object.FindObjectOfType(type);
                if (camera == null) return "<no-instance>";

                object blur = type.GetField("currentBlur", AnyMember)?.GetValue(camera);
                var text = new StringBuilder("blur=" + (blur == null ? "?" : blur.ToString()));

                var quads = type.GetField("quads", AnyMember)?.GetValue(camera) as IList;
                if (quads != null)
                {
                    text.Append(" quads=").Append(quads.Count);
                    for (int i = 0; i < quads.Count; i++)
                    {
                        var renderer = quads[i] as Renderer;
                        if (renderer == null) continue;
                        Material material = renderer.sharedMaterial;
                        Color color = material == null ? Color.magenta : material.color;
                        Vector3 scale = renderer.transform.localScale;
                        text.Append(" q").Append(i)
                            .Append("=a").Append(color.a.ToString("0.00"))
                            .Append(",r").Append(color.r.ToString("0.00"))
                            .Append(",s").Append(scale.x.ToString("0.00"));
                    }
                }

                var final = type.GetField("FinalCamRect", AnyMember)?.GetValue(camera) as Renderer;
                if (final != null)
                {
                    Material material = final.sharedMaterial;
                    Color color = material == null ? Color.magenta : material.color;
                    Vector3 scale = final.transform.localScale;
                    Vector3 local = final.transform.localPosition;
                    text.Append(" final=a").Append(color.a.ToString("0.00"))
                        .Append(",r").Append(color.r.ToString("0.00"))
                        .Append(",s").Append(scale.x.ToString("0.00"))
                        .Append(" fp=").Append(local.x.ToString("0.000000"))
                        .Append(" fs=").Append(scale.x.ToString("0.000000")).Append("x")
                        .Append(scale.y.ToString("0.000000"));
                    Camera finalCam = final.transform.parent == null
                        ? null : final.transform.parent.GetComponent<Camera>();
                    if (finalCam != null)
                    {
                        Rect pixelRect = finalCam.pixelRect;
                        Matrix4x4 projection = finalCam.projectionMatrix;
                        text.Append(" px=").Append(pixelRect.x.ToString("0.0")).Append(",")
                            .Append(pixelRect.y.ToString("0.0")).Append(",")
                            .Append(pixelRect.width.ToString("0.0")).Append(",")
                            .Append(pixelRect.height.ToString("0.0"))
                            .Append(" proj=").Append(projection.m00.ToString("0.0000")).Append(",")
                            .Append(projection.m03.ToString("0.0000")).Append(",")
                            .Append(projection.m11.ToString("0.0000")).Append(",")
                            .Append(projection.m13.ToString("0.0000"));
                    }
                }

                var target = type.GetField("SecondRenderTexture", AnyMember)?.GetValue(camera)
                    as RenderTexture;
                if (target != null)
                {
                    text.Append(" rt=").Append(target.width).Append("x").Append(target.height)
                        .Append(" filter=").Append(target.filterMode);
                }
                return text.ToString();
            }
            catch (Exception e)
            {
                return "probe-failed:" + e.GetType().Name + ": " + e.Message;
            }
        }

        /// <summary>
        /// Read-only summary of the LightAffectedObject tint path. The game multiplies the
        /// sprite vertex colour by AffectedColor; if the room lights are missing on device, every
        /// lit tree/enemy stays at the dark initial value while the unlit ground looks normal.
        /// </summary>
        private static string LightInfo()
        {
            try
            {
                Type type = FindType("LightAffectedObject");
                if (type == null) return "<no-type>";
                UnityEngine.Object[] objects = UnityEngine.Object.FindObjectsOfType(type);
                var text = new StringBuilder("count=" + objects.Length);

                Type spriteType = FindType("tk2dBaseSprite");
                var affectedProperty = type.GetProperty("AffectedColor", AnyMember);
                int shown = 0;
                for (int i = 0; i < objects.Length && shown < 6; i++)
                {
                    var component = objects[i] as Component;
                    if (component == null) continue;
                    Color affected = Color.magenta;
                    if (affectedProperty != null)
                    {
                        object value = affectedProperty.GetValue(objects[i], null);
                        if (value is Color) affected = (Color)value;
                    }
                    Color sprite = Color.magenta;
                    if (spriteType != null)
                    {
                        Component spriteComponent = component.GetComponent(spriteType);
                        if (spriteComponent != null)
                        {
                            var colorProperty = spriteType.GetProperty("color", AnyMember);
                            if (colorProperty != null)
                            {
                                object value = colorProperty.GetValue(spriteComponent, null);
                                if (value is Color) sprite = (Color)value;
                            }
                        }
                    }
                    text.Append(" L").Append(i)
                        .Append("=sprite(").Append(sprite.r.ToString("0.00")).Append(",")
                        .Append(sprite.g.ToString("0.00")).Append(",")
                        .Append(sprite.b.ToString("0.00")).Append(")")
                        .Append("/aff(").Append(affected.r.ToString("0.00")).Append(",")
                        .Append(affected.g.ToString("0.00")).Append(",")
                        .Append(affected.b.ToString("0.00")).Append(")");
                    shown++;
                }
                return text.ToString();
            }
            catch (Exception e)
            {
                return "probe-failed:" + e.GetType().Name + ": " + e.Message;
            }
        }

        /// <summary>Menu selection state and the alpha of the elements that matter.</summary>
        private static void ProbeMenuState()
        {
            try
            {
                Type menuType = null;
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    menuType = assembly.GetType("MainMenu", false);
                    if (menuType != null) break;
                }
                if (menuType == null)
                {
                    BootLog.Log("MainMenu type not found");
                    return;
                }
                UnityEngine.Object menu = UnityEngine.Object.FindObjectOfType(menuType);
                if (menu == null)
                {
                    BootLog.Log("MainMenu instance not found");
                    return;
                }
                const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
                var stateField = menuType.GetField("state", flags);
                string state = stateField == null ? "<no field>" : (stateField.GetValue(menu) ?? "null").ToString();
                var listField = menuType.GetField("MenuList", flags);
                var list = listField == null ? null : listField.GetValue(menu) as Component;
                BootLog.Log("MainMenu state=" + state + " MenuList active=" +
                            (list == null ? "<none>" : list.gameObject.activeInHierarchy.ToString()));
            }
            catch (Exception e)
            {
                BootLog.Log("menu state probe failed: " + e.GetType().Name + ": " + e.Message);
            }
        }

        // Dev builds only: a 960x544 back-buffer readback, `GetPixels32` and a PNG encode cost a
        // visible stutter on the device (run 99 logged a 1.76 s frame on every area load), and a
        // shipped game must not hitch when the player walks into a new room. The cheap scene
        // summary, camera dump and `pixelcam:` line still ship in release (MS-115).
#if MS_DEV_DIAG
        /// <summary>
        /// Capture the finished frame as a PNG next to the log, plus a coarse luminance map.
        /// `ReadPixels` from the back buffer is the only way to see what the console really shows.
        /// </summary>
        private static void Frame(string label, int cols, int rows)
        {
            try
            {
                int width = Screen.width;
                int height = Screen.height;
                Texture2D texture = new Texture2D(width, height, TextureFormat.RGB24, false);
                texture.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                texture.Apply();
                Color32[] pixels = texture.GetPixels32();
                SavePng(texture, label);
                UnityEngine.Object.Destroy(texture);
                if (pixels == null || pixels.Length == 0)
                {
                    BootLog.Log("frame[" + label + "]: no pixels");
                    return;
                }

                long sum = 0;
                int lit = 0;
                for (int i = 0; i < pixels.Length; i++)
                {
                    int luminance = Luminance(pixels[i]);
                    sum += luminance;
                    if (luminance > 8) lit++;
                }
                BootLog.Log("frame[" + label + "]: " + width + "x" + height + " lit=" + lit + "/" +
                            pixels.Length + " mean=" + ((double)sum / pixels.Length).ToString("0.00"));

                const string ramp = " .:-=+*#%@";
                for (int row = rows - 1; row >= 0; row--)
                {
                    StringBuilder sb = new StringBuilder(cols + 12);
                    sb.Append("  ").Append(label).Append(" |");
                    int y0 = row * height / rows;
                    int y1 = (row + 1) * height / rows;
                    for (int col = 0; col < cols; col++)
                    {
                        int x0 = col * width / cols;
                        int x1 = (col + 1) * width / cols;
                        long block = 0;
                        int count = 0;
                        for (int y = y0; y < y1; y += 3)
                        {
                            for (int x = x0; x < x1; x += 3)
                            {
                                block += Luminance(pixels[y * width + x]);
                                count++;
                            }
                        }
                        int average = count == 0 ? 0 : (int)(block / count);
                        sb.Append(ramp[average * (ramp.Length - 1) / 255]);
                    }
                    sb.Append('|');
                    BootLog.Log(sb.ToString());
                }
            }
            catch (Exception e)
            {
                BootLog.Log("frame[" + label + "] failed: " + e.GetType().Name + ": " + e.Message);
            }
        }

        /// <summary>Write the captured frame next to the log so the picture can be looked at.</summary>
        private static void SavePng(Texture2D texture, string label)
        {
            try
            {
                string directory = BootLog.LogDirectory;
                if (string.IsNullOrEmpty(directory)) return;
                byte[] png = texture.EncodeToPNG();
                if (png == null || png.Length == 0) return;
                string file = System.IO.Path.Combine(directory, "frame-" + label + ".png");
                System.IO.File.WriteAllBytes(file, png);
                BootLog.Log("png[" + label + "]: " + png.Length + " bytes -> " + file);
            }
            catch (Exception e)
            {
                BootLog.Log("png[" + label + "] failed: " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static int Luminance(Color32 color)
        {
            return (color.r * 30 + color.g * 59 + color.b * 11) / 100;
        }
#endif
    }

    /// <summary>
    /// Crossfade the game's two BGM AudioSources without the AudioMixer.
    ///
    /// `AudioController` keeps two sources and fades them with
    /// `mixer.SetFloat("Volume1"/"Volume2", dB)`. The PSP2 audio backend does not apply those
    /// mixer parameters, so the source that should fade out keeps playing at full volume:
    /// after a battle the combat theme kept playing on top of the exploration theme. This
    /// mirrors the same linear crossfade/fade-out into `AudioSource.volume`, which the backend
    /// does honour, and leaves the mixers alone. The game never writes `AudioSource.volume`
    /// itself, so there is nothing to fight over.
    /// </summary>
    internal static class AudioCompat
    {
        private static bool _failed;
        private static int _frames;
        private static Type _type;
        private static UnityEngine.Object _instance;
        private static System.Reflection.FieldInfo _primary;
        private static System.Reflection.FieldInfo _secondary;
        private static System.Reflection.FieldInfo _isPrimary;
        private static System.Reflection.FieldInfo _isCrossFading;
        private static System.Reflection.FieldInfo _isFadingOut;
        private static System.Reflection.FieldInfo _timer;
        private static System.Reflection.FieldInfo _duration;
        private static System.Reflection.FieldInfo _primaryMax;
        private static System.Reflection.FieldInfo _secondaryMax;
        private static System.Reflection.PropertyInfo _isSilent;
        private static bool _lastPrimary;
        private static string _lastClip = "";

        internal static void Tick()
        {
            if (_failed) return;
            if ((++_frames & 1) != 0) return;   // 30 Hz is plenty for a 0.5-2 s fade
            try
            {
                if (_instance == null) Resolve();
                if (_instance == null) return;

                bool primary = (bool)_isPrimary.GetValue(_instance);
                bool crossFading = (bool)_isCrossFading.GetValue(_instance);
                bool fadingOut = (bool)_isFadingOut.GetValue(_instance);
                bool silent = _isSilent != null && (bool)_isSilent.GetValue(_instance, null);

                AudioSource first = _primary.GetValue(_instance) as AudioSource;
                AudioSource second = _secondary.GetValue(_instance) as AudioSource;
                if (first == null || second == null) return;

                float maxFirst = (float)_primaryMax.GetValue(_instance);
                float maxSecond = (float)_secondaryMax.GetValue(_instance);
                float progress = 1f;
                if (crossFading || fadingOut)
                {
                    float duration = (float)_duration.GetValue(_instance);
                    float elapsed = (float)_timer.GetValue(_instance);
                    progress = duration <= 0.0001f ? 1f : Mathf.Clamp01(elapsed / duration);
                }

                float firstVolume;
                float secondVolume;
                if (fadingOut || silent)
                {
                    // FadeOutBGM fades the *primary* source out; the other one is already silent.
                    float level = silent ? 0f : 1f - progress;
                    firstVolume = primary ? maxFirst * level : 0f;
                    secondVolume = primary ? 0f : maxSecond * level;
                }
                else if (crossFading)
                {
                    firstVolume = primary ? maxFirst * progress : maxFirst * (1f - progress);
                    secondVolume = primary ? maxSecond * (1f - progress) : maxSecond * progress;
                }
                else
                {
                    firstVolume = primary ? maxFirst : 0f;
                    secondVolume = primary ? 0f : maxSecond;
                }

                Set(first, firstVolume);
                Set(second, secondVolume);

                AudioSource active = primary ? first : second;
                string clip = active.clip == null ? "<none>" : active.clip.name;
                if (primary != _lastPrimary || clip != _lastClip)
                {
                    _lastPrimary = primary;
                    _lastClip = clip;
                    BootLog.Log("audio: active BGM source=" + (primary ? "primary" : "secondary") +
                                " clip='" + clip + "'");
                }
            }
            catch (Exception e)
            {
                _failed = true;
                BootLog.Log("audio compat disabled: " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static void Set(AudioSource source, float volume)
        {
            if (Mathf.Abs(source.volume - volume) > 0.001f) source.volume = volume;
        }

        private static void Resolve()
        {
            if (_type == null)
            {
                _type = BootHeartbeat.FindType("AudioController");
                if (_type == null) return;
                _primary = _type.GetField("audioSourcePrimary", BootHeartbeat.AnyMember);
                _secondary = _type.GetField("audioSourceSecondary", BootHeartbeat.AnyMember);
                _isPrimary = _type.GetField("isPrimaryPlaying", BootHeartbeat.AnyMember);
                _isCrossFading = _type.GetField("isCrossFading", BootHeartbeat.AnyMember);
                _isFadingOut = _type.GetField("isFadingOut", BootHeartbeat.AnyMember);
                _timer = _type.GetField("crossFadeTimer", BootHeartbeat.AnyMember);
                _duration = _type.GetField("crossFadeDuration", BootHeartbeat.AnyMember);
                _primaryMax = _type.GetField("primaryMaxVolume", BootHeartbeat.AnyMember);
                _secondaryMax = _type.GetField("secondaryMaxVolume", BootHeartbeat.AnyMember);
                _isSilent = _type.GetProperty("IsSilent", BootHeartbeat.AnyMember);
                if (_primary == null || _secondary == null || _isPrimary == null ||
                    _isCrossFading == null || _isFadingOut == null || _timer == null ||
                    _duration == null || _primaryMax == null || _secondaryMax == null)
                {
                    throw new MissingMemberException("AudioController fields changed");
                }
            }
            _instance = UnityEngine.Object.FindObjectOfType(_type);
        }
    }

    /// <summary>
    /// Release unused assets at safe points. This game loads every level additively, so Unity
    /// never runs its Single-mode cleanup, and it never calls `Resources.UnloadUnusedAssets`
    /// itself. After a battle, the combat UI/effects and their atlases stay resident; the
    /// pause menu then has no headroom left and the Boehm heap cannot expand (device crash
    /// dump: `psp2_get_mem` → `bkpt` from `GC_expand_hp_inner`). The title and intro scenes'
    /// atlases are freed the same way.
    /// </summary>
    internal static class MemoryCompat
    {
        private static string _lastState = "";
        private static long _heapAfterCollect;

        // A full Boehm collection costs a flat ~340 ms on the device whatever it frees (run 107:
        // `gc=337–344ms` at heap 55–59 MB; ~390 ms at 60–67 MB), so the only lever is how often it
        // runs, and the cost per session is `garbage / limit * 340 ms`. The 2026-11-24 47-minute
        // log puts 90 of 96 threshold collections in `Combat`, one every 12.7 s (median) — combat
        // grows the managed heap at ~19 MB/min while `Exploring` stays under 1 MB/min — and they
        // were ~35 s of frozen battle time. 6 MB cuts that by about a third for +2 MB of peak heap
        // (trigger 61–69 MB -> 63–71 MB, with `alloc` peaking near 100 MB). Do not raise it
        // further without the soak: the ceiling this guard exists for is the `GC_expand_hp_inner`
        // failure at `alloc=73 MB` that `ATTRIBUTE2=0x0C` (+109 MB) was added to survive.
        private const long GrowLimit = 6L * 1024 * 1024;

        internal static void Tick(string state)
        {
            if (state == null) return;

            // The game allocates a steady stream of garbage (debug strings, UI/pathfinding
            // temporaries) but Boehm only collects on scene transitions. During 20 s of normal
            // walking the heap climbs ~10 MB; the next battle-start allocation then fails in
            // `GC_expand_hp_inner`. Collect whenever a few MB have accumulated, in every state.
            long heap = GC.GetTotalMemory(false);
            if (_heapAfterCollect == 0) _heapAfterCollect = heap;

            if (state != _lastState)
            {
                _lastState = state;
                if (state == "Combat")
                {
                    // Battle start is the biggest single allocation burst in the game; collect the
                    // managed garbage before the combat UI/monster prefabs load.
                    BootHeartbeat.CollectNow("state -> Combat");
                }
                // No Resources.UnloadUnusedAssets on pure state changes (MS-403). Runs 69/71 logged
                // 18 such unloads reclaiming 0-1 MB in total, while each one runs IL2CPP's liveness
                // traversal - the code that null-dereferenced in SafeGrowArray. Scene load/unload
                // still requests an unload, which is where assets actually become unreferenced;
                // the heap threshold below still drives managed collections during long sessions.
                return;
            }

            if (heap - _heapAfterCollect >= GrowLimit)
            {
                BootHeartbeat.CollectNow("heap +" + ((heap - _heapAfterCollect) / (1024 * 1024)) + "MB");
            }
        }

        internal static void MarkCollected(long heap)
        {
            _heapAfterCollect = heap;
        }
    }

    /// <summary>
    /// Watches the global time scale (MS-117).
    ///
    /// The game's slow-motion effect is `ActionSlowDown`: <c>SlowDown()</c> stores the current
    /// scale and multiplies it by `TimeScale` (0.1 for the tackle/wall impact), and
    /// <c>FastenUp()</c> — called from the component's own <c>Update</c> once its scaled
    /// accumulator passes `Delay + Duration * TimeScale` — puts it back. If that component stops
    /// updating before it gets there, the whole game stays at 0.1x: the frame rate is untouched
    /// (`perf:` p50 stays 16.7 ms) and only `Time.deltaTime` shrinks, which is exactly the run-106
    /// report (break a wall in MountainPath, never speed up again).
    ///
    /// This probe does three things, all off the per-frame path in the normal case (one float read
    /// and one compare):
    ///  * logs every change of the scale (a handful of lines per session), with the game state;
    ///  * for the first exploration slow-down of a session, samples the live `ActionSlowDown`
    ///    components for a few frames — alive/absent, enabled, `isSlowedDown` and `dTimeAcc` — so
    ///    the log shows whether the owner died or merely froze;
    ///  * restores the scale if a slow-down outlives every configured effect (the longest in the
    ///    game is 3.4 s; in exploration the only one is 0.2 s).
    /// </summary>
    internal static class SlowMo
    {
        private const float Normal = 0.999f;
        private const float ExplorationLimit = 1.2f;   // the only exploration slow-down is 0.2 s
        private const float DefaultLimit = 5.0f;       // longest configured effect is 3.4 s

        private static float _last = 1f;
        private static float _below;
        private static string _state = "";
        private static int _frames;
        private static string _ownerText = "";

        // Sampled owner frames: dense at the start (where the owner either advances or dies),
        // then sparse. Eight lines instead of one per frame keeps the log short and the file
        // writes from perturbing the very timing being measured.
        private static bool SampleAt(int frame)
        {
            return frame == 1 || frame == 2 || frame == 3 || frame == 5 || frame == 8 ||
                   frame == 13 || frame == 21 || frame == 32;
        }

        private static Type _type;
        private static System.Reflection.FieldInfo _acc, _delay, _duration, _scale, _slowed;
        private static UnityEngine.Object[] _owners;

        internal static void Frame()
        {
            float ts = Time.timeScale;
            if (ts >= Normal)
            {
                if (_last < Normal)
                {
                    BootLog.Log("timeScale " + _last.ToString("0.000") + " -> " + ts.ToString("0.000") +
                                " (restored) state=" + _state + " after=" + _below.ToString("0.0") + "s");
                }
                _last = ts;
                _below = 0f;
                _frames = 0;
                _ownerText = "";
                _owners = null;
                return;
            }

            if (ts != _last)
            {
                _state = BootHeartbeat.GameStateName();
                _below = 0f;
                _frames = 0;
                _ownerText = "";
                _last = ts;
                BootLog.Log("timeScale -> " + ts.ToString("0.000") + " state=" + _state +
                            " frame=" + Time.frameCount);
                if (_state == "Exploring") DumpOwners(true);
            }
            else
            {
                _last = ts;
            }

            _below += Time.unscaledDeltaTime;
            _frames++;
            if (_owners != null && SampleAt(_frames)) DumpOwners(false);

            float limit = _state == "Exploring" ? ExplorationLimit : DefaultLimit;
            if (_below < limit) return;

            // The owner is gone or frozen: it will never restore the scale itself. Say what is
            // known, then put the game back at normal speed so it is playable.
            BootLog.Log("slowmo stuck: " + _below.ToString("0.0") + "s at " +
                        Time.timeScale.ToString("0.000") + " state=" + _state);
            DumpOwners(true);
            try
            {
                Time.timeScale = 1f;
            }
            catch (Exception)
            {
            }
            BootLog.Log("slowmo: restored to 1.000");
            _last = 1f;
            _below = 0f;
            _frames = 0;
            _ownerText = "";
            _owners = null;
        }

        /// <summary>
        /// Dump the live `ActionSlowDown` components. `force` re-runs the search (the slow-down is
        /// created by the effect that set the scale, so it exists when the change is first seen);
        /// otherwise the cached references are re-read, which also reports a destroyed owner.
        /// </summary>
        private static void DumpOwners(bool force)
        {
            try
            {
                if (_type == null) _type = BootHeartbeat.FindType("ActionSlowDown");
                if (_type == null) return;
                if (_acc == null)
                {
                    _acc = _type.GetField("dTimeAcc", BootHeartbeat.AnyMember);
                    _delay = _type.GetField("Delay", BootHeartbeat.AnyMember);
                    _duration = _type.GetField("Duration", BootHeartbeat.AnyMember);
                    _scale = _type.GetField("TimeScale", BootHeartbeat.AnyMember);
                    _slowed = _type.GetField("isSlowedDown", BootHeartbeat.AnyMember);
                }
                if (_acc == null || _slowed == null) return;

                if (force || _owners == null) _owners = UnityEngine.Object.FindObjectsOfType(_type);

                var text = new System.Text.StringBuilder(128);
                text.Append("slowmo owner: ").Append(_owners == null ? 0 : _owners.Length).Append(" live");
                if (_owners != null)
                {
                    for (int i = 0; i < _owners.Length; i++)
                    {
                        UnityEngine.Object owner = _owners[i];
                        if (owner == null)
                        {
                            text.Append(" [").Append(i).Append(" destroyed]");
                            continue;
                        }
                        var behaviour = owner as Behaviour;
                        var component = owner as Component;
                        text.Append(" [").Append(i)
                            .Append(" '").Append(owner.name).Append("'")
                            .Append(" enabled=").Append(behaviour != null && behaviour.enabled)
                            .Append(" active=").Append(component != null && component.gameObject.activeInHierarchy)
                            .Append(" slowed=").Append(_slowed.GetValue(owner))
                            .Append(" acc=").Append(((float)_acc.GetValue(owner)).ToString("0.000"))
                            .Append(" delay=").Append(_delay == null ? "?" : ((float)_delay.GetValue(owner)).ToString("0.000"))
                            .Append(" dur=").Append(_duration == null ? "?" : ((float)_duration.GetValue(owner)).ToString("0.000"))
                            .Append(" scale=").Append(_scale == null ? "?" : ((float)_scale.GetValue(owner)).ToString("0.000"))
                            .Append("]");
                    }
                }
                string line = text.ToString();
                if (line != _ownerText)
                {
                    _ownerText = line;
                    BootLog.Log(line);
                }
            }
            catch (Exception)
            {
                // Diagnostics must never take the game down.
            }
        }
    }
}
