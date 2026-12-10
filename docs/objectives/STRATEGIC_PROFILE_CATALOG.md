# Strategic Development Profile Catalog (`CA-G01` – `CA-G26`)

- **Architectural Rule (CA-001 Section 17)**: Every strategic profile below is a **declarative parameterization** (utility curve weights, target stock/infrastructure ratios, risk tolerance defaults, permission prerequisites, and evaluation metrics) executed by the **single shared lightweight planning core** (`ColonyAutonomy.Core`, [`ADR-0004`](../decisions/ADR-0004-lightweight-hybrid-ai-architecture.md)). We **never** implement 26 separate AI engines or rigid scripted build orders.
- **Separation from Terminal Objectives**: A strategic profile defines *how* the society develops and prioritizes trade-offs; *when/how* a run concludes is governed independently by [`TERMINAL_OBJECTIVES.md`](TERMINAL_OBJECTIVES.md).
- **DLC & Capability Gating**: Profiles requiring an official RimWorld DLC automatically check `ModsConfig` at runtime; if the required DLC is not installed/active in the player's legally owned copy, the profile reports itself unavailable in Observer UI without error.

---

## 1. Profile Summary Matrix (All 26 Preserved Profiles)

| ID | Profile Name | DLC Scope | Default Risk Tolerance | High-Impact Permissions Needed Beyond Safe Defaults | Native Mechanics vs. CA Extension Scope |
| :--- | :--- | :--- | :---: | :--- | :--- |
| **`CA-G01`** | Survival | Base Game | Low (`0.20`) | None | Native needs/food/shelter/meds/defense + CA buffer & crisis redundancy scoring |
| **`CA-G02`** | Utopian Society | Base Game | Low (`0.25`) | None | Native mood/thoughts/beauty/comfort/recreation + CA workload cap & QoL utility curves |
| **`CA-G03`** | Technological Civilization | Base Game | Moderate (`0.45`) | None (`Trade` helpful for techprints) | Native `ResearchManager` / `HiTechResearchBench` / `MultiAnalyzer` + CA tech-prerequisite DAG scorer |
| **`CA-G04`** | Industrial Power | Base Game | Moderate (`0.50`) | None | Native `Bill_Production` / power / fabrication + CA supply-chain ratio & worker-specialization solver |
| **`CA-G05`** | Trading Republic | Base Game | Moderate (`0.50`) | `Trade`, `Diplomacy`, optional `Expeditions` | Native `TradeShip` / visitor caravans / `CaravanFormingUtility` + CA wealth-vs-raid threat damper |
| **`CA-G06`** | Military Power | Base Game | Moderate-High (`0.60`) | `Offensive operations` *(strictly opt-in for raids)* | Native turrets/armor/weapons/drafting + CA garrison readiness & perimeter layered planner |
| **`CA-G07`** | Agrarian Society | Base Game | Low (`0.25`) | None | Native `Zone_Growing` / pens / cooking / pemmican + CA seasonal crop rotation & optional tech-tier ceiling policy |
| **`CA-G08`** | Megacity | Base Game | Moderate (`0.50`) | `Recruitment` | Native beds/rooms/infrastructure + CA **device-TPS-aware population governor** |
| **`CA-G09`** | Nomadic Society | Base Game | High (`0.70`) | `Expeditions`, `Relocation` | Native `CaravanFormingUtility` / pack animals / settle-abandon + CA portable-wealth & resettlement planner |
| **`CA-G10`** | Free Development | Base Game | Adaptive (`0.40`) | Observer-configured | Native full base simulation + CA **meta-utility adaptation** shifting weights by biome, traits, and events |
| **`CA-G11`** | Monarchy | **Royalty** | Moderate (`0.45`) | `Diplomacy` | Native Royal titles, honor, throne rooms, royal apparel, Empire quests + CA title-requirement & bedroom planner |
| **`CA-G12`** | Psionic Civilization | **Royalty** | Moderate (`0.45`) | None (optional `Diplomacy` / tribal anima) | Native psylinks, meditation types (Anima tree / shrines / throne), psycasts + CA meditation schedule & focus allocator |
| **`CA-G13`** | Theocracy | **Ideology** | Moderate (`0.40`) | Optional `Expeditions` (for relic quests) | Native `Ideo`, moral guide/specialist roles, altars, rituals, relics + CA ritual-timing & certainty-cohesion scheduler |
| **`CA-G14`** | Transhumanist Society | **Ideology** | Moderate (`0.50`) | None | Native `Transhumanist` precepts, biosculpter pods, neural superchargers, bionics bills + CA surgery & pod-cycle scheduler |
| **`CA-G15`** | Nature-Oriented Society | **Ideology** | Low (`0.30`) | None | Native `TreeConnection` / `AnimalPersonhood` precepts, Gauranlen pruning, zero-chop zones + CA tree-safe construction solver |
| **`CA-G16`** | Underground Civilization | **Ideology** | Low-Moderate (`0.35`) | None | Native `Tunneler` precepts, overhead-mountain mining, fungal gravel/nutrifungus, insect chokepoints + CA roof-collapse-safe excavation planner |
| **`CA-G17`** | Raider Society | **Ideology** | High (`0.80`) | `Expeditions`, `Offensive operations` *(mandatory)* | Native `Raider` precepts, work sites / camp raids + CA expedition force composer (degrades to defensive alert if permissions denied) |
| **`CA-G18`** | Machine Civilization | **Biotech** | Moderate (`0.50`) | Optional boss summon permission | Native Mechanitor, bandwidth buildings, gestators, rechargers, wastepack freezing/atomizing + CA bandwidth & pollution-safe budgeter |
| **`CA-G19`** | Genetic Enhancement | **Biotech** | Moderate (`0.50`) | `Genetic modification` *(mandatory for implanting)* | Native gene extractors, gene banks, xenogerm assembly, metabolic efficiency + CA non-lethal gene library & metabolic solver |
| **`CA-G20`** | Generational Society | **Biotech** | Low (`0.30`) | None | Native pregnancy/childcare, cribs, school desks, growth moments + CA age-pyramid & learning-schedule optimizer |
| **`CA-G21`** | Long-Lived Society | **Biotech** | Low-Moderate (`0.40`) | `Genetic modification` (if implanting sanguophage/ageless) | Native `Ageless`/`Deathless` genes, hemogen packs, deathrest chambers (+ Ideology biosculpter if active) + CA hemogen & VIP-preservation manager |
| **`CA-G22`** | Anomaly Research Complex | **Anomaly** | Moderate (`0.55`) | None (monolith advancement gated) | Native holding platforms, containment strength, electroharvesters, bioferrite, dark study + CA containment-margin safety governor |
| **`CA-G23`** | Void Cult | **Anomaly** | High (`0.85`) | Explicit high-risk ritual & monolith permissions | Native psychic rituals, void study, ghouls, monolith tiers + CA permission-gated ritual & collateral-risk controller |
| **`CA-G24`** | Mobile Civilization | **Odyssey** | Moderate-High (`0.65`) | `Expeditions`, `Relocation` | Native **Odyssey gravship**, grav engine, thrusters, gravcores, chemfuel/power, tile-to-tile landings + CA hull/mass/fuel & launch-readiness planner |
| **`CA-G25`** | Space Explorers | **Odyssey** | High (`0.70`) | `Expeditions` | Native **Odyssey** low-orbit/asteroid/orbital-platform travel, vac suits, life support/oxygen, scanners + CA vacuum-safety & expedition turnaround planner |
| **`CA-G26`** | Mechanoid Hunters | **Odyssey** *(+ Biotech synergies)* | High (`0.75`) | `Expeditions`, `Offensive operations` | Native **Odyssey** mechanoid pursuit / orbital scanner / Mechhive progression + CA EMP/anti-armor doctrine & expedition strike staging |

