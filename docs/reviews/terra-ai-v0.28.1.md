I’ll trace the revised hooks against the game’s actual call paths and list ownership, then separate static conclusions from what still needs a live match.
Two substantive issues remain: the default probe rate cannot accumulate enough recent evidence to override remembered shields, and failed laser placements leave a phantom cap slot. I’m checking the game’s laser-target list lifecycle now; it may introduce a separate interaction between multiple lasers.
verdict: ship with fixes — lasers off; do not ship — lasers on

The original cap-overrun and fallback fixes are substantially better, but two laser-on problems can still invalidate a match: probes cannot reliably clear the shield prior at the default settings, and fallback shots can exceed the energy reserved for them. A failed laser placement also leaves a phantom cap slot for the rest of the turn.

**Confidence:** high in the static control-flow findings; medium in their frequency and match impact. Harmony installation, firing, timing and list behaviour are **unverified in game**. This was a read-only review: I did not build, run tests or mutations, or play a match.

## Findings

### 1. Major — Probe results cannot reliably override remembered shields

`AI/Plugin.cs:873-878`, `AI/Brain/LaserTargeting.cs:21-31,94-100`, `AI/Brain/DefenseLedger.cs:99-117,134-150`, `AI/StrategyPatches.cs:359-375`

The default is two probes, but observed results must reach eight impacts within the ledger’s three-turn window before they override the remembered-shield prior. With at most two regular-laser probes per turn, that is at most six impacts in a three-turn window; for a lasers-only army probing every second turn, at most four.

For example, intact shields that are still visible but unpowered remain in the defense count. Even if every probe gets through, the observed sample remains below eight and the prior can continue suppressing the rest of the lasers. Memory of destroyed or hidden shields does decay, so suppression in that case is not necessarily permanent (`AI/EconomyPatches.cs:119-133`, `AI/Brain/DefensePlan.cs:182-197`).

**Fix:** Give probes their own accumulating or longer-lived evidence, or use a separate recovery threshold that the configured cadence can reach. Test the full transition: suppress → shields unpowered or removed → successful probes → normal fire resumes, for mixed and lasers-only armies.

### 2. Major — A probe can fall back and free its probe slot for another laser, exceeding the reservation

`AI/LaserPatches.cs:135-155,211-230,334-358`, `AI/StrategyPatches.cs:427-455`

Reservation is based on the assigned planet and reserves at most `probeBudget` costs for lasers assigned to a suppressed target. Selection is based on the planet actually found.

With a budget of one, laser A can be assigned as the explicit probe, fail to find a building on the shielded commitment, and find an unsuppressed fallback. Laser B, retained as a backup probe because it has no unsuppressed fallback in LOS, can find the commitment. A is selected as an unsuppressed fallback and B consumes the one probe slot: **two shots can be selected against one reserved cost**. The lasers can have different lines of sight to buildings even when both have planet-level LOS.

Construction can spend the released energy before these shots are paid. The game’s payment check can then refuse a shot; this establishes an under-reservation and unreliable firing, not a negative player balance.

**Fix:** Reserve for every probe candidate that can fall back *plus* the allowed suppressed shots, or lock probe slots to specific lasers and ensure that a probe falling back cannot transfer its reserved slot to another laser. Test mixed costs, backup probes and fallback in the same turn.

### 3. Minor — Abandoned laser placements leave phantom cap slots

`AI/DirectorPatches.cs:1463-1470,3400-3454`

A successfully queued laser increments `CappedLasers`, but `Abandon` only reverses `AimedWeapons`. If a laser placement fails near the cap, the reopened construction loop still sees its cap slot as occupied and may refuse an ordinary replacement for the remainder of that turn. The count is rebuilt next turn.

**Fix:** Decrement `CappedLasers`, clamped at zero, for an abandoned queued laser that `CountsInWeaponCap` counted. Exercise queue → abandon → replacement.

### 4. Minor — Laser INFO counters still overstate what their labels say

`AI/LaserPatches.cs:318-321,342-368`, `AI/tools/verify_gates.py:282-286`

The “lasers with a primary target held” figure now includes `suppressedIdle`, which can include lasers marked idle without a primary trajectory. “Probe shots” counts selections, not paid or impactful shots. The purchase counter is correctly relabelled as **options** refused.

**Fix:** Label these as idle/held laser selections and probe selections, or report paid probes separately. Keep `laser-paid` as the payment evidence.

## Disposition of the earlier review

