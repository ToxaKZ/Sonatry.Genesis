using System.Numerics;

namespace Genesis.Simulation;

internal sealed class TerrainGrid
{
    private readonly int[,] heights;
    private readonly bool[,] impassable;
    private readonly bool[,] ramps;
    private readonly bool[,] noBuild;

    public TerrainGrid(MapDefinition map, int sectorSize)
    {
        Map = map;
        SectorSize = sectorSize;
        Width = checked(map.Columns * sectorSize);
        Depth = checked(map.Rows * sectorSize);
        heights = new int[Width, Depth];
        impassable = new bool[Width, Depth];
        ramps = new bool[Width, Depth];
        noBuild = new bool[Width, Depth];
        foreach (var patch in map.Terrain)
        foreach (var cell in patch.Cells())
        {
            heights[cell.X, cell.Z] = patch.Height;
            impassable[cell.X, cell.Z] = patch.Blocked;
        }
        foreach (var cell in map.Ramps.SelectMany(area => area.Cells()))
            ramps[cell.X, cell.Z] = true;
        foreach (var cell in map.NoBuild.SelectMany(area => area.Cells()).Concat(map.Spawns).Concat(map.Core.Cells()))
            noBuild[cell.X, cell.Z] = true;
        foreach (var cell in map.Core.Cells())
        {
            heights[cell.X, cell.Z] = map.Core.Height;
            impassable[cell.X, cell.Z] = true;
        }
    }

    public MapDefinition Map { get; }
    public int SectorSize { get; }
    public int Width { get; }
    public int Depth { get; }

    public bool Inside(Cell cell) => cell.X >= 0 && cell.X < Width && cell.Z >= 0 && cell.Z < Depth;
    public int HeightAt(Cell cell) => heights[cell.X, cell.Z];
    public bool IsRamp(Cell cell) => ramps[cell.X, cell.Z];
    public bool Opaque(Cell cell) => impassable[cell.X, cell.Z] && !Map.Core.Contains(cell);

    public string SectorAt(Cell cell) => $"{(char)('A' + cell.X / SectorSize)}{cell.Z / SectorSize + 1}";

    public Area? Sector(string? sector)
    {
        if (string.IsNullOrWhiteSpace(sector) || sector.Length < 2)
            return null;
        var x = char.ToUpperInvariant(sector[0]) - 'A';
        return x < 0 || x >= Map.Columns || !int.TryParse(sector.AsSpan(1), out var row) || row < 1 || row > Map.Rows
            ? null : new Area(x * SectorSize, (row - 1) * SectorSize, SectorSize, SectorSize);
    }

    public bool CanBuild(Area area)
    {
        foreach (var cell in area.Cells())
        {
            if (!Inside(cell) || impassable[cell.X, cell.Z] || noBuild[cell.X, cell.Z]
                || ramps[cell.X, cell.Z] || HeightAt(cell) != area.Height)
                return false;
        }
        return true;
    }

    public bool CanStand(Cell anchor, int width, int depth)
    {
        if (!Inside(anchor) || !Inside(new Cell(anchor.X + width - 1, anchor.Z + depth - 1)))
            return false;

        for (var z = anchor.Z; z < anchor.Z + depth; z++)
        for (var x = anchor.X; x < anchor.X + width; x++)
        {
            if (impassable[x, z])
                return false;
            if (x > anchor.X && !Joins(new Cell(x - 1, z), new Cell(x, z)))
                return false;
            if (z > anchor.Z && !Joins(new Cell(x, z - 1), new Cell(x, z)))
                return false;
        }
        return true;
    }

    public bool CanAdvance(Cell from, Cell to, int width, int depth)
    {
        if (!CanStand(to, width, depth))
            return false;

        var dx = to.X - from.X;
        var dz = to.Z - from.Z;
        // Check every leading edge; one ramp cell cannot carry a multi-cell hull.
        var length = dx == 0 ? width : depth;
        var x = dx > 0 ? from.X + width - 1 : from.X;
        var z = dz > 0 ? from.Z + depth - 1 : from.Z;
        for (var offset = 0; offset < length; offset++)
        {
            var edge = new Cell(x + (dx == 0 ? offset : 0), z + (dz == 0 ? offset : 0));
            if (!Joins(edge, new Cell(edge.X + dx, edge.Z + dz)))
                return false;
        }
        return true;
    }

    private bool Joins(Cell a, Cell b)
    {
        var difference = Math.Abs(HeightAt(a) - HeightAt(b));
        return difference == 0 || difference == 1 && (ramps[a.X, a.Z] || ramps[b.X, b.Z]);
    }

    public bool ReachesCore(Cell anchor, int width, int depth)
    {
        var core = Map.Core;
        var gapX = Math.Max(core.X - anchor.X - width, anchor.X - core.X - core.Width);
        var gapZ = Math.Max(core.Z - anchor.Z - depth, anchor.Z - core.Z - core.Depth);
        return (gapX == 0 && gapZ < 0 || gapZ == 0 && gapX < 0)
            && Math.Abs(HeightAt(anchor) - core.Height) <= 1;
    }

    public int DistanceToCore(Cell anchor, int width, int depth)
    {
        var core = Map.Core;
        return Math.Max(0, Math.Max(core.X - anchor.X - width, anchor.X - core.X - core.Width))
            + Math.Max(0, Math.Max(core.Z - anchor.Z - depth, anchor.Z - core.Z - core.Depth));
    }
}

