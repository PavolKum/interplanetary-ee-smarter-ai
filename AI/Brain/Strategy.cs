using System;
using System.Collections.Generic;

namespace InterplanetaryAI.Brain
{
    // v0.10 strategy: when to fire and at whom. Facts behind it (v0.9.1 playtest, Sol strategy review):
    //  - Unfired weapons cost nothing, but the native AI reserves every weapon's firing energy before it builds
    //    (AIResources.BeginTurn). From T18 Guts spent ~35% of its energy income on firing into defenses that
    //    intercepted most of it, and ended every turn with 15-37k material it could not use.
    //  - The human built 11 -> 51 Railguns from T22 without firing (T23-27), then fired every other turn
    //    (T28 100 shots, T30 109) and invested on the turns between.
    //  - A defense in range intercepts at its chance; the game tries further defenses in range until one succeeds
    //    (PlayerDefenseHandler.IsHitIntercepted), and every roll costs the defender energy: a salvo larger than the
    //    rolls the target can pay for gets through (saturation).
    // So: hold fire (and give the reserved energy to construction) until a salvo at one committed target is
    // expected to get enough shots through; then strike, and pulse.

    public sealed class SalvoTarget
    {
        public int PlayerId;
        public string Name;
        public float Score;                        // TargetPlanner score (leader / grudge / finish)
        public Dictionary<string, int> Defenses;   // defense building id -> count, as seen or remembered
        public bool DefensesSeen;                  // our intel sees (or saw) its buildings: no remembered defense = none
        public bool EnergyKnown;                   // our intel reads its energy production
        public float EnergyProduction;
        public Dictionary<string, float> Shots;    // weapon id -> projectiles that can reach it (null: the salvo's)
        public Dictionary<string, int[]> Observed; // weapon id -> our recent [impacts, intercepted] at it
        public int LowYieldTurns;                  // v0.12: consecutive turns our weapons aimed at it found almost no trajectory
        public List<int> VisibleCityPops;          // v0.16: population of its cities we see NOW (intact, Visible); null/empty = none
        public bool IsHuman;                       // v0.16.2: the human-first commit rule (Decide)

        // outputs
        public float Arriving;     // projectiles expected to arrive (after accuracy)
        public float Passing;      // expected through its defenses
        public float Eligible;     // expected to meet a defense in range
        public float Rolls;        // defense rolls it can pay for (float.MaxValue when unknown)
        public float Value;        // Score x Passing
    }

