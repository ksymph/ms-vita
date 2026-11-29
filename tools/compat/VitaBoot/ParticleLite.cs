// Production particle budget / culling, plus dev-only module probes.
//
// The game has ~4,900 exported ParticleSystems. Nearly all are billboard alpha-blended quads;
// 4,774 still carry Unity's default 1,000-particle capacity and 72 carry 10,000. A torch alone
// owns five systems. Rooms also keep effects outside the camera simulating: Unity culls their
// rendering, not their simulation. A handful of ambient systems are extreme (SnowyPeaks' three
// snow layers estimate ~18,000 live particles before their caps clamp them).
//
// Release behaviour (validated on device):
//   * conservative offscreen pause. Only systems whose renderer is enabled, whose bounds are
//     not visible, that currently hold particles, and that are pure visual effects (no
//     sub-emitters/collision/trigger) are paused. They resume when visible. Nothing is stopped
//     or cleared, so count and appearance of visible effects is unchanged.
//   * looping-system live cap of 1,024 particles. Normal effects never reach it; the ambient
//     snow layers do. Snow is slightly less dense and the frame-time win is worth it.
//   * torch flames: P Ignite is emitted at 40% and its three birth bursts (180+70+35) are
//     scaled to 50%; torch systems may pause offscreen even though P Ignite has sub-emitters.
//   * monster-owned systems (Monster/MonsterParticleAdjuster) are excluded from culling, caps,
//     emission scaling and burst scaling, so roaming/companion creatures keep full effects.
//
// Dev-only probes (TorchTune modes) can turn culling/cap off, hide all particle renderers,
// disable collision or sub-emitter modules, or cap one-shot bursts. Those exist to attribute
// the remaining particle-heavy areas (waterfall in BlueCave) without rebuilding.

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace MS.Vita
{
    internal static class ParticleLite
    {
        private sealed class Entry
        {
            public ParticleSystem System;
            public ParticleSystemRenderer Renderer;
            public int OriginalMax;
            public bool Looping;
            public bool Torch;
            public bool Monster;
            public ParticleSystem.Burst[] Bursts;
            public bool RendererOriginal;
            public bool CollisionOriginal;
            public bool SubEmittersOriginal;
            public float EstimatedLive;
            public float RateOverTimeOriginal;
            public float RateOverDistanceOriginal;
            public bool Paused;
            public bool SafeToPause;
        }

        private static readonly List<Entry> Entries = new List<Entry>();

        // Only high-volume continuous sub-emitter parents (the waterfall) are throttled. A torch
        // flame's P Ignite is also a looping sub-emitter parent but estimates ~1 live particle;
        // changing it would be a visible, pointless loss.
        private const float SubEmitterParentMinLive = 64f;
        private const float TorchParticleRateScale = 0.4f;
        private const float TorchBurstScale = 0.5f;

        private static Type _type;
        private static Type _torchType;
        private static Type _monsterType;
        private static Type _monsterAdjusterType;
        private static bool _searched;
        private static float _nextFind;
        private static int _frame;
        private static int _liveCount;

        internal static bool Culling = true;
        internal static int LoopingCap = 1024;
        internal static bool RenderersEnabled = true;
        private const int SubEmitterDuty = 25;
        private const float SubEmitterParentRate = 0.4f;

        internal static int Count
        {
            get { return Entries.Count; }
        }

        internal static int LiveCount
        {
            get { return _liveCount; }
        }

        internal static void OnSceneLoaded()
        {
            // A paused system can live on a DontDestroyOnLoad object; never leave one paused
            // across a scene change. The rescan below re-applies culling to the new scene.
            ResumeAll();
            Entries.Clear();
            _liveCount = 0;
            _searched = false;
            _nextFind = Time.unscaledTime + 0.75f;
        }

        internal static void LateTick()
        {
            _frame++;
            if (!_searched)
            {
                if (Time.unscaledTime < _nextFind) return;
                Find();
            }
            if (Entries.Count == 0) return;

            if ((_frame & 15) == 0) UpdateLive();
            ApplySubEmitterDuty();
            if (!Culling || (_frame & 1) != 0) return;

            for (int i = 0; i < Entries.Count; i++)
            {
                Entry entry = Entries[i];
                ParticleSystem ps = entry.System;
                if (ps == null) continue;

                if (entry.Paused)
                {
                    bool visible = Visible(entry);
                    if (!ps.isPaused) entry.Paused = false;          // the game resumed/stopped it
                    else if (visible) { ps.Play(); entry.Paused = false; }
                    continue;
                }

                if (!entry.SafeToPause) continue;
                if (!ps.gameObject.activeInHierarchy) continue;
                if (entry.Renderer == null || !entry.Renderer.enabled) continue;
                if (!ps.isPlaying || ps.isPaused) continue;
                if (ps.particleCount == 0) continue;                 // let it spawn first
                if (entry.Renderer.isVisible) continue;

                ps.Pause();
                entry.Paused = true;
            }
        }

        internal static void SetCulling(bool on)
        {
            if (Culling == on) return;
            Culling = on;
            if (!on) ResumeAll();
        }

        internal static void SetLoopingCap(int cap)
        {
            if (LoopingCap == cap) return;
            LoopingCap = cap;
            ApplyCap();
        }

        internal static void SetRenderers(bool on)
        {
            if (RenderersEnabled == on) return;
            RenderersEnabled = on;
            ApplyRenderers();
        }

        private static bool Visible(Entry entry)
        {
            return entry.Renderer != null && entry.Renderer.enabled && entry.Renderer.isVisible;
        }

        private static void Find()
        {
            _searched = true;
            if (_type == null) _type = typeof(ParticleSystem);
            UnityEngine.Object[] found = UnityEngine.Object.FindObjectsOfType(_type);

            Entries.Clear();
            int collisions = 0;
            int subs = 0;
            int torch = 0;
            int monster = 0;
            int torchBursts = 0;
            for (int i = 0; i < found.Length; i++)
            {
                ParticleSystem ps = found[i] as ParticleSystem;
                if (ps == null) continue;

                Entry entry = new Entry();
                entry.System = ps;
                entry.Renderer = ps.GetComponent<ParticleSystemRenderer>();
                entry.OriginalMax = MaxParticles(ps);
                entry.Looping = IsLooping(ps);
                entry.Torch = UnderTorch(ps);
                entry.Monster = UnderMonster(ps);
                entry.SafeToPause = IsPureVisual(ps) || (entry.Torch && !entry.Monster);
                entry.Bursts = ReadBursts(ps);
                entry.RendererOriginal = entry.Renderer != null && entry.Renderer.enabled;
                entry.CollisionOriginal = Collision(ps);
                entry.SubEmittersOriginal = SubEmitters(ps);
                entry.RateOverTimeOriginal = RateOverTime(ps);
                entry.RateOverDistanceOriginal = RateOverDistance(ps);
                entry.EstimatedLive = EstimatedLive(ps, entry.RateOverTimeOriginal);
                if (entry.CollisionOriginal) collisions++;
                if (entry.SubEmittersOriginal) subs++;
                if (entry.Torch) torch++;
                if (entry.Monster) monster++;
                if (entry.Torch && entry.Bursts != null) torchBursts++;
                ConfigureRenderer(entry.Renderer);
                Entries.Add(entry);
            }

            ApplyRenderers();
            ApplyModules();
            ApplyEmission();
            ApplyBursts();
            ApplyCap();
            UpdateLive();
            BootLog.Diag("particles: scan n=" + Entries.Count + " live=" + _liveCount +
                         " collision=" + collisions + " sub=" + subs +
                         " culling=" + Culling + " loopCap=" + LoopingCap +
                         " subDuty=" + SubEmitterDuty +
                         " subRate=" + SubEmitterParentRate.ToString("0.00") +
                         " torch=" + torch + " monster=" + monster +
                         " torchBursts=" + torchBursts);
        }

        private static bool IsPureVisual(ParticleSystem ps)
        {
            try
            {
                if (ps.subEmitters.enabled) return false;
                if (ps.collision.enabled) return false;
                if (ps.trigger.enabled) return false;
            }
            catch (Exception)
            {
                return false;
            }
            return true;
        }

        private static int MaxParticles(ParticleSystem ps)
        {
            try { return ps.main.maxParticles; }
            catch (Exception) { return 0; }
        }

        private static bool IsLooping(ParticleSystem ps)
        {
            try { return ps.main.loop; }
            catch (Exception) { return false; }
        }

        private static bool UnderTorch(ParticleSystem ps)
        {
            try
            {
                if (_torchType == null) _torchType = BootHeartbeat.FindType("Torch");
                if (_torchType == null) return false;
                Transform current = ps.transform;
                for (int depth = 0; current != null && depth < 8; depth++)
                {
                    if (current.GetComponent(_torchType) != null) return true;
                    current = current.parent;
                }
            }
            catch (Exception)
            {
            }
            return false;
        }

        private static bool UnderMonster(ParticleSystem ps)
        {
            try
            {
                if (_monsterType == null) _monsterType = BootHeartbeat.FindType("Monster");
                if (_monsterAdjusterType == null)
                    _monsterAdjusterType = BootHeartbeat.FindType("MonsterParticleAdjuster");
                if (_monsterType == null && _monsterAdjusterType == null) return false;

                Transform current = ps.transform;
                for (int depth = 0; current != null && depth < 12; depth++)
                {
                    if (_monsterType != null && current.GetComponent(_monsterType) != null) return true;
                    if (_monsterAdjusterType != null &&
                        current.GetComponent(_monsterAdjusterType) != null) return true;
                    current = current.parent;
                }
            }
            catch (Exception)
            {
            }
            return false;
        }

        private static ParticleSystem.Burst[] ReadBursts(ParticleSystem ps)
        {
            try
            {
                int count = ps.emission.burstCount;
                if (count <= 0) return null;
                var bursts = new ParticleSystem.Burst[count];
                ps.emission.GetBursts(bursts);
                return bursts;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool Collision(ParticleSystem ps)
        {
            try { return ps.collision.enabled; }
            catch (Exception) { return false; }
        }

        private static bool SubEmitters(ParticleSystem ps)
        {
            try { return ps.subEmitters.enabled; }
            catch (Exception) { return false; }
        }

        private static float RateOverTime(ParticleSystem ps)
        {
            try
            {
                ParticleSystem.EmissionModule emission = ps.emission;
                return emission.rateOverTimeMultiplier;
            }
            catch (Exception) { return 1f; }
        }

        private static float RateOverDistance(ParticleSystem ps)
        {
            try
            {
                ParticleSystem.EmissionModule emission = ps.emission;
                return emission.rateOverDistanceMultiplier;
            }
            catch (Exception) { return 1f; }
        }

        private static float EstimatedLive(ParticleSystem ps, float rateMultiplier)
        {
            try
            {
                ParticleSystem.MainModule main = ps.main;
                ParticleSystem.EmissionModule emission = ps.emission;
                float life = main.startLifetime.constantMax;
                float rate = emission.rateOverTime.constantMax * rateMultiplier;
                return Mathf.Max(0f, life) * Mathf.Max(0f, rate);
            }
            catch (Exception) { return 0f; }
        }

        private static void ApplyRenderers()
        {
            for (int i = 0; i < Entries.Count; i++)
            {
                Entry entry = Entries[i];
                if (entry.Renderer == null) continue;
                entry.Renderer.enabled = RenderersEnabled ? entry.RendererOriginal : false;
            }
        }

        private static void ApplyModules()
        {
            for (int i = 0; i < Entries.Count; i++)
            {
                Entry entry = Entries[i];
                ParticleSystem ps = entry.System;
                if (ps == null) continue;
                try
                {
                    ParticleSystem.CollisionModule collision = ps.collision;
                    collision.enabled = entry.CollisionOriginal;
                    ParticleSystem.SubEmittersModule sub = ps.subEmitters;
                    sub.enabled = entry.SubEmittersOriginal;
                }
                catch (Exception)
                {
                }
            }
        }

        private static void ApplyEmission()
        {
            for (int i = 0; i < Entries.Count; i++)
            {
                Entry entry = Entries[i];
                ParticleSystem ps = entry.System;
                if (ps == null) continue;
                if (!entry.Looping) continue;
                float scale = 1f;
                if (!entry.Monster)
                {
                    if (entry.Torch) scale *= TorchParticleRateScale;
                    if (entry.SubEmittersOriginal && entry.EstimatedLive >= SubEmitterParentMinLive)
                        scale *= SubEmitterParentRate;
                }
                try
                {
                    ParticleSystem.EmissionModule emission = ps.emission;
                    emission.rateOverTimeMultiplier = entry.RateOverTimeOriginal * scale;
                    emission.rateOverDistanceMultiplier = entry.RateOverDistanceOriginal * scale;
                }
                catch (Exception)
                {
                }
            }
        }

        private static void ApplyBursts()
        {
            for (int i = 0; i < Entries.Count; i++)
            {
                Entry entry = Entries[i];
                ParticleSystem ps = entry.System;
                if (ps == null || entry.Monster || !entry.Torch) continue;
                ParticleSystem.Burst[] original = entry.Bursts;
                if (original == null || original.Length == 0) continue;

                var scaled = new ParticleSystem.Burst[original.Length];
                for (int b = 0; b < original.Length; b++)
                {
                    ParticleSystem.Burst burst = original[b];
                    ParticleSystem.MinMaxCurve count = burst.count;
                    float min = count.constantMin * TorchBurstScale;
                    float max = count.constantMax * TorchBurstScale;
                    if (min <= 0f && max <= 0f)
                    {
                        scaled[b] = burst;
                        continue;
                    }
                    scaled[b] = new ParticleSystem.Burst(
                        burst.time, new ParticleSystem.MinMaxCurve(min, max));
                }
                try { ps.emission.SetBursts(scaled); }
                catch (Exception) { }
            }
        }

        private static void ApplySubEmitterDuty()
        {
            bool on = DutyOn(SubEmitterDuty);
            for (int i = 0; i < Entries.Count; i++)
            {
                Entry entry = Entries[i];
                ParticleSystem ps = entry.System;
                if (ps == null) continue;
                if (entry.Monster) continue;
                if (!entry.Looping || !entry.SubEmittersOriginal) continue;
                if (entry.EstimatedLive < SubEmitterParentMinLive) continue;
                try
                {
                    ParticleSystem.SubEmittersModule sub = ps.subEmitters;
                    sub.enabled = on;
                }
                catch (Exception)
                {
                }
            }
        }

        /// <summary>
        /// Duty cycle for looping sub-emitter parents. The module is evaluated during particle
        /// simulation, so an off frame misses that frame's death/birth events while existing
        /// child particles keep living. 50 => two of four frames on, 25 => one of four.
        /// </summary>
        private static bool DutyOn(int percent)
        {
            if (percent >= 100) return true;
            if (percent <= 0) return false;
            int phase = _frame & 3;
            if (percent <= 25) return phase == 0;
            if (percent <= 50) return phase < 2;
            return phase < 3;
        }

        private static void ApplyCap()
        {
            for (int i = 0; i < Entries.Count; i++)
            {
                Entry entry = Entries[i];
                ParticleSystem ps = entry.System;
                if (ps == null) continue;
                int want = entry.OriginalMax;
                if (!entry.Monster && entry.Looping && LoopingCap > 0 && entry.OriginalMax > LoopingCap)
                    want = LoopingCap;
                // One-shot burst systems keep their authored capacity.
                try
                {
                    ParticleSystem.MainModule main = ps.main;
                    if (main.maxParticles != want) main.maxParticles = want;
                }
                catch (Exception)
                {
                }
            }
        }

        private static void UpdateLive()
        {
            int live = 0;
            for (int i = 0; i < Entries.Count; i++)
            {
                ParticleSystem ps = Entries[i].System;
                if (ps != null) live += ps.particleCount;
            }
            _liveCount = live;
        }

        private static void ResumeAll()
        {
            for (int i = 0; i < Entries.Count; i++)
            {
                Entry entry = Entries[i];
                ParticleSystem ps = entry.System;
                if (ps == null) continue;
                if (entry.Paused && ps.isPaused) ps.Play();
                entry.Paused = false;
            }
        }

        private static void ConfigureRenderer(ParticleSystemRenderer renderer)
        {
            if (renderer == null) return;
            try
            {
                renderer.shadowCastingMode = ShadowCastingMode.Off;
                renderer.receiveShadows = false;
                renderer.lightProbeUsage = LightProbeUsage.Off;
                renderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
                renderer.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
                renderer.allowOcclusionWhenDynamic = false;
            }
            catch (Exception)
            {
            }
        }
    }
}
