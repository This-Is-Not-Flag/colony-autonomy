using System;
using System.Collections.Generic;

namespace ColonyAutonomy.Simulation2D;

public enum ResourceKind : byte
{
    Wood = 0,
    Stone = 1,
    RawFood = 2,
    CookedMeal = 3,
    Medicine = 4,
}

public enum LedgerOperationKind : byte
{
    Initialize = 0,
    ProduceToCarry = 1,
    ProduceToAvailable = 2,
    DeliverCarryToAvailable = 3,
    ReserveFromAvailable = 4,
    ReleaseReservationToAvailable = 5,
    MoveReservedToCarry = 6,
    ReturnCarryToReserved = 7,
    DeliverCarryToInProgress = 8,
    MoveReservedToInProgress = 9,
    ReleaseInProgressToAvailable = 10,
    ConsumeInProgress = 11,
    ConsumeFromAvailable = 12,
    ConsumeFromReserved = 13,
    SpoilOrLoseCarried = 14,
    ExternalAdjustment = 15,
}

public readonly record struct LedgerDeltaRecord(
    long GameTick,
    ResourceKind Resource,
    LedgerOperationKind Operation,
    int Amount,
    int EntityId,
    string ReasonCode);

public sealed class ResourceBucketState
{
    public ResourceKind Kind { get; set; }
    public int InitialAmount { get; set; }
    public int Available { get; set; }
    public int Reserved { get; set; }
    public int Carried { get; set; }
    public int InProgress { get; set; }
    public int TotalProduced { get; set; }
    public int TotalConsumed { get; set; }
    public int TotalSpoiledOrLost { get; set; }

    public int TotalOnHand => Available + Reserved + Carried + InProgress;
    public int ExpectedConservedTotal => InitialAmount + TotalProduced - TotalConsumed - TotalSpoiledOrLost;

    public bool IsConserved =>
        Available >= 0 &&
        Reserved >= 0 &&
        Carried >= 0 &&
        InProgress >= 0 &&
        TotalOnHand == ExpectedConservedTotal;

    public ResourceBucketState Clone() => new()
    {
        Kind = Kind,
        InitialAmount = InitialAmount,
        Available = Available,
        Reserved = Reserved,
        Carried = Carried,
        InProgress = InProgress,
        TotalProduced = TotalProduced,
        TotalConsumed = TotalConsumed,
        TotalSpoiledOrLost = TotalSpoiledOrLost,
    };
}

/// <summary>
/// Discrete integer portion/material inventory ledger enforcing strict conservation across
/// <c>Available</c>, <c>Reserved</c>, <c>Carried</c>, and <c>InProgress</c> buckets without double counting.
/// </summary>
public sealed class InventoryLedger
{
    public const int ResourceCount = 5;
    public const int DeltaHistoryCapacity = 128;

    private readonly ResourceBucketState[] _buckets = new ResourceBucketState[ResourceCount];
    private readonly LedgerDeltaRecord[] _deltaRing = new LedgerDeltaRecord[DeltaHistoryCapacity];
    private int _deltaCursor;
    private int _deltaCount;

    public InventoryLedger()
    {
        for (int i = 0; i < ResourceCount; i++)
        {
            _buckets[i] = new ResourceBucketState { Kind = (ResourceKind)i };
        }
    }

    public ResourceBucketState GetBucket(ResourceKind kind) => _buckets[(int)kind];
    public int GetAvailable(ResourceKind kind) => _buckets[(int)kind].Available;
    public int GetReserved(ResourceKind kind) => _buckets[(int)kind].Reserved;
    public int GetCarried(ResourceKind kind) => _buckets[(int)kind].Carried;
    public int GetInProgress(ResourceKind kind) => _buckets[(int)kind].InProgress;
    public int GetTotalOnHand(ResourceKind kind) => _buckets[(int)kind].TotalOnHand;
    public int DeltaRecordCount => _deltaCount;

