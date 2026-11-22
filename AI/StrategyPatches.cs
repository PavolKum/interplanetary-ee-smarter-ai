using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Interplanetary.AI;
using Interplanetary.GameEngine;
using Interplanetary.PlayerDataManagement;
using Interplanetary.Prefabs;
using Interplanetary.Weapons;
using InterplanetaryAI.Brain;

namespace InterplanetaryAI
{
    // v0.10 game adapter for Brain/Strategy. Decides once per AI turn inside EconomyPatches.CoreBeginTurnPostfix,
    // after the defense ledger roll and the enemy defense memory update and before the superweapon savings:
    //  - Targets: every weapon is pointed at the committed enemy (falling back to one it can reach).
    //  - Hold: the firing energy the game reserved (AIResources.BeginTurn) goes back to Resources and the
    //    construction queue at once, and AiPatches empties the firing lists, so nothing fires or is charged.
    // Hold needs the director (it spends the energy) and the firing hook (it stops the shots); without either the
    // AI fires as v0.9 would, at the committed target. No decision (strategy off or failed) = v0.9 behaviour.
    internal static class StrategyPatches
    {
        private sealed class State
        {
            public int Turn = -1;
            public int LastStrikeTurn = -1000;
            public int HoldTurns;
            public int ReleasedEnergy;
            public int ReleasedMaterial;        // v0.19: for late free fire
            public int Lasers;                  // v0.28: operational lasers at turn start
            public int LaserFiring;             // v0.28: total firing energy of operational lasers
            public bool LaserSuppressedOnCommit; // v0.28: committed target's shields stop regular lasers
            public int LaserProbeBudget;        // v0.28: probe lasers allowed on this turn (latched at BeginTurn)
            public int ReleasedLaserEnergy;     // v0.28: suppressed/idle laser upkeep released this turn (outside LateFreeFire)
            public readonly HashSet<int> SuppressedLaserTargets = new HashSet<int>(); // v0.28: enemy player IDs shielded vs regular lasers
            public bool LatePulse;              // v0.20 (council S1): this turn's volley is a late pulse-wait volley (pulse clock kept)
            public float GuidedFiring, UnguidedFiring, ArtilleryProjectiles; // v0.16 item 4 (logged)
            public int FreeEnergy = -1, FiringCost;                          // v0.16.2 free fire (logged)
            public bool Reported;               // this turn's firing has been counted
            public int LastCommitId = -1;       // the enemy the weapons were pointed at last turn
            public int LastWeapons = -1;        // v0.14: live weapons counted at last turn's decision (attrition)
            public bool Aborted;                // this turn's strike was called off at firing time
            public StrategyDecision Decision;
            public readonly HashSet<int> PlanetsSeen = new HashSet<int>(); // enemies whose buildings our intel has seen
            public readonly Dictionary<int, int> LowYield = new Dictionary<int, int>(); // v0.12: enemy -> low-yield turns running
        }

        private static readonly Dictionary<int, State> s_states = new Dictionary<int, State>();
        private static readonly HashSet<string> s_reportedErrors = new HashSet<string>();
        private static readonly FieldInfo s_coreTargeting = AccessTools.Field(typeof(AICore), "m_weaponTargeting");
        // v0.12: AICore is ready once m_timeOut seconds have passed since its BeginTurn and the human has ended the turn (or
        // every weapon found a trajectory). The trajectory search runs only until then: 20 s in the game.
        private static readonly FieldInfo s_coreTimeOut = AccessTools.Field(typeof(AICore), "m_timeOut");
        internal const float NativeAimWindow = 20f;

        internal static void SetAimWindow(AICore core, float seconds)
        {
            try
            {
                if (s_coreTimeOut != null && core != null) s_coreTimeOut.SetValue(core, Math.Max(NativeAimWindow, Math.Min(120f, seconds)));
            }
            catch (Exception e)
            {
                ReportOnce("aim-window", e);
            }
        }

        internal static void Reset()
        {
            s_states.Clear();
        }

        private static bool Enabled
        {
            get { return Plugin.Active && Plugin.StrategyEnabled.Value && Plugin.DirectorEnabled.Value; }
        }

        // Hold fire is only possible when the hook that empties the firing lists is installed and its fields resolved.
        internal static bool HoldAvailable
        {
            get { return Plugin.HoldHookPatched && AiPatches.HoldFieldsResolved; }
        }

