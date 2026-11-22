using System;
using System.Collections.Generic;

namespace InterplanetaryAI.Brain
{
    // v0.28 firing-side pure rules for lasers:
    //  1. Suppress regular lasers against a target whose shields intercept them (observed rate or remembered shields),
    //     allowing cheap probes on ordinary volley turns so the AI detects when shields drop or run dry.
    //  2. Aim each laser at the committed target first, falling back by enemy score among unsuppressed enemies in LOS
    //     when allowFallback is enabled (L1b).
    //  3. Release suppressed/idle laser firing upkeep safely (fail-closed on sentinel/error values).
    //  4. Compute non-laser native hit goal when AccuracyOverride is off so lasers never inflate or steal ordinary slots.
    public static class LaserTargeting
    {
        public const int ReserveErrorSentinel = int.MaxValue / 4;

        // Recovery threshold a probe cadence can actually reach within the ledger's rolling window (Terra v0.28.1 #1).
        public static int RecoveryMinImpacts(int minImpacts, int probeCount)
        {
            if (probeCount <= 0) return Math.Max(1, minImpacts);
            int rec = Math.Max(1, probeCount);
            return minImpacts > 0 ? Math.Min(minImpacts, rec) : rec;
        }

        // True when a target's defenses stop regular lasers (wea_Laser):
        //  - Primary (observed): once at least minImpacts shots landed on this target, raw observed pass < minPassShare.
        //  - Recovery (Terra v0.28.1 #1): once at least recoveryMinImpacts probe shots landed and pass >= minPassShare,
        //    observed truth overrides the remembered-shield prior even below minImpacts (e.g. visible unpowered shields).
        //  - Prior (before enough impacts observed): remembered Shield Defense count reaches shieldFullCover.
        public static bool TargetShielded(int observedImpacts, int observedIntercepted, int knownShields,
            float shieldFullCover, int minImpacts, float minPassShare, int recoveryMinImpacts = 0)
        {
            if (minPassShare <= 0f) return false;
            if (observedImpacts > 0)
            {
                int stopped = Math.Max(0, Math.Min(observedImpacts, observedIntercepted));
                float pass = 1f - stopped / (float)observedImpacts;
                if (minImpacts > 0 && observedImpacts >= minImpacts) return pass < minPassShare;
                if (recoveryMinImpacts > 0 && observedImpacts >= recoveryMinImpacts && pass >= minPassShare) return false;
            }
            return shieldFullCover > 0f && knownShields >= shieldFullCover;
        }

        // Choose a target player id for one laser from the planets in its line of sight (validLosIds).
        // Prefers commitId when in LOS and unsuppressed; if allowFallback is true (L1b), falls back to the highest-scored
        // unsuppressed enemy in LOS. Returns -1 when no unsuppressed target is reachable.
        public static int PickLaserTarget(int commitId, IList<int> enemiesByScore, ICollection<int> validLosIds,
            ICollection<int> suppressedIds, bool allowFallback)
        {
            if (validLosIds == null || validLosIds.Count == 0) return -1;
            if (commitId >= 0 && validLosIds.Contains(commitId) && !IsSuppressed(suppressedIds, commitId))
            {
                return commitId;
            }
            if (!allowFallback || enemiesByScore == null) return -1;
            foreach (int enemyId in enemiesByScore)
            {
                if (enemyId == commitId) continue;
                if (validLosIds.Contains(enemyId) && !IsSuppressed(suppressedIds, enemyId)) return enemyId;
            }
            return -1;
        }

        // Decide primary target for one laser slot in a fleet (Terra v0.28 #2):
        //  - If commit is suppressed, in LOS, and probesAssigned < probeBudget: explicitly assign commit as a probe
        //    EVEN WHEN unsuppressed fallbacks exist, so shielded commits are still re-evaluated.
        //  - Otherwise delegate to PickLaserTarget (commit if unsuppressed, else highest-scored unsuppressed fallback).
        public static int PickLaserSlot(int commitId, IList<int> enemiesByScore, ICollection<int> validLosIds,
            ICollection<int> suppressedIds, bool allowFallback, int probeBudget, ref int probesAssigned, out bool isProbe)
        {
            isProbe = false;
            if (validLosIds == null || validLosIds.Count == 0) return -1;
            if (commitId >= 0 && IsSuppressed(suppressedIds, commitId) && probesAssigned < probeBudget && validLosIds.Contains(commitId))
            {
                probesAssigned++;
                isProbe = true;
                return commitId;
            }
            return PickLaserTarget(commitId, enemiesByScore, validLosIds, suppressedIds, allowFallback);
        }

