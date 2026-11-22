// MS-202 — clear menu-preview particles when a menu panel closes, and restart them when it opens.
//
// Monster previews in menus instantiate the monster's particle prefabs as children of the preview
// sprite (MonsterVisuals.UpdateParticles). They are Local-space and play continuously.
// UIOpeningAnim.Close tweens the panel to (1,0) and slides it 100 units left; the particles ride
// that transform and flatten into a bright, leftward-tapering line at mid-screen that keeps
// emitting until the panel is finally deactivated 2.6 s later (or forever on overlays that are
// never deactivated). Device evidence: log/run-90/log.txt lines 128-152 — 24 SaveGameSlot preview
// systems at y=250, x=148-236, all `sim=Local playing=True active=True` after the menu closed.
//
// Two `code`-stage IL patches call this pair, symmetrically:
//   * UIOpeningAnim.Close (start)  -> ClearMenuParticles: stop+clear, before the tween.
//   * UIOpeningAnim.Open  (end)    -> ResumeMenuParticles: Play after the panel is active.
//
// Stopping alone is not enough: a stopped ParticleSystem does not restart when its GameObject is
// re-enabled, so the resume half is required or previews would be gone after the first close.
// Neither call deactivates anything; scaling and deactivation stay with UIOpeningAnim, and the
// game's own MonsterVisuals.Init keeps controlling which previews exist. Follower and world
// effects are never under a menu panel, so this sweep leaves them alone.
using UnityEngine;

namespace MS.Vita
{
    public static class VfxCleanup
    {
        /// <summary>Stop emitting and clear every ParticleSystem under a closing menu panel.</summary>
        public static void ClearMenuParticles(GameObject root)
        {
            if (root == null) return;
            ParticleSystem[] systems = root.GetComponentsInChildren<ParticleSystem>(true);
            for (int i = 0; i < systems.Length; i++)
            {
                ParticleSystem ps = systems[i];
                if (ps == null) continue;
                ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            }
        }

        /// <summary>Restart every active ParticleSystem under an opening menu panel.</summary>
        public static void ResumeMenuParticles(GameObject root)
        {
            if (root == null) return;
            ParticleSystem[] systems = root.GetComponentsInChildren<ParticleSystem>(true);
            for (int i = 0; i < systems.Length; i++)
            {
                ParticleSystem ps = systems[i];
                if (ps == null) continue;
                // Skip effects the game left switched off on purpose; only restart what the panel
                // actually shows. (A cleared preview is still active, so it is picked up here.)
                if (ps.gameObject == null || !ps.gameObject.activeSelf) continue;
                ps.Play();
            }
        }
    }
}
