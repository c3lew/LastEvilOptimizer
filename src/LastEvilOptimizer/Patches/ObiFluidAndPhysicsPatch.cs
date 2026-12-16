using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LastEvilLib;
using Obi;
using UnityEngine;
using UnityEngine.Rendering;

namespace LastEvilOptimizer.Patches
{
    /// <summary>
    /// Optimizes Obi fluid rendering and physics with zero visual loss:
    /// 1. Skips ObiBaseFluidRenderer.OnPreRender() (7 temporary RTs + full-screen blit + curvature
    ///    flow blur + normal reconstruction) whenever 0 fluid particles are active.
    /// 2. Skips ObiParticleRenderer.ScenePreCull() when emitter has 0 active particles, and
    ///    deduplicates per-camera rebuilds to once per rendered frame when active.
    /// 3. Skips idle liquid ObiSolver.SimulateStep() (properly calling WaitForAllSolvers() so
    ///    ObiArbiter never stalls other solvers) when all attached emitters are off & empty.
    /// 4. Deduplicates ObiSolver.UpdateColliders() to run once per FixedUpdate tick across all
    ///    solvers (eliminating 10/11 redundant 407-collider scans in PrisonBreak!).
    /// 5. Skips ObiSkinMeshCollider (LESkinnedMeshCollider) BakeMesh + PhysX MeshCollider recook +
    ///    Oni BIH rebuild when no fluid emitter is active/live, and throttles when fluid is active.
    /// </summary>
    internal static class ObiFluidAndPhysicsPatch
    {
        public static long SkippedFluidFrames { get; private set; }

        private static readonly AccessTools.FieldRef<ObiParticleRenderer, ObiActor> ParticleActorRef =
            AccessTools.FieldRefAccess<ObiParticleRenderer, ObiActor>("actor");

        private static readonly AccessTools.FieldRef<ObiParticleRenderer, List<Mesh>> ParticleMeshesRef =
            AccessTools.FieldRefAccess<ObiParticleRenderer, List<Mesh>>("meshes");

        private static readonly MethodInfo ClearMeshesMethod =
            AccessTools.Method(typeof(ObiParticleRenderer), "ClearMeshes");

        private static readonly AccessTools.FieldRef<ObiBaseFluidRenderer, CommandBuffer> RenderFluidRef =
            AccessTools.FieldRefAccess<ObiBaseFluidRenderer, CommandBuffer>("renderFluid");

        private static readonly MethodInfo DestroyCommandBufferMethod =
            AccessTools.Method(typeof(ObiBaseFluidRenderer), "DestroyCommandBuffer");

        private static readonly MethodInfo CleanupFluidMethod =
            AccessTools.Method(typeof(ObiBaseFluidRenderer), "Cleanup");

        private static readonly Dictionary<int, int> LastParticleMeshBuildFrame = new Dictionary<int, int>(32);
        private static readonly Dictionary<int, int> SkinColliderTickCounter = new Dictionary<int, int>(16);

        private static int _lastColliderFrame = -1;
        private static float _lastColliderFixedTime = -1f;

        // Track whether any fluid emitter was active/emitting recently (updated cheaply by solver/renderer hooks)
        private static int _lastFluidActiveFrame = -1000;

        public static void ClearSceneCache()
        {
            LastParticleMeshBuildFrame.Clear();
            SkinColliderTickCounter.Clear();
            _lastColliderFrame = -1;
            _lastColliderFixedTime = -1f;
            _lastFluidActiveFrame = -1000;
        }

        private static bool HasAnyActiveFluidParticles(ObiParticleRenderer[] renderers)
        {
            if (renderers == null || renderers.Length == 0)
            {
                return false;
            }

            for (int i = 0; i < renderers.Length; i++)
            {
                ObiParticleRenderer r = renderers[i];
                if (r == null || !r.isActiveAndEnabled)
                {
                    continue;
                }

                ObiActor actor = ParticleActorRef(r);
                if (actor == null || !actor.isActiveAndEnabled || !actor.Initialized)
                {
                    continue;
                }

                if (actor is ObiEmitter emitter)
                {
                    if (emitter.ActiveParticles > 0)
                    {
                        _lastFluidActiveFrame = Time.frameCount;
                        return true;
                    }
                    if (emitter.EmissEnabled)
                    {
                        _lastFluidActiveFrame = Time.frameCount;
                    }
                }
                else
                {
                    return true;
                }
            }

            return false;
        }

        // 1. Skip ObiBaseFluidRenderer 7-RT pass when 0 fluid particles exist
        [HarmonyPatch(typeof(ObiBaseFluidRenderer), "OnPreRender")]
        private static class ObiBaseFluidRenderer_OnPreRender_Patch
        {
            [HarmonyPrefix]
            private static bool Prefix(ObiBaseFluidRenderer __instance)
            {
                if (!Main.Enabled || !Main.Settings.SkipIdleObiFluidRendering)
                {
                    return true;
                }

                if (!__instance.gameObject.activeInHierarchy || !__instance.enabled)
                {
                    return true;
                }

                if (!HasAnyActiveFluidParticles(__instance.particleRenderers))
                {
                    SkippedFluidFrames++;
                    if (RenderFluidRef(__instance) != null)
                    {
                        DestroyCommandBufferMethod.Invoke(__instance, null);
                        CleanupFluidMethod.Invoke(__instance, null);
                    }
                    return false;
                }

                return true;
            }
        }

