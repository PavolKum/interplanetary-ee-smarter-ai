I’ll trace the firing path against the decompiled game first, then check the intel, research, gate and migration changes. I’ll keep this read-only and treat in-game paths as unverified.
The native laser shot input is allocated even without a projectile trajectory, so the firing path is reachable. I’m checking its interaction with the existing quota and energy-release logic now; those are the less obvious risks.
verdict: ship with fixes — v0.26; do not ship — v0.27 with lasers enabled.

**Confidence: high** in the code-path findings; **medium** in their in-game frequency and balance impact. This was a static, read-only review: no build, tests, or game run. All Harmony and game-only behavior remains unverified in the running game.

The v0.27 firing route is real, but the laser-only match would currently test a distorted economy and volley policy. In particular, the AI releases laser firing money for construction and then tries to fire the lasers anyway. The v0.26 intel change is directionally sound, but its success gate can report a pass without evidence of success.

## Findings

1. **Major — Laser fire spends energy that the strategy already released for construction.**  
   `AI/StrategyPatches.cs:283-295`, `AI/StrategyPatches.cs:310-312`, `AI/StrategyPatches.cs:342-352`, `AI/LaserPatches.cs:61-74`

   On a hold, `Release` returns the **entire** native weapon reservation, including lasers, to the construction budget. The new prefix then adds aimed lasers back to the firing list at war. With only lasers, strategy reports `no-weapons` and holds every turn, so this happens every war turn. Construction actions are queued before weapon actions; actual laser payment is checked again when actions execute. Consequently, construction can consume the laser budget, shots can be refused, or shots can consume energy the director believed was reserved for defense. The earlier `AIActions` check is not a reservation: it checks the current resource balance before the queued actions execute (`decompiled/Interplanetary.AI/AIActions.cs:145-175`, `decompiled/Interplanetary.PlayerDataManagement/PlayerWeaponHandler.cs:265-292`).

   **Fix:** Keep a separate laser firing reservation whenever lasers may fire; release only the held non-laser portion. Account for both energy and material and reconcile the reserve with defense and late-free-fire bookkeeping.

2. **Major — Lasers corrupt the ordinary volley’s quota, abort decision, and pulse history.**  
   `AI/Patches.cs:337-370`, `AI/Patches.cs:452-477`, `AI/Patches.cs:707-729`, `AI/Patches.cs:798-802`, `AI/StrategyPatches.cs:123-150`

   Lasers have a second targeting phase, so `IsGuided` counts them as guided (`decompiled/Interplanetary.Weapons/WeaponTargetingModule.cs:32-39`). They enter the guided accuracy quota and native `DetermineShootingWeapons` can fill `Hits` with them. Adding lasers to `excluded` prevents quota *refill* with them, but does not remove lasers already in `classHits`. They can therefore occupy guided hit slots that would otherwise go to missiles.

   They can also count toward the call-off’s `onCommit`, even though strategy’s shot count excludes lasers. After the new prefix, the postfix counts laser list entries as volley shots: a laser fired on a pulse-wait hold can reset `LastStrikeTurn` and `HoldTurns`, postponing the ordinary volley. The `fire-plan` record is written before the laser prefix and therefore does not describe the final list.

   **Fix:** Exclude lasers consistently from ordinary accuracy planning, native selection/quota reconciliation, abort counts, reachability/volley history, and ordinary fire-plan records. Track laser shots separately.

3. **Major — `LasersOnly` can stay blind and buy lasers that cannot shoot.**  
   `AI/DirectorPatches.cs:417-418`, `AI/DirectorPatches.cs:603`, `AI/DirectorPatches.cs:1091-1094`, `AI/DirectorPatches.cs:1189-1196`, `AI/DirectorPatches.cs:1376-1389`, `AI/LaserPatches.cs:200-207`

   Lasers are excluded from `d.AimedWeapons`, so a laser-only AI never qualifies for the v0.26 `WarBlind` fast bid or its higher building cap. `IsPrecisionWeapon` also recognizes only missiles and nuclear missiles, so the director can buy lasers while blind. Yet the laser search requires a currently **Visible** building; shadow or invisible targets will not do. The AI can thus invest in an arsenal that cannot fire while the intel bid remains on the slower, more restrictive policy.

   **Fix:** Count operational lasers as sight-dependent weapons for the intel policy, and explicitly decide whether blind laser purchases should be withheld. Log that decision. This matters especially for the proposed throwaway match.

