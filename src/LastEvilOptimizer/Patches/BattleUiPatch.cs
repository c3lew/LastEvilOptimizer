using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LastEvilLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using UnityEngine.UI.Extensions;

namespace LastEvilOptimizer.Patches
{
    /// <summary>
    /// Eliminates every-frame Battle Canvas rebuilds and string/lookup churn:
    /// 1. NicerOutline.effectColor has no equality check and calls graphic.SetVerticesDirty()
    ///    unconditionally, duplicating text vertices 9x and rebuilding the Battle Canvas every frame.
    /// 2. UIUtils.SafeSetText / SafeSetColor / SafeSetSprite skip no-op writes.
    /// 3. BattleFramework.UpdateHandCards() is called every frame in Update(), re-parsing every
    ///    hand card's localization tokens; we dirty-check battle state + safety-refresh at 5 Hz.
    /// 4. Caches SceneUtility.GetBuildIndexByScenePath() (called 50x/sec in FixedUpdate) and
    ///    ImageTable.GetBodyDecal(v, a, f) (called 50x/sec per female actor with string.Format).
    /// </summary>
    internal static class BattleUiPatch
    {
        private static int _battleInstanceId;
        private static int _lastHandCount = -1;
        private static int _lastActivatedCount = -1;
        private static int _lastMana = int.MinValue;
        private static int _lastLust = int.MinValue;
        private static int _lastRound = int.MinValue;
        private static int _lastPlayerHp = int.MinValue;
        private static bool _lastTurnWait;
        private static bool _lastInAction;
        private static GameActor _lastSelectedEnemy;
        private static int _lastLocale = -1;
        private static float _lastHandRefreshTime = -10f;
        private static int _stateBumpVersion;
        private static int _lastSeenStateBumpVersion = -1;
        private static readonly List<SpellData> LastHandSnapshot = new List<SpellData>(12);

        private static readonly Dictionary<string, int> SceneBuildIndexCache = new Dictionary<string, int>(64);
        private static readonly Texture2D[] BodyDecalCache = new Texture2D[6 * 6 * 6];
        private static readonly bool[] BodyDecalCached = new bool[6 * 6 * 6];

        private static readonly MethodInfo OriginalGetBuildIndexMethod =
            AccessTools.Method(typeof(SceneUtility), nameof(SceneUtility.GetBuildIndexByScenePath), new[] { typeof(string) });

        private static readonly MethodInfo CachedGetBuildIndexMethod =
            AccessTools.Method(typeof(BattleUiPatch), nameof(CachedGetBuildIndexByScenePath));

        public static void ClearCache()
        {
            _battleInstanceId = 0;
            _lastHandCount = -1;
            _lastActivatedCount = -1;
            _lastHandRefreshTime = -10f;
            LastHandSnapshot.Clear();
        }

        public static void MarkHandDirty()
        {
            _stateBumpVersion++;
        }

        public static int CachedGetBuildIndexByScenePath(string scenePath)
        {
            if (!Main.Enabled || !Main.Settings.CacheBattleSceneLookupsAndDecals || string.IsNullOrEmpty(scenePath))
            {
                return SceneUtility.GetBuildIndexByScenePath(scenePath);
            }

            if (!SceneBuildIndexCache.TryGetValue(scenePath, out int index))
            {
                index = SceneUtility.GetBuildIndexByScenePath(scenePath);
                SceneBuildIndexCache[scenePath] = index;
            }
            return index;
        }

        // 1. Fix NicerOutline.effectColor unconditionally dirtying vertices every frame
        [HarmonyPatch(typeof(NicerOutline), nameof(NicerOutline.effectColor), MethodType.Setter)]
        private static class NicerOutline_EffectColor_Patch
        {
            [HarmonyPrefix]
            private static bool Prefix(NicerOutline __instance, Color value)
            {
                if (!Main.Enabled || !Main.Settings.FixNicerOutlineDirtySpam)
                {
                    return true;
                }

                return __instance.effectColor != value;
            }
        }

