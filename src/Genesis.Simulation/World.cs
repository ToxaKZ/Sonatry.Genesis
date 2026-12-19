namespace Genesis.Simulation;

public sealed partial class Match
{
    private OrderResult? Locate(GameOrder order, UnitDefinition unit, Placement? locked, out Placement? placement)
    {
        placement = null;
        if (order.Rotation is not (0 or 90 or 180 or 270))
            return Fail("InvalidRotation", "Выберите поворот 0°, 90°, 180° или 270°.");

        if (order.GroundOnly && order.SupportEntityId != 0)
            return Fail("ConflictingSurface", "Укажите одну поверхность для постройки.");
        var support = actors.GetValueOrDefault(order.SupportEntityId);
        if (order.SupportEntityId != 0 && (support is null || !support.Active || support.Unit is not { Platform: true }
            || support.Owner != order.OwnerId || !unit.CanUsePlatform))
            return Fail("InvalidSupport", "Для этой башни нужна готовая именованная опора игрока.");
        var sector = support is null ? order.Sector : terrain.SectorAt(support.Anchor);
        var area = terrain.Sector(sector);
        if (area is null)
            return Fail("MissingSector", "Укажите сектор строительства.");
        var canonical = terrain.SectorAt(new Cell(area.X, area.Z));

        var rotated = order.Rotation is 90 or 270;
        var width = rotated ? unit.Depth : unit.Width;
        var depth = rotated ? unit.Width : unit.Depth;
        if (locked is not null)
        {
            var anchor = new Cell(locked.X, locked.Z);
            if (!InsideArea(area, anchor, width, depth)
                || !AvailableSite(anchor, width, depth, support, 0, out var height)
                || locked != CreatePlacement(anchor, width, depth, height, order.Rotation, support, canonical))
                return Fail("PlacementChanged", "Подтверждённое место занято или опора больше недоступна.");
            placement = locked;
            return null;
        }

        bool Find(Area bounds, Actor? platform, out Placement? candidate)
        {
            foreach (var anchor in Centers(bounds, width, depth))
            {
                if (AvailableSite(anchor, width, depth, platform, 0, out var height))
                {
                    candidate = CreatePlacement(anchor, width, depth, height, order.Rotation, platform, terrain.SectorAt(anchor));
                    return true;
                }
            }
            candidate = null;
            return false;
        }

        if (Find(area, support, out placement))
        {
            if (support is null && !order.GroundOnly && FindRoof() is { } roof)
            {
                placement = null;
                return Fail("NeedsSurface", $"В {canonical} есть земля и опора «{roof.Callsign}». Уточните поверхность.");
            }
            return null;
        }

        if (support is not null)
            return Fail("NoRoofSpace", "На выбранной опоре нет свободной площадки нужного размера.");
        if (!order.GroundOnly && FindRoof() is { } availableRoof)
            return Fail("NeedsSurface", $"Земля в секторе {canonical} занята. Уточните установку на «{availableRoof.Callsign}».");

        var neighbors = new[] { new Cell(-1, 0), new Cell(1, 0), new Cell(0, -1), new Cell(0, 1) }
            .Select(offset => new Cell(area.X + offset.X * terrain.SectorSize, area.Z + offset.Z * terrain.SectorSize))
            .Where(terrain.Inside).Select(terrain.SectorAt)
            .Where(next => Find(terrain.Sector(next)!, null, out _)).Take(2).ToArray();
        var suggestion = neighbors.Length == 0 ? "" : $" Свободные соседние сектора: {string.Join(", ", neighbors)}.";
        return Fail("NoPlacement", $"В секторе {canonical} нет подходящего места.{suggestion}");

        Actor? FindRoof() => unit.CanUsePlatform ? actors.Values.FirstOrDefault(other => other.Active
            && other.Owner == order.OwnerId && other.Unit is { Platform: true } && area.Contains(other.Anchor)
            && Find(area, other, out _)) : null;
    }

    private static bool InsideArea(Area area, Cell anchor, int width, int depth) =>
        area.Contains(anchor) && area.Contains(new Cell(anchor.X + width - 1, anchor.Z + depth - 1));

    private static IEnumerable<Cell> Centers(Area area, int width, int depth) =>
        area.Cells().Where(cell => InsideArea(area, cell, width, depth)).OrderBy(cell =>
        {
            var dx = 2 * (cell.X - area.X) + width - area.Width;
            var dz = 2 * (cell.Z - area.Z) + depth - area.Depth;
            return dx * dx + dz * dz;
        });