        // 2. Skip ObiParticleRenderer mesh rebuild when 0 active particles (and deduplicate across cameras)
        [HarmonyPatch(typeof(ObiParticleRenderer), "ScenePreCull")]
        private static class ObiParticleRenderer_ScenePreCull_Patch
        {
            [HarmonyPrefix]
            private static bool Prefix(ObiParticleRenderer __instance, Camera cam)
            {
                if (!Main.Enabled || !Main.Settings.SkipIdleObiParticleMeshes)
                {
                    return true;
                }

                ObiActor actor = ParticleActorRef(__instance);
                if (actor is ObiEmitter emitter)
                {
                    if (emitter.EmissEnabled || emitter.ActiveParticles > 0)
                    {
                        _lastFluidActiveFrame = Time.frameCount;
                    }

                    if (emitter.ActiveParticles <= 0)
                    {
                        List<Mesh> meshes = ParticleMeshesRef(__instance);
                        if (meshes != null && meshes.Count > 0)
                        {
                            ClearMeshesMethod.Invoke(__instance, null);
                        }
                        return false;
                    }
                }

                // When particles ARE active, only rebuild particle imposter meshes once per rendered frame
                // rather than repeating identical work for UICamera / water reflection / refraction cameras.
                int id = __instance.GetInstanceID();
                int frame = Time.frameCount;
                if (LastParticleMeshBuildFrame.TryGetValue(id, out int lastFrame) && lastFrame == frame)
                {
                    return false;
                }
                LastParticleMeshBuildFrame[id] = frame;
                return true;
            }
        }

        // 3. Skip idle liquid ObiSolver simulation while still honoring ObiArbiter barrier
        [HarmonyPatch(typeof(ObiSolver), nameof(ObiSolver.SimulateStep))]
        private static class ObiSolver_SimulateStep_Patch
        {
            [HarmonyPrefix]
            private static bool Prefix(ObiSolver __instance, float stepTime)
            {
                if (!Main.Enabled || !Main.Settings.SkipIdleLiquidObiSolver)
                {
                    return true;
                }

                if (!__instance.IsUpdating)
                {
                    return false;
                }

                List<ObiActor> actors = __instance.actors;
                if (actors == null || actors.Count == 0)
                {
                    __instance.WaitForAllSolvers();
                    return false;
                }

                bool allEmitters = true;
                bool anyEmitterActive = false;
                for (int i = 0; i < actors.Count; i++)
                {
                    ObiActor actor = actors[i];
                    if (actor == null) continue;
                    if (actor is ObiEmitter emitter)
                    {
                        if (emitter.EmissEnabled || emitter.ActiveParticles > 0)
                        {
                            anyEmitterActive = true;
                            _lastFluidActiveFrame = Time.frameCount;
                            break;
                        }
                    }
                    else
                    {
                        allEmitters = false;
                        break;
                    }
                }

                if (allEmitters && !anyEmitterActive)
                {
                    __instance.WaitForAllSolvers();
                    return false;
                }

                return true;
            }
        }

        // 4. Deduplicate ObiSolver.UpdateColliders() to run at most once per FixedUpdate step
        [HarmonyPatch(typeof(ObiSolver), nameof(ObiSolver.UpdateColliders))]
        private static class ObiSolver_UpdateColliders_Patch
        {
            [HarmonyPrefix]
            private static bool Prefix(ObiSolver __instance)
            {
                if (!Main.Enabled || !Main.Settings.DeduplicateObiColliderUpdates)
                {
                    return true;
                }

                if (__instance.UpdateOrder != ObiSolver.UpdateMode.FixedUpdate)
                {
                    return true;
                }

                int frame = Time.frameCount;
                float fixedTime = Time.fixedTime;
                if (frame == _lastColliderFrame && Mathf.Abs(fixedTime - _lastColliderFixedTime) < 1e-6f)
                {
                    return false;
                }

                _lastColliderFrame = frame;
                _lastColliderFixedTime = fixedTime;
                return true;
            }
        }

        // 5. Skip / throttle ObiSkinMeshCollider BakeMesh + PhysX MeshCollider recooking + Oni BIH rebuild
        [HarmonyPatch(typeof(LESkinnedMeshCollider), "UpdateMeshCollider")]
        private static class LESkinnedMeshCollider_UpdateMeshCollider_Patch
        {
            [HarmonyPrefix]
            private static bool Prefix(LESkinnedMeshCollider __instance)
            {
                if (!Main.Enabled || !Main.Settings.OptimizeObiSkinMeshCollider)
                {
                    return true;
                }

                if (!(__instance is ObiSkinMeshCollider))
                {
                    return true;
                }

                // Always allow initial Awake() bake (frame 0 or first time seen for this instance).
                int id = __instance.GetInstanceID();
                if (!SkinColliderTickCounter.TryGetValue(id, out int ticks))
                {
                    SkinColliderTickCounter[id] = 1;
                    return true;
                }

                // If no fluid emitter is emitting or has live particles in the last ~10 frames,
                // skip PhysX triangle mesh recooking & Oni BIH rebuild completely.
                if (Time.frameCount - _lastFluidActiveFrame > 10)
                {
                    return false;
                }

                int interval = Mathf.Clamp(Main.Settings.ObiSkinMeshColliderUpdateInterval, 1, 4);
                ticks++;
                SkinColliderTickCounter[id] = ticks;
                return (ticks % interval) == 0;
            }
        }
    }
}
