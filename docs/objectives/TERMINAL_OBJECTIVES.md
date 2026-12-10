# Terminal Objectives Specification (`CA-001`)

## 1. Separation of Strategic Profile and Terminal Objective

In Colony Autonomy, **how a civilization lives** (**Strategic Profile**, `CA-G01`..`CA-G26` in [`STRATEGIC_PROFILE_CATALOG.md`](STRATEGIC_PROFILE_CATALOG.md)) is strictly decoupled from **what milestone concludes or punctuates its arc** (**Terminal Objective**, `CA-OBJ-*`).

Examples of valid orthogonal combinations:
- `CA-G03 (Technological Civilization)` + `CA-OBJ-END-SHIP` (build starship and escape the planet).
- `CA-G03 (Technological Civilization)` + `CA-OBJ-CUS-RESEARCH` (complete 100% of available research, then continue indefinitely).
- `CA-G01 (Survival)` + `CA-OBJ-CUS-YEARS` (survive 10 in-game years on extreme biome).
- `CA-G24 (Mobile Civilization)` + `CA-OBJ-END-ODYSSEY` (expand gravship and assault the orbital Mechhive).
- `CA-G10 (Free Development)` + `CA-OBJ-CUS-INDEFINITE` (open-ended sandbox society with no terminal cutoff).

---

## 2. Formal Objective Schema Contract

Every terminal objective registered in `ColonyAutonomy.Core` (`CA-006`+) must populate the following 13 structured fields:

| Field | Type | Description |
| :--- | :--- | :--- |
| `id` | `string` | Stable immutable identifier (`CA-OBJ-END-*` or `CA-OBJ-CUS-*`). |
| `localization_keys` | `{ title, summary, progress_fmt }` | Lookup keys resolved from `Languages/English/Keyed/` and `Languages/Russian/Keyed/`. |
| `required_dlc` | `string[]` | Official DLC packageIds required (`[]` for base game, or `Royalty`, `Ideology`, `Biotech`, `Anomaly`, `Odyssey`). |
| `required_capabilities` | `string[]` | Subsystem capabilities needed (e.g., `research`, `ship_layout`, `caravan`, `gravship`, `monolith`). |
| `prerequisites` | `ConditionSpec[]` | In-game conditions required before active endgame staging begins (e.g., tech researched, wealth/population floor). |
| `success_criteria` | `ConditionSpec[]` | Deterministic predicate declaring objective completion. |
| `failure_criteria` | `ConditionSpec[]` | Deterministic predicate declaring terminal failure (e.g., all colonists dead / quest permanently lost / key artifact destroyed). |
| `progress_measurements` | `MetricSpec[]` | Normalized `[0.0 .. 1.0]` progress stages + human-readable sub-counters for Observer UI. |
| `resource_constraints` | `ReservePolicy` | Minimum survival reserves (food days, medicine, defense ammo) that objective spending **must never** dip below. |
| `permission_constraints` | `PermissionMask` | Required Observer permissions (all official endings require **`Irreversible endgame events = ALLOWED`** before triggering final sequence!). |
| `emergency_override_policy` | `OverridePolicy` | Conditions under which `T0` Crisis Response suspends objective work (e.g., active raid, `< 3` days food, mass plague). |
| `conflict_resolution_policy` | `ConflictPolicy` | Rule resolving clashes between active Strategic Profile and Terminal Objective (e.g., `CA-G07` Neolithic tech cap vs `CA-OBJ-END-SHIP` flags an explicit conflict warning at selection time). |
| `post_completion_behavior` | `PostCompletionMode` | Observer-selected action on completion: `ContinueSimulation`, `PauseSimulation`, `PromptManualNewObjective`, or `AutoSelectNextObjective`. |

---

## 3. Official RimWorld Victory Objectives (`CA-OBJ-END-*`, Section 18.1)

> [!CAUTION]
> **Hard Irreversible-Endgame Authorization Gate**
> Initiating final endgame sequences causes massive raid waves, colony sales, permanent pawn departure, or permanent world-state mutations (such as disabling mechanoid chip farming after destroying the Odyssey Mechhive core). Colony Autonomy **may prepare prerequisites autonomously**, but **MUST NEVER trigger the final irreversible activation/launch/sale** unless the observer explicitly grants the `Irreversible endgame events` permission (and confirms any mandatory pawn-manifest choice).

