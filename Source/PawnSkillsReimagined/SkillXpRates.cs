using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace PawnSkillsReimagined
{
    // Per-skill multiplier on XP earned from use (1-200%, settings tab "XP rates").
    //
    // Vanilla hands out XP at very different rates: a second of shooting at an
    // enemy is 170 XP and a second of melee 200, against 15 for construction,
    // ~5-6 for most work and 4.2 for mining. With every skill feeding the same
    // character level, combat levels pawns far faster than work does; the
    // defaults below pull the outliers toward the rest.
    //
    // Settings store only the skills a player changed (defName -> percent), so
    // untouched skills follow the defaults. Learn runs every work tick, so the
    // lookup there is a plain array read by SkillDef.index; the array is built
    // lazily on first use and dropped whenever a rate changes.
    public static class SkillXpRates
    {
        public const int Min = 1;
        public const int Max = 200;
        public const int Standard = 100;

        private static readonly Dictionary<string, int> defaults = new Dictionary<string, int>
        {
            { "Shooting", 50 },
            { "Melee", 50 },
            { "Construction", 75 },
            { "Mining", 125 },
        };

        // Indexed by SkillDef.index; null = rebuild on next use.
        private static float[] factors;

        public static int DefaultPct(SkillDef def)
        {
            return def != null && defaults.TryGetValue(def.defName, out int pct) ? pct : Standard;
        }

        public static int PctFor(SkillDef def)
        {
            if (def == null)
            {
                return Standard;
            }
            Dictionary<string, int> overrides = PawnSkillsReimaginedMod.Settings.skillXpPct;
            if (overrides != null && overrides.TryGetValue(def.defName, out int pct))
            {
                return Mathf.Clamp(pct, Min, Max);
            }
            return DefaultPct(def);
        }

        public static void Set(SkillDef def, int pct)
        {
            if (def == null)
            {
                return;
            }
            PawnSkillsReimaginedSettings settings = PawnSkillsReimaginedMod.Settings;
            if (settings.skillXpPct == null)
            {
                settings.skillXpPct = new Dictionary<string, int>();
            }
            pct = Mathf.Clamp(pct, Min, Max);
            if (pct == DefaultPct(def))
            {
                settings.skillXpPct.Remove(def.defName);
            }
            else
            {
                settings.skillXpPct[def.defName] = pct;
            }
            factors = null;
        }

        public static void ResetAll()
        {
            PawnSkillsReimaginedMod.Settings.skillXpPct?.Clear();
            factors = null;
        }

        public static void Invalidate()
        {
            factors = null;
        }

        // Hot path (SkillRecord.Learn): one array read.
        public static float Factor(SkillDef def)
        {
            float[] f = factors ?? Build();
            int i = def.index;
            return i < f.Length ? f[i] : 1f;
        }

        private static float[] Build()
        {
            List<SkillDef> defs = DefDatabase<SkillDef>.AllDefsListForReading;
            var built = new float[defs.Count];
            for (int i = 0; i < built.Length; i++)
            {
                built[i] = 1f;
            }
            for (int i = 0; i < defs.Count; i++)
            {
                int index = defs[i].index;
                if (index < built.Length)
                {
                    built[index] = PctFor(defs[i]) / 100f;
                }
            }
            factors = built;
            return built;
        }
    }
}
