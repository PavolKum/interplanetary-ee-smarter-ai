verdict: ship with fixes

### Findings

#### 1. Major: Unhandled NullReferenceException in `StrikeCandidateCount` when evaluating `YieldEnergy` buildings
* **File & Line:** [AI/Patches.cs:403](../../AI/Patches.cs#L403)
* **Failure Scenario:** In `StrikeCandidateCount`, line 403 checks:
  ```csharp
  foreach (BaseBuilding b in enemy.BuildingHandler.GetBuildingsByType(BaseBuilding.BuildingFunctionalityType.YieldEnergy)) if (!b.IsCity && IsVisibleIntact(me, b)) n++;
  ```
  `enemy.BuildingHandler.GetBuildingsByType(...)` returns the underlying list from the game's building handler. If any building reference in that collection has been destroyed (or is null), `!b.IsCity` evaluates *before* `IsVisibleIntact(me, b)`. `b.IsCity` is a property getter on `BaseBuilding` that invokes `HasFunctionality(BuildingFunctionalityType.City)`, dereferencing `b` without a null check and throwing a `NullReferenceException`. Because `StrikeCandidateCount` has no `try-catch` handler, this exception bubbles up to `CandidatesFor` and `CompleteFirstPhasePrefix`, crashing the trajectory-evaluation / targeting pass.
* **Suggested Fix:** Invert the evaluation order or add an explicit null check so `b` is validated before checking `IsCity`:
  ```csharp
  foreach (BaseBuilding b in enemy.BuildingHandler.GetBuildingsByType(BaseBuilding.BuildingFunctionalityType.YieldEnergy)) if (IsVisibleIntact(me, b) && !b.IsCity) n++;
  ```
  (`IsVisibleIntact(me, b)` immediately returns `false` if `b == null`).

---

#### 2. Major: Gate I10 in `verify_gates.py` uses `energyLeft` instead of `idleEnergy`, causing false PASSes
* **File & Line:** [AI/tools/verify_gates.py:192-194](../../AI/tools/verify_gates.py#L192-L194)
* **Failure Scenario:** Gate I10 filters idle turns using:
  ```python
  idle = [r for r in rows if r.get("e") == "director" and r.get("ai") in ais and r.get("materialBound")
          and r.get("energyLeft", 0) >= IDLE_BOUND_ENERGY]
  ```
  In [AI/DirectorPatches.cs:3408](../../AI/DirectorPatches.cs#L3408), `energyLeft` records `core.Resources.Energy`, which is only the construction budget remaining after subtracting `d.DefenseReserve`. In [AI/DirectorPatches.cs:3441](../../AI/DirectorPatches.cs#L3441), `idleEnergy` records `core.Resources.Energy + d.DefenseReserve`, capturing the true total energy sitting idle at turn end. If an AI is material-bound and ends the turn with 13,000 unspent energy (e.g. 8,000 left from construction and 5,000 reserved for defense rolls that never occurred), `energyLeft` is 8,000 (< 10,000). Gate I10 ignores this turn, allowing the match to PASS even if the AI idles >= 10,000 energy across 5+ turns.
* **Suggested Fix:** Check `max(r.get("idleEnergy", 0), r.get("energyLeft", 0)) >= IDLE_BOUND_ENERGY`.

---

#### 3. Minor: `fa4()` diagnostic helper in `verify_gates.py` hardcodes the legacy 30-weapon cap
* **File & Line:** [AI/tools/verify_gates.py:359](../../AI/tools/verify_gates.py#L359)
* **Failure Scenario:** The diagnostic cross-tab helper `fa4(rows)` classifies records using:
  ```python
  at_cap, short = r["aimedWeapons"] >= 30, r["materialLeft"] < 2000
  ```
  With `MaxWeapons` raised to 45 in v0.24, running `python AI/tools/verify_gates.py --baseline-fa4` on v0.24 logs will report AIs with 30-44 weapons as "at cap", distorting cross-tab statistics.
* **Suggested Fix:** Make `at_cap` version-aware or check `r["aimedWeapons"] >= (45 if v24 else 30)`.

---

#### 4. Minor: Config migration unconditionally overwrites intentional user configuration of `MaxWeapons = 30`
* **File & Line:** [AI/Plugin.cs:826](../../AI/Plugin.cs#L826)
* **Failure Scenario:** The migration block checks:
  ```csharp
  if (migrated.Value == "0.23")
  {
      if (MaxWeapons.Value == 30) { MaxWeapons.Value = 45; Log.LogInfo("MaxWeapons: 30 -> 45 (once)."); }
      migrated.Value = "0.24";
  }
  ```
  If a user explicitly set `[Director] MaxWeapons = 30` in their configuration file during v0.23 (e.g. to avoid trajectory-search CPU spikes), the migration cannot distinguish explicit user configuration from the legacy default and overwrites it to 45.
* **Suggested Fix:** Document in the release notes that users wishing to retain a 30-weapon limit must re-apply the setting after upgrading to v0.24.

---

### Analysis of Questions

#### A. In-Game-Only Paths (Changes 1, 3, 4)

* **Change 1 (`AddStrikeCandidates` and `StrikeCandidateCount`):**
  * *Stat reads:* In [AI/Patches.cs:928-929](../../AI/Patches.cs#L928-L929), `building.Stats == null` is checked. For cities (`isCity == true`), it reads `Stats.CurrentPopulation`. For non-cities (`isCity == false`), cities are excluded by `building.IsCity != isCity`, so only weapons and power plants reach `Stats.CurrentHP`. In Interplanetary's decompiled code (`BuildingStatHolder.cs`), non-city buildings have `BuildingStatID.hp_current`, whereas cities only register population stats.
  * *Reference equality & Unity destroyed object checks:* `BaseBuilding` inherits from `PrefabObjectBase`, which inherits from `UnityEngine.MonoBehaviour`. `buildings` is a `List<BaseBuilding>`, so `buildings.Contains(building)` invokes `EqualityComparer<BaseBuilding>.Default`, which uses `UnityEngine.Object.Equals`. For active, live building instances, managed reference equality holds. When an object is destroyed in Unity, `building == null` evaluates to `true` via Unity's overloaded `==` operator; line 919 (`if (building == null) continue;`) skips destroyed objects before `buildings.Contains(building)` is called. Because `buildings` is instantiated locally inside `SecondPhasePrefix` and discarded at the end of the method, no elements in `buildings` can be destroyed mid-execution.
  * *Unexpected collections / null items:* In `StrikeCandidateCount` line 403, `!b.IsCity` dereferences `b` before `IsVisibleIntact(me, b)` validates null, which can throw `NullReferenceException` if `GetBuildingsByType` contains a null entry (Finding 1).
* **Change 3 (`SlotPolicy.SstarAllowed`):**
  * *ProjectData fields:* In decompiled `ProjectData.cs`, lines 75 and 90 define `turn_yield_energy_multiplier_global` and `turn_yield_material_multiplier_global`. In `BuildingProjectStats.applyResourceStats`, these exact fields are registered with `GlobalStatModifierID.TurnYieldEnergy` and `GlobalStatModifierID.TurnYieldMaterial`. For SSTAR (`pro_EnergyYieldLongGlobal1`), these fields hold `1.3f` and `0.9f`.
  * *Unset handling:* `FloatValue(p.turn_yield_energy_multiplier_global, 1f)` checks `value != null && value.IsValueSet ? value.Value : fallback`, safely defaulting to `1f` if unset.
  * *State initialization across call paths:* `ProjectAllowed` is only invoked from `CityForProject`. `CityForProject` is called by `HasCityForProject` (in `AddProjectOptions` and `TryCityProject`) and `QueueProject` (in `Execute` and `TryCityProject`). All of these execute inside `Step(construction, core, economy, d)`, which is invoked by `TryConstruct`. `TryConstruct` guarantees that `StartConstruction` runs first (`if (!d.Started) StartConstruction(core, d, economy)`). In `StartConstruction`, `d.EnergyIncome` and `d.MaterialIncome` are always populated from `core.PlayerData.ResourceHandler`. Because `DirectorState` is indexed by player ID (`s_states[ai.PlayerID]`), incomes are never stale from another AI, never uninitialized, and non-negative.
* **Change 4 (`SlotPolicy.RareMaterialTakesSlot`):**
  * Safe against nulls: `p.duration != null && p.duration.IsValueSet ? p.duration.Value : 6` protects against missing duration. Both `RareMaterialAllowed` and `RareMaterialTakesSlot` are pure methods.

---

#### B. SSTAR Guard Behaviour

* **Planet dry & material income 0:** When `PlanetMaterial <= 0`, `d.MaterialIncome = 0`. `SstarAllowed` evaluates `materialIncome <= 0f` and returns `true`, correctly recognizing that when no material is produced, there is no material income to preserve.
* **Lockout states:** If energy income from power plants or prior SSTARs exceeds `2.5 * materialIncome`, `SstarAllowed` blocks SSTAR. This block persists until material income increases (e.g. from new mines or Rare Material) or existing SSTAR copies expire (their 10-turn duration ends, removing their modifiers in `BuildingProjects.removeProject`).
* **Match 32 fourth SSTAR:** At T21 in match 32, Corona had 4,890 energy and 5,960 material:
  * 1st SSTAR: $4890 \times 1.3 = 6357 \le 2.5 \times (5960 \times 0.9) = 13410$ (Allowed).
  * 2nd SSTAR: $6357 \times 1.3 = 8264 \le 2.5 \times (5364 \times 0.9) = 12069$ (Allowed).
  * 3rd SSTAR: $8264 \times 1.3 = 10743 \le 2.5 \times (4828 \times 0.9) = 10863$ (Allowed).
  * 4th SSTAR: $10743 \times 1.3 = 13966$ vs $2.5 \times (4345 \times 0.9) = 9776$. Since $13966 \le 9776$ is false, the fourth SSTAR is blocked.
* **Income updates within turn:** When an SSTAR is queued, [AI/DirectorPatches.cs:1453](../../AI/DirectorPatches.cs#L1453) adds `best.NextTurnEnergy` ($+0.3 \times \text{EnergyIncome}$) and `best.NextTurnMaterial` ($-0.1 \times \text{MaterialIncome}$) to `d.EnergyIncome` and `d.MaterialIncome`. In subsequent iterations of `TryEconomy` within that turn, `SstarAllowed` receives the updated income values and applies the multipliers to project the effect of the next candidate. Gains compound accurately and are not double-counted.

---

#### C. Rare Material and Jamming

* **Cap enforcement:** In `SlotPolicy.RareMaterialAllowed`, `if (max <= 0 || activeOrQueued >= max) return false;` is checked before `if (materialBound) return true;`. In `QueueProject` line 2089, `d.RareMaterialActive++` increments immediately upon enqueueing. Consequently, once 2 copies are active or queued, `RareMaterialAllowed` returns `false`, causing `RareMaterialTakesSlot` to return `false`.
* **Jamming starvation:** Rare Material cannot starve Jamming for a whole match:
  1. The cap of 2 is strictly enforced.
  2. Cities have multiple slots (up to 3 per city, totaling 5–15 slots across a base).
  3. Rare Material lasts only 6 turns.
  4. The $+69\%$ material income from 2 Rare Material copies cures the material-bound deficit, re-enabling `leavesJamming` requirement once the AI exits `materialBound`.

---

#### D. MaxWeapons 45 Impacts

* **Usage locations:**
  1. `Plugin.MaxWeapons`:
     - [AI/Plugin.cs:542](../../AI/Plugin.cs#L542): config binding (default 45).
     - [AI/Plugin.cs:826](../../AI/Plugin.cs#L826): migration from 30 to 45.
     - [AI/DirectorPatches.cs:1335](../../AI/DirectorPatches.cs#L1335): `atCap = Plugin.MaxWeapons.Value > 0 && d.AimedWeapons >= Plugin.MaxWeapons.Value`.
     - [AI/DirectorPatches.cs:1380](../../AI/DirectorPatches.cs#L1380): `slotsBind = Plugin.MaxWeapons.Value > 0 && (d.AimedWeapons >= 0.7f * Plugin.MaxWeapons.Value || d.EnergyGlut)`.
  2. `d.AimedWeapons`:
     - [AI/DirectorPatches.cs:156](../../AI/DirectorPatches.cs#L156): declaration.
     - [AI/DirectorPatches.cs:411-412](../../AI/DirectorPatches.cs#L411-L412): turn start tally.
     - [AI/DirectorPatches.cs:1335, 1380](../../AI/DirectorPatches.cs#L1335): `atCap` and `slotsBind`.
     - [AI/DirectorPatches.cs:1388](../../AI/DirectorPatches.cs#L1388): incremented when weapon queued.
     - [AI/DirectorPatches.cs:3418](../../AI/DirectorPatches.cs#L3418): decision log.
* **System impacts:**
  * `slotsBind` threshold shifts from 21 weapons ($0.7 \times 30$) to 32 weapons ($0.7 \times 45$).
  * *Trajectory search budget:* `AiProcessorResources` (2600 steps/frame) allocated per weapon is $\text{clamp}(2600 / N, 30, 100)$. With multiple AIs holding 45 weapons ($N \ge 87$), per-weapon steps drop to the floor of 30 steps/frame.
  * *DNH Aim Wait:* In match 31, peak aim wait reached 42.4s against the DNH limit of 45.0s. Because `AimExtend` allows searching up to `AimingWindowMax` (90s) while aiming $<80\%$ of weapons (36 of 45), aiming 45 weapons risks pushing maximum aim wait beyond 45.0s, triggering a DNH failure.
  * *Energy & Upkeep:* 45 weapons require 4,500–12,600 energy upkeep. Weapon purchases remain constrained by `upkeepCap` ($40\%$ of energy income), naturally preventing weapon overbuilding unless energy income exceeds 11.2k–31.5k.
  * *FreeFire (late fire):* Salvo cost is $1.5\times$ higher, requiring a larger unspent energy balance to trigger free fire.

---

#### E. Migration Chain

* **Execution flow:**
  * For existing configs at `"0.23"`, `if (migrated.Value == "0.23")` matches, updates `MaxWeapons` from 30 to 45, and sets `migrated.Value = "0.24"`.
  * Once updated to `"0.24"`, no migration block matches on subsequent boots, preventing duplicate execution.
  * For fresh configs (`migrated.Value == ""`), the binding initializes `MaxWeapons` to default 45. The chain executes sequentially through all blocks; in the final block, `MaxWeapons.Value == 30` evaluates to false, leaving `MaxWeapons` at 45 and setting `migrated.Value = "0.24"`.

---

#### F. Gate I10 Verification

* **Field names & logic:** The gate checks `e == "director"`, `ai in ais`, `materialBound == True`, and `energyLeft >= 10000`.
* **Failure to detect idle energy:** Because the gate evaluates `energyLeft` (`core.Resources.Energy`) rather than `idleEnergy` (`core.Resources.Energy + d.DefenseReserve`), unspent energy allocated to the defense reserve is omitted. An AI ending turns with 8,000 construction energy and 5,000 unspent defense reserve will pass Gate I10 despite idling 13,000 energy (Finding 2).
* **Segment init requirement:** `v24` requires an `init` record with build $\ge (0, 24)$. If a decisions log starts from a loaded mid-game save without an `init` record, `v24` is empty and I10 reports `UNTESTED`, masking potential failures.
* **Lagging flag:** `d.MaterialBound` is determined at turn start based on turn $T-1$. The first turn where material is exhausted and energy is idle is not counted by the gate.
