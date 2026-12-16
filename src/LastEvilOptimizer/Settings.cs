using System;
using UnityModManagerNet;

namespace LastEvilOptimizer
{
    public enum WaterQualityOverride
    {
        KeepVanilla = 0,
        Reflective = 1,
        Simple = 2
    }

    public class Settings : UnityModManager.ModSettings
    {
        // 1. Auto-GC bug fix & frame pacing
        public bool FixAutoGcEvery31Frames = true;
        public bool EnforceIncrementalGc = true;
        public bool ControlVSyncAndFrameRate = true;
        public int VSyncCount = 1; // 0 = Off, 1 = Every VBlank (recommended), 2 = Half refresh
        public int TargetFrameRate = 0; // Used when VSyncCount == 0 (0 = Unlimited, e.g. 60/120/144/165)

        // 2. Character vertex follower (38K-vert CPU BakeMesh fix)
        public bool OptimizeVertexFollower = true;

        // 3. Battle UI & Canvas rebuild fixes
        public bool FixNicerOutlineDirtySpam = true;
        public bool GuardRedundantUiSetters = true;
        public bool OptimizeBattleHandUpdates = true;
        public bool CacheBattleSceneLookupsAndDecals = true;

        // 4. Windows HID / Joystick polling stall fix
        public bool ThrottleJoystickPolling = true;
        public bool DisableJoystickPollingCompletely = false;
        public float JoystickPollIntervalSeconds = 2.5f;

        // 5. Obi fluid & physics optimizations
        public bool SkipIdleObiFluidRendering = true;
        public bool SkipIdleObiParticleMeshes = true;
        public bool SkipIdleLiquidObiSolver = true;
        public bool DeduplicateObiColliderUpdates = true;
        public bool OptimizeObiSkinMeshCollider = true;
        public int ObiSkinMeshColliderUpdateInterval = 2; // When fluid IS active: 1 = 50Hz, 2 = 25Hz, 3 = 16.7Hz

        // 6. Outfit skeleton transform syncer cache
        public bool CacheObjectTransformSyncer = true;

        // 7. Scene, lighting, water, and post-processing optimizations
        public bool DisableIdleUserReporting = true;
        public bool CacheDynamicDof = true;
        public bool OptimizeNgssShadows = true;
        public bool CapRealtimeShadowPointLights = true;
        public int MaxShadowPointLights = 2; // Keeps brightest/closest N point lights with shadows; excess stay lit without cubemap shadows
        public WaterQualityOverride WaterModeOverride = WaterQualityOverride.Reflective;

        // 8. Diagnostics HUD
        public bool ShowPerformanceHud = false;

        public override void Save(UnityModManager.ModEntry modEntry)
        {
            Save(this, modEntry);
        }

        public void ApplyRecommendedPreset()
        {
            FixAutoGcEvery31Frames = true;
            EnforceIncrementalGc = true;
            ControlVSyncAndFrameRate = true;
            VSyncCount = 1;
            TargetFrameRate = 0;

            OptimizeVertexFollower = true;
            FixNicerOutlineDirtySpam = true;
            GuardRedundantUiSetters = true;
            OptimizeBattleHandUpdates = true;
            CacheBattleSceneLookupsAndDecals = true;

            ThrottleJoystickPolling = true;
            DisableJoystickPollingCompletely = false;
            JoystickPollIntervalSeconds = 2.5f;

            SkipIdleObiFluidRendering = true;
            SkipIdleObiParticleMeshes = true;
            SkipIdleLiquidObiSolver = true;
            DeduplicateObiColliderUpdates = true;
            OptimizeObiSkinMeshCollider = true;
            ObiSkinMeshColliderUpdateInterval = 2;

            CacheObjectTransformSyncer = true;
            DisableIdleUserReporting = true;
            CacheDynamicDof = true;
            OptimizeNgssShadows = true;
            CapRealtimeShadowPointLights = true;
            MaxShadowPointLights = 2;
            WaterModeOverride = WaterQualityOverride.Reflective;
        }

        public void ApplyUltraPerformancePreset()
        {
            ApplyRecommendedPreset();
            DisableJoystickPollingCompletely = true;
            ObiSkinMeshColliderUpdateInterval = 3;
            MaxShadowPointLights = 1;
            WaterModeOverride = WaterQualityOverride.Simple;
        }

        public void ApplySafeCodeFixesOnlyPreset()
        {
            ApplyRecommendedPreset();
            CapRealtimeShadowPointLights = false;
            WaterModeOverride = WaterQualityOverride.KeepVanilla;
            OptimizeNgssShadows = false;
            ObiSkinMeshColliderUpdateInterval = 1;
        }
    }
}
