# PS Vita → Unity input mapping (measured)

How the Vita's controls surface through `UnityEngine.Input` in a Unity 2018.2.19f1 PSP2 player,
measured on retail hardware. The shim (`tools/compat/RewiredShim`) reads exactly this table; re-measure
before changing it.

## Pad

`Input.GetJoystickNames()` reports the console's pad as joystick **0**, named `PS Vita` (the array also
carries three empty entries).

| Vita control | `KeyCode` | Notes |
|---|---|---|
| Cross | `Joystick1Button0` | |
| Circle | `Joystick1Button1` | |
| Square | `Joystick1Button2` | |
| Triangle | `Joystick1Button3` | |
| L | `Joystick1Button4` | digital; the Vita has no analog L2 |
| R | `Joystick1Button5` | digital; no analog R2 |
| Select | `Joystick1Button6` | |
| Start | `Joystick1Button7` | |
| D-pad Up | `Joystick1Button8` | also `Joy1Axis7 = +1` |
| D-pad Right | `Joystick1Button9` | also `Joy1Axis6 = +1` |
| D-pad Down | `Joystick1Button10` | also `Joy1Axis7 = -1` |
| D-pad Left | `Joystick1Button11` | also `Joy1Axis6 = -1` |

| Stick | Axis | Sign |
|---|---|---|
| Left X | `Joy1Axis1` | right = `+1` |
| Left Y | `Joy1Axis2` | **down** = `+1` (negate for "up") |
| Right X | `Joy1Axis4` | right = `+1` |
| Right Y | `Joy1Axis5` | **down** = `+1` |

The D-pad appears twice (buttons and a hat on axes 6/7); read both. `Joy1Axis3/8/9/10` twitch with L/R
— use the buttons for discrete input. The right stick is axes 4/5, not 3/4.

## Glyphs

The pad is always reported as Rewired's last active controller (joystick 0) with the DS4 GUID
`cd9718bf-a87a-44bc-8716-60a0def28a9f`, so `Auto` resolves to the PlayStation dictionary. The Vita
has no keyboard; reporting the keyboard while the pad idled made the game open the PC text field and
draw key names.

| Action | Template element | Sprite |
|---|---|---|
| `Confirm`, `Jump` | `Action Bottom Row 1` | `ButtonCross` |
| `Cancel` | `Action Bottom Row 2` | `ButtonCircle` |
| `Interact` | `Action Top Row 1` | `ButtonSquare` |
| `BuffInfo` | `Action Top Row 2` | `ButtonTriangle` |
| `LeftMonster` | `Left Shoulder 1` | `ButtonL1` |
| `RightMonster` | `Right Shoulder 1` | `ButtonR1` |
| `Map` | `Center 1` | `ButtonShare` (drawn as Vita Select) |
| `Menu` | `Center 2` | `ButtonOptions` (drawn as Vita Start) |

`Horizontal`, `Vertical` and `ToggleDirectKeyboardInput` have no element and fall back to
`ButtonNeutral`. The glyph art is replaced at build time (see
[port-reference.md](port-reference.md#button-glyphs)); the options input list uses the same names via
`ShimInput.DisplayName`.

## Touch

Front touch drives the game's mouse surface (device-verified): hover and tap work in the title and
menus; world interaction and map edge-scroll are unchanged; no pointer is drawn. Three pieces:

1. The PSP2 backend already moves `Input.mousePosition` with the touch panel.
2. The shim synthesizes Rewired's mouse surface from it: `MouseLeftButton` from
   `Input.touchCount`/`GetTouch` (phase not ended/canceled), `MouseHorizontal/Vertical` from the
   per-frame position delta (native values as fallbacks), and sets `Input.simulateMouseWithTouches`.
3. `Application.isFocused` is **false on PSP2**; `InputController.Update` returns on it, so the menu
   gate is forced true in IL (world movement and map edge-scroll never checked it).

The game uses `Cursor.visible` as an input-mode flag (touch edge-scrolling needs it true); pad input
clears it. The visible cursor texture is shipped fully transparent. Rear touch and motion sensors are
not used. A rate-limited `pointer:` line exists in dev builds for remeasuring.

## Rebinding

The options Input page edits the shim's keyboard map, which is the table gameplay reads.

- Direction rows default to the left-stick element plus the matching D-pad button; both are ordinary
  bindings that can be rebound or unassigned.
- Assignment accepts a pad button or a stick push (left or right) past 0.5; the label records the
  physical direction (`L Stick Up`, `R Stick Right`, `D-Pad Down`). The axis is latched (any push
  counts), not edge-detected.
- There is no cancel button: the game's 5 s timeout closes the popup and leaves the old binding.
  Circle is assignable like any button. Conflicts are never raised (the game's default is Add).
- Bindings persist to `ux0:data/MonsterSanctuary/saves/Input1.xml` (`version="2"`).
- Lines are `AddInputLine` (`column*2 + i`, `-` fillers) + `OnOptionsSelected` (`row*4 + column`), so
  one- and two-element rows stay aligned. Return one element map per **assigned** binding — never
  placeholders.

## Re-measuring

Make the shim log every raw edge (dev profile logs `joystick button N down` and
`axis Joy1AxisN = x`), press each control once ~1 s apart in a written-down order, and match the log
lines to that order. Then update this table and the shim together.
