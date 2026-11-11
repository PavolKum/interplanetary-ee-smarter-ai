using System;
using System.Collections.Generic;

namespace InterplanetaryAI.Brain
{
    // Who hurt whom, decayed per turn. The native AI has no such memory (its "vengeful threat" is a stub).
    public sealed class GrudgeLedger
    {
        private sealed class Entry
        {
            public float Value;
            public int Turn;
        }

        private readonly Dictionary<long, Entry> m_entries = new Dictionary<long, Entry>();
        private readonly float m_decayPerTurn;

        public GrudgeLedger(float decayPerTurn)
        {
            m_decayPerTurn = decayPerTurn;
        }

        public void Record(int victimId, int shooterId, int turn, int damage)
        {
            if (damage <= 0 || victimId == shooterId || shooterId < 0) return;
            long key = Key(victimId, shooterId);
            Entry entry;
            if (!m_entries.TryGetValue(key, out entry))
            {
                entry = new Entry { Value = 0f, Turn = turn };
                m_entries[key] = entry;
            }
            entry.Value = Decayed(entry, turn) + damage;
            entry.Turn = turn;
        }

        public float Get(int victimId, int shooterId, int turn)
        {
            Entry entry;
            if (!m_entries.TryGetValue(Key(victimId, shooterId), out entry)) return 0f;
            return Decayed(entry, turn);
        }

        public void Clear()
        {
            m_entries.Clear();
        }

        private float Decayed(Entry entry, int turn)
        {
            int age = Math.Max(0, turn - entry.Turn);
            return entry.Value * (float)Math.Pow(m_decayPerTurn, age);
        }

        private static long Key(int victimId, int shooterId)
        {
            return ((long)victimId << 32) | (uint)shooterId;
        }
    }

    // Per weapon: which targets it recently failed to find any trajectory onto. Planets orbit slowly,
    // so a target out of reach this turn is usually out of reach next turn too.
    public sealed class ReachabilityMemory
    {
        private readonly Dictionary<string, Dictionary<int, int>> m_failedTurnByWeapon = new Dictionary<string, Dictionary<int, int>>();
        private readonly int m_memoryTurns;

        public ReachabilityMemory(int memoryTurns)
        {
            m_memoryTurns = memoryTurns;
        }

        public void Report(string weaponKey, int targetId, int turn, bool foundTrajectory)
        {
            Dictionary<int, int> failed;
            if (!m_failedTurnByWeapon.TryGetValue(weaponKey, out failed))
            {
                failed = new Dictionary<int, int>();
                m_failedTurnByWeapon[weaponKey] = failed;
            }
            if (foundTrajectory) failed.Remove(targetId);
            else failed[targetId] = turn;
        }

        // v0.12: one turn's search results. A failure counts as "out of reach" only when enough weapons aimed at the same
        // target did find a trajectory (minFoundShare): otherwise the search ran out of time (the native search runs only
        // during the human's turn), not out of geometry. v0.11.1: 2-15 of ~50 weapons found one, the rest marked the target
        // unreachable, and the committed target flipped every turn. Successes always count. Returns failures recorded.
        public int ReportTurn(IList<string> weaponKeys, IList<int> targetIds, IList<bool> found, int turn, float minFoundShare)
        {
            Dictionary<int, int[]> byTarget = new Dictionary<int, int[]>(); // target -> [aimed, found]
            for (int i = 0; i < targetIds.Count; i++)
            {
                int[] c;
                if (!byTarget.TryGetValue(targetIds[i], out c)) { c = new int[2]; byTarget[targetIds[i]] = c; }
                c[0]++;
                if (found[i]) c[1]++;
            }
            int recorded = 0;
            for (int i = 0; i < weaponKeys.Count; i++)
            {
                if (found[i])
                {
                    Report(weaponKeys[i], targetIds[i], turn, true);
                    continue;
                }
                int[] c = byTarget[targetIds[i]];
                if (c[1] >= minFoundShare * c[0])
                {
                    Report(weaponKeys[i], targetIds[i], turn, false);
                    recorded++;
                }
            }
            return recorded;
        }

