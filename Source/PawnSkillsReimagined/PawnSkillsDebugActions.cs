using System.Collections.Generic;
using HarmonyLib;
using LudeonTK;
using RimWorld;
using Verse;

namespace PawnSkillsReimagined
{
    // Dev-mode tools for testing and for fixing pawns if their level or points
    // ever end up wrong. Each entry appears in the debug actions menu under the
    // "Pawn Skills Reimagined" category; select one, then click a pawn to apply.
    public static class PawnSkillsDebugActions
    {
        private const string Category = "Pawn Skills Reimagined";
        private const DebugActionType PerPawn = DebugActionType.ToolMapForPawns;
        private const AllowedGameStates OnMap = AllowedGameStates.PlayingOnMap;

        [DebugAction(Category, "Skill points: +1", actionType = PerPawn, allowedGameStates = OnMap)]
        private static void AddPoint(Pawn p) => Apply(p, comp => comp.AddSkillPoints(p, 1));

        [DebugAction(Category, "Skill points: -1", actionType = PerPawn, allowedGameStates = OnMap)]
        private static void RemovePoint(Pawn p) => Apply(p, comp => comp.AddSkillPoints(p, -1));

        [DebugAction(Category, "Skill points: +5", actionType = PerPawn, allowedGameStates = OnMap)]
        private static void AddFivePoints(Pawn p) => Apply(p, comp => comp.AddSkillPoints(p, 5));

        [DebugAction(Category, "Skill points: -5", actionType = PerPawn, allowedGameStates = OnMap)]
        private static void RemoveFivePoints(Pawn p) => Apply(p, comp => comp.AddSkillPoints(p, -5));

        [DebugAction(Category, "Level: +1 (with points)", actionType = PerPawn, allowedGameStates = OnMap)]
        private static void AddLevelWithPoints(Pawn p) => Apply(p, comp => comp.AddLevels(p, 1));

        [DebugAction(Category, "Level: -1 (with points)", actionType = PerPawn, allowedGameStates = OnMap)]
        private static void RemoveLevelWithPoints(Pawn p) => Apply(p, comp => comp.AddLevels(p, -1));

        [DebugAction(Category, "Level: +1 (no points)", actionType = PerPawn, allowedGameStates = OnMap)]
        private static void AddLevelNoPoints(Pawn p) => Apply(p, comp => comp.AddLevelsNoPoints(p, 1));

        [DebugAction(Category, "Level: -1 (no points)", actionType = PerPawn, allowedGameStates = OnMap)]
        private static void RemoveLevelNoPoints(Pawn p) => Apply(p, comp => comp.AddLevelsNoPoints(p, -1));

        [DebugAction(Category, "Expertise points: +1", actionType = PerPawn, allowedGameStates = OnMap)]
        private static void AddExpertisePoint(Pawn p) => ApplyExpertise(p, comp => comp.AddExpertisePoints(p, 1));

        [DebugAction(Category, "Expertise points: -1", actionType = PerPawn, allowedGameStates = OnMap)]
        private static void RemoveExpertisePoint(Pawn p) => ApplyExpertise(p, comp => comp.AddExpertisePoints(p, -1));

        [DebugAction(Category, "Expertise points: +5", actionType = PerPawn, allowedGameStates = OnMap)]
        private static void AddFiveExpertisePoints(Pawn p) => ApplyExpertise(p, comp => comp.AddExpertisePoints(p, 5));

        [DebugAction(Category, "Expertise points: -5", actionType = PerPawn, allowedGameStates = OnMap)]
        private static void RemoveFiveExpertisePoints(Pawn p) => ApplyExpertise(p, comp => comp.AddExpertisePoints(p, -5));

        [DebugAction(Category, "Respec points: +1", actionType = PerPawn, allowedGameStates = OnMap)]
        private static void AddRespecPoint(Pawn p) => ApplyRespec(p, comp => comp.AddRespecPoints(p, 1));

        [DebugAction(Category, "Respec points: -1", actionType = PerPawn, allowedGameStates = OnMap)]
        private static void RemoveRespecPoint(Pawn p) => ApplyRespec(p, comp => comp.AddRespecPoints(p, -1));

        // Refunds spends made before purchase tracking existed (mod updated
        // mid-save); capped by the pawn's untracked spent points. Free.
        [DebugAction(Category, "Legacy respec (pre-update spends)", actionType = PerPawn, allowedGameStates = OnMap)]
        private static void LegacyRespec(Pawn p)
        {
            PawnSkillsReimaginedGameComponent comp = PawnSkillsReimaginedGameComponent.Instance;
            if (comp == null || p == null)
            {
                return;
            }
            string result = comp.LegacyRespec(p);
            if (p.Spawned && p.Map != null)
            {
                MoteMaker.ThrowText(p.DrawPos, p.Map, "Refunded " + result);
            }
        }