    public void Reset(int wood, int stone, int rawFood, int cookedMeals, int medicine, long gameTick = 0L)
    {
        SetInitialBucket(ResourceKind.Wood, Math.Max(0, wood), gameTick);
        SetInitialBucket(ResourceKind.Stone, Math.Max(0, stone), gameTick);
        SetInitialBucket(ResourceKind.RawFood, Math.Max(0, rawFood), gameTick);
        SetInitialBucket(ResourceKind.CookedMeal, Math.Max(0, cookedMeals), gameTick);
        SetInitialBucket(ResourceKind.Medicine, Math.Max(0, medicine), gameTick);
        _deltaCursor = 0;
        _deltaCount = 0;
    }

    private void SetInitialBucket(ResourceKind kind, int amount, long gameTick)
    {
        ResourceBucketState b = _buckets[(int)kind];
        b.Kind = kind;
        b.InitialAmount = amount;
        b.Available = amount;
        b.Reserved = 0;
        b.Carried = 0;
        b.InProgress = 0;
        b.TotalProduced = 0;
        b.TotalConsumed = 0;
        b.TotalSpoiledOrLost = 0;
        RecordDelta(gameTick, kind, LedgerOperationKind.Initialize, amount, -1, "init");
    }

    public void ProduceToCarry(ResourceKind kind, int amount, long gameTick, int pawnId, string reason)
    {
        if (amount <= 0) return;
        ResourceBucketState b = _buckets[(int)kind];
        b.Carried += amount;
        b.TotalProduced += amount;
        RecordDelta(gameTick, kind, LedgerOperationKind.ProduceToCarry, amount, pawnId, reason);
    }

    public void ProduceToAvailable(ResourceKind kind, int amount, long gameTick, int entityId, string reason)
    {
        if (amount <= 0) return;
        ResourceBucketState b = _buckets[(int)kind];
        b.Available += amount;
        b.TotalProduced += amount;
        RecordDelta(gameTick, kind, LedgerOperationKind.ProduceToAvailable, amount, entityId, reason);
    }

    public bool TryDeliverCarryToAvailable(ResourceKind kind, int amount, long gameTick, int pawnId, string reason)
    {
        if (amount <= 0) return true;
        ResourceBucketState b = _buckets[(int)kind];
        if (b.Carried < amount) return false;
        b.Carried -= amount;
        b.Available += amount;
        RecordDelta(gameTick, kind, LedgerOperationKind.DeliverCarryToAvailable, amount, pawnId, reason);
        return true;
    }

    public bool TryReserveFromAvailable(ResourceKind kind, int amount, long gameTick, int entityId, string reason)
    {
        if (amount <= 0) return true;
        ResourceBucketState b = _buckets[(int)kind];
        if (b.Available < amount) return false;
        b.Available -= amount;
        b.Reserved += amount;
        RecordDelta(gameTick, kind, LedgerOperationKind.ReserveFromAvailable, amount, entityId, reason);
        return true;
    }

    public bool TryReleaseReservationToAvailable(ResourceKind kind, int amount, long gameTick, int entityId, string reason)
    {
        if (amount <= 0) return true;
        ResourceBucketState b = _buckets[(int)kind];
        if (b.Reserved < amount) return false;
        b.Reserved -= amount;
        b.Available += amount;
        RecordDelta(gameTick, kind, LedgerOperationKind.ReleaseReservationToAvailable, amount, entityId, reason);
        return true;
    }

    public bool TryMoveReservedToCarry(ResourceKind kind, int amount, long gameTick, int pawnId, string reason)
    {
        if (amount <= 0) return true;
        ResourceBucketState b = _buckets[(int)kind];
        if (b.Reserved < amount) return false;
        b.Reserved -= amount;
        b.Carried += amount;
        RecordDelta(gameTick, kind, LedgerOperationKind.MoveReservedToCarry, amount, pawnId, reason);
        return true;
    }

    public bool TryReturnCarryToReserved(ResourceKind kind, int amount, long gameTick, int pawnId, string reason)
    {
        if (amount <= 0) return true;
        ResourceBucketState b = _buckets[(int)kind];
        if (b.Carried < amount) return false;
        b.Carried -= amount;
        b.Reserved += amount;
        RecordDelta(gameTick, kind, LedgerOperationKind.ReturnCarryToReserved, amount, pawnId, reason);
        return true;
    }