        // The AI's decision for its current turn, or null. Latched for the whole turn: it is not keyed on
        // GameManager.CurrentTurn (which may move before the weapons fire) nor on live config toggles (the energy may
        // already be spent). Cleared at the start of the AI's next turn.
        internal static StrategyDecision Latest(int playerId)
        {
            State s;
            return s_states.TryGetValue(playerId, out s) ? s.Decision : null;
        }

        // v0.27: lasers fire at war whatever the volley decision (LaserPolicy.MayFire).
        internal static bool LasersMayFire(int playerId)
        {
            StrategyDecision d = Latest(playerId);
            return LaserPolicy.MayFire(d != null, d != null && d.War);
        }

        // v0.28: committed target's shields stop regular lasers (latched at StrategyPatches.BeginTurn; queried by DirectorPatches).
        internal static bool IsLaserSuppressedOnCommit(int playerId)
        {
            State s;
            return s_states.TryGetValue(playerId, out s) && s.Decision != null && s.LaserSuppressedOnCommit;
        }

        internal static HashSet<int> SuppressedLaserTargets(int playerId)
        {
            State s;
            return s_states.TryGetValue(playerId, out s) && s.Decision != null ? s.SuppressedLaserTargets : null;
        }

        internal static int LaserProbeBudget(int playerId)
        {
            State s;
            return s_states.TryGetValue(playerId, out s) && s.Decision != null ? s.LaserProbeBudget : 0;
        }

        internal static int ReleasedLaserEnergy(int playerId)
        {
            State s;
            return s_states.TryGetValue(playerId, out s) && s.Decision != null ? s.ReleasedLaserEnergy : 0;
        }

        internal static bool HoldFire(int playerId)
        {
            StrategyDecision d = Latest(playerId);
            return d != null && !d.Fire;
        }

        internal static int ReleasedEnergy(int playerId)
        {
            State s;
            return s_states.TryGetValue(playerId, out s) && s.Decision != null ? s.ReleasedEnergy : 0;
        }

        internal static void ClearDecision(int playerId)
        {
            State s;
            // A turn start seen twice keeps the decision already made for that turn (BeginTurn will not redo it).
            if (s_states.TryGetValue(playerId, out s) && s.Turn != GameManager.CurrentTurn)
            {
                s.Decision = null;
                s.ReleasedEnergy = 0;
                s.ReleasedMaterial = 0;
                s.Lasers = 0;
                s.LaserFiring = 0;
                s.LaserSuppressedOnCommit = false;
                s.LaserProbeBudget = 0;
                s.ReleasedLaserEnergy = 0;
                s.SuppressedLaserTargets.Clear();
                s.LatePulse = false;
            }
        }

        // From AiPatches.GoalTargetWeaponsPostfix: what actually went into the firing lists this turn. The strike
        // history follows real shots, not the plan (a strike whose trajectories all failed does not use the pulse).
        // v0.12 (Sol #2): also how many weapons pointed at the committed enemy found a primary trajectory this turn (hold turns
        // included: the search still runs). Fewer than AbortBelowWeapons with at least MinWeapons pointed = a low-yield turn.
        internal static void ReportFired(int playerId, int fired, Dictionary<int, int> assignedById, Dictionary<int, int> primaryById)
        {
            State s;
            if (!s_states.TryGetValue(playerId, out s) || s.Decision == null || s.Reported) return;
            s.Reported = true;
            int commit = s.Decision.CommitTargetId, assigned, found;
            if (commit >= 0 && assignedById != null && assignedById.TryGetValue(commit, out assigned) && assigned >= Plugin.StrategyCfg.MinWeapons)
            {
                primaryById.TryGetValue(commit, out found);
                int low;
                s.LowYield.TryGetValue(commit, out low);
                s.LowYield[commit] = found < Plugin.StrategyCfg.AbortBelowWeapons ? low + 1 : 0;
            }
            // v0.20 (council S1): a late pulse-wait volley is booked like the hold it replaced, so the pulse clock
            // (LastStrikeTurn) and the max-hold count (HoldTurns) move exactly as without it.
            if (s.LatePulse)
            {
                if (s.Decision.War && s.Decision.Shots > 0) s.HoldTurns++;
                return;
            }
            if (fired > 0)
            {
                s.LastStrikeTurn = s.Turn;
                s.HoldTurns = 0;
            }
            else if (s.Decision.War && s.Decision.Shots > 0)
            {
                s.HoldTurns++;
            }
        }

