using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityModManagerNet;
using LastEvilOptimizer.Patches;

namespace LastEvilOptimizer
{
    public static class Main
    {
        public static bool Enabled { get; private set; }
        public static UnityModManager.ModEntry ModEntry { get; private set; }
        public static Settings Settings { get; private set; }

        private static Harmony _harmony;
        private static readonly PerfHud _perfHud = new PerfHud();
        private static bool _sceneHookRegistered;
        private static GameObject _hudHost;

        public static bool Load(UnityModManager.ModEntry modEntry)
        {
            try
            {
                ModEntry = modEntry;
                Settings = UnityModManager.ModSettings.Load<Settings>(modEntry);
                Enabled = modEntry.Enabled;

                modEntry.OnToggle = OnToggle;
                modEntry.OnGUI = OnGUI;
                modEntry.OnSaveGUI = OnSaveGUI;
                modEntry.OnUpdate = OnUpdate;

                _harmony = new Harmony(modEntry.Info.Id);
                _harmony.PatchAll(Assembly.GetExecutingAssembly());

                if (!_sceneHookRegistered)
                {
                    SceneManager.sceneLoaded += OnSceneLoaded;
                    _sceneHookRegistered = true;
                }

                EnsureHudHost();

                if (Enabled)
                {
                    ApplyAllRuntimeSettings();
                }

                modEntry.Logger.Log("LastEvilOptimizer v" + modEntry.Info.Version + " loaded successfully.");
                return true;
            }
            catch (Exception ex)
            {
                modEntry.Logger.Error("Failed to initialize LastEvilOptimizer:\n" + ex);
                return false;
            }
        }

        private static bool OnToggle(UnityModManager.ModEntry modEntry, bool value)
        {
            Enabled = value;
            if (Enabled)
            {
                ApplyAllRuntimeSettings();
            }
            else
            {
                AutoGcAndFrameRatePatch.RestoreVanillaSettings();
                SceneRenderingPatch.RestoreModifiedObjects();
            }
            return true;
        }

        private static void OnUpdate(UnityModManager.ModEntry modEntry, float dt)
        {
            if (!Enabled)
            {
                return;
            }

            _perfHud.Update(dt);
            EnsureHudHost();
        }

        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            VertexFollowerPatch.ClearCache();
            TransformSyncerPatch.ClearCache();
            BattleUiPatch.ClearCache();
            ObiFluidAndPhysicsPatch.ClearSceneCache();

            if (!Enabled)
            {
                return;
            }

            AutoGcAndFrameRatePatch.ApplyFrameRateAndGcSettings();
            SceneRenderingPatch.OptimizeActiveScene(scene.name);
        }

        public static void ApplyAllRuntimeSettings()
        {
            AutoGcAndFrameRatePatch.ApplyFrameRateAndGcSettings();
            SceneRenderingPatch.OptimizeActiveScene(SceneManager.GetActiveScene().name);
        }

        private static void EnsureHudHost()
        {
            if (_hudHost != null)
            {
                return;
            }

            _hudHost = new GameObject("LastEvilOptimizer_HudHost");
            _hudHost.hideFlags = HideFlags.HideAndDontSave;
            UnityEngine.Object.DontDestroyOnLoad(_hudHost);
            _hudHost.AddComponent<PerfHudBehaviour>();
        }

        internal static void DrawHudOverlay()
        {
            _perfHud.OnGUI();
        }

        private static void OnSaveGUI(UnityModManager.ModEntry modEntry)
        {
            Settings.Save(modEntry);
            if (Enabled)
            {
                ApplyAllRuntimeSettings();
            }
        }

