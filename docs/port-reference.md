# Port reference — every change the port makes

The pipeline is data-driven: `code` patches the managed assemblies, `project` patches the rip,
`package` patches the player. This is the catalogue. If you add a change, add a row here and a gate
that fails when it regresses.

## Managed IL patches

Applied by `tools/ms/code.py` through `msrewriter`, in order, each to a staged assembly. A failing
step aborts `code`; a new game release must re-derive the patch set, not assume offsets.

| Patch | Method(s) | Change | Why |
|---|---|---|---|
| `steam-off` | `PCSteamPlatform::Awake` | body → `base.Awake(); InitialisePlatform();` | `SteamAPI.RestartAppIfNecessary` throws `DllNotFoundException`; the catch calls `Application.Quit()` before the title screen. Leaves the platform in the state its own guards expect (`initialized == false`). |
| `input-manager-field` | `GameController::InputManager` | field type `Rewired.InputManager` → `UnityEngine.MonoBehaviour` | The type is dropped with the vendored integration; the shim owns input. |
| `name-monsters-timer-host` | `NameMonstersAction::ConfirmNames` | field read `this.gameObject` → `ScriptOwner.gameObject` | The serialized field pointed at `MountainPath_North1` (asset→scene cycle, 40+ min build hang). The field only hosts a `Timer`; the scene rule nulls it. |
| `save-paths` | `SaveGameManager::{GetSavegamePath, GetRelativeSavegamePath, GetFalllbackPath, GetBaseSavegamePath, GetSavegameReadPath}` | body → `"ux0:data/MonsterSanctuary/saves/" + name` | `Application.persistentDataPath` is empty on PSP2 and the PC `Personal/My Games` path is read-only; both save and fallback failed. The read path also bypasses `File.GetLastWriteTime`. |
| `legacy-save-migration-off` | `SaveGameManager::DetectAndMoveLegacySaves` | body → return | Only migrates PC saves and mis-parses Vita `/` paths. |
| `options-persist` | `SaveGameManager::{Load,Save}Options`, `{Load,Save}VideoOptions` | bodies → `MS.Vita.OptionsCompat` `BinaryFormatter` calls | `XmlSerializer` needs `Reflection.Emit`, which IL2CPP lacks; the throw escaped `Awake` and killed the boot. Option classes are `[Serializable]` field bags. |
| `text-commit` | `tk2dTextMesh::set_color` | append `Commit()` | tk2d queues mesh colours; the queue can outlive a menu transition and leave stale (dark) text. |
| `rewired-drop` | — | drop 25 vendored `Rewired.*` integration types | They override/implement the Rewired contract; the game's used surface is small and the shim owns it. |
| `options-rows` | `OptionsMenu::AddOption`, `AddInputLine` | early-return for rows `Controller Icons`, `Screen Mode`, `Keyboard` | Rows are built at runtime. Returning *inside* the builder skips before `optionCounter++`/`optionNames.Add`, so later row indices and `Captions.Lists[0][optionCounter-1]` stay correct. |
| `options-vsync-index` | `OptionsMenu::SetVSync` | `ldc.i4.4` → `ldc.i4.3` | With Screen Mode removed there are four video rows, so FPS Cap is index 3. Keeps VSync greying the cap row. |
| `options-advanced-modes-confirm` | `OptionsMenu::OnOptionsSelected` | branch on the method's own `ldloc.0`: `"NGOptions"` → toggle `AlternateGameModes`, `RefreshPage()`, return | Advanced Game Modes was the only value row whose sole change path was the pad Left/Right path, which never fired (see `horizontal-nav-guard`). Confirm now toggles it like the other boolean rows. Never re-read `optionNames` here: a hand-built `List<string>::get_Item` reference (run 103) is compiler-shaped at build time but IL2CPP rejects it at runtime, killing every row. |
| `menu-exit-item` | `MainMenu::Start` (IL) + `MainMenu.unity` | `drop-menu-item` nops the six-instruction `AddMenuItem(this.ButtonExit, -1)` sequence; `scene_rules.HIDE_MENU_ITEMS` deactivates the `Exit` object | A Vita game is left with the PS button; every native exit path faulted in Unity's `pthread.suprx`. Both halves are required: `SetDisplayable` re-activates an item when it is added, and an un-added item left active would still draw. |
| `menu-panel` | `MainMenu.unity` transform + `tk2dSlicedSprite._dimensions` | panel height 140 → 122, lists/root transforms shifted, both coincident panels resized | The panel is a sliced sprite on the `MenuList` object, so shrinking it moves the items; the `Root` children compensate. `scene_rules` derives and asserts the authored values. |
| `menu-focus` | `InputController::Update`, `MouseEventHandler::Update` | each `Application::get_isFocused` call → `ldc.i4.1` (5 sites) | `Application.isFocused` is false on PSP2; `InputController.Update` returns immediately on it, so menu hover/click never ran while world movement and map edge-scroll did. |
| `particle-clear` / `particle-resume` | `UIOpeningAnim::Close` (start) / `::Open` (end) | `MS.Vita.VfxCleanup::ClearMenuParticles(RootElement)` prepended / `ResumeMenuParticles(RootElement)` appended | Menu monster previews are Local-space particle children of the preview sprite and nothing stopped them on close; the close tween flattens them into a bright streak. Both halves are required: a stopped `ParticleSystem` does not restart when its GameObject is re-enabled. Only menu panels are touched. |
| `slowdown-restore` | `ActionSlowDown` | add `OnDisable` writing `scaleBeforeSlowdown` back when `isSlowedDown` | Breaking a wall left the game at 0.1x for the rest of the session: the restore lived only in the component's own `Update`, which stops when the effect is deactivated. `Destroy`, `SetActive(false)` and scene unload all land in `OnDisable`. `MS.Vita.SlowMo` logs/repairs as a stopgap too. |
| `horizontal-nav-guard` | `MenuList::Update` | skip the horizontal block unless `ConnectedMenuLeft/Right != null \|\| SpecialBehaviorOnHorizontalBounds \|\| ActiveListCount > 1` | The list read the horizontal edge unconditionally and `InputEntry` marks the edge consumed, so `OptionsMenu.Update` never saw Left/Right. With no neighbours the list had nothing to do with the press. Status/paged/multi-list screens are unchanged. |
| `glyph-log-off` | `ButtonView::GetSpriteIDMapForGUID` | strip the `ldstr`/`Concat`/`Debug.Log` prefix; keep the Guid chain | 400–600 calls/s while a prompt was visible allocated a string and logged it. A dictionary cache wrapper was tried and reverted: IL2CPP aborted on the generic static field. |
| `map-cache-clear` | `MapMenu::Close` | append `this.Clear()` | `InitMapTiles()` caches one `MinimapTileView` per explored tile in a persistent entry; each has three tk2d sprites with `DontSave\|DontUnloadUnusedAsset` meshes, ~750 meshes per large map open — the session FPS slide. `Clear()` existed but was never called; destroyed views are recreated on the next open. |
| `menu-close-deactivate` | `SkillMenu/EquipmentMenu/StatusMenu/MonsterJournal/ExpScreen/OptionsMenu/DialogueView/Leaderboard/OnlineResultScreen/UpgradeMenu/ButtonPopup/PopupController::Close` | `ldc.i4.0` → `ldc.i4.1` before `UIOpeningAnim::Close(bool)` | `Close(false)` only tweens a panel off-screen and never schedules the deactivation timer, so it stays active under the `DontDestroyOnLoad` `UIController` and its first open costs frame time until the app exits. `MapMenu`/`MonsterArmyMenu` already passed `true` and are the on-device control. The last three are the direct callers that bypass `MenuList::Close` (which has its own patch) and were the remaining parked FPS leads; `Open()` cancels the pending timer, so reopening is unchanged. |
| `menu-list-close-deactivate` | `MenuList::Close` | `ldarg.2` → `ldc.i4.1` before `UIOpeningAnim::Close(bool)` | Same bug one level up: a list close *is* a screen close (`MenuList.Awake` guarantees the anim root is the list object). Covers the pause menu and every other list-driven screen. Callers that pass `animate:false` skip the anim and are not covered. |
| `close-deactivate-delay` | `UIOpeningAnim::Close` | `ldc.r4 0.1` → `2.6` before `Timer::StartTimer` | Deactivating at 0.1 s killed screens' *own* close timers on the same GameObject (`ChooseCharacterMenu` 0.5 s opens name entry; `CostumeMenu` 1 s/2 s applies a look). Only the deactivation timer moves; the close tweens stay 0.1 s. Keep 2.6 s above the longest close timer. |
| `combat-overlay-deactivate` | `StartCombatMenu::Close` | append `MS.Vita.CombatOverlay::DeactivateAfterClose(this)` | The pre-combat overlay is 429 objects / 353 renderers; `Close()` only tweens it off-screen, so the first battle leaves ~150–250 renderers active for the session. The helper waits 0.35 s for the close tweens, then deactivates — deactivating in-frame froze the tweens. |
| `combat-overlay-switch` | `StartCombatMenu::OpenBackupSelect` / `::CloseBackupSelect` | prepend `CombatOverlay::Show(this)` / append `DeactivateAfterClose(this)` | The overlay root also hosts the in-battle switch/backup menu, which the PC build never had to re-activate. Without `Show` the menu tree was inactive while `StartMenu.IsOpen` blocked other input: the run-109 softlock. |

