using System;
using System.Collections.Generic;

namespace ColonyAutonomy.Simulation2D;

/// <summary>Integer tile coordinate used by the bounded A* navigation grid.</summary>
public readonly record struct GridTile(int X, int Y);

/// <summary>Result of validating a newly generated settlement's walkable connectivity.</summary>
public readonly record struct StartReachabilityReport(
    bool IsValid,
    int ReachableTileCount,
    int ReachableStructures,
    int TotalStructures,
    int ReachableTimberNodes,
    int ReachableStoneNodes,
    int ReachableBerryNodes,
    string FailureDetail);

/// <summary>
/// Deterministic tile walkability, footprint occupancy, terrain movement cost, and zero-allocation
/// bounded A* pathfinder with versioned cache invalidation on map/structure changes.
/// </summary>
public sealed class WorldNavigation2D
{
    public const int MaxAStarExpansions = 1024;
    public const int MaxPathWaypoints = 128;

    private static readonly int[] DirX4 = [0, 1, 0, -1];
    private static readonly int[] DirY4 = [1, 0, -1, 0];

    private static readonly int[] DirX8 = [0, 1, 0, -1, 1, 1, -1, -1];
    private static readonly int[] DirY8 = [1, 0, -1, 0, 1, -1, 1, -1];
    private static readonly float[] DirStepCost8 = [1.0f, 1.0f, 1.0f, 1.0f, 1.41421356f, 1.41421356f, 1.41421356f, 1.41421356f];

    private int _width;
    private int _height;
    private int _navVersion = 1;

    private bool[] _blocked = [];
    private float[] _moveCost = [];

    // Preallocated scratch arrays for bounded A* & BFS (0 heap allocations per pathfinding call)
    private float[] _gScore = [];
    private int[] _parent = [];
    private int[] _seenStamp = [];
    private int[] _closedStamp = [];
    private int[] _openHeapNodes = [];
    private float[] _openHeapPriority = [];
    private int[] _bfsQueue = [];
    private int[] _reconstructScratch = [];
    private int _searchStamp = 1;

    public int Width => _width;
    public int Height => _height;
    public int NavVersion => _navVersion;

    public void Resize(int width, int height)
    {
        if (width < SimulationCatalog.MinValidMapSize || height < SimulationCatalog.MinValidMapSize ||
            width > SimulationCatalog.MaxValidMapSize || height > SimulationCatalog.MaxValidMapSize)
        {
            throw new ArgumentOutOfRangeException(nameof(width), $"Invalid navigation map dimensions {width}x{height}.");
        }

        _width = width;
        _height = height;
        int total = width * height;
        _blocked = new bool[total];
        _moveCost = new float[total];
        _gScore = new float[total];
        _parent = new int[total];
        _seenStamp = new int[total];
        _closedStamp = new int[total];
        _openHeapNodes = new int[total * 2];
        _openHeapPriority = new float[total * 2];
        _bfsQueue = new int[total];
        _reconstructScratch = new int[total];
        _searchStamp = 1;
        _navVersion++;
    }

