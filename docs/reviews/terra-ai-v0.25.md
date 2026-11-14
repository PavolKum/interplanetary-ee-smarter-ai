I’m tracing the game-facing purchase and turn-state paths first. The key distinction is whether the new policy merely scores a plant or can actually queue one under the game’s resource and placement rules.
The main concern so far is a feedback loop: the change intentionally stops counting priority-plant spending as unused energy, while the default saturation guard is disabled. I’m checking the actual ruleset costs and refund bookkeeping before judging how serious that is.
verdict: ship with fixes

The priority step should address the match-33 starvation pattern, but I would fix its feedback and refund accounting before the next playtest. I also found a concrete case where the Rare Material guard can admit the second copy it is meant to reject.

## Findings

1. **Major — Power-first spending can hide another plant glut.**  
   **`AI/DirectorPatches.cs:368, 1486–1488`; `AI/Brain/Director.cs:183–187, 213–216`; `AI/Plugin.cs:542–550`**

   `LastEnergyLeft` adds ordinary energy-only spending back to actual leftover energy, but deliberately excludes power-first spending. Consequently, a turn that spends 40% on priority plants and nearly all the rest on other purchases can again look energy-bound on the next turn. If material remains in glut, the same pattern can continue even as plant income rises.

   The existing energy-glut detector cannot see the priority investment, and **the default `EnergySaturation` is zero: that filter is off**. The 15,000-material reserve eventually limits economy purchases near depletion, but it is a floor, not a test of whether more energy is useful; on an unlimited or still-wet planet it does not apply. Alternation is also possible if actual leftover or ordinary power spending crosses the glut threshold on another turn.

   **Suggested fix:** Retain the priority investment in a separate *economic surplus / reinvestment* signal and add a stopping rule based on usable energy versus material throughput and firing needs. Exercise multiple consecutive turns, including a near-dry planet and a material bank above the reserve. Avoid simply restoring the old glut signal without checking that it still permits recovery from match 33.

2. **Major — A failed priority plant consumes its allowance and can corrupt ordinary-power accounting.**  
   **`AI/DirectorPatches.cs:1486–1495, 3328–3359`**

   `Abandon` refunds the building’s resources, but does not decrement `PowerFirstEnergy` or `PowerFirstBought`, or clear `"power-first"`. For example, if 750 of an 852-energy allowance was committed to three plants and all fail placement, the refunded 750 is available to other steps, but priority power still has only 102 room. Another plant type cannot use the restored allowance. The INFO totals also report attempted purchases as bought.

   More subtly, every abandoned plant subtracts from `PowerEnergySpent`, even if that particular plant was a priority purchase that never incremented it. If ordinary power purchases are also present, the failure can erase their accounting and make the next turn look more energy-bound than it was.

   **Suggested fix:** Track the origin and charged cost of each queued placement, reverse the matching counter on its failure, and reopen the priority step while keeping the failed type blocked. A per-type count alone needs care when ordinary and priority placements of the same type can resolve in a different order.

3. **Major — The Rare Material projection can undercount the first copy and allow the second.**  
   **`AI/DirectorPatches.cs:1418, 1478–1484, 1716–1721, 1930–1933`; `AI/Brain/Director.cs:591–596`**

   Same-turn purchases do update `d.EnergyIncome` and `d.MaterialIncome`, but the first project’s material gain is multiplied by `planetFactor` before it is added to `d.MaterialIncome`. The game applies the project’s full global multiplier to production, subject to the actual remaining planet material, rather than this ten-turn valuation discount (`decompiled/Interplanetary.Prefabs/BuildingProjectStats.cs:63–80`; `decompiled/Interplanetary.PlayerDataManagement/PlayerResourceHandler.cs:152–183`).

   Example: at 4,050 energy and 4,014 material income with `planetFactor = 0.5`, the first copy leaves the director projecting about 3,848 energy and **4,616** material. The second guard passes: 3,655 ≥ 0.6 × 1.3 × 4,616 ≈ 3,601. Without the valuation discount, the first copy projects about **5,218** material, and the second should fail: 3,655 < 4,070. This is reachable with the drain guard disabled and can also arise late enough that its horizon permits the project.

   **Suggested fix:** Separate scoring utility, which may be discounted for depletion, from the projected next-turn production used by balance guards. Check the actual remaining-pool cap separately, and test two same-turn copies with a factor below one.

4. **Major — I11 can report PASS without enough evidence, and measures a different budget from the policy.**  
   **`AI/tools/verify_gates.py:205–212`; `AI/EconomyPatches.cs:159–171, 229`; `AI/DirectorPatches.cs:717–747`**

   A v0.25 init plus an AI record beyond T2 is enough for I11 to PASS with **zero economy records**, missing `material` fields, or an incomplete early segment. Missing material silently defaults to zero. A missing energy field instead defaults to zero and may create a false positive. There is no coverage or T26-completion check, although I8 explicitly checks the latter.

   The field names and numeric build parser are correct. But economy `energy` is the AI resource snapshot after the strategy decision and **before** the defense reserve and repairs; `energyStart` is after them. Material likewise precedes savings and repairs. Thus I11 can miss the exact construction-budget glut that triggers power first—for example, 10,000 material and 6,000 logged energy fails I11’s 2× test, even if the director subsequently has only 2,000 energy to spend.

   **Suggested fix:** Require valid, uniquely keyed economy records and adequate coverage through T26 before PASS; otherwise return UNTESTED or FAIL as appropriate. Report the pre-reserve metric explicitly, and add a separate director-start-budget diagnostic rather than silently changing the predeclared baseline.

