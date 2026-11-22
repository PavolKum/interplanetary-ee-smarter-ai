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

        private static readonly FieldInfo s_coreTargeting = AccessTools.Field(typeof(AICore), "m_weaponTargeting");
        private static readonly FieldInfo s_moduleCore = AccessTools.Field(typeof(AIModule), "m_core");
        private static readonly FieldInfo s_targetableWeapons = AccessTools.Field(typeof(AIWeaponTargeting), "m_targetableWeapons");

        private static readonly FieldInfo s_handlerPlayer = AccessTools.Field(typeof(PlayerWeaponHandler), "m_playerData");

        // playerId -> { turn, count } of lasers marked idle at AssignLaserTargets solely because all LOS planets were shielded.
        private static readonly Dictionary<int, int[]> s_suppressedIdle = new Dictionary<int, int[]>();

        internal const int PatchCount = 10;

        // Only regular Lasers (wea_Laser) are stopped at 1.0 by Shield Defense; Solar Laser is a superweapon stopped only
        // by City Barrier (0.5), so shield suppression targets wea_Laser specifically.
        internal static bool IsRegularLaser(WeaponGameplayData weapon)
        {
            return weapon != null && weapon.WeaponData != null && weapon.WeaponData.id.Value == "wea_Laser";
        }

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

        // v0.28: firing energy needed ONLY by lasers that have an active unsuppressed target (or a probe slot) this turn.
        // Fail-closed: returns int.MaxValue / 2 on reflection/runtime error so SuppressedLaserRelease releases nothing.
        internal static int ActiveFiringReserve(AICore core, ICollection<int> suppressedIds, int probeBudget)
        {
            if (core == null || core.PlayerData == null) return 0;
            if (!Plugin.SmartTargeting.Value) return FiringReserve(core.PlayerData);
            try
            {
                PlayerData me = core.PlayerData;
                if (me.WeaponHandler == null || me.WeaponHandler.Weapons == null) return 0;
                AIWeaponTargeting targeting = s_coreTargeting != null ? s_coreTargeting.GetValue(core) as AIWeaponTargeting : null;
                List<AITargetableWeapon> targetable = targeting != null && s_targetableWeapons != null
                    ? s_targetableWeapons.GetValue(targeting) as List<AITargetableWeapon> : null;
                if (targetable == null) return int.MaxValue / 2;

                Dictionary<WeaponGameplayData, AILaserTrajectoryWeapon> byWeapon = new Dictionary<WeaponGameplayData, AILaserTrajectoryWeapon>();
                foreach (AITargetableWeapon tw in targetable)
                {
                    if (tw != null && tw.Weapon != null && tw.TrajectoryWeapon is AILaserTrajectoryWeapon)
                        byWeapon[tw.Weapon] = (AILaserTrajectoryWeapon)tw.TrajectoryWeapon;
                }

                List<int> alwaysReserved = new List<int>();
                List<int> suppressedOnly = new List<int>();
                foreach (WeaponGameplayData weapon in me.WeaponHandler.Weapons)
                {
                    if (weapon == null || !weapon.IsLaser || weapon.Building == null) continue;
                    if (weapon.Building.CurrentState != BaseBuilding.BuildingState.Normal || weapon.Building.Power == null || !weapon.Building.Power.HasPower) continue;
                    BuildingWeaponStats live = weapon.Building.Stats != null ? weapon.Building.Stats.Weapons : null;
                    int cost = live != null ? Math.Max(0, (int)live.EnergyFiringCost) : 0;
                    if (cost <= 0) continue;

                    AILaserTrajectoryWeapon laser;
                    if (!byWeapon.TryGetValue(weapon, out laser) || laser == null)
                    {
                        alwaysReserved.Add(cost); // not in targeting list yet: keep conservatively reserved
                        continue;
                    }
                    if (laser.IsTurnOver || laser.TargetEnemy == null || laser.TargetEnemy.Player == null) continue; // idle
                    int targetId = laser.TargetEnemy.Player.PlayerID;
                    if (IsRegularLaser(weapon) && suppressedIds != null && suppressedIds.Contains(targetId))
                    {
                        // Terra v0.28.1 #2: if this probe laser also carries an unsuppressed fallback candidate in
                        // m_validLaserTargets, reserve it unconditionally so falling back cannot under-reserve a backup probe.
                        List<LaserValidTarget> valid = s_valid != null ? s_valid.GetValue(laser) as List<LaserValidTarget> : null;
                        bool hasFallback = valid != null && valid.Count > 1;
                        if (hasFallback) alwaysReserved.Add(cost);
                        else suppressedOnly.Add(cost);
                        continue;
                    }
                    alwaysReserved.Add(cost);
                }
                return LaserTargeting.ActiveLaserReserve(alwaysReserved, suppressedOnly, probeBudget);
            }
            catch (Exception e)
            {
                ReportOnce("laser-active-reserve", e);
                return int.MaxValue / 2;
            }
        }

        // v0.28: point each operational laser using explicit probe slots + L1b ordered LOS fallback (Terra v0.28 #2, #3).
        // Writes a NEW ordered list into m_validLaserTargets (never mutating the game-owned LaserTargetingData.ValidTargets).
        internal static void AssignLaserTargets(AICore core, List<AITargetableWeapon> weapons, List<CelestialBody> planets,
            List<EnemyView> enemies, int commitPlayerId, ICollection<int> suppressedIds, int probeBudget, bool allowFallback)
        {
            if (core == null || core.PlayerData == null || weapons == null || planets == null || enemies == null) return;
            try
            {
                List<EnemyView> sorted = new List<EnemyView>(enemies);
                sorted.Sort((a, b) => b.Score.CompareTo(a.Score));
                List<int> enemiesByScore = new List<int>(sorted.Count);
                foreach (EnemyView e in sorted) enemiesByScore.Add(e.PlayerId);

                Dictionary<int, CelestialBody> planetById = new Dictionary<int, CelestialBody>();
                foreach (CelestialBody p in planets)
                {
                    if (p != null && p.Player != null) planetById[p.Player.PlayerID] = p;
                }

                HashSet<WeaponGameplayData> registered = AiPatches.RegisteredWeapons(core.PlayerData);
                int probesAssigned = 0;
                int suppressedIdle = 0;
                foreach (AITargetableWeapon tw in weapons)
                {
                    if (tw == null || tw.Weapon == null) continue;
                    AILaserTrajectoryWeapon laser = tw.TrajectoryWeapon as AILaserTrajectoryWeapon;
                    if (laser == null) continue;
                    if (!registered.Contains(tw.Weapon) || !AiPatches.IsOperational(core.PlayerData, tw.Weapon)) continue;

                    List<LaserValidTarget> valid = s_valid != null ? s_valid.GetValue(laser) as List<LaserValidTarget> : null;
                    Dictionary<int, LaserValidTarget> entryById = new Dictionary<int, LaserValidTarget>();
                    HashSet<int> validLosIds = new HashSet<int>();
                    if (valid != null)
                    {
                        foreach (LaserValidTarget vt in valid)
                        {
                            if (vt != null && vt.CelestialBody != null && vt.CelestialBody.Player != null)
                            {
                                int pid = vt.CelestialBody.Player.PlayerID;
                                validLosIds.Add(pid);
                                if (!entryById.ContainsKey(pid)) entryById[pid] = vt;
                            }
                        }
                    }

                    bool regular = IsRegularLaser(tw.Weapon);
                    ICollection<int> effSuppressed = regular ? suppressedIds : null;
                    int effectiveProbeBudget = regular ? Math.Max(0, probeBudget) : 0;
                    bool isProbe;
                    int chosenId = LaserTargeting.PickLaserSlot(commitPlayerId, enemiesByScore, validLosIds, effSuppressed,
                        allowFallback, effectiveProbeBudget, ref probesAssigned, out isProbe);
                    CelestialBody chosenPlanet;
                    if (chosenId >= 0 && planetById.TryGetValue(chosenId, out chosenPlanet))
                    {
                        laser.TargetEnemy = chosenPlanet;
                        List<int> orderedIds = LaserTargeting.OrderLaserCandidates(chosenId, enemiesByScore, validLosIds, effSuppressed, allowFallback);
                        SetOrderedValidTargets(laser, orderedIds, entryById);
                    }
                    else if (effectiveProbeBudget > 0 && commitPlayerId >= 0 && validLosIds.Contains(commitPlayerId)
                        && planetById.TryGetValue(commitPlayerId, out chosenPlanet))
                    {
                        // No unsuppressed fallback exists and probes are wanted: keep commit in LOS as backup probe candidate
                        // (ActiveFiringReserve reserves only top probeBudget costs; GoalLasersPrefix caps at probeBudget).
                        laser.TargetEnemy = chosenPlanet;
                        SetOrderedValidTargets(laser, new List<int> { commitPlayerId }, entryById);
                    }
                    else
                    {
                        laser.TargetEnemy = null;
                        laser.IsTurnOver = true;
                        if (s_valid != null) s_valid.SetValue(laser, new List<LaserValidTarget>());
                        if (validLosIds.Count > 0 && effSuppressed != null) suppressedIdle++;
                    }
                }
                s_suppressedIdle[core.PlayerData.PlayerID] = new[] { GameManager.CurrentTurn, suppressedIdle };
            }
            catch (Exception e)
            {
                ReportOnce("laser-assign", e);
            }
        }

        // Assigns a brand-new list to m_validLaserTargets so the game's LaserTargetingData.ValidTargets is never mutated.
        private static void SetOrderedValidTargets(AILaserTrajectoryWeapon laser, List<int> orderedIds, Dictionary<int, LaserValidTarget> entryById)
        {
            List<LaserValidTarget> copy = new List<LaserValidTarget>(orderedIds.Count);
            foreach (int id in orderedIds)
            {
                LaserValidTarget vt;
                if (entryById.TryGetValue(id, out vt)) copy.Add(vt);
            }
            if (s_valid != null) s_valid.SetValue(laser, copy);
            if (s_targetIndex != null) s_targetIndex.SetValue(laser, 0);
            SetBuildingsToTryPrefix(laser);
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
                PlayerData me = core.PlayerData;
                bool mayFire = StrategyPatches.LasersMayFire(me.PlayerID);
                HashSet<int> suppressedIds = StrategyPatches.SuppressedLaserTargets(me.PlayerID);
                int probeBudget = StrategyPatches.LaserProbeBudget(me.PlayerID);
                int releasedLaserEnergy = StrategyPatches.ReleasedLaserEnergy(me.PlayerID);
                HashSet<WeaponGameplayData> registered = AiPatches.RegisteredWeapons(me);
                int lasers = 0, aimed = 0, selected = 0, suppressed = 0, suppressedIdle = 0, probed = 0;
                int[] idlePair;
                if (mayFire && s_suppressedIdle.TryGetValue(me.PlayerID, out idlePair) && idlePair[0] == GameManager.CurrentTurn)
                    suppressedIdle = idlePair[1];
                bool allowFallback = Plugin.LaserAllowFallback.Value;
                Dictionary<string, int> assignedByTarget = new Dictionary<string, int>();
                Dictionary<string, int> selectedByTarget = new Dictionary<string, int>();
                foreach (AITrajectoryWeapon w in all)
                {
                    AILaserTrajectoryWeapon laser = w as AILaserTrajectoryWeapon;
                    if (laser == null) continue;
                    WeaponGameplayData wd = laser.TargetableWeapon != null ? laser.TargetableWeapon.Weapon : null;
                    if (wd == null || !registered.Contains(wd) || !AiPatches.IsOperational(me, wd)) continue;
                    lasers++;
                    if (laser.TargetEnemy != null && laser.TargetEnemy.Player != null)
                        Increment(assignedByTarget, laser.TargetEnemy.Player.UserNickName);
                    // Terra v0.28 #3: accept a secondary fallback trajectory when primary planet had no visible building
                    // and LaserAllowFallback is enabled (ordered candidate list already excluded other shielded planets).
                    bool hasAim = laser.HasFoundPrimaryTargetTrajectory || (allowFallback && laser.HasFoundSecondaryTargetTrajectory);
                    if (!hasAim || laser.TargetPlanet == null || laser.TargetPlanet.Player == null) continue;
                    aimed++;
                    if (!mayFire || hitting.Contains(w)) continue;
                    int targetId = laser.TargetPlanet.Player.PlayerID;
                    string targetName = laser.TargetPlanet.Player.UserNickName;
                    bool isSuppressed = IsRegularLaser(wd) && suppressedIds != null && suppressedIds.Contains(targetId);
                    if (isSuppressed)
                    {
                        if (probed < probeBudget)
                        {
                            hitting.Add(w);
                            selected++;
                            probed++;
                            Increment(selectedByTarget, targetName);
                        }
                        else
                        {
                            suppressed++;
                        }
                        continue;
                    }
                    hitting.Add(w);
                    selected++;
                    Increment(selectedByTarget, targetName);
                }
                if (lasers > 0)
                {
                    Plugin.WriteDecision(new Json().Str("e", "laser-fire").Int("t", GameManager.CurrentTurn).Str("ai", me.UserNickName)
                        .Int("lasers", lasers).Int("aimed", aimed).Int("selected", selected).Bool("mayFire", mayFire)
                        .Int("reserve", FiringReserve(me))
                        .Int("suppressed", suppressed).Int("suppressedIdle", suppressedIdle).Int("probed", probed)
                        .Int("releasedLaserEnergy", releasedLaserEnergy)
                        .Map("assignedByTarget", assignedByTarget).Map("selectedByTarget", selectedByTarget).ToString());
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
                // Snapshot immediately so a later laser's GetValidTargets call cannot reset this laser's list (Terra v0.28.1).
                targets = targets == null ? new List<LaserValidTarget>() : new List<LaserValidTarget>(targets);
                s_valid.SetValue(__instance, targets);
                int index = (int)s_targetIndex.GetValue(__instance);
                List<BaseBuilding> buildings = new List<BaseBuilding>();
                if (index < targets.Count && targets[index].CelestialBody != null && targets[index].CelestialBody.Player != null)
                {
                    // Copy before sorting so we never mutate PlayerBuildingHandler.Buildings in place.
                    List<BaseBuilding> source = targets[index].CelestialBody.Player.BuildingHandler.Buildings;
                    if (source != null)
                    {
                        buildings.AddRange(source);
                        buildings.Sort((a, b) => BuildingRank(b).CompareTo(BuildingRank(a)));
                    }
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
                else
                {
                    __instance.HasFoundSecondaryTargetTrajectory = true;
                    // Primary planet (index 0) was already exhausted; stop scanning lower-priority fallback planets.
                    if (targetIndex > 0) __instance.IsTurnOver = true;
                }
            }
            catch (Exception e)
            {
                ReportOnce("laser-update", e);
                __instance.IsTurnOver = true;
            }
            return false;
        }

        // ---- v0.28 (Terra #6 & readiness): native goal isolation and idle-laser readiness -------

        // Excludes lasers from m_weapons on EVERY DetermineShootingWeapons call (both native trajectory registration and
        // our refresh, regardless of RefreshFiringList) so lasers never consume an ordinary hit or miss slot.
        private static void DetermineShootingWeaponsPrefix(AIWeaponTargetingGoal __instance, out List<AITrajectoryWeapon> __state)
        {
            __state = null;
            try
            {
                if (!Plugin.Active || s_goalCore == null || s_goalWeapons == null) return;
                AICore core = s_goalCore.GetValue(__instance) as AICore;
                if (core == null || core.PlayerData == null || !Plugin.IsSmart(core.PlayerData)) return;
                List<AITrajectoryWeapon> goalWeapons = s_goalWeapons.GetValue(__instance) as List<AITrajectoryWeapon>;
                if (goalWeapons == null) return;
                bool hasLaser = false;
                foreach (AITrajectoryWeapon w in goalWeapons)
                {
                    if (w is AILaserTrajectoryWeapon) { hasLaser = true; break; }
                }
                if (!hasLaser) return;
                __state = new List<AITrajectoryWeapon>(goalWeapons);
                goalWeapons.RemoveAll(w => w is AILaserTrajectoryWeapon);
            }
            catch (Exception e)
            {
                ReportOnce("laser-determine-pre", e);
                __state = null;
            }
        }

        private static Exception DetermineShootingWeaponsFinalizer(AIWeaponTargetingGoal __instance, List<AITrajectoryWeapon> __state, Exception __exception)
        {
            if (__state != null)
            {
                try
                {
                    List<AITrajectoryWeapon> goalWeapons = s_goalWeapons.GetValue(__instance) as List<AITrajectoryWeapon>;
                    if (goalWeapons != null)
                    {
                        goalWeapons.Clear();
                        goalWeapons.AddRange(__state);
                    }
                }
                catch (Exception e)
                {
                    ReportOnce("laser-determine-fin", e);
                }
            }
            return __exception;
        }

        // When AccuracyOverride is off, pass only non-laser weapons into AIWeaponTargetingGoal.BeginTurn so native
        // AIWeaponAccuracy (including level 0's early-game 0.6x rule) draws the exact non-laser count, then restore lasers
        // to m_weapons and keep AreWeaponsTargeted=false when lasers exist.
        private static void GoalBeginTurnPrefix(AIWeaponTargetingGoal __instance, ref List<AITargetableWeapon> weapons, out List<AITrajectoryWeapon> __state)
        {
            __state = null;
            try
            {
                if (!Plugin.Active || Plugin.AccuracyOverride.Value || weapons == null || s_goalCore == null) return;
                AICore core = s_goalCore.GetValue(__instance) as AICore;
                if (core == null || core.PlayerData == null || !Plugin.IsSmart(core.PlayerData)) return;
                List<AITrajectoryWeapon> removedLasers = null;
                List<AITargetableWeapon> nonLasers = null;
                foreach (AITargetableWeapon tw in weapons)
                {
                    if (tw != null && (tw.TrajectoryWeapon is AILaserTrajectoryWeapon || (tw.Weapon != null && tw.Weapon.IsLaser)))
                    {
                        if (removedLasers == null)
                        {
                            removedLasers = new List<AITrajectoryWeapon>();
                            nonLasers = new List<AITargetableWeapon>();
                            foreach (AITargetableWeapon prev in weapons)
                            {
                                if (prev == tw) break;
                                nonLasers.Add(prev);
                            }
                        }
                        if (tw.TrajectoryWeapon != null) removedLasers.Add(tw.TrajectoryWeapon);
                    }
                    else if (nonLasers != null)
                    {
                        nonLasers.Add(tw);
                    }
                }
                if (removedLasers == null) return;
                weapons = nonLasers;
                __state = removedLasers;
            }
            catch (Exception e)
            {
                ReportOnce("laser-goal-begin-pre", e);
                __state = null;
            }
        }

        private static Exception GoalBeginTurnFinalizer(AIWeaponTargetingGoal __instance, List<AITrajectoryWeapon> __state, Exception __exception)
        {
            if (__state != null && __state.Count > 0)
            {
                try
                {
                    List<AITrajectoryWeapon> goalWeapons = s_goalWeapons != null ? s_goalWeapons.GetValue(__instance) as List<AITrajectoryWeapon> : null;
                    if (goalWeapons != null)
                    {
                        foreach (AITrajectoryWeapon lw in __state)
                        {
                            if (!goalWeapons.Contains(lw)) goalWeapons.Add(lw);
                        }
                    }
                    __instance.IsGoalMet = false;
                    __instance.AreWeaponsTargeted = false;
                }
                catch (Exception e)
                {
                    ReportOnce("laser-goal-begin-fin", e);
                }
            }
            return __exception;
        }

        // Terra v0.28 in-game readiness check: native areAllWeaponsTargeted only checks HasFoundPrimaryTargetTrajectory,
        // so an idle or finished laser (IsTurnOver=true) would hold AICore until m_timeOut. Treat finished lasers as done.
        private static void AreAllWeaponsTargetedPostfix(AIWeaponTargeting __instance, ref bool __result)
        {
            if (__result || !Plugin.Active || s_moduleCore == null || s_targetableWeapons == null) return;
            try
            {
                AICore core = s_moduleCore.GetValue(__instance) as AICore;
                if (core == null || core.PlayerData == null || !Plugin.IsSmart(core.PlayerData)) return;
                List<AITargetableWeapon> weapons = s_targetableWeapons.GetValue(__instance) as List<AITargetableWeapon>;
                if (weapons == null) return;
                foreach (AITargetableWeapon tw in weapons)
                {
                    if (tw == null || tw.Weapon == null || tw.Weapon.Building == null || tw.Weapon.Building.Power == null || !tw.Weapon.Building.Power.HasPower)
                        continue;
                    if (tw.TrajectoryWeapon == null || tw.TrajectoryWeapon.HasFoundPrimaryTargetTrajectory) continue;
                    if (tw.TrajectoryWeapon is AILaserTrajectoryWeapon && tw.TrajectoryWeapon.IsTurnOver) continue;
                    return;
                }
                __result = true;
            }
            catch (Exception e)
            {
                ReportOnce("laser-ready", e);
            }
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
            {
                installed += Patch(harmony, AccessTools.Method(typeof(AIWeaponTargetingGoal), "TargetWeapons"), "GoalLasersPrefix", null, Priority.Last);
                installed += PatchFinalizer(harmony, AccessTools.Method(typeof(AIWeaponTargetingGoal), "DetermineShootingWeapons"),
                    "DetermineShootingWeaponsPrefix", "DetermineShootingWeaponsFinalizer");
                installed += PatchFinalizer(harmony, AccessTools.Method(typeof(AIWeaponTargetingGoal), "BeginTurn"),
                    "GoalBeginTurnPrefix", "GoalBeginTurnFinalizer");
            }
            if (s_moduleCore != null && s_targetableWeapons != null)
                installed += PatchPostfix(harmony, AccessTools.PropertyGetter(typeof(AIWeaponTargeting), "areAllWeaponsTargeted"), "AreAllWeaponsTargetedPostfix");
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

        private static int PatchFinalizer(Harmony harmony, MethodInfo target, string prefix, string finalizer)
        {
            try
            {
                if (target == null) return 0;
                harmony.Patch(target, prefix: new HarmonyMethod(typeof(LaserPatches), prefix), finalizer: new HarmonyMethod(typeof(LaserPatches), finalizer));
                return 1;
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Lasers: patch on " + target + " failed: " + e);
                return 0;
            }
        }

        private static int PatchPostfix(Harmony harmony, MethodInfo target, string postfix)
        {
            try
            {
                if (target == null) return 0;
                harmony.Patch(target, postfix: new HarmonyMethod(typeof(LaserPatches), postfix));
                return 1;
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Lasers: patch on " + target + " failed: " + e);
                return 0;
            }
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

        private static int BuildingRank(BaseBuilding b)
        {
            if (b == null) return -1;
            bool isCity = b.IsCity;
            bool isWeapon = !isCity && b.BuildingData != null && b.BuildingData.weapon_functionality.IsValueSet;
            bool isPower = !isCity && b.BuildingData != null && b.BuildingData.turn_yield_energy.IsValueSet && b.BuildingData.turn_yield_energy.Value > 0;
            return LaserTargeting.BuildingPriority(isCity, isWeapon, isPower);
        }

        private static void Increment(Dictionary<string, int> counts, string key)
        {
            int n;
            counts.TryGetValue(key, out n);
            counts[key] = n + 1;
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