    public void RebuildFromWorld(
        int width,
        int height,
        ReadOnlySpan<byte> terrain,
        IReadOnlyList<Structure2D> structures,
        IReadOnlyList<ResourceNode2D> resourceNodes)
    {
        if (_width != width || _height != height || _blocked.Length != width * height)
        {
            Resize(width, height);
        }

        int total = width * height;
        for (int idx = 0; idx < total; idx++)
        {
            TerrainKind kind = (TerrainKind)terrain[idx];
            bool walkable = SimulationCatalog.IsTerrainWalkable(kind);
            _blocked[idx] = !walkable;
            _moveCost[idx] = walkable ? SimulationCatalog.GetTerrainMoveCost(kind) : float.PositiveInfinity;
        }

        // Solid completed structures block intermediate traversal (workers route to adjacent interaction tiles).
        // Crop plots and blueprints remain passable (with slight movement cost) so builders/farmers can work around them.
        for (int i = 0; i < structures.Count; i++)
        {
            Structure2D s = structures[i];
            if (!InBounds(s.TileX, s.TileY)) continue;
            int idx = (s.TileY * _width) + s.TileX;
            if (s.Kind == StructureKind.CropPlot)
            {
                if (!_blocked[idx])
                {
                    _moveCost[idx] = MathF.Max(_moveCost[idx], 1.15f);
                }

                continue;
            }

            if (!s.IsBlueprint && SimulationCatalog.GetStructureSpec(s.Kind).BlocksTraversal)
            {
                _blocked[idx] = true;
                _moveCost[idx] = float.PositiveInfinity;
            }
            else if (!_blocked[idx])
            {
                _moveCost[idx] = MathF.Max(_moveCost[idx], 1.18f);
            }
        }

        // Intact TimberTrees and StoneBoulders block traversal; depleted stumps/rubble & berry bushes are passable.
        for (int i = 0; i < resourceNodes.Count; i++)
        {
            ResourceNode2D n = resourceNodes[i];
            if (!InBounds(n.TileX, n.TileY) || n.RemainingYield <= 0) continue;
            int idx = (n.TileY * _width) + n.TileX;
            if (n.Kind is ResourceNodeKind.TimberTree or ResourceNodeKind.StoneBoulder)
            {
                _blocked[idx] = true;
                _moveCost[idx] = float.PositiveInfinity;
            }
            else if (!_blocked[idx])
            {
                _moveCost[idx] = MathF.Max(_moveCost[idx], 1.22f);
            }
        }

        _navVersion++;
    }

    public bool InBounds(int x, int y) => (uint)x < (uint)_width && (uint)y < (uint)_height;

    public bool IsWalkable(int x, int y) => InBounds(x, y) && !_blocked[(y * _width) + x];

    public float GetMoveCost(int x, int y) => InBounds(x, y) ? _moveCost[(y * _width) + x] : float.PositiveInfinity;

    /// <summary>
    /// Finds a valid walkable interaction tile for an entity at <paramref name="entityX"/>, <paramref name="entityY"/>.
    /// If the entity's own tile is walkable (e.g., crop plot or berry bush), that tile is eligible; otherwise
    /// selects the closest walkable 4-neighbor (preferring south doorstep on ties).
    /// </summary>
    public bool TryGetNearestInteractionTile(
        int fromX,
        int fromY,
        int entityX,
        int entityY,
        bool allowEntityTile,
        out GridTile interactionTile)
    {
        if (allowEntityTile && IsWalkable(entityX, entityY))
        {
            interactionTile = new GridTile(entityX, entityY);
            return true;
        }

        int bestDistSq = int.MaxValue;
        GridTile best = default;
        bool found = false;

        for (int d = 0; d < 4; d++)
        {
            int nx = entityX + DirX4[d];
            int ny = entityY + DirY4[d];
            if (!IsWalkable(nx, ny)) continue;

            int dx = nx - fromX;
            int dy = ny - fromY;
            int d2 = (dx * dx) + (dy * dy);
            if (!found || d2 < bestDistSq)
            {
                bestDistSq = d2;
                best = new GridTile(nx, ny);
                found = true;
            }
        }

        interactionTile = best;
        return found;
    }

    /// <summary>Finds the closest walkable tile to a floating-point position (handles legacy saves where a pawn stood on a building tile).</summary>
    public GridTile FindNearestWalkableTile(float worldX, float worldY)
    {
        int sx = Math.Clamp((int)MathF.Floor(worldX), 0, _width - 1);
        int sy = Math.Clamp((int)MathF.Floor(worldY), 0, _height - 1);
        if (IsWalkable(sx, sy))
        {
            return new GridTile(sx, sy);
        }

        for (int radius = 1; radius <= 6; radius++)
        {
            for (int dy = -radius; dy <= radius; dy++)
            {
                for (int dx = -radius; dx <= radius; dx++)
                {
                    if (Math.Abs(dx) != radius && Math.Abs(dy) != radius) continue;
                    int nx = sx + dx;
                    int ny = sy + dy;
                    if (IsWalkable(nx, ny))
                    {
                        return new GridTile(nx, ny);
                    }
                }
            }
        }

        return new GridTile(sx, sy);
    }

