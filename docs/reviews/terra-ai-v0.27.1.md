I’ll trace the fixes against the game’s decompiled targeting and resource paths, then assess lasers-off and lasers-on separately. I’ll keep this read-only and won’t run a build.
The main targeting fix is in the right place for the ordinary call-off, but the postfix still feeds laser search results into reachability and low-yield history. I’m checking whether the energy reservation matches the game’s actual accounting; that determines whether the match is meaningful.
verdict: ship with fixes — lasers off; do not ship — lasers on

The laser fixes make the proposed match **more informative than v0.27.0**, but they do not yet isolate lasers from ordinary targeting, and the research and intel bookkeeping can still obscure the result. I would fix findings 1–3 before treating a lasers-only match as a meaningful test. I found **no demonstrated crash or destructive-game-state defect** that makes an isolated throwaway match inherently unsafe; the concern is misleading results.

**Confidence: high** in the cited code paths; **medium** in their frequency and runtime impact. This was a static review: no build, tests, or game run. Harmony installation and in-game behavior remain unverified.

## Findings

### 1. Major — Intel refunds can remove a different purchase from the bid

`AI/DirectorPatches.cs:818-845`, `AI/DirectorPatches.cs:3440-3445`, `AI/Brain/Tempo.cs:263-269`

A native-minimum intel purchase is charged with `RecordSpend`, without joining the bid batch. If such an array is abandoned on a turn that also has an open bid batch, `Refund` nevertheless decrements `BatchBought`. It can erase a successful Lidar or array purchase from the batch and suppress or distort its verdict. The refund has no purchase identity or record of whether the abandoned array joined the batch.

Pending searches are also still counted before terminal placement; a later-turn refund reduces spend but deliberately leaves the earlier batch count.

**Fix:** Associate each queued array with its charged amount, purchase turn and bid membership. Refund exactly that purchase, and distinguish queued, placed, abandoned and pending outcomes in the gate and bid evaluation.

This affects **lasers off too**.

### 2. Major — Lasers still influence ordinary reachability and low-yield history

`AI/Patches.cs:769-806`, `AI/StrategyPatches.cs:123-135`

`CountNonLasers` fixes the pulse’s fired count, but the postfix still includes lasers in `assignedById`, `primaryById`, and the reachability inputs. For example, several lasers assigned to the committed enemy can bring the assigned count above `MinWeapons`, then their search results can reset or increment the ordinary volley’s low-yield history. They also enter reachability reporting even though ordinary target assignment only consumes gravity weapons.

**Fix:** Exclude lasers from the ordinary reachability and `ReportFired` assignment dictionaries; report laser searches separately.

There is a second, narrower selection issue: native `DetermineShootingWeapons` can select a laser before it is stripped (`decompiled/Interplanetary.AI/AIWeaponTargetingGoal.cs:125-169`). With accuracy override disabled, there is no class-quota refill, so a laser can consume an ordinary hit slot before removal. **Fix:** exclude lasers during native ordinary selection, or rebuild the ordinary hit and miss lists after stripping for both quota-enabled and quota-disabled configurations.

### 3. Major — A failed laser-research preemption is consumed before it succeeds

`AI/EconomyPatches.cs:505-514`, `AI/EconomyPatches.cs:521-529`, `AI/EconomyPatches.cs:557-589`

When no counter is urgent, laser technology is `urgent[0]` and can preempt at the configured turn, including an owned queue. But `s_preempted.Add` happens **before** queuing succeeds. If the new target or its head is refused, the old queue is restored and that laser preemption is already spent. An owned head can then remain until its queue drains.

Counters now correctly precede lasers, including at queue depth one. That also means the laser may have to wait for a higher-priority counter; depth greater than one can queue both targets, subject to prerequisites and availability.

**Fix:** Record a preemption only after its intended urgent target is successfully queued. Log a distinct laser-research reason and failed preemption, rather than classifying every urgent target as `counter`.

### 4. Major — I12 still accepts some incomplete logs as complete

`AI/tools/verify_gates.py:228-258`

The gate now reports UNTESTED when there are no identified blind-war turns or when an *identified* one lacks budget/queue fields. But the completeness check runs **after** `war_blind` filters records. A director record missing `warBlind` and one of the legacy classification fields can be silently excluded. If another valid blind-war record exists, I12 can still PASS despite an unclassifiable turn.

It reads the non-default config keys correctly (`AI/Plugin.cs:394-419`), but malformed or missing config is treated as defaults rather than explicitly incomplete.