    public sealed class StrategySettings
    {
        public float CoverHalf = 12f;          // defenses at which half of the shots meet one in range
        public float MaxCover = 0.9f;
        // Each this many defenses adds one more defense in range of an impact. v0.11: 1000 (overlap off); measured over
        // 38 defender-turns (v0.9.1 + v0.10.1) an eligible impact was stopped 72% of the time, about one 80% roll.
        public float OverlapDefenses = 1000f;
        // v0.11 commit: value = shots through x (1 + LeaderInfluence x score / best score). v0.10.1 committed by score x
        // shots through and so struck the other AI six times running while the human was the softer target every time.
        public float LeaderInfluence = 0.5f;
        public float CommitStickiness = 1.25f; // keep last turn's target unless another is worth this much more
        // At firing time, call a strike off below max(AbortBelowWeapons, AbortBelowShare x weapons) on target. v0.12: share 0
        // (v0.11.1 aborted 13 of 26 strikes at 30%, throwing away 6-15 aimed weapons while energy went unspent).
        public float AbortBelowShare = 0f;
        public int AbortBelowWeapons = 3;
        // v0.12 (Sol #2): a target our weapons found almost no trajectory onto (fewer than AbortBelowWeapons) this many turns
        // running is worth LowYieldDiscount of its value, so the commit moves instead of aborting at it forever.
        public int LowYieldTurns = 2;
        public float LowYieldDiscount = 0.25f;
        public float BigSalvoShots = 24f;     // this many expected through fires whatever the share (v0.10.1: 40 held at 44%)
        public float RollEnergyShare = 0.5f;   // share of its energy income a defender has left for rolls
        public float RollCost = 150f;          // energy per defense roll
        public float UnseenCover = 0.6f;       // coverage assumed for a planet whose buildings we never saw
        public float MinPassingShots = 12f;    // strike when at least this many shots are expected through...
        public float MinPassShare = 0.45f;     // ...and at least this share of the salvo
        public float BrokenPassShare = 0.7f;   // defenses this broken: strike again without waiting for the pulse
        public int StrikeEvery = 2;            // turns between strikes (2 = every other turn, as the human)
        public int MaxHoldTurns = 5;           // at war with weapons, never hold longer than this
        public int MinWeapons = 6;             // fewer weapons than this: keep building (until MaxHoldTurns)
        public int ObservedMinImpacts = 10;    // our own shots of a weapon at a target before they correct its coverage
        public float ObservedPriorWeight = 20f; // impacts' worth of weight on the modelled coverage
        public float DefaultChance = 0.8f;     // intercept chance assumed for defenses we have not seen
        // v0.14 attrition: fire what we have when the arsenal shrank since last turn by at least this share (and at least
        // AttritionMinLoss weapons). v0.13.1 Guts held at 26 -> 17 -> 11 -> 10 live weapons (T24-T27) waiting for a
        // saturating salvo while the human destroyed them unfired. 0 = off.
        public float AttritionLossShare = 0.15f;
        public int AttritionMinLoss = 2;
        // v0.15.2 return fire: under attack, fire when at least this share of the salvo is expected through and at least
        // ReturnFireMinPassing shots, pulse or not. v0.15.1 Thistle held 5 turns (T19-T23, 82% through) and 4 turns (T34-T37,
        // 64-70% through) only because the salvo fell short of MinPassingShots 12 (9.4-11.8) while the human hit it every
        // turn; it lost a city and then 16 Railguns unfired. Waiting can still buy plants and a bigger arsenal; under fire
        // it also costs weapons and cities. 0 = off.
        // v0.15.3 (Sol v0.15.2 #2, #6): the signal is enemy impacts in the last action phase (not the decaying grudge, which
        // kept one hit alive for the rest of the match), and return fire is called off like a saturated strike when too few
        // weapons aim at the committed target.
        public float ReturnFirePassShare = 0.6f;
        public float ReturnFireMinPassing = 4f;
        // v0.16 item 4 (council S3): the visible-city precision exception to MinPassingShots.
        public float PrecisionMinGuided = 6f;
        public float PrecisionMinShare = 0.9f;
        public float PrecisionKillShare = 1f;
        // v0.16.2 (match 19): the human first while he leads. The commit value (shots through x at most 1 + LeaderInfluence)
        // lets any undefended enemy outbid a defended leader: at T29 Asona saw two human cities (score 1.45, 10 through) and
        // committed to the dying Turing (0.44, 18 through), then to Brain until it died; 116 of its 174 aims went at the
        // other AIs. When the human's score is at least HumanFirstShare x the best score and at least HumanFirstMinPassing of
        // the salvo is expected through his defenses, he is the commit. A human who does not lead is still chosen by value
        // (v0.10.1: the softer human over the higher-scored rival). 0 = off.
        public float HumanFirstShare = 0.9f;
        public float HumanFirstMinPassing = 4f;
        // v0.18 (match 21): or by reach. The score's finishing and grudge terms lifted dying AIs above the human (T38 Shoe 1,450
        // vs the human 740) while 27-28 of 32 shots would have reached him; finishing an AI gains nothing. The human is also
        // the commit when his expected shots through are at least this share of the best target's (and HumanFirstMinPassing).
        // 0 = off (v0.16.2: score only).
        public float HumanFirstReachShare = 0.4f;
        // Terra v0.18 #1: the reach path also needs the human's score to be at least this share of the best score, so a
        // far more dangerous rival is not ignored for a reachable but minor human (T38: 740 / 1,450 = 0.51 passes).
        public float HumanFirstReachMinScore = 0.35f;
        // v0.16.2 (match 19): holding fire gives the firing energy to construction; when last turn already ended with at
        // least this turn's firing cost unspent, holding buys nothing. T21-T25 all three AIs held below saturation with
        // 0.8-41k energy unspent each turn, and fired blind on max-hold at T26. Fire instead ("free-fire"), when at least
        // FreeFireMinPassing shots are expected through (Terra v0.16.2: not salvos that the defenses stop almost entirely).
        public bool FreeFire = true;
        public float FreeFireMinPassing = 4f;
        public bool LateFirePulseWait = true;      // v0.20 (council S1): late free fire also on pulse-wait holds, pulse clock kept
    }

