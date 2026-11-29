// MS.Vita.Boot — the runtime log sink and the compat fixes that ride on the boot object.
//
// The Vita has no accessible Player.log and Monster Sanctuary never writes one itself, so the
// port installs its own sink before the first scene loads.
//
// Profiles (the `code` stage compiles this assembly with -define:MS_DEV_PROFILE for dev):
//
//   release   log.txt receives a short boot ident and any Error/Exception/Assert from
//             UnityEngine.Debug. Routine lines are compiled out with the Diag() calls.
//   dev       the full sink (every Debug line), plus the 5 s heartbeat, per-scene summaries
//             and the perf ring. Development player: real managed stack traces.
//
// The compat fixes (BGM crossfade, heap guard, slow-motion restore, menu particle cleanup,
// combat overlay lifecycle) are functional and run in every profile; only their logging is
// dev-only.

using System;
using System.Collections;
using System.IO;
using System.Text;
using UnityEngine;

namespace MS.Vita
{
    public static class BootLog
    {
        private static readonly object Gate = new object();
        private static StreamWriter _writer;
        private static string _path;

        public static string Path
        {
            get { return _path; }
        }

        private static bool _installed;

        /// <summary>
        /// Install the log sink. Called from the RuntimeInitializeOnLoadMethod below *and* from the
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
                banner.AppendLine("Monster Sanctuary (PS Vita) - game data " + Application.version);
                banner.AppendLine("utc " + DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss")
                                  + " | unity " + Application.unityVersion
                                  + " | " + SystemInfo.deviceModel
                                  + " | " + SystemInfo.operatingSystem);
                banner.AppendLine("--- log ---");
                Write(banner.ToString());