`code` re-reads the IL for each patch and fails if a call site, constant or branch shape drifts;
`msrewriter lint-generic-members` rejects any non-compiler-shaped reference to a generic member.

## Assemblies and retargeting

- Rename `Assembly-CSharp.dll` → `MS.Vita.Game.dll`, `Assembly-CSharp-firstpass.dll` →
  `MS.Vita.Firstpass.dll`; keep the exported `.meta`/GUID. Unity binds `MonoScript`s by **file
  name**, so the original names collide with Unity's own assembly and every behaviour reads as a
  missing script.
- Binding is all-or-nothing per assembly: one unresolvable `AssemblyRef` zeroes the whole assembly.
- Drop 2018.4-only plugins the game never references: `Unity.TextMeshPro.dll`,
  `UnityEngine.TextCoreModule.dll`, `Unity.MemoryProfiler.dll`, `Unity.Analytics.DataPrivacy.dll`,
  `UnityEngine.Purchasing.dll`, `UnityEngine.UnityTestProtocolModule.dll`.
- Editor scripts are **C# 4** (Unity 2018.2 default): no expression-bodied members, `out var` or
  pattern matching in `tools/unity/*.cs`.

## Rewired shim

`tools/compat/RewiredShim` replaces `Rewired_Core 1.0.0.0` on top of `UnityEngine.Input`. The real
runtime breaks both backends (IL2CPP vtable/interface slots; Mono AOT generic inflation). The shim
surface is derived, not guessed: `code` fails unless `msrewriter resolve --members` reports **0
unresolved Rewired references** (34 types / 87 members after dropping the vendored integration).