| Objective ID | Official Ending | Required DLC | Verified Mechanics & Stages | Irreversible Trigger Gate |
| :--- | :--- | :--- | :--- | :--- |
| **`CA-OBJ-END-SHIP-BUILD`** | **Constructed Starship Launch** | Base Game | 1) Complete `ShipBasics` → `ShipReactor`/`ShipCryptosleep`/`ShipComputerCore`/`ShipEngine`/`ShipSensorCluster`; 2) Acquire `AIPersonaCore` (quest/trade); 3) Validate edge-connected ship layout (`ShipUtility.ShipBuildingsAttachedTo` + unobstructed casket entry cells); 4) Start 15-day reactor warm-up & survive raid waves; 5) Load colonists into cryptosleep caskets & launch. | **Two gates**: (a) Starting 15-day `Ship_Reactor` startup raids; (b) Final `Launch` leaving behind unboarded pawns. |
| **`CA-OBJ-END-SHIP-JOURNEY`** | **Friendly AI Ship Journey** *(Charlon Whitestone)* | Base Game | 1) Receive `JourneyOffer` world quest; 2) Stock travel food/medicine/pack animals (or Odyssey gravship/pods); 3) Multi-stage caravan migration across the globe to the landed ship tile (`Expeditions` + `Relocation` required); 4) Fortify ship site, start 15-day reactor sequence, board & launch. *(Note: Ship disappears if Archonexus Part 1 is accepted first!)* | Settlement abandonment during trek + 15-day reactor activation + final launch. |
| **`CA-OBJ-END-ROYALTY`** | **Royal Ascent** | `Royalty` | 1) Raise a colonist to `Count`/`Countess` honor rank with `Empire` (`goodwill >= 0`, non-hostile); 2) Build grand throne room & luxury guest bedroom meeting `High Stellarch` expectations; 3) Accept `Royal Ascent` quest, protect the High Stellarch (monitoring Stellarch health/medical emergencies!) across the 12-day raid siege; 4) Board imperial shuttle. | Accepting the High Stellarch siege quest + final shuttle boarding. |
| **`CA-OBJ-END-ARCHONEXUS`** | **The Archonexus** *(3-Colony Sequence)* | `Ideology` | 1) Reach `$350,000` colony wealth + allied status with buyer faction to trade Colony 1 for **Archonexus Map Part 1** (retaining only up to 5 colonists, 5 animals, 7 items/relics; all prior base & research reset depending on 1.7 rules); 2) Repeat `$350,000` wealth + **Map Part 2** + study archotech structures; 3) Repeat `$350,000` wealth for **Map Part 3**, travel to Archonexus Core site (`Expeditions`), defeat defenders, and invoke the Archonexus. | **Three major irreversible gates**: Colony Sale #1, Colony Sale #2, Colony Sale #3 / final Archonexus invocation. |
| **`CA-OBJ-END-ANOMALY`** | **Void Monolith Awakening** | `Anomaly` | 1) Activate & study Void Monolith (`Level 1 → Level 2 → Level 3`, requiring entity codex discoveries across basic/advanced tiers); 2) Fortify containment, lighting, and backup power against unnatural darkness & void horrors; 3) Awaken the Monolith, sever void structures under heavy assault, and enter the Void Node to either **Disrupt the Link** or **Embrace the Void** (retaining gameplay afterward!). | Monolith Awakening activation + explicit observer policy choice (`Disrupt` vs `Embrace`) and designated pawn selection. |
| **`CA-OBJ-END-ODYSSEY`** | **Orbital Mechhive Resolution** | `Odyssey` | 1) Acquire/build `GravEngine` and expand gravship via `Gravcore` expeditions; 2) Unlock orbital scanner / `The Gravship` Mechhive coordinates, equip boarding strike team with vac suits, EMP, and high-penetration weapons; 3) Launch gravship to the orbital **Mechhive**, breach defenses to reach the Mechhive Core, and execute the authorized resolution (e.g., **Destroy the Core** to halt mechanoid threats vs. technology choice — noting permanent impact on future mech boss summons!). | Launching assault on the Mechhive + explicit observer choice at the Mechhive Core. |

---

## 4. Custom Observer & Sandbox Objectives (`CA-OBJ-CUS-*`, Section 18.2)

Custom objectives provide rich, replayable milestones **without** forcing planet departure or save termination:

| Objective ID | Title | Required DLC | Completion Predicate & Progress Metric |
| :--- | :--- | :--- | :--- |
| **`CA-OBJ-CUS-INDEFINITE`** | **Indefinite Development** | Base Game | Never auto-terminates; tracks continuous civilization age, peak population, eras survived, and crises overcome. Default pairing for `CA-G10 Free Development`. |
| **`CA-OBJ-CUS-SURVIVE-YEARS`** | **Survive $N$ Years** | Base Game | `TicksGame >= N * 3,600,000` (`60,000` ticks/day × `60` days/year) with `FreeColonistsCount >= minSurvivors` (configurable `N`, e.g., `3, 5, 10, 25` years). |
| **`CA-OBJ-CUS-POPULATION`** | **Target Sustainable Population** | Base Game | Maintain `>= P` healthy living colonists simultaneously for `>= 15` consecutive in-game days (`1` quadrum) with `>= 10` days food reserve and positive mood (subject to device TPS ceiling warning). |
| **`CA-OBJ-CUS-RESEARCH-ALL`** | **Complete Available Research** | Base Game | 100% of non-locked `ResearchProjectDef`s available under active DLCs and active tech-cap policy reach `IsFinished == true`. |
| **`CA-OBJ-CUS-WEALTH-RESERVE`** | **Target Economic Reserves** | Base Game | Accumulate `>= S` liquid silver and/or `>= W` total colony wealth while maintaining target defense-to-wealth readiness for `>= 15` consecutive days. |
| **`CA-OBJ-CUS-WELLBEING`** | **Sustained Utopian Well-Being** | Base Game | Colony median colonist mood `>= 80%` and zero extreme mental breaks or preventable deaths sustained across `>= 30` consecutive days (`2` quadrums). |
| **`CA-OBJ-CUS-SELF-SUFFICIENCY`** | **Long-Term Self-Sufficiency** | Base Game | Operate `>= 60` consecutive days (`1` full year across all four seasons) with zero external trade purchases, positive net nutrition/fuel/medicine delta, and zero starvation/hypothermia deaths. |
| **`CA-OBJ-CUS-GENERATIONS`** | **Multi-Generational Continuity** | `Biotech` | Raise `>= G` consecutive colony-born generations (`Gen 2`, `Gen 3`, ...) to adulthood (`age >= 18`) within the colony. |
| **`CA-OBJ-CUS-MECHANIZED`** | **Mechanized Labor Threshold** | `Biotech` | Sustain `>= M` active controlled mechanoids covering `>= R%` of colony hauling/cleaning/crafting/agricultural bandwidth with zero uncontrolled toxic wastepack leakage for `>= 15` days. |
| **`CA-OBJ-CUS-GENETICS`** | **Genetic Mastery Milestone** | `Biotech` | Assemble a target `Genepack` bank count (`>= K` distinct genes) and sustain a target population of custom-xenotype colonists with stable metabolic nutrition balance (`Genetic modification` permission required). |
| **`CA-OBJ-CUS-DIPLOMACY`** | **Grand Diplomatic Alliance** | Base Game | Achieve `FactionRelationKind.Ally` (`goodwill >= 75`) simultaneously with all non-permanently-hostile civil factions on the planet. |
| **`CA-OBJ-CUS-CUSTOM`** | **Observer-Defined Composite Milestone** | Configurable | Boolean conjunction (`AND`) of observer-configured numeric thresholds (`years >= Y`, `population >= P`, `silver >= S`, `research_pct >= R`, `min_mood >= M`). |

---

## 5. Post-Completion Continuation Behavior

Whenever any terminal objective transitions to `COMPLETED` (except hard engine credits screens that remove all remaining pawns from play), Colony Autonomy executes the observer's configured **`PostCompletionMode`**:

1. **`ContinueSimulation`** *(Default for Custom Objectives)* — Logs a milestone achievement entry to the Civilization Timeline, keeps the current Strategic Profile running under `CA-OBJ-CUS-INDEFINITE`, and displays a non-blocking banner.
2. **`PauseSimulation`** *(Default when approaching an Official Endgame Gate)* — Pauses `TickManager` (`TimeSpeed.Paused`) and presents a clear summary card awaiting observer inspection.
3. **`SelectObjectiveManually`** — Pauses autonomous strategic changes (maintaining safe `T0`/`T1` survival upkeep) and opens the Observer Objective Selector.
4. **`ControllerSelectNewObjective`** — Allows `ColonyAutonomy.Core` to select the next compatible progression milestone based on current colony state and active DLCs, logging a structured `DecisionRecord` explaining the transition.
