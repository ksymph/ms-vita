// Production dark-room lighting throttle.
//
// `DarkRoomLightManager.Update` is a full CPU lighting pass: it clears a 21x35 colour map, runs
// LightenArea once per lit torch (up to 2*TorchMaxDistance+1 tiles square), walks every
// LightAffectedObject for every light, writes the tile colour channel, then asks tk2d to rebuild
// dirty colour chunks. It runs every frame even though the result is a soft light map.
//
// Running it on every fourth frame is visually indistinguishable on device and cuts the pass's
// cost by 4x. The manager has no OnDisable/OnEnable side effects, so toggling `enabled` is safe.
// We enable it in LateUpdate so its Update executes on the following frame, then hold it off for
// the next three; the component therefore runs exactly once per four frames regardless of script
// execution order.
//
// Dev experiments (TorchTune) can override the period or hold it off entirely; the defaults are
// the production behaviour.

using System;
using System.Collections.Generic;
using UnityEngine;

namespace MS.Vita
{
    internal static class DarkRoomLite
    {
        private const int DefaultThrottle = 4;

        private static readonly List<Behaviour> Managers = new List<Behaviour>();
        private static readonly List<bool> Original = new List<bool>();

        private static Type _type;
        private static bool _searched;
        private static float _nextFind;
        private static int _frame;

        internal static int Throttle = DefaultThrottle;
        internal static bool Disabled;

        internal static int Count
        {
            get { return Managers.Count; }
        }

        internal static void OnSceneLoaded()
        {
            // Keep the live list while the new scene settles: a persistent manager may be in it,
            // and stale entries are null-checked. Refresh shortly after the load completes.
            _searched = false;
            _nextFind = Time.unscaledTime + 0.5f;
        }

        internal static void LateTick()
        {
            _frame++;

            if (!_searched)
            {
                if (Time.unscaledTime < _nextFind) return;
                Find();
            }
            if (Managers.Count == 0) return;

            int period = Throttle < 1 ? 1 : Throttle;
            bool run = !Disabled && (_frame % period) == 0;
            for (int i = 0; i < Managers.Count; i++)
            {
                Behaviour manager = Managers[i];
                if (manager == null) continue;
                manager.enabled = Original[i] && run;
            }
        }

        internal static void SetThrottle(bool disabled, int period)
        {
            Disabled = disabled;
            Throttle = period < 1 ? 1 : period;
        }

        private static void Find()
        {
            _searched = true;
            if (_type == null) _type = BootHeartbeat.FindType("DarkRoomLightManager");
            if (_type == null) return;

            UnityEngine.Object[] found = UnityEngine.Object.FindObjectsOfType(_type);
            Managers.Clear();
            Original.Clear();
            for (int i = 0; i < found.Length; i++)
            {
                Behaviour manager = found[i] as Behaviour;
                if (manager == null) continue;
                Managers.Add(manager);
                Original.Add(manager.enabled);
            }
            if (Managers.Count > 0)
                BootLog.Diag("darkroom: throttle " + Throttle + "x managers=" + Managers.Count);
        }
    }
}