    private static Placement CreatePlacement(Cell anchor, int width, int depth, int height, int rotation,
        Actor? support, string sector) => new(anchor.X, anchor.Z, width, depth, height, rotation,
            support is null ? "ground" : $"roof:{support.Id}", support?.Id ?? 0, sector);

    private bool AvailableSite(Cell anchor, int width, int depth, Actor? support, int ignoredId, out int height)
    {
        height = 0;
        if (!terrain.Inside(anchor))
            return false;
        height = support is null ? terrain.HeightAt(anchor) : support.Height + 1;
        if (support is null
            ? !terrain.CanBuild(new Area(anchor.X, anchor.Z, width, depth, height))
            : !InsideArea(new Area(support.Anchor.X, support.Anchor.Z, support.Width, support.Depth), anchor, width, depth))
            return false;

        return !actors.Values.Any(actor => actor.Id != ignoredId && actor.Support == (support?.Id ?? 0)
            && (Overlaps(anchor, width, depth, actor)
                || actor.TravellingTo is { } next && RouteSearch.Intersects(anchor, width, depth, next, actor.Width, actor.Depth)));
    }

    private static bool Overlaps(Cell anchor, int width, int depth, float x, float z, int w, int d) =>
        anchor.X < x + w && x < anchor.X + width && anchor.Z < z + d && z < anchor.Z + depth;

    private static bool Overlaps(Cell anchor, int width, int depth, Actor actor)
    {
        if (actor.Unit?.CollisionRadius is not > 0)
            return Overlaps(anchor, width, depth, actor.X, actor.Z, actor.Width, actor.Depth);
        var x = Math.Clamp(actor.CenterX, anchor.X, anchor.X + width);
        var z = Math.Clamp(actor.CenterZ, anchor.Z, anchor.Z + depth);
        var radius = actor.Unit.CollisionRadius;
        return DistanceSquared(x, z, actor.CenterX, actor.CenterZ) < radius * radius;
    }

    private Actor CreateUnit(UnitDefinition unit, string owner, Placement placement, string? name, long completeAt)
    {
        var actor = new Actor
        {
            Id = ++entitySerial,
            TypeId = unit.Id,
            Unit = unit,
            Owner = owner,
            Callsign = name is null ? null : DisplayName(name),
            Anchor = new Cell(placement.X, placement.Z),
            X = placement.X,
            Z = placement.Z,
            SpawnTick = Tick,
            Height = placement.Height,
            Rotation = placement.Rotation / 90,
            Support = placement.SupportEntityId,
            Health = unit.Hp,
            MaxHealth = unit.Hp,
            PaidCost = Cost(unit.Id),
            Range = unit.Range,
            CompleteAt = completeAt,
            Constructed = completeAt <= Tick,
            AssignedSector = unit.Speed > 0 ? placement.Sector : null,
            ArrivedSector = unit.Speed > 0 ? placement.Sector : null,
        };
        actors.Add(actor.Id, actor);
        RefreshSupport(actor);
        navigationRevision++;
        return actor;
    }

    private void PrepareActors()
    {
        foreach (var actor in actors.Values.ToArray())
        {
            if (!actors.ContainsKey(actor.Id))
                continue;
            TickEffects(actor);
            if (!actors.ContainsKey(actor.Id))
                continue;
            if (!actor.Constructed && Tick >= actor.CompleteAt)
            {
                actor.Constructed = true;
                RefreshSupport(actor);
                Emit("ConstructionCompleted", actor, reason: actor.LifeState);
                if (actor.Active)
                    Emit("Active", actor);
            }
            if (actor.ReadyAt == Tick)
                Emit("CooldownReady", actor);
            if (actor.Active && actor.Jobs.Count != 0)
                TickJob(actor);
        }
    }

    private void NeedName(Actor actor)
    {
        if (actor.Callsign is null)
            Emit("NamingRequired", actor, reason: Pack.UnitById[actor.TypeId].Name);
    }

