namespace Genesis.Simulation;

public sealed partial class Match
{
    private readonly Queue<Projectile> projectiles = new();

    private sealed record Projectile(int SourceId, int[] TargetIds, float X, float Z, long Due, long Chain,
        long Action, int Depth, AbilityDefinition Ability, int Radius, float StatusSeconds, bool Restricted);

    private void TickActions()
    {
        ResolveProjectiles();
        TickTactics();

        foreach (var actor in actors.Values.ToArray())
        {
            if (!actor.Active || !actors.ContainsKey(actor.Id))
                continue;

            if (actor.Enemy is not null)
            {
                TickEnemy(actor);
                if (Ended)
                    return;
                continue;
            }

            if (actor.Order is { } order && (Tick >= order.Until
                || order.TargetId > 0 && !actors.ContainsKey(order.TargetId)
                || order.Kind == "Crush" && actor.OrderDistance >= Rules.CrushDistance))
                FinishOverride(actor, "Выполнен или истёк срок временного приказа.");

            if (!Incapacitated(actor))
            {
                if (!actor.Effects.ContainsKey("Rooted"))
                    TickAllyMotion(actor);
                TickWeapon(actor);
            }
            else
            {
                actor.Burst = null;
            }
        }
    }

    private void BeginOverride(Actor actor, GameOrder order)
    {
        var sector = order.Sector ?? (order.Kind == "Crush" ? actor.AssignedSector : null);
        var duration = order.DurationTicks > 0 ? order.DurationTicks : Ticks(Rules.OverrideSeconds);
        if (order.Kind == "Crush")
            duration = Math.Min(duration, Ticks(Rules.CrushSeconds));
        actor.Order = new FieldOrder(order.Kind, sector, order.TypeId, order.TargetId, Tick + duration);
        actor.OrderDistance = 0;
        actor.CrushContacts.Clear();
        actor.CrushSweep = null;
        actor.ArrivedSector = null;
        ResetRoute(actor);
        if (order.Kind == "Crush")
        {
            actor.CrushReadyAt = Tick + Ticks(Rules.CrushCooldown);
            Emit("CrushStarted", actor, reason: sector);
        }
        Emit("TemporaryOrderStarted", actor, reason: order.Kind);
    }

    private void FinishOverride(Actor actor, string reason)
    {
        if (actor.Order is null)
            return;
        actor.Order = null;
        actor.ArrivedSector = null;
        actor.CrushContacts.Clear();
        actor.CrushSweep = null;
        ResetRoute(actor);
        Emit("TemporaryOrderEnded", actor, reason: reason);
    }

    private void TickWeapon(Actor actor)
    {
        var ability = actor.Unit!.Ability;
        if (ability is null)
            return;
        if (actor.Burst is { } burst)
        {
            if (burst.Until <= Tick)
                actor.Burst = null;
            else if (Tick % Math.Max(1, Rules.TickRate / 4) == 0)
                BurnBurst(actor, burst, ability);
            return;
        }
        if (actor.ReadyAt > Tick)
            return;

        Actor[] candidates;
        if (actor.Order is { Kind: "Fire" } order)
        {
            candidates = GroupFor(actor, order.Sector, candidate =>
                order.TargetId != 0 ? candidate.Id == order.TargetId
                : order.TargetType is null || (order.TargetType == "boss" ? candidate.Enemy!.Boss : candidate.TypeId == order.TargetType));
        }
        else
        {
            if (actor.Order is null && ProgramFor(actor.Id) is { } program && program.Plan.Rules.Length > 0)
                return;
            candidates = GroupFor(actor, null);
        }
        if (candidates.Length == 0)
            return;
        if (actor.TypeId == "infantry" && actor.LastSpotted != candidates[0].Id)
        {
            actor.LastSpotted = candidates[0].Id;
            Emit("TargetSpotted", actor, [candidates[0].Id]);
        }
        ExecuteAbility(actor, candidates, 0, 0);
    }

    private Actor[] InRange(Actor actor, string? sector)
        => actors.Values.Where(target => target.Enemy is not null && CanTarget(actor, target) && InSector(target, sector))
            .OrderBy(target => DistanceSquared(actor.CenterX, actor.CenterZ, target.CenterX, target.CenterZ))
            .ThenBy(target => target.Id).ToArray();

