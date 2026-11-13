# Status — Monte Sanctuary → PS Vita

**Last updated:** 2026-11-12

**Current phase:** Phase 0 (Wine host) was already PASS. This session completed **Track A: the
AssetRipper rip spike** and **Track B: the `ms-vita/` pipeline skeleton**.

---

## Verified this session

### Track A — rip spike (the gate)

AssetRipper 2.0.0 Free, `TargetVersion=2018.2.19f1`, native Linux, driven over its HTTP API.

| Check | Result |
|---|---|
| Export finished | 17,375 objects, ≈2 min, 1.1 GB |
| `ProjectVersion.txt` | `2018.2.19f1` |
| Scenes | 524, `MainMenu` first, 524 entries in `EditorBuildSettings` |
| Inventory | 98 Material, 206 AudioClip, 2 RenderTexture, 3 Font, 8 Shader, 103 PNG + 3 Sprite |
| Assemblies | rewritten by AssetRipper, **semantically identical** (verified by decompile diff) |
| tk2d collections | intact, atlas materials → textures resolve |
| GUID references | 237,872 scanned, 1 non-builtin unresolved (UGUI `EventSystem` in `MainScene`) |
| Custom shaders | all 3 present by name |

Details and evidence: [`analysis.md`](analysis.md).

**Verdict: the 2018.4.30f1 → 2018.2.19f1 downgrade is viable.** No fallback export at
`2018.4.30f1` was needed.

### Track B — pipeline skeleton

`ms-vita/` is a git repo with a Linux-native pipeline. `build.py doctor` reports **22/22
checks passing** against the existing Wine prefix, game and SDK.

---

## Not yet done

- `code` stage: Mono.Cecil retarget + Steamworks / `Team17.Online` / `Rewired.Windows.Main`
  shims and the pad reader.
- `link` stage: deferred; the POC targets Mono AOT.
- `asset_rules.py` / `shader_rules.py`: not written yet — they need the first successful player.
- Custom shader bodies for `16bitMonsters/*`.
- UGUI `EventSystem` GUID repair for `MainScene` (not needed for `MainMenu`).
- Windows Mono player validation, Vita player, VPK on hardware, `log.txt`.
