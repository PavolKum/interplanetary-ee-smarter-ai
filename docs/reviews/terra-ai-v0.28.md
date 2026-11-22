I’ll trace the changed in-game paths against the decompiled game, then check the pure-code tests and logging contracts. I won’t build or modify anything.
One important risk has emerged: the reserve is decided from a laser’s assigned planet, but the firing code checks the planet it actually finds. I’m tracing whether the search can move between those planets before energy is spent.
The main issues are now clearer: the cap misses lasers queued earlier in the same turn, and the probe policy can stop rechecking a shielded target indefinitely. The suspected normal-path target/energy mismatch does not hold: firing requires a primary hit on the assigned planet.
verdict: ship with fixes — lasers off; do not ship — lasers on

The mixed-laser build can exceed its weapon cap and can stop rechecking a shielded target for the rest of a match. I would fix those before using another match to judge the policy.

**Confidence:** high in the static control-flow findings; medium in their frequency and balance impact. All changed Harmony and game-only paths remain **unverified in game**. This review was read-only: no build, tests, mutations, or game run.

## Findings

1. **Major — Laser purchases do not update the cap during the turn**  
   `AI/DirectorPatches.cs:424-430`, `AI/DirectorPatches.cs:1385-1389`, `AI/DirectorPatches.cs:1449-1455`

   `d.Lasers` is counted at turn start but is not incremented when a laser is queued. With 44 weapons against a cap of 45, the director can queue several lasers in the same turn because each purchase still sees 44. The next turn starts above the cap. If those excess lasers are ineffective against shields, the cap also prevents buying ordinary replacements until enough existing weapons are lost; there is no replacement mechanism in this path.

   **Fix:** Increment the appropriate laser count on a successful queue and reverse it on abandonment, as the ordinary-weapon count does. Test repeated purchases and failed placement. Decide separately whether a full cap of ineffective lasers should permit replacement.

2. **Major — Probes can never reach the shielded commitment**  
   `AI/StrategyPatches.cs:351-367`, `AI/LaserPatches.cs:201-215`, `AI/LaserPatches.cs:318-335`, `AI/Brain/Strategy.cs:402-411`

   The probe budget exists only on an ordinary fire turn, and assignment sends *every* laser to an unsuppressed fallback when one is available. Therefore no laser is assigned to probe the shielded commitment in that common mixed-game case. With only lasers, `Strategy.Decide` always returns `Fire=false`, so there are no probes at all. If remembered shields remain above the threshold, the AI can continue suppressing a target after those shields are destroyed or unpowered.

   The observed counts themselves are **laser-specific**, keyed by shooter, defender and `"wea_Laser"`; they do not mix in railguns or other weapons (`AI/Brain/DefenseLedger.cs:81-96,134-150`). History is a three-turn window, not permanent. Once it expires, however, the remembered-shield prior can sustain suppression without a probe.

   **Fix:** Assign and reserve a bounded number of explicit probes to each target that needs re-evaluation, even when fallback targets exist. Give laser-only armies a probe cadence. Test shield destruction, no ordinary weapons, fallback available, and probe count zero.

3. **Major — A planet-level LOS match can prevent a usable fallback**  
   `AI/LaserPatches.cs:190-215`, `AI/LaserPatches.cs:447-490`

   Assignment treats a planet in `m_validLaserTargets` as a usable target. That establishes a planet-level raycast, not that the AI can see and hit an intact building on it. If the committed planet passes that check but has no visible reachable building, the search can find a building on another planet only as a **secondary** target. The firing prefix requires a primary target, so the laser stays silent despite `LaserAllowFallback=true`.

   **Fix:** Make fallback depend on a successful visible-building trajectory, not just the planet list; promote a suitable unsuppressed secondary result or perform an ordered target search with an explicit successful assignment. Reconcile the energy reservation with whatever can ultimately fire.