    public sealed class StrategyDecision
    {
        public bool Fire;
        public bool War;
        public int CommitTargetId = -1;
        public string Reason = "";
        public int Shots;          // weapons ready to fire
        public int Lasers;         // v0.28: operational laser buildings ready to fire
        public float Arriving;     // at the committed target
        public float Passing;
        public float PassShare;
        public List<SalvoTarget> Targets = new List<SalvoTarget>();
        // v0.16 item 4: the guided part of the salvo at the committed target, and whether the precision exception held
        public int VisibleCities;
        public float GuidedArriving, GuidedPassing;
        public int SmallestVisibleCityPop;
        public float GuidedPopDamage;
        public bool Precision;
        // v0.16.2
        public bool HumanFirst;      // the commit went to the leading human (HumanFirstShare)
        public bool HitByCommit;     // the committed target's shots reached us in the last action phase (return fire)
    }

    public static class Strategy
    {
        // Expected shots through one target's defenses. counters: defense id -> (weapon id -> intercept chance).
        // accuracy: share of shots planned to hit (AccuracyPlan); misses do not reach the target.
        // v0.15.1 (Sol v0.15 #4): accuracyById, when given, overrides `accuracy` per weapon id (guided weapons at their own
        // rate), the same split the firing quota uses, applied before the weapon families are combined.
        public static void EstimateSalvo(IDictionary<string, float> salvo, SalvoTarget target, float accuracy,
            Dictionary<string, Dictionary<string, float>> counters, StrategySettings s, IDictionary<string, float> accuracyById = null)
        {
            IDictionary<string, float> shotsByWeapon = target.Shots ?? salvo;
            float arriving = 0f, eligible = 0f, intercepts = 0f, rollsNeeded = 0f;
            foreach (KeyValuePair<string, float> shots in shotsByWeapon)
            {
                if (shots.Value <= 0f) continue;
                float rate = accuracy, byId;
                if (accuracyById != null && accuracyById.TryGetValue(shots.Key, out byId)) rate = byId;
                float n = shots.Value * Math.Max(0f, Math.Min(1f, rate));
                arriving += n;
                int defenses = 0;
                float chance = 0f;
                if (target.Defenses != null)
                {
                    foreach (KeyValuePair<string, int> defense in target.Defenses)
                    {
                        Dictionary<string, float> stops;
                        float p;
                        if (defense.Value <= 0 || !counters.TryGetValue(defense.Key, out stops) || !stops.TryGetValue(shots.Key, out p) || p <= 0f) continue;
                        defenses += defense.Value;
                        chance = Math.Max(chance, p);
                    }
                }
                float cover;
                float tries; // defenses in range of one impact; the game rolls them in turn until one succeeds
                if (defenses > 0)
                {
                    cover = Math.Min(s.MaxCover, defenses / (defenses + Math.Max(1e-3f, s.CoverHalf)));
                    tries = 1f + defenses / Math.Max(1f, s.OverlapDefenses);
                }
                else if (!target.DefensesSeen)
                {
                    cover = s.UnseenCover; // never saw the planet: unknown is not absent
                    chance = s.DefaultChance;
                    tries = 1f;
                }
                else
                {
                    cover = 0f;
                    chance = s.DefaultChance;
                    tries = 1f;
                }
                float stopChance = 1f - (float)Math.Pow(1f - chance, tries);
                // Our own shots of this weapon at it correct the guessed coverage (defenses we never saw, better placement
                // than assumed). Salvos that saturated its rolls understate it; the prior weight keeps a few shots from deciding.
                int[] seen;
                if (target.Observed != null && target.Observed.TryGetValue(shots.Key, out seen) && seen != null && seen.Length >= 2
                    && seen[0] >= Math.Max(1, s.ObservedMinImpacts))
                {
                    if (stopChance <= 0f) { chance = s.DefaultChance; tries = 1f; stopChance = chance; }
                    float observedCover = Math.Min(s.MaxCover, seen[1] / (float)seen[0] / stopChance);
                    cover = (s.ObservedPriorWeight * cover + seen[0] * observedCover) / (s.ObservedPriorWeight + seen[0]);
                }
                float e = n * cover;
                eligible += e;
                intercepts += e * stopChance;
                // Expected rolls per eligible impact: tries until the first success, at most `tries`.
                rollsNeeded += e * (chance > 0f ? stopChance / chance : 1f);
            }
            target.Rolls = target.EnergyKnown ? Math.Max(0f, target.EnergyProduction) * s.RollEnergyShare / Math.Max(1f, s.RollCost) : float.MaxValue;
            float paid = rollsNeeded <= 0f ? 1f : Math.Min(1f, target.Rolls / rollsNeeded);
            target.Arriving = arriving;
            target.Eligible = eligible;
            target.Passing = Math.Max(0f, arriving - intercepts * paid);
            target.Value = target.Passing; // Decide adds the leader term across targets
        }