5. **Minor — An unfinished prior turn can be mistaken for a spent-down turn.**  
   **`AI/DirectorPatches.cs:365–371, 740–748, 3397–3411`**

   Energy carry-over checks only whether the turn number is consecutive. If the previous turn started but never reached `EndTurn`, `EndEnergyLeft` can still be its default zero while `TurnStartEnergy` is positive. A material-glut turn can therefore enter power-first on an unobserved prior outcome. The analogous material-bound snapshot already requires both `Started` and `Ended`.

   **Suggested fix:** Require a consecutive, started **and ended** previous turn before using the energy snapshot; otherwise set the previous budget to zero.

6. **Minor — A free energy-producing building can repeat until the safety valve.**  
   **`AI/DirectorPatches.cs:673–679, 883–887, 1486–1488, 2059–2077`; `AI/Brain/Director.cs:219–224`**

   The bundled Enhanced ruleset charges 250 energy for each plant and 50 for yield upgrades, so this is **not a demonstrated default-ruleset loop** (`docs/ruleset/embedded/enhanced/BuildingsData.csv:13`; `UpgradesData.csv:76`). With a custom ruleset containing an available, unlimited, zero-energy and zero-material energy-only plant, however, queueing returns true, neither budget nor `PowerFirstEnergy` falls, and repeated calls can queue it until the 2,000-step safety valve.

   **Suggested fix:** Reject non-positive-cost repeatable building options or impose an explicit per-turn count/progress limit. Separately validate or clamp configured shares if values above one are unsupported.

## Match-33 turn walkthrough

At Core T17, assuming the stated **2,130 energy is `TurnStartEnergy` after reserve and repairs**, 20,322 material, and the previous snapshot really was 25/2,175:

- Material glut is true: 20,322 ≥ 5,000 and ≥ 1.5 × 2,130. The previous remainder is below 10%, so `EnergyBound` is true.
- Priority room starts at **852 energy**. Earlier steps—including intel, anti-nuke and counter-defense—run first and may already have spent some of the 2,130; the actual option budget is `min(current energy, 852)`.
- `IsEnergyOnly` retains qualifying plant and yield-upgrade options, including Nuclear Plants despite their negative material yield. It excludes projects, including SSTAR. The option builders do **not** independently suppress these options on `d.EnergyGlut`; the new balance disables glut weights for this step.
- With material glut and no glut weights, energy weight is **1**, material weight **0.25**, and the energy cost factor is **1** for the stated budgets. Let `g` be the live global energy multiplier. If available and otherwise eligible, Floating Plant scores `100g / (250 + 0.25×300)`; Nuclear scores `(200g − 0.25×50) / (250 + 0.25×450)`. Eligible upgrades can score higher. `Best` selects the highest positive affordable score, so **a plant or upgrade is selected under those conditions**, not necessarily a Floating Plant.
- `planetFactor` does not reduce plant energy gain. With 65 free slots, slot shortage is irrelevant; `SlotStarved` applies only in the opening. Plants need no existing power slot.

The step can still buy nothing if higher-priority purchases leave insufficient current energy; no eligible energy upgrade or plant is available; relevant types are blocked, in water cooldown, or throttled after enough queued attempts; the room is below the cheapest option; the material reserve leaves insufficient spendable material; an enabled saturation filter rejects energy-only options; or execution fails for the candidates. Placement can fail **after** a successful queue. The supplied snapshot does not establish technology availability, upgrade state, placement backoff, planet reserve, or the exact earlier-step spend, so it does not prove which purchase Core would actually make.

## Remaining checks

- **Game-facing safety:** I found no concrete new null dereference in the surviving options: builders create non-null `EconOption`s with the matching payloads, and upgrade targets come from existing buildings. `RemoveAll` is safe for those constructed lists. The game initializes building `Power` and `Upgrades` (`decompiled/Interplanetary.Prefabs/BaseBuilding.cs:720–727`). Exceptions in the adapter end construction for that turn (`AI/DirectorPatches.cs:689–695`), so this remains **unverified in game**.
- **Zero or negative start energy:** `PowerFirstRoom` returns zero, so step 3e does not call `TryEconomy` for that budget. A positive standard-ruleset purchase cannot exceed the remaining priority room or current resources. Priority purchases occur after anti-nuke and counter-defense, but can consume the energy needed for ordinary defense construction; the separately deducted defense-roll reserve is not available to them.
- **Project fields:** The embedded Enhanced data identifies Rare Material as `pro_MaterialYieldLongGlobal1` and supplies **0.95 energy / 1.3 material** in the two global fields (`docs/ruleset/embedded/enhanced/ProjectsData.csv:1–2, 190, 193`). `FloatValue` returns the supplied **1.0** fallback for null or unset values (`AI/DirectorPatches.cs:3497–3499`), consistent with the game’s project handling.
- **Rare Material edge cases:** The guard is unconditional even when `MaterialBound` permits a wartime project. It can block every copy after energy-production damage despite material scarcity; that is a genuine policy tradeoff to playtest. With positive energy and zero material income it passes; with negative energy and zero material income it fails; zero/zero passes. The projected-income defect in finding 3 is separate.
- **First turn and load:** A fresh/reset state has no previous budget, so energy-bound is false. A non-consecutive turn also gets a zero prior budget. Loading resets match memory (`AI/Patches.cs:33–40`), so the first post-load turn has no prior-turn signal. The unfinished-consecutive-turn exception is finding 5.
- **Migration:** The normal explicit chain reaches `0.24 → 0.25` once in the same startup; subsequent startups do not repeat it. An unrecognized or manually altered migration marker skips the chain, but these three new settings bind independently before that step. No default is moved by the new migration.

**Confidence: high** in the code-path and arithmetic findings; **medium** in their match impact. This was a read-only review: no build, test, or live-game verification was performed.