    private bool InSector(Actor actor, string? sector) => sector is null || terrain.Sector(sector)?.Contains(actor.Anchor) == true;

    private Actor[] GroupFor(Actor actor, string? sector, Func<Actor, bool>? focus = null)
    {
        var ability = actor.Unit!.Ability!;
        var candidates = InRange(actor, sector);
        var centers = focus is null ? candidates : candidates.Where(focus).ToArray();
        if (centers.Length == 0)
            return [];
        var radius = Radius(actor.TypeId, ability);
        if (radius == 0)
            return [centers[0]];

        Actor[] best = [];
        foreach (var center in centers)
        {
            var cluster = new[] { center }.Concat(candidates.Where(target => target.Id != center.Id
                && DistanceSquared(center.CenterX, center.CenterZ, target.CenterX, target.CenterZ) <= radius * radius)).ToArray();
            if (cluster.Length > best.Length)
                best = cluster;
        }
        return best;
    }

    private bool CanTarget(Actor source, Actor target) => DistanceSquared(source.CenterX, source.CenterZ, target.CenterX, target.CenterZ)
        <= source.Range * source.Range && LineOfSight(source, target.CenterX, target.CenterZ, target.Height);

    private bool LineOfSight(Actor source, float x, float z, int height)
    {
        var dx = x - source.CenterX;
        var dz = z - source.CenterZ;
        var samples = Math.Max(1, (int)Math.Ceiling(Math.Max(Math.Abs(dx), Math.Abs(dz)) * 2));
        for (var i = 1; i < samples; i++)
        {
            var t = (float)i / samples;
            var cell = new Cell((int)MathF.Floor(source.CenterX + dx * t), (int)MathF.Floor(source.CenterZ + dz * t));
            if (!terrain.Inside(cell))
                return false;
            var eye = source.Height + 0.65f + (height - source.Height) * t;
            if (terrain.HeightAt(cell) + (terrain.Opaque(cell) ? 1 : 0) > eye)
                return false;
            if (actors.Values.Any(actor => actor.Id != source.Id && actor.Id != source.Support && actor.Unit is { Platform: true }
                && actor.Support == 0 && actor.Height + 1 > eye
                && RouteSearch.Intersects(cell, 1, 1, actor.Anchor, actor.Width, actor.Depth)))
                return false;
        }
        return true;
    }

    private bool ExecuteAbility(Actor source, Actor[] targets, long chain, int depth, bool restricted = false)
    {
        if (targets.Length == 0 || !source.Active || source.ReadyAt > Tick || Incapacitated(source) || source.Burst is not null)
            return false;
        var ability = source.Unit!.Ability!;
        var action = ++actionSerial;
        source.ReadyAt = Tick + Ticks(ability.Cooldown * Factor(source.TypeId, "Cooldown"));
        var statusSeconds = ability.StatusSeconds * Factor(source.TypeId, "StatusSeconds");
        var primary = targets[0];
        source.AttackTarget = primary.Id;
        var ids = targets.Select(target => target.Id).ToArray();
        switch (ability.Opcode)
        {
            case "Explosion":
                Emit("ShotFired", source, ids, chain, action, chainDepth: depth);
                projectiles.Enqueue(new Projectile(source.Id, ids, primary.CenterX, primary.CenterZ,
                    Tick + Math.Max(1, Ticks(ability.Duration)), chain, action, depth, ability, Radius(source.TypeId, ability), statusSeconds, restricted));
                break;
            case "Freeze":
                Emit("CryoPulseExecuted", source, ids, chain, action, chainDepth: depth);
                var frozen = new List<int>();
                var immune = new List<int>();
                foreach (var target in targets)
                {
                    Hurt(target, ability.Damage, ability.DamageType, source, action, chain);
                    if (!actors.ContainsKey(target.Id))
                        continue;
                    if (target.Enemy!.StatusResistances.GetValueOrDefault("Frozen", 1) == 0)
                        immune.Add(target.Id);
                    else if (ApplyStatus(target, "Frozen", statusSeconds, source.Id))
                        frozen.Add(target.Id);
                }
                if (frozen.Count > 0)
                    Emit("TargetsFrozen", source, frozen.ToArray(), chain, action, chainDepth: depth);
                if (immune.Count > 0)
                    Emit("ColdImmuneTargetDetected", source, immune.ToArray(), chain, action);
                break;
            case "Pull":
                PullTargets(source, targets, ability, statusSeconds, chain, action, depth);
                break;
            case "Flame":
                Emit("BurstStarted", source, ids, chain, action);
                source.Burst = new Burst(primary.Id, primary.CenterX, primary.CenterZ, Tick + Ticks(ability.Duration), chain, action, depth,
                    restricted ? ids : null, []);
                BurnBurst(source, source.Burst, ability);
                break;
            case "Shot":
                Emit("ShotFired", source, [primary.Id], chain, action, chainDepth: depth);
                Hurt(primary, ability.Damage, ability.DamageType, source, action, chain);
                break;
        }
        return true;
    }

