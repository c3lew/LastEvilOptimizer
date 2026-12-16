using System.Collections.Generic;
using HarmonyLib;
using LastEvilLib;
using UnityEngine;

namespace LastEvilOptimizer.Patches
{
    /// <summary>
    /// ObjectTransformSyncer runs in LateUpdate on 129/130 outfits and recursively walks every
    /// bone in the skeleton calling pTarget.GetComponent&lt;ObjectTransformSyncer_IgnoreSync&gt;()
    /// every single frame without caching. This patch caches the IgnoreSync check per Transform ID.
    /// </summary>
    internal static class TransformSyncerPatch
    {
        private static readonly AccessTools.FieldRef<ObjectTransformSyncer, bool> RecursiveRef =
            AccessTools.FieldRefAccess<ObjectTransformSyncer, bool>("_recursive");

        private static readonly AccessTools.FieldRef<ObjectTransformSyncer, Dictionary<Transform, Transform>> CachedRef =
            AccessTools.FieldRefAccess<ObjectTransformSyncer, Dictionary<Transform, Transform>>("_cached");

        private static readonly Dictionary<int, bool> HasIgnoreSyncCache = new Dictionary<int, bool>(512);

        public static void ClearCache()
        {
            HasIgnoreSyncCache.Clear();
        }

        private static bool HasIgnoreSync(Transform t)
        {
            int id = t.GetInstanceID();
            if (!HasIgnoreSyncCache.TryGetValue(id, out bool has))
            {
                has = t.GetComponent<ObjectTransformSyncer_IgnoreSync>() != null;
                HasIgnoreSyncCache[id] = has;
            }
            return has;
        }

        private static void SyncFast(Transform pTarget, Transform pOrig, bool recursive, Dictionary<Transform, Transform> cached)
        {
            pTarget.position = pOrig.position;
            pTarget.rotation = pOrig.rotation;
            pTarget.localScale = pOrig.localScale;

            if (!recursive || HasIgnoreSync(pTarget))
            {
                return;
            }

            int origChildren = pOrig.childCount;
            int targetChildren = pTarget.childCount;
            int limit = targetChildren < origChildren ? targetChildren : origChildren;

            for (int i = 0; i < limit; i++)
            {
                Transform child = pTarget.GetChild(i);
                if (!cached.TryGetValue(child, out Transform origChild))
                {
                    origChild = pOrig.FindRecursive(child.name);
                    cached.Add(child, origChild);
                }
                if (origChild != null)
                {
                    SyncFast(child, origChild, recursive, cached);
                }
            }
        }

        [HarmonyPatch(typeof(ObjectTransformSyncer), "Sync")]
        private static class ObjectTransformSyncer_Sync_Patch
        {
            [HarmonyPrefix]
            private static bool Prefix(ObjectTransformSyncer __instance, Transform pTarget, Transform pOrig)
            {
                if (!Main.Enabled || !Main.Settings.CacheObjectTransformSyncer)
                {
                    return true;
                }

                if (pTarget == null || pOrig == null)
                {
                    return false;
                }

                SyncFast(pTarget, pOrig, RecursiveRef(__instance), CachedRef(__instance));
                return false;
            }
        }
    }
}