---

## 2. Detailed Profile Specifications

### 2.1 Base-Game Profiles (`CA-G01` – `CA-G10`)

#### `CA-G01` — Survival
- **Primary Purpose**: Maximize long-term colony survival probability and crisis resilience.
- **Utility Weight Priorities**: Food security (`>= 15` days nutrition reserve + winter/blight redundancy), enclosed temperature-safe shelter, clean hospital & medicine reserves, layered perimeter defense, firefoam/stone firebreaks, and conservative wealth control.
- **Evaluation Metrics**: Days survived, preventable colonist deaths (`target: 0`), minimum nutrition reserve ratio, mean crisis recovery time.
- **Original CA Extension Required**: Wealth-to-defense ratio governor (suppresses luxury/high-wealth production when defensive score lags storyteller threat scale).

#### `CA-G02` — Utopian Society
- **Primary Purpose**: Maximize sustained colonist mood, comfort, health, and social harmony over raw economic output.
- **Utility Weight Priorities**: Individual impressive bedrooms, fine/lavish meals, diverse recreation types, comfortable furniture, art/beauty, generous recreation/sleep schedule hours (`Pawn_TimetableTracker`), prompt medical/prosthetic care, and low-stress work assignments.
- **Evaluation Metrics**: Colony median/p10 mood, mental break incidence per year, room impressiveness distribution, average comfort & recreation fulfillment.
- **Original CA Extension Required**: Schedule & workload throttle reducing non-essential construction/mining bills whenever median mood drops below threshold.

