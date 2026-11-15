using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Interplanetary.AI;
using Interplanetary.AI.Trajectories;
using Interplanetary.GameEngine;
using InterplanetaryAI.Brain;
using Interplanetary.PlayerDataManagement;
using Interplanetary.Prefabs;
using Interplanetary.Weapons;

namespace InterplanetaryAI
{
    // Experimental, off by default ([Lasers] EnableLasers). The game ships an AI laser path that its
    // developers switched off (AIWeaponConstruction skips laser types; AIWeaponTargeting skips IsLaser).
    // Turning it on needs the bans lifted plus three fixes to the dormant code:
    //  1. AILaserTrajectoryWeapon.setBuildingsToTry indexes an empty valid-target list -> exception at turn start.
    //  2. AILaserTrajectoryWeapon.Update aims at m_buildingsToTry[m_currentLaserTargetIndex] (planet index used
    //     as a building index) -> wrong building or out of range.
    //  3. AITargetWeapons.CalculateTrajectory simulates a projectile from the laser's never-set shot input.
    // These patches are only installed when the switch is on.
    internal static class LaserPatches
    {
        private const string Unbanned = "type_LaserAllowedBySmarterAI";

        private static readonly FieldInfo s_valid = AccessTools.Field(typeof(AILaserTrajectoryWeapon), "m_validLaserTargets");
        private static readonly FieldInfo s_targetIndex = AccessTools.Field(typeof(AILaserTrajectoryWeapon), "m_currentLaserTargetIndex");
        private static readonly FieldInfo s_buildings = AccessTools.Field(typeof(AILaserTrajectoryWeapon), "m_buildingsToTry");
        private static readonly FieldInfo s_buildingIndex = AccessTools.Field(typeof(AILaserTrajectoryWeapon), "m_currentBuildingIndex");
        private static readonly FieldInfo s_weaponCore = AccessTools.Field(typeof(AITrajectoryWeapon), "m_core");
        private static readonly MethodInfo s_setTargetPlanet = AccessTools.PropertySetter(typeof(AILaserTrajectoryWeapon), "TargetPlanet");
        private static readonly MethodInfo s_setTargetPosition = AccessTools.PropertySetter(typeof(AILaserTrajectoryWeapon), "TargetLocalPosition");
        private static readonly FieldInfo s_toCalculate = AccessTools.Field(typeof(AITargetWeapons), "m_trajectoriesToCalculate");
        private static readonly MethodInfo s_isLaser = AccessTools.PropertyGetter(typeof(WeaponGameplayData), "IsLaser");

        private static readonly FieldInfo s_goalCore = AccessTools.Field(typeof(AIWeaponTargetingGoal), "m_core");
        private static readonly FieldInfo s_goalWeapons = AccessTools.Field(typeof(AIWeaponTargetingGoal), "m_weapons");
        private static readonly FieldInfo s_goalHitting = AccessTools.Field(typeof(AIWeaponTargetingGoal), "m_hittingWeapons");
        private static readonly FieldInfo s_goalMissing = AccessTools.Field(typeof(AIWeaponTargetingGoal), "m_missingWeapons");

        private static readonly FieldInfo s_handlerPlayer = AccessTools.Field(typeof(PlayerWeaponHandler), "m_playerData");

        internal const int PatchCount = 7;

        // v0.27.1 (Terra v0.27 #2): lasers stay out of the ordinary volley's lists, quota, call-off and history.
        internal static void StripLasers(List<AITrajectoryWeapon> hitting, List<AITrajectoryWeapon> missing)
        {
            if (hitting != null) hitting.RemoveAll(w => w is AILaserTrajectoryWeapon);
            if (missing != null) missing.RemoveAll(w => w is AILaserTrajectoryWeapon);
        }

        internal static int CountNonLasers(List<AITrajectoryWeapon> list)
        {
            int n = 0;
            if (list != null)
            {
                foreach (AITrajectoryWeapon w in list)
                {
                    if (!(w is AILaserTrajectoryWeapon)) n++;
                }
            }
            return n;
        }

        // v0.27.1 (Terra v0.27 #1): firing energy of the lasers that can fire this turn (built, powered).
        internal static int FiringReserve(PlayerData me)
        {
            int sum = 0;
            try
            {
                if (me == null || me.WeaponHandler == null || me.WeaponHandler.Weapons == null) return 0;
                foreach (WeaponGameplayData weapon in me.WeaponHandler.Weapons)
                {
                    if (weapon == null || !weapon.IsLaser || weapon.Building == null) continue;
                    if (weapon.Building.CurrentState != BaseBuilding.BuildingState.Normal || weapon.Building.Power == null || !weapon.Building.Power.HasPower) continue;
                    BuildingWeaponStats live = weapon.Building.Stats != null ? weapon.Building.Stats.Weapons : null;
                    if (live != null) sum += Math.Max(0, (int)live.EnergyFiringCost);
                }
            }
            catch (Exception e)
            {
                ReportOnce("laser-reserve", e);
                return int.MaxValue / 2; // Terra v0.27.1 #6: a failed count keeps the whole reservation (nothing is released)
            }
            return sum;
        }