        // v0.16 item 4: guided-only estimate onto the committed target, and the precision predicate.
        public static void EstimatePrecision(StrategyDecision d, SalvoTarget best, IDictionary<string, float> salvo, float accuracy,
            Dictionary<string, Dictionary<string, float>> counters, StrategySettings s, IDictionary<string, float> accuracyById,
            ICollection<string> guidedIds, float guidedPopDamage, bool guidedFunded, IDictionary<string, float> guidedPopDamageById = null)
        {
            d.VisibleCities = best.VisibleCityPops != null ? best.VisibleCityPops.Count : 0;
            if (d.VisibleCities == 0 || guidedIds == null || guidedIds.Count == 0) return;
            int smallest = int.MaxValue;
            foreach (int pop in best.VisibleCityPops) if (pop > 0 && pop < smallest) smallest = pop;
            d.SmallestVisibleCityPop = smallest == int.MaxValue ? 0 : smallest;
            Dictionary<string, float> guidedSalvo = new Dictionary<string, float>();
            foreach (KeyValuePair<string, float> pair in salvo) if (guidedIds.Contains(pair.Key)) guidedSalvo[pair.Key] = pair.Value;
            Dictionary<string, float> guidedShots = null;
            if (best.Shots != null)
            {
                guidedShots = new Dictionary<string, float>();
                foreach (KeyValuePair<string, float> pair in best.Shots) if (guidedIds.Contains(pair.Key)) guidedShots[pair.Key] = pair.Value;
            }
            SalvoTarget g = new SalvoTarget
            {
                PlayerId = best.PlayerId, Name = best.Name, Score = best.Score, Defenses = best.Defenses, DefensesSeen = best.DefensesSeen,
                EnergyKnown = best.EnergyKnown, EnergyProduction = best.EnergyProduction, Shots = guidedShots, Observed = best.Observed,
            };
            EstimateSalvo(guidedSalvo, g, accuracy, counters, s, accuracyById);
            // v0.16 (Sol v0.16 M1): population damage per shot from the guided weapons that reach THIS target, weighted by
            // their shots (an unreachable heavy weapon must not inflate the kill estimate).
            if (guidedPopDamageById != null)
            {
                Dictionary<string, float> reach = guidedShots ?? guidedSalvo;
                float shots = 0f, weighted = 0f;
                foreach (KeyValuePair<string, float> pair in reach)
                {
                    float dmg;
                    if (!guidedPopDamageById.TryGetValue(pair.Key, out dmg)) continue;
                    shots += pair.Value;
                    weighted += pair.Value * dmg;
                }
                guidedPopDamage = shots > 0f ? weighted / shots : 0f;
            }
            d.GuidedPopDamage = guidedPopDamage;
            d.GuidedArriving = g.Arriving;
            d.GuidedPassing = g.Passing;
            float share = g.Arriving > 0f ? g.Passing / g.Arriving : 0f;
            d.Precision = PrecisionOpportunity.Holds(d.VisibleCities, g.Passing, share, guidedPopDamage, d.SmallestVisibleCityPop, guidedFunded,
                s.PrecisionMinGuided, s.PrecisionMinShare, s.PrecisionKillShare);
        }

        // v0.12: at firing time, call the strike off when fewer than this many weapons found a trajectory onto the committed
        // target. The max-hold fallback fires whatever it has.
        public static float AbortThreshold(int weapons, StrategySettings s)
        {
            return Math.Max(Math.Max(1, s.AbortBelowWeapons), s.AbortBelowShare * weapons);
        }

