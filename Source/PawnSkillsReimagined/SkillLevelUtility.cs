using RimWorld;
using UnityEngine;
using Verse;

namespace PawnSkillsReimagined
{
    // The level model: skill ranks run 0..maxSkillLevel (hard cap, default 100)
    public static class SkillLevelUtility
    {
        // Vanilla's stat curves end at level 20. Unprotected stats (no
        // postProcessCurve) stretch to the statCeiling setting (default
        // VanillaTop + Headroom), with anything past 20 tempered by
        // topEndRetention. Post-processed stats (shooting, melee, dodge, tend
        // quality) go as far as the curveStatCeiling setting along their curve,
        // without tempering: the curve itself tempers. Both at 20 with a max
        // skill level of 20 is vanilla's own scaling.
        public const float VanillaTop = 20f;
        public const float Headroom = 4f;

        // The mapping applies whatever else is loaded. Mods that edit the stat
        // defs (Un-Limited Reborn) still set each stat's caps and curve values;
        // they just receive the stretched level instead of the raw rank.
        // (Per-need tempering decisions live in HarmonyPatches.RetentionFor.)

        // Map a real rank onto the vanilla stat-curve domain: rank/maxSkillLevel of the way to (VanillaTop + Headroom).
        public static float StretchedVanillaLevel(int rank)
        {
            if (rank <= 0)
            {
                return 0f;
            }
            int max = Mathf.Max(20, PawnSkillsReimaginedMod.Settings.maxSkillLevel);
            return rank * (VanillaTop + Headroom) / max;
        }

        // Effective skill rank: unclamped, never negative, includes aptitudes.
        public static int EffectiveLevel(SkillRecord record)
        {
            if (record == null || record.TotallyDisabled)
            {
                return 0;
            }
            int level = record.GetUnclampedLevel();
            return level > 0 ? level : 0;
        }

        // growth for the stretch past vanilla's curve end: the first vanilla-level of headroom is worth `retention` of the curve's final
        // per-level gain, the next retention^2, etc. Supports fractional levels.
        public static float GrowthPastCurveEnd(float levelsPast, float retention)
        {
            if (levelsPast <= 0f)
            {
                return 0f;
            }
            if (retention >= 0.999f)
            {
                return levelsPast;
            }
            return (1f - Mathf.Pow(retention, levelsPast)) / (1f - retention);
        }

        // Fill-bar divisor for the vanilla skill list (replaces the hardcoded 20).
        public static float MaxSkillLevelFloat()
        {
            return Mathf.Max(1, PawnSkillsReimaginedMod.Settings.maxSkillLevel);
        }
    }
}
