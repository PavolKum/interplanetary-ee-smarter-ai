I’ll trace the fixes through the current code and game behavior, then assess the energy exposure and match verdict separately.
The original fallback-plus-backup reservation case is covered algebraically. I’m checking whether the in-game cost and target-list adapters satisfy the assumptions behind that proof; the pure-rule tests alone can’t establish that.
verdict: ship with fixes — lasers on, for a throwaway integration match  
verdict: ship — lasers off

The original fallback-and-backup reservation bug is fixed for the cases reviewed. The main remaining concern is **when firing costs change after the turn-start reservation**: the game can charge more than was reserved. I would still run the throwaway mixed match, but treat it as an integration test, not a clean balance test.

**Confidence:** High in the static control flow; medium in how often the remaining issues affect a match. I did not build, run tests or mutations, or play the game. Harmony installation, actual firing and timing remain **unverified in game**.

## Findings

### 1. Major — A queued laser upgrade can raise the cost after reservation

`AI/LaserPatches.cs:80-93,125-155`; `AI/StrategyPatches.cs:389-394,448-460`; `AI/DirectorPatches.cs:2339-2350,2365-2386`; `decompiled/Interplanetary.AI/AIActions.cs:43-49,96-105`; `decompiled/Interplanetary.PlayerDataManagement/PlayerWeaponHandler.cs:265-286,390-393`

The reservation uses the weapon’s cost at turn start. The director can subsequently queue a damage upgrade that raises firing cost; queued upgrades execute before the laser targeting actions, and the game updates the weapon’s shooting cost when the upgrade installs.

For example, an Enhanced Laser Population Damage upgrade raises a 300-energy shot to 375; Laser All Damage raises it to 390 (`docs/ruleset/embedded/enhanced/UpgradesData.csv:2,107`). If construction spends the difference, the later payment check can refuse a selected shot. The director checks the *ongoing upkeep cap*, but that is not a reservation of this turn’s extra firing energy.

**Fix:** Account for the projected positive firing-cost delta when queuing an upgrade to a potentially firing weapon, or defer such upgrades until after firing. Exercise the actual queue → upgrade → payment sequence. This is a broader timing issue than the original fallback bug; verify ordinary weapons too.

### 2. Major — Recovery can still be unreachable with fewer than two recent impacts

`AI/Brain/LaserTargeting.cs:17-22,30-41,101-110`; `AI/StrategyPatches.cs:359-376`; `AI/Brain/DefenseLedger.cs:99-117,134-150`

The new threshold fixes the reported **two-probe** default case, but it assumes the configured allowance becomes actual impacts. Suppose only one laser can find a building on the committed planet and ordinary volleys occur at least three turns apart. Each probe can pass, yet the previous one ages out of the three-turn ledger before the next is observed. The sample never reaches two, so remembered shields can keep suppressing the target indefinitely.

This can also arise when a nominal second probe falls back or fails to aim. Separately, only the committed target receives probes, so a suppressed non-commit target can remain untested until commitment changes.

**Fix:** Accumulate recovery evidence separately over a bounded longer window, or adapt the threshold to probes that can actually reach the target. Test the real ledger/cadence transition, including one successful probe per sparse volley and a fallback probe.

### 3. Minor — Two-probe recovery can flap into a full volley

`AI/Brain/LaserTargeting.cs:30-41`; `AI/Plugin.cs:311,561-562,873-878`

Yes. Once older observations have aged out, one pass out of two is 50%, exceeding the default 15% threshold. Full fire can resume even while most shields remain effective; a sufficiently unsuccessful volley can suppress it again next turn. A pass may reflect an uncovered location or exhausted defense energy, rather than a random failure of an otherwise fully effective shield (`decompiled/Interplanetary.PlayerDataManagement/PlayerDefenseHandler.cs:223-250,264-269`).