        public void FillUnreachable(string weaponKey, int turn, HashSet<int> into)
        {
            into.Clear();
            Dictionary<int, int> failed;
            if (!m_failedTurnByWeapon.TryGetValue(weaponKey, out failed)) return;
            foreach (KeyValuePair<int, int> pair in failed)
            {
                if (turn - pair.Value <= m_memoryTurns) into.Add(pair.Key);
            }
        }

        public void Clear()
        {
            m_failedTurnByWeapon.Clear();
        }
    }

    public static class AccuracyPlan
    {
        // Native AIs pre-roll a share of deliberate misses per turn (accuracy 0.4 / 0.75 / 0.9 / 1.0 by
        // difficulty). This re-splits the same shot count at the configured accuracy; carry keeps the
        // long-run rate exact without randomness.
        public static int PlannedHits(int totalShots, float accuracy, ref float carry)
        {
            if (totalShots <= 0) return 0;
            accuracy = Math.Max(0f, Math.Min(1f, accuracy));
            float exact = totalShots * accuracy + carry;
            int hits = (int)Math.Floor(exact + 1e-4f);
            if (hits > totalShots) hits = totalShots;
            carry = exact - hits;
            if (carry < 0f) carry = 0f;
            return hits;
        }

        // v0.15: guided weapons (second-phase targeting) plan hits at their own rate (Pavol, 2026-11-01: 0.85, his measured
        // Missile rate - 60 of 71 shots hit the planet), unguided at the level rate. The quota is over live weapons only.
        public static float MixedRate(int guided, float guidedRate, int unguided, float unguidedRate)
        {
            int n = Math.Max(0, guided) + Math.Max(0, unguided);
            if (n == 0) return unguidedRate;
            return (Math.Max(0, guided) * guidedRate + Math.Max(0, unguided) * unguidedRate) / n;
        }

        public static float ForLevel(float[] byLevel, int level)
        {
            if (byLevel == null || byLevel.Length == 0) return 1f;
            if (level < 0) level = 0;
            if (level >= byLevel.Length) level = byLevel.Length - 1;
            return byLevel[level];
        }
    }

    // Durability: population for cities (BaseBuilding.DealDamageToCity ruins a city at 0 population),
    // HP for every other building. Only compared within the same kind.
    public sealed class BuildingView
    {
        public bool IsCity;
        public int CurrentHp;
        public int MaxHp;
    }

    public static class StrikePlanner
    {
        // Players are defeated when their last city falls (PlayerManager.CheckPlayers), so guided
        // second-phase strikes go for the city closest to destruction; a share go for weapon buildings.
        public static int Choose(IList<BuildingView> candidates, float weaponBuildingShare, Random rng)
        {
            int weakestCity = -1;
            int weakestWeapon = -1;
            for (int i = 0; i < candidates.Count; i++)
            {
                BuildingView b = candidates[i];
                if (b.CurrentHp <= 0) continue;
                if (b.IsCity)
                {
                    if (weakestCity < 0 || b.CurrentHp < candidates[weakestCity].CurrentHp) weakestCity = i;
                }
                else if (weakestWeapon < 0 || b.CurrentHp < candidates[weakestWeapon].CurrentHp)
                {
                    weakestWeapon = i;
                }
            }
            if (weakestWeapon >= 0 && (weakestCity < 0 || rng.NextDouble() < weaponBuildingShare)) return weakestWeapon;
            return weakestCity;
        }
    }

    // v0.15 (Sol + Fable v0.14.2 audits): a guided volley spreads its shots. v0.14.1 sent 8 Missiles at one 330 HP weapon
    // (T22) because every targeting call saw the same unchanged durability. Each shot reserves its damage on the target it
    // picks; a target is full once the reserved damage reaches overkill x its durability (interceptions, splash).
    // Durability is live for Visible targets and the frozen observation for Shadows (never hidden live values).
    public sealed class StrikeCandidate
    {
        public bool IsCity;
        public bool IsPower;       // v0.23: an energy-producing building (not a city, not a weapon)
        public bool Shadow;
        public float Durability;   // population for cities, HP otherwise
        public float Allocated;    // damage already reserved on it this volley
    }

