# Player-visible differences — PC vs. PS Vita

Only deliberate, user-visible differences belong here. Broken behaviour is a bug, not a port
decision; the implementation lives in [port-reference.md](port-reference.md).

## Platform and storage

| Area | PC (Steam) | PS Vita port |
|---|---|---|
| Saves | `Documents/My Games/Monster Sanctuary/…` | `ux0:data/MonsterSanctuary/saves/` (same names, same `Backup/` rotation) |
| Options | Same folder as saves | Same folder (`Settings.bin`, `VideoSettings.bin`) |
| Bindings | Rewired `Input1.xml` beside the saves | `saves/Input1.xml`, same role |
| Steam services | Achievements, overlay, cloud, friends | Not initialised; the game boots and plays without them |
| Leaving the game | Main-menu **Exit** | No Exit item; leave with PS button → *Close Application* |
| Touch | Mouse / touchpad | Front touch acts as mouse pointer + click in menus and world; no pointer drawn |

## Controls

| Area | PC | PS Vita |
|---|---|---|
| Input | Keyboard + mouse, optional pad | Pad (stick, D-pad, face buttons, L/R, Start/Select) + front touch |
| Rebinding | Any keyboard/pad key | Every action can be a face/shoulder button or stick direction |
| Prompts | Keyboard or pad glyphs | Always PlayStation glyphs, including redrawn Vita **START**/**SELECT** |
| Name entry | Letter grid + Text Input toggle | Letter grid only |
| Menus | Mouse hover/click | Pad navigation + touch hover/tap |

## Menus

| Area | PC | PS Vita |
|---|---|---|
| Options → Video | Resolution, Screen Mode, Remove Flashes, VSync, FPS Cap | **Screen Mode removed**; the rest stay (VSync still greys the FPS Cap row) |
| Options → Gameplay | Language, Difficulty, Combat Speed, Axis Threshold, Screen Shake, Preview Dodge Chance, Controller Icons, Timer, Advanced Game Modes | **Controller Icons removed**; the rest stay. Cross changes every value; pad Left/Right changes a selected value in place |
| Options → Input | Every action + Keyboard row | **Keyboard row removed**; every remaining action rebindable |
| Main menu | New Game, Continue, Options, Credits, Exit + social links | **Exit removed**; the rest unchanged |
| Social links | Open in the OS browser | Shows a scannable QR popup; **Open in browser** (Cross) opens the Vita browser, **Back** (Circle) closes it. X encodes `x.com`, Steam the developer page (the code's payload, not the old PC literal) |
| Exploration slow motion | Short slow-motion on breaking a wall | Kept; the port fixes a case where the world stayed at 0.1x |

## Presentation

| Area | PC | PS Vita |
|---|---|---|
| Resolution | Free window sizes | 480×272, 640×368, 720×408 or 960×544 internal, always scaled to the screen |
| Textures | PC import settings | Re-encoded for the Vita budget: 16-bit detail atlases, native 32-bit backgrounds, 32-bit UI, point filtering |
| Shaders | PC DXBC set | Re-authored equivalents of the three custom shaders; engine stand-ins for legacy particle shaders |
| Particles | Full-density ambient effects | Purely visual offscreen systems pause; looping systems are capped at 1,024 live particles. Looping sub-emitter effects (waterfall) use 40% parent emission and a quarter of child-spawn frames; water-crossing splash bursts are reduced to about one fifth. Torch flame particles are sparser (40% parent emission, half-size birth bursts) and torch flicker is disabled (static glow); monster-owned particles are untouched. Snow in SnowyPeaks is slightly less dense |
| Audio | Vorbis | HEVAG (Vita hardware format); same tracks and mixing |
| Boot splash | Moi Rai → Team 17 | Engine splash disabled; a managed Moi Rai + Team 17 sheet fades into the title; the controls/legal screen is dropped |
| Version | `ver 2.2.2.1` bottom-right | Same bottom-right; `ms-vita 1.1` added bottom-left |
| Framing | 16:9 window | The 960×540 composite is centred on the 960×544 panel (4 px left / 2 px top border) |
| LiveArea | Steam library entry | Custom icon, boot image, background and gate-less start button; bubble id `MSVT00001` |

## Accepted for 1.1

Known, player-visible gaps released as-is (not planned fixes):

- **Intro text jitter** — dialogue boxes vibrate slightly during the side-to-side camera scroll of
  the two intro cutscenes.
- **Splash at 480×272** — the managed splash is corrected for 960×544 only.
- **Panel border** — the 4 px left / 2 px top border is the authored composite; filling it would
  resample every pixel.
- **Frame-time residual** — a 1–3 fps loss under a CPU underclock; at normal clocks the game holds
  60 fps.
- **Route coverage** — all 524 scenes are packed and playable, but there is no per-scene test matrix
  or missing-scene guard.