4. **Major — An unusable urgent research target can be retried every turn**  
   `AI/EconomyPatches.cs:508-520`, `AI/EconomyPatches.cs:579-607`

   If an urgent sight, counter, laser or shield target cannot be queued while an owned queue exists, the code restores the old queue, removes the preemption key and returns **before** adding the target to `s_refused`. It can repeat on every subsequent turn. The old queue may still make progress, so this is not proof of a total science stall; the urgent target can nevertheless monopolize retries and prevent lower-priority urgent work from being queued. This matters to lasers-off users too because sight is now urgent by default.

   For valid targets I found no inherent infinite sight/laser/shield preemption loop: each successful urgent key is consumed once, and prerequisites are queued by the game. Research runs before the current director state is created, so `WarBlindLastTurn` normally reads the intended previous state (`decompiled/Interplanetary.AI/AICore.cs:103-110,162-168`). Its `>=` check can also accept a future state after a rewind; an exact previous-turn check would be safer.

   **Fix:** Distinguish transient failures from invalid/unavailable targets, log the failure, and use a bounded retry/backoff or refusal policy that lets other urgent research proceed. Test depth one, changing urgent heads, a failed preemption and save rewind.

5. **Major — The cap and strategy change lasers-off saved games too**  
   `AI/DirectorPatches.cs:424-430,1389`, `AI/StrategyPatches.cs:239-248,336-339`

   `d.Lasers` is not necessarily zero with `EnableLasers=false`: an existing or loaded laser building is counted regardless of the switch. It now consumes the ordinary weapon cap. An operational laser can also make strategy choose a `lasers-only` commitment where v0.27.2 returned `no-weapons`, even though the disabled laser patches will not make that laser fire. The count includes Solar Lasers, whereas ordinary superweapons are excluded from `IsAimedWeapon`.

   **Fix:** Gate laser participation in strategy and the combined cap on `Plugin.LasersActive`, and explicitly decide whether superweapons belong in that cap. Add a lasers-off saved-game regression case.

   Separately, the intended T12 sight promotion can preempt other planned or counter research even with lasers off; it changes research timing and may delay those technologies. That is an expected policy side effect, not equivalence with v0.27.2.

6. **Minor — “Native accuracy” is not native when override is off**  
   `AI/Patches.cs:360-374`, `AI/Brain/LaserTargeting.cs:71-75`, `decompiled/Interplanetary.AI/AIWeaponAccuracy.cs:12-25,29-56`

   Once an operational laser exists, the code replaces native predetermined hit results with a deterministic carry calculation at `Difficulty.Accuracy`. In particular, native level zero reduces the accuracy of its first result set; the replacement does not. Turning the accuracy override off therefore no longer preserves native ordinary-weapon accuracy behaviour.

   Also, excluding lasers from `DetermineShootingWeapons` is conditional on `RefreshFiringList`; with that option off, native trajectory registration can still call it with lasers present and consume ordinary slots.

   **Fix:** Define and document the desired override-off behaviour. If native accuracy is intended, derive non-laser results from the native sequence, including its early-game rule, and exclude lasers at every relevant selection call regardless of refresh configuration.

7. **Minor — The mutation suite has a stale, invalid mutant**  
   `AI/tools/mutants.tsv:54`, `AI/Brain/Tempo.cs:230-233`, `AI/tools/run_mutants.py:69-75`

   `laser-bought-blind` searches for the old two-condition source text, which the diff replaced. The runner requires exactly one occurrence, so this entry will be reported **INVALID** and the full mutation run will exit non-zero. I did not execute it.

   **Fix:** Update that mutant to the new expression and confirm it kills the intended blind-purchase check. The new pure tests cover individual rules, but do not exercise the adapter interactions behind findings 1–4; add state-transition or integration coverage for those rather than only more isolated helper assertions.