    private void RefreshSupport(Actor actor)
    {
        if (actor.Unit is not { } unit)
            return;
        var oldMaximum = actor.MaxHealth;
        var supported = actor.Active && actor.Support != 0
            && actors.TryGetValue(actor.Support, out var platform) && platform.Active;
        actor.MaxHealth = Math.Max(1, RoundStat(unit.Hp * Factor(unit.Id, "Hp") * (supported ? 1 + Rules.PlatformHpBonus : 1)));
        actor.Health *= (float)actor.MaxHealth / oldMaximum;
        actor.Range = unit.Range * Factor(unit.Id, "Range") * (supported ? 1 + Rules.PlatformRangeBonus : 1);
        if (actor.Support == 0 && actor.MaxHealth != oldMaximum)
            obstacleHealthRevision++;
    }

    private void Destroy(Actor actor, string reason, Actor? source, long action = 0, long chain = 0)
    {
        if (!actors.Remove(actor.Id))
            return;
        foreach (var group in groups.Values.Where(group => group.MemberIds.Contains(actor.Id)).ToArray())
        {
            var remaining = group.MemberIds.Where(id => id != actor.Id).ToArray();
            if (remaining.Length == 0)
                groups.Remove(group.Id);
            else
                groups[group.Id] = group with { MemberIds = remaining };
        }
        navigationRevision++;
        if (actor.Enemy is not null && source?.Unit is not null)
        {
            materials += Rules.KillReward;
            Emit("TargetKilled", source, [actor.Id], chain, action, reason);
        }
        Emit("Destroyed", actor, reason: reason);
        if (actor.Unit is not null && actor.Callsign is null)
            Emit("NamingTaskCancelled", actor, reason: reason);
        if (actor.Jobs.Count > 0)
        {
            var refund = (int)Math.Floor(actor.Jobs.Sum(job => job.Price) * Rules.ProductionRefund);
            materials += refund;
            Emit("ProductionCancelled", actor, reason: $"Возвращено материалов: {refund}.");
        }

        if (actor.Unit is not { Platform: true })
            return;
        var dependents = actors.Values.Where(other => other.Support == actor.Id).ToArray();
        Emit("SupportDestroyed", actor, dependents.Select(other => other.Id).ToArray(), chain, action, reason);
        foreach (var other in dependents)
        {
            other.Support = 0;
            RefreshSupport(other);
            if (!AvailableSite(other.Anchor, other.Width, other.Depth, null, other.Id, out var height))
            {
                Destroy(other, "SupportCollapseNoPlacement", source);
                continue;
            }
            other.Height = height;
            Hurt(other, other.Unit!.Hp * Rules.FallDamage, null, source, action, chain);
            if (!actors.ContainsKey(other.Id))
                continue;
            ApplyStatus(other, "Stunned", Rules.FallStunSeconds, actor.Id);
            Emit("SupportCollapse", other, [actor.Id], chain, action);
        }
    }

    private void StartJob(Actor producer)
    {
        if (producer.JobAt != 0 || !producer.Jobs.TryPeek(out var job))
            return;
        producer.JobAt = Tick + job.DurationTicks;
        Emit("ProductionStarted", producer, action: job.Id);
    }

    private void TickJob(Actor producer)
    {
        if (Tick < producer.JobAt || Incapacitated(producer))
            return;
        var unit = Pack.UnitById["infantry"];
        var bounds = new Area(producer.Anchor.X - 1, producer.Anchor.Z - 1, producer.Width + 2, producer.Depth + 2);
        var exits = Centers(bounds, unit.Width, unit.Depth);
        var job = producer.Jobs.Peek();
        foreach (var exit in exits)
        {
            if (!terrain.CanStand(exit, unit.Width, unit.Depth) || terrain.HeightAt(exit) != producer.Height
                || Occupants(exit, unit.Width, unit.Depth).Any())
                continue;
            var placement = CreatePlacement(exit, unit.Width, unit.Depth, terrain.HeightAt(exit), 0, null, terrain.SectorAt(exit));
            var recruit = CreateUnit(unit, producer.Owner, placement, job.Callsign, Tick);
            recruit.PaidCost = job.Price;
            recruit.AssignedSector = producer.AssignedSector;
            producer.Jobs.Dequeue();
            producer.JobAt = 0;
            producer.WaitingForExit = false;
            Emit("UnitProduced", producer, [recruit.Id], action: job.Id);
            NeedName(recruit);
            if (producer.Jobs.Count == 0)
                Emit("QueueEmpty", producer);
            else
                StartJob(producer);
            return;
        }

        if (producer.WaitingForExit)
            return;
        producer.WaitingForExit = true;
        Emit("WaitingForExit", producer, action: job.Id, reason: "Выход из Казармы занят.");
    }

