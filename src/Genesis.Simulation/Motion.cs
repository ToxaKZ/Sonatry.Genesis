namespace Genesis.Simulation;

public sealed partial class Match
{
    private void TickEnemy(Actor actor)
    {
        var enemy = actor.Enemy!;
        if (Incapacitated(actor))
        {
            actor.NoRouteSince = 0;
            return;
        }
        if (actor.TravellingTo is null && terrain.ReachesCore(actor.Anchor, actor.Width, actor.Depth))
        {
            actor.NavigationState = "ReachCore";
            actor.NoRouteSince = 0;
            if (actor.ReadyAt <= Tick)
            {
                coreHealth = Math.Max(0, coreHealth - enemy.CoreDps);
                actor.ReadyAt = Tick + Ticks(1);
                Emit("CoreDamaged", actor);
                if (coreHealth <= 0)
                {
                    phase = "Defeat";
                    phaseEndsAt = 0;
                    upgrades.Clear();
                    ClearPending("Ядро разрушено.");
                    Emit("Defeat", actor, reason: "Ядро разрушено.");
                }
            }
            return;
        }

        var rooted = actor.Effects.ContainsKey("Rooted");
        if (actor.TravellingTo is { } travelling)
        {
            if (!rooted && Travel(actor, travelling, Speed(actor)))
                actor.RouteIndex++;
            return;
        }
        var currentBlocker = actors.GetValueOrDefault(actor.AttackBlocker);
        if (currentBlocker is not null && actor.AttackCommittedUntil > Tick
            && ContactAdjacent(actor, currentBlocker))
        {
            Bite(actor, currentBlocker);
            return;
        }

        if (Tick >= actor.NextRouteAt || actor.RouteRevision != navigationRevision)
            ReviewEnemyRoute(actor);

        if (actor.Route is null)
        {
            if (rooted)
            {
                actor.NoRouteSince = 0;
                return;
            }
            if (actor.NoRouteSince == 0)
            {
                actor.NoRouteSince = Tick;
                Emit("NoRoute", actor, reason: $"Нет пути от входа {actor.NoRouteEntry + 1} в секторе {terrain.SectorAt(actor.Anchor)}.");
            }
            actor.NavigationState = "NoRoute";
            if (Tick - actor.NoRouteSince >= Ticks(Rules.NoRouteSeconds))
            {
                phase = "InvalidScenario";
                phaseEndsAt = 0;
                diagnostic = $"Враг {enemy.Name} #{actor.Id} от входа {actor.NoRouteEntry + 1} не может добраться до ядра из сектора {terrain.SectorAt(actor.Anchor)}.";
                ClearPending(diagnostic);
                Emit("InvalidScenario", actor, reason: diagnostic);
            }
            return;
        }

        actor.NoRouteSince = 0;
        if (actor.RouteIndex >= actor.Route.Steps.Length)
        {
            actor.NextRouteAt = Tick;
            return;
        }
        var step = actor.Route.Steps[actor.RouteIndex];
        var contacts = Occupants(step.Cell, actor.Width, actor.Depth).Where(other => other.Id != actor.Id).ToArray();
        var blocker = contacts.FirstOrDefault(other => other.Unit is not null && ContactAdjacent(actor, other));
        if (blocker is not null)
        {
            if (actor.AttackBlocker != blocker.Id)
            {
                actor.AttackBlocker = blocker.Id;
                actor.AttackCommittedUntil = Tick + Ticks(Rules.BlockerHoldSeconds);
            }
            Bite(actor, blocker);
            return;
        }
        if (rooted)
            return;
        if (contacts.Any(other => other.Unit is not null
            || !Overlaps(actor.Anchor, actor.Width, actor.Depth, other.X, other.Z, other.Width, other.Depth)))
        {
            actor.NavigationState = "WaitingForSpace";
            return;
        }

        actor.AttackBlocker = 0;
        actor.NavigationState = "Move";
        if (Travel(actor, step.Cell, Speed(actor)))
            actor.RouteIndex++;
    }