#### `CA-G03` — Technological Civilization
- **Primary Purpose**: Achieve rapid, sustainable progression through the technological research tree.
- **Utility Weight Priorities**: Dedicated clean/sterile laboratories, `HiTechResearchBench` + `MultiAnalyzer`, reliable surplus power + battery backup, high-`Intellectual` pawn work priority `1`, silver/trade allocation for required `Techprints`, and advanced component/medicine fabrication chains.
- **Evaluation Metrics**: Research points/day, tech-level tier completion time, lab cleanliness & research speed multiplier.
- **Original CA Extension Required**: Research prerequisite DAG planner linking unbuilt facility/techprint requirements to construction and trade queues.

#### `CA-G04` — Industrial Power
- **Primary Purpose**: Build high-throughput, automated, vertically integrated resource processing and manufacturing chains.
- **Utility Weight Priorities**: Deep drills + ground-penetrating scanners, smelting/refining (chemfuel, steel, plasteel, components, advanced components), dedicated workshop tool cabinets, short shelf-to-bench haul paths, and specialized crafter schedules.
- **Evaluation Metrics**: Crafted value & component output per quadrum, bench utilization %, haul-wait ratio, stock-target stability.
- **Original CA Extension Required**: Multi-stage supply-chain `Bill_Production` dependency solver (ensuring upstream raw inputs scale proportionally with downstream fabrication targets).

#### `CA-G05` — Trading Republic
- **Primary Purpose**: Accumulate silver reserves, high-margin export goods, and strong external trade networks while surviving wealth-scaled threats.
- **Utility Weight Priorities**: Cash crops/textiles/art/packaged survival meals, orbital trade beacons + `CommsConsole`, pack animals for nearby friendly faction trade, diplomatic goodwill maintenance, and **proportionate defense scaling** as colony wealth rises.
- **Evaluation Metrics**: Net silver & liquid export reserves, trade volume/year, allied faction count, defense-to-wealth safety ratio.
- **Original CA Extension Required**: Export surplus identifier (marking non-essential crafted goods for sale while protecting survival/equipment floors) + wealth-risk damper.

#### `CA-G06` — Military Power
- **Primary Purpose**: Maximize defensive fortification, combat equipment quality, fighter readiness, and trauma response.
- **Utility Weight Priorities**: Stone double-walls, defensive firing positions/traps/turrets, flak/marine armor & ranged/melee weapon crafting matched to pawn traits/skills, combat medicine stocks, hospital proximity, and rapid raid response.
- **Permission Constraint**: **Offensive expeditions/raids against world sites require explicit `Offensive operations` observer permission** (defaults to fortified homeland defense when off).
- **Evaluation Metrics**: Colony combat readiness score, casualties per raid point, armor/weapon tier coverage, emergency draft-to-position latency.

#### `CA-G07` — Agrarian Society
- **Primary Purpose**: Develop a self-sufficient farming, ranching, and food-preservation civilization.
- **Utility Weight Priorities**: Fertile-soil `Zone_Growing` layout, diverse crops (fast harvest + long-shelf corn + healroot + textile crops), fenced animal pens & winter hay/kibble reserves, passive coolers/freezers/pemmican, and minimal industrial pollution/footprint.
- **Policy Option**: Supports an optional **Technological Era Cap** (e.g., Neolithic / Medieval / Early Industrial research ceiling) enforced cleanly in `ColonyAutonomy.Core`'s Research filter without removing base game defs.
- **Evaluation Metrics**: Food & herbal self-sufficiency days, livestock sustainability ratio, zero starvation/hypothermia loss across winter.