**Fix:** Validate classification fields on all relevant director records before filtering, using either `warBlind` or a complete legacy tuple. Validate the configuration snapshot and numeric values; report UNTESTED when classification or effective settings cannot be established.

### 5. Major — The laser funnel does not expose every refusal or prove impact

`AI/LaserPatches.cs:88-118`, `AI/LaserPatches.cs:139-155`, `AI/tools/verify_gates.py:259-269`, `decompiled/Interplanetary.AI/AIActions.cs:145-169`

The new hook correctly records the result of **executed first-phase targeting**. But an affordability refusal in `AIActions.FirstPhaseTargetLaserWeapon` happens before the hooked method, so it produces no `laser-paid` record. Consequently, the gate’s `refused` count means *hook calls returning unpaid*, not all selected shots that failed to pay.

A paid first phase also does not prove completed second-phase targeting or an impact. A zero-energy-cost shot can legitimately have `paid=true` and `energyPaid=0`.

**Fix:** Log the pre-queue attempt and its refusal reason, first-phase payment, and second-phase completion separately. Rename the gate’s current refusal count to reflect its narrower meaning.

### 6. Minor — Laser reserve is usually equivalent to the game’s cost, but it is not the exact snapshot

`AI/LaserPatches.cs:66-85`, `AI/StrategyPatches.cs:342-355`, `decompiled/Interplanetary.AI/AIResources.cs:38-62`, `decompiled/Interplanetary.PlayerDataManagement/PlayerWeaponHandler.cs:265-292`

The units and normal calculation are right: `BuildingWeaponStats.EnergyFiringCost` applies the global modifier, and the game copies that value into `ShootingModule.EnergyFiringCost`, which both native upkeep and laser payment use (`decompiled/Interplanetary.Prefabs/BuildingWeaponStats.cs:12-18`, `decompiled/Interplanetary.Weapons/WeaponShootingModule.cs:23-27`). Weapon creation, upgrades and global-stat changes refresh the shooting module.

However, native upkeep snapshots **all normal weapon buildings**, including unpowered ones; `FiringReserve` later sums only powered lasers from the weapon registry. Under a stable, consistent snapshot it is a subset, so it cannot exceed native total upkeep. A change in state or cost between snapshots, inconsistent registration, or a caught exception returning a partial sum breaks that guarantee. A partial sum can release too much.

`Release` still returns all material upkeep. The checked-in Enhanced ruleset gives these lasers no material firing cost (`docs/ruleset/embedded/enhanced/WeaponsData.csv:7-8`), but a ruleset or mod that adds one would reopen the same spending conflict for material.

**Fix:** Snapshot the laser subset from the same `ShootingModule` values and eligibility set as native upkeep, at the same point in the turn; handle both resources and fail conservatively if the snapshot fails.

`LateFreeFire` arithmetic itself is consistent with the new energy split: it reclaims exactly `state.ReleasedEnergy`, while the laser portion remains reserved. Its material calculation inherits the material caveat above.

### 7. Minor — “Blind” and “laser can aim” are different predicates

`AI/DirectorPatches.cs:415-421`, `AI/DirectorPatches.cs:596-607`, `AI/DirectorPatches.cs:1100-1113`, `AI/DirectorPatches.cs:1394-1405`, `AI/LaserPatches.cs:276-291`

The ordering is correct: candidates and `Blind` are calculated before `WarBlind` and purchases. But candidates are visible cities, weapons and optionally power plants on the committed target—or the best enemy with no commitment. A laser searches visible intact buildings on valid target planets and is selected only for its independently assigned primary enemy.

Thus the director can refuse a laser when another visible building is a valid laser target, or buy one because the committed target has a candidate while the laser’s randomly assigned enemy is not aimable. `d.Lasers` includes under-construction and unpowered buildings, not just operational ones, and is a start-of-turn count.

**Fix:** Either document this as a conservative proxy or use a laser-specific visible/valid-target measure; log operational, queued and powered counts separately. Align laser assignments with the chosen target if that is the intended strategy.

## Status of the original findings