8. **Minor — I8’s changed metric and INFO labels can mislead**  
   `AI/tools/verify_gates.py:181-198,269-295`, `AI/LaserPatches.cs:299-347`, `AI/DirectorPatches.cs:1418-1423`

   The field names match: `selectedByTarget` is keyed by player nickname, and the suppression, probe, released-energy, director and research fields are written under the names the gate reads. But:

   - I8 adds **selected** lasers to ordinary primary trajectories and compares the result with the old predeclared baseline. Selection is not payment or impact, and this changes the metric’s comparability.
   - The INFO label “purchases refused” counts rejected **weapon options**, potentially multiple times, not distinct intended purchases.
   - `suppressed` is counted only after a laser found a primary target and `mayFire` is true; it is not a count of every laser held because of shields.
   - “First volley” ignores a laser’s first selection after T26, while ordinary fire is searched across all turns.

   **Fix:** Report the old I8 measure and the expanded measure separately, label selection as selection, and name refusal/suppression counters according to their actual denominators.

## Requested in-game path checks

- **Fields and types:** The reflected laser fields and `TargetEnemy`/`IsTurnOver` match the decompiled declarations (`decompiled/Interplanetary.AI.Trajectories/AILaserTrajectoryWeapon.cs:8-20`, `decompiled/Interplanetary.AI.Trajectories/AITrajectoryWeapon.cs:39-49`). Harmony installation and execution remain unverified.
- **Lists and empty targets:** The new building sort copies the player’s building list, so it does not sort that source list. The replacement update checks the building count before indexing; an empty list ends or advances the search. However, `MoveTargetFirst` **does reorder the game-owned valid-target list**, because `GetValidTargets` returns the underlying list (`decompiled/Interplanetary.PlayerDataManagement/PlayerValidLaserTargeting.cs:26-43`, `decompiled/Interplanetary.PlayerDataManagement/LaserTargetingData.cs:16-28`). Copy it before reordering if isolation is intended. An idle powered laser can also leave native readiness waiting for the core timeout, since native readiness checks for a primary trajectory rather than `IsTurnOver` (`decompiled/Interplanetary.AI/AIWeaponTargeting.cs:26-40`, `decompiled/Interplanetary.AI/AICore.cs:193-201`).
- **Temporary `m_weapons` removal:** On the normal and exception paths through `DetermineShootingWeapons`, the `finally` restores the saved list before the rest of the prefix runs. The decompiled method makes a local copy for its selection (`decompiled/Interplanetary.AI/AIWeaponTargetingGoal.cs:106-110`). I found no ordinary early return between removal and restoration. The `RefreshFiringList=false` limitation is finding 6.
- **Assignment and energy:** Assignment runs before either release, after native targeting initialization. On the normal stable path, a laser is selected only after finding a primary trajectory to its assigned planet, so I did **not** establish that a fallback or probe spends energy released for a different target. The highest-cost probe reservation is conservative. The game rechecks actual energy and material when a laser is targeted, so insufficient funds can refuse a shot rather than proving a negative balance (`decompiled/Interplanetary.PlayerDataManagement/PlayerWeaponHandler.cs:265-292`).
- **Reservation qualification:** Native upkeep snapshots all normal weapon buildings and their shooting-module costs; the laser reserve later sums powered registered lasers’ live building stats (`decompiled/Interplanetary.AI/AIResources.cs:38-62`, `AI/LaserPatches.cs:76-96`). They normally correspond, but they are not the same snapshot or eligibility set. The Enhanced data gives lasers no material firing cost; a modified ruleset could reopen the material-release conflict.
- **Late free fire:** Its arithmetic still reclaims `ReleasedEnergy` only, leaving `ReleasedLaserEnergy` separate. That split is internally consistent provided the laser reservation itself is correct. A late switch to fire does not recalculate probe allowance, so it does not introduce extra probes that turn.

Before the next match, I’d fix findings **1–4**, then verify the game log and a shield-removal/fallback scenario in play. The static review cannot establish that the new hooks install or that the turn completes on the live game surface.