    public bool TryDeliverCarryToInProgress(ResourceKind kind, int amount, long gameTick, int structureId, string reason)
    {
        if (amount <= 0) return true;
        ResourceBucketState b = _buckets[(int)kind];
        if (b.Carried < amount) return false;
        b.Carried -= amount;
        b.InProgress += amount;
        RecordDelta(gameTick, kind, LedgerOperationKind.DeliverCarryToInProgress, amount, structureId, reason);
        return true;
    }

    public bool TryMoveReservedToInProgress(ResourceKind kind, int amount, long gameTick, int entityId, string reason)
    {
        if (amount <= 0) return true;
        ResourceBucketState b = _buckets[(int)kind];
        if (b.Reserved < amount) return false;
        b.Reserved -= amount;
        b.InProgress += amount;
        RecordDelta(gameTick, kind, LedgerOperationKind.MoveReservedToInProgress, amount, entityId, reason);
        return true;
    }

    public bool TryReleaseInProgressToAvailable(ResourceKind kind, int amount, long gameTick, int entityId, string reason)
    {
        if (amount <= 0) return true;
        ResourceBucketState b = _buckets[(int)kind];
        if (b.InProgress < amount) return false;
        b.InProgress -= amount;
        b.Available += amount;
        RecordDelta(gameTick, kind, LedgerOperationKind.ReleaseInProgressToAvailable, amount, entityId, reason);
        return true;
    }

    public bool TryConsumeInProgress(ResourceKind kind, int amount, long gameTick, int entityId, string reason)
    {
        if (amount <= 0) return true;
        ResourceBucketState b = _buckets[(int)kind];
        if (b.InProgress < amount) return false;
        b.InProgress -= amount;
        b.TotalConsumed += amount;
        RecordDelta(gameTick, kind, LedgerOperationKind.ConsumeInProgress, amount, entityId, reason);
        return true;
    }

    public bool TryConsumeFromAvailable(ResourceKind kind, int amount, long gameTick, int entityId, string reason)
    {
        if (amount <= 0) return true;
        ResourceBucketState b = _buckets[(int)kind];
        if (b.Available < amount) return false;
        b.Available -= amount;
        b.TotalConsumed += amount;
        RecordDelta(gameTick, kind, LedgerOperationKind.ConsumeFromAvailable, amount, entityId, reason);
        return true;
    }

    public bool TryConsumeFromReserved(ResourceKind kind, int amount, long gameTick, int entityId, string reason)
    {
        if (amount <= 0) return true;
        ResourceBucketState b = _buckets[(int)kind];
        if (b.Reserved < amount) return false;
        b.Reserved -= amount;
        b.TotalConsumed += amount;
        RecordDelta(gameTick, kind, LedgerOperationKind.ConsumeFromReserved, amount, entityId, reason);
        return true;
    }

    public bool TrySpoilOrLoseCarried(ResourceKind kind, int amount, long gameTick, int pawnId, string reason)
    {
        if (amount <= 0) return true;
        ResourceBucketState b = _buckets[(int)kind];
        if (b.Carried < amount) return false;
        b.Carried -= amount;
        b.TotalSpoiledOrLost += amount;
        RecordDelta(gameTick, kind, LedgerOperationKind.SpoilOrLoseCarried, amount, pawnId, reason);
        return true;
    }

    /// <summary>Explicitly adjusts available stock for test fixtures (preserving accounting conservation).</summary>
    public void AdjustAvailableExplicit(ResourceKind kind, int newAvailable, long gameTick, string reason)
    {
        int clamped = Math.Max(0, newAvailable);
        ResourceBucketState b = _buckets[(int)kind];
        int diff = clamped - b.Available;
        if (diff == 0) return;
        b.Available = clamped;
        if (diff > 0)
        {
            b.TotalProduced += diff;
        }
        else
        {
            b.TotalConsumed += -diff;
        }

        RecordDelta(gameTick, kind, LedgerOperationKind.ExternalAdjustment, diff, -1, reason);
    }

