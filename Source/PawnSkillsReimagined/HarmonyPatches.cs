using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace PawnSkillsReimagined
{
    [StaticConstructorOnStartup]
    public static class HarmonyPatches
    {
        static HarmonyPatches()
        {
            var harmony = new Harmony("DanZinagri.PawnSkillsReimagined");
            var self = typeof(HarmonyPatches);

            // -- XP funnel: skills never gain or lose XP; earned XP levels the pawn.
            // The transpiler lifts Learn's own hardcoded level-20 cap to maxSkillLevel
            // so dual-level skills can climb (and don't reset to 20) past vanilla's cap.
            harmony.Patch(
                AccessTools.Method(typeof(SkillRecord), nameof(SkillRecord.Learn)),
                prefix: new HarmonyMethod(self, nameof(Learn_Prefix)) { priority = Priority.Last },
                transpiler: new HarmonyMethod(self, nameof(LearnLevelCap_Transpiler)));

            // -- Deterministic starting skills (backstory sums only)
            harmony.Patch(
                AccessTools.Method(typeof(PawnGenerator), "GenerateSkills"),
                postfix: new HarmonyMethod(self, nameof(GenerateSkills_Postfix)));

            // -- Duplicated pawns (Anomaly obelisk, VPE Fleshshaper Mitosis) keep the
            // original's level, points and expertise instead of a fresh roll.
            harmony.Patch(
                AccessTools.Method(typeof(GameComponent_PawnDuplicator), nameof(GameComponent_PawnDuplicator.Duplicate)),
                postfix: new HarmonyMethod(self, nameof(Duplicate_Postfix)));

            // -- Gate VSE's skill->expertise XP feed (a postfix on Learn). Expertise
            // never decays, so in dual-level mode letting it gain XP from use would
            // bypass the expertise-point economy permanently.
            harmony.Patch(
                AccessTools.Method("VSE.Expertise.ExpertisePatches:PostLearn"),
                prefix: new HarmonyMethod(self, nameof(ExpertisePostLearn_Prefix)));

            // -- Extend skill decay above 20 (vanilla's decay switch stops at 20)
            harmony.Patch(
                AccessTools.Method(typeof(SkillRecord), nameof(SkillRecord.Interval)),
                postfix: new HarmonyMethod(self, nameof(Interval_Postfix)));

            // -- Stat scaling across the full rank range --------------------------
            // Prefixes that skip the original: these run on the stat hot path,
            // and a postfix would waste the original's work (including its own
            // GetSkill list scan) just to overwrite the result. The per-need
            // lookup sets are built on first use (see BuildStatNeedSets).
            harmony.Patch(
                AccessTools.Method(typeof(SkillNeed_Direct), nameof(SkillNeed_Direct.ValueFor)),
                prefix: new HarmonyMethod(self, nameof(SkillNeedDirect_Prefix)));
            harmony.Patch(
                AccessTools.Method(typeof(SkillNeed_BaseBonus), nameof(SkillNeed_BaseBonus.ValueFor)),
                prefix: new HarmonyMethod(self, nameof(SkillNeedBaseBonus_Prefix)));
            harmony.Patch(
                AccessTools.Method(typeof(SkillNeed_Curve), nameof(SkillNeed_Curve.ValueFor)),
                prefix: new HarmonyMethod(self, nameof(SkillNeedCurve_Prefix)));
            harmony.Patch(
                AccessTools.Method(typeof(QualityUtility), nameof(QualityUtility.GenerateQualityCreatedByPawn),
                    new[] { typeof(Pawn), typeof(SkillDef), typeof(bool) }),
                prefix: new HarmonyMethod(self, nameof(Quality_Prefix)));

            // GetLevel/GetLevelForUI/the Level setter clamp to 0-20; raising that clamp to maxSkillLevel makes every third-party skill UI (RimHUD,
            // Modern Bio tab, character editors) show real ranks with no per-mod patches.
            var unclampTranspiler = new HarmonyMethod(self, nameof(LevelClamp_Transpiler));
            harmony.Patch(
                AccessTools.Method(typeof(SkillRecord), nameof(SkillRecord.GetLevel)),
                transpiler: unclampTranspiler);
            harmony.Patch(
                AccessTools.Method(typeof(SkillRecord), nameof(SkillRecord.GetLevelForUI)),
                transpiler: unclampTranspiler);
            harmony.Patch(
                AccessTools.PropertySetter(typeof(SkillRecord), nameof(SkillRecord.Level)),
                transpiler: unclampTranspiler);
            // Bill skill ranges run 0..max skill level (slider, defaults, saves).
            BillSkillRange.Patch(harmony);
            harmony.Patch(
                AccessTools.PropertyGetter(typeof(SkillRecord), nameof(SkillRecord.LevelDescriptor)),
                postfix: new HarmonyMethod(self, nameof(LevelDescriptor_Postfix)));

            // -- UI --------------------------------------------------------------
            harmony.Patch(
                AccessTools.Method(typeof(SkillUI), nameof(SkillUI.DrawSkill),
                    new[] { typeof(SkillRecord), typeof(Rect), typeof(SkillUI.SkillDrawMode), typeof(string) }),
                transpiler: new HarmonyMethod(self, nameof(DrawSkill_Transpiler)));
            harmony.Patch(
                AccessTools.Method(typeof(SkillUI), "GetSkillDescription"),
                postfix: new HarmonyMethod(self, nameof(GetSkillDescription_Postfix)));

            // Cached UI text (expertise effect strings) depends on other mods'
            // settings, so drop it whenever a settings window is closed.
            harmony.Patch(
                AccessTools.Method(typeof(Dialog_ModSettings), "PreClose"),
                postfix: new HarmonyMethod(self, nameof(ModSettingsClosed_Postfix)));

            ExpertiseUnlockCompat.Patch(harmony);

            HautsTraitsCompat.Init(harmony);
            MainButtonWorker_PawnSkills.ApplyIconSetting();
            PawnSkillsReimaginedEvents.SettingsClosed += MainButtonWorker_PawnSkills.ApplyIconSetting;

            InjectSkillPointsTab();
        }

        // Runs VSE's expertise XP feed only in dual-level mode with the option on.
        // Outside dual mode our Learn prefix has already zeroed the XP, so the feed
        // would no-op anyway - skipping it there is identical and saves its
        // per-Learn expertise lookup and loop.
        public static bool ExpertisePostLearn_Prefix()
        {
            var settings = PawnSkillsReimaginedMod.Settings;
            return settings.skillsLevelNormally && settings.expertiseGainsXp;
        }

        public static void ModSettingsClosed_Postfix()
        {
            SkillPointsPanel.InvalidateCaches();
            PawnSkillsReimaginedEvents.RaiseSettingsClosed();
        }

        // --------------------------------------------------------------------
        // XP funnel
        // --------------------------------------------------------------------

        // Skill XP is redirected into the pawn's level track. The full learn-rate pipeline (passions, global learning factor, daily saturation) is applied
        // first, so passionate skills level the pawn faster. Negative XP (skill decay) is discarded - skills never rust. Priority.Last so other mods'
        // prefixes that modify xp run before we capture it.
        public static bool Learn_Prefix(SkillRecord __instance, ref float xp, bool direct, bool ignoreLearnRate)
        {
            var settings = PawnSkillsReimaginedMod.Settings;
            bool dualLevel = settings.skillsLevelNormally;
            // Per-skill XP rate (settings tab "XP rates"): scales XP earned from use,
            // for the pawn level and the skill alike. One-off direct grants
            // (neurotrainers, research bonuses) keep their fixed amounts.
            if (xp > 0f && !direct)
            {
                xp *= SkillXpRates.Factor(__instance.def);
            }
            // With the XP split on (dual-level only), the pawn level takes its share
            // and the skill keeps the remainder; otherwise both get the full amount
            // (the pre-split dual behaviour).
            float pawnShare = dualLevel && settings.xpSplitEnabled
                ? Mathf.Clamp(settings.xpSplitPct, 1, 99) / 100f
                : 1f;
            if (xp > 0f && !__instance.TotallyDisabled)
            {
                float funneled = ignoreLearnRate ? xp : xp * __instance.LearnRateFactor(direct);
                if (funneled > 0f)
                {
                    // In dual-level mode the original Learn runs with the real xp and
                    // does its own daily-saturation bookkeeping; otherwise we zero xp
                    // and keep that bookkeeping alive ourselves so the 4000 xp/day
                    // soft cap still applies to the funnel.
                    if (!direct && !dualLevel)
                    {
                        __instance.xpSinceMidnight += funneled;
                    }
                    PawnSkillsReimaginedGameComponent.Instance?.GainXP(__instance.Pawn, funneled * pawnShare);
                }
            }

            // Decide whether the original Learn keeps the xp (levels the skill /
            // applies decay) or runs as a no-op. Positive XP passes through only in
            // dual-level mode; negative XP (decay) passes only when decay is enabled
            // and the skill is above its committed floor. Everything else is zeroed
            // (no skill gain, no rust) - the original still runs so other mods'
            // Learn postfixes fire.
            bool keep;
            if (xp > 0f)
            {
                keep = dualLevel;
            }
            else if (xp < 0f)
            {
                keep = dualLevel && settings.enableSkillDecay && AllowDecay(__instance);
            }
            else
            {
                keep = false;
            }
            if (!keep)
            {
                xp = 0f;
            }
            else if (xp > 0f && pawnShare < 1f)
            {
                // Skill keeps its share of the split (scaled before the original
                // runs, so vanilla's learn-rate handling applies to it normally).
                xp *= 1f - pawnShare;
            }
            return true;
        }

        // True if the skill sits above its committed decay floor, so decay may
        // proceed. Lazily initializes the floor (= current level) on first touch;
        // only reached on the cold decay path when the feature is enabled.
        private static bool AllowDecay(SkillRecord record)
        {
            var comp = PawnSkillsReimaginedGameComponent.Instance;
            if (comp == null || record.Pawn == null)
            {
                return false;
            }
            return record.levelInt > comp.GetOrInitDecayFloor(record.Pawn, record);
        }

        // Vanilla's decay switch (in Interval) only covers levels 10-20, so skills
        // we've allowed past 20 never decay. Extend it above 20 here, continuing the
        // top-end slope (level 20 loses 12 xp/interval; +4 per level beyond). Routed
        // through Learn(-x), so the Learn prefix's floor logic still applies. Only
        // active when dual-level + decay are enabled; runs on the cold 200-tick path.
        public static void Interval_Postfix(SkillRecord __instance)
        {
            var settings = PawnSkillsReimaginedMod.Settings;
            if (!settings.skillsLevelNormally || !settings.enableSkillDecay)
            {
                return;
            }
            int level = __instance.levelInt;
            if (level <= 20)
            {
                return; // vanilla's own switch already handled 10-20
            }
            Pawn pawn = __instance.Pawn;
            if (pawn?.story?.traits == null)
            {
                return;
            }
            // Mirror vanilla's memory guards: Perfect Memory blocks decay, Great
            // Memory halves it.
            if (ModsConfig.AnomalyActive && pawn.story.traits.HasTrait(TraitDefOf.PerfectMemory))
            {
                return;
            }
            float memory = pawn.story.traits.HasTrait(TraitDefOf.GreatMemory) ? 0.5f : 1f;
            __instance.Learn(-(12f + 4f * (level - 20)) * memory);
        }

        // Lift Learn's own level cap. Its level-up section hardcodes 20 three times
        // (levelInt == 20, levelInt >= 20, levelInt = 20) to cap and even RESET the
        // skill to 20; in dual-level mode that would clamp/reset skills bought past
        // 20. The only other int literal in Learn is 14 (a tale trigger), so swapping
        // every ldc.i4.s 20 to MaxSkillLevelInt hits exactly the three caps. Inert in
        // normal mode (our prefix zeroes the xp, so Learn's loop never runs).
        public static IEnumerable<CodeInstruction> LearnLevelCap_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var maxLevel = AccessTools.Method(typeof(HarmonyPatches), nameof(MaxSkillLevelInt));
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction.opcode == OpCodes.Ldc_I4_S && instruction.OperandIs((sbyte)20))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = maxLevel;
                }
                yield return instruction;
            }
        }

        // --------------------------------------------------------------------
        // Starting skills
        // --------------------------------------------------------------------

        // Starting levels are rebuilt as pure backstory sums. Vanilla's FinalLevelOfSkill adds a random baseline (~0-4 per skill, age-scaled)
        // on top of backstories; instead of discarding that roll, its value is priced with vanilla's own skill XP curve and granted as starting
        // character XP - so pawns "keep" the life experience vanilla intended, expressed as levels and points. World pawns auto-spend the points
        // randomly (weighted toward their backstory skills); player starting pawns bank them for the player to spend.
        // Sum of backstory skill gains for one skill - the deterministic base this
        // mod assigns at generation, recomputable at any time from the pawn's story
        // (also used by the legacy-respec reconstruction).
        public static int BackstorySkillBase(List<BackstoryDef> backstories, SkillDef skill)
        {
            int total = 0;
            if (backstories != null)
            {
                for (int i = 0; i < backstories.Count; i++)
                {
                    List<SkillGain> gains = backstories[i].skillGains;
                    if (gains == null)
                    {
                        continue;
                    }
                    for (int j = 0; j < gains.Count; j++)
                    {
                        if (gains[j].skill == skill)
                        {
                            total += gains[j].amount;
                        }
                    }
                }
            }
            return Mathf.Max(0, total);
        }

        public static void Duplicate_Postfix(Pawn pawn, Pawn __result)
        {
            PawnSkillsReimaginedGameComponent.Instance?.CopyProgress(pawn, __result);
            SkillPointsPanel.InvalidateCaches();
        }

        public static void GenerateSkills_Postfix(Pawn pawn)
        {
            if (pawn?.skills?.skills == null)
            {
                return;
            }
            // NPCs roll past vanilla's level-20 skill cap (players keep the clamped
            // roll). OfPlayerSilentFail is null during world gen; a real faction
            // means an NPC that should get the stretched roll + auto-spend.
            bool npc = pawn.Faction != Faction.OfPlayerSilentFail;
            float stretch = npc ? Mathf.Max(1f, PawnSkillsReimaginedMod.Settings.npcSkillRollStretch) : 1f;

            List<BackstoryDef> backstories = pawn.story?.AllBackstories;
            float rolledXp = 0f;
            foreach (SkillRecord record in pawn.skills.skills)
            {
                int total = BackstorySkillBase(backstories, record.def);

                // Price the roll in vanilla skill XP, stretched past 20 for NPCs.
                // record.levelInt is vanilla's rolled level (0-20); each level past
                // 20 prices at the XP curve's terminal (max) value, so a stretched
                // roll seeds a lot of character XP -> points -> normal-cost ranks.
                int target = Mathf.Max(total, Mathf.RoundToInt(record.levelInt * stretch));
                for (int level = total; level < target; level++)
                {
                    rolledXp += SkillRecord.XpRequiredToLevelUpFrom(level);
                }

                record.levelInt = total;
                record.xpSinceLastLevel = 0f;
            }

            var comp = PawnSkillsReimaginedGameComponent.Instance;
            // Skills regenerated for a pawn that already has progress (VPE's mind
            // wipe, editors re-rolling skills): every rank it bought or earned is
            // gone, so its level and points start over too and the starting XP below
            // re-seeds it like a new pawn. Without this the old spent points stay
            // charged and each re-roll stacks more starting XP.
            comp?.GetProgressOrNull(pawn)?.ResetForNewSkills();
            // Player-faction pawns start with one banked respec (more are kept if
            // already earned in play); NPCs never spawn with any.
            if (comp != null && !npc)
            {
                PawnProgress progress = comp.For(pawn);
                progress.respecPoints = Mathf.Max(progress.respecPoints, 1);
            }
            float multiplier = PawnSkillsReimaginedMod.Settings.startingXpMultiplier;
            if (comp == null || rolledXp <= 0f || multiplier <= 0f)
            {
                return;
            }
            // Player starting pawns bank points for manual spending; NPCs auto-spend
            // and get the varied/tech-scaled starting XP (npc computed above).
            float startXp = rolledXp * multiplier;
            if (npc)
            {
                // Widen the per-pawn spread so outcomes vary more and a fair share
                // of pawns end up notably stronger (peaking a skill past 20 as the
                // weighted auto-spend concentrates the extra points). A Gaussian
                // keeps most near the baseline with a tail of standouts; higher-tech
                // factions additionally get a bit more schooling.
                float variance = Mathf.Clamp(Rand.Gaussian(1.1f, 0.42f), 0.7f, 3.8f);
                startXp *= variance * StartingXpTechFactor(pawn);
            }
            comp.GrantStartingXP(pawn, startXp);
            if (npc)
            {
                comp.AutoSpendPoints(pawn);
            }
        }

        // Higher-tech factions produce better-schooled pawns. Industrial is the
        // neutral baseline, also used when a pawn's faction has no defined tech
        // level (e.g. no faction at all).
        private static float StartingXpTechFactor(Pawn pawn)
        {
            var s = PawnSkillsReimaginedMod.Settings;
            TechLevel tech = pawn.Faction?.def?.techLevel ?? TechLevel.Industrial;
            switch (tech)
            {
                case TechLevel.Animal:
                case TechLevel.Neolithic:  return s.techMultNeolithic;
                case TechLevel.Medieval:   return s.techMultMedieval;
                case TechLevel.Spacer:     return s.techMultSpacer;
                case TechLevel.Ultra:      return s.techMultUltra;
                case TechLevel.Archotech:  return s.techMultArchotech;
                default:                   return s.techMultIndustrial;   // Industrial / Undefined
            }
        }

        private static readonly AccessTools.FieldRef<SkillNeed_BaseBonus, float> baseBonusBaseValue =
            AccessTools.FieldRefAccess<SkillNeed_BaseBonus, float>("baseValue");

        private static readonly AccessTools.FieldRef<SkillNeed_BaseBonus, float> baseBonusPerLevel =
            AccessTools.FieldRefAccess<SkillNeed_BaseBonus, float>("bonusPerLevel");

        // The three sets below are built on first use and rebuilt whenever a
        // need turns up that the last scan didn't see: mods such as Un-Limited
        // Reborn swap SkillNeed entries and reshape curves after startup and
        // from their settings window. Each rebuild publishes new collections;
        // a published one is never modified.
        private static Dictionary<SkillNeed, float> postProcessTargetLevel =
            new Dictionary<SkillNeed, float>();

        // Work-output needs (speeds, yields, efficiency): no probability ceiling,
        // so they extend untempered. Tempering exists only to keep chance stats
        // (surgery/taming/construct success) from spiraling toward 100%.
        private static HashSet<SkillNeed> untemperedNeeds = new HashSet<SkillNeed>();

        // Every need the last scan covered, plus needs no StatDef lists.
        private static HashSet<SkillNeed> scannedNeeds = new HashSet<SkillNeed>();
        private static HashSet<SkillNeed> unlistedNeeds = new HashSet<SkillNeed>();

        // Vanilla-level equivalent of a maxed skill, from the two "strength at
        // max skill" settings: 20 = exactly vanilla's top, 24 = the default.
        private const float MinTargetLevel = SkillLevelUtility.VanillaTop;
        private const float MaxTargetLevel = 60f;

        private static float GeneralTargetLevel =>
            Mathf.Clamp(PawnSkillsReimaginedMod.Settings.statCeiling, MinTargetLevel, MaxTargetLevel);

        private static float CurveTargetLevel =>
            Mathf.Clamp(PawnSkillsReimaginedMod.Settings.curveStatCeiling, MinTargetLevel, MaxTargetLevel);

        private static void BuildStatNeedSets(SkillNeed requested)
        {
            var targets = new Dictionary<SkillNeed, float>();
            var untempered = new HashSet<SkillNeed>();
            var scanned = new HashSet<SkillNeed>();
            foreach (StatDef stat in DefDatabase<StatDef>.AllDefsListForReading)
            {
                AddNeeds(stat.skillNeedFactors, scanned);
                AddNeeds(stat.skillNeedOffsets, scanned);

                // Speeds/yields/efficiency scale freely - matched by name suffix
                // so modded work stats qualify automatically.
                if (IsWorkOutputStat(stat))
                {
                    AddNeeds(stat.skillNeedFactors, untempered);
                    AddNeeds(stat.skillNeedOffsets, untempered);
                }

                // Post-processed stats ride their own curve to its end level.
                if (stat.postProcessCurve != null && stat.postProcessCurve.PointsCount >= 2)
                {
                    float lastX = stat.postProcessCurve[stat.postProcessCurve.PointsCount - 1].x;
                    AddTargets(stat.skillNeedFactors, lastX, targets);
                    AddTargets(stat.skillNeedOffsets, lastX, targets);
                }
            }

            // A need no StatDef lists (one another mod evaluates directly) is
            // remembered, so it triggers one rescan rather than one per call.
            var unlisted = new HashSet<SkillNeed>(unlistedNeeds);
            if (requested != null && !scanned.Contains(requested))
            {
                unlisted.Add(requested);
            }
            scanned.UnionWith(unlisted);

            postProcessTargetLevel = targets;
            untemperedNeeds = untempered;
            unlistedNeeds = unlisted;
            scannedNeeds = scanned;
        }

        private static bool IsWorkOutputStat(StatDef stat)
        {
            string n = stat.defName;
            return n.EndsWith("Speed") || n.EndsWith("Yield") || n.EndsWith("Efficiency");
        }

        private static void AddNeeds(List<SkillNeed> needs, HashSet<SkillNeed> set)
        {
            if (needs == null)
            {
                return;
            }
            for (int i = 0; i < needs.Count; i++)
            {
                set.Add(needs[i]);
            }
        }

        private static void AddTargets(List<SkillNeed> needs, float curveEndX, Dictionary<SkillNeed, float> targets)
        {
            if (needs == null)
            {
                return;
            }
            for (int i = 0; i < needs.Count; i++)
            {
                // Only BaseBonus needs have a defined raw-units-per-level slope to
                // translate the curve's end into a level; other types keep the
                // default mapping and tempering.
                if (needs[i] is SkillNeed_BaseBonus baseBonus)
                {
                    float perLevel = baseBonusPerLevel(baseBonus);
                    if (perLevel > 0f)
                    {
                        float targetLevel = (curveEndX - baseBonusBaseValue(baseBonus)) / perLevel;
                        targets[baseBonus] =
                            Mathf.Clamp(targetLevel, MinTargetLevel, MaxTargetLevel);
                    }
                }
            }
        }

        // Post-process-bounded needs and work-output needs extend untempered (curves bound the former; the latter have no ceiling to guard). Only
        // chance/factor stats keep the geometric tempering so they can't spiral toward 100%.
        private static float RetentionFor(SkillNeed need)
        {
            if (postProcessTargetLevel.ContainsKey(need) || untemperedNeeds.Contains(need))
            {
                return 1f;
            }
            return PawnSkillsReimaginedMod.Settings.topEndRetention;
        }

        // Single GetSkill lookup shared by the three prefixes; returns the vanilla-domain level for this need, or -1 to fall through to the
        // original. Post-processed needs stretch toward their curve's end level;
        private static float VanillaLevelFor(SkillNeed need, Pawn pawn)
        {
            if (pawn?.skills == null || need.skill == null)
            {
                return -1f;
            }
            if (!scannedNeeds.Contains(need))
            {
                BuildStatNeedSets(need);
            }
            int rank = SkillLevelUtility.EffectiveLevel(pawn.skills.GetSkill(need.skill));
            if (rank <= 0)
            {
                return 0f;
            }
            // Every stat stretches to the general setting. Curve-capped stats
            // (shooting, melee, dodge, tend quality) follow their own setting
            // instead, as far as their curve runs; a curve that ends early
            // (hunting stealth, cook speed) still reaches the general level.
            float general = GeneralTargetLevel;
            float target = postProcessTargetLevel.TryGetValue(need, out float t)
                ? Mathf.Min(Mathf.Max(t, general), CurveTargetLevel)
                : general;
            int max = Mathf.Max(20, PawnSkillsReimaginedMod.Settings.maxSkillLevel);
            return rank * target / max;
        }

        public static bool SkillNeedDirect_Prefix(SkillNeed_Direct __instance, Pawn pawn, ref float __result)
        {
            float vLevel = VanillaLevelFor(__instance, pawn);
            List<float> values = __instance.valuesPerLevel;
            if (vLevel < 0f || values == null || values.Count < 2)
            {
                return true; // vanilla fallback semantics
            }
            int last = values.Count - 1;
            if (vLevel <= last)
            {
                // Interpolate the (stepwise) vanilla list at the stretched level.
                int floor = Mathf.FloorToInt(vLevel);
                int ceil = Mathf.Min(floor + 1, last);
                __result = Mathf.Lerp(values[floor], values[ceil], vLevel - floor);
                return false;
            }
            float gradient = values[last] - values[last - 1];
            __result = values[last] + gradient *
                SkillLevelUtility.GrowthPastCurveEnd(vLevel - last, RetentionFor(__instance));
            return false;
        }

        public static bool SkillNeedBaseBonus_Prefix(SkillNeed_BaseBonus __instance, Pawn pawn, ref float __result)
        {
            float vLevel = VanillaLevelFor(__instance, pawn);
            if (vLevel < 0f)
            {
                return true;
            }
            float baseValue = baseBonusBaseValue(__instance);
            float perLevel = baseBonusPerLevel(__instance);
            float capped = Mathf.Min(vLevel, SkillLevelUtility.VanillaTop);
            __result = baseValue + perLevel * capped + perLevel *
                SkillLevelUtility.GrowthPastCurveEnd(vLevel - SkillLevelUtility.VanillaTop, RetentionFor(__instance));
            return false;
        }

        public static bool SkillNeedCurve_Prefix(SkillNeed_Curve __instance, Pawn pawn, ref float __result)
        {
            float vLevel = VanillaLevelFor(__instance, pawn);
            SimpleCurve curve = __instance.curve;
            if (vLevel < 0f || curve == null || curve.PointsCount < 2)
            {
                return true;
            }
            float lastX = curve[curve.PointsCount - 1].x;
            if (vLevel <= lastX)
            {
                __result = curve.Evaluate(vLevel);
                return false;
            }
            float atEnd = curve.Evaluate(lastX);
            float gradient = atEnd - curve.Evaluate(lastX - 1f);
            __result = atEnd + gradient *
                SkillLevelUtility.GrowthPastCurveEnd(vLevel - lastX, RetentionFor(__instance));
            return false;
        }

        // replace the game's base quality detminer with our own nonsense so pawns aren't at full power at 20 anymore.
        private const float QualityPeakCenter = 4.2f;      // vanilla's level-20 gaussian center
        private const float QualityMaxCenter = 5.4f;       // center at a fully maxed skill
        private const float QualityBaseCenter = 0.7f;      // vanilla's level-0 center
        private const float QualityEarlyExponent = 0.42f;  // < 1 -> fast early, decelerating toward the peak
        private const float QualityLegendaryCenter = 4.6f; // Legendary unlocks once the center passes this (just past vanilla's peak)

        public static bool Quality_Prefix(ref QualityCategory __result, Pawn pawn, SkillDef relevantSkill,
            bool consumeInspiration)
        {
            // Mechanoids use a fixed low skill and never level; leave them on the
            // vanilla path. Same for anything without our skill tracking.
            if (pawn == null || pawn.RaceProps.IsMechanoid || pawn.skills == null)
            {
                return true;
            }
            SkillRecord record = pawn.skills.GetSkill(relevantSkill);
            if (record == null)
            {
                return true;
            }

            bool inspired = consumeInspiration && pawn.InspirationDef == InspirationDefOf.Inspired_Creativity;
            QualityCategory quality = RollQuality(SkillLevelUtility.EffectiveLevel(record), inspired);

            // Ideology production-quality role offset (mirrors vanilla).
            if (ModsConfig.IdeologyActive && pawn.Ideo != null)
            {
                Precept_Role role = pawn.Ideo.GetRole(pawn);
                RoleEffect eff = role?.def?.roleEffects?.FirstOrDefault(e => e is RoleEffect_ProductionQualityOffset);
                if (eff != null)
                {
                    quality = AddQuality(quality, ((RoleEffect_ProductionQualityOffset)eff).offset);
                }
            }

            if (inspired)
            {
                pawn.mindState.inspirationHandler.EndInspiration(InspirationDefOf.Inspired_Creativity);
            }
            __result = quality;
            return false;
        }

        public static QualityCategory RollQuality(int rank, bool inspired)
        {
            float t = Mathf.Clamp01(rank / SkillLevelUtility.MaxSkillLevelFloat());
            float center = QualityCenter(t);
            int cap = center >= QualityLegendaryCenter ? 6 : 5;   // Masterwork until we clear vanilla's peak

            int value = Mathf.Clamp((int)Rand.GaussianAsymmetric(center, 0.6f, 0.8f), 0, cap);
            // Vanilla's Masterwork "second chance" reroll, kept for feel; with the
            // lifted cap it becomes the path into Legendary at the highest ranks.
            if (value == 5 && Rand.Value < 0.5f)
            {
                value = Mathf.Clamp((int)Rand.GaussianAsymmetric(center, 0.6f, 0.95f), 0, cap);
            }

            QualityCategory quality = (QualityCategory)value;
            return inspired ? AddQuality(quality, 2) : quality;
        }

        private static float QualityCenter(float t)
        {
            // Fraction of the skill cap at which quality reaches vanilla's peak,
            // from the setting (e.g. level 85 of a 100 cap -> 0.85; set to 20 for
            // near-vanilla timing). Clamped so it stays a valid sub-1 fraction.
            float peak = Mathf.Clamp(
                PawnSkillsReimaginedMod.Settings.qualityVanillaCapLevel / SkillLevelUtility.MaxSkillLevelFloat(),
                0.05f, 1f);
            if (t <= peak)
            {
                return QualityBaseCenter + (QualityPeakCenter - QualityBaseCenter) *
                    Mathf.Pow(t / peak, QualityEarlyExponent);
            }
            return QualityPeakCenter + (QualityMaxCenter - QualityPeakCenter) * (t - peak) / (1f - peak);
        }

        private static QualityCategory AddQuality(QualityCategory quality, int levels)
        {
            return (QualityCategory)Mathf.Clamp((int)quality + levels, 0, (int)QualityCategory.Legendary);
        }

        // --------------------------------------------------------------------
        // Level unclamping
        // --------------------------------------------------------------------

        public static int MaxSkillLevelInt()
        {
            return Mathf.Max(20, PawnSkillsReimaginedMod.Settings.maxSkillLevel);
        }

        // Swap the 20 fed into Mathf.Clamp(value, 0, 20) for the configured max
        // skill level. Applied to GetLevel, GetLevelForUI and the Level setter.
        public static IEnumerable<CodeInstruction> LevelClamp_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var list = instructions.ToList();
            var clampInt = AccessTools.Method(typeof(Mathf), nameof(Mathf.Clamp),
                new[] { typeof(int), typeof(int), typeof(int) });
            var maxLevel = AccessTools.Method(typeof(HarmonyPatches), nameof(MaxSkillLevelInt));
            for (int i = 0; i < list.Count - 1; i++)
            {
                if (list[i].opcode == OpCodes.Ldc_I4_S && list[i].OperandIs((sbyte)20) &&
                    list[i + 1].Calls(clampInt))
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = maxLevel;
                }
            }
            return list;
        }

        // GetLevelForUI above 20 falls out of the vanilla descriptor switch as
        // "Unknown"; reuse the top descriptor instead.
        public static void LevelDescriptor_Postfix(SkillRecord __instance, ref string __result)
        {
            if (__result == "Unknown" && __instance.GetLevelForUI() > 20)
            {
                __result = "Skill20".Translate();
            }
        }

        // --------------------------------------------------------------------
        // UI
        // --------------------------------------------------------------------

        // Make the vanilla skill list's fill bar span 0..maxSkillLevel instead
        // of 0..20, clamped for safety. (The level number itself is already
        // real - GetLevel is unclamped at the source.)
        public static IEnumerable<CodeInstruction> DrawSkill_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var list = instructions.ToList();
            var maxSkillLevel = AccessTools.Method(typeof(SkillLevelUtility), nameof(SkillLevelUtility.MaxSkillLevelFloat));
            var mathfMax = AccessTools.Method(typeof(Mathf), nameof(Mathf.Max), new[] { typeof(float), typeof(float) });
            var clamp01 = AccessTools.Method(typeof(Mathf), nameof(Mathf.Clamp01));

            bool sawFillConstant = false;
            for (int i = 0; i < list.Count; i++)
            {
                // The fill-bar divisor: level / 20f -> level / maxSkillLevel.
                if (list[i].opcode == OpCodes.Ldc_R4 && list[i].OperandIs(20f) &&
                    i + 1 < list.Count && list[i + 1].opcode == OpCodes.Div)
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = maxSkillLevel;
                    continue;
                }
                if (list[i].opcode == OpCodes.Ldc_R4 && list[i].OperandIs(0.01f))
                {
                    sawFillConstant = true;
                    continue;
                }
                if (sawFillConstant && list[i].Calls(mathfMax))
                {
                    list.Insert(i + 1, new CodeInstruction(OpCodes.Call, clamp01));
                    sawFillConstant = false;
                    i++;
                }
            }
            return list;
        }

        // <summary>Explain the rank, cap and point cost in the skill tooltip.</summary>
        public static void GetSkillDescription_Postfix(SkillRecord sk, ref string __result)
        {
            int level = SkillLevelUtility.EffectiveLevel(sk);
            int max = PawnSkillsReimaginedMod.Settings.maxSkillLevel;
            var passion = PointCosts.PassionOf(sk);
            __result += "\n\nRank " + level + " / " + max +
                        ". XP earned by this skill levels the pawn instead of the skill; higher passions earn faster.";
            if (passion != null)
            {
                __result += "\nRaising this skill costs " + PointCosts.CostFor(sk) +
                            " points (" + passion.label + ").";
            }
        }

        // <summary>Add the skill points tab to every humanlike race.</summary>
        private static void InjectSkillPointsTab()
        {
            foreach (ThingDef def in DefDatabase<ThingDef>.AllDefsListForReading)
            {
                if (def.race == null || !def.race.Humanlike)
                {
                    continue;
                }
                if (def.inspectorTabs == null)
                {
                    def.inspectorTabs = new List<System.Type>();
                }
                if (!def.inspectorTabs.Contains(typeof(ITab_SkillPoints)))
                {
                    def.inspectorTabs.Add(typeof(ITab_SkillPoints));
                }
                if (def.inspectorTabsResolved == null)
                {
                    def.inspectorTabsResolved = new List<InspectTabBase>();
                }
                if (!def.inspectorTabsResolved.Any(t => t is ITab_SkillPoints))
                {
                    def.inspectorTabsResolved.Add(InspectTabManager.GetSharedInstance(typeof(ITab_SkillPoints)));
                }
            }
        }
    }
}
