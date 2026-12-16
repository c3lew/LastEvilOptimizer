using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering.PostProcessing;
using UnityStandardAssets.Water;

namespace LastEvilOptimizer.Patches
{
    /// <summary>
    /// Optimizes scene-level rendering bottlenecks while preserving gameplay and visual clarity:
    /// 1. Disables idle Unity UserReportingScript background profiler coroutine (Prison/Escape scenes)
    ///    unless the bug-report hotkey (Shift+Alt+B) is pressed or a report is active.
    /// 2. Caches DepthOfField setting lookups in LEPPDynamicDOF &amp; GameCamera.
    /// 3. Caps excessive real-time cubemap shadow-casting Point Lights per scene/stage (e.g.
    ///    deepplace_toturechamber's 7 soft-shadow point lights = 42 shadow passes/frame). Lights
    ///    stay illuminated; only excess cubemap shadow passes are disabled.
    /// 4. Optionally downgrades UnityStandardAssets.Water Refractive mode (2 extra full-scene cameras)
    ///    to Reflective (1 camera) or Simple (0 extra cameras).
    /// 5. Stops NGSS_Directional from setting 20 global shader uniforms every frame on the
    ///    customization screen and trims excessive NGSS sampling counts.
    /// </summary>
    internal static class SceneRenderingPatch
    {
        private static readonly AccessTools.FieldRef<UserReportingScript, bool> IsCreatingReportRef =
            AccessTools.FieldRefAccess<UserReportingScript, bool>("isCreatingUserReport");

        private static readonly AccessTools.FieldRef<UserReportingScript, bool> IsSubmittingReportRef =
            AccessTools.FieldRefAccess<UserReportingScript, bool>("isSubmitting");

        private static readonly AccessTools.FieldRef<LEPPDynamicDOF, PostProcessVolume> DofVolumeRef =
            AccessTools.FieldRefAccess<LEPPDynamicDOF, PostProcessVolume>("_ppVolume");

        private static readonly AccessTools.FieldRef<LEPPDynamicDOF, PostProcessProfile> DofProfileRef =
            AccessTools.FieldRefAccess<LEPPDynamicDOF, PostProcessProfile>("_ppProfile");

        private static readonly AccessTools.FieldRef<GameCamera, PostProcessProfile> GameCamProfileRef =
            AccessTools.FieldRefAccess<GameCamera, PostProcessProfile>("_ppProfile");

        private static readonly Dictionary<int, DepthOfField> DofByProfileId = new Dictionary<int, DepthOfField>(16);
        private static readonly Dictionary<int, float> LastDofDistanceById = new Dictionary<int, float>(16);
        private static readonly Dictionary<int, float> LastApertureByCamId = new Dictionary<int, float>(8);
        private static readonly Dictionary<int, float> LastFocalByCamId = new Dictionary<int, float>(8);

        private static readonly Dictionary<Light, LightShadows> OriginalLightShadows = new Dictionary<Light, LightShadows>();
        private static readonly Dictionary<Water, Water.WaterMode> OriginalWaterModes = new Dictionary<Water, Water.WaterMode>();
        private static readonly Dictionary<NGSS_Directional, (bool noUpdate, int test, int filter)> OriginalNgssDir =
            new Dictionary<NGSS_Directional, (bool, int, int)>();
        private static readonly Dictionary<NGSS_FrustumShadows, (int samples, bool fastBlur)> OriginalNgssFrustum =
            new Dictionary<NGSS_FrustumShadows, (int, bool)>();

        private static DepthOfField GetCachedDof(PostProcessProfile profile)
        {
            if (profile == null) return null;
            int id = profile.GetInstanceID();
            if (!DofByProfileId.TryGetValue(id, out DepthOfField dof))
            {
                profile.TryGetSettings(out dof);
                DofByProfileId[id] = dof;
            }
            return dof;
        }

        public static void OptimizeActiveScene(string sceneName)
        {
            PruneDestroyedEntries();
            DofByProfileId.Clear();
            LastDofDistanceById.Clear();
            LastApertureByCamId.Clear();
            LastFocalByCamId.Clear();

            if (!Main.Enabled)
            {
                return;
            }

            OptimizeShadowPointLights();
            OptimizeWaterComponents();
            OptimizeNgssComponents();
        }

        public static void RestoreModifiedObjects()
        {
            foreach (var kv in OriginalLightShadows)
            {
                if (kv.Key != null) kv.Key.shadows = kv.Value;
            }
            OriginalLightShadows.Clear();

            foreach (var kv in OriginalWaterModes)
            {
                if (kv.Key != null) kv.Key.waterMode = kv.Value;
            }
            OriginalWaterModes.Clear();

            foreach (var kv in OriginalNgssDir)
            {
                if (kv.Key != null)
                {
                    kv.Key.NGSS_NO_UPDATE_ON_PLAY = kv.Value.noUpdate;
                    kv.Key.NGSS_SAMPLING_TEST = kv.Value.test;
                    kv.Key.NGSS_SAMPLING_FILTER = kv.Value.filter;
                }
            }
            OriginalNgssDir.Clear();

            foreach (var kv in OriginalNgssFrustum)
            {
                if (kv.Key != null)
                {
                    kv.Key.m_raySamples = kv.Value.samples;
                    kv.Key.m_fastBlur = kv.Value.fastBlur;
                }
            }
            OriginalNgssFrustum.Clear();
        }