4. **Major — A laser-only test can be weaponless for the whole match, and the log does not make that obvious.**  
   `AI/DirectorPatches.cs:983-985`, `AI/DirectorPatches.cs:1360-1415`, `AI/EconomyPatches.cs:479-481`, `AI/EconomyPatches.cs:516-551`

   The test switch rejects ordinary weapons and superweapons, but the research promotion runs only when the research-plan hook is enabled and reaches the plan-building code. An existing owned queue is retained until it drains; an unavailable, refused, disabled, misconfigured, or too-late laser tech can leave no buildable weapon throughout the match. This is a reasonable *temporary condition* for a laser-only experiment, but a whole match without exercising lasers is not a useful test. The startup line says `LASERS ONLY`, yet the laser INFO line appears only if a `laser-fire` record exists.

   **Fix:** Log an explicit test-mode status each turn or at key transitions: laser tech progress/queue position, buildable laser options and refusal reason, built/powered/aimed lasers, and actual paid shots. Make the post-match tool say **UNTESTED: no laser fired** when appropriate.

5. **Major — The laser research override does not reliably take effect at turn 12 and can displace urgent counter-research.**  
   `AI/EconomyPatches.cs:505-526`, `AI/EconomyPatches.cs:543-551`, `AI/EconomyPatches.cs:558-587`

   At T12 an existing mod-owned queue returns at line 524 before the laser plan is constructed. The laser is promoted only at a later queue boundary or preemption; it is not a T12 preemption. Conversely, if an urgent counter triggers preemption, the laser is inserted **ahead of** the urgent technology. With queue depth one, the counter can be dropped from the new queue after its one-time preemption has already been recorded.

   The game does recursively add prerequisites (`decompiled/Interplanetary.PlayerDataManagement/PlayerTechnologyHandler.cs:480-527`), and the head-availability check protects against an unresearchable head. A refused laser on an empty queue is added to `s_refused` and skipped; after a failed preemption the old queue is restored instead. I do **not** see evidence that an ordinary valid laser prerequisite chain inherently stalls research. The delay and priority inversion are the concrete failures.

   **Fix:** Decide explicitly whether T12 means “preempt now” or “next queue boundary,” and log it. Preserve urgent counter-research ahead of the experimental laser target; mark an urgent preemption complete only once its target is actually queued.

6. **Major — `laser-fire.fired` means “selected,” not “paid or fired.”**  
   `AI/LaserPatches.cs:64-79`, `AI/tools/verify_gates.py:239-242`, `AI/Patches.cs:529-530`, `AI/Patches.cs:597-611`

   The record is emitted before native trajectory processing, before action execution and before payment. A selected laser can fail an affordability check later. The existing `fire-paid` hook targets the projectile overload, whereas lasers use `CompleteLaserFirstPhaseTargeting`, so it does not prove laser payment. The gate then sums selected lasers under the label “fired.”

   **Fix:** Rename this value to `selected`, instrument the laser-specific payment result, and separately count completed targeting or observed impacts. Make INFO show the selection-to-payment funnel rather than asserting fire.

