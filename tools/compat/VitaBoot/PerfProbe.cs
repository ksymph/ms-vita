// Dev-profile frame-time distribution.
//
// The performance work needs numbers, not impressions. This ring buffer is deliberately tiny
// and allocation-free on the per-frame path — one float store and one compare — and it is
// compiled only in the dev profile (`-define:MS_DEV_PROFILE`): a release player has no perf
// ring and none of these strings in global-metadata.dat.
//
// The percentile line is separate from the heartbeat so it can be parsed on its own:
//
//   perf: n=300 p50=16.7 p95=33.2 p99=48.1 max=333.4 slow=2 state=Exploring scene='…' heap=61MB
//
// `slow` counts frames over the threshold inside this window; `supp=…` appears only when slow
// frames were logged fewer times than they happened.

#if MS_DEV_PROFILE

using System;
using UnityEngine;

namespace MS.Vita
{
    public static class PerfProbe
    {
        public const int Capacity = 300;              // 5 s at 60 fps, 10 s at 30 fps
        private const float SlowFrameSeconds = 0.050f; // 50 ms: below 20 fps
        private const int SlowLogBudget = 8;           // lines per window; the rest are counted

        private static readonly float[] Frames = new float[Capacity];
        // Sorted copy; a primitive Array.Sort does not allocate, but sorting in place would
        // destroy the ring order, so one scratch array is reused instead.
        private static readonly float[] Scratch = new float[Capacity];

        private static int _count;
        private static int _next;
        private static int _slow;
        private static int _suppressed;
        private static int _budget;

        // Realtime seconds of the last forced collection / unused-asset unload; 0 = never (this
        // session). Slow-frame lines report the age so a pause can be attributed instead of
        // guessed at.
        internal static double LastCollect;
        internal static double LastUnload;

        // Set by a dev experiment (TorchTune) so each `perf:` window says which variant produced
        // it. Empty in an ordinary dev build; a release build has no perf ring at all.
        internal static string Tag = "";

        /// <summary>One frame. No allocation, no formatting, no Unity object access.</summary>
        public static void Frame()
        {
            // The player's first frames include the whole boot (measured: 21.5 s to the first
            // heartbeat), which is a startup cost, not frame time. Ignore them.
            if (Time.frameCount < 10) return;

            float dt = Time.unscaledDeltaTime;
            Frames[_next] = dt;
            _next = _next + 1;
            if (_next == Capacity) _next = 0;
            if (_count < Capacity) _count++;

            if (dt > SlowFrameSeconds) Slow(dt);
        }

        private static void Slow(float dt)
        {
            _slow++;
            if (_budget >= SlowLogBudget)
            {
                _suppressed++;
                return;
            }
            _budget++;
            try
            {
                BootLog.Diag("slow frame " + (dt * 1000f).ToString("0.0") + "ms" +
                            " state=" + BootHeartbeat.GameStateName() +
                            " scene='" + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + "'" +
                            " heap=" + (GC.GetTotalMemory(false) / (1024 * 1024)) + "MB" +
                            " since=" + Age(LastCollect) + " after=" + Age(LastUnload) +
                            " frame=" + Time.frameCount);
            }
            catch (Exception)
            {
                // Diagnostics must never take the game down.
            }
        }

        /// <summary>Called from the 5 s heartbeat: summarise the window and start a new one.</summary>
        public static void Window(string state)
        {
            int n = _count;
            if (n > 0)
            {
                Array.Copy(Frames, Scratch, n);
                Array.Sort(Scratch, 0, n);
                try
                {
                    BootLog.Diag("perf: n=" + n +
                                " p50=" + Ms(Percentile(Scratch, n, 0.50f)) +
                                " p95=" + Ms(Percentile(Scratch, n, 0.95f)) +
                                " p99=" + Ms(Percentile(Scratch, n, 0.99f)) +
                                " max=" + Ms(Scratch[n - 1]) +
                                " slow=" + _slow +
                                (_suppressed > 0 ? " supp=" + _suppressed : "") +
                                (Tag.Length > 0 ? " tag=" + Tag : "") +
                                " state=" + state +
                                " scene='" + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + "'" +
                                " heap=" + (GC.GetTotalMemory(false) / (1024 * 1024)) + "MB");
                }
                catch (Exception)
                {
                }
            }
            _slow = 0;
            _suppressed = 0;
            _budget = 0;
            _count = 0;
            // Restart the ring at 0: the next window copies `_count` frames from the front, so a
            // wrapped write cursor would otherwise mix a new, short window with stale samples.
            _next = 0;
        }

        /// <summary>Nearest-rank percentile over an ascending array.</summary>
        private static float Percentile(float[] sorted, int n, float p)
        {
            int rank = (int)(p * n);
            if (rank >= n) rank = n - 1;
            if (rank < 0) rank = 0;
            return sorted[rank];
        }

        private static string Ms(float seconds)
        {
            return (seconds * 1000f).ToString("0.0");
        }

        private static string Age(double when)
        {
            if (when <= 0.0) return "-";
            double age = Time.realtimeSinceStartup - when;
            if (age < 0.0) age = 0.0;
            return age.ToString("0.0") + "s";
        }

        public static int SampleCount
        {
            get { return _count; }
        }
    }
}

#endif
