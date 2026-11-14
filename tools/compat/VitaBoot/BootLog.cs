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
            for (int i = 0; i < 300; i++) yield return null;   // ~5 s at 60 fps, ignores timeScale
            yield return new WaitForEndOfFrame();

            Renderer[] renderers = UnityEngine.Object.FindObjectsOfType<Renderer>();
            Camera screenCamera = DumpCameras(renderers);
            Frame("baseline", 16, 8);

            Camera live = FindCameraByName("Camera");
            Camera parked = FindCameraByName("SecondCam");

            // What the game itself produces, before any workaround.
            if (live != null && live.targetTexture != null) Frame("MinResolution", 24, 12, live.targetTexture);
            if (parked != null && parked.targetTexture != null) Frame("MaxResolution", 24, 12, parked.targetTexture);

            DumpRenderersNear(renderers, new Vector3(740f, 500f, 0f), 90f);
            DumpMenuRenderers(renderers, live);
            ProbeMenuState();

            // A custom projection matrix would explain a camera that sees geometry but paints
            // nothing while our own cameras paint normally: reset it and look again.
            if (live != null && live.targetTexture != null)
            {
                live.ResetProjectionMatrix();
                for (int i = 0; i < 10; i++) yield return null;
                yield return new WaitForEndOfFrame();
                Frame("proj reset", 24, 12, live.targetTexture);
                BootLog.Log("live camera projection matrix reset; left applied");
            }

            // The live camera's near plane is -100 (a negative near plane for an orthographic
            // camera). Geometry is inside its frustum, yet its render texture comes out empty, so
            // the projection itself is the prime suspect: give it a normal near plane and look
            // again at the same render texture.
            if (live != null && live.targetTexture != null)
            {
                float oldNear = live.nearClipPlane;
                live.nearClipPlane = 0.3f;
                for (int i = 0; i < 10; i++) yield return null;
                yield return new WaitForEndOfFrame();
                Frame("near fixed", 24, 12, live.targetTexture);
                BootLog.Log("live camera near plane " + oldNear.ToString("0.0") + " -> 0.3; left applied");
            }

            // Workaround: drop the composite quads, retire the parked display camera, and point
            // the camera that actually renders the menu at the screen.
            int quads = 0;
            for (int i = 0; i < renderers.Length; i++)
            {
                Material material = renderers[i].sharedMaterial;
                if (material == null || !(material.mainTexture is RenderTexture)) continue;
                renderers[i].enabled = false;
                quads++;
            }
            BootLog.Log("composite quads disabled=" + quads);
            if (screenCamera != null && screenCamera != live)
            {
                screenCamera.enabled = false;
                BootLog.Log("display camera '" + screenCamera.name + "' disabled");
            }
            if (live != null)
            {
                live.targetTexture = null;
                for (int i = 0; i < 20; i++) yield return null;
                yield return new WaitForEndOfFrame();
                Frame("live camera", 32, 16);
            }

            // Reference view: the menu in its own pixel space (editor audit puts it around
            // (395,305) with a 684x435 union), so a 544-unit-tall camera reproduces it 1:1.
            MakeCamera("MS.Vita.Camera.Native", new Vector3(395f, 305f, -50f), 272f);
            for (int i = 0; i < 20; i++) yield return null;
            yield return new WaitForEndOfFrame();
            Frame("native menu", 32, 16);

            // A/B test with the title's own material: a plain quad with full 0..1 UVs. If the
            // atlas shows up in that rect, material+texture are fine and the sprite meshes are the
            // problem (degenerate UVs); if the quad is empty too, the material itself draws nothing.
            TryQuadWithTitleMaterial(renderers);
            for (int i = 0; i < 20; i++) yield return null;
            yield return new WaitForEndOfFrame();
            Frame("quad test", 32, 16);

            for (int i = 0; i < 120; i++) yield return null;
            yield return new WaitForEndOfFrame();
            Frame("after 2s", 32, 16);
        }

        private static Camera MakeCamera(string name, Vector3 position, float orthographicSize)
        {
            GameObject host = new GameObject(name);
            UnityEngine.Object.DontDestroyOnLoad(host);
            Camera camera = host.AddComponent<Camera>();
            camera.orthographic = true;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = Color.black;
            camera.cullingMask = -1;
            camera.depth = 100f;
            camera.nearClipPlane = 0.1f;
            camera.farClipPlane = 5000f;
            camera.orthographicSize = orthographicSize;
            camera.transform.position = position;
            camera.transform.rotation = Quaternion.identity;
            BootLog.Log("camera '" + name + "' at " + position.x.ToString("0.0") + "," +
                        position.y.ToString("0.0") + "," + position.z.ToString("0.0") +
                        " size=" + orthographicSize.ToString("0.0"));
            return camera;
        }

        /// <summary>
        /// Read the game's own state machine field, so "the menu never opened" can be told apart
        /// from "the menu is open but nothing paints". Reflection is the only handle MS.Vita.Boot
        /// has on the game assembly.
        /// </summary>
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
                string listState = list == null ? "<none>" : ("active=" + list.gameObject.activeInHierarchy);
                BootLog.Log("MainMenu state=" + state + " MenuList " + listState);
            }
            catch (Exception e)
            {
                BootLog.Log("menu state probe failed: " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static void TryQuadWithTitleMaterial(Renderer[] renderers)
        {
            // Q1: quad + a material we build ourselves from Sprites/Default and a generated white
            // texture. Proves the quad path itself works.
            // Q2: same, but sampling the game's own atlas texture.
            // Q3: the title's own material. If Q1/Q2 draw and Q3 does not, the material is at
            //     fault; if Q3 draws too, the sprite meshes are.
            Material titleMaterial = null;
            for (int i = 0; i < renderers.Length; i++)
            {
                if (renderers[i].name.IndexOf("TitleInstance", StringComparison.Ordinal) != 0) continue;
                titleMaterial = renderers[i].sharedMaterial;
                break;
            }

            Shader sprites = Shader.Find("Sprites/Default");
            if (sprites == null)
            {
                BootLog.Log("quad test: 'Sprites/Default' not found");
                return;
            }

            Texture2D white = new Texture2D(8, 8, TextureFormat.RGBA32, false);
            Color32[] pixels = new Color32[64];
            for (int i = 0; i < pixels.Length; i++) pixels[i] = new Color32(255, 255, 255, 255);
            white.SetPixels32(pixels);
            white.Apply();

            Material whiteMaterial = new Material(sprites);
            whiteMaterial.mainTexture = white;
            MakeQuad("Q1 white", whiteMaterial, 120f, 420f, 160f, 100f);

            if (titleMaterial != null && titleMaterial.mainTexture != null)
            {
                Material atlasMaterial = new Material(sprites);
                atlasMaterial.mainTexture = titleMaterial.mainTexture;
                MakeQuad("Q2 atlas", atlasMaterial, 340f, 420f, 160f, 100f);
                BootLog.Log("quad test: atlas texture '" + titleMaterial.mainTexture.name + "' " +
                            titleMaterial.mainTexture.width + "x" + titleMaterial.mainTexture.height);
            }

            if (titleMaterial != null)
            {
                MakeQuad("Q3 title mat", titleMaterial, 560f, 420f, 160f, 100f);
            }
        }

        private static void MakeQuad(string label, Material material, float x, float y, float width, float height)
        {
            try
            {
                GameObject host = new GameObject("MS.Vita.Quad " + label);
                MeshFilter filter = host.AddComponent<MeshFilter>();
                Mesh mesh = new Mesh();
                mesh.vertices = new[]
                {
                    new Vector3(-0.5f, -0.5f, 0f), new Vector3(0.5f, -0.5f, 0f),
                    new Vector3(0.5f, 0.5f, 0f), new Vector3(-0.5f, 0.5f, 0f)
                };
                mesh.uv = new[]
                {
                    new Vector2(0f, 0f), new Vector2(1f, 0f),
                    new Vector2(1f, 1f), new Vector2(0f, 1f)
                };
                mesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
                filter.sharedMesh = mesh;

                MeshRenderer renderer = host.AddComponent<MeshRenderer>();
                renderer.sharedMaterial = material;
                host.transform.position = new Vector3(x, y, -30f);
                host.transform.localScale = new Vector3(width, height, 1f);
                BootLog.Log("quad '" + label + "' at " + x.ToString("0") + "," + y.ToString("0") +
                            " material '" + material.name + "' shader '" +
                            (material.shader == null ? "<none>" : material.shader.name) + "'");
            }
            catch (Exception e)
            {
                BootLog.Log("quad '" + label + "' failed: " + e.GetType().Name + ": " + e.Message);
            }
        }

        /// <summary>Name whatever occupies a world-space spot, to identify a mystery blob.</summary>
        private static void DumpRenderersNear(Renderer[] renderers, Vector3 point, float radius)
        {
            int shown = 0;
            for (int i = 0; i < renderers.Length && shown < 8; i++)
            {
                Renderer renderer = renderers[i];
                Bounds bounds = renderer.bounds;
                if (Mathf.Abs(bounds.center.x - point.x) > radius) continue;
                if (Mathf.Abs(bounds.center.y - point.y) > radius) continue;
                Material material = renderer.sharedMaterial;
                BootLog.Log("  near '" + renderer.name + "' bounds=" + bounds.size.x.ToString("0.0") + "x" +
                            bounds.size.y.ToString("0.0") + " at=" + bounds.center.x.ToString("0") + "," +
                            bounds.center.y.ToString("0") + "," + bounds.center.z.ToString("0.0") +
                            " mat='" + (material == null ? "<none>" : material.name) + "' shader='" +
                            (material == null || material.shader == null ? "<none>" : material.shader.name) + "'");
                shown++;
            }
        }

        private static void DumpMenuRenderers(Renderer[] renderers, Camera camera)
        {
            string[] wanted = { "TitleInstance", "Text", "VersionInfo", "SelectionArrow", "Icon", "ShadeLayer" };
            for (int w = 0; w < wanted.Length; w++)
            {
                string target = wanted[w];
                int shown = 0;
                for (int i = 0; i < renderers.Length && shown < 2; i++)
                {
                    Renderer renderer = renderers[i];
                    if (renderer.name.IndexOf(target, StringComparison.Ordinal) != 0) continue;
                    Bounds bounds = renderer.bounds;
                    string screenPoint = "?";
                    if (camera != null)
                    {
                        Vector3 p = camera.WorldToScreenPoint(bounds.center);
                        screenPoint = p.x.ToString("0") + "," + p.y.ToString("0");
                    }
                    BootLog.Log("  menu '" + renderer.name + "' bounds=" + bounds.size.x.ToString("0.0") + "x" +
                                bounds.size.y.ToString("0.0") +
                                " at=" + bounds.center.x.ToString("0.0") + "," +
                                bounds.center.y.ToString("0.0") + "," + bounds.center.z.ToString("0.0") +
                                " screen=" + screenPoint + AlphaOf(renderer) + GeometryOf(renderer));
                    shown++;
                }
            }
        }

        /// <summary>
        /// Material and UV facts for a renderer: if a sprite samples a single texel (degenerate
        /// UVs) or a texture that is not the atlas the UVs were built for, it draws nothing while
        /// looking perfectly healthy in the hierarchy.
        /// </summary>
        private static string GeometryOf(Renderer renderer)
        {
            try
            {
                Material material = renderer.sharedMaterial;
                string materialName = material == null ? "<none>" : material.name;
                string shaderName = material == null || material.shader == null ? "<none>" : material.shader.name;
                Texture texture = material == null ? null : material.mainTexture;
                string textureName = texture == null ? "<null>" : texture.name + " " + texture.width + "x" + texture.height;

                MeshFilter filter = renderer.GetComponent<MeshFilter>();
                Mesh mesh = filter == null ? null : filter.sharedMesh;
                string meshInfo = " mesh=<none>";
                if (mesh != null)
                {
                    Vector2[] uvs = mesh.uv;
                    float minU = 1f, maxU = 0f, minV = 1f, maxV = 0f;
                    for (int i = 0; i < uvs.Length; i++)
                    {
                        if (uvs[i].x < minU) minU = uvs[i].x;
                        if (uvs[i].x > maxU) maxU = uvs[i].x;
                        if (uvs[i].y < minV) minV = uvs[i].y;
                        if (uvs[i].y > maxV) maxV = uvs[i].y;
                    }
                    meshInfo = " verts=" + mesh.vertexCount + " uv=" + minU.ToString("0.000") + ".." +
                               maxU.ToString("0.000") + "," + minV.ToString("0.000") + ".." + maxV.ToString("0.000");
                }
                return " mat='" + materialName + "' shader='" + shaderName + "' tex=" + textureName + meshInfo;
            }
            catch (Exception e)
            {
                return " geometry=? " + e.GetType().Name;
            }
        }

        private static string AlphaOf(Renderer renderer)
        {
            try
            {
                MeshFilter filter = renderer.GetComponent<MeshFilter>();
                if (filter == null || filter.sharedMesh == null) return " alpha=?";
                Color32[] colours = filter.sharedMesh.colors32;
                if (colours == null || colours.Length == 0) return " alpha=<none>";
                return " alpha=" + colours[0].a;
            }
            catch (Exception)
            {
                return " alpha=?";
            }
        }

        private static Camera FindCameraByName(string name)
        {
            Camera[] cameras = Camera.allCameras;
            for (int i = 0; i < cameras.Length; i++)
            {
                if (cameras[i].name == name) return cameras[i];
            }
            return null;
        }

        private static Camera DumpCameras(Renderer[] renderers)
        {
            Camera screenCamera = null;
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
                    Vector3 position = camera.transform.position;
                    RenderTexture target = camera.targetTexture;
                    BootLog.Log("  cam " + i + " '" + camera.name + "'" +
                                " depth=" + camera.depth +
                                " clear=" + camera.clearFlags +
                                " mask=" + camera.cullingMask +
                                " ortho=" + camera.orthographic +
                                (camera.orthographic ? " size=" + camera.orthographicSize.ToString("0.0")
                                                     : " fov=" + camera.fieldOfView.ToString("0.0")) +
                                " near=" + camera.nearClipPlane.ToString("0.0") +
                                " far=" + camera.farClipPlane.ToString("0.0") +
                                " pos=" + position.x.ToString("0.0") + "," + position.y.ToString("0.0") +
                                "," + position.z.ToString("0.0") +
                                " rect=" + camera.rect.x.ToString("0.00") + "," + camera.rect.y.ToString("0.00") +
                                "," + camera.rect.width.ToString("0.00") + "," + camera.rect.height.ToString("0.00") +
                                " target=" + (target == null ? "screen"
                                    : target.name + " " + target.width + "x" + target.height +
                                      " created=" + target.IsCreated()));
                    if (target == null && camera.enabled &&
                        (screenCamera == null || camera.depth > screenCamera.depth))
                    {
                        screenCamera = camera;
                    }

                    Matrix4x4 projection = camera.projectionMatrix;
                    BootLog.Log("      proj row0=" + projection.m00.ToString("0.000") + "," +
                                projection.m01.ToString("0.000") + "," + projection.m02.ToString("0.000") + "," +
                                projection.m03.ToString("0.000") + " row3=" + projection.m30.ToString("0.000") + "," +
                                projection.m31.ToString("0.000") + "," + projection.m32.ToString("0.000") + "," +
                                projection.m33.ToString("0.000"));

                    // isVisible is per frame and across *all* cameras, so it cannot say whether a
                    // given camera sees the menu. Test each camera's frustum directly.
                    if (camera.enabled)
                    {
                        Plane[] planes = GeometryUtility.CalculateFrustumPlanes(camera);
                        int inView = 0;
                        for (int j = 0; j < renderers.Length; j++)
                        {
                            if (!renderers[j].enabled) continue;
                            if (GeometryUtility.TestPlanesAABB(planes, renderers[j].bounds)) inView++;
                        }
                        BootLog.Log("      sees " + inView + "/" + renderers.Length + " renderers");
                    }
                }

                int visible = 0;
                for (int i = 0; i < renderers.Length; i++) if (renderers[i].isVisible) visible++;
                BootLog.Log("renderers=" + renderers.Length + " visible=" + visible +
                            " screenCamera='" + (screenCamera == null ? "<none>" : screenCamera.name) + "'");

                int shown = 0;
                for (int i = 0; i < renderers.Length && shown < 8; i++)
                {
                    Renderer renderer = renderers[i];
                    if (!renderer.isVisible || !renderer.enabled) continue;
                    Material material = renderer.sharedMaterial;
                    string shader = material == null ? "<none>" : (material.shader == null ? "<none>" : material.shader.name);
                    Texture texture = material == null ? null : material.mainTexture;
                    string textureDescription = texture == null
                        ? "<null>"
                        : texture.name + " " + texture.width + "x" + texture.height;
                    Color color = material == null ? Color.clear : material.color;
                    BootLog.Log("  vis '" + renderer.name + "' z=" + renderer.transform.position.z.ToString("0.0") +
                                " shader='" + shader + "' tex=" + textureDescription +
                                " color=" + color.r.ToString("0.00") + "," + color.g.ToString("0.00") + "," +
                                color.b.ToString("0.00") + "," + color.a.ToString("0.00"));
                    shown++;
                }
            }
            catch (Exception e)
            {
                BootLog.Log("camera probe failed: " + e.GetType().Name + ": " + e.Message);
            }
            return screenCamera;
        }

        private static void Frame(string label, int cols, int rows)
        {
            Frame(label, cols, rows, null);
        }

        private static void Frame(string label, int cols, int rows, RenderTexture source)
        {
            try
            {
                int width = source != null ? source.width : Screen.width;
                int height = source != null ? source.height : Screen.height;
                Texture2D texture = new Texture2D(width, height, TextureFormat.RGB24, false);
                if (source != null)
                {
                    RenderTexture previous = RenderTexture.active;
                    RenderTexture.active = source;
                    texture.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                    RenderTexture.active = previous;
                }
                else
                {
                    texture.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                }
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
                int red = 0;
                for (int i = 0; i < pixels.Length; i++)
                {
                    int luminance = Luminance(pixels[i]);
                    sum += luminance;
                    if (luminance > 8) lit++;
                    if (pixels[i].r > 64 && pixels[i].g < 64 && pixels[i].b < 64) red++;
                }
                BootLog.Log("frame[" + label + "]: " + width + "x" + height +
                            " lit=" + lit + "/" + pixels.Length +
                            " red=" + red +
                            " mean=" + ((double)sum / pixels.Length).ToString("0.00"));

                const string ramp = " .:-=+*#%@";
                for (int row = rows - 1; row >= 0; row--)
                {
                    StringBuilder sb = new StringBuilder(cols + 8);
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

        /// <summary>
        /// Write the captured frame next to the log so the picture can actually be looked at
        /// instead of inferred from an ASCII map.
        /// </summary>
        private static void SavePng(Texture2D texture, string label)
        {
            try
            {
                string directory = BootLog.LogDirectory;
                if (string.IsNullOrEmpty(directory)) return;
                byte[] png = texture.EncodeToPNG();
                if (png == null || png.Length == 0)
                {
                    BootLog.Log("png[" + label + "]: EncodeToPNG returned nothing");
                    return;
                }
                string file = System.IO.Path.Combine(directory, "frame-" +
                    label.Replace(' ', '-') + ".png");
                System.IO.File.WriteAllBytes(file, png);
                BootLog.Log("png[" + label + "]: " + png.Length + " bytes -> " + file);
            }
            catch (Exception e)
            {
                BootLog.Log("png[" + label + "] failed: " + e.GetType().Name + ": " + e.Message);
            }
        }

        /// <summary>
        /// Replace the three hand-authored shaders with Unity's built-in sprite shader on every
        /// material that uses them. If the menu appears afterwards, the authored shaders are what
        /// keep the UI invisible; if it stays empty, the sprites themselves are not drawing
        /// (e.g. zero vertex alpha or degenerate meshes).
        /// </summary>
        private static int SwapAuthoredShaders(Renderer[] renderers)
        {
            Shader spritesDefault = Shader.Find("Sprites/Default");
            if (spritesDefault == null)
            {
                BootLog.Log("shader swap: 'Sprites/Default' not found");
                return 0;
            }

            int swapped = 0;
            for (int i = 0; i < renderers.Length; i++)
            {
                Material material = renderers[i].sharedMaterial;
                if (material == null || material.shader == null) continue;
                string name = material.shader.name;
                if (name != "16bitMonsters/BlendVertexColor" &&
                    name != "16bitMonsters/AdditiveVertexColor" &&
                    name != "tk2d/BlendVertexColor") continue;
                material.shader = spritesDefault;
                swapped++;
            }
            BootLog.Log("shader swap: " + swapped + " material(s) -> Sprites/Default");
            return swapped;
        }

        /// <summary>
        /// First vertex colour of a renderer's mesh. Our authored shaders multiply the texture by
        /// the vertex colour, so a sprite whose vertex alpha is zero can never be seen no matter
        /// how healthy the shader looks.
        /// </summary>
        private static void DumpMeshColours(Renderer[] renderers, int max)
        {
            int shown = 0;
            for (int i = 0; i < renderers.Length && shown < max; i++)
            {
                Renderer renderer = renderers[i];
                if (!renderer.isVisible || !renderer.enabled) continue;
                MeshFilter filter = renderer.GetComponent<MeshFilter>();
                if (filter == null || filter.sharedMesh == null) continue;
                Mesh mesh = filter.sharedMesh;
                Color32[] colours = mesh.colors32;
                string first;
                if (colours == null || colours.Length == 0)
                {
                    first = "<none>";
                }
                else
                {
                    Color32 c = colours[0];
                    first = c.r + "," + c.g + "," + c.b + "," + c.a + " (of " + colours.Length + ")";
                }
                BootLog.Log("  mesh '" + renderer.name + "' verts=" + mesh.vertexCount +
                            " colours=" + first);
                shown++;
            }
        }

        private static int Luminance(Color32 color)
        {
            return (color.r * 30 + color.g * 59 + color.b * 11) / 100;
        }
    }
}
