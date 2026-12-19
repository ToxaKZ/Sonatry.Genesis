using Genesis.Simulation;
using Xunit;

namespace Genesis.Simulation.Tests;

public sealed class NavigationTests
{
    private readonly TerrainGrid field = new(new MapDefinition("fixture", "Сетка", 6, 6, new Area(0, 2, 1, 1),
        [new Cell(5, 2), new Cell(3, 5)], [], [], [], []), 1);

    [Fact]
    public void BothEntriesReachTheCoreInAnEmptyField()
    {
        Assert.NotEmpty(Find(0, new()).Steps);
        Assert.NotEmpty(Find(1, new()).Steps);
    }

    [Fact]
    public void BothEntriesAvoidAnExpensiveWall()
    {
        var wall = new Cell(3, 2);
        var blockers = new Dictionary<Cell, NavBlocker> { [wall] = new(1, 30) };
        Assert.DoesNotContain(Find(0, blockers).Steps, node => node.Cell == wall);
        Assert.DoesNotContain(Find(1, blockers).Steps, node => node.Cell == wall);
    }

    [Fact]
    public void LowerEntryBreaksTheWallWhenItsDetourCostsMore()
    {
        var wall = new Cell(3, 2);
        var blockers = new Dictionary<Cell, NavBlocker> { [wall] = new(1, 2.5) };
        for (var z = 3; z < 6; z++)
            blockers[new Cell(2, z)] = new(1 + z, 20);
        Assert.DoesNotContain(Find(0, blockers).Steps, node => node.Cell == wall);
        Assert.Contains(Find(1, blockers).Steps, node => node.Cell == wall);
    }

    [Fact]
    public void BlockingDefendersAreComparedWithDetours()
    {
        var tower = new Cell(3, 2);
        var infantry = new Cell(2, 2);
        var blockers = new Dictionary<Cell, NavBlocker> { [tower] = new(1, 1.2), [infantry] = new(2, 1.1) };
        for (var z = 3; z < 6; z++)
            blockers[new Cell(2, z)] = new(z, 20);
        Assert.DoesNotContain(Find(0, blockers).Steps, node => node.Cell == tower || node.Cell == infantry);
        Assert.Contains(Find(1, blockers).Steps, node => node.Cell == tower && blockers.ContainsKey(node.Cell));
    }

    [Fact]
    public void CompleteBlockadeRequiresTwoBreaksAndOpensAfterDestruction()
    {
        var extra = new Cell(3, 2);
        var blockers = new Dictionary<Cell, NavBlocker> { [extra] = new(20, 50) };
        for (var z = 0; z < 6; z++)
        {
            blockers[new Cell(1, z)] = new(z, 3);
            blockers[new Cell(2, z)] = new(6 + z, 3);
        }
        foreach (var entry in new[] { 0, 1 })
        {
            var route = Find(entry, blockers);
            Assert.Equal(2, route.Steps.Count(node => blockers.ContainsKey(node.Cell)));
            Assert.DoesNotContain(route.Steps, node => node.Cell == extra);
        }
        var breached = Find(0, blockers);
        foreach (var node in breached.Steps)
            blockers.Remove(node.Cell);
        Assert.True(Find(0, blockers).Seconds < breached.Seconds);
    }

    [Fact]
    public void MultiCellWallIsChargedOnce()
    {
        var blocker = new NavBlocker(3, 12);
        var blockers = new Dictionary<Cell, NavBlocker> { [new Cell(4, 2)] = blocker, [new Cell(3, 2)] = blocker };
        var result = RouteSearch.Find(field, new NavNode(new Cell(5, 2), 0), 1, 1, false, 1,
            node => node.Cell == new Cell(2, 2), _ => 0,
            (_, next, _, _) => next.Z != 2 ? [new NavBlocker(4, double.PositiveInfinity)]
                : blockers.TryGetValue(next, out var found) ? [found] : []);
        Assert.Equal(15d, result!.Seconds);
    }

    [Fact]
    public void OnlySmallUnitsCanUseANarrowRamp()
    {
        var terrain = new TerrainGrid(new MapDefinition("ramp", "Рампа", 6, 6, new Area(5, 2, 1, 1, 1),
            [new Cell(0, 2)], [new Area(3, 0, 3, 6, 1)], [new Area(2, 2, 2, 1)], [], []), 1);
        Assert.True(RouteSearch.TerrainReachable(terrain, new Cell(0, 2), 1, 1));
        Assert.False(RouteSearch.TerrainReachable(terrain, new Cell(0, 2), 2, 3));
    }

    private NavRoute Find(int entry, Dictionary<Cell, NavBlocker> blockers)
        => Assert.IsType<NavRoute>(RouteSearch.Find(field, new NavNode(field.Map.Spawns[entry], 0), 1, 1, false, 1,
            node => field.ReachesCore(node.Cell, 1, 1), node => field.DistanceToCore(node.Cell, 1, 1),
            (_, cell, _, _) => blockers.TryGetValue(cell, out var blocker) ? [blocker] : []));
}
