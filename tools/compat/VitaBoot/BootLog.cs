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

        private static void OnLog(string condition, string stackTrace, LogType type)
        {
            string line = "[" + type + "] " + condition + Environment.NewLine;
            if (type == LogType.Error || type == LogType.Exception || type == LogType.Assert)
            {
                if (!string.IsNullOrEmpty(stackTrace)) line += stackTrace + Environment.NewLine;
            }
            Write(line);
        }

        private static void Write(string text)
        {
            lock (Gate)
            {
                if (_writer == null) return;
                try
                {
                    _writer.Write(text);
                    _writer.Flush();
                }
                catch (Exception)
                {
                    // A full or removed memory card must not break the game.
                }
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
                    _writer.AutoFlush = true;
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
    public sealed class BootHeartbeat : MonoBehaviour
    {
        private const double IntervalSeconds = 5.0;
        private const int IntervalFrames = 60;

        private float _next;
        private int _frames;

        private void Start()
        {
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += OnSceneLoaded;
        }

        private void OnDestroy()
        {
            UnityEngine.SceneManagement.SceneManager.sceneLoaded -= OnSceneLoaded;
        }

        private static void OnSceneLoaded(UnityEngine.SceneManagement.Scene scene,
                                          UnityEngine.SceneManagement.LoadSceneMode mode)
        {
            BootLog.Log("scene loaded '" + scene.name + "' (" + mode + ") frame=" + Time.frameCount +
                        " t=" + Time.unscaledTime.ToString("0.0") + "s");
        }

        private void Update()
        {
            _frames++;
            // Frame-based as well as time-based: on the first device run Time.unscaledTime
            // appeared to stop advancing, so a time-only check could silence the heartbeat.
            bool due = Time.unscaledTime >= _next || _frames % IntervalFrames == 0;
            if (!due) return;
            _next = Time.unscaledTime + (float)IntervalSeconds;
            BootLog.Log("alive frame=" + Time.frameCount + " updates=" + _frames +
                        " t=" + Time.unscaledTime.ToString("0.0") + "s" +
                        " real=" + Time.realtimeSinceStartup.ToString("0.0") + "s" +
                        " dt=" + Time.deltaTime.ToString("0.000") +
                        " scene='" + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + "'" +
                        " heap=" + (GC.GetTotalMemory(false) / (1024 * 1024)) + "MB");
        }
    }
}