        private static void PruneDestroyedEntries()
        {
            RemoveNullKeys(OriginalLightShadows);
            RemoveNullKeys(OriginalWaterModes);
            RemoveNullKeys(OriginalNgssDir);
            RemoveNullKeys(OriginalNgssFrustum);
        }

        private static void RemoveNullKeys<TKey, TVal>(Dictionary<TKey, TVal> dict) where TKey : UnityEngine.Object
        {
            if (dict.Count == 0) return;
            List<TKey> dead = null;
            foreach (var key in dict.Keys)
            {
                if (key == null)
                {
                    if (dead == null) dead = new List<TKey>();
                    dead.Add(key);
                }
            }
            if (dead != null)
            {
                for (int i = 0; i < dead.Count; i++) dict.Remove(dead[i]);
            }
        }

        private static void OptimizeShadowPointLights()
        {
            foreach (var kv in OriginalLightShadows)
            {
                if (kv.Key != null) kv.Key.shadows = kv.Value;
            }

            if (!Main.Settings.CapRealtimeShadowPointLights)
            {
                return;
            }

            Light[] allLights = UnityEngine.Object.FindObjectsOfType<Light>();
            var shadowPointLights = new List<Light>(16);

            for (int i = 0; i < allLights.Length; i++)
            {
                Light light = allLights[i];
                if (light == null || !light.isActiveAndEnabled) continue;
                if (light.type == LightType.Point && light.shadows != LightShadows.None)
                {
                    shadowPointLights.Add(light);
                }
            }

            int maxAllowed = Mathf.Max(0, Main.Settings.MaxShadowPointLights);
            if (shadowPointLights.Count <= maxAllowed)
            {
                return;
            }

            shadowPointLights.Sort((a, b) => (b.intensity * b.range).CompareTo(a.intensity * a.range));

            for (int i = maxAllowed; i < shadowPointLights.Count; i++)
            {
                Light light = shadowPointLights[i];
                if (!OriginalLightShadows.ContainsKey(light))
                {
                    OriginalLightShadows[light] = light.shadows;
                }
                light.shadows = LightShadows.None;
            }
        }

        private static void OptimizeWaterComponents()
        {
            foreach (var kv in OriginalWaterModes)
            {
                if (kv.Key != null) kv.Key.waterMode = kv.Value;
            }

            if (Main.Settings.WaterModeOverride == WaterQualityOverride.KeepVanilla)
            {
                return;
            }

            Water.WaterMode targetMode = Main.Settings.WaterModeOverride == WaterQualityOverride.Simple
                ? Water.WaterMode.Simple
                : Water.WaterMode.Reflective;

            Water[] waters = UnityEngine.Object.FindObjectsOfType<Water>();
            for (int i = 0; i < waters.Length; i++)
            {
                Water w = waters[i];
                if (w == null) continue;
                if (!OriginalWaterModes.ContainsKey(w))
                {
                    OriginalWaterModes[w] = w.waterMode;
                }
                if (w.waterMode > targetMode)
                {
                    w.waterMode = targetMode;
                }
            }
        }

        private static void OptimizeNgssComponents()
        {
            foreach (var kv in OriginalNgssDir)
            {
                if (kv.Key != null)
                {
                    kv.Key.NGSS_NO_UPDATE_ON_PLAY = kv.Value.noUpdate;
                    kv.Key.NGSS_SAMPLING_TEST = kv.Value.test;
                    kv.Key.NGSS_SAMPLING_FILTER = kv.Value.filter;
                }
            }
            foreach (var kv in OriginalNgssFrustum)
            {
                if (kv.Key != null)
                {
                    kv.Key.m_raySamples = kv.Value.samples;
                    kv.Key.m_fastBlur = kv.Value.fastBlur;
                }
            }

            if (!Main.Settings.OptimizeNgssShadows)
            {
                return;
            }

            NGSS_Directional[] ngssDirs = UnityEngine.Object.FindObjectsOfType<NGSS_Directional>();
            for (int i = 0; i < ngssDirs.Length; i++)
            {
                NGSS_Directional n = ngssDirs[i];
                if (n == null) continue;
                if (!OriginalNgssDir.ContainsKey(n))
                {
                    OriginalNgssDir[n] = (n.NGSS_NO_UPDATE_ON_PLAY, n.NGSS_SAMPLING_TEST, n.NGSS_SAMPLING_FILTER);
                }
                n.NGSS_NO_UPDATE_ON_PLAY = true;
                if (n.NGSS_SAMPLING_FILTER > 24) n.NGSS_SAMPLING_FILTER = 24;
                if (n.NGSS_SAMPLING_TEST > 12) n.NGSS_SAMPLING_TEST = 12;
            }

            NGSS_FrustumShadows[] ngssFrustums = UnityEngine.Object.FindObjectsOfType<NGSS_FrustumShadows>();
            for (int i = 0; i < ngssFrustums.Length; i++)
            {
                NGSS_FrustumShadows f = ngssFrustums[i];
                if (f == null) continue;
                if (!OriginalNgssFrustum.ContainsKey(f))
                {
                    OriginalNgssFrustum[f] = (f.m_raySamples, f.m_fastBlur);
                }
                if (f.m_raySamples > 24) f.m_raySamples = 24;
                f.m_fastBlur = true;
            }
        }

