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
            if (type == LogType.Exception || !hasStack)
            {
                lock (Gate)
                {
                    if (_pending == line) { _pendingCount++; return; }
                    FlushPendingLocked();
                    _pending = line;
                    _pendingCount = 1;
                }
                return;
            }

            lock (Gate)
            {
                FlushPendingLocked();
                WriteLocked(line);
            }
        }

        /// <summary>Emit buffered repeats; the heartbeat calls this so the tail is never lost.</summary>
        public static void FlushPending()
        {
            lock (Gate) FlushPendingLocked();
        }

        private static void FlushPendingLocked()
        {
            if (_pending == null) return;
            string text = _pending;
            if (_pendingCount > 1)
            {
                text = text.TrimEnd('\r', '\n') + "   (x" + _pendingCount + ")" + Environment.NewLine;
            }
            WriteLocked(text);
            _pending = null;
            _pendingCount = 0;
        }

        private static void Write(string text)
        {
            lock (Gate) WriteLocked(text);
        }

        private static void WriteLocked(string text)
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
        private bool _probeStarted;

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
            if (!_probeStarted)
            {
                _probeStarted = true;
                StartCoroutine(Probe());
            }
            // Frame-based as well as time-based: on the first device run Time.unscaledTime
            // appeared to stop advancing, so a time-only check could silence the heartbeat.
            bool due = Time.unscaledTime >= _next || _frames % IntervalFrames == 0;
            if (!due) return;
            _next = Time.unscaledTime + (float)IntervalSeconds;
            BootLog.FlushPending();
            BootLog.Log("alive frame=" + Time.frameCount + " updates=" + _frames +
                        " t=" + Time.unscaledTime.ToString("0.0") + "s" +
                        " real=" + Time.realtimeSinceStartup.ToString("0.0") + "s" +
                        " dt=" + Time.deltaTime.ToString("0.000") +
                        " scene='" + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + "'" +
                        " heap=" + (GC.GetTotalMemory(false) / (1024 * 1024)) + "MB");
        }

        /// <summary>
        /// Once the title screen should be up, record what the GPU is actually showing.
        ///
        /// "Black screen" is otherwise unfalsifiable from the outside: the scene graph can be
        /// complete, the frame rate healthy, and the display still black because no camera sees
        /// anything, a full-screen overlay is opaque, or the picture is off-screen. Reading the
        /// back buffer turns that into a text map in log.txt.
        /// </summary>
        private System.Collections.IEnumerator Probe()
        {
            for (int i = 0; i < 360; i++) yield return null;   // ~6 s at 60 fps, ignores timeScale
            yield return new WaitForEndOfFrame();
            DumpCameras();
            CaptureFrame();
        }

        private static void DumpCameras()
        {
            try
            {
                Camera[] cameras = Camera.allCameras;
                BootLog.Log("cameras=" + cameras.Length +
                            " screen=" + Screen.width + "x" + Screen.height +
                            " activeScene='" + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + "'" +
                            " loadedScenes=" + UnityEngine.SceneManagement.SceneManager.sceneCount);
                for (int i = 0; i < cameras.Length; i++)
                {
                    Camera camera = cameras[i];
                    BootLog.Log("  cam " + i + " '" + camera.name + "'" +
                                " depth=" + camera.depth +
                                " clear=" + camera.clearFlags +
                                " mask=" + camera.cullingMask +
                                " ortho=" + camera.orthographic +
                                (camera.orthographic ? " size=" + camera.orthographicSize.ToString("0.0")
                                                     : " fov=" + camera.fieldOfView.ToString("0.0")) +
                                " rect=" + camera.rect.x.ToString("0.00") + "," + camera.rect.y.ToString("0.00") +
                                "," + camera.rect.width.ToString("0.00") + "," + camera.rect.height.ToString("0.00") +
                                " target=" + (camera.targetTexture == null ? "screen" : camera.targetTexture.name));
                }

                Renderer[] renderers = UnityEngine.Object.FindObjectsOfType<Renderer>();
                int visible = 0;
                for (int i = 0; i < renderers.Length; i++) if (renderers[i].isVisible) visible++;
                BootLog.Log("renderers=" + renderers.Length + " visible=" + visible);
                int shown = 0;
                for (int i = 0; i < renderers.Length && shown < 6; i++)
                {
                    if (!renderers[i].isVisible) continue;
                    BootLog.Log("  visible '" + renderers[i].name + "' z=" + renderers[i].transform.position.z.ToString("0.0"));
                    shown++;
                }
            }
            catch (Exception e)
            {
                BootLog.Log("camera probe failed: " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static void CaptureFrame()
        {
            try
            {
                int width = Screen.width;
                int height = Screen.height;
                Texture2D texture = new Texture2D(width, height, TextureFormat.RGB24, false);
                texture.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                texture.Apply();
                Color32[] pixels = texture.GetPixels32();
                UnityEngine.Object.Destroy(texture);
                if (pixels == null || pixels.Length == 0)
                {
                    BootLog.Log("frame grab: no pixels");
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
                BootLog.Log("frame grab: " + width + "x" + height +
                            " lit=" + lit + "/" + pixels.Length +
                            " mean=" + ((double)sum / pixels.Length).ToString("0.00"));

                const int cols = 32;
                const int rows = 16;
                const string ramp = " .:-=+*#%@";
                BootLog.Log("frame map (top row first):");
                for (int row = rows - 1; row >= 0; row--)
                {
                    StringBuilder sb = new StringBuilder(cols + 4);
                    sb.Append("  |");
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
                BootLog.Log("frame grab failed: " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static int Luminance(Color32 color)
        {
            return (color.r * 30 + color.g * 59 + color.b * 11) / 100;
        }
    }
}