internal readonly record struct NavNode(Cell Cell, int Rotation);
internal sealed record NavRoute(NavNode[] Steps, double Seconds);
internal readonly record struct NavBlocker(int Index, double BreakSeconds);

internal static class RouteSearch
{
    private static readonly Cell[] Directions = [new(0, -1), new(-1, 0), new(1, 0), new(0, 1)];
    private readonly record struct SearchState(NavNode Node, BigInteger Paid);
    private sealed record Visit(SearchState State, Visit? Parent, double Seconds);

    public static bool TerrainReachable(TerrainGrid terrain, Cell start, int width, int depth)
    {
        if (!terrain.CanStand(start, width, depth))
            return false;
        var seen = new HashSet<Cell> { start };
        var open = new Queue<Cell>();
        open.Enqueue(start);

        while (open.TryDequeue(out var current))
        {
            if (terrain.ReachesCore(current, width, depth))
                return true;
            foreach (var offset in Directions)
            {
                var next = new Cell(current.X + offset.X, current.Z + offset.Z);
                if (!seen.Contains(next) && terrain.CanAdvance(current, next, width, depth) && seen.Add(next))
                    open.Enqueue(next);
            }
        }
        return false;
    }

    public static NavRoute? Find(TerrainGrid terrain, NavNode start, int width, int depth, bool turns,
        float speed, Func<NavNode, bool> goal, Func<NavNode, int> estimate,
        Func<Cell, Cell, int, int, IEnumerable<NavBlocker>> blockers)
    {
        var result = Search(terrain, start, width, depth, turns, speed, goal, estimate, blockers, true, out var limited);
        return result ?? (limited ? Search(terrain, start, width, depth, turns, speed, goal, estimate, blockers, false, out _) : null);
    }

    private static NavRoute? Search(TerrainGrid terrain, NavNode start, int width, int depth, bool turns,
        float speed, Func<NavNode, bool> goal, Func<NavNode, int> estimate,
        Func<Cell, Cell, int, int, IEnumerable<NavBlocker>> blockers, bool exact, out bool limited)
    {
        limited = false;
        var open = new PriorityQueue<Visit, (double Estimate, int Insertion)>();
        var visits = new Dictionary<SearchState, double>();
        var startState = new SearchState(start, BigInteger.Zero);
        visits.Add(startState, 0);
        open.Enqueue(new Visit(startState, null, 0), (estimate(start) / speed, 0));
        var insertion = 0;
        var expanded = 0;

        while (open.TryDequeue(out var current, out _))
        {
            if (current.Seconds > visits[current.State])
                continue;
            if (goal(current.State.Node))
            {
                var steps = new Stack<NavNode>();
                for (var visit = current; visit.Parent is not null; visit = visit.Parent)
                    steps.Push(visit.State.Node);
                return new NavRoute(steps.ToArray(), current.Seconds);
            }
            // shortcut: huge paid sets fall back to charging at the entrance of a contiguous obstacle.
            if (exact && ++expanded > terrain.Width * terrain.Depth * 4 && !current.State.Paid.IsZero)
            {
                limited = true;
                continue;
            }

            var here = current.State.Node;
            var odd = here.Rotation % 2 != 0;
            var spanX = odd ? depth : width;
            var spanZ = odd ? width : depth;
            foreach (var offset in Directions)
            {
                var next = new Cell(here.Cell.X + offset.X, here.Cell.Z + offset.Z);
                if (terrain.CanAdvance(here.Cell, next, spanX, spanZ))
                    Queue(new NavNode(next, here.Rotation), spanX, spanZ, 1.0 / speed);
            }

            var swept = Math.Max(width, depth);
            if (turns && terrain.CanStand(here.Cell, swept, swept))
            {
                Queue(new NavNode(here.Cell, (here.Rotation + 1) % 4), swept, swept, 0.5 / speed);
                Queue(new NavNode(here.Cell, (here.Rotation + 3) % 4), swept, swept, 0.5 / speed);
            }

            void Queue(NavNode node, int w, int d, double duration)
            {
                var paid = current.State.Paid;
                var cost = current.Seconds + duration;
                var alreadyTouching = exact ? null : blockers(here.Cell, here.Cell, w, d).Select(blocker => blocker.Index).ToHashSet();
                foreach (var blocker in blockers(here.Cell, node.Cell, w, d))
                {
                    if (double.IsPositiveInfinity(blocker.BreakSeconds))
                        return;
                    if (alreadyTouching is not null)
                    {
                        if (alreadyTouching.Add(blocker.Index))
                            cost += blocker.BreakSeconds;
                        continue;
                    }
                    var flag = BigInteger.One << blocker.Index;
                    if ((paid & flag).IsZero)
                    {
                        paid |= flag;
                        cost += blocker.BreakSeconds;
                    }
                }

                var state = new SearchState(node, paid);
                if (visits.TryGetValue(state, out var known) && known <= cost)
                    return;

                visits[state] = cost;
                open.Enqueue(new Visit(state, current, cost), (cost + estimate(node) / speed, ++insertion));
            }
        }

        return null;
    }

    public static bool Intersects(Cell a, int width, int depth, Cell b, int otherWidth, int otherDepth)
        => a.X < b.X + otherWidth && b.X < a.X + width && a.Z < b.Z + otherDepth && b.Z < a.Z + depth;
}