    private void Bite(Actor source, Actor target)
    {
        source.NavigationState = "AttackBlocker";
        if (source.ReadyAt > Tick)
            return;
        source.ReadyAt = Tick + Ticks(1);
        Hurt(target, source.Enemy!.StructureDps, "PhysicalBite", source, ++actionSerial);
    }

    private static bool ContactAdjacent(Actor a, Actor b)
    {
        var x = Math.Max(b.X - a.X - a.Width, a.X - b.X - b.Width);
        var z = Math.Max(b.Z - a.Z - a.Depth, a.Z - b.Z - b.Depth);
        return x < 0.1f && z < 0.1f;
    }

    private void ReviewEnemyRoute(Actor actor)
    {
        var enemy = actor.Enemy!;
        var blockers = GroundIndex(actor.Id, false, enemy.StructureDps);
        var start = new NavNode(actor.Anchor, actor.Rotation);
        var candidate = FindEnemyRoute(start, actor.Width, actor.Depth, enemy.Speed, blockers);
        var remaining = actor.Route is null ? double.PositiveInfinity : RemainingCost(actor, blockers);
        if (candidate is not null && (double.IsPositiveInfinity(remaining)
            || candidate.Seconds < remaining * (1 - Rules.RouteGainRatio) && remaining - candidate.Seconds >= Rules.RouteGainSeconds))
        {
            actor.Route = candidate;
            actor.RouteIndex = 0;
        }
        else if (candidate is null && double.IsPositiveInfinity(remaining))
        {
            actor.Route = null;
        }

        actor.NextRouteAt = Tick + Math.Max(1, Ticks(Rules.RouteReviewSeconds));
        actor.RouteRevision = navigationRevision;
    }

    private NavRoute? FindEnemyRoute(NavNode start, int width, int depth, float speed, ObstacleIndex blockers) =>
        RouteSearch.Find(terrain, start, width, depth, false, speed,
            node => terrain.ReachesCore(node.Cell, width, depth),
            node => terrain.DistanceToCore(node.Cell, width, depth),
            (_, cell, w, d) => blockers.At(cell, w, d));

    private static double RemainingCost(Actor actor, ObstacleIndex obstacles)
    {
        var route = actor.Route!;
        var cost = (route.Steps.Length - actor.RouteIndex) / (double)actor.Enemy!.Speed;
        var paid = new HashSet<int>();
        for (var i = actor.RouteIndex; i < route.Steps.Length; i++)
            foreach (var blocker in obstacles.At(route.Steps[i].Cell, actor.Width, actor.Depth))
                if (paid.Add(blocker.Index))
                    cost += blocker.BreakSeconds;
        return cost;
    }

