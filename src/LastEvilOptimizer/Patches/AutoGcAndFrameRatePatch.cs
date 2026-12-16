using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LastEvilLib;
using UnityEngine;
using UnityEngine.Scripting;

namespace LastEvilOptimizer.Patches
{
    /// <summary>
    /// Fixes the #1 stutter source in Last Evil:
    /// LEFramework.Update() has an inverted comparison:
    ///   _registGEnv._autoGCWhenFrame_Max > (float)_lastGCFrame
    /// With GEnv defaults (_autoGCWhenFrame_Min = 30, _autoGCWhenFrame_Max = 60),
    /// frame 31 always satisfies (31 > 30 && 60 > 31) and forces a full synchronous
    /// stop-the-world GC.Collect() every 31 frames, bypassing Unity's incremental GC.
    /// Combined with vSyncCount = 0 and _frameLimit_PC = 0, fast GPUs freeze 5-10 times/sec.
    /// </summary>
    internal static class AutoGcAndFrameRatePatch
    {
        public static long BlockedAutoGcCount { get; private set; }

        private static bool _vanillaCaptured;
        private static int _vanillaVSync;
        private static int _vanillaTargetFrameRate;

        private static readonly MethodInfo GcCollectMethod =
            AccessTools.Method(typeof(GC), nameof(GC.Collect), Type.EmptyTypes);

        private static readonly MethodInfo ReplacementMethod =
            AccessTools.Method(typeof(AutoGcAndFrameRatePatch), nameof(OnFrameworkAutoGc));

        public static void OnFrameworkAutoGc()
        {
            if (!Main.Enabled || !Main.Settings.FixAutoGcEvery31Frames)
            {
                GC.Collect();
                return;
            }

            BlockedAutoGcCount++;
        }

        public static void ApplyFrameRateAndGcSettings()
        {
            if (!Main.Enabled)
            {
                return;
            }

            if (Main.Settings.EnforceIncrementalGc)
            {
                try
                {
                    if (GarbageCollector.GCMode != GarbageCollector.Mode.Enabled)
                    {
                        GarbageCollector.GCMode = GarbageCollector.Mode.Enabled;
                    }
                    if (GarbageCollector.isIncremental)
                    {
                        GarbageCollector.incrementalTimeSliceNanoseconds = 3000000UL;
                    }
                }
                catch
                {
                    // Ignore if incremental GC API is unavailable on an older runtime.
                }
            }

            if (!Main.Settings.ControlVSyncAndFrameRate)
            {
                return;
            }

            if (!_vanillaCaptured)
            {
                _vanillaVSync = QualitySettings.vSyncCount;
                _vanillaTargetFrameRate = Application.targetFrameRate;
                _vanillaCaptured = true;
            }

            int vsync = Mathf.Clamp(Main.Settings.VSyncCount, 0, 2);
            QualitySettings.vSyncCount = vsync;
            if (vsync == 0)
            {
                int fps = Main.Settings.TargetFrameRate;
                Application.targetFrameRate = fps > 0 ? fps : -1;
            }
            else
            {
                Application.targetFrameRate = -1;
            }
        }

        public static void RestoreVanillaSettings()
        {
            if (!_vanillaCaptured)
            {
                return;
            }

            QualitySettings.vSyncCount = _vanillaVSync;
            Application.targetFrameRate = _vanillaTargetFrameRate;
        }

        [HarmonyPatch(typeof(LEFramework), "Update")]
        private static class LEFramework_Update_Patch
        {
            [HarmonyTranspiler]
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                bool replaced = false;
                foreach (CodeInstruction inst in instructions)
                {
                    if (inst.opcode == OpCodes.Call && Equals(inst.operand, GcCollectMethod))
                    {
                        inst.operand = ReplacementMethod;
                        replaced = true;
                    }
                    yield return inst;
                }

                if (!replaced)
                {
                    Main.ModEntry?.Logger.Warning("[AutoGcAndFrameRatePatch] Could not locate GC.Collect() in LEFramework.Update.");
                }
            }
        }

        [HarmonyPatch(typeof(LEFramework), nameof(LEFramework.Initialize))]
        private static class LEFramework_Initialize_Patch
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                ApplyFrameRateAndGcSettings();
            }
        }

        [HarmonyPatch(typeof(LEAfxPref), nameof(LEAfxPref.RefreshQualityLevel))]
        private static class LEAfxPref_RefreshQualityLevel_Patch
        {
            [HarmonyPostfix]
            [HarmonyPriority(Priority.Low)]
            private static void Postfix()
            {
                ApplyFrameRateAndGcSettings();
            }
        }
    }
}
