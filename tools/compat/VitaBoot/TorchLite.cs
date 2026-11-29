// Torch flicker cost control.
//
// `Torch.Update` calls `tk2dBaseSprite.set_color` on three sprites per torch every frame
// (TorchLight, BrightTorch, optional Background). Each call with a changed colour uploads a
// dynamic mesh's colours, and on device eight lit torches cost ~7.5 ms/frame — far more than
// their ~20 live particles. The flicker is a sine wave; the uploads are the cost.
//
// The clean fix is to stop the colour from changing at all: zero the flicker speeds and
// amplitudes once after each scene loads. Torch.Update still runs (enkindle timer, activation
// flags, scale) but `tk2dBaseSprite.set_color` takes its existing equality early-out, so the
// meshes are not uploaded again. Zeroing amplitudes, not InnerIntensity, keeps the torch's
// base brightness/colour; it simply stops moving.
//
// This deliberately does not patch Torch.Update's IL: a mid-method guard/ret made the 2018.2
// IL2CPP converter crash while converting the game assembly.

using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace MS.Vita
{
    public static class TorchLite
    {
        // Flicker speeds and amplitudes. InnerIntensity is base brightness, not flicker, and is
        // left alone. Zeroing both the sine arguments and the amplitudes makes every colour
        // term constant.
        private static readonly string[] FlickerFields =
        {
            "SpeedMultiplier",
            "InnerSpeedMultiplier",
            "SizeFlickerRange",
            "FlickerSpeedRate",
            "FlickerSpeedRange",
            "AlphaFlickerRange",
            "BackgroundFlickerRange",
        };

        private static readonly HashSet<int> _applied = new HashSet<int>();
        private static Type _torchType;
        private static FieldInfo[] _fields;
        private static int _applyUntilFrame = -1;

        /// <summary>Apply the flicker cutoff after the new scene's components have started.</summary>
        public static void OnSceneLoaded()
        {
            // sceneLoaded fires after Awake but before Start; apply for the next LateUpdate too.
            _applyUntilFrame = Time.frameCount + 2;
            _applied.Clear();
        }

        public static void LateTick()
        {
            if (Time.frameCount > _applyUntilFrame) return;
            try
            {
                if (_torchType == null) _torchType = BootHeartbeat.FindType("Torch");
                if (_torchType == null) return;
                if (_fields == null) ResolveFields();

                UnityEngine.Object[] torches = UnityEngine.Object.FindObjectsOfType(_torchType);
                int appliedNow = 0;
                for (int i = 0; i < torches.Length; i++)
                {
                    Component torch = torches[i] as Component;
                    if (torch == null) continue;
                    int id = torch.GetInstanceID();
                    if (_applied.Contains(id)) continue;
                    _applied.Add(id);
                    appliedNow++;
                    for (int f = 0; f < _fields.Length; f++)
                    {
                        if (_fields[f] != null) _fields[f].SetValue(torch, 0f);
                    }
                }
#if MS_DEV_PROFILE
                if (appliedNow > 0)
                    BootLog.Diag("torch: flicker disabled n=" + appliedNow +
                                 " fields=" + _fields.Length);
#endif
            }
            catch (Exception)
            {
                // A missing field must not take down scene loading; the next scene retries.
            }
        }

        private static void ResolveFields()
        {
            var found = new List<FieldInfo>();
            for (int i = 0; i < FlickerFields.Length; i++)
            {
                FieldInfo field = _torchType.GetField(
                    FlickerFields[i], BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (field != null && field.FieldType == typeof(float)) found.Add(field);
            }
            _fields = found.ToArray();
        }
    }
}
