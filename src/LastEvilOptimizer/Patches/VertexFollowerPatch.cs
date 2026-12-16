using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace LastEvilOptimizer.Patches
{
    /// <summary>
    /// Replaces LEVertexFollower.Refresh(), which allocates a brand new Mesh, runs CPU
    /// SkinnedMeshRenderer.BakeMesh() on the full 38,267-vertex ActorPC_Body mesh, copies all
    /// 38,267 vertices into a brand new ~459 KB List&lt;Vector3&gt;, and calls DestroyImmediate(mesh)
    /// EVERY SINGLE FRAME just to track 2 vertices.
    ///
    /// Fast path: computes exact bone-skinned + blendshape world position ONLY for the tracked
    /// follower vertex indices (2 vertices instead of 38,267) with zero per-frame allocations.
    /// Fallback path (if a modded mesh is non-readable or unskinned): reuses a single cached
    /// Mesh and List&lt;Vector3&gt; to eliminate per-frame native/managed allocations.
    /// </summary>
    internal static class VertexFollowerPatch
    {
        private static readonly AccessTools.FieldRef<LEVertexFollower, MeshFilter> MeshFilterRef =
            AccessTools.FieldRefAccess<LEVertexFollower, MeshFilter>("_mesh");

        private static readonly AccessTools.FieldRef<LEVertexFollower, SkinnedMeshRenderer> SkinMeshRef =
            AccessTools.FieldRefAccess<LEVertexFollower, SkinnedMeshRenderer>("_skinMesh");

        private static readonly AccessTools.FieldRef<LEVertexFollower, VertexFollower[]> FollowersRef =
            AccessTools.FieldRefAccess<LEVertexFollower, VertexFollower[]>("_followers");

        private struct BlendShapeVertexDelta
        {
            public int ShapeIndex;
            public float[] FrameWeights;
            public Vector3[] FrameDeltas;
        }

        private sealed class TrackedVertexEntry
        {
            public int VertexIndex;
            public Vector3 BasePosition;
            public BoneWeight Weight;
            public BlendShapeVertexDelta[] BlendShapes;
        }

        private sealed class FollowerCache
        {
            public Mesh CachedMesh;
            public int FollowerCount;
            public bool UseFastSkinning;
            public TrackedVertexEntry[] Entries;
            public Matrix4x4[] BindPoses;
            public Transform[] Bones;
            public Vector3[] StaticPositions;
            public Mesh ReusableBakeMesh;
        }

        private static readonly Dictionary<int, FollowerCache> CacheByInstanceId = new Dictionary<int, FollowerCache>(16);
        private static readonly List<Vector3> SharedFallbackVerts = new List<Vector3>(1024);

        public static void ClearCache()
        {
            foreach (var kv in CacheByInstanceId)
            {
                if (kv.Value.ReusableBakeMesh != null)
                {
                    UnityEngine.Object.Destroy(kv.Value.ReusableBakeMesh);
                    kv.Value.ReusableBakeMesh = null;
                }
            }
            CacheByInstanceId.Clear();
            SharedFallbackVerts.Clear();
        }

        [HarmonyPatch(typeof(LEVertexFollower), nameof(LEVertexFollower.Refresh))]
        private static class LEVertexFollower_Refresh_Patch
        {
            [HarmonyPrefix]
            private static bool Prefix(LEVertexFollower __instance)
            {
                if (!Main.Enabled || !Main.Settings.OptimizeVertexFollower)
                {
                    return true;
                }

                VertexFollower[] followers = FollowersRef(__instance);
                if (followers == null || followers.Length == 0)
                {
                    return false;
                }

                MeshFilter mf = MeshFilterRef(__instance);
                SkinnedMeshRenderer smr = SkinMeshRef(__instance);

                // Static MeshFilter path (rare, zero allocation)
                if (mf != null && mf.sharedMesh != null)
                {
                    Mesh staticMesh = mf.sharedMesh;
                    FollowerCache sc = GetOrBuildStaticCache(__instance.GetInstanceID(), staticMesh, followers);
                    if (sc != null && sc.StaticPositions != null)
                    {
                        Transform tr = mf.transform;
                        Vector3 scale = tr.localScale;
                        for (int i = 0; i < followers.Length; i++)
                        {
                            Transform target = followers[i].target;
                            if (target == null) continue;
                            Vector3 p = sc.StaticPositions[i];
                            if (float.IsNaN(p.x)) continue;
                            if (Mathf.Abs(scale.x) > 1e-6f) p.x /= scale.x;
                            if (Mathf.Abs(scale.y) > 1e-6f) p.y /= scale.y;
                            if (Mathf.Abs(scale.z) > 1e-6f) p.z /= scale.z;
                            target.position = tr.TransformPoint(p);
                            Transform rotRef = followers[i].rotationReference;
                            if (rotRef != null) target.rotation = rotRef.rotation;
                        }
                        return false;
                    }
                    return true;
                }

                if (smr == null)
                {
                    return false;
                }

                Mesh sharedMesh = smr.sharedMesh;
                if (sharedMesh == null)
                {
                    return false;
                }

                int id = __instance.GetInstanceID();
                FollowerCache cache = GetOrBuildSkinnedCache(id, smr, sharedMesh, followers);

                if (cache.UseFastSkinning)
                {
                    Transform[] bones = cache.Bones;
                    Matrix4x4[] bindPoses = cache.BindPoses;
                    Transform smrTransform = smr.transform;

                    for (int i = 0; i < followers.Length; i++)
                    {
                        Transform target = followers[i].target;
                        if (target == null) continue;

                        TrackedVertexEntry entry = cache.Entries[i];
                        if (entry == null) continue;

                        Vector3 localPos = entry.BasePosition;

                        // Apply active BlendShape weights (compatible with GameOptionsMod morphs).
                        BlendShapeVertexDelta[] shapes = entry.BlendShapes;
                        if (shapes != null)
                        {
                            for (int s = 0; s < shapes.Length; s++)
                            {
                                float weight = smr.GetBlendShapeWeight(shapes[s].ShapeIndex);
                                if (Mathf.Abs(weight) > 0.0001f)
                                {
                                    localPos += EvaluateBlendShapeDelta(shapes[s], weight);
                                }
                            }
                        }

                        BoneWeight bw = entry.Weight;
                        Vector3 worldPos = Vector3.zero;
                        float totalW = 0f;

                        if (bw.weight0 > 0f && bw.boneIndex0 >= 0 && bw.boneIndex0 < bones.Length && bw.boneIndex0 < bindPoses.Length)
                        {
                            Transform b = bones[bw.boneIndex0];
                            if (b != null)
                            {
                                worldPos += (b.localToWorldMatrix * bindPoses[bw.boneIndex0]).MultiplyPoint3x4(localPos) * bw.weight0;
                                totalW += bw.weight0;
                            }
                        }
                        if (bw.weight1 > 0f && bw.boneIndex1 >= 0 && bw.boneIndex1 < bones.Length && bw.boneIndex1 < bindPoses.Length)
                        {
                            Transform b = bones[bw.boneIndex1];
                            if (b != null)
                            {
                                worldPos += (b.localToWorldMatrix * bindPoses[bw.boneIndex1]).MultiplyPoint3x4(localPos) * bw.weight1;
                                totalW += bw.weight1;
                            }
                        }
                        if (bw.weight2 > 0f && bw.boneIndex2 >= 0 && bw.boneIndex2 < bones.Length && bw.boneIndex2 < bindPoses.Length)
                        {
                            Transform b = bones[bw.boneIndex2];
                            if (b != null)
                            {
                                worldPos += (b.localToWorldMatrix * bindPoses[bw.boneIndex2]).MultiplyPoint3x4(localPos) * bw.weight2;
                                totalW += bw.weight2;
                            }
                        }
                        if (bw.weight3 > 0f && bw.boneIndex3 >= 0 && bw.boneIndex3 < bones.Length && bw.boneIndex3 < bindPoses.Length)
                        {
                            Transform b = bones[bw.boneIndex3];
                            if (b != null)
                            {
                                worldPos += (b.localToWorldMatrix * bindPoses[bw.boneIndex3]).MultiplyPoint3x4(localPos) * bw.weight3;
                                totalW += bw.weight3;
                            }
                        }

                        if (totalW <= 0.0001f)
                        {
                            worldPos = smrTransform.TransformPoint(localPos);
                        }
                        else if (Mathf.Abs(totalW - 1f) > 0.001f)
                        {
                            worldPos /= totalW;
                        }

                        target.position = worldPos;
                        Transform rotRef = followers[i].rotationReference;
                        if (rotRef != null)
                        {
                            target.rotation = rotRef.rotation;
                        }
                    }

                    return false;
                }

                // Fallback: non-readable or unskinned mesh -> reuse a persistent Mesh and List<Vector3>.
                if (cache.ReusableBakeMesh == null)
                {
                    cache.ReusableBakeMesh = new Mesh
                    {
                        name = "LEOptimizer_ReusableBake",
                        hideFlags = HideFlags.HideAndDontSave
                    };
                }

                smr.BakeMesh(cache.ReusableBakeMesh);
                SharedFallbackVerts.Clear();
                cache.ReusableBakeMesh.GetVertices(SharedFallbackVerts);

                Transform fallbackTransform = smr.transform;
                Vector3 fallbackScale = fallbackTransform.localScale;
                for (int i = 0; i < followers.Length; i++)
                {
                    Transform target = followers[i].target;
                    int idx = followers[i].index;
                    if (target == null || idx < 0 || idx >= SharedFallbackVerts.Count)
                    {
                        continue;
                    }

                    Vector3 p = SharedFallbackVerts[idx];
                    if (Mathf.Abs(fallbackScale.x) > 1e-6f) p.x /= fallbackScale.x;
                    if (Mathf.Abs(fallbackScale.y) > 1e-6f) p.y /= fallbackScale.y;
                    if (Mathf.Abs(fallbackScale.z) > 1e-6f) p.z /= fallbackScale.z;
                    target.position = fallbackTransform.TransformPoint(p);

                    Transform rotRef = followers[i].rotationReference;
                    if (rotRef != null)
                    {
                        target.rotation = rotRef.rotation;
                    }
                }

                return false;
            }
        }

        private static Vector3 EvaluateBlendShapeDelta(in BlendShapeVertexDelta shape, float weight)
        {
            float[] fw = shape.FrameWeights;
            Vector3[] fd = shape.FrameDeltas;
            if (fw.Length == 1)
            {
                float denom = fw[0] != 0f ? fw[0] : 100f;
                return fd[0] * (weight / denom);
            }

            if (weight <= fw[0])
            {
                float denom = fw[0] != 0f ? fw[0] : 100f;
                return fd[0] * (weight / denom);
            }

            for (int f = 1; f < fw.Length; f++)
            {
                if (weight <= fw[f])
                {
                    float span = fw[f] - fw[f - 1];
                    float t = span > 0.0001f ? (weight - fw[f - 1]) / span : 1f;
                    return Vector3.LerpUnclamped(fd[f - 1], fd[f], t);
                }
            }

            int last = fw.Length - 1;
            float lastDenom = fw[last] != 0f ? fw[last] : 100f;
            return fd[last] * (weight / lastDenom);
        }

        private static FollowerCache GetOrBuildStaticCache(int id, Mesh mesh, VertexFollower[] followers)
        {
            if (CacheByInstanceId.TryGetValue(id, out FollowerCache existing) &&
                existing.CachedMesh == mesh &&
                existing.FollowerCount == followers.Length &&
                existing.StaticPositions != null)
            {
                return existing;
            }

            if (!mesh.isReadable)
            {
                return null;
            }

            Vector3[] verts = mesh.vertices;
            var cache = new FollowerCache
            {
                CachedMesh = mesh,
                FollowerCount = followers.Length,
                StaticPositions = new Vector3[followers.Length]
            };
            for (int i = 0; i < followers.Length; i++)
            {
                int idx = followers[i].index;
                cache.StaticPositions[i] = (idx >= 0 && idx < verts.Length)
                    ? verts[idx]
                    : new Vector3(float.NaN, float.NaN, float.NaN);
            }

            CacheByInstanceId[id] = cache;
            return cache;
        }

        private static FollowerCache GetOrBuildSkinnedCache(int id, SkinnedMeshRenderer smr, Mesh mesh, VertexFollower[] followers)
        {
            if (CacheByInstanceId.TryGetValue(id, out FollowerCache existing) &&
                existing.CachedMesh == mesh &&
                existing.FollowerCount == followers.Length)
            {
                return existing;
            }

            if (existing != null && existing.ReusableBakeMesh != null)
            {
                UnityEngine.Object.Destroy(existing.ReusableBakeMesh);
            }

            var cache = new FollowerCache
            {
                CachedMesh = mesh,
                FollowerCount = followers.Length,
                UseFastSkinning = false
            };

            try
            {
                Transform[] bones = smr.bones;
                if (mesh.isReadable && bones != null && bones.Length > 0)
                {
                    Vector3[] verts = mesh.vertices;
                    BoneWeight[] weights = mesh.boneWeights;
                    Matrix4x4[] bindPoses = mesh.bindposes;

                    if (verts != null && weights != null && bindPoses != null &&
                        verts.Length > 0 && weights.Length == verts.Length && bindPoses.Length > 0)
                    {
                        int shapeCount = mesh.blendShapeCount;
                        Vector3[] tempDeltaVerts = shapeCount > 0 ? new Vector3[verts.Length] : null;
                        var entries = new TrackedVertexEntry[followers.Length];

                        for (int i = 0; i < followers.Length; i++)
                        {
                            int idx = followers[i].index;
                            if (idx < 0 || idx >= verts.Length)
                            {
                                continue;
                            }

                            entries[i] = new TrackedVertexEntry
                            {
                                VertexIndex = idx,
                                BasePosition = verts[idx],
                                Weight = weights[idx]
                            };
                        }

                        if (shapeCount > 0)
                        {
                            var perFollowerShapes = new List<BlendShapeVertexDelta>[followers.Length];
                            for (int i = 0; i < followers.Length; i++)
                            {
                                if (entries[i] != null) perFollowerShapes[i] = new List<BlendShapeVertexDelta>(shapeCount);
                            }

                            for (int s = 0; s < shapeCount; s++)
                            {
                                int frameCount = mesh.GetBlendShapeFrameCount(s);
                                if (frameCount <= 0) continue;

                                var frameWeights = new float[frameCount];
                                var perFollowerFrameDeltas = new Vector3[followers.Length][];
                                for (int i = 0; i < followers.Length; i++)
                                {
                                    if (entries[i] != null) perFollowerFrameDeltas[i] = new Vector3[frameCount];
                                }

                                for (int f = 0; f < frameCount; f++)
                                {
                                    frameWeights[f] = mesh.GetBlendShapeFrameWeight(s, f);
                                    mesh.GetBlendShapeFrameVertices(s, f, tempDeltaVerts, null, null);
                                    for (int i = 0; i < followers.Length; i++)
                                    {
                                        if (entries[i] != null)
                                        {
                                            perFollowerFrameDeltas[i][f] = tempDeltaVerts[entries[i].VertexIndex];
                                        }
                                    }
                                }

                                for (int i = 0; i < followers.Length; i++)
                                {
                                    if (entries[i] == null) continue;
                                    bool nonZero = false;
                                    for (int f = 0; f < frameCount; f++)
                                    {
                                        if (perFollowerFrameDeltas[i][f].sqrMagnitude > 1e-10f)
                                        {
                                            nonZero = true;
                                            break;
                                        }
                                    }
                                    if (nonZero)
                                    {
                                        perFollowerShapes[i].Add(new BlendShapeVertexDelta
                                        {
                                            ShapeIndex = s,
                                            FrameWeights = frameWeights,
                                            FrameDeltas = perFollowerFrameDeltas[i]
                                        });
                                    }
                                }
                            }

                            for (int i = 0; i < followers.Length; i++)
                            {
                                if (entries[i] != null && perFollowerShapes[i].Count > 0)
                                {
                                    entries[i].BlendShapes = perFollowerShapes[i].ToArray();
                                }
                            }
                        }

                        cache.Entries = entries;
                        cache.Bones = bones;
                        cache.BindPoses = bindPoses;
                        cache.UseFastSkinning = true;
                    }
                }
            }
            catch (Exception ex)
            {
                Main.ModEntry?.Logger.Warning("[VertexFollowerPatch] Falling back to cached BakeMesh: " + ex.Message);
                cache.UseFastSkinning = false;
            }

            CacheByInstanceId[id] = cache;
            return cache;
        }
    }
}