        internal static void BeginTurn(AICore core, EconomyPatches.AiEconomyState economy, float recentDamage, int turn)
        {
            if (!Enabled) return;
            PlayerData me = core.PlayerData;
            State state;
            if (!s_states.TryGetValue(me.PlayerID, out state))
            {
                state = new State();
                s_states[me.PlayerID] = state;
            }
            if (state.Turn == turn) return; // decided already (a turn start seen twice)
            if (turn < state.Turn) { state.LastStrikeTurn = -1000; state.HoldTurns = 0; state.LastCommitId = -1; } // an earlier save
            if (turn != state.Turn + 1) { state.LastCommitId = -1; state.LastWeapons = -1; } // memory only from the turn just before
            state.Turn = turn;
            state.Decision = null;
            state.ReleasedEnergy = 0;
            state.ReleasedMaterial = 0;
            state.Lasers = 0;
            state.LaserFiring = 0;
            state.LaserSuppressedOnCommit = false;
            state.LaserProbeBudget = 0;
            state.ReleasedLaserEnergy = 0;
            state.SuppressedLaserTargets.Clear();
            state.LatePulse = false;
            state.Reported = false;
            state.Aborted = false;

            StrategyDecision decision;
            try
            {
                // v0.16 item 4: the latched war turn (T16 with Orbital Assembly and WarMinIncome, else WarFallbackTurn).
                bool war = DirectorPatches.WarFor(me, turn, DirectorPatches.WarTurnFor(me, turn), recentDamage); // v0.20 (council I2)
                List<CelestialBody> planets = core.EnemyPlanets;
                List<EnemyView> views = new List<EnemyView>();
                foreach (CelestialBody planet in planets) views.Add(AiPatches.BuildEnemyView(me, planet.Player, turn));
                TargetPlanner.Score(views, Plugin.Planner);

                // Projectiles per weapon id, overall and per enemy (weapons our reachability memory says cannot reach an
                // enemy are left out of its salvo). A projectile's fragments are intercepted one by one.
                Dictionary<string, float> salvo = new Dictionary<string, float>();
                Dictionary<int, Dictionary<string, float>> perEnemy = new Dictionary<int, Dictionary<string, float>>();
                foreach (EnemyView view in views) perEnemy[view.PlayerId] = new Dictionary<string, float>();
                int weapons = 0, lasers = 0, laserFiring = 0;
                HashSet<int> unreachable = new HashSet<int>();
                HashSet<string> guidedIds = new HashSet<string>(); // v0.15.1 (Sol v0.15 #4)
                float guidedPopSum = 0f, guidedFiring = 0f, unguidedFiring = 0f, artilleryProjectiles = 0f; // v0.16 item 4
                Dictionary<string, float> popSumById = new Dictionary<string, float>(), countById = new Dictionary<string, float>(); // Sol v0.16 M1
                int guidedCount = 0;
                foreach (WeaponGameplayData weapon in me.WeaponHandler.Weapons)
                {
                    if (weapon == null || weapon.WeaponData == null || weapon.Building == null) continue;
                    if (weapon.Building.CurrentState != BaseBuilding.BuildingState.Normal || weapon.Building.Power == null || !weapon.Building.Power.HasPower) continue;
                    BuildingWeaponStats live = weapon.Building.Stats != null ? weapon.Building.Stats.Weapons : null;
                    if (weapon.IsLaser)
                    {
                        // Terra v0.28 #5: lasers only participate in strategy when the laser patches are actually active.
                        if (Plugin.LasersActive)
                        {
                            lasers++;
                            if (live != null) laserFiring += Math.Max(0, (int)live.EnergyFiringCost);
                        }
                        continue;
                    }
                    weapons++;
                    string id = weapon.WeaponData.id.Value;
                    bool guidedWeapon = AiPatches.IsGuided(weapon);
                    if (guidedWeapon) guidedIds.Add(id);
                    if (guidedWeapon)
                    {
                        guidedCount++;
                        float pop = live != null ? live.PopulationDamage : (weapon.WeaponData.population_damage.IsValueSet ? weapon.WeaponData.population_damage.Value : 0);
                        guidedPopSum += pop;
                        Add(popSumById, id, pop);
                        Add(countById, id, 1f);
                        guidedFiring += live != null ? live.EnergyFiringCost : 0;
                    }
                    else unguidedFiring += live != null ? live.EnergyFiringCost : 0;
                    // Live counts, upgrades included (Terra v0.11 #2): ShootingModule / SurfaceModule are what the action phase fires.
                    int liveProjectiles = weapon.ShootingModule != null ? weapon.ShootingModule.ProjectileAmount : 0;
                    int liveFragments = weapon.SurfaceModule != null ? weapon.SurfaceModule.SplitFragments : 0;
                    if (liveProjectiles < 1) liveProjectiles = weapon.WeaponData.projectile_amount.IsValueSet ? weapon.WeaponData.projectile_amount.Value : 1;
                    if (liveFragments < 1) liveFragments = weapon.WeaponData.fragment_amount.IsValueSet ? weapon.WeaponData.fragment_amount.Value : 1;
                    float projectiles = Math.Max(1, liveProjectiles) * Math.Max(1, liveFragments);
                    if (!guidedWeapon) artilleryProjectiles += projectiles;
                    Add(salvo, id, projectiles);
                    unreachable.Clear();
                    Plugin.Reach.FillUnreachable(AiPatches.WeaponKey(weapon), turn, unreachable);
                    foreach (EnemyView view in views)
                    {
                        if (!unreachable.Contains(view.PlayerId)) Add(perEnemy[view.PlayerId], id, projectiles);
                    }
                }

                float accuracy = Plugin.AccuracyOverride.Value ? AccuracyPlan.ForLevel(Plugin.Accuracy, me.AILevel)
                    : core.Difficulty != null ? core.Difficulty.Accuracy : 0.75f;
                Dictionary<string, float> accuracyById = null;
                if (Plugin.AccuracyOverride.Value && Plugin.GuidedAccuracy.Value > 0f && guidedIds.Count > 0)
                {
                    accuracyById = new Dictionary<string, float>();
                    foreach (string g in guidedIds) accuracyById[g] = Plugin.GuidedAccuracy.Value;
                }
                List<SalvoTarget> targets = new List<SalvoTarget>();
                for (int i = 0; i < views.Count; i++)
                {
                    EnemyView view = views[i];
                    PlayerData enemy = planets[i].Player;
                    if (!state.PlanetsSeen.Contains(view.PlayerId))
                    {
                        foreach (BaseBuilding b in enemy.BuildingHandler.Buildings)
                        {
                            if (b != null && !b.IsCity && AiPatches.IsVisibleIntact(me, b)) { state.PlanetsSeen.Add(view.PlayerId); break; }
                        }
                    }
                    Dictionary<string, int> known;
                    economy.KnownDefenses.TryGetValue(view.PlayerId, out known);
                    // v0.16 item 4: the cities of this enemy we see now, with their visible population (nothing remembered).
                    List<int> visiblePops = new List<int>();
                    foreach (BaseBuilding city in enemy.BuildingHandler.GetRemainingCities())
                    {
                        if (city != null && city.Stats != null && AiPatches.IsVisibleIntact(me, city)) visiblePops.Add(city.Stats.CurrentPopulation);
                    }
                    targets.Add(new SalvoTarget
                    {
                        VisibleCityPops = visiblePops,
                        IsHuman = view.IsHuman, // v0.16.2 human first (the lobby shows who is human)
                        PlayerId = view.PlayerId,
                        Name = view.Name,
                        Score = view.Score,
                        Defenses = known != null ? new Dictionary<string, int>(known) : new Dictionary<string, int>(),
                        DefensesSeen = state.PlanetsSeen.Contains(view.PlayerId),
                        EnergyKnown = view.EnergyKnown,
                        EnergyProduction = view.EnergyProduction,
                        Shots = perEnemy[view.PlayerId],
                        Observed = Plugin.Ledger.ObservedAll(me.PlayerID, view.PlayerId, 1),
                        LowYieldTurns = state.LowYield.ContainsKey(view.PlayerId) ? state.LowYield[view.PlayerId] : 0,
                    });
                }
                bool underAttack = recentDamage > 0f || Plugin.Ledger.LastDefender(me.PlayerID).Impacts > 0;
                bool hitLastPhase = Plugin.Ledger.LastDefender(me.PlayerID).EnemyImpacts > 0; // v0.15.3 (Sol v0.15.2 #2)
                // v0.16 item 4 (S3): "funded" = the guided firing fits the war firing budget (WarUpkeepShare x income).
                bool guidedFunded = guidedFiring <= Plugin.WarUpkeepShare.Value * me.ResourceHandler.EnergyProductionPerTurn;
                float guidedPopDamage = guidedCount > 0 ? guidedPopSum / guidedCount : 0f;
                // v0.16.2: who hit us last phase (return fire answers the attacker), and whether holding would free energy that
                // last turn shows goes unspent (free fire). The game reserved this turn's firing cost in AIResources.BeginTurn.
                Dictionary<int, int> impactsBy = new Dictionary<int, int>(Plugin.Ledger.LastDefender(me.PlayerID).EnemyImpactsBy);
                state.FiringCost = Math.Max(0, core.Resources.EnergyUpkeep);
                int lastUnspent, lastUses;
                state.FreeEnergy = DirectorPatches.FreeFireInputs(me, turn, out lastUnspent, out lastUses)
                    ? (int)Strategy.FreeEnergy(lastUnspent, lastUses, core.Resources.Energy, state.FiringCost) : -1;
                decision = Strategy.Decide(turn, war, salvo, accuracy, targets, DefensePlanner.Counters, state.LastStrikeTurn, state.HoldTurns,
                    weapons, Plugin.StrategyCfg, state.LastCommitId, state.LastWeapons, underAttack, accuracyById, hitLastPhase,
                    guidedIds, guidedPopDamage, guidedFunded, AverageById(popSumById, countById),
                    impactsBy, state.FreeEnergy, state.FiringCost, lasers);
                state.Lasers = lasers;
                state.LaserFiring = laserFiring;
                state.GuidedFiring = guidedFiring;
                state.UnguidedFiring = unguidedFiring;
                state.ArtilleryProjectiles = artilleryProjectiles;
                state.LastWeapons = weapons;
                if (!decision.Fire && !HoldAvailable)
                {
                    decision.Fire = true; // cannot stop the shots: do not take their energy either
                    decision.Reason += "/hold-unavailable";
                }
                // v0.28: latch which enemies' shields stop regular lasers (observed pass or remembered Shield Defenses).
                // Terra v0.28 #5: skip when lasers are off so lasers-off saves stay identical to v0.27.2.
                if (Plugin.LasersActive)
                {
                    int recoveryMin = LaserTargeting.RecoveryMinImpacts(Plugin.LaserShieldMinImpacts.Value, Plugin.LaserProbeCount.Value);
                    foreach (EnemyView view in views)
                    {
                        int knownShields = 0;
                        Dictionary<string, int> known;
                        if (economy.KnownDefenses.TryGetValue(view.PlayerId, out known) && known != null)
                            known.TryGetValue("bui_ShieldDefense", out knownShields);
                        int[] obs = Plugin.Ledger.ObservedCounts(me.PlayerID, view.PlayerId, "wea_Laser");
                        if (LaserTargeting.TargetShielded(obs[0], obs[1], knownShields, Plugin.DefensesForFullCover.Value,
                            Plugin.LaserShieldMinImpacts.Value, Plugin.LaserShieldMinPass.Value, recoveryMin))
                        {
                            state.SuppressedLaserTargets.Add(view.PlayerId);
                        }
                    }
                    state.LaserSuppressedOnCommit = decision.CommitTargetId >= 0 && state.SuppressedLaserTargets.Contains(decision.CommitTargetId);
                    bool lasersOnlyArmy = weapons == 0 && lasers > 0;
                    state.LaserProbeBudget = decision.War
                        ? LaserTargeting.ProbeAllowance(decision.Fire, state.LaserSuppressedOnCommit, Plugin.LaserProbeCount.Value, lasersOnlyArmy, turn)
                        : 0;
                }
                state.Decision = decision;
            }
            catch (Exception e)
            {
                ReportOnce("strategy", e);
                state.Decision = null;
                AssignTargets(core, -1); // v0.9 split targeting
                return;
            }

            int aimedBefore = state.LastCommitId;
            state.LastCommitId = decision.CommitTargetId;
            // Point the weapons before releasing upkeep so laser release knows which lasers have an active target.
            AssignTargets(core, decision.CommitTargetId);
            if (!decision.Fire) Release(core, state);
            else ReleaseSuppressedLasers(core, state);
            // v0.12: a strike turn gets the long aiming window; a hold turn keeps the game's 20 s (nothing will fire).
            SetAimWindow(core, decision.Fire ? Plugin.AimingWindowSeconds.Value : NativeAimWindow);
            Log(me, turn, decision, state, aimedBefore);
        }