        public static bool ShouldAbort(int hitsOnCommit, int weapons, string reason, StrategySettings s)
        {
            if (reason == "max-hold" || reason == "attrition") return false;
            return hitsOnCommit < AbortThreshold(weapons, s);
        }

        // v0.14: capacity-loss fire. Our live (Normal, powered) weapons fell by at least max(AttritionMinLoss, AttritionLossShare x
        // last turn's) while under attack (impacts or damage last action phase). v0.14.1 (Sol v0.14 #5): the count also drops
        // when plants are lost or weapons sold; without an attack that is no reason to fire. lastWeapons < 0 = unknown.
        // v0.15.2: under attack with a salvo whose defenses are not the limit (see ReturnFirePassShare).
        public static bool ReturnFire(int weapons, float passing, float passShare, bool underAttack, StrategySettings s)
        {
            if (!underAttack || s.ReturnFirePassShare <= 0f || weapons < s.MinWeapons) return false;
            return passShare >= s.ReturnFirePassShare && passing >= Math.Max(0.01f, s.ReturnFireMinPassing);
        }

        // v0.19 (matches 22-24, Terra v0.19 #1-#2): late free fire. At the AI's end turn, after construction and before the
        // firing goal, a turn held only for energy ("below-saturation" with free fire otherwise met) fires when the energy and
        // material actually left cover the reservation the hold released. The turn's defense reserve, repairs and builds have
        // already been funded, so the salvo uses only what would go unspent. Match 24: Doc T23 held with 17,120 left.
        public static bool LateFreeFire(StrategyDecision d, int energyLeft, int materialLeft, int releasedEnergy, int releasedMaterial,
            StrategySettings s)
        {
            return LateFreeFireRefusal(d, energyLeft, materialLeft, releasedEnergy, releasedMaterial, s, false) == "";
        }

        // v0.20 (council S1, I1a): the same rule with an optional pulse-wait path, returning why it refused ("" = fire).
        // Pulse waits (a saturated salvo held for the pulse cadence) left energy unspent too: m25 Donnels T33 8,828 left vs a
        // 5,960 reservation, Zenon T33 6,544. A late volley on a pulse-wait turn must not move the pulse clock (the caller
        // keeps LastStrikeTurn and HoldTurns as they were), so the next scheduled pulse still fires in full.
        public static string LateFreeFireRefusal(StrategyDecision d, int energyLeft, int materialLeft, int releasedEnergy,
            int releasedMaterial, StrategySettings s, bool allowPulseWait)
        {
            if (d == null) return "no-decision";
            if (d.Fire) return "firing";
            if (!d.War) return "peace";
            if (d.CommitTargetId < 0) return "no-commit";
            bool energyHold = d.Reason == "below-saturation";
            bool pulseHold = d.Reason == "pulse-wait";
            if (!energyHold && !(pulseHold && allowPulseWait)) return "reason:" + d.Reason;
            if (!s.FreeFire) return "free-fire-off";
            if (d.Shots < s.MinWeapons) return "few-weapons";
            if (d.Passing < Math.Max(0.01f, s.FreeFireMinPassing)) return "few-passing";
            if (releasedEnergy <= 0) return "nothing-released";
            if (energyLeft < releasedEnergy) return "energy";
            if (materialLeft < Math.Max(0, releasedMaterial)) return "material";
            return "";
        }

        // v0.16.2: holding would release energy that would go unspent (freeEnergy < 0 = unknown: hold).
        public static bool FreeFireHolds(int weapons, float passing, float freeEnergy, float firingCost, StrategySettings s)
        {
            return s.FreeFire && weapons >= s.MinWeapons && passing >= Math.Max(0.01f, s.FreeFireMinPassing) && firingCost > 0f
                && freeEnergy >= firingCost;
        }

        // v0.16.2 (Terra v0.16.2 #3): energy a salvo can take without cutting this turn below last turn's use. Last turn's
        // actual construction surplus (energy-only purchases are spent, not surplus), capped by how much this turn would have
        // beyond last turn's use (reserve, repairs, construction) if it held: an income drop or new demand shrinks it.
        // lastUses = energy at last turn's construction start - its surplus; energyNowNet = this turn's energy with the firing
        // reservation taken. -1 = unknown.
        public static float FreeEnergy(float lastUnspent, float lastUses, float energyNowNet, float firingCost)
        {
            if (lastUnspent < 0f || lastUses < 0f) return -1f;
            return Math.Min(lastUnspent, energyNowNet + Math.Max(0f, firingCost) - lastUses);
        }

