// MS-110 — social links open a QR popup instead of jumping straight to the browser.
//
// Why a clone
// -----------
// The popup reuses the main menu's own Credits screen: a black 0.9-alpha tk2dSlicedSprite
// panel and the Credits button-prompt row (ButtonView glyph + tk2dTextMesh label, which follow
// the player's current bindings and controller glyph preference). Cloning it at runtime keeps
// the two popups identical without authoring a second copy in the scene and without a new
// MonoScript reference. The clone starts inactive (the Credits object is inactive in the
// scene), so no Awake/Start runs on it before it has been trimmed.
//
// Why nothing is scaled at runtime
// --------------------------------
// `tools/ms/qr_rules.py` renders each link's QR at build time: every module is a 3x3 block and
// a 4-module quiet zone is added. The UI is authored at 480x270 and displayed 2x at 960x544,
// so one texture texel is one UI unit is two screen pixels; the 29-module codes are 111x111
// units (222 screen pixels) and the 25-module code 99x99 (198). The sprite is drawn 1:1 with a
// Point filter and nothing is scaled at runtime, so the code stays crisp. All five links share
// the same scale, so the smaller code simply comes out smaller.
//
// Input
// -----
// The menu's own Confirm/Cancel bindings go through InputController (so rebinding works), and
// taps on the prompts are accepted as well. The popup is opened from the menu's OnItemSelected
// delegate, which this component wraps once per MainMenu scene.