#### `CA-G08` — Megacity
- **Primary Purpose**: Expand population, residential districts, and civic/industrial infrastructure safely.
- **Utility Weight Priorities**: Active recruitment (`Recruitment` permission), modular multi-wing housing/barracks→bedrooms, large-scale agriculture/hydroponics, multi-bench kitchens/hospitals, and high-capacity storage logistics.
- **Mandatory Performance Guardrail**: Integrates a **Device-Aware Population Governor**: before recruiting additional pawns above soft tiers (`30 / 50 / 100`), checks configured `PopulationTarget` AND rolling `actual_tps / target_tps` health so autonomous expansion does not drive the Android device into unplayable thermal/TPS collapse.
- **Evaluation Metrics**: Sustained colonist count, housing/food surplus per capita, sustained TPS ratio (`actual_tps / target_tps`).

#### `CA-G09` — Nomadic Society
- **Primary Purpose**: Operate an agile, low-fixed-footprint society that harvests local opportunities and relocates across world tiles.
- **Feasibility & Mechanics Verification**: RimWorld base game supports forming caravans (`CaravanFormingUtility`), pack animals, pemmican/packaged survival meals, minified furniture, settling a new world tile (`SettleUtility`), and abandoning the old settlement. **Constraints requiring CA extension**: vanilla `Maximum number of colonies` defaults to `1` (`Prefs.MaxNumberOfPlayerSettlements`), meaning relocation requires packing all colonists onto a caravan before abandoning the prior tile (or temporary 2-colony handoff only if player prefs allow `>= 2`), and requires explicit `Expeditions` + `Relocation` observer permissions.
- **Evaluation Metrics**: Caravan mobility ratio (carry capacity vs. total portable wealth), tiles traversed, zero stranded colonists during migration.

#### `CA-G10` — Free Development
- **Primary Purpose**: Dynamic, unscripted civilization evolution with **no mandatory terminal objective**.
- **Mechanism**: Starts with survival baseline (`CA-G01` weights), then periodically evaluates a **Meta-Direction Utility Vector** every quadrum based on actual map conditions (e.g., mountainous map shifts weights toward underground/industrial; high-intellectual colonists + geothermal vents shift toward technological; fertile plains + animals shift toward agrarian/trading; active DLC assets unlock corresponding sub-weights) and historical crises.
- **Original CA Extension Required**: Bounded meta-weight drift controller with inertia (preventing erratic day-to-day personality flips) and explicit timeline logging of *why* the colony shifted developmental focus.

---

### 2.2 Royalty-Related Profiles (`CA-G11` – `CA-G12`)

*Runtime prerequisite: `ModsConfig.RoyaltyActive == true`.*

#### `CA-G11` — Monarchy
- **Primary Purpose**: Cultivate noble hierarchy, royal honor, grand court infrastructure, and Imperial alignment.
- **Priorities**: Accepting honor-granting Empire quests, bestowing ceremonies, building dignified throne rooms (braziers, harps/harpsichords/pianos, fine flooring) and noble bedrooms matching title requirements, tailoring royal apparel, and accommodating noble work/food restrictions (`Conceited` nobles).
- **Mechanics Boundary**: RimWorld Royalty models individual noble titles (`Pawn_RoyaltyTracker`) and Empire relations natively, **not** hereditary dynastic succession laws — CA adds a lightweight **Court & Heir Designation Policy** tracking the primary reigning noble and designated honor successor.

#### `CA-G12` — Psionic Civilization
- **Primary Purpose**: Maximize colony-wide psychic capability (`Psylink` levels, psycasts, neural heat/psyfocus sustain).
- **Priorities**: Dual pathway support depending on pawn `MeditationFocusDef` traits: **Tribal/Natural path** (protecting & scheduling group meditation at the `Anima Tree` to grow anima grass and link levels without building artificial structures inside its radius!) and **Imperial/Artistic/Morbid path** (throne/sculpture meditation shrines, trading for psytrainers, and scheduling dedicated `Meditate` hours in `Pawn_TimetableTracker`).

---

### 2.3 Ideology-Related Profiles (`CA-G13` – `CA-G17`)

*Runtime prerequisite: `ModsConfig.IdeologyActive == true` and `!Find.IdeoManager.classicMode`.*

#### `CA-G13` — Theocracy
- **Primary Purpose**: Maintain high ideological certainty, active religious leadership, regular high-quality rituals, and relic veneration.
- **Priorities**: Dedicated temple/altar construction (respecting `IdeoBuildingPresenceDemand`), assigning `Moral Guide` and specialist roles once mood/expectation thresholds are safe, scheduling cooldown-ready rituals, converting prisoners/newcomers prior to recruitment for cohesion, and pursuing relic-discovery quests (`Expeditions` permission required for off-map relic sites).