        private static void OnGUI(UnityModManager.ModEntry modEntry)
        {
            GUILayout.Label($"<b>Status:</b> FPS {_perfHud.SmoothedFps:F1} ({_perfHud.AvgFrameMs:F2} ms avg, {_perfHud.WorstFrameMs:F1} ms worst) | GC0 total: {_perfHud.GcCountTotal} ({_perfHud.GcPerSec}/s) | Blocked Auto-GC: {AutoGcAndFrameRatePatch.BlockedAutoGcCount}");

            GUILayout.Space(6f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Preset: Recommended (Keep Visuals)", GUILayout.ExpandWidth(false)))
            {
                Settings.ApplyRecommendedPreset();
                ApplyAllRuntimeSettings();
            }
            if (GUILayout.Button("Preset: Ultra Performance", GUILayout.ExpandWidth(false)))
            {
                Settings.ApplyUltraPerformancePreset();
                ApplyAllRuntimeSettings();
            }
            if (GUILayout.Button("Preset: Code Fixes Only (Zero Visual Changes)", GUILayout.ExpandWidth(false)))
            {
                Settings.ApplySafeCodeFixesOnlyPreset();
                ApplyAllRuntimeSettings();
            }
            if (GUILayout.Button("Re-Apply Now", GUILayout.ExpandWidth(false)))
            {
                ApplyAllRuntimeSettings();
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(8f);
            GUILayout.Label("<b>1. Garbage Collection & Frame Pacing (Biggest Stutter Fix)</b>");
            Settings.FixAutoGcEvery31Frames = GUILayout.Toggle(Settings.FixAutoGcEvery31Frames, " Fix inverted auto-GC bug (stops forced GC.Collect() every 31 frames in LEFramework.Update)");
            Settings.EnforceIncrementalGc = GUILayout.Toggle(Settings.EnforceIncrementalGc, " Keep Unity Incremental GC active (3 ms time slice)");
            Settings.ControlVSyncAndFrameRate = GUILayout.Toggle(Settings.ControlVSyncAndFrameRate, " Manage VSync & FPS Cap (disable if you prefer GameOptionsMod FPS control)");
            if (Settings.ControlVSyncAndFrameRate)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Space(20f);
                GUILayout.Label("VSync:", GUILayout.ExpandWidth(false));
                if (GUILayout.Toggle(Settings.VSyncCount == 0, "Off", GUILayout.ExpandWidth(false))) Settings.VSyncCount = 0;
                if (GUILayout.Toggle(Settings.VSyncCount == 1, "On (Monitor Hz)", GUILayout.ExpandWidth(false))) Settings.VSyncCount = 1;
                if (GUILayout.Toggle(Settings.VSyncCount == 2, "Half Refresh", GUILayout.ExpandWidth(false))) Settings.VSyncCount = 2;
                GUILayout.EndHorizontal();

                if (Settings.VSyncCount == 0)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Space(20f);
                    GUILayout.Label($"Target FPS (0 = Uncapped): {Settings.TargetFrameRate}", GUILayout.Width(210f));
                    Settings.TargetFrameRate = Mathf.RoundToInt(GUILayout.HorizontalSlider(Settings.TargetFrameRate, 0f, 240f, GUILayout.Width(200f)));
                    if (GUILayout.Button("60", GUILayout.Width(36f))) Settings.TargetFrameRate = 60;
                    if (GUILayout.Button("120", GUILayout.Width(40f))) Settings.TargetFrameRate = 120;
                    if (GUILayout.Button("144", GUILayout.Width(40f))) Settings.TargetFrameRate = 144;
                    if (GUILayout.Button("165", GUILayout.Width(40f))) Settings.TargetFrameRate = 165;
                    GUILayout.EndHorizontal();
                }
            }

            GUILayout.Space(6f);
            GUILayout.Label("<b>2. Character Mesh & Outfit CPU Fixes</b>");
            Settings.OptimizeVertexFollower = GUILayout.Toggle(Settings.OptimizeVertexFollower, " Optimize LEVertexFollower (exact 2-vertex skinning instead of 38,267-vert BakeMesh + 459KB alloc/frame)");
            Settings.CacheObjectTransformSyncer = GUILayout.Toggle(Settings.CacheObjectTransformSyncer, " Cache ObjectTransformSyncer bone lookups (stops per-bone GetComponent every LateUpdate)");

            GUILayout.Space(6f);
            GUILayout.Label("<b>3. Battle UI & Canvas Rebuild Fixes</b>");
            Settings.FixNicerOutlineDirtySpam = GUILayout.Toggle(Settings.FixNicerOutlineDirtySpam, " Fix NicerOutline.effectColor missing equality check (stops full Battle Canvas rebuild every frame)");
            Settings.GuardRedundantUiSetters = GUILayout.Toggle(Settings.GuardRedundantUiSetters, " Skip redundant UIUtils.SafeSetText / Color / Sprite calls");
            Settings.OptimizeBattleHandUpdates = GUILayout.Toggle(Settings.OptimizeBattleHandUpdates, " Dirty-check BattleFramework.UpdateHandCards (stops re-parsing every card description every frame)");
            Settings.CacheBattleSceneLookupsAndDecals = GUILayout.Toggle(Settings.CacheBattleSceneLookupsAndDecals, " Cache BattleFramework scene path lookups & ImageTable body decal lookups");

            GUILayout.Space(6f);
            GUILayout.Label("<b>4. Windows Input / HID Stall Fix</b>");
            Settings.ThrottleJoystickPolling = GUILayout.Toggle(Settings.ThrottleJoystickPolling, " Throttle Input.GetJoystickNames() (prevents Windows DirectInput/HID stalls every frame)");
            if (Settings.ThrottleJoystickPolling)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Space(20f);
                Settings.DisableJoystickPollingCompletely = GUILayout.Toggle(Settings.DisableJoystickPollingCompletely, " Disable joystick polling completely (best for Keyboard + Mouse)", GUILayout.ExpandWidth(false));
                GUILayout.EndHorizontal();
            }