using System;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MS.Vita
{
    /// <summary>Displays a QR code for a social link and offers Open in browser / Back.</summary>
    public sealed class QrPopup : MonoBehaviour
    {
        private const string Marker = "[qr] ";

        // Layout (UI units; the UI is authored at 480x270 and displayed 2x at 960x544, so one
        // unit is two screen pixels). The QR textures are 111x111 (the 29-module codes) or
        // 99x99 (25 modules) including a 4-module quiet zone — 222/198 screen pixels.
        private const float PanelHeight = 152f;
        private const float PanelMinWidth = 150f;  // square minimum around the QR
        private const float PanelMargin = 24f;     // panel width beyond the prompt row
        private const float PromptDrop = 14f;      // panel bottom edge -> prompt row
        private const float GlyphWidth = 14f;      // ButtonView glyph sprite
        private const float GlyphGap = 12f;        // glyph -> label
        private const float PairGap = 30f;         // "Back" <-> "Open in browser"
        // Depth: the Credits root sits 10 units in front of the menu, and its panel is the
        // back-most child. Content drawn *inside* the panel (the Credits title/columns) is at
        // z=-0.1 relative to the root, i.e. just in front of the panel; the prompt row is below
        // the panel at the menu's own plane (Buttons z=-1 + child z=11.3125). The QR goes inside
        // the panel, so it must use the content plane or the 0.9-alpha panel would draw over it.
        private const float QrZ = -0.2f;
        private const float PromptZ = 11.3125f;    // local z of the Credits prompt objects

        private static readonly string[] LinkIds =
        {
            "discord", "reddit", "twitter", "tiktok", "steam",
        };

        // The URLs are the payloads of the shipped QR art (verified against assets/qr/); the QR is
        // the source of truth, so "Open in browser" opens exactly what the code encodes.
        private static readonly string[] LinkUrls =
        {
            "https://discord.com/invite/9kjbKjT5WS",
            "https://www.reddit.com/r/MonsterSanctuary/",
            "https://x.com/moi_rai_",
            "https://www.tiktok.com/@moi_rai_games_",
            "https://store.steampowered.com/developer/moirai",
        };

        private static QrPopup s_instance;

        private MainMenu _menu;
        private MenuList _list;
        private MenuList.ItemSelectedFunction _hook;
        private MenuList.ItemSelectedFunction _inner;

        private GameObject _popup;
        private GameObject _qrObject;
        private tk2dSpriteFromTexture _qr;
        private tk2dSpriteCollectionSize _qrSize;
        private Transform _backRoot, _backLabelRoot, _openRoot, _openLabelRoot;
        private string _openUrl;
        private bool _isOpen;
        private int _openedFrame = -1;
        private int _unlockAtFrame = -1;
        private bool _mousePressed;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Install()
        {
            if (s_instance != null)
                return;
            try
            {
                GameObject host = new GameObject("MS.Vita.Qr");
                UnityEngine.Object.DontDestroyOnLoad(host);
                s_instance = host.AddComponent<QrPopup>();
            }
            catch (Exception e)
            {
                // A display feature must never take the boot down.
                try { Debug.LogError(Marker + "install failed: " + e); } catch (Exception) { }
            }
        }

        private void Awake()
        {
            _hook = OnItemSelected;
            SceneManager.sceneLoaded += OnSceneLoaded;
            FindMenu();
            Debug.Log(Marker + "installed (social links show a QR code)");
        }

        private void OnDestroy()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            if (s_instance == this)
                s_instance = null;
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            // A scene load destroys the clone and the menu it belonged to.
            DropPopup();
            FindMenu();
        }

        private void FindMenu()
        {
            try
            {
                MainMenu menu = UnityEngine.Object.FindObjectOfType<MainMenu>();
                if (menu != null && menu != _menu)
                {
                    _menu = menu;
                    _list = menu.MenuListBottom;
                }
            }
            catch (Exception e)
            {
                Debug.LogError(Marker + "menu lookup failed: " + e);
            }
        }

        private void Update()
        {
            if (_menu == null)
                return;

            // Unlock one frame after closing so the Cancel press that closed the popup cannot be
            // seen again by MenuList.Update in the same frame (that would play a second cancel
            // sound).
            if (_unlockAtFrame >= 0 && Time.frameCount >= _unlockAtFrame)
            {
                _unlockAtFrame = -1;
                _menu.ReturnFromSubMenu();
            }

            // Hook (or re-hook) the menu's selection delegate. `MainMenu.Start` assigns it after
            // the scene has loaded, which can happen after FindMenu, so the check is repeated
            // until the field stays stable. Comparing cached delegates allocates nothing.
            if (_list != null && _list.OnItemSelected != _hook)
            {
                _inner = _list.OnItemSelected;
                _list.OnItemSelected = _hook;
            }

            if (!_isOpen)
            {
                _mousePressed = false;
                return;
            }
            if (Time.frameCount <= _openedFrame)
                return;

            InputController input = InputController.Instance;
            if (input == null)
                return;

            if (input.GetKeyDown(EInputType.Cancel))
            {
                Close();
                return;
            }
            if (input.GetKeyDown(EInputType.Confirm))
            {
                OpenInBrowser();
                return;
            }

            // Touch/mouse: only a press that starts while the popup is open can activate a
            // prompt, so the tap that selected the menu item cannot fall through.
            if (input.GetLeftMouseButtonDown())
                _mousePressed = true;
            if (input.GetLeftMouseButtonUp())
            {
                if (_mousePressed)
                    HandleTap();
                _mousePressed = false;
            }
        }

        // ------------------------------------------------------------------ selection hook

        private void OnItemSelected(MenuListItem item)
        {
            string id = SocialId(item);
            if (id != null)
            {
                Show(id);
                return;
            }
            if (_inner != null)
                _inner(item);
        }

        private string SocialId(MenuListItem item)
        {
            if (_menu == null || item == null)
                return null;
            if (item == _menu.ButtonDiscord) return LinkIds[0];
            if (item == _menu.ButtonReddit) return LinkIds[1];
            if (item == _menu.ButtonX) return LinkIds[2];
            if (item == _menu.ButtonTikTok) return LinkIds[3];
            if (item == _menu.ButtonSteam) return LinkIds[4];
            return null;
        }

        // ------------------------------------------------------------------ popup

        private void Show(string id)
        {
            if (!EnsurePopup())
                return;

            int index = Array.IndexOf(LinkIds, id);
            if (index < 0)
                return;

            Texture2D texture = Resources.Load<Texture2D>("Qr/qr_" + id);
            if (texture == null)
            {
                Debug.LogError(Marker + "missing texture Qr/qr_" + id);
                return;
            }
            texture.filterMode = FilterMode.Point;
            texture.wrapMode = TextureWrapMode.Clamp;

            _openUrl = LinkUrls[index];
            if (_menu.MenuTooltip != null)
                _menu.MenuTooltip.SetActive(false);
            if (_qrObject != null)
            {
                _qrObject.SetActive(false);
                UnityEngine.Object.Destroy(_qrObject);
                _qrObject = null;
            }
            _popup.SetActive(true);
            BuildQr(texture);
            if (_list != null)
                _list.SetLocked(true);
            _isOpen = true;
            _openedFrame = Time.frameCount;
            _unlockAtFrame = -1;
            _mousePressed = false;
        }

        /// <summary>
        /// Build the QR quad. Called after the popup is active: tk2dSpriteFromTexture builds a
        /// transient sprite collection, and its tk2dSprite must be able to Awake first.
        /// </summary>
        private void BuildQr(Texture2D texture)
        {
            _qrObject = new GameObject("QRCode");
            _qrObject.transform.SetParent(_popup.transform, false);
            _qrObject.transform.localPosition = new Vector3(0f, 0f, QrZ);
            // Add the sprite ourselves so tk2dSpriteFromTexture does not log "Missing sprite
            // object. Creating." on every open. Its transient collection is built with
            // `tk2d/BlendVertexColor`, which has NO 2x vertex-colour transfer (unlike the UI
            // atlas's `16bitMonsters/BlendVertexColor`). A fresh tk2dSprite defaults to
            // Color.gray, so without white here the QR multiplies by 0.5 and looks dark grey.
            tk2dSprite sprite = _qrObject.AddComponent<tk2dSprite>();
            sprite.color = Color.white;
            _qr = _qrObject.AddComponent<tk2dSpriteFromTexture>();
            _qr.Create(_qrSize, texture, tk2dBaseSprite.Anchor.MiddleCenter);
            sprite.color = Color.white;   // re-apply after the collection/material swap
        }

        private bool EnsurePopup()
        {
            if (_popup != null)
                return true;
            if (_menu == null || _menu.Credits == null)
                return false;

            Credits source = _menu.Credits;
            GameObject clone = UnityEngine.Object.Instantiate(source.gameObject);
            clone.name = "QrPopup";
            // Stay in the menu's scene (so a scene change takes the popup with it) and keep the
            // Credits screen's world position, which the UI camera centres on the panel.
            clone.transform.SetParent(_menu.transform, true);

            Credits copy = clone.GetComponent<Credits>();
            if (copy == null)
            {
                Debug.LogError(Marker + "Credits clone has no Credits component");
                UnityEngine.Object.Destroy(clone);
                return false;
            }

            // Trim the credits-only content, but keep the panel and the prompt row.
            tk2dSlicedSprite panel = copy.Background;
            GameObject buttons = copy.ButtonsRoot;
            tk2dTextMesh title = copy.Title;
            tk2dTextMesh[] columns = copy.Content == null ? null : copy.Content.ToArray();
            Transform sfx = clone.transform.Find("SFX");
            if (panel == null || buttons == null)
            {
                Debug.LogError(Marker + "Credits layout changed: panel or prompt row missing");
                UnityEngine.Object.Destroy(clone);
                return false;
            }

            // Capture the prompt objects before the component that points at them goes away.
            Transform openRoot = buttons.transform.Find("ContinueButton");
            Transform openLabelRoot = buttons.transform.Find("ContinueText");
            Transform backRoot = buttons.transform.Find("BackButton");
            Transform backLabelRoot = buttons.transform.Find("BackText");
            Transform autoplayRoot = buttons.transform.Find("AutoplayButton");
            Transform autoplayLabel = buttons.transform.Find("AutoplayText");

            if (openRoot == null || openLabelRoot == null
                || backRoot == null || backLabelRoot == null)
            {
                Debug.LogError(Marker + "Credits layout changed: panel or prompt row missing");
                UnityEngine.Object.Destroy(clone);
                return false;
            }

            tk2dBaseSprite panelSprite = panel;
            tk2dSpriteCollectionData collection = panelSprite.Collection;
            _qrSize = collection != null
                ? tk2dSpriteCollectionSize.Explicit(1f / collection.invOrthoSize,
                                                    2f * collection.halfTargetHeight)
                : tk2dSpriteCollectionSize.PixelsPerMeter(1f);

            copy.enabled = false;
            UnityEngine.Object.Destroy(copy);

            if (title != null)
                title.gameObject.SetActive(false);
            if (columns != null)
            {
                for (int i = 0; i < columns.Length; i++)
                    if (columns[i] != null)
                        columns[i].gameObject.SetActive(false);
            }
            if (sfx != null)
                sfx.gameObject.SetActive(false);
            if (autoplayRoot != null)
                UnityEngine.Object.Destroy(autoplayRoot.gameObject);
            if (autoplayLabel != null)
                UnityEngine.Object.Destroy(autoplayLabel.gameObject);

            panel.color = new Color(0f, 0f, 0f, 0.9f);

            tk2dTextMesh openLabel = openLabelRoot.GetComponent<tk2dTextMesh>();
            tk2dTextMesh backLabel = backLabelRoot.GetComponent<tk2dTextMesh>();
            if (openLabel == null || backLabel == null)
            {
                Debug.LogError(Marker + "Credits prompt labels are not tk2dTextMesh");
                UnityEngine.Object.Destroy(clone);
                return false;
            }
            // Localise once here so the measured widths match what will be drawn. The Localizer
            // on each label re-localises its (already localised) text on enable, which is a
            // no-op for a string that is not itself a key.
            string openText = Utils.LOCA("Open in browser");
            string backText = Utils.LOCA("Back");
            openLabel.maxChars = Mathf.Max(64, openText.Length + 8);   // "Open in browser" is 15
            backLabel.maxChars = Mathf.Max(32, backText.Length + 8);
            openLabel.text = openText;
            backLabel.text = backText;

            // Lay the two prompts out left to right ("Back" then "Open in browser") and centre
            // the row in the panel. The labels are left-anchored, so their transform x is the
            // left edge of the text; the glyph sprites are middle-centred. The panel is widened
            // to the row so the prompts sit inside it like the Credits row.
            float backWidth = backLabel.GetEstimatedMeshBoundsForString(backLabel.text).size.x;
            float openWidth = openLabel.GetEstimatedMeshBoundsForString(openLabel.text).size.x;
            float rowWidth = (GlyphWidth + GlyphGap + backWidth) + PairGap
                           + (GlyphWidth + GlyphGap + openWidth);
            float panelWidth = Mathf.Max(PanelMinWidth, rowWidth + PanelMargin);
            panel.dimensions = new Vector2(panelWidth, PanelHeight);

            float x = -rowWidth * 0.5f;
            PlacePrompt(backRoot, backLabelRoot, x);
            x += GlyphWidth + GlyphGap + backWidth + PairGap;
            PlacePrompt(openRoot, openLabelRoot, x);
            _backRoot = backRoot;
            _backLabelRoot = backLabelRoot;
            _openRoot = openRoot;
            _openLabelRoot = openLabelRoot;

            buttons.transform.localPosition =
                new Vector3(0f, -(PanelHeight * 0.5f) - PromptDrop, -1f);

            _popup = clone;
            _popup.SetActive(false);
            Debug.Log(Marker + "popup built (" + panelWidth.ToString("0") + "x"
                      + PanelHeight.ToString("0") + " panel)");
            return true;
        }

        private static void PlacePrompt(Transform glyph, Transform label, float x)
        {
            glyph.localPosition = new Vector3(x + GlyphWidth * 0.5f, 0f, PromptZ);
            label.localPosition = new Vector3(x + GlyphWidth + GlyphGap, 1f, PromptZ);
        }

        // ------------------------------------------------------------------ actions

        private void OpenInBrowser()
        {
            if (string.IsNullOrEmpty(_openUrl))
                return;
            if (GameController.Instance != null && SFXController.Instance != null)
                SFXController.Instance.PlaySFX(SFXController.Instance.SFXMenuConfirm);
            Application.OpenURL(_openUrl);
        }

        private void Close()
        {
            if (!_isOpen)
                return;
            _isOpen = false;
            _mousePressed = false;
            if (_popup != null)
                _popup.SetActive(false);
            if (GameController.Instance != null && SFXController.Instance != null)
                SFXController.Instance.PlaySFX(SFXController.Instance.SFXMenuCancel);
            _unlockAtFrame = Time.frameCount + 1;
        }

        private void HandleTap()
        {
            if (GameController.Instance == null)
                return;
            if (Hit(_backRoot, _backLabelRoot))
            {
                Close();
                return;
            }
            if (Hit(_openRoot, _openLabelRoot))
                OpenInBrowser();
        }

        /// <summary>Union of the glyph and label bounds, widened for a finger tap.</summary>
        private static bool Hit(Transform glyph, Transform label)
        {
            Renderer a = glyph == null ? null : glyph.GetComponent<Renderer>();
            Renderer b = label == null ? null : label.GetComponent<Renderer>();
            if (a == null && b == null)
                return false;
            Bounds bounds = a != null ? a.bounds : b.bounds;
            if (a != null && b != null)
                bounds.Encapsulate(b.bounds);
            bounds.extents = bounds.extents + new Vector3(4f, 4f, 0f);
            return Utils.IsMouseInside(bounds.center, bounds.size);
        }

        private void DropPopup()
        {
            _isOpen = false;
            _mousePressed = false;
            _unlockAtFrame = -1;
            _openUrl = null;
            _popup = null;      // destroyed with the scene that owned the menu
            _qrObject = null;
            _qr = null;
            _backRoot = _backLabelRoot = _openRoot = _openLabelRoot = null;
            _menu = null;
            _list = null;
            _inner = null;
        }
    }
}
