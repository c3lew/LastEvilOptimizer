using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LastEvilLib;
using UnityEngine;

namespace LastEvilOptimizer.Patches
{
    /// <summary>
    /// Replaces per-frame Input.GetJoystickNames() in LEInputManager.Tick().
    /// On Windows with Unity 2019.4, calling Input.GetJoystickNames() every frame enumerates
    /// DirectInput/HID devices and allocates a string[], causing multi-ms stalls especially
    /// when RGB/gaming peripheral HID drivers (e.g. Razer Chroma) are installed.
    /// </summary>
    internal static class InputJoystickPatch
    {
        private static readonly string[] EmptyNames = new string[0];
        private static string[] _cachedNames = EmptyNames;
        private static float _nextPollTime = -10f;

        private static readonly MethodInfo OriginalMethod =
            AccessTools.Method(typeof(Input), nameof(Input.GetJoystickNames), Type.EmptyTypes);

        private static readonly MethodInfo ReplacementMethod =
            AccessTools.Method(typeof(InputJoystickPatch), nameof(GetCachedJoystickNames));

        public static string[] GetCachedJoystickNames()
        {
            if (!Main.Enabled || !Main.Settings.ThrottleJoystickPolling)
            {
                return Input.GetJoystickNames();
            }

            if (Main.Settings.DisableJoystickPollingCompletely)
            {
                return EmptyNames;
            }

            float now = Time.unscaledTime;
            if (now >= _nextPollTime)
            {
                float interval = Mathf.Max(0.5f, Main.Settings.JoystickPollIntervalSeconds);
                _nextPollTime = now + interval;
                _cachedNames = Input.GetJoystickNames() ?? EmptyNames;
            }

            return _cachedNames;
        }

        [HarmonyPatch(typeof(LEInputManager), nameof(LEInputManager.Tick))]
        private static class LEInputManager_Tick_Patch
        {
            [HarmonyTranspiler]
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                bool replaced = false;
                foreach (CodeInstruction inst in instructions)
                {
                    if (inst.opcode == OpCodes.Call && Equals(inst.operand, OriginalMethod))
                    {
                        inst.operand = ReplacementMethod;
                        replaced = true;
                    }
                    yield return inst;
                }

                if (!replaced)
                {
                    Main.ModEntry?.Logger.Warning("[InputJoystickPatch] Could not locate Input.GetJoystickNames() in LEInputManager.Tick.");
                }
            }
        }
    }
}