        // Ordered enemy player IDs for one laser to scan for a visible reachable building (Terra v0.28 #3).
        // Primary comes first (may be suppressed for an explicit probe); when allowFallback is true, remaining
        // unsuppressed enemies in LOS follow in enemiesByScore order so a primary planet with no visible building
        // falls back cleanly without scanning other shielded planets.
        public static List<int> OrderLaserCandidates(int primaryId, IList<int> enemiesByScore, ICollection<int> validLosIds,
            ICollection<int> suppressedIds, bool allowFallback)
        {
            List<int> order = new List<int>();
            if (validLosIds == null || validLosIds.Count == 0) return order;
            if (primaryId >= 0 && validLosIds.Contains(primaryId)) order.Add(primaryId);
            if (!allowFallback || enemiesByScore == null) return order;
            foreach (int enemyId in enemiesByScore)
            {
                if (enemyId == primaryId) continue;
                if (validLosIds.Contains(enemyId) && !IsSuppressed(suppressedIds, enemyId)) order.Add(enemyId);
            }
            return order;
        }

        // Cheap probe shots allowed against a suppressed committed target:
        //  - Mixed armies: on ordinary volley turns (ordinaryFire == true).
        //  - Lasers-only armies (no ordinary weapons, so ordinaryFire is always false): every lasersOnlyEvery turns (Terra v0.28 #2).
        public static int ProbeAllowance(bool ordinaryFire, bool targetSuppressed, int probeCount,
            bool lasersOnly = false, int turn = 0, int lasersOnlyEvery = 2)
        {
            if (!targetSuppressed || probeCount <= 0) return 0;
            if (ordinaryFire) return probeCount;
            if (lasersOnly && lasersOnlyEvery > 0 && turn >= 0 && turn % lasersOnlyEvery == 0) return probeCount;
            return 0;
        }

        // Total firing energy to keep reserved across the laser fleet (Terra v0.28.1 #2):
        //  - alwaysReservedCosts: lasers with an unsuppressed primary target PLUS explicit probe lasers that also carry an
        //    unsuppressed fallback candidate (so a probe that falls back cannot free a slot for a backup probe unreserved).
        //  - suppressedOnlyCosts: lasers whose ONLY candidate is a suppressed target; reserves the top probeBudget highest
        //    costs so mixed firing-cost upgrades never under-reserve.
        public static int ActiveLaserReserve(IList<int> alwaysReservedCosts, IList<int> suppressedOnlyCosts, int probeBudget)
        {
            int sum = 0;
            if (alwaysReservedCosts != null)
            {
                foreach (int c in alwaysReservedCosts) if (c > 0) sum += c;
            }
            if (probeBudget > 0 && suppressedOnlyCosts != null && suppressedOnlyCosts.Count > 0)
            {
                List<int> sorted = new List<int>(suppressedOnlyCosts.Count);
                foreach (int c in suppressedOnlyCosts) if (c > 0) sorted.Add(c);
                sorted.Sort((a, b) => b.CompareTo(a));
                int take = Math.Min(probeBudget, sorted.Count);
                for (int i = 0; i < take; i++) sum += sorted[i];
            }
            return sum;
        }

        // Energy from suppressed/idle lasers that can safely be released back to construction/other weapons.
        // Fail-closed: returns 0 if either reserve count failed (sentinel or negative).
        public static int SuppressedLaserRelease(int totalLaserReserve, int activeLaserReserve, int availableUpkeep)
        {
            if (totalLaserReserve < 0 || activeLaserReserve < 0) return 0;
            if (totalLaserReserve >= ReserveErrorSentinel || activeLaserReserve >= ReserveErrorSentinel) return 0;
            int unused = Math.Max(0, totalLaserReserve - activeLaserReserve);
            return Math.Min(Math.Max(0, availableUpkeep), unused);
        }

        // Native ordinary-weapon hit count when AccuracyOverride is off and lasers are active: computed from non-laser
        // live weapons only so lasers neither inflate Hits nor steal ordinary hit slots.
        public static int NonLaserNativeHits(int nonLaserLive, float nativeAccuracy, ref float carry)
        {
            return AccuracyPlan.PlannedHits(nonLaserLive, nativeAccuracy, ref carry);
        }

        // Target building priority for laser aiming (0.5 AoE, exact hit): Cities > Weapons > Power > other.
        public static int BuildingPriority(bool isCity, bool isWeapon, bool isPower)
        {
            if (isCity) return 3;
            if (isWeapon) return 2;
            if (isPower) return 1;
            return 0;
        }

        private static bool IsSuppressed(ICollection<int> suppressedIds, int playerId)
        {
            return suppressedIds != null && suppressedIds.Contains(playerId);
        }
    }
}
