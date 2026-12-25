using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ColonyAutonomy.Adapter;
using ColonyAutonomy.Core.Commands;
using ColonyAutonomy.Core.Primitives;
using ColonyAutonomy.Core.State;

namespace ColonyAutonomy.Simulation2D;

public sealed partial class ColonySettlement2D
{
    public void PopulateSaveDocument(SettlementSaveDocument doc)
    {
        doc.SchemaVersion = SettlementSaveDocument.CurrentSchemaVersion;
        doc.BalanceCatalogVersion = SimulationCatalog.BalanceCatalogVersion;
        doc.TicksPerDay = SimulationCatalog.TicksPerDay;
        doc.SavedUtcUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        doc.Seed = Seed;
        doc.Preset = Preset;
        doc.WorldId = _worldId.Value;
        doc.MapId = _mapId.Value;
        doc.GameTick = _gameTick;
        doc.GenerationValue = _generationValue;
        doc.RngState = _rngState;
        doc.MapWidth = MapWidth;
        doc.MapHeight = MapHeight;
        doc.Terrain = (byte[])_terrain.Clone();

        doc.CookedMeals = CookedMeals;
        doc.RawFoodNutrition = RawFoodPortions;
        doc.MedicineUnits = MedicineUnits;
        doc.WoodStockpile = WoodStockpile;
        doc.StoneStockpile = StoneStockpile;
        doc.ActiveMealBills = ActiveMealBills;
        doc.CiviliansSheltered = CiviliansSheltered;
        doc.DefendersDrafted = DefendersDrafted;
        doc.FoodUrgencyActive = _foodUrgencyActive;
        doc.FoodShortageActive = _foodShortageActive;
        doc.ActiveWorkFocus = ActiveWorkFocus;
        doc.ManualWorkDirective = ManualWorkDirective;

        doc.TotalFiresExtinguished = TotalFiresExtinguished;
        doc.TotalWoundsTended = TotalWoundsTended;
        doc.TotalStructuresBuilt = TotalStructuresBuilt;
        doc.TotalRaidersRepelled = TotalRaidersRepelled;
        doc.TotalResourcesGathered = TotalResourcesGathered;
        doc.TotalColonistDeaths = TotalColonistDeaths;
        doc.TotalAcceptedActions = TotalAcceptedActions;
        doc.TotalRejectedActions = TotalRejectedActions;
        doc.NextEntityId = _nextEntityId;

        doc.InventoryBuckets = _ledger.ExportBuckets();
        doc.ActiveJobs = _jobs.ExportSnapshot();
        doc.UnreachableBackoffs = _jobs.ExportBackoffs(_gameTick);
        doc.NextJobId = _jobs.NextJobId;
        doc.TotalJobsCreated = _jobs.TotalJobsCreated;
        doc.TotalJobsCompleted = _jobs.TotalJobsCompleted;
        doc.TotalJobsCancelled = _jobs.TotalJobsCancelled;
        doc.TotalJobsFailedUnreachable = _jobs.TotalJobsFailedUnreachable;

        doc.Inhabitants = CloneInhabitants(_inhabitants, _navigation.NavVersion);
        doc.Structures = CloneStructures(_structures);
        doc.ResourceNodes = CloneResourceNodes(_resourceNodes);
        doc.Fires = CloneFires(_fires);
        doc.Raiders = CloneRaiders(_raiders);
        doc.ChronicleEntries = _chronicle.ExportSnapshot();
        doc.DurableMilestones = _chronicle.ExportDurableMilestones();
    }

    public void RestoreFromSaveDocument(SettlementSaveDocument doc)
    {
        if (!TryValidateAndRestoreSaveDocument(doc, out _, out string errorDetail))
        {
            throw new InvalidOperationException(errorDetail);
        }
    }