        // 2. Guard redundant UIUtils setters
        [HarmonyPatch(typeof(UIUtils), nameof(UIUtils.SafeSetText), new[] { typeof(Text), typeof(string) })]
        private static class UIUtils_SafeSetText_Patch
        {
            [HarmonyPrefix]
            private static bool Prefix(Text pText, string szString)
            {
                if (!Main.Enabled || !Main.Settings.GuardRedundantUiSetters)
                {
                    return true;
                }
                if (pText == null)
                {
                    return false;
                }
                return !string.Equals(pText.text, szString, StringComparison.Ordinal);
            }
        }

        [HarmonyPatch(typeof(UIUtils), nameof(UIUtils.SafeSetSprite), new[] { typeof(Image), typeof(Sprite) })]
        private static class UIUtils_SafeSetSprite_Patch
        {
            [HarmonyPrefix]
            private static bool Prefix(Image pImage, Sprite pSprite)
            {
                if (!Main.Enabled || !Main.Settings.GuardRedundantUiSetters)
                {
                    return true;
                }
                if (pImage == null)
                {
                    return false;
                }
                return pImage.sprite != pSprite;
            }
        }

        [HarmonyPatch(typeof(UIUtils), nameof(UIUtils.SafeSetColor), new[] { typeof(Image), typeof(Color) })]
        private static class UIUtils_SafeSetColor_Image_Patch
        {
            [HarmonyPrefix]
            private static bool Prefix(Image pImage, Color pColor)
            {
                if (!Main.Enabled || !Main.Settings.GuardRedundantUiSetters)
                {
                    return true;
                }
                if (pImage == null) return false;
                return pImage.color != pColor;
            }
        }

        [HarmonyPatch(typeof(UIUtils), nameof(UIUtils.SafeSetColor), new[] { typeof(Text), typeof(Color) })]
        private static class UIUtils_SafeSetColor_Text_Patch
        {
            [HarmonyPrefix]
            private static bool Prefix(Text pText, Color pColor)
            {
                if (!Main.Enabled || !Main.Settings.GuardRedundantUiSetters)
                {
                    return true;
                }
                if (pText == null) return false;
                return pText.color != pColor;
            }
        }

        [HarmonyPatch(typeof(UIUtils), nameof(UIUtils.SafeSetColor), new[] { typeof(Outline), typeof(Color) })]
        private static class UIUtils_SafeSetColor_Outline_Patch
        {
            [HarmonyPrefix]
            private static bool Prefix(Outline pOutline, Color pColor)
            {
                if (!Main.Enabled || !Main.Settings.GuardRedundantUiSetters)
                {
                    return true;
                }
                if (pOutline == null) return false;
                return pOutline.effectColor != pColor;
            }
        }

        [HarmonyPatch(typeof(UIUtils), nameof(UIUtils.SafeSetColor), new[] { typeof(NicerOutline), typeof(Color) })]
        private static class UIUtils_SafeSetColor_NicerOutline_Patch
        {
            [HarmonyPrefix]
            private static bool Prefix(NicerOutline pOutline, Color pColor)
            {
                if (!Main.Enabled || !Main.Settings.GuardRedundantUiSetters)
                {
                    return true;
                }
                if (pOutline == null) return false;
                return pOutline.effectColor != pColor;
            }
        }