                GameObject host = new GameObject("MS.Vita.Boot");
                UnityEngine.Object.DontDestroyOnLoad(host);
                host.AddComponent<BootHeartbeat>();
                Log("boot sink ready: " + _path);
            }
            catch (Exception e)
            {
                // Never let logging take the game down.
                try { Debug.LogError("[boot] log install failed: " + e); } catch (Exception) { }
            }
        }

        /// <summary>Always-on line: boot identity, compatibility events and errors.</summary>
        public static void Log(string message)
        {
            Write("[boot] " + message + Environment.NewLine);
        }

        /// <summary>Routine diagnostic line; compiled out entirely in a release build.</summary>
        [System.Diagnostics.Conditional("MS_DEV_PROFILE")]
        public static void Diag(string message)
        {
            Write("[boot] " + message + Environment.NewLine);
        }

        private static string _pending;
        private static int _pendingCount;

        private static void OnLog(string condition, string stackTrace, LogType type)
        {
            bool severe = type == LogType.Error || type == LogType.Exception || type == LogType.Assert;
#if !MS_DEV_PROFILE
            // Release: log.txt is for bug reports, not narration.
            if (!severe) return;
#endif
            string line = "[" + type + "] " + condition + Environment.NewLine;
            if (severe && !string.IsNullOrEmpty(stackTrace)) line += stackTrace + Environment.NewLine;

            // A broken audio decoder or a missing script can emit the same line hundreds of times,
            // which buries everything that matters. Collapse runs of identical lines into one entry
            // with a count; exceptions always go through untouched.
            if (type == LogType.Exception || !severe)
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
                WriteLocked(line, true);
            }
        }

        /// <summary>Emit buffered repeats and push everything to the card.</summary>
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

        // `AutoFlush = true` made every single line a write+flush to the memory card. Buffer instead
        // and flush on a timer; errors and exceptions still go straight out, because the tail of a
        // crash log is the point of having one.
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
            yield return "ux0:data/MonsterSanctuary";
            yield return Application.persistentDataPath;
            yield return Application.temporaryCachePath;
        }
    }

    /// <summary>
    /// The boot object: memory hygiene on scene transitions, the per-frame compat ticks, and
    /// (dev profile only) the heartbeat, scene summaries and perf window.
    ///
    /// Everything here must be non-invasive: earlier versions disabled composite quads,
    /// re-pointed cameras and drew test geometry to find out why the screen was black; the game
    /// now renders on its own and any of those edits would wreck the picture.
    /// </summary>
    public sealed class BootHeartbeat : MonoBehaviour
    {
        private const double IntervalSeconds = 5.0;
        private const int IntervalFrames = 60;

        private float _next;
        private float _perfNext;
        private int _frames;
        private static BootHeartbeat _instance;
        private static bool _unloading;
        private static int _lastCollectFrame = -1;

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
            // The sink is buffered: push the tail out when the object goes away.
            BootLog.FlushPending();
        }

        private void OnSceneUnloaded(UnityEngine.SceneManagement.Scene scene)
        {
            BootLog.Diag("scene unloaded '" + scene.name + "' frame=" + Time.frameCount +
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
            BootLog.Diag("scene loaded '" + scene.name + "' (" + mode + ") frame=" + Time.frameCount +
                         " t=" + Time.unscaledTime.ToString("0.0") + "s");
            // This handler runs before the game's own OnSceneLoaded (it subscribed later), so
            // collect the previous scene's managed garbage before the new scene builds its
            // objects. The game's setup allocates several MB.
            CollectNow("loaded " + scene.name);
            DarkRoomLite.OnSceneLoaded();
            ParticleLite.OnSceneLoaded();
            TorchLite.OnSceneLoaded();
#if MS_DEV_PROFILE
            SceneSummary(scene, "load");
            TorchTune.OnSceneLoaded();
#endif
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
        /// Force a managed collection. The game allocates a steady stream of garbage (per-frame
        /// debug strings, UI/pathfinding temporaries) but Boehm only collects on scene
        /// transitions, so the heap climbs until an allocation fails.
        /// </summary>
        internal static void CollectNow(string why)
        {
            // A transition fires `sceneUnloaded` and `sceneLoaded` in the same frame (and a state
            // change can land there too); the second collection cannot free anything the first
            // did not, but it still costs ~380 ms inside the loading frame.
            if (Time.frameCount == _lastCollectFrame) return;
            _lastCollectFrame = Time.frameCount;
            try
            {
                long before = GC.GetTotalMemory(false);
                double started = Time.realtimeSinceStartup;
                GC.Collect();
                double collectMs = (Time.realtimeSinceStartup - started) * 1000.0;
                long after = GC.GetTotalMemory(false);
#if MS_DEV_PROFILE
                PerfProbe.LastCollect = Time.realtimeSinceStartup;
                if (before - after >= 256 * 1024)
                {
                    BootLog.Diag("memory: collect (" + why + ") " + (before / (1024 * 1024)) + "MB -> " +
                                 (after / (1024 * 1024)) + "MB gc=" + collectMs.ToString("0") + "ms");
                }
#endif
                MemoryCompat.MarkCollected(after);
            }
            catch (Exception e)
            {
                BootLog.Diag("memory: collect failed (" + why + "): " + e.GetType().Name);
            }
        }

        private static System.Collections.IEnumerator UnloadUnused(string why)
        {
            _unloading = true;
            long before = MemoryAllocatedMb();
            double started = Time.realtimeSinceStartup;
            BootLog.Diag("memory: unloading unused assets (" + why + ") alloc=" + before + "MB");
            AsyncOperation operation = null;
            try
            {
                operation = Resources.UnloadUnusedAssets();
            }
            catch (Exception e)
            {
                BootLog.Diag("memory: unload failed (" + why + "): " + e.GetType().Name);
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
#if MS_DEV_PROFILE
            PerfProbe.LastUnload = Time.realtimeSinceStartup;
            // `took` is wall time from request to done and spans frames (the traversal is async);
            // `gc` is the part inside the finishing frame.
            BootLog.Diag("memory: unloaded (" + why + ") alloc=" + before + "MB -> " +
                         MemoryAllocatedMb() + "MB took=" +
                         (Time.realtimeSinceStartup - started).ToString("0.00") + "s gc=" +
                         collectMs.ToString("0") + "ms");
#endif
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

#if MS_DEV_PROFILE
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
                // runs inside the load frame. `roots=` already catches a scene that emptied itself.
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
                BootLog.Diag(sb.ToString());
            }
            catch (Exception e)
            {
                BootLog.Diag("scene summary failed: " + e.GetType().Name + ": " + e.Message);
            }
        }
#endif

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

        private void Update()
        {
            _frames++;

            // Compat ticks run in every profile; the diagnostics around them do not.
            SlowMo.Frame();
            AudioCompat.Tick();
            if (_frames % 6 == 0) MemoryCompat.Tick(GameStateName());
#if MS_DEV_PROFILE
            PerfProbe.Frame();
            TorchTune.Tick();

            bool due = Time.unscaledTime >= _next || _frames % IntervalFrames == 0;
            if (!due) return;
            _next = Time.unscaledTime + (float)IntervalSeconds;
            BootLog.FlushPending();
            string state = GameStateName();
            // The perf window is strictly 5 s so its p50/p95/p99 describe a fixed span of time
            // whatever the frame rate.
            if (Time.unscaledTime >= _perfNext)
            {
                _perfNext = Time.unscaledTime + (float)IntervalSeconds;
                PerfProbe.Window(state);
            }
            BootLog.Diag("alive frame=" + Time.frameCount + " updates=" + _frames +
                         " t=" + Time.unscaledTime.ToString("0.0") + "s" +
                         " real=" + Time.realtimeSinceStartup.ToString("0.0") + "s" +
                         " dt=" + Time.deltaTime.ToString("0.000") +
                         " ts=" + Time.timeScale.ToString("0.000") +
                         " scene='" + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + "'" +
                         " heap=" + (GC.GetTotalMemory(false) / (1024 * 1024)) + "MB" +
                         " alloc=" + MemoryAllocatedMb() + "MB" +
                         " reserved=" + MemoryReservedMb() + "MB");
#endif
        }

#if MS_DEV_PROFILE
        // TorchTune runs after the game's MonoBehaviours so a throttled DarkRoomLightManager is
        // held for exactly one frame and the half-size glow is applied after Torch.Update.
        private void LateUpdate()
        {
            DarkRoomLite.LateTick();
            ParticleLite.LateTick();
            TorchLite.LateTick();
            TorchTune.LateTick();
        }

        private void OnGUI()
        {
            TorchTune.DrawOverlay();
        }
#else
        private void LateUpdate()
        {
            // Production: refresh the dark-room light map every fourth frame, pause purely
            // visual particle systems whose renderer is offscreen, and stop torch flicker
            // colour uploads once per scene.
            DarkRoomLite.LateTick();
            ParticleLite.LateTick();
            TorchLite.LateTick();
        }
#endif
    }

    /// <summary>
    /// The PSP2 audio backend does not apply AudioMixer.SetFloat parameters, so the game's
    /// `mixer.SetFloat("Volume1"/"Volume2", dB)` crossfade leaves the fading source at full
    /// volume: after a battle the combat theme kept playing on top of the exploration theme.
    /// This mirrors the same linear crossfade/fade-out into `AudioSource.volume`, which the
    /// backend does honour, and leaves the mixers alone. The game never writes
    /// `AudioSource.volume` itself, so there is nothing to fight over.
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
                    BootLog.Diag("audio: active BGM source=" + (primary ? "primary" : "secondary") +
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
    /// dump: `psp2_get_mem` -> `bkpt` from `GC_expand_hp_inner`).
    /// </summary>
    internal static class MemoryCompat
    {
        private static string _lastState = "";
        private static long _heapAfterCollect;

        // A full Boehm collection costs a flat ~340 ms on the device whatever it frees, so the
        // only lever is how often it runs. Combat grows the managed heap at ~19 MB/min while
        // Exploring stays under 1 MB/min. 6 MB cuts the frozen battle time by about a third for
        // +2 MB of peak heap. Do not raise it without a soak: the ceiling this guard exists for
        // is the `GC_expand_hp_inner` failure that ATTRIBUTE2=0x0C (+109 MB) was added to survive.
        private const long GrowLimit = 6L * 1024 * 1024;

        internal static void Tick(string state)
        {
            if (state == null) return;

            // The game allocates a steady stream of garbage (debug strings, UI/pathfinding
            // temporaries) but Boehm only collects on scene transitions. Collect whenever a few
            // MB have accumulated, in every state.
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
                // No Resources.UnloadUnusedAssets on pure state changes: runs 69/71 logged 18 such
                // unloads reclaiming 0-1 MB in total while each one ran IL2CPP's liveness
                // traversal. Scene load/unload still requests an unload, which is where assets
                // actually become unreferenced; the threshold below drives collections in
                // long sessions.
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
    /// Watches the global time scale.
    ///
    /// The game's slow-motion effect is `ActionSlowDown`: <c>SlowDown()</c> stores the current
    /// scale and multiplies it by `TimeScale` (0.1 for the tackle/wall impact), and
    /// <c>FastenUp()</c> — called from the component's own <c>Update</c> once its scaled
    /// accumulator passes `Delay + Duration * TimeScale` — puts it back. If that component stops
    /// updating before it gets there, the whole game stays at 0.1x: the frame rate is untouched
    /// and only `Time.deltaTime` shrinks (break a wall in MountainPath, never speed up again).
    ///
    /// The restore is functional and runs in every profile. Logging the scale changes and the
    /// live owners is dev-only.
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
#if MS_DEV_PROFILE
        private static string _ownerText = "";
        private static Type _type;
        private static System.Reflection.FieldInfo _acc, _delay, _duration, _scale, _slowed;
        private static UnityEngine.Object[] _owners;

        // Sampled owner frames: dense at the start (where the owner either advances or dies),
        // then sparse. Eight lines instead of one per frame keeps the log short.
        private static bool SampleAt(int frame)
        {
            return frame == 1 || frame == 2 || frame == 3 || frame == 5 || frame == 8 ||
                   frame == 13 || frame == 21 || frame == 32;
        }
#endif

        internal static void Frame()
        {
            float ts = Time.timeScale;
            if (ts >= Normal)
            {
#if MS_DEV_PROFILE
                if (_last < Normal)
                {
                    BootLog.Diag("timeScale " + _last.ToString("0.000") + " -> " + ts.ToString("0.000") +
                                 " (restored) state=" + _state + " after=" + _below.ToString("0.0") + "s");
                }
                _ownerText = "";
                _owners = null;
#endif
                _last = ts;
                _below = 0f;
                _frames = 0;
                return;
            }

            if (ts != _last)
            {
                _state = BootHeartbeat.GameStateName();
                _below = 0f;
                _frames = 0;
                _last = ts;
#if MS_DEV_PROFILE
                _ownerText = "";
                BootLog.Diag("timeScale -> " + ts.ToString("0.000") + " state=" + _state +
                             " frame=" + Time.frameCount);
                if (_state == "Exploring") DumpOwners(true);
#endif
            }
            else
            {
                _last = ts;
            }

            _below += Time.unscaledDeltaTime;
            _frames++;
#if MS_DEV_PROFILE
            if (_owners != null && SampleAt(_frames)) DumpOwners(false);
#endif

            float limit = _state == "Exploring" ? ExplorationLimit : DefaultLimit;
            if (_below < limit) return;

            // The owner is gone or frozen: it will never restore the scale itself. Say what is
            // known, then put the game back at normal speed so it is playable.
            BootLog.Log("slowmo stuck: " + _below.ToString("0.0") + "s at " +
                        Time.timeScale.ToString("0.000") + " state=" + _state);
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
#if MS_DEV_PROFILE
            _ownerText = "";
            _owners = null;
#endif
        }

#if MS_DEV_PROFILE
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
                    BootLog.Diag(line);
                }
            }
            catch (Exception)
            {
                // Diagnostics must never take the game down.
            }
        }
#endif
    }
}