    private void ResolveProjectiles()
    {
        while (projectiles.TryPeek(out var projectile) && projectile.Due <= Tick)
        {
            projectiles.Dequeue();
            var source = actors.GetValueOrDefault(projectile.SourceId);
            var radiusSquared = projectile.Radius * projectile.Radius;
            var hit = actors.Values.Where(target => target.Enemy is not null
                && (!projectile.Restricted || projectile.TargetIds.Contains(target.Id))
                && DistanceSquared(projectile.X, projectile.Z, target.CenterX, target.CenterZ) <= radiusSquared).ToArray();
            foreach (var target in hit)
            {
                Hurt(target, projectile.Ability.Damage, projectile.Ability.DamageType, source, projectile.Action, projectile.Chain);
                if (actors.ContainsKey(target.Id))
                    ApplyStatus(target, "Stunned", projectile.StatusSeconds, projectile.SourceId);
            }
            Emit("ProjectileImpact", source, hit.Select(target => target.Id).ToArray(), projectile.Chain, projectile.Action,
                reason: hit.Length == 0 ? "Снаряд не задел цели." : null, chainDepth: projectile.Depth);
        }
    }

    private void PullTargets(Actor source, Actor[] targets, AbilityDefinition ability, float statusSeconds, long chain, long action, int depth)
    {
        var x = targets[0].CenterX;
        var z = targets[0].CenterZ;
        var pulled = new List<int>();
        foreach (var target in targets.Skip(1).Take(RoundStat(ability.MaxTargets * Factor(source.TypeId, "MaxTargets"))))
        {
            if (target.Enemy!.StatusResistances.GetValueOrDefault("Pull", 1) == 0 || target.Effects.ContainsKey("Rooted")
                || Incapacitated(target))
                continue;

            var destination = target.Anchor;
            var maximum = ability.Distance * ability.Distance;
            var best = DistanceSquared(target.CenterX, target.CenterZ, x, z);
            var pendingCells = new Queue<Cell>();
            var seen = new HashSet<Cell> { target.Anchor };
            pendingCells.Enqueue(target.Anchor);
            while (pendingCells.TryDequeue(out var current))
            {
                foreach (var offset in PullDirections)
                {
                    var step = new Cell(current.X + offset.X, current.Z + offset.Z);
                    if (seen.Contains(step) || DistanceSquared(step.X, step.Z, target.Anchor.X, target.Anchor.Z) > maximum
                        || !terrain.CanAdvance(current, step, target.Width, target.Depth)
                        || Occupants(step, target.Width, target.Depth).Any(other => other.Unit is not null))
                        continue;
                    seen.Add(step);
                    pendingCells.Enqueue(step);
                    var distance = DistanceSquared(step.X + target.Width / 2f, step.Z + target.Depth / 2f, x, z);
                    if (distance < best)
                    {
                        best = distance;
                        destination = step;
                    }
                }
            }
            if (destination == target.Anchor)
                continue;

            target.Anchor = destination;
            target.X = destination.X;
            target.Z = destination.Z;
            target.Height = terrain.HeightAt(destination);
            ResetRoute(target);
            ApplyStatus(target, "Rooted", statusSeconds, source.Id);
            pulled.Add(target.Id);
        }

        Emit(pulled.Count == 0 ? "PullFailed" : "GroupPulled", source, pulled.ToArray(), chain, action,
            pulled.Count == 0 ? "Ни одна цель не сместилась." : null, chainDepth: depth);
    }

    private static readonly Cell[] PullDirections = [new(-1, 0), new(1, 0), new(0, -1), new(0, 1)];