        // v0.27.1 (Terra v0.27 #6): what a Smarter AI's laser actually paid (the game checks the energy here).
        private static void LaserPaidPrefix(PlayerWeaponHandler __instance, out int __state)
        {
            __state = -1;
            try
            {
                PlayerData me = s_handlerPlayer != null ? s_handlerPlayer.GetValue(__instance) as PlayerData : null;
                if (me != null && Plugin.Active && Plugin.IsSmart(me)) __state = me.ResourceHandler.Energy;
            }
            catch (Exception e)
            {
                ReportOnce("laser-paid-snapshot", e);
            }
        }

        private static void LaserPaidPostfix(PlayerWeaponHandler __instance, WeaponGameplayData weapon, PlayerWeaponTargetingResult __result, int __state)
        {
            if (__state < 0) return;
            try
            {
                PlayerData me = s_handlerPlayer.GetValue(__instance) as PlayerData;
                bool paid = __result != null && __result.IsFirstPhaseTargeted;
                Plugin.WriteDecision(new Json().Str("e", "laser-paid").Int("t", GameManager.CurrentTurn).Str("ai", me.UserNickName)
                    .Str("wid", weapon != null && weapon.WeaponData != null ? weapon.WeaponData.id.Value : "").Bool("paid", paid)
                    .Int("energyPaid", Math.Max(0, __state - me.ResourceHandler.Energy)).ToString());
            }
            catch (Exception e)
            {
                ReportOnce("laser-paid", e);
            }
        }

        private static readonly HashSet<string> s_reportedErrors = new HashSet<string>();

        // ---- v0.27: lasers and the firing lists -------------------------------------------------
        // Runs after the hold-fire / accuracy prefix (Priority.Last). That prefix clears the lists on a held turn and
        // shapes them for the accuracy quota; neither applies to a laser. Here every laser leaves both lists, and each
        // laser that found its primary target goes back into the hitting list when LaserPolicy.MayFire.
        private static void GoalLasersPrefix(AIWeaponTargetingGoal __instance)
        {
            try
            {
                if (!Plugin.Active || __instance.AreWeaponsTargeted) return;
                AICore core = s_goalCore.GetValue(__instance) as AICore;
                if (core == null || core.PlayerData == null || !Plugin.IsSmart(core.PlayerData)) return;
                List<AITrajectoryWeapon> hitting = s_goalHitting.GetValue(__instance) as List<AITrajectoryWeapon>;
                List<AITrajectoryWeapon> missing = s_goalMissing.GetValue(__instance) as List<AITrajectoryWeapon>;
                List<AITrajectoryWeapon> all = s_goalWeapons.GetValue(__instance) as List<AITrajectoryWeapon>;
                if (hitting == null || all == null) return;
                StripLasers(hitting, missing);
                bool mayFire = StrategyPatches.LasersMayFire(core.PlayerData.PlayerID);
                int lasers = 0, aimed = 0, selected = 0;
                foreach (AITrajectoryWeapon w in all)
                {
                    AILaserTrajectoryWeapon laser = w as AILaserTrajectoryWeapon;
                    if (laser == null) continue;
                    lasers++;
                    if (!laser.HasFoundPrimaryTargetTrajectory || laser.TargetPlanet == null) continue;
                    aimed++;
                    if (!mayFire || hitting.Contains(w)) continue;
                    hitting.Add(w);
                    selected++;
                }
                if (lasers > 0)
                {
                    Plugin.WriteDecision(new Json().Str("e", "laser-fire").Int("t", GameManager.CurrentTurn).Str("ai", core.PlayerData.UserNickName)
                        .Int("lasers", lasers).Int("aimed", aimed).Int("selected", selected).Bool("mayFire", mayFire)
                        .Int("reserve", FiringReserve(core.PlayerData)).ToString());
                }
            }
            catch (Exception e)
            {
                ReportOnce("laser-goal", e);
            }
        }

        // ---- lift the bans --------------------------------------------------------------------