        // v0.11, at firing time (AiPatches.GoalTargetWeaponsPrefix, after the firing lists are rebuilt): call the strike off
        // when too few weapons found a trajectory onto the committed target. The firing energy then stays for defense rolls,
        // and the turn counts as held (no pulse used). v0.10.1 T30: 11 of 48 weapons reached a newly committed target.
        internal static bool ShouldAbort(PlayerData me, int hitsOnCommit)
        {
            State s;
            if (!s_states.TryGetValue(me.PlayerID, out s) || s.Decision == null || !s.Decision.Fire) return false;
            // v0.12: fire what can aim; only a strike with almost nothing aimed is called off (Strategy.ShouldAbort).
            if (!Strategy.ShouldAbort(hitsOnCommit, s.Decision.Shots, s.Decision.Reason, Plugin.StrategyCfg)) return false;
            float needed = Strategy.AbortThreshold(s.Decision.Shots, Plugin.StrategyCfg);
            s.Aborted = true;
            Plugin.WriteDecision(new Json().Str("e", "abort").Int("t", s.Turn).Str("ai", me.UserNickName)
                .Int("hitsOnCommit", hitsOnCommit).Num("needed", needed).Int("shots", s.Decision.Shots).ToString());
            return true;
        }

        internal static int CommitTarget(int playerId)
        {
            StrategyDecision d = Latest(playerId);
            return d != null ? d.CommitTargetId : -1;
        }