For a fresh fleet respecting the default **45 combined-weapon cap**, assuming 45 regular lasers can aim and each costs the observed base **300 energy**, a resumed volley can cost **13,500 energy**. Compared with two 300-energy probes, that is **12,900 extra**, potentially all intercepted. The cap is not a universal bound: loaded over-cap fleets, changed settings and upgrades change the number. Smaller volleys can remain unsuppressed for multiple turns while the passing observation stays in the rolling window, so 13,500 is a *single-volley illustration*, not a bound on an entire episode. The 300-energy base is supported by the prior match (`docs/playtests/2026-11-16-v0.27.2-match35.md:23-25`).

**Fix:** Consider a graduated recovery volley or hysteresis, and log the laser-specific observations behind each transition. For a **throwaway test match**, the exposure is acceptable if we recognize that it can distort AI economy and balance.

### 4. Minor — `suppressedIdle` can still claim every target was shielded when it was not

`AI/LaserPatches.cs:209-235`; `AI/tools/verify_gates.py:282-286`

The split fixes the original conflation with aimed lasers, and “probe selections” is now accurately labelled. However, the idle counter increments whenever there is any LOS target and the suppression collection is non-null; it does not check that all LOS targets are suppressed.

For example, with fallback disabled, a laser unable to reach its commitment can be marked idle even though another reachable enemy is unsuppressed. The gate nevertheless says “every target shielded.”

**Fix:** Count that reason only when every eligible LOS target is actually suppressed, or label it more generally as idle at assignment.

## Answers to the review questions

### A. Disposition of the previous findings and snapshot

| Previous item | Status |
|---|---|
| **#1 Recovery** | **Partly resolved.** Two actual recent impacts can clear the prior; sparse or fewer-than-allowed probes can still fail to accumulate enough evidence. Findings 2–3. |
| **#2 Fallback reservation** | **Resolved for the reported selection scenarios**, including mixed start-of-turn costs, under the normal successful-assignment assumptions. The later upgrade/payment exposure is finding 1. |
| **#3 Abandon** | **Resolved statically.** The decrement uses the same cap predicate as the queue increment and is clamped at zero (`AI/DirectorPatches.cs:337-340,1468-1469,3447-3452`). |
| **#4 Counters** | **Partly resolved.** Held-with-target and idle are separated, and probe selections are labelled correctly; the idle reason remains overstated in the strict-targeting case. Finding 4. |
| **Snapshot** | **Resolved for the reported list-reset hazard.** The laser copies the completed list immediately after `GetValidTargets` returns, before the next laser begins (`decompiled/Interplanetary.AI.Trajectories/AILaserTrajectoryWeapon.cs:27-38`; `AI/LaserPatches.cs:431-438`). The copy is shallow, but the inspected reset clears the source list and creates new target entries rather than mutating the copied entries (`decompiled/Interplanetary.PlayerDataManagement/LaserTargetingData.cs:38-44,76-85`). Live behavior remains unverified. |

### C. Is reservation an upper bound?

**For the original assignment-to-selection case, yes**, provided assignment completes normally and costs are measured at reservation time:

- Every unsuppressed-primary or fallback-capable probe laser is fully reserved.
- Of the remaining suppressed-only lasers, selection can use at most the probe budget, and reserving the highest costs covers any such subset.
- This remains true for mixed costs; it may conservatively over-reserve when a fallback-capable laser itself consumes a probe slot.

**It is not an unconditional upper bound on the later payment amount**, because queued upgrades can increase costs after reservation, as in finding 1. The added tests check the pure arithmetic, not that in-game timing.

### E. Match verdict

- **Lasers on:** Suitable for the requested throwaway integration match with the findings above understood. Check `laser-fire` selections against `laser-paid`, especially on turns with weapon upgrades, and inspect shield suppression/recovery across turns. `SmartLevels = 0,1,2,3` makes all four levels Smarter AI; it is not a native-versus-modded comparison.
- **Lasers off:** Ship. The laser hooks are gated off; the prior review’s qualification still applies that the bounded research-failure policy changes some non-laser research behavior.

The reported **816 checks and 75 killed mutants** are useful evidence, but I did not independently run them; they do not establish the in-game adapter and action-order transitions above.
