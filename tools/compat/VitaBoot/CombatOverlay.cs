// MS-123 — the pre-combat overlay must stay usable during the battle.
//
// `StartCombatMenu` is the pre-combat screen (Start / Select Monster / Retreat, VS splash, twelve
// monster summaries). MS-401 appended `gameObject.SetActive(false)` to its `Close()` so the first
// battle would stop leaving ~150-250 renderers active for the rest of the session — that part is
// still wanted. But `StartCombatMenu` is also the host of the in-battle *switch monster* and
// *send in a backup* menus: `CombatController.OnMenuItemSelect` calls
// `StartMenu.OpenBackupSelect(isSwitchSelect: true)` for the Switch action, and the upkeep path
// calls it with `false` when a monster faints. `OpenBackupSelect` never activates the root (on the
// PC build the root stayed active after the intro), and the switch menu (`MonsterMenu`, the
// `Monsters` object) is a *child* of it. With the root deactivated the menu tree exists but is
// inactive: nothing is drawn, no Update runs, and combat input is locked to it
// (`StartMenu.IsOpen` blocks `CombatController.IsInteractive`). That is the softlock in
// `log/log.txt` (switch selected at ~110 s; D-pad and buttons do nothing afterwards).
//
// The pair this helper supports:
//   * `Close()` / `CloseBackupSelect()` -> DeactivateAfterClose: let the authored close tweens
//     finish (0.1 s), then deactivate. Deactivating in the same frame froze the VS shutter at its
//     start scale, so a later reactivation would show the VS splash and the start menu again.
//     0.35 s is well inside the combat intro and short enough that no player can reach the Switch
//     action before it fires.
//   * `OpenBackupSelect()` start      -> Show: cancel a pending deactivation (so a fast
//     close/reopen cannot be switched off under the player) and activate the root.
//
// The root is therefore active exactly while a menu needs it (combat intro + an open
// backup/switch menu), and the MS-401 renderer win stays intact after every battle.

using System.Collections;
using UnityEngine;

namespace MS.Vita
{
    public static class CombatOverlay
    {
        private const float SettleSeconds = 0.35f;

        /// <summary>
        /// Activate the overlay for the in-battle switch/backup menu and cancel any pending
        /// deactivation. `StopAllCoroutines` only affects this component (the game does not run
        /// coroutines on `StartCombatMenu`; its timers are separate `Timer` components).
        /// </summary>
        public static void Show(Component owner)
        {
            if (owner == null) return;
            MonoBehaviour behaviour = owner as MonoBehaviour;
            if (behaviour == null) return;
            behaviour.StopAllCoroutines();
            owner.gameObject.SetActive(true);
        }

        /// <summary>
        /// Deactivate the overlay after its close animation has settled.
        /// </summary>
        /// <param name="owner">
        /// The `StartCombatMenu` component; the coroutine must live on it because the root is
        /// still active when this is called. If the object is already inactive there is nothing
        /// left to do, and Unity would refuse to start the coroutine.
        /// </param>
        public static void DeactivateAfterClose(Component owner)
        {
            if (owner == null) return;
            MonoBehaviour behaviour = owner as MonoBehaviour;
            if (behaviour == null || !behaviour.isActiveAndEnabled) return;
            behaviour.StartCoroutine(DeactivateSoon(behaviour.gameObject));
        }

        private static IEnumerator DeactivateSoon(GameObject root)
        {
            yield return new WaitForSeconds(SettleSeconds);
            if (root != null) root.SetActive(false);
        }
    }
}