    private void StartWave()
    {
        Wave++;
        phase = "Wave";
        phaseEndsAt = 0;
        var wave = terrain.Map.Waves[Wave - 1];
        var random = SeedFor(Wave, 1);
        foreach (var entry in wave.Spawns.SelectMany(specification =>
        {
            var count = specification.Count > 3 ? specification.Count + random.Next(-1, 2) : specification.Count;
            return Enumerable.Range(0, count).Select(index =>
                new Spawn(specification.Spawn, specification.EnemyId, Tick + Ticks(specification.StartSeconds + specification.IntervalSeconds * index)));
        }).OrderBy(spawn => spawn.At))
            spawns.Enqueue(entry);

        Emit("WaveStarted", null, reason: $"Волна {Wave}");
    }

    private void SpawnDue()
    {
        while (spawns.TryPeek(out var spawn) && spawn.At <= Tick)
        {
            spawns.Dequeue();
            var enemy = Pack.EnemyById[spawn.Type];
            var cell = terrain.Map.Spawns[spawn.Entry];
            var actor = new Actor
            {
                Id = ++entitySerial,
                Owner = "",
                TypeId = enemy.Id,
                Enemy = enemy,
                MaxHealth = enemy.Hp,
                Health = enemy.Hp,
                Anchor = cell,
                X = cell.X,
                Z = cell.Z,
                Height = terrain.HeightAt(cell),
                Constructed = true,
                SpawnTick = Tick,
                NoRouteEntry = spawn.Entry,
            };
            actors.Add(actor.Id, actor);
            Emit("EnemySpawned", actor);
        }
    }

    private void FinishWave()
    {
        materials += Rules.WaveReward;
        phase = "Intermission";
        phaseEndsAt = Tick + Ticks(Rules.IntermissionSeconds);
        offerId = $"{LevelInstanceId}-{Wave}";
        var random = SeedFor(Wave, 2);
        var pool = Pack.Upgrades.Where(upgrade => deck.Contains(upgrade.TypeId)).ToArray();
        offers = pool.OrderBy(upgrade => upgrades.Contains(upgrade)).ThenBy(_ => random.Next()).Take(3).ToArray();
        Emit("WaveCompleted", null, reason: $"Волна {Wave} завершена.");
    }

    private Random SeedFor(int wave, int purpose) => new(unchecked(
        (Seed * 16777619) ^ (LevelInstanceId * 83492791) ^ (wave * 19349663) ^ (purpose * 73856093)));

    private void ChooseUpgrade(string id)
    {
        upgrades.Add(offers.Single(offer => offer.Id == id));
        offers = [];
        offerId = null;
        foreach (var actor in actors.Values)
            RefreshSupport(actor);
        Emit("UpgradeSelected", null, reason: id);
        if (Wave < terrain.Map.Waves.Length)
            return;
        phaseEndsAt = 0;
        if (LevelIndex + 1 < Pack.Maps.Length)
        {
            phase = "LevelComplete";
            Emit("LevelComplete", null);
        }
        else
        {
            phase = "Victory";
            Emit("Victory", null);
        }
    }

    private void NextLevel()
    {
        LevelIndex++;
        terrain = new TerrainGrid(Pack.Maps[LevelIndex], Rules.SectorSize);
        Wave = 0;
        phase = "Loadout";
        phaseEndsAt = 0;
        coreHealth = Rules.CoreHp;
        materials = Rules.InitialMaterials;
        deck = [];
        offers = [];
        offerId = null;
        actors.Clear();
        groups.Clear();
        programs.Clear();
        triggers.Clear();
        spawns.Clear();
        projectiles.Clear();
        ClearPending("Приказ относится к предыдущему уровню.");
        Emit("LevelChanged", null, reason: terrain.Map.Name);
    }

    private void ClearPending(string reason)
    {
        foreach (var (key, item) in pending)
        {
            orderHistory[key] = Fail("ExpiredOrder", reason);
            Emit("CommandRejected", null, reason: reason, owner: key.Owner, commandId: item.Id);
        }
        pending.Clear();
        delivery.Clear();
        reserved = 0;
    }

    private IEnumerable<Actor> Occupants(Cell cell, int width, int depth) => actors.Values.Where(actor => actor.Support == 0
        && (Overlaps(cell, width, depth, actor)
            || actor.TravellingTo is { } next && RouteSearch.Intersects(cell, width, depth, next, actor.Width, actor.Depth)));
}