        [HarmonyPatch(typeof(BattleFramework), nameof(BattleFramework.Set))]
        private static class BattleFramework_Set_Patch
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                BattleUiPatch.ClearCache();
                if (!Main.Enabled) return;
                OptimizeShadowPointLights();
                OptimizeWaterComponents();
            }
        }

        [HarmonyPatch(typeof(UserReportingScript), "Update")]
        private static class UserReportingScript_Update_Patch
        {
            [HarmonyPrefix]
            private static bool Prefix(UserReportingScript __instance)
            {
                if (!Main.Enabled || !Main.Settings.DisableIdleUserReporting)
                {
                    return true;
                }

                bool hotkeyPressed = __instance.IsHotkeyEnabled &&
                    Input.GetKey(KeyCode.LeftShift) &&
                    Input.GetKey(KeyCode.LeftAlt) &&
                    Input.GetKeyDown(KeyCode.B);

                if (hotkeyPressed ||
                    IsCreatingReportRef(__instance) ||
                    IsSubmittingReportRef(__instance) ||
                    __instance.CurrentUserReport != null)
                {
                    return true;
                }

                return false;
            }
        }

        [HarmonyPatch(typeof(LEPPDynamicDOF), "Update")]
        private static class LEPPDynamicDOF_Update_Patch
        {
            [HarmonyPrefix]
            private static bool Prefix(LEPPDynamicDOF __instance)
            {
                if (!Main.Enabled || !Main.Settings.CacheDynamicDof)
                {
                    return true;
                }

                PostProcessVolume vol = DofVolumeRef(__instance);
                PostProcessProfile prof = DofProfileRef(__instance);
                if (vol == null || prof == null)
                {
                    return false;
                }

                DepthOfField dof = GetCachedDof(prof);
                if (dof == null || !dof.enabled.value)
                {
                    return false;
                }

                float dist = Vector3.Distance(vol.transform.position, __instance.transform.position);
                int id = __instance.GetInstanceID();
                if (!LastDofDistanceById.TryGetValue(id, out float prev) || Mathf.Abs(dist - prev) > 0.005f)
                {
                    LastDofDistanceById[id] = dist;
                    dof.focusDistance.overrideState = true;
                    dof.focusDistance.Override(dist);
                }
                return false;
            }
        }

        [HarmonyPatch(typeof(GameCamera), nameof(GameCamera.SetDofAperture))]
        private static class GameCamera_SetDofAperture_Patch
        {
            [HarmonyPrefix]
            private static bool Prefix(GameCamera __instance, float fValue)
            {
                if (!Main.Enabled || !Main.Settings.CacheDynamicDof)
                {
                    return true;
                }

                DepthOfField dof = GetCachedDof(GameCamProfileRef(__instance));
                if (dof == null) return false;

                int id = __instance.GetInstanceID();
                if (!LastApertureByCamId.TryGetValue(id, out float prev) || Mathf.Abs(fValue - prev) > 0.005f)
                {
                    LastApertureByCamId[id] = fValue;
                    dof.aperture.overrideState = true;
                    dof.aperture.Override(fValue);
                }
                return false;
            }
        }

        [HarmonyPatch(typeof(GameCamera), nameof(GameCamera.SetDofFocalLength))]
        private static class GameCamera_SetDofFocalLength_Patch
        {
            [HarmonyPrefix]
            private static bool Prefix(GameCamera __instance, float fValue)
            {
                if (!Main.Enabled || !Main.Settings.CacheDynamicDof)
                {
                    return true;
                }

                DepthOfField dof = GetCachedDof(GameCamProfileRef(__instance));
                if (dof == null) return false;

                int id = __instance.GetInstanceID();
                if (!LastFocalByCamId.TryGetValue(id, out float prev) || Mathf.Abs(fValue - prev) > 0.005f)
                {
                    LastFocalByCamId[id] = fValue;
                    dof.focalLength.overrideState = true;
                    dof.focalLength.Override(fValue);
                }
                return false;
            }
        }
    }
}