    /// <summary>
    /// Validates a deserialized <see cref="SettlementSaveDocument"/> completely into staged data
    /// BEFORE mutating live simulation state. Cleanly migrates v0.1/v0.2 (<c>SchemaVersion == 1</c>)
    /// saves preserving elapsed in-game days and 32x24 dimensions while rejecting corrupted files fail-closed.
    /// </summary>
    /// <summary>
    /// Shared fail-closed pre-validation of a deserialized save document (used by both save restoration and
    /// menu slot inspection so they never disagree). Runs 100% before mutating any live state.
    /// </summary>
    public static bool ValidateSaveDocumentMetadata(SettlementSaveDocument? doc, out string errorDetail)
    {
        errorDetail = string.Empty;
        if (doc is null)
        {
            errorDetail = "Save document is null.";
            return false;
        }

        if (doc.SchemaVersion != SettlementSaveDocument.CurrentSchemaVersion &&
            doc.SchemaVersion != SettlementSaveDocument.LegacySchemaVersionV1)
        {
            errorDetail = $"Unsupported save schema version {doc.SchemaVersion}.";
            return false;
        }

        bool isLegacyV1 = doc.SchemaVersion == SettlementSaveDocument.LegacySchemaVersionV1;
        long tickScale = isLegacyV1 ? SimulationCatalog.LegacyToCurrentTickScale : 1L;

        if (doc.MapWidth < SimulationCatalog.MinValidMapSize || doc.MapHeight < SimulationCatalog.MinValidMapSize ||
            doc.MapWidth > SimulationCatalog.MaxValidMapSize || doc.MapHeight > SimulationCatalog.MaxValidMapSize)
        {
            errorDetail = $"Invalid map dimensions {doc.MapWidth}x{doc.MapHeight}.";
            return false;
        }

        if (doc.Terrain is null || doc.Terrain.Length != doc.MapWidth * doc.MapHeight)
        {
            errorDetail = "Corrupted or mismatched terrain payload length.";
            return false;
        }

        for (int i = 0; i < doc.Terrain.Length; i++)
        {
            if (!Enum.IsDefined(typeof(TerrainKind), doc.Terrain[i]))
            {
                errorDetail = $"Invalid TerrainKind enum value {doc.Terrain[i]} at tile {i}.";
                return false;
            }
        }

        if (doc.GameTick < 0 || doc.GameTick > (long.MaxValue / tickScale) ||
            doc.CookedMeals < 0 || doc.MedicineUnits < 0 ||
            doc.WoodStockpile < 0 || doc.StoneStockpile < 0 ||
            !float.IsFinite(doc.RawFoodNutrition) || doc.RawFoodNutrition < 0.0f)
        {
            errorDetail = "Negative, overflowing, or non-finite resource/tick values in save document.";
            return false;
        }

        if (!Enum.IsDefined(typeof(SettlementPreset), doc.Preset) ||
            !Enum.IsDefined(typeof(SimulationSpeed), doc.Speed) ||
            !Enum.IsDefined(typeof(WorkFocusTarget), doc.ActiveWorkFocus) ||
            !Enum.IsDefined(typeof(WorkDirectiveOverride), doc.ManualWorkDirective))
        {
            errorDetail = "Undefined top-level enum value in save document.";
            return false;
        }

        if (doc.Inhabitants is null || doc.Structures is null || doc.ResourceNodes is null ||
            doc.Fires is null || doc.Raiders is null)
        {
            errorDetail = "Missing required entity lists in save document.";
            return false;
        }

        var livingPawnIds = new HashSet<int>();
        var pawnIds = new HashSet<int>();
        for (int i = 0; i < doc.Inhabitants.Count; i++)
        {
            Inhabitant2D p = doc.Inhabitants[i];
            if (p is null || p.PawnId <= 0 || !pawnIds.Add(p.PawnId))
            {
                errorDetail = $"Invalid or duplicate PawnId at index {i}.";
                return false;
            }

            if (p.IsLiving) livingPawnIds.Add(p.PawnId);

            if (!Enum.IsDefined(typeof(InhabitantActivity), p.Activity) ||
                !Enum.IsDefined(typeof(InhabitantManualOrder), p.ManualOrder) ||
                !Enum.IsDefined(typeof(CargoKind), p.CarriedCargo) ||
                !Enum.IsDefined(typeof(PioneerTrait), p.TraitPrimary) ||
                !Enum.IsDefined(typeof(PioneerTrait), p.TraitSecondary) ||
                !Enum.IsDefined(typeof(CauseOfDeath), p.DeathCause) ||
                !Enum.IsDefined(typeof(JobKind), p.CurrentJobKind))
            {
                errorDetail = $"Undefined inhabitant enum value for PawnId {p.PawnId}.";
                return false;
            }

            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.TargetX) || !float.IsFinite(p.TargetY) ||
                !float.IsFinite(p.FacingX) || !float.IsFinite(p.FacingY) || !float.IsFinite(p.TaskProgress) ||
                !float.IsFinite(p.CurrentJobScore) || !float.IsFinite(p.Health) || !float.IsFinite(p.Hunger) ||
                !float.IsFinite(p.Energy) || !float.IsFinite(p.Mood) || !float.IsFinite(p.Social) ||
                p.X < 0f || p.Y < 0f || p.X > doc.MapWidth || p.Y > doc.MapHeight ||
                p.Health < 0f || p.Hunger < 0f || p.Energy < 0f || p.Mood < 0f || p.Social < 0f ||
                p.TicksWithoutFood < 0 || p.PathCursor < 0 || p.CarriedAmount < 0 ||
                (p.CarriedCargo == CargoKind.None && p.CarriedAmount > 0))
            {
                errorDetail = $"Corrupted coordinates or metrics for PawnId {p.PawnId}.";
                return false;
            }

