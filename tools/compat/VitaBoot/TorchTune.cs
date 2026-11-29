// Dev-profile torch/particle probe.
//
// This file adds no release code and changes nothing until an operator selects a mode. It scans
// each loaded scene, logs a compact census, and can switch one cost off at a time:
//
//   L + R + Triangle   next mode
//   L + R + Circle     previous mode
//   L + R + Square     toggle the on-screen overlay (on by default)
//
// The first non-comment line of ux0:data/MonsterSanctuary/torch.txt selects a starting mode.
//
// Modes:
//   base         production state
//   noparticles  every torch ParticleSystem stopped and cleared
//   norender     hide every particle renderer (isolates fill-rate)
//   nocull       disable the global offscreen pauser
//   nocap        disable the 1,024-particle looping cap
//
// Perf windows are tagged (`perf: … tag=torch:<mode>`) so the log identifies the setting.

#if MS_DEV_PROFILE

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace MS.Vita
{
    internal static class TorchTune
    {
        private const string DataPath = "ux0:data/MonsterSanctuary/torch.txt";
        private const float ScanDelay = 0.75f;
        private const float OverlayInterval = 0.25f;

        private const int ModeBase = 0;
        private const int ModeNoParticles = 1;
        private const int ModeNoRender = 2;
        private const int ModeNoCull = 3;
        private const int ModeNoCap = 4;

        private static readonly string[] ModeNames =
        {
            "base", "noparticles", "norender", "nocull", "nocap",
        };

        private sealed class TorchInfo
        {
            public Component Component;
            public Transform Light;
            public Renderer Background;
            public bool Enkindled;
            public readonly List<Renderer> Glow = new List<Renderer>();
            public readonly List<bool> GlowOriginal = new List<bool>();
            public readonly List<ParticleSystem> Systems = new List<ParticleSystem>();
            public readonly List<bool> SystemOriginal = new List<bool>();
            public readonly List<bool> SystemContinuous = new List<bool>();
        }

        private static readonly List<TorchInfo> Torches = new List<TorchInfo>();

        private static int _mode = ModeBase;
        private static int _frame;
        private static int _particleCount;
        private static int _lightCount;
        private static int _backgroundCount;
        private static int _litCount;
        private static int _laoCount;
        private static int _managerCount;
        private static float _managerDistance = -1f;
        private static float _glowVisible;
        private static float _glowTotal;
        private static float _screenArea;
        private static float _scanAt;
        private static bool _scanPending = true;
        private static bool _configRead;
        private static bool _overlayOn = true;
        private static bool _chordLatch;

        private static Type _torchType;
        private static Type _managerType;
        private static Type _laoType;
        private static System.Reflection.FieldInfo _torchLight;
        private static System.Reflection.FieldInfo _brightTorch;
        private static System.Reflection.FieldInfo _background;
        private static System.Reflection.FieldInfo _particles;
        private static System.Reflection.FieldInfo _enkindled;
        private static System.Reflection.FieldInfo _managerMaxDistance;

        private static float _fps = 60f;
        private static float _ms = 16.7f;
        private static float _overlayAt;
        private static string _overlay = "";
        private static GUIStyle _style;

        // ----------------------------------------------------------------------------------
        // Lifecycle (called from BootHeartbeat)
        // ----------------------------------------------------------------------------------

        internal static void OnSceneLoaded()
        {
            Torches.Clear();
            _particleCount = 0;
            _lightCount = 0;
            _backgroundCount = 0;
            _litCount = 0;
            _laoCount = 0;
            _managerCount = 0;
            _glowVisible = 0f;
            _glowTotal = 0f;
            _screenArea = 0f;
            _scanPending = true;
            _scanAt = Time.unscaledTime + ScanDelay;
        }

        internal static void Tick()
        {
            ReadConfig();
            ReadChord();
            UpdateOverlayStats();

            if (_scanPending && Time.unscaledTime >= _scanAt)
            {
                _scanPending = false;
                Scan();
            }
        }

        internal static void LateTick()
        {
            _frame++;
            if (!NoParticles()) return;

            for (int i = 0; i < Torches.Count; i++)
            {
                List<ParticleSystem> systems = Torches[i].Systems;
                for (int s = 0; s < systems.Count; s++)
                {
                    ParticleSystem ps = systems[s];
                    if (ps != null && ps.isPlaying)
                        ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                }
            }
        }

        internal static void DrawOverlay()
        {
            if (!_overlayOn || _overlay.Length == 0) return;
            if (_style == null)
            {
                _style = new GUIStyle(GUI.skin.label);
                _style.fontSize = 14;
                _style.normal.textColor = Color.white;
            }
            Rect rect = new Rect(8f, 8f, 944f, 44f);
            Color previous = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.75f);
            GUI.Label(new Rect(rect.x + 1f, rect.y + 1f, rect.width, rect.height), _overlay, _style);
            GUI.color = previous;
            GUI.Label(rect, _overlay, _style);
        }

        // ----------------------------------------------------------------------------------
        // Modes
        // ----------------------------------------------------------------------------------

        private static bool NoParticles()
        {
            return _mode == ModeNoParticles;
        }

        private static string ModeName(int mode)
        {
            return mode >= 0 && mode < ModeNames.Length ? ModeNames[mode] : "?";
        }

        private static void SetMode(int mode, string why)
        {
            if (mode < 0) mode = ModeNames.Length - 1;
            if (mode >= ModeNames.Length) mode = 0;
            _mode = mode;
            ApplyMode();
            ApplyGlobalMode();
            PerfProbe.Tag = "torch:" + ModeName(mode);
            BootLog.Diag("torch: mode=" + ModeName(mode) + " (" + (mode + 1) + "/" +
                         ModeNames.Length + ") " + why);
            LogCensus("mode");
        }

        private static void ApplyGlobalMode()
        {
            DarkRoomLite.SetThrottle(false, 4);
            ParticleLite.SetCulling(_mode != ModeNoCull);
            ParticleLite.SetLoopingCap(_mode == ModeNoCap ? 0 : 1024);
            ParticleLite.SetRenderers(_mode != ModeNoRender);
        }

        private static void ApplyMode()
        {
            for (int i = 0; i < Torches.Count; i++)
            {
                TorchInfo torch = Torches[i];
                if (NoParticles())
                {
                    for (int s = 0; s < torch.Systems.Count; s++)
                    {
                        ParticleSystem ps = torch.Systems[s];
                        if (ps != null)
                            ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                    }
                }
                else
                {
                    bool lit = torch.Enkindled;
                    if (_enkindled != null)
                    {
                        try { lit = (bool)_enkindled.GetValue(torch.Component); }
                        catch (Exception) { }
                    }
                    for (int s = 0; s < torch.Systems.Count; s++)
                    {
                        ParticleSystem ps = torch.Systems[s];
                        if (ps == null) continue;
                        bool wanted = torch.SystemOriginal[s] ||
                                      (lit && s < torch.SystemContinuous.Count && torch.SystemContinuous[s]);
                        if (wanted && ps.gameObject.activeInHierarchy) ps.Play();
                    }
                }
            }
        }

        private static void Scan()
        {
            Resolve();
            Torches.Clear();
            _particleCount = 0;
            _lightCount = 0;
            _backgroundCount = 0;
            _litCount = 0;
            _laoCount = 0;
            _managerCount = 0;
            _managerDistance = -1f;
            _glowVisible = 0f;
            _glowTotal = 0f;
            _screenArea = ScreenArea();

            if (_torchType != null)
            {
                UnityEngine.Object[] found = UnityEngine.Object.FindObjectsOfType(_torchType);
                for (int i = 0; i < found.Length; i++)
                    Torches.Add(ReadTorch(found[i] as Component));
            }

            if (_managerType != null)
            {
                UnityEngine.Object[] found = UnityEngine.Object.FindObjectsOfType(_managerType);
                _managerCount = found.Length;
                if (found.Length > 0 && _managerMaxDistance != null)
                {
                    try { _managerDistance = (float)_managerMaxDistance.GetValue(found[0]); }
                    catch (Exception) { _managerDistance = -1f; }
                }
            }

            if (_laoType != null)
                _laoCount = UnityEngine.Object.FindObjectsOfType(_laoType).Length;

            foreach (TorchInfo torch in Torches)
            {
                _particleCount += torch.Systems.Count;
                if (torch.Background != null) _backgroundCount++;
                for (int g = 0; g < torch.Glow.Count; g++)
                {
                    Renderer renderer = torch.Glow[g];
                    if (renderer == null) continue;
                    _lightCount++;
                    Vector3 size = renderer.bounds.size;
                    float area = Mathf.Abs(size.x * size.y);
                    _glowTotal += area;
                    if (renderer.enabled && renderer.isVisible) _glowVisible += area;
                }
                if (torch.Enkindled) _litCount++;
            }

            ApplyMode();
            PerfProbe.Tag = "torch:" + ModeName(_mode);
            LogCensus("scan");
        }

        private static TorchInfo ReadTorch(Component component)
        {
            TorchInfo info = new TorchInfo();
            info.Component = component;
            if (component == null) return info;

            if (_torchLight != null)
            {
                Component light = FieldComponent(_torchLight, component);
                if (light != null)
                {
                    info.Light = light.transform;
                    AddGlow(info, light);
                }
            }
            if (_brightTorch != null) AddGlow(info, FieldComponent(_brightTorch, component));
            if (_background != null)
            {
                info.Background = AddGlow(info, FieldComponent(_background, component));
            }

            if (_enkindled != null)
            {
                try { info.Enkindled = (bool)_enkindled.GetValue(component); }
                catch (Exception) { }
            }

            var continuous = new HashSet<int>();
            if (_particles != null)
            {
                try
                {
                    System.Collections.IEnumerable list =
                        _particles.GetValue(component) as System.Collections.IEnumerable;
                    if (list != null)
                    {
                        foreach (object item in list)
                        {
                            ParticleSystem ps = item as ParticleSystem;
                            if (ps != null) continuous.Add(ps.GetInstanceID());
                        }
                    }
                }
                catch (Exception) { }
            }

            try
            {
                Component[] systems = component.GetComponentsInChildren(typeof(ParticleSystem), true);
                for (int i = 0; i < systems.Length; i++)
                {
                    ParticleSystem ps = systems[i] as ParticleSystem;
                    if (ps == null) continue;
                    info.Systems.Add(ps);
                    info.SystemOriginal.Add(ps.isPlaying);
                    info.SystemContinuous.Add(continuous.Contains(ps.GetInstanceID()));
                }
            }
            catch (Exception) { }
            return info;
        }

        private static Renderer AddGlow(TorchInfo info, Component sprite)
        {
            if (sprite == null) return null;
            Renderer renderer = sprite.GetComponent(typeof(Renderer)) as Renderer;
            if (renderer == null) return null;
            info.Glow.Add(renderer);
            info.GlowOriginal.Add(renderer.enabled);
            return renderer;
        }

        private static Component FieldComponent(System.Reflection.FieldInfo field, Component owner)
        {
            try { return field.GetValue(owner) as Component; }
            catch (Exception) { return null; }
        }

        private static void Resolve()
        {
            if (_torchType == null) _torchType = BootHeartbeat.FindType("Torch");
            if (_managerType == null) _managerType = BootHeartbeat.FindType("DarkRoomLightManager");
            if (_laoType == null) _laoType = BootHeartbeat.FindType("LightAffectedObject");
            if (_torchType == null || _torchLight != null) return;

            System.Reflection.BindingFlags any = BootHeartbeat.AnyMember;
            _torchLight = _torchType.GetField("TorchLight", any);
            _brightTorch = _torchType.GetField("BrightTorch", any);
            _background = _torchType.GetField("Background", any);
            _particles = _torchType.GetField("Particles", any);
            _enkindled = _torchType.GetField("IsEnkindled", any);

            if (_managerType != null)
                _managerMaxDistance = _managerType.GetField("TorchMaxDistance", any);
        }

        private static float ScreenArea()
        {
            Camera camera = Camera.main;
            if (camera == null) camera = UnityEngine.Object.FindObjectOfType(typeof(Camera)) as Camera;
            if (camera == null || !camera.orthographic) return 0f;
            float height = camera.orthographicSize * 2f;
            return height * height * camera.aspect;
        }

        private static void LogCensus(string why)
        {
            try
            {
                float ratio = _screenArea <= 0f ? 0f : _glowVisible / _screenArea;
                float total = _screenArea <= 0f ? 0f : _glowTotal / _screenArea;
                BootLog.Diag(
                    "torch: " + why +
                    " mode=" + ModeName(_mode) +
                    " scene='" + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + "'" +
                    " torches=" + Torches.Count +
                    " lit=" + _litCount +
                    " glow=" + _lightCount +
                    " bg=" + _backgroundCount +
                    " particles=" + _particleCount +
                    " lao=" + _laoCount +
                    " mgr=" + _managerCount +
                    " mgrMax=" + (_managerDistance < 0f ? "?" : _managerDistance.ToString("0.#")) +
                    " plite=" + ParticleLite.Count +
                    " plive=" + ParticleLite.LiveCount +
                    " glowVisible=" + ratio.ToString("0.00") + "x" +
                    " glowTotal=" + total.ToString("0.00") + "x");
            }
            catch (Exception e)
            {
                BootLog.Diag("torch: census failed: " + e.GetType().Name);
            }
        }

        // ----------------------------------------------------------------------------------
        // Input, config and overlay
        // ----------------------------------------------------------------------------------

        private static void ReadChord()
        {
            bool chord;
            bool next;
            bool previous;
            bool overlay;
            try
            {
                chord = Input.GetKey(KeyCode.Joystick1Button4) &&
                        Input.GetKey(KeyCode.Joystick1Button5);
                next = chord && Input.GetKey(KeyCode.Joystick1Button3);     // Triangle
                previous = chord && Input.GetKey(KeyCode.Joystick1Button1); // Circle
                overlay = chord && Input.GetKey(KeyCode.Joystick1Button2);  // Square
            }
            catch (Exception)
            {
                return;
            }

            if (!chord)
            {
                _chordLatch = false;
                return;
            }
            if (_chordLatch) return;
            _chordLatch = true;

            if (overlay)
            {
                _overlayOn = !_overlayOn;
                BootLog.Diag("torch: overlay=" + (_overlayOn ? "on" : "off"));
            }
            else if (next)
            {
                SetMode(_mode + 1, "chord");
            }
            else if (previous)
            {
                SetMode(_mode - 1, "chord");
            }
        }

        private static void ReadConfig()
        {
            if (_configRead) return;
            _configRead = true;
            try
            {
                if (!File.Exists(DataPath)) return;
                foreach (string raw in File.ReadAllLines(DataPath))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int mode = ModeFromText(line);
                    if (mode < 0)
                    {
                        BootLog.Diag("torch: torch.txt mode unknown: '" + line + "'");
                        return;
                    }
                    _mode = mode;
                    ApplyGlobalMode();
                    PerfProbe.Tag = "torch:" + ModeName(_mode);
                    BootLog.Diag("torch: torch.txt mode=" + ModeName(_mode));
                    return;
                }
            }
            catch (Exception e)
            {
                BootLog.Diag("torch: torch.txt read failed: " + e.GetType().Name);
            }
        }

        private static int ModeFromText(string text)
        {
            int index;
            if (int.TryParse(text, out index))
                return index >= 0 && index < ModeNames.Length ? index : -1;
            if (string.Equals("budget", text, StringComparison.OrdinalIgnoreCase)) return ModeBase;
            for (int i = 0; i < ModeNames.Length; i++)
                if (string.Equals(ModeNames[i], text, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        private static void UpdateOverlayStats()
        {
            float dt = Time.unscaledDeltaTime;
            if (dt > 0.0001f)
            {
                _ms = Mathf.Lerp(_ms, dt * 1000f, 0.1f);
                _fps = 1000f / Mathf.Max(_ms, 0.01f);
            }
            if (Time.unscaledTime < _overlayAt) return;
            _overlayAt = Time.unscaledTime + OverlayInterval;

            StringBuilder text = new StringBuilder(180);
            text.Append("torch ").Append(ModeName(_mode))
                .Append("  fps ").Append(_fps.ToString("0.0"))
                .Append("  ms ").Append(_ms.ToString("0.0"))
                .Append("  torches ").Append(Torches.Count)
                .Append(" lit ").Append(_litCount)
                .Append("  lao ").Append(_laoCount)
                .Append("  mgr ").Append(_managerCount == 0 ? "-" :
                    (DarkRoomLite.Disabled ? "off" : ("1/" + DarkRoomLite.Throttle)))
                .Append('\n')
                .Append("glow ").Append((_screenArea <= 0f ? 0f : _glowVisible / _screenArea)
                    .ToString("0.00")).Append("x")
                .Append("  tparts ").Append(_particleCount)
                .Append("  live ").Append(ParticleLite.LiveCount)
                .Append("  cull ").Append(ParticleLite.Culling ? "on" : "off")
                .Append("  loop ").Append(ParticleLite.LoopingCap)
                .Append("  mods ")
                .Append(ParticleLite.RenderersEnabled ? "R" : "-");
            _overlay = text.ToString();
        }
    }
}

#endif