    private void BurnBurst(Actor source, Burst burst, AbilityDefinition ability)
    {
        var burning = new List<int>();
        var target = actors.GetValueOrDefault(burst.TargetId);
        var endX = target?.CenterX ?? burst.X;
        var endZ = target?.CenterZ ?? burst.Z;
        var dx = endX - source.CenterX;
        var dz = endZ - source.CenterZ;
        var distance = MathF.Sqrt(dx * dx + dz * dz);
        if (distance < 0.01f)
            return;
        var streamWidth = Radius(source.TypeId, ability);
        foreach (var enemy in InRange(source, null))
        {
            var offsetX = enemy.CenterX - source.CenterX;
            var offsetZ = enemy.CenterZ - source.CenterZ;
            if (burst.Targets is not null && !burst.Targets.Contains(enemy.Id)
                || dx * offsetX + dz * offsetZ <= 0 || MathF.Abs(dx * offsetZ - dz * offsetX) > streamWidth * distance)
                continue;
            Hurt(enemy, ability.Damage, ability.DamageType, source, burst.Action, burst.Chain);
            if (actors.ContainsKey(enemy.Id) && burst.Affected.Add(enemy.Id)
                && ApplyStatus(enemy, "Burning", ability.StatusSeconds * Factor(source.TypeId, "StatusSeconds"), source.Id))
                burning.Add(enemy.Id);
        }
        if (burning.Count > 0)
            Emit("BurningApplied", source, burning.ToArray(), burst.Chain, burst.Action, chainDepth: burst.ChainDepth);
    }

    private void Hurt(Actor target, float amount, string? damageType, Actor? source, long action = 0, long chain = 0)
    {
        var resistance = damageType is null ? 1 : target.Enemy?.DamageResistances.GetValueOrDefault(damageType, 1) ?? 1;
        var damage = amount * resistance;
        if (damage <= 0)
            return;
        var before = target.Health;
        target.Health = Math.Max(0, target.Health - damage);
        if (target.Unit is not null && target.Support == 0)
            obstacleHealthRevision++;
        if (target.Unit is { Platform: true })
        {
            Emit("Damaged", target, source is null ? [] : [source.Id], chain, action, damageType);
            if (before >= target.MaxHealth * 0.5f && target.Health < target.MaxHealth * 0.5f)
                Emit("HpBelowThreshold", target, source is null ? [] : [source.Id], chain, action);
        }
        if (target.Health <= 0)
            Destroy(target, damageType ?? "FallDamage", source, action, chain);
    }

    private bool ApplyStatus(Actor target, string kind, float seconds, int sourceId)
    {
        var resistance = target.Enemy?.StatusResistances.GetValueOrDefault(kind, 1) ?? 1;
        var definition = Pack.StatusById[kind];
        var duration = Ticks(Math.Min(seconds * resistance, definition.MaxSeconds));
        if (duration <= 0)
            return false;
        var old = target.Effects.GetValueOrDefault(kind);
        var started = old?.StartedAt ?? Tick;
        var until = Math.Max(old?.Until ?? 0, Math.Min(Tick + duration, started + Ticks(definition.MaxSeconds)));
        if (old is not null && until == old.Until && old.Damage >= definition.Damage)
            return false;
        target.Effects[kind] = new Effect(kind, sourceId, started, until,
            old?.NextPulse ?? Tick + Ticks(definition.Interval), Math.Max(old?.Damage ?? 0, definition.Damage));
        if (kind is "Frozen" or "Stunned")
            target.Burst = null;
        return true;
    }

    private void TickEffects(Actor actor)
    {
        foreach (var effect in actor.Effects.Values.ToArray())
        {
            var definition = Pack.StatusById[effect.Kind];
            if (effect.Damage > 0 && effect.NextPulse <= Tick && effect.NextPulse <= effect.Until)
            {
                Hurt(actor, effect.Damage, definition.DamageType, actors.GetValueOrDefault(effect.SourceId));
                actor.Effects[effect.Kind] = effect with { NextPulse = effect.NextPulse + Ticks(definition.Interval) };
            }
            if (effect.Until <= Tick)
                actor.Effects.Remove(effect.Kind);
        }
    }

    private static bool Incapacitated(Actor actor) => actor.Effects.ContainsKey("Frozen") || actor.Effects.ContainsKey("Stunned");

    private static float DistanceSquared(float x, float z, float otherX, float otherZ) =>
        (otherX - x) * (otherX - x) + (otherZ - z) * (otherZ - z);
}