### Behaviour

- **Identity:** the pad is always the last active controller (joystick 0), reporting the DualShock 4
  GUID `cd9718bf-…` so the game's `Auto` glyph preference resolves to the PlayStation dictionary.
  Reporting the keyboard while the pad was idle made `NameMenu` open the PC text field and
  `ButtonView` draw key names.
- **Templates:** one PlayStation-style template; `ShimInput.TemplateElementName` maps each action to
  a descriptive name (see [input-mapping.md](input-mapping.md#glyphs)).
- **Persistence:** `PlayerSaveData` returns one synthetic keyboard map (never an empty array) and
  `ControllerMap` seeds one `ActionElementMap` per assigned binding. The map round-trips through
  `saves/Input1.xml` (`version="2"`).
- **InputMapper:** `ShimInput.Tick` pumps it; a pad button or a stick push past 0.5 assigns; the game's
  5 s timeout closes the popup (there is no cancel button; Circle is assignable). Conflicts are
  never raised — the game configures Rewired's default as **Add**.
- **Lifetime:** `ReInput`'s static constructor calls `MS.Vita.BootLog.Install()`; that reference is
  what keeps the log sink from being linked away. Keep static initializers free of Unity native
  calls.

### Invariants (game dereferences results without checks)

| Surface | Required invariant | Call site |
|---|---|---|
| `Player.controllers.GetLastActiveController()` | non-null, always joystick 0 | `InputController`, `NameMenu`, `ButtonView` |
| `Player.controllers` / `.maps` / `.Controllers` | non-null | options/input enumeration |
| `Controller.hardwareTypeGuid` | DS4 GUID for joystick, `Guid.Empty` for keyboard | `ButtonView.GetSpriteIDMapForGUID` |
| `Controller.Templates` | at least one template; one `GetElementTargets` result per glyph action; `descriptiveName` matches `ButtonView`'s dictionary | `ButtonView.GetTemplateNameForActionElement` |
| `ControllerHelper.GetController(...)` / `ReInput.controllers.*Instance` | non-null after first use | input, options |
| `ReInput.players.GetPlayer(id)` | non-null for any id (out-of-range → player 0) | game |
| `ReInput.mapping.GetAction(id/name)` | non-null for ids 1..`ActionCount`; consistent with `ShimInput.ActionId` | conflict/event code |
| `Player.GetSaveData(bool)` | returns a **struct** (`OptionsSnapshot..ctor` uses `ldloca.s`) | `OptionsMenu/OptionsSnapshot` |
| `PlayerSaveData.keyboardMapSaveData` | length ≥ 1, element non-null, `.map` non-null | `OptionsSnapshot..ctor` indexes `[0]` unchecked |
| `PlayerSaveData.AllControllerMapSaveData` | one non-null keyboard entry (the live map) | `SaveGameManager.SaveInputMaps` filters by type |
| `ControllerMap.GetFirstElementMapWithAction(name)` | non-null for every action the options screen checks, including the empty action, `Horizontal`, `Vertical` | `OptionsMenu.Close` blocks the menu otherwise |
| `ControllerMap.GetElementMap(id)` | non-null per real id; `-1` (the game's filler) must return null | `OnOptionsSelected` uses it as the replacement slot |
| `ControllerMap.ElementMapsWithAction` | one map per **assigned** binding, no placeholders | `AddInputLine` alignment; placeholders broke unassign |
| `ControllerMap.CreateFromXml` / `ToXmlString` | empty XML → null map; otherwise a full round trip | Undo, reboot |
| `MapHelper.GetMap/GetMaps/ClearMaps/LoadDefaultMaps` | non-null, cached ids; `LoadDefaultMaps(Keyboard)` resets map + table | Undo/Defaults |
| `InputMapper.Default` / `Options` / `Context` | non-null; event accessors stay referenced in IL | `OptionsMenu.Awake`, `OnOptionsSelected` |
| `GetButton/GetButtonDown/GetButtonUp("MouseLeftButton")`, `GetAxis("MouseHorizontal/Vertical")` | follow front-touch down/held/up and position delta; pad unchanged | `InputController`, `MouseEventHandler` (touch) |

## Scenes

- `Application.persistentDataPath` is empty on PSP2. The game loads additively, so a missing scene is
  fatal: it unloads the current scene, fails the load, then dereferences missing objects.
- `MainMenu` is not self-contained: its `Start()` reloads `MainScene`, which creates
  `GameController`/`GlobalScript` and reloads the menu additively.
- New Game is a chain: `SaveGameMenu` → `MountainPath_Intro` → `KeepersStronghold_Intro` →
  `MountainPath_North1`. Missing any link leaves the fade over a black screen.
- `MS_SCENE_MODE=all` (default) packs all 524 scenes in rip order. `list` regenerates the coverage
  list from `WorldData.prefab` (`MapData.SceneName/Position/Size/Doors`, shifted by the owning
  MapArea's `MinimapOffset`); a BFS from `MountainPath_North1` reaches 497 of 499 maps, the other two
  are `MapData.unchartedScenes`, and the 25 scenes with no `MapData` entry are explicit seeds.
- Additive loads do not change `SceneManager.GetActiveScene()`.

### Asset→scene reference cycles

Unity's build dependency walker follows scene → asset → scene and never terminates (40+ min build
hang, 6.6 GB RSS). `scene_rules` inlines every asset in the cycle into the owning scene as
scene-local documents with fresh fileIDs, rewriting both directions to local references (a
two-phase fileID map). `NameMonstersAction.gameObject` is nulled and the IL reads
`ScriptOwner.gameObject` instead.

Inlining alone is not enough on a cold import: Unity imports every file under `Assets/`, so the
now-unreferenced originals still contain the scene edge and loop the importer (2.5M
`ReadObjectThreaded` warnings, RSS past 18 GB). The stage therefore deletes assets that still
reference a scene and are unreachable from every scene/prefab. It fails if a reachable asset still
references a scene (excluding `LightingData.asset`).

### Platform-specific objects

`PlatformSpecificComponent.IsValidForPlatform()` only checks `SupportedPlatform == Standalone`, so a
"Standalone" scene object is treated as valid on Vita. Audit before assuming otherwise.

### Unity YAML ` #`

AssetRipper writes scalars containing ` #` unquoted; YAML treats ` #` as a comment, so
`Monster Journal #` imports as `Monster Journal`, collides in the localisation dictionary, throws in
`GameController.Awake` and kills the boot. `yaml_rules` quotes every such scalar and fails if any
remain.

## Textures

The PSP2 backend resolves "Automatic" to **DXT5** and converts PVRTC/ETC2 to DXT5; the SGX543 cannot
sample DXT5/BC7, so only uncompressed formats render. RGBA4444 (format 13) survives as a 16-bit
uncompressed texture.

| Group | Format | Size | Why |
|---|---|---|---|
| Big sprite/monster atlases (2048², 1024×2048, 1024²) | RGBA4444, native | cap 2048 | halves bytes vs RGBA32 |
| Background sheets (`atlas0_2`, `_8`, `_20`) | **RGBA32** | **native 2048** | 1024 caused panel seams (sprite rects are authored at 2048 with 0–2 px gutters); native RGBA4444 rendered black/hung |
| UI, protagonist, fonts, icons, small tile atlases | RGBA32 | native/≤2048 | 4-bit alpha/colour is visible on font edges and the always-on character |
| Splash (`Resources/Splash/Splash.png`) | RGBA32 | 1024 | composed 960×544 sheet, see below |
| Cursor (`Cursor.png`) | RGBA32 | 32 | fully transparent, see below |

`texture_rules` also writes Point filtering into `MaxResolution.renderTexture`. Verify the packed
player with `tools/ms/verify_player.py` (`atlas0_20 2048x2048 fmt=4`).

## Shaders

AssetRipper exports dummy bodies; the three custom shaders are authored in `assets/shaders/` and
installed by `shader_rules`. The exact PC programs were recovered from the build's LZ4-compressed
DXBC blobs:

```
16bitMonsters/{Blend,Additive}VertexColor (fragment):
    base      = 2 * min(vertex.rgb, 0.5) * tex.rgb
    highlight = 2 * max(vertex.rgb - 0.5, 0)
    rgb       = base + highlight * (1 - base)
    alpha     = tex.a * vertex.a
    out       = (rgb * alpha, alpha)

tk2d/BlendVertexColor (fragment):
    c   = tex * vertex
    out = (c.rgb * c.a, c.a)
```

The 2× transfer applies only below 0.5: at 0.75 the output is `0.5 + 0.5*tex`, so a dark button
pulses while a white glyph stays white. A plain 2× clamps and removes the hover pulse. `tk2d` has no
transfer. Blend state is premultiplied (`One OneMinusSrcAlpha`; additive `One OneMinusSrcColor`), so
the fragment premultiplies or transparent texels leak colour. `_Color` is a **Vita-only**
material-fade extension (white default; the PC shader has only `_MainTex`). The three shadowed
`Legacy Shaders/Particles/*` stubs are found by their declared shader name (AssetRipper assigns
fresh GUIDs on every export), deleted, and their 57 materials re-pointed at the engine shaders
(`Particles/Alpha Blended` = 203, `Additive` = 200, `Alpha Blended Premultiply` = 207).

Do not reintroduce the old gamma lift, the 0.8 menu ladder or global 0.5→white rewrites. Verify with
a real build and `grep -c "Shader error"`: it must be 0 (Unity 2018.2 has no shader-error API).

## Button glyphs

One tk2d sprite collection holds all prompts: `Assets/GameObject/UI.prefab`, atlas
`Assets/Texture2D/atlas0_23.png` (512×1024). AssetRipper assigns fresh GUIDs on every export, so
the tools resolve the atlas through the collection's `textures:` entry rather than pinning them.
`ButtonView::.cctor` maps descriptive element names to sprites.

`assets/glyphs/playstation/` holds the replacement art, one transparent PNG per sprite name
(`ButtonCross`, `ButtonCircle`, `ButtonSquare`, `ButtonTriangle`, `ButtonL1/L2`, `ButtonR1/R2`,
`ButtonShare` = Select, `ButtonOptions` = Start, `ButtonTouchpad`). The names are the contract.
Same-size art overwrites the authored 12×12 cell; larger art (Start/Select are 22×12) is placed in
free atlas space with a 2 px gutter and new UVs/bounds. Draw upright — L1/L2/R1/R2 are rotated 90°
in the atlas and the rule rotates them back. Leaving a file out keeps the original glyph.

`tools/ms/glyphs.py` regenerates the 8× reference sheets under `out/host/glyph-reference/` from the
rip (never committed).

## Social QR codes

The five title-screen social items open a popup with a QR code instead of calling `Application.OpenURL`.
`assets/qr/` holds one PNG per link at one pixel per module (no quiet zone); `qr_rules` scales each
module to a 3×3 texel block, adds a 4-module quiet zone and writes `Resources/Qr/qr_<link>.png`
(Point filter, RGBA32). At 480×270 authoring shown 2×, a texel is two screen pixels: 29-module codes
are 222 px, the 25-module X code 198 px.

| File | Item | URL encoded |
|---|---|---|
| `ms_discord.png` | Discord | `https://discord.com/invite/9kjbKjT5WS` |
| `ms_reddit.png` | Reddit | `https://www.reddit.com/r/MonsterSanctuary/` |
| `ms_twitter.png` | X | `https://x.com/moi_rai_` |
| `ms_tiktok.png` | TikTok | `https://www.tiktok.com/@moi_rai_games_` |
| `ms_steam.png` | Steam | `https://store.steampowered.com/developer/moirai` |

The popup (`tools/unity/QrPopup.cs`, installed as `Assets/MS/QrPopup.cs`, a loose script in
`Assembly-CSharp`) clones the game's Credits popup, wraps `MenuListBottom.OnItemSelected`, locks the
menu underneath, and offers **Open in browser** (the code's payload) and **Back**. The QR sprite is
a runtime `tk2dSpriteFromTexture` forced white because the tk2d shader has no 2× transfer. Keep the
URLs in `LinkUrls` in sync with the art. Codes are original encodings of public links.

## Splash and cursor

- **Splash:** engine splash disabled (`m_ShowUnitySplashScreen: 0`); `splash_rules` composes a
  960×544 transparent sheet (Moi Rai left, Team 17 right) from the PC sources into
  `Resources/Splash/Splash.png` (RGBA32). `SplashOverlay` holds it through the load, then fades
  logos → black → title. The controls/legal screen is dropped.
- **Cursor:** `cursor_rules` replaces `PlayerSettings.defaultCursor` (`Assets/Texture2D/Cursor.png`)
  with a fully transparent 32×32 image. `Cursor.visible` is left alone — the game uses it as an
  input-mode flag for touch edge-scrolling.

## Audio

The PC build ships 206 Ogg Vorbis clips; the PSP2 FMOD backend has no Vorbis decoder. ATRAC9 imports
but fails at runtime. `audio_rules` writes an explicit PSP2 `AudioImporter` override for every clip:
`compressionFormat: 5` (HEVAG), `loadType: 1` (CompressedInMemory) or `2` (Streaming for sources
> `MS_AUDIO_STREAM_KB` = 512 KB), `preloadAudioData: 0`.

- `preloadAudioData: 0` is load-bearing: the rip preloaded 143/161 clips and the first device run
  died in `UnityPreload` allocating a 24 MB decoded `FMODSample`.
- The HEVAG encoder (`vagconv2.dll`, ships with the PSP2 module) must exist or Unity silently drops
  every `AudioClip` while exiting 0; `doctor` and the stage check it.
- `AudioController` fades with `AudioMixer.SetFloat("Volume1"/"Volume2")`, which PSP2 ignores;
  `MS.Vita.Boot` mirrors the crossfade into `AudioSource.volume` (the game never writes it).

## Runtime performance

- **Dark-room light throttle:** `MS.Vita.DarkRoomLite` finds `DarkRoomLightManager` after each
  scene load and enables it only once every four frames (the enable happens in `LateUpdate`, so
  the component's `Update` runs on the following frame and is held off for the next three). The
  manager has no `OnEnable`/`OnDisable` side effects, so the rendered light map simply lags by up
  to 66 ms. On device this removed the dark-room frame-time drop with no visible difference;
  `TorchTune` (dev) can override the period or hold the manager off for A/B measurement.
- **Particle culling, ambient cap and sub-emitter budget:** `MS.Vita.ParticleLite` pauses purely
  visual particle systems whose renderer is offscreen (no sub-emitters/collision/trigger;
  particles are kept, not cleared) and caps looping systems at 1,024 live particles. It also
  reduces **high-volume looping sub-emitter parents** (the BlueCave waterfall; ≥64 estimated live
  particles) to 40% parent emission and enables their sub-emitter module on 1 of 4 frames, so the
  waterfall and its splash/fog stay but no longer spawn a child burst for every particle death.
  Monster-owned systems (`Monster`/`MonsterParticleAdjuster`) are excluded from every rule so
  roaming and companion creatures keep their full effects. Torch flame birth bursts are scaled
  separately (see below). SnowyPeaks is slightly less dense. Dev modes can disable each part or
  attribute a remaining particle-heavy area without a rebuild.
- **Water-crossing splash:** `particle_rules` scales the whole `P *SplashBig/Small` burst
  hierarchy to 75% of the earlier child-only cut: parent 25→19 / 18→14, child 30→7 / 20→5. A big
  crossing is ~152 particles instead of ~250 (first cut) or ~775 (original). The level was
  selected on device with a temporary runtime tester and then pinned into the asset rule.
- **Torch flicker:** device evidence showed eight lit torches at ~24.3 ms p50, `notorch` at
  ~16.7 ms, but `noparticles` only at ~23.0 ms — `Torch.Update`'s three tk2d `set_color` mesh
  uploads per torch per frame were the cost, not the ~20 live particles. `TorchLite` zeros the
  flicker speeds and amplitudes once after each scene loads, so colours become constant and
  `set_color` takes its equality early-out; the enkindle timer, activation flags and base
  brightness still work, but the glow is static. (An IL guard inserted into `Torch.Update`
  crashed the 2018.2 IL2CPP converter, so this is done at runtime.) The torch `P Ignite` parent
  births three flame layers (180 + 70 + 35 particles); `ParticleLite` emits it at 40% and scales
  those birth bursts to 50%, and torch systems may now pause offscreen even though the parent has
  sub-emitters. Torch particle cost drops roughly fivefold; monster particles are excluded.

## Memory

- **+109 MiB memory mode:** Unity 2018.2 cannot set the Vita's enlarged-memory flag from
  `PlayerSettings`; `livearea` patches `param.sfo` `ATTRIBUTE2=0x0C` at package time (`0x04` = +29,
  `0x08` = +77 MiB). Without it the player crashed at 72–73 MB allocated in IL2CPP's GC-liveness
  realloc. `package` gates the flag.
- **GC guard:** the game allocates steady garbage but Boehm only collects on scene transitions. The
  boot object collects every ~6 MB of managed growth in every state (and on `Combat` entry), and
  requests `Resources.UnloadUnusedAssets` on scene unload. A full collection costs ~340 ms on
  device, so the threshold trades frozen battle time against peak heap; raising it needs a soak.
- **GUI persistence:** screens that close visually but stay active under the `DontDestroyOnLoad`
  `UIController` cost frame time for the rest of the session; that was the session FPS decay. The
  fixes are the `menu-close-deactivate`/`menu-list-close-deactivate`/`combat-overlay` patches.

## Packaging and LiveArea

- `package` clears the trial flag at `0x80`, zeroes the `trial.png` reference, renames the player to
  `eboot.bin`, applies the LiveArea rule, runs the gates and writes the VPK. Entries are sorted with
  pinned zip timestamps, so repackaging the same player gives the same sha256.
- `SymbolFiles/` and `Media/SymbolMap` are excluded from the VPK (~26.6 MB) but kept on disk for
  crash triage.
- **LiveArea:** `assets/livearea/` holds the bubble art and `template.xml`. System images
  (`icon0`, `pic0`, `bg0`) must be 8-bit indexed PNGs of exact dimensions/byte caps (RGBA fails
  install with `0x8010113D`); the `ad0` template is gate-less with a 360×175 RGBA button at
  `x=240 y=-45` (`origin='frame'`, `psla:eboot`). SFO strings: `TITLE`/`STITLE` =
  `Monster Sanctuary`, `TITLE_ID=MSVT00001`, `CONTENT_ID=IV0000-MSVT00001_00-0123456789ABCDEF`,
  `APP_VER=01.00`.
- The port footer `ms-vita <version>` is cloned into `MainScene` from `VersionInfo` (bottom-left,
  LowerLeft anchor) with no IL patch; the PC `ver 2.2.2.1` stays bottom-right.

## Accepted limitations (1.1)

Released as-is; not planned fixes.

- **Intro dialogue jitter:** the text boxes vibrate slightly during the side-to-side camera scroll of
  the two intro cutscenes.
- **Splash at 480×272:** the managed splash is corrected for 960×544 only.
- **Panel border:** the game's 960×540 composite is centred on the 960×544 panel (4 px left / 2 px
  top). Filling it needs a fractional rescale that resamples pixels; a quad translation cannot move
  the inset (only a scale change does).
- **Frame-time residual:** the session decay was fixed; a 1–3 fps loss under a CPU underclock
  remains. At normal clocks the game holds 60 fps. Native `alloc`/`reserved` still drifts, but the
  +109 MiB headroom prevents the old crash.
- **Route coverage:** all 524 scenes are packed; the per-scene route matrix and a missing-scene
  guard do not exist. The release route is exercised once by the release gate.

## Parked leads (if FPS work resumes)

Persistent-GUI first: the `animate:false` close callers that skip `UIOpeningAnim` (`BuffInfo`,
`BuffInfoOverlay`, `MonsterShiftMenu`, `PopupController` ×2), renderers spawned by combat that never
return, and the `MonsterSelection` root. Measure active/visible objects, not resident assets, and
measure with the frame cap off or the CPU underclocked — at a 60 fps cap a 2–3 ms step hides under
16.7 ms.