    /// <summary>
    /// Computes a bounded A* path from <paramref name="start"/> to either <paramref name="targetTile"/> (if walkable
    /// and <paramref name="allowTargetTile"/>) or any walkable 4-neighbor interaction tile adjacent to <paramref name="targetTile"/>.
    /// Diagonal steps never cut corners across blocked tiles.
    /// </summary>
    public bool TryFindPathToEntity(
        GridTile start,
        GridTile targetTile,
        bool allowTargetTile,
        List<GridTile> outWaypoints,
        out float pathLengthTiles,
        int maxExpansions = MaxAStarExpansions)
    {
        outWaypoints.Clear();
        pathLengthTiles = 0.0f;

        if (!InBounds(start.X, start.Y) || !InBounds(targetTile.X, targetTile.Y))
        {
            return false;
        }

        if (!IsWalkable(start.X, start.Y))
        {
            start = FindNearestWalkableTile(start.X + 0.5f, start.Y + 0.5f);
            if (!IsWalkable(start.X, start.Y))
            {
                return false;
            }
        }

        // Check if already at a valid goal tile
        if (IsGoalTile(start.X, start.Y, targetTile.X, targetTile.Y, allowTargetTile))
        {
            outWaypoints.Add(start);
            return true;
        }

        // Fast fail if no valid walkable goal tile exists around target
        bool anyGoalWalkable = allowTargetTile && IsWalkable(targetTile.X, targetTile.Y);
        if (!anyGoalWalkable)
        {
            for (int d = 0; d < 4; d++)
            {
                if (IsWalkable(targetTile.X + DirX4[d], targetTile.Y + DirY4[d]))
                {
                    anyGoalWalkable = true;
                    break;
                }
            }
        }

        if (!anyGoalWalkable)
        {
            return false;
        }

        int stamp = NextStamp();
        int startIdx = (start.Y * _width) + start.X;
        int heapCount = 0;

        _seenStamp[startIdx] = stamp;
        _gScore[startIdx] = 0.0f;
        _parent[startIdx] = -1;
        HeapPush(ref heapCount, startIdx, OctileHeuristic(start.X, start.Y, targetTile.X, targetTile.Y));

        int expansions = 0;
        int foundGoalIdx = -1;

        while (heapCount > 0 && expansions < maxExpansions)
        {
            int curIdx = HeapPop(ref heapCount);
            if (_closedStamp[curIdx] == stamp)
            {
                continue;
            }

            _closedStamp[curIdx] = stamp;
            int cx = curIdx % _width;
            int cy = curIdx / _width;

            if (IsGoalTile(cx, cy, targetTile.X, targetTile.Y, allowTargetTile))
            {
                foundGoalIdx = curIdx;
                break;
            }

            expansions++;
            float curG = _gScore[curIdx];

            for (int d = 0; d < 8; d++)
            {
                int nx = cx + DirX8[d];
                int ny = cy + DirY8[d];
                if (!IsWalkable(nx, ny))
                {
                    continue;
                }

                // Prevent diagonal corner cutting around impassable water, walls, boulders, or buildings
                if (d >= 4)
                {
                    if (!IsWalkable(cx + DirX8[d], cy) || !IsWalkable(cx, cy + DirY8[d]))
                    {
                        continue;
                    }
                }

                int nextIdx = (ny * _width) + nx;
                if (_closedStamp[nextIdx] == stamp)
                {
                    continue;
                }

                float stepCost = DirStepCost8[d] * _moveCost[nextIdx];
                float tentativeG = curG + stepCost;
                if (_seenStamp[nextIdx] != stamp || tentativeG < _gScore[nextIdx])
                {
                    _seenStamp[nextIdx] = stamp;
                    _gScore[nextIdx] = tentativeG;
                    _parent[nextIdx] = curIdx;
                    float fScore = tentativeG + (OctileHeuristic(nx, ny, targetTile.X, targetTile.Y) * 0.80f);
                    HeapPush(ref heapCount, nextIdx, fScore);
                }
            }
        }

        if (foundGoalIdx < 0)
        {
            return false;
        }

        int count = 0;
        int trace = foundGoalIdx;
        while (trace >= 0 && count < _reconstructScratch.Length)
        {
            _reconstructScratch[count++] = trace;
            trace = _parent[trace];
        }

        // Keep the start-end prefix (up to MaxPathWaypoints) so a >128-tile path advances toward the goal and replans
        // instead of dropping goal-end tiles and firing premature remote arrival.
        int emitCount = Math.Min(count, MaxPathWaypoints);
        int endIdx = count - emitCount;
        for (int i = count - 1; i >= endIdx; i--)
        {
            int idx = _reconstructScratch[i];
            outWaypoints.Add(new GridTile(idx % _width, idx / _width));
        }

        pathLengthTiles = _gScore[foundGoalIdx];
        return outWaypoints.Count > 0;
    }