    private void TickAllyMotion(Actor actor)
    {
        if (actor.Unit!.Speed <= 0)
            return;
        var sector = actor.Order is { Kind: "Move" or "Hold" or "Crush" } order ? order.Sector : actor.AssignedSector;
        if (sector is null || actor.ArrivedSector == sector || terrain.Sector(sector) is not { } area)
            return;
        var crushing = actor.Order?.Kind == "Crush";
        var speed = Speed(actor) * (crushing ? Rules.CrushSpeed * Factor(actor.TypeId, "CrushSpeed") : 1);
        if (actor.TravellingTo is { } travelling)
        {
            if (!crushing || CrushPath(actor, travelling, speed))
                Travel(actor, travelling, speed);
            return;
        }

        var inside = InsideArea(area, actor.Anchor, actor.Width, actor.Depth);
        if (crushing && inside && actor.OrderDistance == 0 && actor.CrushSweep is null)
        {
            var nearestEnemy = InRange(actor, sector).FirstOrDefault();
            actor.CrushSweep = Centers(area, actor.Width, actor.Depth)
                .Where(cell => cell != actor.Anchor && terrain.CanStand(cell, actor.Width, actor.Depth)
                    && !Occupants(cell, actor.Width, actor.Depth).Any(other => other.Id != actor.Id && other.Unit is not null))
                .OrderBy(cell => nearestEnemy is null ? -DistanceSquared(cell.X, cell.Z, actor.X, actor.Z)
                    : DistanceSquared(cell.X + actor.Width * 0.5f, cell.Z + actor.Depth * 0.5f, nearestEnemy.CenterX, nearestEnemy.CenterZ))
                .Select(cell => (Cell?)cell).FirstOrDefault();
        }
        if (inside && (actor.CrushSweep is null || actor.CrushSweep == actor.Anchor))
        {
            actor.ArrivedSector = sector;
            actor.NavigationState = "Arrived";
            Emit("Arrived", actor, reason: sector);
            if (crushing)
                FinishOverride(actor, $"Танк достиг сектора {sector}.");
            return;
        }

        if (actor.RouteRevision != navigationRevision || actor.Route is null && Tick >= actor.NextRouteAt)
        {
            var blockers = GroundIndex(actor.Id, false);
            actor.Route = RouteSearch.Find(terrain, new NavNode(actor.Anchor, actor.Rotation),
                actor.Unit.Width, actor.Unit.Depth, actor.TypeId == "tank", speed,
                node =>
                {
                    if (actor.CrushSweep is { } sweep)
                        return node.Cell == sweep;
                    var turned = node.Rotation % 2 != 0;
                    return InsideArea(area, node.Cell, turned ? actor.Unit.Depth : actor.Unit.Width,
                        turned ? actor.Unit.Width : actor.Unit.Depth);
                },
                node => Math.Max(0, Math.Max(area.X - node.Cell.X, node.Cell.X - (area.X + area.Width - 1)))
                    + Math.Max(0, Math.Max(area.Z - node.Cell.Z, node.Cell.Z - (area.Z + area.Depth - 1))),
                (_, cell, width, depth) => blockers.At(cell, width, depth));
            actor.RouteIndex = 0;
            actor.RouteRevision = navigationRevision;
            actor.NextRouteAt = Tick + Ticks(Rules.RouteReviewSeconds);
            if (actor.Route is null)
            {
                actor.NavigationState = "NoRoute";
                if (crushing)
                {
                    Emit("CrushBlocked", actor, reason: "Для танка нет проходимого маршрута.");
                    FinishOverride(actor, "Таран остановлен.");
                }
                else if (actor.Order is not null)
                {
                    Emit("MovementBlocked", actor, reason: $"Сектор {sector} недоступен для этого размера.");
                    FinishOverride(actor, "Маршрут недоступен.");
                }
                return;
            }
        }
        if (actor.Route is null || actor.RouteIndex >= actor.Route.Steps.Length)
            return;
        var next = actor.Route.Steps[actor.RouteIndex];
        var turning = next.Cell == actor.Anchor;
        var swept = Math.Max(actor.Unit.Width, actor.Unit.Depth);
        var width = turning ? swept : actor.Width;
        var depth = turning ? swept : actor.Depth;
        var occupied = Occupants(next.Cell, width, depth).Where(other => other.Id != actor.Id).ToArray();
        if (occupied.Any(other => other.Enemy is null))
        {
            actor.Route = null;
            actor.NextRouteAt = Tick;
            return;
        }

        var enemies = occupied.Where(other => other.Enemy is not null).ToArray();
        if (enemies.Length > 0 && (!crushing || enemies.Any(other => turning || !Crushable(other))))
        {
            actor.NavigationState = "Blocked";
            if (crushing)
            {
                Emit("CrushBlocked", actor, enemies.Select(other => other.Id).ToArray(), reason: "Крупная цель блокирует проход.");
                FinishOverride(actor, "Танк перешёл к пушке.");
            }
            return;
        }

        if (turning)
        {
            actor.Rotation = next.Rotation;
            actor.RouteIndex++;
            navigationRevision++;
            actor.RouteRevision = navigationRevision;
        }
        else
        {
            actor.NavigationState = crushing ? "Crush" : "Move";
            if (!crushing || CrushPath(actor, next.Cell, speed))
                Travel(actor, next.Cell, speed);
        }
    }