| Earlier item | Status | What remains |
|---|---|---|
| **#1 cap updated during a turn** | **Partly resolved** | Queues increment `CappedLasers`, preventing the original overrun. Abandonment does not reverse it: finding 3. |
| **#2 probes reach suppressed commitment** | **Partly resolved** | Explicit slots and lasers-only cadence address assignment, but the default evidence window cannot reliably clear the prior: finding 1. A configured probe count of zero intentionally disables probing. |
| **#3 visible-building fallback** | **Partly resolved** | The ordered search and secondary selection address the original no-building case. The new fallback/backup interaction can under-reserve energy: finding 2. |
| **#4 failed urgent preemption** | **Resolved for the reported retry loop** | Three failures refuse that target; `WarBlindLastTurn` requires exactly the previous turn. The failure policy also changes existing counter/off-plan failure behaviour with lasers off. |
| **#5 lasers-off cap and strategy** | **Resolved for the reported issue** | `CappedLasers` and strategy participation are gated on `LasersActive`; Solar Laser is excluded from the combined cap. |
| **#6 native accuracy and selection isolation** | **Resolved statically** | The begin-turn prefix supplies non-lasers to native accuracy when override is off; every hooked `DetermineShootingWeapons` call filters lasers. Installation and interaction with other Harmony patches need live verification. |
| **#7 stale mutant** | **Resolved statically** | The mutant matches the new source expression. I did not independently run the reported 71-mutant suite or the 806 checks. Adapter transitions remain the important coverage gap. |
| **#8 I8 and INFO labels** | **Partly resolved** | I8 retains its predeclared ordinary-weapon measure and laser selections are separate. First laser selection now searches all turns, and refused **options** are labelled correctly. Finding 4 remains. |
| **Readiness note** | **Resolved statically, with qualification** | Finished or deliberately idle lasers no longer need to hold readiness until timeout. A laser marked idle because its candidate list was incomplete would also be treated as done; see list lifecycle below. |

## Harmony and game-path checks

- **Targets and signatures:** The decompiled game declares one `AIWeaponTargetingGoal.BeginTurn(List<AITargetableWeapon> weapons)`, one `DetermineShootingWeapons()`, and the private `AIWeaponTargeting.areAllWeaponsTargeted` property getter (`decompiled/Interplanetary.AI/AIWeaponTargetingGoal.cs:37-61,106-108`; `decompiled/Interplanetary.AI/AIWeaponTargeting.cs:26-42`). The prefix’s `weapons` name matches. Both finalizers accept `Exception __exception`, return `Exception`, and return the original exception (`AI/LaserPatches.cs:556-575,622-645`). Their signatures are consistent with the existing Harmony finalizer pattern; installation is still unverified.
- **Restoration:** On the inspected native paths, `DetermineShootingWeapons` does not recursively call itself, and the finalizer restores the saved list on normal completion or an exception. A nested call sees the already-filtered list and normally leaves restoration to the outer invocation. I found no ordinary native path that removes lasers and bypasses the finalizer. Other mods that skip the original, re-enter while changing the list, or replace the field could interact badly: the begin-turn finalizer can append lasers and reset flags even if another prefix skipped the original, and the determine finalizer restores its snapshot over intervening list changes. Treat those as compatibility risks, not demonstrated failures in this checkout.
- **Readiness:** For a non-null powered ordinary weapon, the postfix still requires a primary trajectory; `IsTurnOver` only exempts lasers. A normally searching laser remains unfinished until it finds a primary or the patched search exhausts its candidates. Null checks in the postfix do not repair an exception thrown by the original getter before the postfix runs.
- **New list ownership:** The replacement avoids mutating the game-owned `LaserTargetingData.ValidTargets` list. The decompiled readers of the trajectory’s private field are its own search methods; I found no other reader relying on list identity. Native `GetValidTargets` finishes the requested list before returning it (`decompiled/Interplanetary.PlayerDataManagement/PlayerValidLaserTargeting.cs:26-43`). There is a conditional integration risk if that targeting manager has already been initialized: a later `GetValidTargets` call resets all its lists, so an earlier laser’s reference could become incomplete before assignment copies it. The normal AI handler does not call that manager’s per-frame update (`decompiled/Interplanetary.PlayerDataManagement/PlayerWeaponHandler.cs:145-153`), so I have **not** established this as a normal-match failure. Verify with several lasers and, if other code can initialize the manager, snapshot each completed list immediately or reacquire completed data before assignment.

## Lasers-off and match recommendation

**Lasers off:** The new laser hooks are installed only when `EnableLasers` is true **and** `SmartLevels` covers all four levels (`AI/Plugin.cs:928-939`). The specific saved-game cap and strategy regressions are fixed. Behaviour is not strictly identical to v0.27.2 apart from sight: the bounded preemption-failure policy also applies to existing counter and off-plan research failures. The diff also changes logging and moves target assignment before energy release. I found no further established ordinary-combat change on the normal lasers-off path.

**Mixed match:** `SmartLevels = 0,1,2,3` satisfies the install guard, but it makes **all four levels Smarter AI**; it is not a native-versus-modded comparison. I would fix findings 1 and 2 before using a laser-on match to judge balance. A throwaway integration match after those fixes is appropriate.

First inspect:

1. **`BepInEx/LogOutput.log`:** `lasers 10 of 10 patches`, construction checks `3 of 3`, targeting check `1 of 1`, and any `Lasers:`, hook, or turn-start errors. Patch count proves installation, not correct execution.
2. **Decision JSONL:** compare `laser-fire` `assignedByTarget`, `selectedByTarget`, `suppressed`, `probed`, and `releasedLaserEnergy` with `laser-paid` `paid` and `energyPaid`. Selections are not payments; also check shields going unpowered and fallback with multiple lasers.
3. **Research:** inspect `research-failed` target, failure count and `refused`, then the following research records.
4. **Timing:** inspect `aim-search` `stop`, `seconds`, `humanDoneAt`, and `aimWaitAfterHuman`; `-1` means the human completion time was unavailable. Confirm visually that turns advance and ordinary weapons still aim.

The remaining uncertainty I care most about is the combined fallback/reservation path: the pure-rule checks do not exercise that in-game sequence.