        // v0.16.2: the leading human is the commit when enough of the salvo reaches through his defenses (HumanFirstShare).
        public static bool HumanFirstHolds(SalvoTarget human, float maxScore, StrategySettings s, float maxPassing = -1f)
        {
            // A human our weapons found almost no trajectory onto (v0.12 low yield) is left to the value rule, which discounts him.
            if (human == null || human.Passing < Math.Max(0.01f, s.HumanFirstMinPassing)) return false;
            if (s.LowYieldTurns > 0 && human.LowYieldTurns >= s.LowYieldTurns) return false;
            bool byScore = s.HumanFirstShare > 0f && maxScore > 0f && human.Score >= s.HumanFirstShare * maxScore;
            bool byReach = s.HumanFirstReachShare > 0f && maxPassing > 0f && human.Passing >= s.HumanFirstReachShare * maxPassing // v0.18
                && maxScore > 0f && human.Score >= Math.Max(0f, s.HumanFirstReachMinScore) * maxScore;
            return byScore || byReach;
        }

        public static bool Attrition(int weapons, int lastWeapons, bool underAttack, StrategySettings s)
        {
            if (!underAttack || s.AttritionLossShare <= 0f || weapons >= lastWeapons) return false; // lastWeapons < 0 (unknown) ends here too
            int lost = lastWeapons - weapons;
            return lost >= Math.Max(1, s.AttritionMinLoss) && lost >= s.AttritionLossShare * lastWeapons;
        }