    public static class VolleyPlanner
    {
        // Cities first unless the weapon share draw says otherwise: among targets not yet full, the one with the least
        // durability left after reservations (finish kills first). When every target of a kind is full, the least
        // over-reserved one of that kind. -1 when there are no candidates.
        // v0.23: `preferPower` (its own share draw, checked first) picks the weakest visible power plant. Community
        // advice with the most independent sources, and what the human does to the AI (m30: Pris 26.5k -> 3.7k energy).
        // With no candidate of the preferred kind the order is city, weapon, power.
        public static int Pick(IList<StrikeCandidate> candidates, float overkill, bool preferWeapon, bool preferPower = false)
        {
            int city = Best(candidates, 0, overkill), weapon = Best(candidates, 1, overkill), power = Best(candidates, 2, overkill);
            if (preferPower && power >= 0) return power;
            if (preferWeapon && weapon >= 0) return weapon;
            return city >= 0 ? city : weapon >= 0 ? weapon : power;
        }

        // v0.23: one draw in [0,1) decides the preferred kind: power below powerShare, then weapon, else city.
        public static int Kind(double draw, float powerShare, float weaponShare)
        {
            if (draw < powerShare) return 2;
            return draw < powerShare + weaponShare ? 1 : 0;
        }

        private static int KindOf(StrikeCandidate c)
        {
            return c.IsCity ? 0 : c.IsPower ? 2 : 1;
        }

        private static int Best(IList<StrikeCandidate> candidates, int kind, float overkill)
        {
            int open = -1, full = -1;
            float openLeft = float.MaxValue, fullOver = float.MaxValue;
            for (int i = 0; i < candidates.Count; i++)
            {
                StrikeCandidate c = candidates[i];
                if (c == null || KindOf(c) != kind || c.Durability <= 0f) continue;
                float left = c.Durability * Math.Max(1f, overkill) - c.Allocated;
                if (left > 0f)
                {
                    float remaining = c.Durability - c.Allocated;
                    if (remaining < openLeft) { openLeft = remaining; open = i; }
                }
                else if (-left < fullOver)
                {
                    fullOver = -left; full = i;
                }
            }
            return open >= 0 ? open : full;
        }
    }

    // v0.14: placement throttle across turns. v0.11 carried a failing type's throttle (at most two queued a turn) only to the
    // turn just after, so a type with no room left was tried again in bulk later (v0.13.1: 6 Offshore Mines abandoned at T14,
    // 14 queued and 13 abandoned at T18). A type whose placements gave up 3+ times on `lastTurn` is throttled to
    // lastTurn + turns; a type queued with no failure that turn is released.
    public static class PlacementBackoff
    {
        public static Dictionary<string, int> Next(IDictionary<string, int> backoffUntil, IDictionary<string, int> failures,
            IDictionary<string, int> queued, int lastTurn, int turns)
        {
            Dictionary<string, int> next = new Dictionary<string, int>();
            if (turns <= 0) return next;
            if (backoffUntil != null)
            {
                foreach (KeyValuePair<string, int> pair in backoffUntil)
                {
                    if (pair.Value > lastTurn) next[pair.Key] = pair.Value;
                }
            }
            if (failures != null)
            {
                foreach (KeyValuePair<string, int> pair in failures)
                {
                    if (pair.Value >= 3) next[pair.Key] = lastTurn + turns;
                }
            }
            if (queued != null)
            {
                foreach (KeyValuePair<string, int> pair in queued)
                {
                    int failed = 0;
                    if (failures != null) failures.TryGetValue(pair.Key, out failed);
                    if (pair.Value > 0 && failed == 0) next.Remove(pair.Key);
                }
            }
            return next;
        }

        public static bool Throttled(IDictionary<string, int> backoffUntil, string id, int turn)
        {
            int until;
            return backoffUntil != null && backoffUntil.TryGetValue(id, out until) && until >= turn;
        }
    }
}