| Original finding | Status | What remains |
|---|---|---|
| **#1 Energy released for laser fire** | **Partly resolved** | Normal Enhanced energy reservation is substantially corrected; snapshot/failure and material cases remain, as in finding 6. |
| **#2 Lasers corrupt ordinary volley** | **Partly resolved** | Normal-path quota, call-off and pulse count improved. Reachability/low-yield inputs and quota-disabled selection remain, finding 2. |
| **#3 Blind laser-only AI** | **Partly resolved** | Lasers and the test-mode sentinel trigger `WarBlind`; blind purchases are blocked. The visibility/assignment mismatch remains, finding 7. |
| **#4 Weaponless match is hard to diagnose** | **Partly resolved** | The gate can now show laser-only activity and UNTESTED. It still lacks explicit unlock/buildability/refusal and placed/powered progression. |
| **#5 Laser research priority/preemption** | **Partly resolved** | Counter priority is corrected; eligible laser research can preempt an owned queue. Failed preemption and depth/priority delays remain, finding 3. |
| **#6 Selected reported as fired** | **Partly resolved** | `selected` is correctly named and first-phase payment is instrumented. Pre-queue refusals and subsequent completion/impact are not covered, finding 5. |
| **#7 I12 false PASS** | **Partly resolved** | No-opportunity and missing fields on identified opportunities now yield UNTESTED; unclassifiable records can still disappear, finding 4. |
| **#8 Refunded/unfinished intel purchases** | **Partly resolved** | Same-turn bid-array refunds adjust spend and count in the straightforward case. Purchase attribution, pending placement and later outcomes remain, finding 1. |

## In-game hook and ordering checks

- **Harmony signature:** The decompiled game has one `CompleteLaserFirstPhaseTargeting(WeaponGameplayData weapon)` method, returning `PlayerWeaponTargetingResult`; `m_playerData` is the handler field. The postfix’s `weapon` and `__result` match. The hook is installed on the shared handler, so it can be invoked for humans, but `Plugin.IsSmart` requires `AIPlayer` and an enabled smart level (`AI/Plugin.cs:1021-1024`). Actual HarmonyX patching remains **unverified in game**.
- **Hold ordering:** The normal prefix checks the hold **before** fetching the normal `hitList`; a hold clears both lists and returns from that prefix. On a non-hold, stripping happens after refresh and before quota, `fire-plan`, and call-off. The `Priority.Last` laser prefix then adds aimed lasers. The postfix sees those final lists, but counts only non-lasers for pulse history; its other dictionaries still include lasers, as noted above.
- **Reserve and late fire:** I found no extra global firing-cost multiplier omitted by `BuildingWeaponStats`; it is already applied there. The concern is snapshot consistency and failure behavior, not a demonstrated missing multiplier.

## Lasers off versus v0.25.0

**Yes, behavior can change.** The v0.26 intel policy changes evaluation, stop-loss, war-blind bid cadence and the building cap even with lasers disabled. The refund issue in finding 1 is also active. An existing laser building can additionally affect the new `d.Lasers`/`WarBlind` count even when laser patches are off.

For an ordinary fresh lasers-off game, the unconditional `StripLasers` and `CountNonLasers` have no effect if the native targeting lists contain no lasers. `ReleasedEnergy(upkeep, 0, false)` is equivalent to the previous `Math.Max(0, upkeep)`. Those observations do **not** make the overall build equivalent to v0.25.0.

## If you run the throwaway match

Check `BepInEx/LogOutput.log` first for **7 of 7 laser patches**, no laser-hook errors, and the `LASERS ONLY` startup indication. In the decision log, compare records **per AI and turn**, rather than relying only on totals:

1. **Never built:** `director.lasers` stays zero. Check `research` target/head and `director.queued` for laser construction, plus `place-search` outcomes. The count is start-of-turn and includes under-construction buildings, so a same-turn queue is not yet proof of placement.
2. **Built but never aimed:** `director.lasers > 0`; then look for `laser-fire.lasers > 0` and `aimed=0`. Check power, `blind`, `targetCandidates`, and `mayFire`. No `laser-fire` record at all can also mean the laser never entered the targeting goal or the hook failed.
3. **Aimed but never paid:** `laser-fire.aimed > 0`; check `selected`, `mayFire`, `reserve`, then matching `laser-paid.paid` and `energyPaid`. `selected > 0` with **no** `laser-paid` can mean an earlier queue refusal or a missing hook, not necessarily a successful payment. `paid=false` is an executed first-phase refusal.
4. **Paid:** `paid=true` proves first-phase targeting passed the resource checks; it does **not** by itself prove the laser completed targeting or hit.

`INFO lasers: UNTESTED` is the correct summary when no paid shot is observed. The logs still need the additional stages above to make a failed match conclusive.