            GUILayout.Space(6f);
            GUILayout.Label("<b>5. Obi Fluid & Physics Optimizations</b>");
            Settings.SkipIdleObiFluidRendering = GUILayout.Toggle(Settings.SkipIdleObiFluidRendering, " Skip ObiFluidRenderer 7-RenderTexture full-screen pass when 0 fluid particles exist");
            Settings.SkipIdleObiParticleMeshes = GUILayout.Toggle(Settings.SkipIdleObiParticleMeshes, " Skip ObiParticleRenderer per-camera mesh rebuild when 0 fluid particles exist");
            Settings.SkipIdleLiquidObiSolver = GUILayout.Toggle(Settings.SkipIdleLiquidObiSolver, " Skip idle liquid ObiSolver simulation when all emitters are inactive");
            Settings.DeduplicateObiColliderUpdates = GUILayout.Toggle(Settings.DeduplicateObiColliderUpdates, " Deduplicate ObiSolver.UpdateColliders() to once per FixedUpdate (big win in Prison/Multi-solver scenes)");
            Settings.OptimizeObiSkinMeshCollider = GUILayout.Toggle(Settings.OptimizeObiSkinMeshCollider, " Skip ObiSkinMeshCollider PhysX/Oni recooking when no fluid is active (and throttle when active)");
            if (Settings.OptimizeObiSkinMeshCollider)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Space(20f);
                GUILayout.Label($"Active fluid collider update interval: every {Settings.ObiSkinMeshColliderUpdateInterval} FixedUpdate(s)", GUILayout.Width(320f));
                Settings.ObiSkinMeshColliderUpdateInterval = Mathf.RoundToInt(GUILayout.HorizontalSlider(Settings.ObiSkinMeshColliderUpdateInterval, 1f, 4f, GUILayout.Width(120f)));
                GUILayout.EndHorizontal();
            }

            GUILayout.Space(6f);
            GUILayout.Label("<b>6. Scene, Lighting, Water & Post-Processing</b>");
            Settings.DisableIdleUserReporting = GUILayout.Toggle(Settings.DisableIdleUserReporting, " Disable idle Unity UserReporting background profiler coroutine (Prison / Escape scenes)");
            Settings.CacheDynamicDof = GUILayout.Toggle(Settings.CacheDynamicDof, " Cache DepthOfField lookups in LEPPDynamicDOF & GameCamera");
            Settings.OptimizeNgssShadows = GUILayout.Toggle(Settings.OptimizeNgssShadows, " Optimize NGSS shadows on Customization screen (stops per-frame uniform spam & trims samples)");
            Settings.CapRealtimeShadowPointLights = GUILayout.Toggle(Settings.CapRealtimeShadowPointLights, " Cap real-time cubemap shadow-casting Point Lights per scene (lights stay lit, shadows capped)");
            if (Settings.CapRealtimeShadowPointLights)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Space(20f);
                GUILayout.Label($"Max shadow-casting Point Lights: {Settings.MaxShadowPointLights}", GUILayout.Width(240f));
                Settings.MaxShadowPointLights = Mathf.RoundToInt(GUILayout.HorizontalSlider(Settings.MaxShadowPointLights, 0f, 4f, GUILayout.Width(140f)));
                GUILayout.EndHorizontal();
            }

            GUILayout.BeginHorizontal();
            GUILayout.Label("Sewer Water Mode:", GUILayout.ExpandWidth(false));
            if (GUILayout.Toggle(Settings.WaterModeOverride == WaterQualityOverride.KeepVanilla, "Vanilla (Refractive, 2 extra cameras)", GUILayout.ExpandWidth(false)))
                Settings.WaterModeOverride = WaterQualityOverride.KeepVanilla;
            if (GUILayout.Toggle(Settings.WaterModeOverride == WaterQualityOverride.Reflective, "Reflective (1 camera)", GUILayout.ExpandWidth(false)))
                Settings.WaterModeOverride = WaterQualityOverride.Reflective;
            if (GUILayout.Toggle(Settings.WaterModeOverride == WaterQualityOverride.Simple, "Simple (0 extra cameras)", GUILayout.ExpandWidth(false)))
                Settings.WaterModeOverride = WaterQualityOverride.Simple;
            GUILayout.EndHorizontal();

            GUILayout.Space(6f);
            Settings.ShowPerformanceHud = GUILayout.Toggle(Settings.ShowPerformanceHud, " Show Live Performance HUD overlay (Hotkey: F9)");
        }

        private sealed class PerfHudBehaviour : MonoBehaviour
        {
            private void OnGUI()
            {
                DrawHudOverlay();
            }
        }
    }
}