        private static IEnumerable<CodeInstruction> UnbanLaserTypesTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            int replaced = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                string text = instruction.operand as string;
                yield return instruction;
                if (text == "type_Laser" || text == "type_EMPLaser" || text == "type_SolarLaser")
                {
                    // The ban string stays; MaybeUnban swaps it for a never-matching one only in offline games.
                    yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call, AccessTools.Method(typeof(LaserPatches), "MaybeUnban"));
                    replaced++;
                }
            }
            s_constructionMatches = replaced;
            Plugin.Log.LogInfo("Lasers: construction ban lifted (" + replaced + " of 3 type checks).");
        }

        private static IEnumerable<CodeInstruction> TargetLasersTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            int replaced = 0;
            MethodInfo neverSkip = AccessTools.Method(typeof(LaserPatches), "NeverSkip");
            foreach (CodeInstruction instruction in instructions)
            {
                if ((instruction.opcode == System.Reflection.Emit.OpCodes.Callvirt || instruction.opcode == System.Reflection.Emit.OpCodes.Call)
                    && Equals(instruction.operand, s_isLaser))
                {
                    instruction.opcode = System.Reflection.Emit.OpCodes.Call;
                    instruction.operand = neverSkip;
                    replaced++;
                }
                yield return instruction;
            }
            s_targetingMatches = replaced;
            Plugin.Log.LogInfo("Lasers: targeting skip lifted (" + replaced + " of 1 IsLaser checks).");
        }

        private static int s_constructionMatches;
        private static int s_targetingMatches;

        public static string MaybeUnban(string bannedType)
        {
            return Plugin.Active ? Unbanned : bannedType;
        }

        // Replaces the IsLaser skip in AIWeaponTargeting.BeginTurn: lasers are targeted only in offline games.
        public static bool NeverSkip(WeaponGameplayData weapon)
        {
            return Plugin.Active ? false : weapon.IsLaser;
        }

        // ---- fix 1: empty valid-target list -------------------------------------------------

        private static bool SetBuildingsToTryPrefix(AILaserTrajectoryWeapon __instance)
        {
            try
            {
                List<LaserValidTarget> targets = s_valid.GetValue(__instance) as List<LaserValidTarget>;
                if (targets == null)
                {
                    targets = new List<LaserValidTarget>();
                    s_valid.SetValue(__instance, targets);
                }
                int index = (int)s_targetIndex.GetValue(__instance);
                List<BaseBuilding> buildings = new List<BaseBuilding>();
                if (index < targets.Count && targets[index].CelestialBody != null && targets[index].CelestialBody.Player != null)
                {
                    buildings = targets[index].CelestialBody.Player.BuildingHandler.Buildings;
                }
                s_buildings.SetValue(__instance, buildings);
                s_buildingIndex.SetValue(__instance, 0);
            }
            catch (Exception e)
            {
                ReportOnce("laser-targets", e);
                s_buildings.SetValue(__instance, new List<BaseBuilding>());
                s_buildingIndex.SetValue(__instance, 0);
            }
            return false;
        }

        // ---- fix 2: one building per frame, aiming at the building actually tested ------------

        private static bool UpdatePrefix(AILaserTrajectoryWeapon __instance)
        {
            try
            {
                if (__instance.HasFoundPrimaryTargetTrajectory || __instance.IsTurnOver) return false;
                List<LaserValidTarget> targets = s_valid.GetValue(__instance) as List<LaserValidTarget>;
                List<BaseBuilding> buildings = s_buildings.GetValue(__instance) as List<BaseBuilding>;
                if (targets == null || buildings == null)
                {
                    __instance.IsTurnOver = true;
                    return false;
                }
                int targetIndex = (int)s_targetIndex.GetValue(__instance);
                int buildingIndex = (int)s_buildingIndex.GetValue(__instance);
                if (targetIndex >= targets.Count)
                {
                    __instance.IsTurnOver = true;
                    return false;
                }
                if (buildingIndex >= buildings.Count)
                {
                    s_targetIndex.SetValue(__instance, targetIndex + 1);
                    if (targetIndex + 1 >= targets.Count) __instance.IsTurnOver = true;
                    else SetBuildingsToTryPrefix(__instance);
                    return false;
                }

                AICore core = (AICore)s_weaponCore.GetValue(__instance);
                CelestialBody planet = targets[targetIndex].CelestialBody;
                BaseBuilding building = buildings[buildingIndex];
                s_buildingIndex.SetValue(__instance, buildingIndex + 1);
                if (planet == null || planet == core.Planet || building == null || building.CurrentState != BaseBuilding.BuildingState.Normal) return false;
                // Visible only: IsBuildingVisible also accepts Shadow (last-known) buildings, whose live position is hidden information.
                if (core.PlayerData.IntelHandler.GetBuildingVisibility(building) != BuildingIntelVisibility.Visible) return false;
                if (!__instance.WeaponTargeting.findLaserTrajectory(__instance, planet, building)) return false;

                bool primary = planet == __instance.TargetEnemy;
                if (primary || !__instance.HasFoundSecondaryTargetTrajectory)
                {
                    s_setTargetPlanet.Invoke(__instance, new object[] { planet });
                    s_setTargetPosition.Invoke(__instance, new object[] { building.transform.localPosition });
                }
                if (primary) __instance.HasFoundPrimaryTargetTrajectory = true;
                else __instance.HasFoundSecondaryTargetTrajectory = true;
            }
            catch (Exception e)
            {
                ReportOnce("laser-update", e);
                __instance.IsTurnOver = true;
            }
            return false;
        }

        // ---- fix 3: lasers skip the projectile simulation at end of turn -----------------------

        private static bool CalculateTrajectoryPrefix(AITargetWeapons __instance, AITrajectoryCalculationInput input)
        {
            if (!(input.Weapon is AILaserTrajectoryWeapon)) return true;
            // targetWeapons() fires lasers from TargetPlanet/TargetLocalPosition and ignores CompletedResults.
            s_toCalculate.SetValue(__instance, (int)s_toCalculate.GetValue(__instance) - 1);
            return false;
        }

        internal static int Install(Harmony harmony)
        {
            int installed = 0;
            installed += Patch(harmony, AccessTools.Method(typeof(AIWeaponConstruction), "TryConstructWeapon"), null, "UnbanLaserTypesTranspiler");
            installed += Patch(harmony, AccessTools.Method(typeof(AIWeaponTargeting), "BeginTurn"), null, "TargetLasersTranspiler");
            installed += Patch(harmony, AccessTools.Method(typeof(AILaserTrajectoryWeapon), "setBuildingsToTry"), "SetBuildingsToTryPrefix", null);
            installed += Patch(harmony, AccessTools.Method(typeof(AILaserTrajectoryWeapon), "Update"), "UpdatePrefix", null);
            installed += Patch(harmony, AccessTools.Method(typeof(AITargetWeapons), "CalculateTrajectory"), "CalculateTrajectoryPrefix", null);
            if (s_goalCore != null && s_goalWeapons != null && s_goalHitting != null && s_goalMissing != null)
                installed += Patch(harmony, AccessTools.Method(typeof(AIWeaponTargetingGoal), "TargetWeapons"), "GoalLasersPrefix", null, Priority.Last);
            if (s_handlerPlayer != null)
                installed += PatchPair(harmony, AccessTools.Method(typeof(PlayerWeaponHandler), "CompleteLaserFirstPhaseTargeting"), "LaserPaidPrefix", "LaserPaidPostfix");
            if (installed == PatchCount && (s_constructionMatches != 3 || s_targetingMatches != 1))
            {
                Plugin.Log.LogError("Lasers: IL did not match (construction " + s_constructionMatches + "/3, targeting " + s_targetingMatches + "/1).");
                installed = 0;
            }
            if (installed < PatchCount)
            {
                Plugin.Log.LogError("Lasers: only " + installed + " of " + PatchCount + " laser patches installed; removing them so the native ban stays intact.");
                harmony.UnpatchSelf(); // dedicated instance: removes only the laser patches
                return 0;
            }
            return installed;
        }

        private static int PatchPair(Harmony harmony, MethodInfo target, string prefix, string postfix)
        {
            try
            {
                if (target == null) return 0;
                harmony.Patch(target, prefix: new HarmonyMethod(typeof(LaserPatches), prefix), postfix: new HarmonyMethod(typeof(LaserPatches), postfix));
                return 1;
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Lasers: patch on " + target + " failed: " + e);
                return 0;
            }
        }

        private static int Patch(Harmony harmony, MethodInfo target, string prefix, string transpiler, int priority = -1)
        {
            try
            {
                if (target == null) return 0;
                HarmonyMethod pre = prefix == null ? null : new HarmonyMethod(typeof(LaserPatches), prefix);
                if (pre != null && priority >= 0) pre.priority = priority;
                HarmonyMethod trans = transpiler == null ? null : new HarmonyMethod(typeof(LaserPatches), transpiler);
                harmony.Patch(target, prefix: pre, transpiler: trans);
                return 1;
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Lasers: patch on " + target + " failed: " + e);
                return 0;
            }
        }

        private static void ReportOnce(string hook, Exception e)
        {
            if (s_reportedErrors.Add(hook))
            {
                Plugin.Log.LogError("Hook '" + hook + "' failed (reported once): " + e);
            }
        }
    }
}
