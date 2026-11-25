using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace PawnSkillsReimagined
{
    // Bill "allowed skill range" runs 0..max skill level instead of 0..20.
    //
    // The range is plain data that vanilla and other mods read and copy as-is
    // (Better Workbench Management, Colony Groups, bill copy/paste), so rather
    // than reinterpret values at check time, the stored range itself is moved
    // onto the new scale:
    //  - new bills default to 0..cap (Bill constructors);
    //  - the bill dialog's slider is 0..cap (one literal in DoWindowContents);
    //  - on load, a range whose max sat at the top of the scale it was saved
    //    under (20 for vanilla/older saves, or the cap recorded with the bill)
    //    is moved to the current cap - "top of the slider" keeps meaning "no
    //    upper limit". Older versions of this mod clamped the checked level to
    //    20, so a saved max of 20 already meant "20 and up";
    //  - a mid-game cap change re-tops existing bills when settings close.
    // Since skill levels can't exceed the cap, vanilla's own check then needs
    // no help, nor does any mod that compares levels to the range itself.
    public static class BillSkillRange
    {
        private const int VanillaMax = 20;
        private const string CapKey = "PSR_skillRangeCap";

        // Cap the bills currently on maps are scaled to, for re-topping them
        // when the setting changes mid-game.
        private static int appliedCap;

        // Most Skilled Bill hides this slider (drawing its own options) only when
        // it is exactly 0..20, so its bills keep that slider.
        private static Func<Bill, bool> isMostSkilledOnly;

        // Better Workbench Management's per-workbench restriction keeps its own
        // copy of the range (default 0..20) and stamps it onto new bills.
        private static AccessTools.FieldRef<object, IntRange> bwmRange;

        public static int Cap => HarmonyPatches.MaxSkillLevelInt();

        public static void Patch(Harmony harmony)
        {
            appliedCap = Cap;
            Type self = typeof(BillSkillRange);

            foreach (ConstructorInfo ctor in AccessTools.GetDeclaredConstructors(typeof(Bill)))
            {
                harmony.Patch(ctor, postfix: new HarmonyMethod(self, nameof(BillCtor_Postfix)));
            }
            harmony.Patch(AccessTools.Method(typeof(Bill), nameof(Bill.ExposeData)),
                postfix: new HarmonyMethod(self, nameof(BillExposeData_Postfix)));
            harmony.Patch(AccessTools.Method(typeof(Dialog_BillConfig), nameof(Dialog_BillConfig.DoWindowContents)),
                transpiler: new HarmonyMethod(self, nameof(Slider_Transpiler)));

            PatchMostSkilledBill();
            PatchBetterWorkbenches(harmony);

            PawnSkillsReimaginedEvents.SettingsClosed += RetopBillsOnMaps;
        }

        // Move a range saved on a 0..savedCap scale onto 0..cap.
        public static void Rescale(ref IntRange range, int savedCap)
        {
            int cap = Cap;
            int max = range.max >= savedCap ? cap : Math.Min(range.max, cap);
            range = new IntRange(Math.Min(range.min, max), max);
        }

        public static void BillCtor_Postfix(Bill __instance)
        {
            __instance.allowedSkillRange = new IntRange(0, Cap);
        }

        // Runs inside the bill's own save node (Bill_Production etc. call base).
        public static void BillExposeData_Postfix(Bill __instance)
        {
            ExposeScale(ref __instance.allowedSkillRange);
        }

        private static void ExposeScale(ref IntRange range)
        {
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                int cap = Cap;
                Scribe_Values.Look(ref cap, CapKey, -1, forceSave: true);
            }
            else if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                int savedCap = VanillaMax; // absent: vanilla or an older version of this mod
                Scribe_Values.Look(ref savedCap, CapKey, VanillaMax);
                Rescale(ref range, savedCap);
            }
        }

        // listing.IntRange(ref bill.allowedSkillRange, 0, 20): the 20 becomes
        // SliderMax(this.bill).
        public static IEnumerable<CodeInstruction> Slider_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo intRange = AccessTools.Method(typeof(Listing_Standard), nameof(Listing_Standard.IntRange));
            FieldInfo billField = AccessTools.Field(typeof(Dialog_BillConfig), "bill");
            MethodInfo sliderMax = AccessTools.Method(typeof(BillSkillRange), nameof(SliderMax));
            List<CodeInstruction> codes = new List<CodeInstruction>(instructions);
            bool swapped = false;
            for (int i = 0; i < codes.Count - 1; i++)
            {
                CodeInstruction c = codes[i];
                if (c.opcode == OpCodes.Ldc_I4_S && c.OperandIs((sbyte)VanillaMax) && codes[i + 1].Calls(intRange))
                {
                    var load = new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(c);
                    codes[i] = load;
                    codes.Insert(i + 1, new CodeInstruction(OpCodes.Ldfld, billField));
                    codes.Insert(i + 2, new CodeInstruction(OpCodes.Call, sliderMax));
                    swapped = true;
                    break;
                }
            }
            if (!swapped)
            {
                Log.Warning("[Pawn Skills Reimagined] Bill skill-range slider not found; it stays 0-20.");
            }
            return codes;
        }

        public static int SliderMax(Bill bill)
        {
            if (isMostSkilledOnly != null && bill != null && isMostSkilledOnly(bill))
            {
                return VanillaMax;
            }
            return Cap;
        }

        private static void PatchMostSkilledBill()
        {
            if (!ModsConfig.IsActive("Matheus.MostSkilledBill"))
            {
                return;
            }
            MethodInfo m = AccessTools.Method("MostSkilledBill.BillExtensions:IsMostSkilledOnly", new[] { typeof(Bill) });
            if (m == null)
            {
                Log.Warning("[Pawn Skills Reimagined] Most Skilled Bill is active but its bill flag was not found.");
                return;
            }
            isMostSkilledOnly = (Func<Bill, bool>)Delegate.CreateDelegate(typeof(Func<Bill, bool>), m);
        }

        private static void PatchBetterWorkbenches(Harmony harmony)
        {
            Type data = ModsConfig.IsActive("falconne.BWM")
                ? AccessTools.TypeByName("ImprovedWorkbenches.WorktableRestrictionData")
                : null;
            FieldInfo field = data == null ? null : AccessTools.Field(data, "restrictionAllowedSkillRange");
            if (field == null || field.FieldType != typeof(IntRange))
            {
                if (ModsConfig.IsActive("falconne.BWM"))
                {
                    Log.Warning("[Pawn Skills Reimagined] Better Workbench Management's workbench restriction was not " +
                                "found; its skill range stays 0-20.");
                }
                return;
            }
            bwmRange = AccessTools.FieldRefAccess<object, IntRange>(field);
            foreach (ConstructorInfo ctor in AccessTools.GetDeclaredConstructors(data))
            {
                harmony.Patch(ctor, postfix: new HarmonyMethod(typeof(BillSkillRange), nameof(BwmCtor_Postfix)));
            }
            MethodInfo expose = AccessTools.DeclaredMethod(data, "ExposeData");
            if (expose != null)
            {
                harmony.Patch(expose, postfix: new HarmonyMethod(typeof(BillSkillRange), nameof(BwmExposeData_Postfix)));
            }
        }

        public static void BwmCtor_Postfix(object __instance)
        {
            bwmRange(__instance) = new IntRange(0, Cap);
        }

        public static void BwmExposeData_Postfix(object __instance)
        {
            ExposeScale(ref bwmRange(__instance));
        }

        // The max skill level changed while a game is running: re-top bills that
        // were at the old top so "no upper limit" survives. Bills are loaded onto
        // the current cap anyway, so this only matters within the session.
        private static void RetopBillsOnMaps()
        {
            int cap = Cap;
            if (cap == appliedCap)
            {
                return;
            }
            int oldCap = appliedCap;
            appliedCap = cap;
            if (Current.Game?.Maps == null)
            {
                return;
            }
            foreach (Map map in Current.Game.Maps)
            {
                foreach (Thing thing in map.listerThings.ThingsInGroup(ThingRequestGroup.PotentialBillGiver))
                {
                    if (thing is IBillGiver giver && giver.BillStack?.Bills != null)
                    {
                        foreach (Bill bill in giver.BillStack.Bills)
                        {
                            Rescale(ref bill.allowedSkillRange, oldCap);
                        }
                    }
                }
            }
        }
    }
}