        // 3. Dirty-check BattleFramework.UpdateHandCards() so it doesn't re-parse all cards every frame
        [HarmonyPatch(typeof(BattleFramework), nameof(BattleFramework.UpdateHandCards))]
        private static class BattleFramework_UpdateHandCards_Patch
        {
            [HarmonyPrefix]
            private static bool Prefix(BattleFramework __instance)
            {
                if (!Main.Enabled || !Main.Settings.OptimizeBattleHandUpdates)
                {
                    return true;
                }

                List<SpellData> hand = __instance.Deck_Hand;
                LocalObjectPool<UIElement_HandCard> pool = __instance.HandCardPool;
                if (hand == null || pool == null)
                {
                    return true;
                }

                int id = __instance.GetInstanceID();
                int count = hand.Count;
                int activated = pool.ActivatedCount;
                int mana = __instance.HasMana;
                int lust = GameManager.Data?.SaveData != null ? (int)GameManager.Data.SaveData.HasLust : 0;
                int round = __instance.Round;
                int playerHp = __instance.Player != null ? __instance.Player.GetCurHP() : 0;
                bool turnWait = __instance.IsInTurnWait;
                bool inAction = __instance.IsInAction;
                GameActor selected = GameActor.selectedGameActor;
                int locale = (int)LELocaleTable.CurrentLanguage;
                float now = Time.unscaledTime;

                bool dirty =
                    id != _battleInstanceId ||
                    count != _lastHandCount ||
                    activated != _lastActivatedCount ||
                    activated != count ||
                    mana != _lastMana ||
                    lust != _lastLust ||
                    round != _lastRound ||
                    playerHp != _lastPlayerHp ||
                    turnWait != _lastTurnWait ||
                    inAction != _lastInAction ||
                    selected != _lastSelectedEnemy ||
                    locale != _lastLocale ||
                    _stateBumpVersion != _lastSeenStateBumpVersion ||
                    (now - _lastHandRefreshTime) >= 0.2f;

                if (!dirty && LastHandSnapshot.Count == count)
                {
                    for (int i = 0; i < count; i++)
                    {
                        if (!ReferenceEquals(LastHandSnapshot[i], hand[i]))
                        {
                            dirty = true;
                            break;
                        }
                    }
                }
                else
                {
                    dirty = true;
                }

                if (!dirty)
                {
                    return false;
                }

                _battleInstanceId = id;
                _lastHandCount = count;
                _lastActivatedCount = count;
                _lastMana = mana;
                _lastLust = lust;
                _lastRound = round;
                _lastPlayerHp = playerHp;
                _lastTurnWait = turnWait;
                _lastInAction = inAction;
                _lastSelectedEnemy = selected;
                _lastLocale = locale;
                _lastSeenStateBumpVersion = _stateBumpVersion;
                _lastHandRefreshTime = now;

                LastHandSnapshot.Clear();
                for (int i = 0; i < count; i++)
                {
                    LastHandSnapshot.Add(hand[i]);
                }

                return true;
            }
        }

        // Bump hand-card dirty version immediately on any buff/stat change
        [HarmonyPatch(typeof(GameActor), nameof(GameActor.SetBuffCount))]
        private static class GameActor_SetBuffCount_Patch
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                _stateBumpVersion++;
            }
        }

        // 4. Cache SceneUtility.GetBuildIndexByScenePath inside BattleFramework.FixedUpdate
        [HarmonyPatch(typeof(BattleFramework), "FixedUpdate")]
        private static class BattleFramework_FixedUpdate_Patch
        {
            [HarmonyTranspiler]
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                foreach (CodeInstruction inst in instructions)
                {
                    if (inst.opcode == OpCodes.Call && Equals(inst.operand, OriginalGetBuildIndexMethod))
                    {
                        inst.operand = CachedGetBuildIndexMethod;
                    }
                    yield return inst;
                }
            }
        }

        // 5. Cache ImageTable.GetBodyDecal(nV, nA, nF) to avoid 50x/sec string.Format per actor
        [HarmonyPatch(typeof(ImageTable), nameof(ImageTable.GetBodyDecal))]
        private static class ImageTable_GetBodyDecal_Patch
        {
            [HarmonyPrefix]
            private static bool Prefix(int nV, int nA, int nF, ref Texture2D __result)
            {
                if (!Main.Enabled || !Main.Settings.CacheBattleSceneLookupsAndDecals)
                {
                    return true;
                }

                int v = Mathf.Clamp(nV, 0, 5);
                int a = Mathf.Clamp(nA, 0, 5);
                int f = Mathf.Clamp(nF, 0, 5);
                int key = (v * 36) + (a * 6) + f;
                if (BodyDecalCached[key])
                {
                    __result = BodyDecalCache[key];
                    return false;
                }
                return true;
            }

            [HarmonyPostfix]
            private static void Postfix(int nV, int nA, int nF, Texture2D __result)
            {
                if (!Main.Enabled || !Main.Settings.CacheBattleSceneLookupsAndDecals)
                {
                    return;
                }

                int v = Mathf.Clamp(nV, 0, 5);
                int a = Mathf.Clamp(nA, 0, 5);
                int f = Mathf.Clamp(nF, 0, 5);
                int key = (v * 36) + (a * 6) + f;
                BodyDecalCache[key] = __result;
                BodyDecalCached[key] = true;
            }
        }
    }
}
