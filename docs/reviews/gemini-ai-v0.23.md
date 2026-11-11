verdict: ship with fixes

### Executive Summary & Answers to Questions

#### A. Migration
* **Can it fail to run or run twice?** No. [Plugin.Awake()](../../AI/Plugin.cs#L814-L819) executes once on mod load. Once the block runs, `migrated.Value` is updated to `"0.23"` and persisted by BepInEx, preventing re-execution.
* **Can it change a value the user set on purpose?** Yes. If a user previously set `Director.WarFallbackTurn = 20` explicitly in their configuration file, `WarFallbackTurn.Value == 20` evaluates to true and overwrites it to 17. BepInEx does not track whether an entry equals default by coincidence or intentional assignment (this is an established limitation across the mod's migration chain). Any other user-customized value (e.g., 18, 19, 22) is safely preserved.
* **Fresh config (`ConfigMigratedTo` empty) vs config at `"0.16.1"`:**
  * *Fresh config (`""`)*: Cascades sequentially through all migration blocks (`""` $\to$ `"0.5"` $\to \dots \to$ `"0.16.1"` $\to$ `"0.23"`). When binding `WarFallbackTurn` at [Plugin.cs:722](../../AI/Plugin.cs#L722), the new default `17` is assigned. In the `"0.16.1"` block, `WarFallbackTurn.Value == 20` evaluates to `false`, leaving it at `17`, and `migrated.Value` advances to `"0.23"`.
  * *Config at `"0.16.1"`*: Skips earlier steps, enters the `"0.16.1"` block. If `WarFallbackTurn.Value == 20`, it changes it to 17, logs the migration, and advances `migrated.Value` to `"0.23"`.
* **Does anything else compare `ConfigMigratedTo` to `"0.16.1"`?** No. `migrated` is a local variable scoped solely to [Plugin.Awake()](../../AI/Plugin.cs#L620).

---

#### B. Earlier War Side Effects (T20 $\to$ T17)
All readers of war turn and [WarFallbackTurn](../../AI/Plugin.cs#L722):
1. **[WarTurnFor](../../AI/DirectorPatches.cs#L72-L78)**: Resolves to `WarFromTurn` (16) if Orbital Assembly is researched and energy production $\ge 2000$, else returns `WarFallbackTurn` (now 17).
2. **[EconomyDirector.WarPhase](../../AI/Brain/Director.cs#L57)**: Switches to `true` unconditionally at `turn >= warTurn` (now T17 instead of T20).
3. **[DefenseReserve](../../AI/DirectorPatches.cs#L175-L180)**: Gated on `d.War`. War defense reserve activates at T17 instead of T20.
4. **[DesiredDefenses](../../AI/DirectorPatches.cs#L174)**: Gated on `d.Defensive` (`turn >= DefenseFromTurn`, default 15). Unaffected by T17.
5. **[Upkeep Caps](../../AI/DirectorPatches.cs#L138-L142)**: Transitions from peace/retaliation cap (`RetaliationUpkeepShare` 15%) to war cap (`WarUpkeepShare` 40%) at T17 instead of T20.
6. **Retaliation Latch**: [DirectorPatches.cs:64-70](../../AI/DirectorPatches.cs#L64-L70) latches war upon damage if `turn >= RetaliationLatchFromTurn` (12). At T17+, `WarPhase` makes war unconditional, so the retaliation latch window compresses from [12..19] to [12..16]. [verify_gates.py](../../AI/tools/verify_gates.py#L125) reads `first.get("warTurn")` dynamically and is unaffected.
7. **[SlotPolicy.RareMaterialAllowed](../../AI/Brain/Tempo.cs#L45-L53)** (**Breakage identified - see Finding 2**): Requires `turn + duration <= warTurn - endLead` (duration = 6, endLead = 0). With `warTurn = 17`, a project must start at `turn <= 11`. However, *Experimental Matter Control* (EMC) is #6 in `DefaultResearchPlan` and unlocks at T12–T14 in matches. Once T17 arrives, `warStarted` permanently blocks Rare Material. This effectively disables Rare Material Synthesis entirely across normal games.
8. **Tests & Gates**: Unit tests in [AI/Tests/Program.cs](../../AI/Tests/Program.cs) pass explicit turn arguments and continue to pass.

---

#### C. Power Strikes
* **Is `GetBuildingsByType(YieldEnergy)` the correct set?** Yes. In Interplanetary EE, `SolarPlant`, `NuclearPlant`, and `FloatingPlant` have `turn_yield_energy > 0` and are categorized as `BuildingFunctionalityType.YieldEnergy`. Cities hold `DistributePower` (not `YieldEnergy`). Pure power line distributors also hold `DistributePower`. `YieldEnergy` captures all energy generators and excludes non-generators.
* **Can a building appear twice?** Vanilla definitions never combine `Weapon` and `YieldEnergy`. Even if a mod did so, each shot picks a single candidate, and [DefenseLedger](../../AI/Brain/Memory.cs#L140) tracks damage per `ObjectId`, so damage allocations accumulate correctly.
* **Is `BuildingDamage` correct?** Yes. Power plants have structural durability (HP) damaged by `DamageModule.BuildingDamage`, unlike cities which use `PopulationDamage`.
* **Does the fairness rule hold?** Yes. [AddStrikeCandidates](../../AI/Patches.cs#L205-L215) checks `b.CurrentState == BuildingState.Normal`, non-null stats, and `IsVisible(me, b)` (`BuildingIntelVisibility.Visible`). Fog of war and ruined buildings are respected.
* **Index alignment**: [buildings](../../AI/Patches.cs#L225) and [candidates](../../AI/Patches.cs#L226) are appended synchronously; indices match 1:1.
* **Omission in Firing Guards (**Breakage identified - see Finding 1**)**: [StrikeCandidateCount](../../AI/Patches.cs#L396-L403) was not updated to count `YieldEnergy`. When an enemy has visible power plants but no visible cities or weapons, [WithholdBlindPrecision](../../AI/Patches.cs#L442) and [CompleteFirstPhasePrefix](../../AI/Patches.cs#L553) abort the shot as `no-visible-candidate`.

---

#### D. VolleyPlanner.Pick / Kind
* When `PowerBuildingShare = 0`:
  * In [VolleyPlanner.Kind](../../AI/Brain/Memory.cs#L20-L26), `draw < powerShare` (`draw < 0f`) is impossible. The weapon check `draw < powerShare + weaponShare` becomes `draw < weaponShare`. If true, it returns 1 (Weapon); otherwise 0 (City).
  * In [SecondPhasePrefix](../../AI/Patches.cs#L228), `AddStrikeCandidates(..., YieldEnergy)` is skipped when `PowerBuildingShare.Value <= 0f`.
  * In [VolleyPlanner.Pick](../../AI/Brain/Memory.cs#L48-L82), `preferPower` is false and `power = -1`.
  * The selection logic strictly replicates v0.22 behavior. No regressions exist for `PowerBuildingShare = 0`.

---

#### E. Gate I8
* **Can it pass when it should fail? YES (Breakage identified - see Finding 3).**
  In [AI/tools/verify_gates.py:166](../../AI/tools/verify_gates.py#L166), `str(r.get("build", "")) >= "0.23"` performs a lexicographical ASCII comparison.
  * Older versions such as `"0.3"`, `"0.4"`, or `"0.9"` evaluate `>= "0.23"` because `'3' > '2'`.
  * Tagged builds like `"v0.22.0"` evaluate `>= "0.23"` because `'v' > '0'`.
  * A `None` build results in `"None" >= "0.23"` (True because `'N' > '0'`).
  * If historical pre-v0.23 matches logged $\ge 110$ aimed shots by T26, Gate I8 flags them as **PASS** instead of **UNTESTED**.
  * Future versions like `"0.100.0"` would evaluate `< "0.23"` and be falsely marked **UNTESTED**.

---

### Numbered Findings

#### Finding 1: Guided shots at power plants withheld by blind firing guards
* **Severity**: Blocker
* **Location**: [AI/Patches.cs:396-403](../../AI/Patches.cs#L396-L403)
* **Failure Scenario**:
  The diff adds `BaseBuilding.BuildingFunctionalityType.YieldEnergy` to `AddStrikeCandidates` in [SecondPhasePrefix](../../AI/Patches.cs#L228). However, [`AiPatches.StrikeCandidateCount`](../../AI/Patches.cs#L396-L403) was not updated:
  ```csharp
  internal static int StrikeCandidateCount(PlayerData me, PlayerData enemy)
  {
      if (me == null || enemy == null) return 0;
      int n = 0;
      foreach (BaseBuilding b in enemy.BuildingHandler.GetBuildingsByType(BaseBuilding.BuildingFunctionalityType.City)) if (IsVisibleIntact(me, b)) n++;
      foreach (BaseBuilding b in enemy.BuildingHandler.GetBuildingsByType(BaseBuilding.BuildingFunctionalityType.Weapon)) if (IsVisibleIntact(me, b)) n++;
      return n;
  }
  ```
  Both [`WithholdBlindPrecision`](../../AI/Patches.cs#L442) and [`CompleteFirstPhasePrefix`](../../AI/Patches.cs#L553) call `StrikeCandidateCount`. If an enemy planet has visible intact power plants but no visible intact cities or weapons (e.g., enemy cities hidden under counter-intel/fog and weapons not yet built or destroyed), `StrikeCandidateCount` returns `0`. The first-phase targeting guard classifies the weapon as blind (`no-visible-candidate`), and `WithholdBlindPrecision` removes it from the firing list. Guided missiles never reach the second phase to strike the power plants.
* **Suggested Fix**:
  Update `StrikeCandidateCount` to include `YieldEnergy` when `Plugin.PowerBuildingShare.Value > 0f`:
  ```csharp
  if (Plugin.PowerBuildingShare.Value > 0f)
  {
      foreach (BaseBuilding b in enemy.BuildingHandler.GetBuildingsByType(BaseBuilding.BuildingFunctionalityType.YieldEnergy))
          if (IsVisibleIntact(me, b)) n++;
  }
  ```

---

#### Finding 2: Premature cutoff disables Rare Material Synthesis projects
* **Severity**: Major
* **Location**: [AI/Brain/Tempo.cs:52](../../AI/Brain/Tempo.cs#L52) & [AI/Plugin.cs:722](../../AI/Plugin.cs#L722)
* **Failure Scenario**:
  [`SlotPolicy.RareMaterialAllowed`](../../AI/Brain/Tempo.cs#L45-L53) checks:
  ```csharp
  if (warStarted) return false;
  if (endLead < 0) return false;
  return turn + duration <= warTurn - endLead;
  ```
  With `WarFallbackTurn = 17`, `warTurn` is at most 17. With `duration = 6` and `endLead = 0`, `turn + 6 <= 17` requires `turn <= 11`.
  In `DefaultResearchPlan`, *Experimental Matter Control* (which unlocks Rare Material Synthesis) is tech #6. In game matches, EMC completes around T12–T14. By T12, `turn + 6 <= 17` is already `false`. Once T17 arrives, `warStarted` becomes `true` permanently. As a result, AI players can never start Rare Material Synthesis in standard games, defeating the purpose of the build-up policy.
* **Suggested Fix**:
  Either allow Rare Material projects during build-up to overlap the war turn by reducing required clearance, or permit in-flight projects up to `warTurn`:
  ```csharp
  // Allow starting if at least half of the project completes before war, or decouple duration constraint from fallback war turn
  return turn < warTurn && (turn + duration <= warTurn - endLead || turn <= 14);
  ```
  Alternatively, adjust `SlotPolicy.RareMaterialAllowed` to check against `warTurn + allowance` or allow 1 project if `!warStarted` regardless of duration overlap.

---

#### Finding 3: Gate I8 uses lexicographical string comparison on build version
* **Severity**: Major
* **Location**: [AI/tools/verify_gates.py:166](../../AI/tools/verify_gates.py#L166)
* **Failure Scenario**:
  Line 166 filters records via:
  ```python
  v23 = [r for r in inits if str(r.get("build", "")) >= "0.23"]
  ```
  Comparing version strings with `>=` compares ASCII characters:
  1. Older versions like `"0.3"`, `"0.4"`, ..., `"0.9"` evaluate as `>= "0.23"` because `'3' > '2'`.
  2. Git build tags like `"v0.22.0"` evaluate as `>= "0.23"` because `'v' > '0'`.
  3. If an init record has `build: None`, `str(None)` evaluates to `"None"`, which is `>= "0.23"` because `'N' (78) > '0' (48)`.
  4. Future releases like `"0.100.0"` evaluate as `< "0.23"` because `'1' < '2'`, which causes future runs to report `UNTESTED`.
  If an older test log run on v0.3–v0.9 had $\ge 110$ aimed shots by T26, Gate I8 falsely reports `PASS` on pre-v0.23 data.
* **Suggested Fix**:
  Parse the build string into numeric version components (or match the detection style used by `v22` in line 143):
  ```python
  def parse_version(b):
      import re
      m = re.match(r"^v?(\d+)\.(\d+)", str(b or ""))
      return (int(m.group(1)), int(m.group(2))) if m else (0, 0)

  v23 = [r for r in inits if parse_version(r.get("build")) >= (0, 23)]
  ```

---

#### Finding 4: Intentional user configuration `WarFallbackTurn = 20` overwritten on migration
* **Severity**: Minor
* **Location**: [AI/Plugin.cs:814-819](../../AI/Plugin.cs#L814-L819)
* **Failure Scenario**:
  ```csharp
  if (migrated.Value == "0.16.1")
  {
      if (WarFallbackTurn.Value == 20) { WarFallbackTurn.Value = 17; Log.LogInfo("WarFallbackTurn: 20 -> 17 (once)."); }
      migrated.Value = "0.23";
  }
  ```
  If a user intentionally configured `WarFallbackTurn = 20` in `BepInEx/config/pavol.interplanetary.ai.cfg`, upgrading to v0.23 resets this value to 17 without warning.
* **Suggested Fix**:
  This matches the established convention across `Plugin.cs`. If preservation of explicit user overrides is desired, migrations can check whether the raw text in the config file matches default, or document this behavior prominently in release notes.