        // Nothing fires this turn, so the firing cost the game reserved is free for construction.
        private static void Release(AICore core, State state)
        {
            // v0.27.1 (Terra v0.27 #1): the lasers' firing energy stays reserved when they may fire on this held turn.
            // v0.28: lasers that are suppressed (shielded target) or have no valid LOS target release their energy too,
            // tracked separately from state.ReleasedEnergy so LateFreeFire reclaims only ordinary weapons' reservation.
            bool lasersMayFire = Plugin.LasersActive && LaserPolicy.MayFire(state.Decision != null, state.Decision != null && state.Decision.War);
            int totalLaser = lasersMayFire ? LaserPatches.FiringReserve(core.PlayerData) : 0;
            int ordinaryBack = LaserPolicy.ReleasedEnergy(core.Resources.EnergyUpkeep, totalLaser, lasersMayFire);
            int laserBack = 0;
            if (lasersMayFire && totalLaser > 0)
            {
                int activeLaser = LaserPatches.ActiveFiringReserve(core, state.SuppressedLaserTargets, state.LaserProbeBudget);
                laserBack = LaserTargeting.SuppressedLaserRelease(totalLaser, activeLaser, Math.Max(0, core.Resources.EnergyUpkeep - ordinaryBack));
            }
            int energyBack = ordinaryBack + laserBack;
            int materialBack = Math.Max(0, core.Resources.MaterialUpkeep);
            core.Resources.Energy += energyBack;
            core.Resources.Material += materialBack;
            core.Construction.ConstructionQueue.AllottedEnergy += energyBack;
            core.Construction.ConstructionQueue.AllottedMaterial += materialBack;
            state.ReleasedEnergy = ordinaryBack;
            state.ReleasedLaserEnergy = laserBack;
            state.ReleasedMaterial = materialBack;
        }

