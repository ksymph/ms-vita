// MS.Vita.Splash — full-frame boot splash drawn in managed code.
//
// The PSP2 engine splash is disabled by the `splash_rules` project stage. Unity's native splash
// lays a logo out from the Sprite's baked mesh into a centred "safe area" and trims/offsets by the
// sprite UV transform, so no texture edit can make it fill the Vita panel (runs 80/81).
//
// Timing note (run 81): the Vita renders almost no frames while the title loads. A wall-clock
// sequence started in Awake therefore expired during the load. This overlay draws the composite
// from the first frame and holds it through the load; only once rendering has settled does it run
// the exit: logos fade to black, hold, then the black fades to the title.
//
// The composite (Moi Rai left, Team 17 right) has a transparent field, so the black quad and the
// logos can be faded independently. The art carries its own baked white outline, which reads
// correctly on black exactly as on desktop.

using System;
using UnityEngine;

namespace MS.Vita
{
    public sealed class SplashOverlay : MonoBehaviour
    {
        private const string Marker = "[boot] splash: ";
        private const float LogoFade = 0.45f;
        private const float BlackHold = 0.25f;
        private const float BlackFade = 0.55f;
        private const float MinShowSeconds = 1.5f;
        private const float SettleTimeout = 45f;
        private const int LiveFrameCount = 6;
        private const float LiveFrameGap = 0.25f;

        private Texture2D _logos;
        private float _firstPaint = -1f;
        private float _settledAt = -1f;
        private int _lastFrame = -1;
        private float _lastFrameAt;
        private int _liveFrames;
        private bool _announced;
        private bool _finished;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void OnLoad()
        {
            try
            {
                GameObject host = new GameObject("MS.Vita.Splash");
                UnityEngine.Object.DontDestroyOnLoad(host);
                host.AddComponent<SplashOverlay>();
            }
            catch (Exception e)
            {
                // Diagnostics must never take the game down.
                try { Debug.LogError(Marker + "install failed: " + e); } catch (Exception) { }
            }
        }

        private void Awake()
        {
            _logos = Resources.Load<Texture2D>("Splash/Splash");
            if (_logos == null)
                Debug.LogError(Marker + "missing texture Splash/Splash");
#if MS_DEV_PROFILE
            Debug.Log(Marker + "installed at " + Screen.width + "x" + Screen.height);
#endif
        }

        private void OnGUI()
        {
            if (_finished) return;

            float now = Time.realtimeSinceStartup;
            if (_firstPaint < 0f) _firstPaint = now;

            // "Live" frames are consecutive frames arriving close together. During the title load
            // the main thread blocks for many seconds between frames, so the counter stays at 0
            // and the composite is held; once the title is resident the frames run at 60 fps.
            if (Time.frameCount != _lastFrame)
            {
                if (_lastFrame >= 0 && Time.frameCount > _lastFrame && now - _lastFrameAt <= LiveFrameGap)
                    _liveFrames++;
                else
                    _liveFrames = 0;
                _lastFrame = Time.frameCount;
                _lastFrameAt = now;
            }

            if (_settledAt < 0f)
            {
                bool live = _liveFrames >= LiveFrameCount && now - _firstPaint >= MinShowSeconds;
                if (live || now - _firstPaint >= SettleTimeout)
                {
                    _settledAt = now;
#if MS_DEV_PROFILE
                    Debug.Log(Marker + "loading settled at frame " + Time.frameCount
                              + " after " + (now - _firstPaint).ToString("0.0") + "s; fading out");
#endif
                }
            }

            float logoAlpha = 1f;
            float blackAlpha = 1f;
            if (_settledAt >= 0f)
            {
                float t = now - _settledAt;
                if (t < LogoFade)
                {
                    logoAlpha = 1f - t / LogoFade;
                }
                else if (t < LogoFade + BlackHold)
                {
                    logoAlpha = 0f;
                }
                else if (t < LogoFade + BlackHold + BlackFade)
                {
                    logoAlpha = 0f;
                    blackAlpha = 1f - (t - LogoFade - BlackHold) / BlackFade;
                }
                else
                {
                    Finish();
                    return;
                }
            }

            if (!_announced && logoAlpha > 0f)
            {
                _announced = true;
#if MS_DEV_PROFILE
                Debug.Log(Marker + "showing Moi Rai + Team 17");
#endif
            }

            if (Event.current.type != EventType.Repaint) return;
            Rect screen = new Rect(0f, 0f, Screen.width, Screen.height);

            if (blackAlpha > 0f)
            {
                GUI.color = new Color(0f, 0f, 0f, blackAlpha);
                GUI.DrawTexture(screen, Texture2D.whiteTexture, ScaleMode.StretchToFill, true);
            }
            if (logoAlpha > 0f && _logos != null)
            {
                GUI.color = new Color(1f, 1f, 1f, logoAlpha);
                GUI.DrawTexture(screen, _logos, ScaleMode.ScaleToFit, true);
            }
            GUI.color = Color.white;
        }

        private void Finish()
        {
            _finished = true;
            Debug.Log(Marker + "done");
            UnityEngine.Object.Destroy(gameObject);
        }
    }
}