        // lastStrikeTurn: last turn we fired (-1000 never); holdTurns: consecutive war turns held with weapons;
        // lastCommitId: the enemy our weapons were pointed at last turn (-1 none).
        public static StrategyDecision Decide(int turn, bool war, IDictionary<string, float> salvo, float accuracy, IList<SalvoTarget> targets,
            Dictionary<string, Dictionary<string, float>> counters, int lastStrikeTurn, int holdTurns, int weapons, StrategySettings s,
            int lastCommitId = -1, int lastWeapons = -1, bool underAttack = false, IDictionary<string, float> accuracyById = null,
            bool hitLastPhase = false, ICollection<string> guidedIds = null, float guidedPopDamage = 0f, bool guidedFunded = false,
            IDictionary<string, float> guidedPopDamageById = null,
            IDictionary<int, int> lastPhaseImpactsBy = null, float freeEnergy = -1f, float firingCost = 0f, int lasers = 0)
        {
            StrategyDecision d = new StrategyDecision { War = war, Shots = weapons, Lasers = Math.Max(0, lasers) };
            float maxScore = 0f, maxPassing = 0f;
            SalvoTarget human = null;
            foreach (SalvoTarget t in targets)
            {
                EstimateSalvo(salvo, t, accuracy, counters, s, accuracyById);
                d.Targets.Add(t);
                maxScore = Math.Max(maxScore, t.Score);
                maxPassing = Math.Max(maxPassing, t.Passing); // v0.18
                if (t.IsHuman && human == null) human = t;
            }
            bool lasersOnly = weapons <= 0 && lasers > 0;
            SalvoTarget best = null, previous = null;
            foreach (SalvoTarget t in targets)
            {
                t.Value = lasersOnly
                    ? t.Score
                    : t.Passing * (1f + s.LeaderInfluence * (maxScore > 0f ? t.Score / maxScore : 0f));
                if (!lasersOnly && s.LowYieldTurns > 0 && t.LowYieldTurns >= s.LowYieldTurns) t.Value *= s.LowYieldDiscount;
                if (best == null || t.Value > best.Value) best = t;
                if (t.PlayerId == lastCommitId) previous = t;
            }
            // Stay on last turn's target unless another is clearly better: a new target costs a turn of aiming.
            if (previous != null && best != previous && best.Value < s.CommitStickiness * previous.Value) best = previous;
            // v0.16.2: the leading human is the commit whenever enough of the salvo reaches him (HumanFirstShare).
            if (lasersOnly)
            {
                if (human != null && s.HumanFirstShare > 0f && maxScore > 0f && human.Score >= s.HumanFirstShare * maxScore)
                {
                    d.HumanFirst = true;
                    best = human;
                }
            }
            else if (HumanFirstHolds(human, maxScore, s, maxPassing))
            {
                d.HumanFirst = true;
                best = human;
            }
            if (best == null || (weapons <= 0 && lasers <= 0))
            {
                d.Reason = "no-weapons";
                return d;
            }
            d.CommitTargetId = best.PlayerId;
            if (lasersOnly)
            {
                d.Reason = war ? "lasers-only" : "peace";
                return d;
            }
            d.Arriving = best.Arriving;
            d.Passing = best.Passing;
            d.PassShare = best.Arriving > 0f ? best.Passing / best.Arriving : 0f;
            if (!war)
            {
                d.Reason = "peace";
                return d;
            }
            // v0.16 item 4 (council S3): the guided part of the salvo onto the cities of the committed target we see now.
            // Match 16 held at T21 (9 Missiles, 7.65 through at 100%) and T22 (10.0 through) below MinPassingShots 12
            // while two cities were visible; at T23 none was. Both lanes' conditions must hold (PrecisionOpportunity).
            EstimatePrecision(d, best, salvo, accuracy, counters, s, accuracyById, guidedIds, guidedPopDamage, guidedFunded, guidedPopDamageById);
            // v0.16.2 (match 19): return fire answers the committed target's own shots. v0.15.3 counted any enemy impact, so the
            // human's volleys on Asona (T30-T35) were answered by firing at Brain. Without the per-shooter map: any impact.
            bool hitByCommit = hitLastPhase;
            if (lastPhaseImpactsBy != null)
            {
                int fromCommit;
                hitByCommit = lastPhaseImpactsBy.TryGetValue(best.PlayerId, out fromCommit) && fromCommit > 0;
            }
            d.HitByCommit = hitByCommit;
            bool pulseReady = turn - lastStrikeTurn >= Math.Max(1, s.StrikeEvery);
            bool saturated = d.Passing >= s.MinPassingShots && (d.PassShare >= s.MinPassShare || d.Passing >= s.BigSalvoShots);
            bool broken = d.PassShare >= s.BrokenPassShare && d.Passing >= s.MinPassingShots;
            // v0.11.1: no "aim first" turn (Terra v0.11 #1: the engine resets every trajectory search each turn, so a turn of
            // aiming carries nothing over). A strike whose weapons find no trajectory is called off at firing time instead.
            // v0.12 (Sol #2): max-hold first, so a strike after MaxHoldTurns held or aborted turns fires whatever aims (it is
            // exempt from the abort), instead of another "saturated" strike that aborts again.
            if (holdTurns >= s.MaxHoldTurns && pulseReady && d.Passing > 0f)
            {
                d.Fire = true; // never sit on weapons forever, small arsenals included
                d.Reason = "max-hold";
            }
            else if (d.Passing > 0f && Attrition(weapons, lastWeapons, underAttack, s))
            {
                // v0.14: use them or lose them, pulse or not (exempt from the abort, like max-hold).
                d.Fire = true;
                d.Reason = "attrition";
            }
            else if (ReturnFire(weapons, d.Passing, d.PassShare, hitByCommit, s))
            {
                // v0.15.2: trade blows instead of waiting for a bigger salvo (v0.15.3: the abort still applies).
                d.Fire = true;
                d.Reason = "return-fire";
            }
            else if (d.Precision && weapons >= s.MinWeapons)
            {
                // v0.16: a visible city with a credible kill does not wait for saturation or the pulse (subject to the abort).
                d.Fire = true;
                d.Reason = "precision";
            }
            else if (weapons >= s.MinWeapons && saturated && (pulseReady || broken))
            {
                d.Fire = true;
                d.Reason = pulseReady ? "saturated" : "broken";
            }
            else if (FreeFireHolds(weapons, d.Passing, freeEnergy, firingCost, s))
            {
                // v0.16.2: holding would only add to energy that goes unspent (subject to the abort).
                d.Fire = true;
                d.Reason = "free-fire";
            }
            else
            {
                d.Reason = weapons < s.MinWeapons ? "building" : !saturated ? "below-saturation" : "pulse-wait";
            }
            return d;
        }
    }
}