    private bool CrushPath(Actor actor, Cell next, float speed)
    {
        var stride = speed / Rules.TickRate;
        var x = Approach(actor.X, next.X, stride);
        var z = Approach(actor.Z, next.Z, stride);
        foreach (var enemy in actors.Values.Where(other => other.Enemy is not null && RectanglesOverlap(
            x, z, actor.Width, actor.Depth, other.X, other.Z, other.Width, other.Depth)).ToArray())
        {
            if (!Crushable(enemy))
            {
                Emit("CrushBlocked", actor, [enemy.Id], reason: "Цель слишком велика или иммунна к тарану.");
                FinishOverride(actor, "Танк перешёл к пушке.");
                return false;
            }
            if (!actor.CrushContacts.Add(enemy.Id))
                continue;
            var action = ++actionSerial;
            var resistance = enemy.Enemy!.DamageResistances.GetValueOrDefault("Crush", 1);
            Hurt(enemy, (enemy.Health + 1) / resistance, "Crush", actor, action);
            Emit("EnemyCrushed", actor, [enemy.Id], action: action);
        }
        return true;
    }

    private bool Crushable(Actor enemy) => enemy.Enemy is { Crushable: true } threat
        && threat.Mass <= Rules.CrushMaxMass && threat.DamageResistances.GetValueOrDefault("Crush", 1) > 0;

    private static bool RectanglesOverlap(float x, float z, int width, int depth, float bX, float bZ, int bWidth, int bDepth)
        => x < bX + bWidth && bX < x + width && z < bZ + bDepth && bZ < z + depth;

    private bool Travel(Actor actor, Cell target, float speed)
    {
        actor.TravellingTo = target;
        var stride = speed / Rules.TickRate;
        var oldX = actor.X;
        var oldZ = actor.Z;
        actor.X = Approach(actor.X, target.X, stride);
        actor.Z = Approach(actor.Z, target.Z, stride);
        if (actor.Order is not null)
            actor.OrderDistance += Math.Abs(actor.X - oldX) + Math.Abs(actor.Z - oldZ);
        if (actor.X != target.X || actor.Z != target.Z)
            return false;

        actor.Anchor = target;
        actor.Height = terrain.HeightAt(target);
        actor.TravellingTo = null;
        if (actor.Enemy is null)
        {
            navigationRevision++;
            actor.RouteRevision = navigationRevision;
            actor.RouteIndex++;
        }
        return true;
    }

    private static float Approach(float from, float to, float speed) =>
        Math.Abs(to - from) <= speed + 0.00001f ? to : from + Math.Sign(to - from) * speed;

    private void ResetRoute(Actor actor)
    {
        actor.Route = null;
        actor.RouteIndex = 0;
        actor.RouteRevision = -1;
        actor.NextRouteAt = Tick;
        actor.TravellingTo = null;
        actor.X = actor.Anchor.X;
        actor.Z = actor.Anchor.Z;
    }

    private ObstacleIndex GroundIndex(int ignored, bool includeEnemies, float dps = 0)
    {
        var index = new ObstacleIndex(terrain.Width, terrain.Depth);
        foreach (var actor in actors.Values.Where(actor => actor.Id != ignored && actor.Support == 0
            && (actor.Enemy is null || includeEnemies)))
        {
            var seconds = dps > 0 ? actor.Health / dps : double.PositiveInfinity;
            index.Add(actor.Anchor, actor.TravellingTo, actor.Width, actor.Depth, seconds);
        }
        return index;
    }

    private sealed class ObstacleIndex(int width, int depth)
    {
        private readonly int[,] grid = new int[width, depth];
        private readonly List<double> costs = [];

        public void Add(Cell anchor, Cell? next, int w, int d, double seconds)
        {
            var index = costs.Count + 1;
            costs.Add(seconds);
            Mark(anchor);
            if (next is { } step)
                Mark(step);

            void Mark(Cell cell)
            {
                for (var x = cell.X; x < cell.X + w; x++)
                for (var z = cell.Z; z < cell.Z + d; z++)
                    grid[x, z] = index;
            }
        }

        public IEnumerable<NavBlocker> At(Cell anchor, int w, int d)
        {
            for (var x = anchor.X; x < anchor.X + w; x++)
            for (var z = anchor.Z; z < anchor.Z + d; z++)
            {
                var index = grid[x, z];
                if (index != 0)
                    yield return new NavBlocker(index - 1, costs[index - 1]);
            }
        }
    }
}