#### `CA-G14` — Transhumanist Society
- **Primary Purpose**: Eliminate biological frailty through bionics, cybernetics, neural supercharging, and biosculpting.
- **Priorities**: Researching prosthetics → bionics → biosculpting, building `BiosculpterPod` banks (pleasure/medic/age-reversal cycles) and `NeuralSupercharger` units, manufacturing bionic limbs/organs, and scheduling safe `Bill_Medical` augmentation surgeries during peaceful windows with industrial/glitterworld medicine.

#### `CA-G15` — Nature-Oriented Society
- **Primary Purpose**: Flourish in ecological harmony with trees, animals, and unspoiled terrain.
- **Priorities**: Strictly avoiding tree-cutting violations (routing walls/rooms around living trees or using minified tree replanting), pruning `Gauranlen` trees (`Dryad` caste management), plant/forage/animal-friendly sustenance matching active `Precept` rules, and clean renewable energy.

#### `CA-G16` — Underground Civilization
- **Primary Purpose**: Carve a self-contained, fortified subterranean society beneath overhead mountain roofs.
- **Priorities**: Excavating planned mountain halls while enforcing the **6-tile pillar/wall roof-collapse rule**, building `FungalGravel` nutrifungus chambers, managing underground temperature and **insectoid infestation bait/chokepoint rooms**, lighting according to darklight precepts, and sealing exterior mountain entrances.

#### `CA-G17` — Raider Society
- **Primary Purpose**: Sustain the colony's economy and ideological morale (`Raider` recent-conquest precept) through expeditionary strikes on external work camps and hostile outposts.
- **Mandatory Permissions**: Requires **both `Expeditions` and `Offensive operations` enabled**. If either permission is disabled by the observer, the controller logs an explicit `BlockedByPermission` constraint explanation and operates in fortified defensive readiness without launching unauthorized raids.

---

### 2.4 Biotech-Related Profiles (`CA-G18` – `CA-G21`)

*Runtime prerequisite: `ModsConfig.BiotechActive == true`.*

#### `CA-G18` — Machine Civilization
- **Primary Purpose**: Shift labor and defense onto an expanding, bandwidth-managed mechanoid workforce led by one or more Mechanitors.
- **Priorities**: Installing `Mechlink`, building `BandNode`s, `MechGestator`s, and `MechRecharger`s, balancing labor mechs (`Constructoid`, `Lifter`, `Agrihand`, `Cleansweep`, `Fabricor`) vs. combat mechs, scaling power generation, and **strictly containing toxic wastepacks** (dedicated sub-zero wastepack freezer → `WastepackAtomizer` / safe disposal, never dumping uncontained packs where pollution poisons colonists or provokes hostile retaliation without permission).

#### `CA-G19` — Genetic Enhancement
- **Primary Purpose**: Collect a diverse `Genepack` library and engineer metabolically viable custom xenogerms for colonists.
- **Priorities**: Building `GeneExtractor`, powered `GeneBank` arrays, and `GeneAssembler` + `GeneProcessor`s; safely extracting genes from consenting/prisoner pools without lethal over-extraction during `GeneRegrowing` cooldowns; solving xenogerm combinations with safe metabolic efficiency (`> -5`, avoiding crippling hunger spikes unless food surplus exceeds threshold); **gating colonist `ImplantXenogerm` surgeries strictly on `Genetic modification` permission**.

#### `CA-G20` — Generational Society
- **Primary Purpose**: Sustain a multi-generational biological lineage with high child-development quality (`Growth Tiers`) and family continuity.
- **Priorities**: Double beds for partnered adults, safe nursery rooms (`Crib`, baby food / nursing childcare priority `1`, optional `GrowthVat` only as emergency medical backup), `SchoolDesk` + `Blackboard` classrooms, scheduling child `Anything`/`Recreation` hours and adult `Childcare` priority so children reach maximum Growth Moment tiers, and keeping children strictly inside safe indoor `Area_Allowed` zones during threats.
- **Mechanics Boundary**: Tracks multi-generation lineage depth (`Gen 1 → Gen 2 → Gen 3+`) in CA's bounded genealogy tracker.