        // v0.28: on an ordinary fire turn, suppressed/idle lasers do not fire (except up to LaserProbeBudget probes);
        // release their reserved firing energy back to construction/other weapons.
        private static void ReleaseSuppressedLasers(AICore core, State state)
        {
            if (!Plugin.LasersActive || state.Decision == null || !state.Decision.War) return;
            int totalLaser = LaserPatches.FiringReserve(core.PlayerData);
            if (totalLaser <= 0) return;
            int activeLaser = LaserPatches.ActiveFiringReserve(core, state.SuppressedLaserTargets, state.LaserProbeBudget);
            int laserBack = LaserTargeting.SuppressedLaserRelease(totalLaser, activeLaser, core.Resources.EnergyUpkeep);
            if (laserBack <= 0) return;
            core.Resources.Energy += laserBack;
            core.Construction.ConstructionQueue.AllottedEnergy += laserBack;
            state.ReleasedLaserEnergy = laserBack;
        }

        // v0.19: from AiPatches.GoalTargetWeaponsPrefix (AIWeaponTargeting.EndTurn, the last module, so construction's EndTurn
        // has run; before the hold is read). A turn held only for energy fires when what is actually left covers the released
        // reservation: take it back from the AI ledger and flip the decision. Only after the director funded this turn's defense
        // reserve and repairs (Terra v0.19b #2); a pending superweapon purchase stays untouched (its savings are already outside
        // core.Resources, Terra v0.19c). ShouldAbort still guards.
        internal static void LateFreeFire(AICore core)
        {
            State s;
            if (!Enabled || core == null || !s_states.TryGetValue(core.PlayerData.PlayerID, out s) || s.Turn != GameManager.CurrentTurn) return;
            StrategyDecision d = s.Decision;
            // v0.20 (council I1a): a war hold that late fire could have taken logs why it did not (opportunity denominator).
            bool candidate = d != null && !d.Fire && d.War && (d.Reason == "below-saturation" || d.Reason == "pulse-wait");
            if (!Plugin.DirectorEnabled.Value || !DirectorPatches.FundedThisTurn(core.PlayerData.PlayerID))
            {
                if (candidate) LogLateRefusal(core, s, d, "not-funded", core.Resources.Energy, core.Resources.Material);
                return;
            }
            int energyLeft = core.Resources.Energy, materialLeft = core.Resources.Material;
            EconomyPatches.AiEconomyState econ;
            if (EconomyPatches.States.TryGetValue(core.PlayerData.PlayerID, out econ))
            {
                if (econ.BuyPending && !econ.Bought) { energyLeft -= Math.Max(0, econ.GoalEnergyCost); materialLeft -= Math.Max(0, econ.GoalMaterialCost); }
            }
            string refusal = Strategy.LateFreeFireRefusal(d, energyLeft, materialLeft, s.ReleasedEnergy, s.ReleasedMaterial, Plugin.StrategyCfg,
                Plugin.StrategyCfg.LateFirePulseWait);
            if (refusal != "")
            {
                if (candidate) LogLateRefusal(core, s, d, refusal, energyLeft, materialLeft);
                return;
            }
            bool pulse = d.Reason == "pulse-wait";
            core.Resources.Energy -= s.ReleasedEnergy;
            DirectorPatches.NoteLateFire(core.PlayerData.PlayerID, s.ReleasedEnergy);
            core.Resources.Material -= Math.Max(0, s.ReleasedMaterial);
            Plugin.WriteDecision(new Json().Str("e", "late-free-fire").Int("t", s.Turn).Str("ai", core.PlayerData.UserNickName)
                .Str("held", d.Reason).Int("energyLeft", energyLeft).Int("materialLeft", materialLeft).Int("reservation", s.ReleasedEnergy)
                .Int("materialReservation", s.ReleasedMaterial).Int("shots", d.Shots).Num("passing", d.Passing).Int("commit", d.CommitTargetId).ToString());
            d.Fire = true;
            d.Reason = pulse ? "late-pulse-fire" : "late-free-fire";
            s.LatePulse = pulse;
            s.ReleasedEnergy = 0;
            s.ReleasedMaterial = 0;
        }

