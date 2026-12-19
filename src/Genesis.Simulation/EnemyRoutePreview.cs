namespace Genesis.Simulation;

public sealed partial class Match
{
    private int obstacleHealthRevision;
    private EnemyRouteView[] enemyRoutes = [];
    private (int Level, int Wave) routePreviewWave;
    private (int Geometry, int Health) routePreviewRevision;
    private long nextRoutePreviewTick;

    private EnemyRouteView[] PreviewEnemyRoutes(int wave)
    {
        if (!Playable || wave < 1 || wave > terrain.Map.Waves.Length)
            return [];

        var waveKey = (LevelInstanceId, wave);
        var revision = (navigationRevision, obstacleHealthRevision);
        if (routePreviewWave == waveKey && (routePreviewRevision == revision || Tick < nextRoutePreviewTick))
            return enemyRoutes;

        var routes = new List<EnemyRouteView>();
        foreach (var entry in terrain.Map.Waves[wave - 1].Spawns.OrderBy(spawn => spawn.StartSeconds).DistinctBy(spawn => spawn.Spawn))
        {
            var enemy = Pack.EnemyById[entry.EnemyId];
            var origin = terrain.Map.Spawns[entry.Spawn];
            if (!terrain.CanStand(origin, enemy.Width, enemy.Depth))
                continue;
            var blockers = GroundIndex(0, false, enemy.StructureDps);
            var route = FindEnemyRoute(new NavNode(origin, 0), enemy.Width, enemy.Depth, enemy.Speed, blockers);
            if (route is null || route.Steps.Length == 0)
                continue;
            routes.Add(new EnemyRouteView(RoutePoints(origin, route, enemy)));
        }

        routePreviewWave = waveKey;
        routePreviewRevision = revision;
        nextRoutePreviewTick = Tick + Math.Max(1, Ticks(Rules.RouteReviewSeconds));
        enemyRoutes = routes.ToArray();
        return enemyRoutes;
    }

    private EnemyRoutePoint[] RoutePoints(Cell origin, NavRoute route, EnemyDefinition enemy)
    {
        EnemyRoutePoint Center(Cell cell) => new(cell.X + enemy.Width * 0.5f, cell.Z + enemy.Depth * 0.5f, terrain.HeightAt(cell));
        var points = new List<EnemyRoutePoint> { Center(origin) };
        var last = origin;
        foreach (var step in route.Steps)
        {
            var point = Center(step.Cell);
            if (points.Count >= 2 && !terrain.IsRamp(last) && StraightFlatSegment(points[^2], points[^1], point))
                points[^1] = point;
            else
                points.Add(point);
            last = step.Cell;
        }
        return points.ToArray();
    }

    private static bool StraightFlatSegment(EnemyRoutePoint a, EnemyRoutePoint b, EnemyRoutePoint c) =>
        a.Height == b.Height && b.Height == c.Height
        && (a.X == b.X && b.X == c.X && (b.Z - a.Z) * (c.Z - b.Z) > 0
            || a.Z == b.Z && b.Z == c.Z && (b.X - a.X) * (c.X - b.X) > 0);
}