#### `CA-G21` — Long-Lived Society
- **Primary Purpose**: Achieve near-immortal longevity and safeguard irreplaceable veteran colonists across decades.
- **Priorities**: Leveraging `Sanguophage` / `Ageless` / `Deathless` / `Scarless` genetics where available, maintaining safe `HemogenPack` reserves (non-lethal medical extraction bills), dedicated `DeathrestCasket` chambers with accelerator buildings, fire-safe protection (mitigating `Pyrophobia`/`Tinderskin` weaknesses!), and combining with Ideology `BiosculpterPod` age-reversal or Anomaly `Chronophagy` only when active and explicitly permitted.

---

### 2.5 Anomaly-Related Profiles (`CA-G22` – `CA-G23`)

*Runtime prerequisite: `ModsConfig.AnomalyActive == true`.*

#### `CA-G22` — Anomaly Research Complex
- **Primary Purpose**: Operate a high-security containment facility studying dark entities to harvest bioferrite, serums, and Anomaly technologies while preventing containment breaches.
- **Priorities**: Reinforced high-HP walls, security doors, `HoldingPlatform`s, `Electroharvester`s, `BioferriteHarvester`s, lighting/inhibitors, and **Containment Safety Margin Enforcement**: never capturing or keeping more entities than `MinimumContainmentStrength` safely supports, assigning high-warden/intellectual researchers, and keeping incendiary/bioferrite/disruptor flare defenses stocked.

#### `CA-G23` — Void Cult
- **Primary Purpose**: Pursue aggressive Void Monolith attunement, psychic rituals, ghoul enhancement, and occult power.
- **Permission & Risk Controls**: Because advancing Monolith tiers (`Level 1 → 2 → 3 → Awakening`) and invoking dark psychic rituals trigger severe map-wide horror incidents (pall, unnatural darkness, metalhorrors, fleshbeasts), **Monolith tier activation and destructive/victim-consuming rituals are strictly gated behind explicit observer permissions** (conservative defaults protect the colony from self-inflicted wipe unless authorized).

---

### 2.6 Odyssey-Related Profiles (`CA-G24` – `CA-G26`)

*Runtime prerequisite: Odyssey DLC active (`ModsConfig.IsActive("ludeon.rimworld.odyssey")` / `ModsConfig.OdysseyActive`). Verified against RimWorld Odyssey mechanics (`WorldComponent_GravshipController`, grav engine, gravcores, low-orbit/asteroids, vac suits, Mechhive).*

#### `CA-G24` — Mobile Civilization
- **Primary Purpose**: Construct, power, fuel, maintain, and expand a **gravship-based mobile civilization** capable of landing across planetary tiles and orbital sites.
- **Priorities**: Acquiring/protecting the `GravEngine`, expanding hull structure within current gravship mass/gravcore capacity, securing chemfuel/thruster reserves, recovering `Gravcore`s to expand ship footprint, placing compact shipboard beds/hydroponics/storage/turrets inside the ship hull footprint, and gating actual tile-to-tile liftoff on `Expeditions` + `Relocation` permissions and pre-flight checklist validation (all crew + critical supplies aboard!).

#### `CA-G25` — Space Explorers
- **Primary Purpose**: Master low-orbit, asteroid, space-wreck, and orbital-platform exploration.
- **Priorities**: Researching orbital scanners, thrusters, airtight bulkheads, life-support/oxygen systems, and `VacSuit` / vacuum-rated helmets for every boarding colonist; scanning for crashlanded wrecks, mineral asteroids, and ancient orbital platforms; enforcing **strict vacuum-suit & fuel-return preflight validation** before dispatching any orbital shuttle/gravship mission (`Expeditions` permission required).

#### `CA-G26` — Mechanoid Hunters
- **Primary Purpose**: Build a specialized technological and military force engineered to counter mechanoid waves, defeat summoned/pursuing mech bosses, and prepare for the orbital **Mechhive** endgame assault.
- **Priorities**: EMP weapons/grenades/mortars, uranium/plasteel armor-piercing & blunt melee loadouts, shield belts, smoke launchers (defeating mech turret lock-on), orbital threat/pursuit early-warning readiness (evading pursuing Odyssey mech waves if under-geared, engaging when readiness score exceeds threshold), and staging assault logistics for the orbital Mechhive (`Offensive operations` + `Irreversible endgame events` permissions required for final Mechhive core decision).