            if (p.Skills is not null &&
                (!float.IsFinite(p.Skills.GatheringXp) || !float.IsFinite(p.Skills.FarmingXp) ||
                 !float.IsFinite(p.Skills.CookingXp) || !float.IsFinite(p.Skills.ConstructionXp) ||
                 !float.IsFinite(p.Skills.MedicalXp) || !float.IsFinite(p.Skills.DefenseXp) ||
                 p.Skills.Gathering < 0 || p.Skills.Farming < 0 || p.Skills.Cooking < 0 ||
                 p.Skills.Construction < 0 || p.Skills.Medical < 0 || p.Skills.Defense < 0))
            {
                errorDetail = $"Corrupted skills for PawnId {p.PawnId}.";
                return false;
            }

            if (p.PersonalHistory is not null)
            {
                for (int h = 0; h < p.PersonalHistory.Count; h++)
                {
                    if (p.PersonalHistory[h] is null || p.PersonalHistory[h].GameTick < 0)
                    {
                        errorDetail = $"Corrupted PersonalHistory entry for PawnId {p.PawnId}.";
                        return false;
                    }
                }
            }
        }

        var entityIds = new HashSet<int>();
        for (int i = 0; i < doc.Structures.Count; i++)
        {
            Structure2D s = doc.Structures[i];
            if (s is null || s.Id <= 0 || !entityIds.Add(s.Id) || !Enum.IsDefined(typeof(StructureKind), s.Kind) ||
                s.TileX < 0 || s.TileY < 0 || s.TileX >= doc.MapWidth || s.TileY >= doc.MapHeight ||
                !float.IsFinite(s.BuildProgress) || !float.IsFinite(s.GrowthProgress) || !float.IsFinite(s.Integrity) ||
                s.RequiredWood < 0 || s.RequiredStone < 0 || s.ReservedWood < 0 || s.ReservedStone < 0 ||
                s.DeliveredWood < 0 || s.DeliveredStone < 0)
            {
                errorDetail = $"Corrupted or duplicate Structure2D at index {i}.";
                return false;
            }
        }

        for (int i = 0; i < doc.ResourceNodes.Count; i++)
        {
            ResourceNode2D n = doc.ResourceNodes[i];
            if (n is null || n.Id <= 0 || !entityIds.Add(n.Id) || !Enum.IsDefined(typeof(ResourceNodeKind), n.Kind) ||
                n.TileX < 0 || n.TileY < 0 || n.TileX >= doc.MapWidth || n.TileY >= doc.MapHeight ||
                n.RemainingYield < 0 || n.MaxYield < 0)
            {
                errorDetail = $"Corrupted or duplicate ResourceNode2D at index {i}.";
                return false;
            }
        }

        for (int i = 0; i < doc.Fires.Count; i++)
        {
            FireHazard2D f = doc.Fires[i];
            if (f is null || f.Id <= 0 || !entityIds.Add(f.Id) ||
                f.TileX < 0 || f.TileY < 0 || f.TileX >= doc.MapWidth || f.TileY >= doc.MapHeight ||
                !float.IsFinite(f.Intensity) || f.Intensity < 0f)
            {
                errorDetail = $"Corrupted FireHazard2D at index {i}.";
                return false;
            }
        }

        for (int i = 0; i < doc.Raiders.Count; i++)
        {
            Raider2D r = doc.Raiders[i];
            if (r is null || r.Id <= 0 || !entityIds.Add(r.Id) ||
                !float.IsFinite(r.X) || !float.IsFinite(r.Y) || !float.IsFinite(r.TargetX) || !float.IsFinite(r.TargetY) ||
                !float.IsFinite(r.Health) || r.Health < 0f ||
                r.X < 0f || r.Y < 0f || r.X > doc.MapWidth || r.Y > doc.MapHeight)
            {
                errorDetail = $"Corrupted Raider2D at index {i}.";
                return false;
            }
        }

        if (!isLegacyV1)
        {
            if (doc.InventoryBuckets is null)
            {
                errorDetail = "Missing InventoryBuckets in v2 save document.";
                return false;
            }

            var probeLedger = new InventoryLedger();
            if (!probeLedger.TryRestoreBuckets(doc.InventoryBuckets, out errorDetail))
            {
                return false;
            }

            if (doc.ActiveJobs is not null)
            {
                var seenJobIds = new HashSet<int>();
                var seenJobPawns = new HashSet<int>();
                for (int i = 0; i < doc.ActiveJobs.Count; i++)
                {
                    ActiveJob2D j = doc.ActiveJobs[i];
                    if (j is null || j.JobId <= 0 || !seenJobIds.Add(j.JobId) ||
                        !livingPawnIds.Contains(j.PawnId) || !seenJobPawns.Add(j.PawnId) ||
                        !Enum.IsDefined(typeof(JobKind), j.Kind) ||
                        !Enum.IsDefined(typeof(JobLifecycleState), j.State) ||
                        !Enum.IsDefined(typeof(JobReservationSlotKind), j.SlotKind) ||
                        !Enum.IsDefined(typeof(ResourceKind), j.ReservedResourceKind) ||
                        j.TargetTileX < 0 || j.TargetTileY < 0 || j.TargetTileX >= doc.MapWidth || j.TargetTileY >= doc.MapHeight ||
                        j.RequiredWorkTicks <= 0 || j.CompletedWorkTicks < 0 || j.ReservedResourceAmount < 0)
                    {
                        errorDetail = $"Corrupted or inconsistent ActiveJob2D at index {i}.";
                        return false;
                    }
                }
            }

            if (doc.UnreachableBackoffs is not null)
            {
                for (int i = 0; i < doc.UnreachableBackoffs.Count; i++)
                {
                    UnreachableBackoffSaveDto b = doc.UnreachableBackoffs[i];
                    if (b is null || b.PawnId <= 0 || b.TargetEntityId < 0 || b.UntilTick < 0)
                    {
                        errorDetail = $"Corrupted UnreachableBackoff at index {i}.";
                        return false;
                    }
                }
            }
        }

        if (!ValidateChronicleList(doc.ChronicleEntries, tickScale, out errorDetail) ||
            !ValidateChronicleList(doc.DurableMilestones, tickScale, out errorDetail))
        {
            return false;
        }

        return true;
    }

    private static bool ValidateChronicleList(IReadOnlyList<ChronicleEntry>? list, long tickScale, out string errorDetail)
    {
        errorDetail = string.Empty;
        if (list is null) return true;
        for (int i = 0; i < list.Count; i++)
        {
            ChronicleEntry e = list[i];
            if (e is null || e.GameTick < 0 || e.GameTick > (long.MaxValue / tickScale) ||
                !Enum.IsDefined(typeof(ChroniclePriority), e.Priority) ||
                !Enum.IsDefined(typeof(ChronicleEventKind), e.Kind) ||
                !Enum.IsDefined(typeof(InspectionTargetKind), e.FocusKind) ||
                !float.IsFinite(e.FocusX) || !float.IsFinite(e.FocusY))
            {
                errorDetail = $"Corrupted ChronicleEntry at index {i}.";
                return false;
            }
        }

        return true;
    }

    public bool TryValidateAndRestoreSaveDocument(
        SettlementSaveDocument? doc,
        out bool migratedFromV1,
        out string errorDetail)
    {
        migratedFromV1 = false;
        if (!ValidateSaveDocumentMetadata(doc, out errorDetail))
        {
            return false;
        }

        bool isLegacyV1 = doc!.SchemaVersion == SettlementSaveDocument.LegacySchemaVersionV1;
        migratedFromV1 = isLegacyV1;
        long tickScale = isLegacyV1 ? SimulationCatalog.LegacyToCurrentTickScale : 1L;
        long scaledGameTick = checked(doc.GameTick * tickScale);

        // Pre-compute max existing entity ID so _nextEntityId can NEVER collide even on omitted/low values
        int maxEntityId = 0;
        for (int i = 0; i < doc.Structures.Count; i++) if (doc.Structures[i].Id > maxEntityId) maxEntityId = doc.Structures[i].Id;
        for (int i = 0; i < doc.ResourceNodes.Count; i++) if (doc.ResourceNodes[i].Id > maxEntityId) maxEntityId = doc.ResourceNodes[i].Id;
        for (int i = 0; i < doc.Fires.Count; i++) if (doc.Fires[i].Id > maxEntityId) maxEntityId = doc.Fires[i].Id;
        for (int i = 0; i < doc.Raiders.Count; i++) if (doc.Raiders[i].Id > maxEntityId) maxEntityId = doc.Raiders[i].Id;

        var stagedLedger = new InventoryLedger();
        if (!isLegacyV1 && doc.InventoryBuckets is not null)
        {
            if (!stagedLedger.TryRestoreBuckets(doc.InventoryBuckets, out errorDetail))
            {
                return false;
            }
        }

        // ---- 100% Validation succeeded: commit cleanly to live world state ----
        Seed = doc.Seed;
        Preset = doc.Preset;
        _worldId = new WorldId(doc.WorldId == 0UL ? 88000UL + (ulong)(uint)doc.Seed : doc.WorldId);
        _mapId = new MapId(doc.MapId == 0U ? 1U : doc.MapId);
        _gameTick = scaledGameTick;
        _generationValue = doc.GenerationValue;
        _rngState = doc.RngState != 0U ? doc.RngState : unchecked((uint)(doc.Seed == 0 ? 20261225 : doc.Seed));
        MapWidth = doc.MapWidth;
        MapHeight = doc.MapHeight;
        _terrain = (byte[])doc.Terrain.Clone();

        ActiveMealBills = Math.Max(0, doc.ActiveMealBills);
        CiviliansSheltered = doc.CiviliansSheltered;
        DefendersDrafted = doc.DefendersDrafted;
        _foodUrgencyActive = doc.FoodUrgencyActive;
        _foodShortageActive = doc.FoodShortageActive;
        ActiveWorkFocus = doc.ActiveWorkFocus;
        ManualWorkDirective = doc.ManualWorkDirective;
        TotalFiresExtinguished = Math.Max(0, doc.TotalFiresExtinguished);
        TotalWoundsTended = Math.Max(0, doc.TotalWoundsTended);
        TotalStructuresBuilt = Math.Max(0, doc.TotalStructuresBuilt);
        TotalRaidersRepelled = Math.Max(0, doc.TotalRaidersRepelled);
        TotalResourcesGathered = Math.Max(0, doc.TotalResourcesGathered);
        TotalColonistDeaths = Math.Max(0, doc.TotalColonistDeaths);
        TotalAcceptedActions = isLegacyV1 ? 0 : Math.Max(0, doc.TotalAcceptedActions);
        TotalRejectedActions = isLegacyV1 ? 0 : Math.Max(0, doc.TotalRejectedActions);
        _nextEntityId = Math.Max(Math.Max(1, doc.NextEntityId), maxEntityId + 1);

        _inhabitants.Clear();
        _inhabitants.AddRange(CloneInhabitants(doc.Inhabitants, currentNavVersion: -1));
        _structures.Clear();
        _structures.AddRange(CloneStructures(doc.Structures));
        _resourceNodes.Clear();
        _resourceNodes.AddRange(CloneResourceNodes(doc.ResourceNodes));
        _fires.Clear();
        _fires.AddRange(CloneFires(doc.Fires));
        _raiders.Clear();
        _raiders.AddRange(CloneRaiders(doc.Raiders));
        Array.Clear(_floatingCues, 0, _floatingCues.Length);

        RebuildNavigationGrid();

        if (isLegacyV1)
        {
            // Cleanly migrate v0.1/v0.2 inhabitants, blueprints, carried cargo, and skills into v2 invariants
            _jobs.Clear();
            int extraWood = 0, extraStone = 0, extraRaw = 0, extraCooked = 0;
            for (int i = 0; i < _inhabitants.Count; i++)
            {
                Inhabitant2D p = _inhabitants[i];
                BackfillLegacyPioneerMetadata(p, i, isLegacyV1: true);
                if (p.IsLiving)
                {
                    GridTile safe = _navigation.FindNearestWalkableTile(p.X, p.Y);
                    if (!_navigation.IsWalkable((int)MathF.Floor(p.X), (int)MathF.Floor(p.Y)))
                    {
                        p.X = safe.X + 0.5f;
                        p.Y = safe.Y + 0.5f;
                    }
                }

                // Fold legacy carried cargo cleanly into ledger Carried bucket so conservation holds
                if (p.IsLiving && p.CarriedCargo != CargoKind.None && p.CarriedAmount > 0)
                {
                    switch (p.CarriedCargo)
                    {
                        case CargoKind.Wood: extraWood += p.CarriedAmount; break;
                        case CargoKind.Stone: extraStone += p.CarriedAmount; break;
                        case CargoKind.RawFood: extraRaw += p.CarriedAmount; break;
                        case CargoKind.CookedMeal: extraCooked += p.CarriedAmount; break;
                    }
                }
                else
                {
                    p.CarriedCargo = CargoKind.None;
                    p.CarriedAmount = 0;
                }

                p.ActiveJobId = -1;
                p.CurrentJobKind = JobKind.None;
                p.ActivePath.Clear();
                p.PathCursor = 0;
                p.PathNeedsReplan = false;
            }

            // Legacy blueprints already paid materials up front; mark them delivered into InProgress cleanly
            int legacyBpWood = 0, legacyBpStone = 0;
            for (int i = 0; i < _structures.Count; i++)
            {
                Structure2D s = _structures[i];
                if (s.Kind == StructureKind.CropPlot) s.IsSown = true;
                if (s.IsBlueprint)
                {
                    SimulationCatalog.StructureSpec spec = SimulationCatalog.GetStructureSpec(s.Kind);
                    s.RequiredWood = spec.WoodCost;
                    s.RequiredStone = spec.StoneCost;
                    s.ReservedWood = 0;
                    s.ReservedStone = 0;
                    s.DeliveredWood = spec.WoodCost;
                    s.DeliveredStone = spec.StoneCost;
                    legacyBpWood += spec.WoodCost;
                    legacyBpStone += spec.StoneCost;
                }
            }

            _ledger.Reset(
                wood: doc.WoodStockpile,
                stone: doc.StoneStockpile,
                rawFood: Math.Max(0, (int)MathF.Round(doc.RawFoodNutrition)),
                cookedMeals: doc.CookedMeals,
                medicine: doc.MedicineUnits,
                gameTick: _gameTick);
            if (extraWood > 0) _ledger.ProduceToCarry(ResourceKind.Wood, extraWood, _gameTick, -1, "migrate_v1_carry");
            if (extraStone > 0) _ledger.ProduceToCarry(ResourceKind.Stone, extraStone, _gameTick, -1, "migrate_v1_carry");
            if (extraRaw > 0) _ledger.ProduceToCarry(ResourceKind.RawFood, extraRaw, _gameTick, -1, "migrate_v1_carry");
            if (extraCooked > 0) _ledger.ProduceToCarry(ResourceKind.CookedMeal, extraCooked, _gameTick, -1, "migrate_v1_carry");
            if (legacyBpWood > 0)
            {
                _ledger.ProduceToCarry(ResourceKind.Wood, legacyBpWood, _gameTick, -1, "migrate_v1_bp");
                _ledger.TryDeliverCarryToInProgress(ResourceKind.Wood, legacyBpWood, _gameTick, -1, "migrate_v1_bp");
            }

            if (legacyBpStone > 0)
            {
                _ledger.ProduceToCarry(ResourceKind.Stone, legacyBpStone, _gameTick, -1, "migrate_v1_bp");
                _ledger.TryDeliverCarryToInProgress(ResourceKind.Stone, legacyBpStone, _gameTick, -1, "migrate_v1_bp");
            }
        }
        else
        {
            _ledger.TryRestoreBuckets(stagedLedger.ExportBuckets(), out _);
            _jobs.RestoreSnapshot(
                doc.ActiveJobs,
                doc.UnreachableBackoffs,
                doc.NextJobId,
                doc.TotalJobsCreated,
                doc.TotalJobsCompleted,
                doc.TotalJobsCancelled,
                doc.TotalJobsFailedUnreachable);

            // Preserve exact PathNeedsReplan semantics instead of blindly overwriting NavVersion!
            for (int i = 0; i < _inhabitants.Count; i++)
            {
                Inhabitant2D p = _inhabitants[i];
                if (p.ActivePath.Count > 0)
                {
                    p.PathNavVersion = p.PathNeedsReplan ? -1 : _navigation.NavVersion;
                }
            }
        }

        _rosterScratch = new PawnObservationSample[_inhabitants.Count];
        SyncRosterScratch();
        PrimeObserverFullCycle(Math.Max(16, _rosterScratch.Length));
        _chronicle.RestoreSnapshot(doc.ChronicleEntries, doc.DurableMilestones, tickScaleFactor: tickScale);

        if (isLegacyV1)
        {
            _chronicle.Record(
                _gameTick,
                ChroniclePriority.Milestone,
                ChronicleEventKind.SaveMigrated,
                "CA.Chron.MigratedV1",
                paramA: SettlementSaveDocument.LegacySchemaVersionV1,
                paramB: SettlementSaveDocument.CurrentSchemaVersion,
                focusX: SettlementCenterX,
                focusY: SettlementCenterY,
                cooldownTicks: 0L);
        }

        TerrainLayoutVersion++;
        return true;
    }

    /// <summary>
    /// Computes a canonical SHA-256 hex digest of deterministic simulation state (excluding live wall-clock
    /// telemetry and adapter SessionNonce, which intentionally advance monotonically on every reload).
    /// </summary>
    public string ComputeDeterministicStateDigest()
    {
        var sb = new StringBuilder(4096);
        sb.Append(CultureInfo.InvariantCulture,
            $"v2|seed={Seed}|preset={(byte)Preset}|tick={_gameTick}|rng={_rngState}|w={MapWidth}|h={MapHeight}|focus={(byte)ActiveWorkFocus}|dir={(byte)ManualWorkDirective}|bills={ActiveMealBills}|sh={CiviliansSheltered}|dr={DefendersDrafted}|fu={_foodUrgencyActive}|fs={_foodShortageActive}|nextE={_nextEntityId}|nextJ={_jobs.NextJobId}|built={TotalStructuresBuilt}|gath={TotalResourcesGathered}|dead={TotalColonistDeaths}|firesOut={TotalFiresExtinguished}|tended={TotalWoundsTended}|repel={TotalRaidersRepelled}\n");

        sb.Append("T:");
        for (int i = 0; i < _terrain.Length; i++) sb.Append(_terrain[i]);
        sb.Append('\n');

        for (int r = 0; r < InventoryLedger.ResourceCount; r++)
        {
            ResourceBucketState b = _ledger.GetBucket((ResourceKind)r);
            sb.Append(CultureInfo.InvariantCulture,
                $"B{r}:{b.Available},{b.Reserved},{b.Carried},{b.InProgress},{b.TotalProduced},{b.TotalConsumed},{b.TotalSpoiledOrLost}\n");
        }

        for (int i = 0; i < _inhabitants.Count; i++)
        {
            Inhabitant2D p = _inhabitants[i];
            sb.Append(CultureInfo.InvariantCulture,
                $"P:{p.PawnId}|{p.IsLiving}|{(byte)p.DeathCause}|{p.X:R}|{p.Y:R}|{p.Health:R}|{p.Hunger:R}|{p.Energy:R}|{p.Mood:R}|{p.Social:R}|{p.TicksWithoutFood}|{(byte)p.Activity}|{(byte)p.ManualOrder}|{(byte)p.CarriedCargo}|{p.CarriedAmount}|{p.ActiveJobId}|{(byte)p.CurrentJobKind}|{p.LastCompletedJobCategory}|{p.Skills.Gathering},{p.Skills.Farming},{p.Skills.Cooking},{p.Skills.Construction},{p.Skills.Medical},{p.Skills.Defense}|{p.PathCursor}/{p.ActivePath.Count}\n");
        }

        for (int i = 0; i < _structures.Count; i++)
        {
            Structure2D s = _structures[i];
            sb.Append(CultureInfo.InvariantCulture,
                $"S:{s.Id}|{(byte)s.Kind}|{s.TileX},{s.TileY}|{s.IsBlueprint}|{s.IsSown}|{s.IsTendedThisCycle}|{s.BuildProgress:R}|{s.GrowthProgress:R}|{s.Integrity:R}|{s.ReservedWood},{s.ReservedStone},{s.DeliveredWood},{s.DeliveredStone}\n");
        }

        for (int i = 0; i < _resourceNodes.Count; i++)
        {
            ResourceNode2D n = _resourceNodes[i];
            sb.Append(CultureInfo.InvariantCulture,
                $"N:{n.Id}|{(byte)n.Kind}|{n.TileX},{n.TileY}|{n.RemainingYield}/{n.MaxYield}|{n.DepletedAtTick}\n");
        }

        for (int i = 0; i < _jobs.ActiveJobs.Count; i++)
        {
            ActiveJob2D j = _jobs.ActiveJobs[i];
            sb.Append(CultureInfo.InvariantCulture,
                $"J:{j.JobId}|{j.PawnId}|{(byte)j.Kind}|{(byte)j.State}|{j.TargetEntityId}|{j.TargetTileX},{j.TargetTileY}|{j.CompletedWorkTicks}/{j.RequiredWorkTicks}|{j.HasResourceReservation}|{(byte)j.ReservedResourceKind}|{j.ReservedResourceAmount}|{j.ReservedMovedToInProgress}\n");
        }

        for (int i = 0; i < _fires.Count; i++)
        {
            FireHazard2D f = _fires[i];
            sb.Append(CultureInfo.InvariantCulture, $"F:{f.Id}|{f.TileX},{f.TileY}|{f.Intensity:R}|{f.AgeTicks}\n");
        }

        for (int i = 0; i < _raiders.Count; i++)
        {
            Raider2D r = _raiders[i];
            sb.Append(CultureInfo.InvariantCulture, $"R:{r.Id}|{r.X:R},{r.Y:R}|{r.Health:R}\n");
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void BackfillLegacyPioneerMetadata(Inhabitant2D p, int index, bool isLegacyV1)
    {
        SimulationCatalog.PioneerArchetypeSpec arch = SimulationCatalog.StarterSixArchetypes[index % SimulationCatalog.StarterSixArchetypes.Length];
        if (string.IsNullOrWhiteSpace(p.RoleTitleKey) || isLegacyV1)
        {
            p.RoleTitleKey = arch.RoleTitleKey;
        }

        if (isLegacyV1)
        {
            p.IsFemale = index < SimulationCatalog.StarterSixArchetypes.Length
                ? arch.IsFemale
                : SimulationCatalog.ExtendedPioneerNames[(index - SimulationCatalog.StarterSixArchetypes.Length) % SimulationCatalog.ExtendedPioneerNames.Length].IsFemale;
        }

        if (p.TraitPrimary == PioneerTrait.None)
        {
            p.TraitPrimary = arch.TraitPrimary;
            p.TraitSecondary = arch.TraitSecondary;
        }

        if (isLegacyV1 || p.Skills is null)
        {
            p.Skills = new PioneerSkills
            {
                Gathering = arch.GatheringSkill,
                Farming = p.CanGrow ? Math.Max(6, arch.FarmingSkill) : arch.FarmingSkill,
                Cooking = p.CanCook ? Math.Max(6, arch.CookingSkill) : arch.CookingSkill,
                Construction = p.CanConstruct ? Math.Max(6, arch.ConstructionSkill) : arch.ConstructionSkill,
                Medical = p.CanDoctor ? Math.Max(6, arch.MedicalSkill) : arch.MedicalSkill,
                Defense = p.CanFight ? Math.Max(5, arch.DefenseSkill) : arch.DefenseSkill,
            };
        }

        if (p.Social <= 0.0f) p.Social = 0.78f;
    }

    private static List<Inhabitant2D> CloneInhabitants(List<Inhabitant2D> src, int currentNavVersion)
    {
        var list = new List<Inhabitant2D>(src.Count);
        for (int i = 0; i < src.Count; i++)
        {
            Inhabitant2D p = src[i];
            var pathCopy = new List<GridTile>(p.ActivePath?.Count ?? 0);
            if (p.ActivePath is not null) pathCopy.AddRange(p.ActivePath);

            var historyCopy = new List<PersonalHistoryEntry>(p.PersonalHistory?.Count ?? 0);
            if (p.PersonalHistory is not null)
            {
                for (int h = 0; h < p.PersonalHistory.Count; h++)
                {
                    if (p.PersonalHistory[h] is not null) historyCopy.Add(p.PersonalHistory[h].Clone());
                }
            }

            bool needsReplan = p.PathNeedsReplan ||
                               (currentNavVersion >= 0 && pathCopy.Count > 0 && p.PathNavVersion != currentNavVersion);

            list.Add(new Inhabitant2D
            {
                PawnId = p.PawnId,
                NameKey = p.NameKey,
                DisplayNameEn = p.DisplayNameEn,
                DisplayNameRu = p.DisplayNameRu,
                IsFemale = p.IsFemale,
                RoleTitleKey = p.RoleTitleKey,
                RoleColorIndex = p.RoleColorIndex,
                X = p.X,
                Y = p.Y,
                TargetX = p.TargetX,
                TargetY = p.TargetY,
                FacingX = p.FacingX,
                FacingY = p.FacingY,
                IsLiving = p.IsLiving,
                DeathCause = p.DeathCause,
                DeathTick = p.DeathTick,
                IsBleedingCritically = p.IsBleedingCritically,
                NeedsMedicalTending = p.NeedsMedicalTending,
                CanDoctor = p.CanDoctor,
                CanCook = p.CanCook,
                CanConstruct = p.CanConstruct,
                CanGrow = p.CanGrow,
                CanFight = p.CanFight,
                Skills = p.Skills?.Clone() ?? new PioneerSkills(),
                TraitPrimary = p.TraitPrimary,
                TraitSecondary = p.TraitSecondary,
                Health = p.Health,
                Hunger = p.Hunger,
                Energy = p.Energy,
                Mood = p.Mood,
                Social = p.Social,
                TicksWithoutFood = p.TicksWithoutFood,
                Activity = p.Activity,
                ManualOrder = p.ManualOrder,
                CarriedCargo = p.CarriedCargo,
                CarriedAmount = p.CarriedAmount,
                AssignedEntityId = p.AssignedEntityId,
                TaskProgress = p.TaskProgress,
                ActiveJobId = p.ActiveJobId,
                CurrentJobKind = p.CurrentJobKind,
                LastCompletedJobCategory = p.LastCompletedJobCategory,
                CurrentJobScore = p.CurrentJobScore,
                SelectionReasonKey = p.SelectionReasonKey,
                SocialPartnerPawnId = p.SocialPartnerPawnId,
                ActivePath = pathCopy,
                PathCursor = p.PathCursor,
                PathNavVersion = p.PathNavVersion,
                PathNeedsReplan = needsReplan,
                PersonalHistory = historyCopy,
            });
        }

        return list;
    }

    private static List<Structure2D> CloneStructures(List<Structure2D> src)
    {
        var list = new List<Structure2D>(src.Count);
        for (int i = 0; i < src.Count; i++)
        {
            Structure2D s = src[i];
            list.Add(new Structure2D
            {
                Id = s.Id,
                Kind = s.Kind,
                TileX = s.TileX,
                TileY = s.TileY,
                IsBlueprint = s.IsBlueprint,
                BuildProgress = s.BuildProgress,
                Integrity = s.Integrity,
                GrowthProgress = s.GrowthProgress,
                IsSown = s.IsSown,
                IsTendedThisCycle = s.IsTendedThisCycle,
                RequiredWood = s.RequiredWood,
                RequiredStone = s.RequiredStone,
                ReservedWood = s.ReservedWood,
                ReservedStone = s.ReservedStone,
                DeliveredWood = s.DeliveredWood,
                DeliveredStone = s.DeliveredStone,
            });
        }

        return list;
    }

    private static List<ResourceNode2D> CloneResourceNodes(List<ResourceNode2D> src)
    {
        var list = new List<ResourceNode2D>(src.Count);
        for (int i = 0; i < src.Count; i++)
        {
            ResourceNode2D n = src[i];
            list.Add(new ResourceNode2D
            {
                Id = n.Id,
                Kind = n.Kind,
                TileX = n.TileX,
                TileY = n.TileY,
                RemainingYield = n.RemainingYield,
                MaxYield = n.MaxYield,
                DepletedAtTick = n.DepletedAtTick,
                RegrowthProgress = n.RegrowthProgress,
            });
        }

        return list;
    }

    private static List<FireHazard2D> CloneFires(List<FireHazard2D> src)
    {
        var list = new List<FireHazard2D>(src.Count);
        for (int i = 0; i < src.Count; i++)
        {
            FireHazard2D f = src[i];
            list.Add(new FireHazard2D { Id = f.Id, TileX = f.TileX, TileY = f.TileY, Intensity = f.Intensity, AgeTicks = f.AgeTicks });
        }

        return list;
    }

    private static List<Raider2D> CloneRaiders(List<Raider2D> src)
    {
        var list = new List<Raider2D>(src.Count);
        for (int i = 0; i < src.Count; i++)
        {
            Raider2D r = src[i];
            list.Add(new Raider2D { Id = r.Id, X = r.X, Y = r.Y, Health = r.Health, TargetX = r.TargetX, TargetY = r.TargetY });
        }

        return list;
    }
}