7. **Major — Gate I12 can pass with no valid opportunity or with incomplete fields.**  
   `AI/tools/verify_gates.py:224-238`

   A single war director record containing `intelCredited` is enough to make the gate testable. If there are **zero** blind war turns, or if relevant records omit `blind`, `aimedWeapons`, `intelSpent`, or `queued`, the defaults can produce zero idle turns and a PASS. The gate also uses fixed `0.1` and `0.5` even when the init record contains non-default settings. Finally, `aimedWeapons` is logged after purchases during the turn, whereas `warBlind` was computed from the start-of-turn count, so the gate can classify a turn differently from the policy it is meant to assess.

   The standard keys themselves match: arrays are recorded as `intel:<id>` and Lidar as `upgrade:<id containing IntelYield>` (`AI/DirectorPatches.cs:2097`, `AI/DirectorPatches.cs:2125`).

   **Fix:** Require complete fields and at least one eligible opportunity; otherwise report UNTESTED. Use the logged start-of-turn `warBlind`, effective configuration, and explicit intel purchase counters. Test incomplete and non-default logs.

8. **Major — Refunded or unfinished intel purchases still look like successful bidding.**  
   `AI/DirectorPatches.cs:830-840`, `AI/DirectorPatches.cs:3350-3364`, `AI/DirectorPatches.cs:3381-3383`, `AI/DirectorPatches.cs:3424`, `AI/tools/verify_gates.py:227`

   An array is recorded as spent and added to the batch when queued. If its placement is abandoned, construction resources are refunded, but the intel bid’s `SpentEnergy` and `BatchBought` are not reversed, and the `intel:` action remains in the log. A failed placement can therefore consume budget, receive a failed verdict, and make I12 count the turn as a purchase. End-of-turn unfinished searches similarly need an outcome check.

   **Fix:** Reconcile intel batches and spend against terminal placement/upgrade outcomes. Keep queued, placed, abandoned, and pending counts distinct, and define I12 against the intended one.

9. **Minor — Intel evaluation window and success signal are conditional on the *verdict* turn, not the batch.**  
   `AI/DirectorPatches.cs:593-610`, `AI/DirectorPatches.cs:817-819`, `AI/Brain/Tempo.cs:195-216`, `AI/Brain/Tempo.cs:265-269`

   `WarBlind` is normally computed once at director start and reused by `Evaluate` and `Allowed`; it does not ordinarily flip between them during construction. A batch is cleared on evaluation, so it is not normally judged twice. But it **can change between turns**: if candidates reappear on the next turn, `WarBlind` becomes false and the batch waits two turns rather than receiving the promised one-turn verdict. Conversely, losing sight can shorten an older batch’s wait.

   Candidate count is also a noisy proxy: enemy construction, destruction, changing visibility, or a change of committed target can change it without the batch causing the change. The stop-loss bounds repeated failures, but a transient candidate gain resets the failure run. An unpowered or unplaced array may also show no benefit at the first verdict. Normal placed buildings become active at turn start before intel is refreshed (`decompiled/Interplanetary.Prefabs/BaseBuilding.cs:995-1000`, `decompiled/Interplanetary.GameEngine/PlayerManager.cs:664-675`); that supports a one-turn check for a successfully placed, powered array, but does not prove every queued purchase contributed.

   **Fix:** Store the batch’s evaluation policy and target identity at purchase; assess after confirmed placement/upgrade and power. Log component signals and interpret candidate gains as correlation, not proof of causation.

10. **Minor — Intel construction spend is bounded, but recurring upkeep is not bounded by that budget.**  
    `AI/Brain/Tempo.cs:230-250`, `AI/DirectorPatches.cs:810-835`

    With the default positive budget share, cumulative recorded purchase spend is limited to 10% of credited production, and the war cap is 36 arrays, subject to slots and affordability. That is **not** a 10% cap on recurring array/Lidar upkeep. The higher cap and suppression of the failure-only stop make the match-16 outcome—4,940 energy per turn for 30 arrays—a relevant balance risk, not an unbounded purchase loop.

    **Fix:** Log current and projected intel upkeep separately and consider a production-relative upkeep guard, validated against a blind-war match.

## Firing-path walkthrough

Assuming all three lasers are powered, the goal hook is reached, the two prefixes run in priority order, and two lasers found primary targets:

| Turn | Lists when native `TargetWeapons` runs | Result |
|---|---|---|
| Strategy fires at war | The laser prefix removes lasers from both lists and adds the two aimed lasers to **hitting**. Ordinary entries remain, subject to the existing quota and abort issues above. | Both laser inputs reach the native laser branch. Actual payment and firing remain conditional. |
| Strategy holds at war | The normal prefix clears both lists and returns from its own prefix. The later laser prefix adds the two aimed lasers to **hitting**; missing remains empty. | Both are selected despite the hold; their reservation may already have been spent on construction. |
| `LasersOnly`, no ordinary weapons | Strategy reports `no-weapons`, `Fire=false`, `War=true`, and releases upkeep. The later prefix again adds the two aimed lasers to hitting. | Same payment conflict; the third laser is omitted. |

The non-obvious detail is that `Hit` is **not null** merely because no projectile trajectory exists: the base constructor allocates the input, and the primary-found flag makes `Hit` return it (`decompiled/Interplanetary.AI.Trajectories/AITrajectoryWeapon.cs:55-68`, `:121-129`). The laser calculation prefix skips projectile calculation, after which native `targetWeapons` queues laser first- and second-phase actions.

- **Double fire:** I found no normal same-turn duplicate path: the laser prefix removes prior laser entries and uses `Contains` before adding; `AreWeaponsTargeted` is set by the native body. The postfix and `LateFreeFire` do not directly queue another laser shot.
- **Null or stale target:** The prefix requires a non-null planet and a current-turn primary-found flag. Native laser `BeginTurn` resets the planet and position, and targeting resets the flags. I found no normal prior-turn stale-target path. Exceptions or unusual mid-turn state changes still need an in-game check.
- **Call-off:** It runs *before* the laser prefix, so it can clear the ordinary volley but cannot prevent the later laser additions. The postfix cannot undo the already prepared native input list, but it does incorrectly book laser selections into strategy history.
- **Frequency and ordering:** `AIWeaponTargeting.EndTurn` invokes goal targeting once when `AreWeaponsTargeted` is false; the subsequent per-frame work is `AITargetWeapons.UpdateEndTurn`, not repeated goal selection (`decompiled/Interplanetary.AI/AIWeaponTargeting.cs:159-185`). Harmony priorities are intended to order patches on the same method across owners; the installed HarmonyX runtime order is **unverified in game**.

## Remaining checks

- **No laser-specific null dereference found** in `IsSafeNearMiss`, `WithholdBlindPrecision`, `CandidatesFor`, or `LogFiring` on the normal initialized path. Laser trajectory results are null, and the relevant helpers generally handle that; quota accounting remains wrong as described above.
- **Targeting:** `AssignTargets` handles only gravity weapons (`AI/Patches.cs:173-183`), so lasers retain native random enemy assignments. The new prefix accepts only primary targets; a laser that found only a secondary target stays silent. This is especially material in multiplayer-against-multiple-AIs matches.
- **Other laser bounds:** `MaxWeapons` does not count lasers. Purchases are constrained by available slots, affordability and the weapon firing-upkeep cap, not that count cap. `PickWeapon` handles an empty option list and can rank laser-only options with positive scores. Generic upgrades can apply to lasers; the blind-artillery list is filtered by upgrade/building compatibility. AimWatch excludes lasers, so it does not extend or measure their search.
- **`d.Blind`:** The first assignment uses visible cities; under normal execution it is overwritten by committed-target candidate count before `WarBlind` is computed and before the director record. If candidate calculation throws, the city-based fallback remains.
- **Migration:** For recognized prior markers, sequential independent `if` statements advance `0.25 → 0.26 → 0.27` in one startup; these two steps change only the marker, so rerunning has no setting side effect. An unknown or manually edited marker is not advanced. New settings are bound independently of those marker steps.

Before the throwaway match, I would fix **1, 2, 3 and 6** at minimum; otherwise a result with few or no laser shots cannot distinguish aiming failure from budget and bookkeeping failures.