    public bool VerifyInvariants(out string errorDetail)
    {
        for (int i = 0; i < ResourceCount; i++)
        {
            ResourceBucketState b = _buckets[i];
            if (!b.IsConserved)
            {
                errorDetail =
                    $"Inventory invariant broken for {b.Kind}: Avail={b.Available}, Res={b.Reserved}, " +
                    $"Carry={b.Carried}, InProg={b.InProgress}, OnHand={b.TotalOnHand}, Expected={b.ExpectedConservedTotal} " +
                    $"(Init={b.InitialAmount}, Prod={b.TotalProduced}, Cons={b.TotalConsumed}, Lost={b.TotalSpoiledOrLost}).";
                return false;
            }
        }

        errorDetail = string.Empty;
        return true;
    }

    public List<ResourceBucketState> ExportBuckets()
    {
        var list = new List<ResourceBucketState>(ResourceCount);
        for (int i = 0; i < ResourceCount; i++)
        {
            list.Add(_buckets[i].Clone());
        }

        return list;
    }

    public bool TryRestoreBuckets(IReadOnlyList<ResourceBucketState>? saved, out string errorDetail)
    {
        if (saved is null || saved.Count != ResourceCount)
        {
            errorDetail = "Saved InventoryLedger bucket count mismatch.";
            return false;
        }

        bool[] seen = new bool[ResourceCount];
        var staged = new ResourceBucketState[ResourceCount];
        for (int i = 0; i < saved.Count; i++)
        {
            ResourceBucketState? s = saved[i];
            if (s is null)
            {
                errorDetail = $"Null ResourceBucketState at index {i} in saved InventoryLedger.";
                return false;
            }

            int idx = (int)s.Kind;
            if ((uint)idx >= ResourceCount || seen[idx])
            {
                errorDetail = $"Invalid or duplicate ResourceKind '{s.Kind}' in saved InventoryLedger.";
                return false;
            }

            if (!s.IsConserved)
            {
                errorDetail = $"Corrupted conservation totals for {s.Kind} in saved InventoryLedger.";
                return false;
            }

            seen[idx] = true;
            staged[idx] = s.Clone();
        }

        for (int i = 0; i < ResourceCount; i++)
        {
            _buckets[i] = staged[i];
        }

        _deltaCursor = 0;
        _deltaCount = 0;
        errorDetail = string.Empty;
        return true;
    }

    public List<LedgerDeltaRecord> ExportRecentDeltas()
    {
        var list = new List<LedgerDeltaRecord>(_deltaCount);
        int start = _deltaCount < DeltaHistoryCapacity ? 0 : _deltaCursor;
        for (int i = 0; i < _deltaCount; i++)
        {
            list.Add(_deltaRing[(start + i) % DeltaHistoryCapacity]);
        }

        return list;
    }

    public static ResourceKind CargoToResource(CargoKind cargo) => cargo switch
    {
        CargoKind.Wood => ResourceKind.Wood,
        CargoKind.Stone => ResourceKind.Stone,
        CargoKind.RawFood => ResourceKind.RawFood,
        CargoKind.CookedMeal => ResourceKind.CookedMeal,
        _ => throw new ArgumentOutOfRangeException(nameof(cargo), cargo, "CargoKind does not map to a conserved ResourceKind."),
    };

    public static CargoKind ResourceToCargo(ResourceKind kind) => kind switch
    {
        ResourceKind.Wood => CargoKind.Wood,
        ResourceKind.Stone => CargoKind.Stone,
        ResourceKind.RawFood => CargoKind.RawFood,
        ResourceKind.CookedMeal => CargoKind.CookedMeal,
        _ => CargoKind.None,
    };

    private void RecordDelta(long tick, ResourceKind kind, LedgerOperationKind op, int amount, int entityId, string reason)
    {
        _deltaRing[_deltaCursor] = new LedgerDeltaRecord(tick, kind, op, amount, entityId, reason);
        _deltaCursor = (_deltaCursor + 1) % DeltaHistoryCapacity;
        if (_deltaCount < DeltaHistoryCapacity)
        {
            _deltaCount++;
        }
    }
}