        private static void LogLateRefusal(AICore core, State s, StrategyDecision d, string reason, int energyLeft, int materialLeft)
        {
            Plugin.WriteDecision(new Json().Str("e", "late-free-fire-refused").Int("t", s.Turn).Str("ai", core.PlayerData.UserNickName)
                .Str("held", d.Reason).Str("refusal", reason).Int("energyLeft", energyLeft).Int("materialLeft", materialLeft)
                .Int("reservation", s.ReleasedEnergy).Int("shots", d.Shots).Num("passing", d.Passing).ToString());
        }

        private static void Add(Dictionary<string, float> counts, string key, float n)
        {
            float v;
            counts.TryGetValue(key, out v);
            counts[key] = v + n;
        }

        private static void AssignTargets(AICore core, int commitPlayerId)
        {
            try
            {
                AIWeaponTargeting targeting = s_coreTargeting != null ? s_coreTargeting.GetValue(core) as AIWeaponTargeting : null;
                if (targeting != null) AiPatches.AssignTargets(targeting, commitPlayerId);
            }
            catch (Exception e)
            {
                ReportOnce("strategy-targets", e);
            }
        }

        private static void Log(PlayerData me, int turn, StrategyDecision d, State state, int aimedBefore)
        {
            try
            {
                // Calibration: our own shots at each target over the ledger window, [impacts, intercepted] summed over weapons.
                Dictionary<string, int> observedImpacts = new Dictionary<string, int>();
                Dictionary<string, int> observedIntercepted = new Dictionary<string, int>();
                Dictionary<string, int> passing = new Dictionary<string, int>();
                Dictionary<string, int> arriving = new Dictionary<string, int>();
                Dictionary<string, int> eligible = new Dictionary<string, int>();
                Dictionary<string, int> rolls = new Dictionary<string, int>();
                Dictionary<string, int> defenses = new Dictionary<string, int>();
                Dictionary<string, int> score = new Dictionary<string, int>();
                string commit = "";
                foreach (SalvoTarget t in d.Targets)
                {
                    string name = t.Name ?? t.PlayerId.ToString();
                    passing[name] = (int)Math.Round(t.Passing);
                    arriving[name] = (int)Math.Round(t.Arriving);
                    eligible[name] = (int)Math.Round(t.Eligible);
                    rolls[name] = t.Rolls >= float.MaxValue / 2 ? -1 : (int)Math.Round(t.Rolls);
                    int n = 0;
                    foreach (int c in t.Defenses.Values) n += c;
                    defenses[name] = t.DefensesSeen ? n : -1;
                    score[name] = (int)Math.Round(t.Score * 1000f);
                    if (t.PlayerId == d.CommitTargetId) commit = name;
                    int imp = 0, inter = 0;
                    if (t.Observed != null) foreach (int[] c in t.Observed.Values) { imp += c[0]; inter += c[1]; }
                    observedImpacts[name] = imp;
                    observedIntercepted[name] = inter;
                }
                Plugin.WriteDecision(new Json()
                    .Str("e", "strategy").Int("t", turn).Str("ai", me.UserNickName).Bool("war", d.War)
                    .Bool("fire", d.Fire).Str("reason", d.Reason).Int("shots", d.Shots).Num("arriving", d.Arriving).Num("passing", d.Passing)
                    .Num("passShare", d.PassShare).Str("commit", commit).Int("lastStrike", state.LastStrikeTurn).Int("holdTurns", state.HoldTurns)
                    .Int("releasedEnergy", state.ReleasedEnergy)
                    .Map("passingBy", passing).Map("arrivingBy", arriving).Map("eligibleBy", eligible).Map("rollsBy", rolls)
                    .Map("defensesBy", defenses).Map("scoreBy", score)
                    .Int("aimedAt", aimedBefore).Map("observedImpactsBy", observedImpacts).Map("observedInterceptedBy", observedIntercepted)
                    // v0.16 item 4 gates: precision exception inputs; blind salvo firing energy and live artillery projectiles
                    // (loss per 1,000 paid firing E is computed postgame against the human telemetry, never at runtime)
                    .Bool("precision", d.Precision).Int("visibleCities", d.VisibleCities).Num("guidedArriving", d.GuidedArriving)
                    .Num("guidedPassing", d.GuidedPassing).Int("smallestVisibleCityPop", d.SmallestVisibleCityPop).Num("guidedPopDamage", d.GuidedPopDamage)
                    .Num("guidedFiring", state.GuidedFiring).Num("unguidedFiring", state.UnguidedFiring).Num("artilleryProjectiles", state.ArtilleryProjectiles)
                    // v0.16.2: human-first commit, return fire from the commit only, free fire inputs
                    .Bool("humanFirst", d.HumanFirst).Bool("hitByCommit", d.HitByCommit)
                    .Int("freeEnergy", state.FreeEnergy).Int("firingCost", state.FiringCost)
                    // v0.28: lasers visible in strategy log
                    .Int("lasers", state.Lasers).Int("laserFiring", state.LaserFiring).Bool("laserSuppressed", state.LaserSuppressedOnCommit)
                    .ToString());
            }
            catch (Exception e)
            {
                ReportOnce("strategy-log", e);
            }
        }

        private static Dictionary<string, float> AverageById(Dictionary<string, float> sums, Dictionary<string, float> counts)
        {
            Dictionary<string, float> avg = new Dictionary<string, float>();
            foreach (KeyValuePair<string, float> pair in sums)
            {
                float n;
                if (counts.TryGetValue(pair.Key, out n) && n > 0f) avg[pair.Key] = pair.Value / n;
            }
            return avg;
        }

        // v0.16 (Sol v0.16 M1): on a precision strike the second phase goes for the visible city, not the optional weapon pick.
        internal static bool PrecisionStrike(int playerId)
        {
            StrategyDecision d = Latest(playerId);
            return d != null && d.Fire && d.Reason == "precision";
        }

        private static void ReportOnce(string hook, Exception e)
        {
            if (s_reportedErrors.Add(hook)) Plugin.Log.LogError("Strategy hook '" + hook + "' failed (v0.9 firing used): " + e);
        }
    }
}