    /// <summary>
    /// Checks in O(path length) whether all remaining waypoints and diagonal corner pairs on an existing path
    /// remain walkable after an unrelated map change, avoiding global A* replan stampedes.
    /// </summary>
    public bool IsRemainingPathStillClear(IReadOnlyList<GridTile> path, int startCursor)
    {
        if (path.Count == 0 || startCursor < 0 || startCursor >= path.Count) return false;
        for (int i = startCursor; i < path.Count; i++)
        {
            GridTile cur = path[i];
            if (!IsWalkable(cur.X, cur.Y)) return false;
            if (i > startCursor)
            {
                GridTile prev = path[i - 1];
                int dx = cur.X - prev.X;
                int dy = cur.Y - prev.Y;
                if (Math.Abs(dx) == 1 && Math.Abs(dy) == 1)
                {
                    if (!IsWalkable(prev.X + dx, prev.Y) || !IsWalkable(prev.X, prev.Y + dy))
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    /// <summary>Runs a deterministic BFS from <paramref name="origin"/> to verify all starter structures and core resources are reachable.</summary>
    public StartReachabilityReport ValidateStartReachability(
        GridTile origin,
        IReadOnlyList<Inhabitant2D> inhabitants,
        IReadOnlyList<Structure2D> structures,
        IReadOnlyList<ResourceNode2D> resourceNodes)
    {
        if (!IsWalkable(origin.X, origin.Y))
        {
            return new StartReachabilityReport(false, 0, 0, structures.Count, 0, 0, 0, $"Origin tile ({origin.X},{origin.Y}) is not walkable.");
        }

        int stamp = NextStamp();
        int head = 0;
        int tail = 0;
        int startIdx = (origin.Y * _width) + origin.X;
        _seenStamp[startIdx] = stamp;
        _bfsQueue[tail++] = startIdx;

        while (head < tail)
        {
            int cur = _bfsQueue[head++];
            int cx = cur % _width;
            int cy = cur / _width;
            for (int d = 0; d < 4; d++)
            {
                int nx = cx + DirX4[d];
                int ny = cy + DirY4[d];
                if (!IsWalkable(nx, ny)) continue;
                int nIdx = (ny * _width) + nx;
                if (_seenStamp[nIdx] == stamp) continue;
                _seenStamp[nIdx] = stamp;
                _bfsQueue[tail++] = nIdx;
            }
        }

        for (int i = 0; i < inhabitants.Count; i++)
        {
            Inhabitant2D p = inhabitants[i];
            int px = Math.Clamp((int)MathF.Floor(p.X), 0, _width - 1);
            int py = Math.Clamp((int)MathF.Floor(p.Y), 0, _height - 1);
            if (!IsWalkable(px, py) || _seenStamp[(py * _width) + px] != stamp)
            {
                return new StartReachabilityReport(false, tail, 0, structures.Count, 0, 0, 0, $"Inhabitant {p.PawnId} at ({px},{py}) is not reachable from camp origin.");
            }
        }

        int reachableStructures = 0;
        for (int i = 0; i < structures.Count; i++)
        {
            Structure2D s = structures[i];
            if (HasStampedTile(s.TileX, s.TileY, allowSelf: s.Kind == StructureKind.CropPlot || s.IsBlueprint, stamp))
            {
                reachableStructures++;
            }
        }

        int timber = 0, stone = 0, berries = 0;
        for (int i = 0; i < resourceNodes.Count; i++)
        {
            ResourceNode2D n = resourceNodes[i];
            if (n.RemainingYield <= 0) continue;
            bool allowSelf = n.Kind == ResourceNodeKind.WildBerryBush;
            if (!HasStampedTile(n.TileX, n.TileY, allowSelf, stamp)) continue;
            switch (n.Kind)
            {
                case ResourceNodeKind.TimberTree: timber++; break;
                case ResourceNodeKind.StoneBoulder: stone++; break;
                case ResourceNodeKind.WildBerryBush: berries++; break;
            }
        }

        bool valid = reachableStructures == structures.Count && timber >= 6 && stone >= 4 && berries >= 3;
        string detail = valid
            ? "OK"
            : $"Unreachable start: structures={reachableStructures}/{structures.Count}, timber={timber}, stone={stone}, berries={berries}.";
        return new StartReachabilityReport(valid, tail, reachableStructures, structures.Count, timber, stone, berries, detail);
    }

    private bool HasStampedTile(int x, int y, bool allowSelf, int stamp)
    {
        if (allowSelf && InBounds(x, y) && _seenStamp[(y * _width) + x] == stamp)
        {
            return true;
        }

        for (int d = 0; d < 4; d++)
        {
            int nx = x + DirX4[d];
            int ny = y + DirY4[d];
            if (InBounds(nx, ny) && _seenStamp[(ny * _width) + nx] == stamp)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsGoalTile(int x, int y, int targetX, int targetY, bool allowTargetTile)
    {
        if (allowTargetTile && x == targetX && y == targetY)
        {
            return true;
        }

        return Math.Abs(x - targetX) + Math.Abs(y - targetY) == 1;
    }

    private static float OctileHeuristic(int ax, int ay, int bx, int by)
    {
        int dx = Math.Abs(ax - bx);
        int dy = Math.Abs(ay - by);
        int min = Math.Min(dx, dy);
        int max = Math.Max(dx, dy);
        return (max - min) + (min * 1.41421356f);
    }

    private int NextStamp()
    {
        _searchStamp++;
        if (_searchStamp >= int.MaxValue - 2)
        {
            Array.Clear(_seenStamp, 0, _seenStamp.Length);
            Array.Clear(_closedStamp, 0, _closedStamp.Length);
            _searchStamp = 1;
        }

        return _searchStamp;
    }

    private void HeapPush(ref int count, int node, float priority)
    {
        if (count >= _openHeapNodes.Length)
        {
            int newCap = _openHeapNodes.Length * 2;
            Array.Resize(ref _openHeapNodes, newCap);
            Array.Resize(ref _openHeapPriority, newCap);
        }

        int i = count++;
        while (i > 0)
        {
            int parent = (i - 1) >> 1;
            if (_openHeapPriority[parent] <= priority)
            {
                break;
            }

            _openHeapNodes[i] = _openHeapNodes[parent];
            _openHeapPriority[i] = _openHeapPriority[parent];
            i = parent;
        }

        _openHeapNodes[i] = node;
        _openHeapPriority[i] = priority;
    }

    private int HeapPop(ref int count)
    {
        int root = _openHeapNodes[0];
        count--;
        if (count > 0)
        {
            int lastNode = _openHeapNodes[count];
            float lastPrio = _openHeapPriority[count];
            int i = 0;
            int half = count >> 1;
            while (i < half)
            {
                int left = (i << 1) + 1;
                int right = left + 1;
                int smallest = (right < count && _openHeapPriority[right] < _openHeapPriority[left]) ? right : left;
                if (lastPrio <= _openHeapPriority[smallest])
                {
                    break;
                }

                _openHeapNodes[i] = _openHeapNodes[smallest];
                _openHeapPriority[i] = _openHeapPriority[smallest];
                i = smallest;
            }

            _openHeapNodes[i] = lastNode;
            _openHeapPriority[i] = lastPrio;
        }

        return root;
    }
}