        // Vanilla's private skill roller, the same one VPE's mind wipe calls.
        private static readonly System.Reflection.MethodInfo GenerateSkills =
            AccessTools.Method(typeof(PawnGenerator), "GenerateSkills");

        // Resets a pawn the way VPE's mind wipe does, skills only (memories,
        // relations, faction and ideo untouched): passions are saved, the skill
        // tracker is replaced (which also drops VSE expertise, as mind wipe does),
        // skills are re-rolled by vanilla's generator and the passions restored.
        // Our GenerateSkills postfix then resets level, XP, points, decay floors
        // and purchase records and seeds fresh starting XP; banked respecs are
        // kept (at least 1 for colonists). For pawns imported with progress
        // (Pawn Editor) or anyone a player wants to start over.
        [DebugAction(Category, "Reset as newly generated", actionType = PerPawn, allowedGameStates = OnMap)]
        private static void ResetAsNew(Pawn p)
        {
            if (p?.skills?.skills == null || GenerateSkills == null)
            {
                return;
            }
            Apply(p, comp => RerollSkills(p));
        }

        // As "Reset as newly generated", but with no starting XP: the pawn ends at
        // level 1 with its backstory skills and nothing to spend. NPCs' auto-spent
        // ranks are stripped back to the backstory base too, so nothing is free.
        [DebugAction(Category, "Reset to level 1 (no starting XP)", actionType = PerPawn, allowedGameStates = OnMap)]
        private static void ResetToLevelOne(Pawn p)
        {
            if (p?.skills?.skills == null || GenerateSkills == null)
            {
                return;
            }
            Apply(p, comp =>
            {
                RerollSkills(p);
                List<BackstoryDef> backstories = p.story?.AllBackstories;
                foreach (SkillRecord record in p.skills.skills)
                {
                    record.levelInt = HarmonyPatches.BackstorySkillBase(backstories, record.def);
                    record.xpSinceLastLevel = 0f;
                }
                comp.GetProgressOrNull(p)?.ResetForNewSkills();
            });
        }

        // The skill half of VPE's mind wipe: save passions, replace the tracker,
        // re-roll through vanilla's generator (our postfix resets progress and
        // seeds starting XP), restore passions.
        private static void RerollSkills(Pawn p)
        {
            var passions = new Dictionary<SkillDef, Passion>();
            foreach (SkillRecord record in p.skills.skills)
            {
                passions[record.def] = record.passion;
            }
            p.skills = new Pawn_SkillTracker(p);
            GenerateSkills.Invoke(null, new object[] { p, new PawnGenerationRequest(p.kindDef, p.Faction) });
            foreach (KeyValuePair<SkillDef, Passion> kvp in passions)
            {
                SkillRecord record = p.skills.GetSkill(kvp.Key);
                if (record != null)
                {
                    record.passion = kvp.Value;
                }
            }
            SkillPointsPanel.InvalidateCaches();
        }

        // Runs the change, then floats the resulting level/point totals over the
        // pawn so the effect is visible immediately.
        private static void Apply(Pawn pawn, System.Action<PawnSkillsReimaginedGameComponent> change)
        {
            PawnSkillsReimaginedGameComponent comp = PawnSkillsReimaginedGameComponent.Instance;
            if (comp == null || pawn == null)
            {
                return;
            }
            change(comp);
            if (pawn.Spawned && pawn.Map != null)
            {
                PawnProgress p = comp.For(pawn);
                MoteMaker.ThrowText(pawn.DrawPos, pawn.Map,
                    "Lv " + p.level + "  |  " + comp.AvailableFor(pawn) + " pts");
            }
        }

        // As Apply, but floats the banked-respec count instead.
        private static void ApplyRespec(Pawn pawn, System.Action<PawnSkillsReimaginedGameComponent> change)
        {
            PawnSkillsReimaginedGameComponent comp = PawnSkillsReimaginedGameComponent.Instance;
            if (comp == null || pawn == null)
            {
                return;
            }
            change(comp);
            if (pawn.Spawned && pawn.Map != null)
            {
                MoteMaker.ThrowText(pawn.DrawPos, pawn.Map,
                    comp.RespecPointsFor(pawn) + " respecs");
            }
        }

        // As Apply, but floats the expertise-point balance instead.
        private static void ApplyExpertise(Pawn pawn, System.Action<PawnSkillsReimaginedGameComponent> change)
        {
            PawnSkillsReimaginedGameComponent comp = PawnSkillsReimaginedGameComponent.Instance;
            if (comp == null || pawn == null)
            {
                return;
            }
            change(comp);
            if (pawn.Spawned && pawn.Map != null)
            {
                MoteMaker.ThrowText(pawn.DrawPos, pawn.Map,
                    comp.AvailableExpertisePoints(pawn) + " expertise pts");
            }
        }
    }
}
