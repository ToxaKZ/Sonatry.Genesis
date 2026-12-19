using Genesis.Simulation;
using System.Text.Json.Nodes;
using Xunit;

namespace Genesis.Simulation.Tests;

public sealed class MatchTests
{
    private static readonly ContentPack Pack = ContentPack.Load(Path.Combine(AppContext.BaseDirectory, "Content"));
    private const string Player = "player-1";
    private int commands;

    [Fact]
    public void SelectedPlacementIsImmutableAndChargesOnce()
    {
        var match = Lobby(delay: 1.5);
        var initial = match.Snapshot().Materials;
        var incomplete = match.Preview(new GameOrder(Player, "Build", "thunder"));
        Assert.Equal("MissingSector", incomplete.Code);

        var prepared = Preview(match, new GameOrder(Player, "Build", "thunder", "A12"));
        var accepted = match.Schedule("test-build", prepared);
        Assert.Equal(accepted.ApplyAtTick, match.Schedule("test-build", prepared).ApplyAtTick);
        var race = match.Schedule("same-location", prepared);
        Assert.True(race.Ok);
        Assert.Equal(200, match.Snapshot().ReservedMaterials);
        Assert.Empty(match.Snapshot().Entities);

        Advance(match, 1.5);
        var constructed = Assert.Single(match.Snapshot().Entities);
        Assert.Equal(prepared.Placement!.X, constructed.X);
        Assert.Equal(prepared.Placement.Z, constructed.Z);
        Assert.Equal("Constructing", constructed.LifeState);
        Assert.Equal("PlacementChanged", match.Schedule("same-location", prepared).Code);
        Assert.Equal(initial - 100, match.Snapshot().Materials);
        Assert.Equal(0, match.Snapshot().ReservedMaterials);
        Assert.Contains(match.DrainEvents(), evt => evt.Kind == "NamingRequired" && evt.SourceEntityId == constructed.Id);

        Advance(match, 3);
        Assert.Equal("AwaitingCallsign", Assert.Single(match.Snapshot().Entities).LifeState);
        Apply(match, new GameOrder(Player, "Name", EntityId: constructed.Id, Callsign: "  Громила  "));
        var named = Assert.Single(match.Snapshot().Entities);
        Assert.Equal("Active", named.LifeState);
        Assert.Equal("Громила", named.Callsign);
        Assert.Equal(constructed.Id, named.Id);
    }

    [Fact]
    public void CancelReleasesAReservationOnce()
    {
        var match = Lobby(delay: 1.5);
        var prepared = Preview(match, new GameOrder(Player, "Build", "thunder", "A12", Callsign: "Тоха"));
        Assert.True(match.Schedule("build", prepared).Ok);
        Assert.True(match.Cancel(Player, "build").Ok);
        Assert.True(match.Cancel(Player, "build").Ok);
        Advance(match, 2);
        Assert.Empty(match.Snapshot().Entities);
        Assert.Equal(Pack.Rules.InitialMaterials, match.Snapshot().Materials);
        Assert.Equal(0, match.Snapshot().ReservedMaterials);
    }

    [Fact]
    public void ActivePlatformGrantsBonusesOnceAndFallsInPlace()
    {
        var match = Lobby();
        var wall = Build(match, "bastion", "B8", "Стена");
        var gun = Build(match, "thunder", null, "Тоха", wall.Id);
        Assert.Equal(225, gun.MaxHp);
        Assert.Equal(10.8f, gun.Range, 3);
        Assert.Equal(1, gun.Height);
        Apply(match, new GameOrder(Player, "Name", EntityId: gun.Id, Callsign: "Уступ"));
        Assert.Equal(225, match.Snapshot().Entities.Single(actor => actor.Id == gun.Id).MaxHp);

        Apply(match, new GameOrder(Player, "Dismantle", EntityId: wall.Id));
        var fallen = Assert.Single(match.Snapshot().Entities);
        Assert.Equal(gun.Id, fallen.Id);
        Assert.Equal(0, fallen.SupportEntityId);
        Assert.Equal(gun.X, fallen.X);
        Assert.Equal(gun.Z, fallen.Z);
        Assert.Equal(180, fallen.MaxHp);
        Assert.Equal(135, fallen.Hp);
        Assert.Equal(9f, fallen.Range);
        Assert.Equal("Stunned", Assert.Single(fallen.Statuses).Kind);
        Assert.Contains(match.DrainEvents(), evt => evt.Kind == "SupportDestroyed" && evt.TargetIds.Contains(gun.Id));
    }

    [Fact]
    public void ExplicitGroundChoiceResolvesSurfaceAmbiguity()
    {
        using var fixture = new ChangedContent();
        var compact = fixture.Load(game =>
        {
            var wall = game["units"]!.AsArray().Single(unit => unit!["id"]!.ToString() == "bastion")!;
            wall["width"] = 2;
            wall["depth"] = 2;
        });
        var match = Lobby(pack: compact);
        var support = Build(match, "bastion", "B8", "Стена");
        var order = new GameOrder(Player, "Build", "frost", "B8", Callsign: "Холод");
        Assert.Equal("NeedsSurface", match.Preview(order).Code);
        var ground = Preview(match, order with { GroundOnly = true });
        var roof = Preview(match, order with { SupportEntityId = support.Id });
        Assert.Equal("ground", ground.Placement!.SurfaceId);
        Assert.Equal(support.Id, roof.Placement!.SupportEntityId);
        Assert.Equal(40, ground.ConstructionTicks);
        Assert.Equal(ground.ConstructionTicks, roof.ConstructionTicks);
    }

    [Fact]
    public void InfantryRequiresBarracksAndBatchNamesAreAtomic()
    {
        var match = Lobby();
        Assert.Equal("NeedsBarracks", match.Preview(new GameOrder(Player, "Build", "infantry", "A12")).Code);
        var barracks = Build(match, "barracks", "A9", "Север");
        Apply(match, new GameOrder(Player, "Produce", EntityId: barracks.Id, Count: 2));
        Advance(match, 8.1);
        var tasks = match.Snapshot().NamingTasks!;
        Assert.Equal(2, tasks.Length);
        Assert.Equal("DuplicateCallsign", match.Preview(new GameOrder(Player, "NameBatch",
            Assignments: [new(tasks[0].EntityId, "Ёлка"), new(tasks[1].EntityId, "елка")])).Code);
        Assert.Equal(2, match.Snapshot().NamingTasks!.Length);
        Apply(match, new GameOrder(Player, "NameBatch", Assignments: [new(tasks[0].EntityId, "Лис"), new(tasks[1].EntityId, "Луна")]));
        Assert.Empty(match.Snapshot().NamingTasks!);
        var soldier = match.Snapshot().Entities.Single(actor => actor.Id == tasks[0].EntityId);
        Apply(match, new GameOrder(Player, "Move", Sector: "B10", EntityId: soldier.Id));
        Advance(match, 5);
        Assert.Equal("B10", match.Snapshot().Entities.Single(actor => actor.Id == soldier.Id).Sector);
    }

    [Fact]
    public void ValidatedChainUsesAffectedIdsAndReturnsToProgramAfterOverride()
    {
        var match = Lobby(preset: 1);
        var pull = Build(match, "vortex", "C5", "Яма");
        var frost = Build(match, "frost", "C6", "Мороз");
        var gun = Build(match, "thunder", "B5", "Тоха");
        var rules = new TacticRule[]
        {
            new("pull", "EnemyGroupInRange", 0, pull.Id, "pull_group", 60, 3),
            new("freeze", "GroupPulled", pull.Id, frost.Id, "freeze_pulse", 60),
            new("blast", "TargetsFrozen", frost.Id, gun.Id, "bombard", 60),
        };
        var plan = new TacticPlan("combo", 0, rules);
        var installOrder = new GameOrder(Player, "Install", Plan: plan);
        var preview = Preview(match, installOrder);
        var events = match.PreviewTactic(preview);
        var pulled = Assert.Single(events, evt => evt.Kind == "GroupPulled");
        var frozen = Assert.Single(events, evt => evt.Kind == "TargetsFrozen");
        var fired = Assert.Single(events, evt => evt.Kind == "ShotFired");
        Assert.Equal(pulled.TargetIds.Order(), frozen.TargetIds.Order());
        Assert.Equal(frozen.TargetIds.Order(), fired.TargetIds.Order());
        Assert.True(pulled.ChainId > 0);
        Assert.Equal(pulled.ChainId, fired.ChainId);
        Assert.DoesNotContain(match.DrainEvents(), evt => evt.Kind == "TargetsFrozen");

        Apply(match, installOrder);
        Assert.Equal("ProgramVersionConflict", match.Preview(installOrder).Code);
        var cyclic = plan with { BaseVersion = 1, Rules = [.. rules, new("loop", "ShotFired", gun.Id, pull.Id, "pull_group", 60)] };
        Assert.Equal("CyclicProgram", match.Preview(installOrder with { Plan = cyclic }).Code);
        var unknown = plan with { BaseVersion = 1, Rules = [rules[0] with { AbilityId = "arbitrary" }] };
        Assert.Equal("UnknownAbility", match.Preview(installOrder with { Plan = unknown }).Code);

        Apply(match, new GameOrder(Player, "Fire", TypeId: "boss", EntityId: gun.Id, DurationTicks: 10));
        Assert.Equal("Fire", match.Snapshot().Entities.Single(entity => entity.Id == gun.Id).TemporaryOrder);
        Advance(match, 1);
        Assert.Null(match.Snapshot().Entities.Single(entity => entity.Id == gun.Id).TemporaryOrder);
        Assert.Equal(1, Assert.Single(match.Snapshot().Programs).Plan.BaseVersion);
        Assert.Contains(match.DrainEvents(), evt => evt.Kind == "TemporaryOrderEnded" && evt.SourceEntityId == gun.Id);
    }

    [Fact]
    public void EnemyEventuallyDestroysCore()
    {
        var match = Lobby();
        Apply(match, new GameOrder(Player, "StartWave"));
        Advance(match, 100);
        var state = match.Snapshot();
        Assert.Equal("Defeat", state.Phase);
        Assert.Equal(0, state.CoreHp);
        Assert.Contains(match.DrainEvents(), evt => evt.Kind == "CoreDamaged");
    }

    [Fact]
    public void EnemyRoutePreviewDetoursAfterAWallAndShowsBothEntrancesForTheNextWave()
    {
        using var fixture = new ChangedContent();
        var pack = fixture.Load(game => ChangedContent.FirstSpawn(game, "runner", 17, 21));
        var match = Lobby(pack: pack);
        var straight = Assert.Single(match.Snapshot().EnemyRoutes!).Points;
        Assert.Equal(new EnemyRoutePoint(17.5f, 21.5f, 0), straight[0]);
        Assert.All(straight, point => Assert.Equal(21.5f, point.Z));

        var wall = Build(match, "bastion", "B6", "Стена");
        var detour = Assert.Single(match.Snapshot().EnemyRoutes!).Points;
        Assert.Contains(detour, point => point.Z != 21.5f);
        Apply(match, new GameOrder(Player, "Dismantle", EntityId: wall.Id));
        Advance(match, pack.Rules.RouteReviewSeconds);
        Assert.Equal(straight, Assert.Single(match.Snapshot().EnemyRoutes!).Points);

        Build(match, "thunder", "D5", "Молот");
        Apply(match, new GameOrder(Player, "StartWave"));
        Assert.Equal(straight[0], Assert.Single(match.Snapshot().EnemyRoutes!).Points[0]);
        Advance(match, 1);
        var intermission = match.Snapshot();
        Assert.Equal("Intermission", intermission.Phase);
        Assert.Equal(2, intermission.EnemyRoutes!.Length);
        Assert.Contains(intermission.EnemyRoutes, route => route.Points[0] == new EnemyRoutePoint(13.5f, 46.5f, 0));
    }

    [Fact]
    public void EnemyRoutePreviewKeepsTheRampOnBothSidesOfTheHeightChange()
    {
        using var fixture = new ChangedContent();
        var pack = fixture.Load(game =>
        {
            var map = game["maps"]![0]!;
            map["terrain"] = JsonNode.Parse("""[{"x":8,"z":0,"width":16,"depth":48,"height":1}]""");
            map["ramps"] = JsonNode.Parse("""[{"x":7,"z":20,"width":2,"depth":4}]""");
        });
        var match = Lobby(pack: pack);
        var route = Assert.Single(match.Snapshot().EnemyRoutes!).Points;
        Assert.Equal(new EnemyRoutePoint(22.5f, 9.5f, 1), route[0]);
        int bottom = Array.FindIndex(route, step => step.Height == 0);
        Assert.True(bottom > 0);
        Assert.Equal((8.5f, 1), (route[bottom - 1].X, route[bottom - 1].Height));
        Assert.Equal(7.5f, route[bottom].X);
        Assert.Equal(route[bottom - 1].Z, route[bottom].Z);
        Assert.InRange(route[bottom].Z, 20.5f, 23.5f);
    }

    [Fact]
    public void EnemyBitesThroughACompleteBlockadeBeforeCrossingIt()
    {
        using var fixture = new ChangedContent();
        var pack = fixture.Load(game =>
        {
            ChangedContent.FirstSpawn(game, "biter", 17, 21);
            var map = game["maps"]![0]!;
            map["spawns"]![1] = new System.Text.Json.Nodes.JsonObject { ["x"] = 14, ["z"] = 21 };
            map["terrain"] = System.Text.Json.Nodes.JsonNode.Parse("""
                [
                  {"x":0,"z":0,"width":24,"depth":20,"blocked":true},
                  {"x":0,"z":24,"width":24,"depth":24,"blocked":true}
                ]
                """);
            map["ramps"] = System.Text.Json.Nodes.JsonNode.Parse("[]");
        });
        var match = Lobby(pack: pack);
        Apply(match, new GameOrder(Player, "Build", "bastion", "B6"));
        Advance(match, 2);
        var wall = Assert.Single(match.Snapshot().Entities);
        Assert.Equal("AwaitingCallsign", wall.LifeState);
        Apply(match, new GameOrder(Player, "StartWave"));
        Advance(match, 8);
        var state = match.Snapshot();
        var attacking = Assert.Single(state.Entities, actor => actor.Team == "Enemy");
        Assert.Equal("AttackBlocker", attacking.NavigationState);
        Assert.True(attacking.X >= wall.X + wall.Width);
        Assert.True(state.Entities.Single(actor => actor.Id == wall.Id).Hp < wall.Hp);
        Advance(match, 16);
        Assert.DoesNotContain(match.Snapshot().Entities, actor => actor.Id == wall.Id);
        Assert.Contains(match.DrainEvents(), evt => evt.Kind == "Destroyed" && evt.SourceEntityId == wall.Id
            && evt.Reason == "PhysicalBite");
        Assert.True(match.Snapshot().CoreHp < Pack.Rules.CoreHp);
    }

    [Fact]
    public void RuntimeNoRouteEndsTheScenarioWithoutRewardOrRemovingTheEnemy()
    {
        using var fixture = new ChangedContent();
        var pack = fixture.Load(game => ChangedContent.FirstSpawn(game, "runner", 17, 21));
        // Bypass pack validation to exercise the independent in-match safeguard.
        pack.Maps[0] = pack.Maps[0] with { Terrain = [new Area(8, 0, 1, 48, Blocked: true)] };
        var match = Lobby(pack: pack);
        Apply(match, new GameOrder(Player, "StartWave"));
        Advance(match, 9.5);
        Assert.Equal("Wave", match.Snapshot().Phase);
        Advance(match, 0.6);
        var state = match.Snapshot();
        Assert.Equal("InvalidScenario", state.Phase);
        Assert.Equal(Pack.Rules.InitialMaterials, state.Materials);
        Assert.Equal("Enemy", Assert.Single(state.Entities).Team);
        Assert.NotNull(state.Diagnostic);
    }

    [Fact]
    public void ImmunityToColdDamageDoesNotMakeAThreatImmuneToFreezing()
    {
        using var fixture = new ChangedContent();
        var pack = fixture.Load(game =>
        {
            ChangedContent.FirstSpawn(game, "rime", 13, 17);
            var rime = game["enemies"]!.AsArray().Single(enemy => enemy!["id"]!.ToString() == "rime")!;
            rime["statusResistances"]!["Frozen"] = 1;
        });
        var match = Lobby(pack: pack);
        Build(match, "frost", "C5", "Холод");
        Apply(match, new GameOrder(Player, "StartWave"));
        var target = Assert.Single(match.Snapshot().Entities, actor => actor.Team == "Enemy");
        Assert.Equal(target.MaxHp, target.Hp);
        Assert.Equal("Frozen", Assert.Single(target.Statuses).Kind);
        Advance(match, 1);
        var unmoved = match.Snapshot().Entities.Single(actor => actor.Id == target.Id);
        Assert.Equal(target.X, unmoved.X);
        Assert.Equal(target.Z, unmoved.Z);
        Advance(match, 1.1);
        Assert.Empty(match.Snapshot().Entities.Single(actor => actor.Id == target.Id).Statuses);
    }

    [Fact]
    public void FireImmunityAndBurningImmunityBothKeepCoalUnaffected()
    {
        using var fixture = new ChangedContent();
        var pack = fixture.Load(game => ChangedContent.FirstSpawn(game, "coal", 13, 17));
        var match = Lobby(preset: 1, pack: pack);
        Build(match, "spark", "C5", "Огонь");
        Apply(match, new GameOrder(Player, "StartWave"));
        Advance(match, 1.25);
        var target = Assert.Single(match.Snapshot().Entities, actor => actor.Team == "Enemy");
        Assert.Equal(target.MaxHp, target.Hp);
        Assert.Empty(target.Statuses);
        Assert.Contains(match.DrainEvents(), evt => evt.Kind == "BurstStarted");
    }

    [Fact]
    public void ArtilleryStunsOnImpactAndNotOnLaunch()
    {
        using var fixture = new ChangedContent();
        var pack = fixture.Load(game =>
        {
            ChangedContent.FirstSpawn(game, "biter", 13, 17);
            // Keep the enemy alive so its post-impact movement can be inspected.
            game["enemies"]!.AsArray().Single(enemy => enemy!["id"]!.ToString() == "biter")!["hp"] = 100;
        });
        var match = Lobby(pack: pack);
        Build(match, "thunder", "C5", "Тоха");
        Apply(match, new GameOrder(Player, "StartWave"));
        var target = Assert.Single(match.Snapshot().Entities, actor => actor.Team == "Enemy");
        Assert.Equal(100, target.Hp);
        Assert.Empty(target.Statuses);
        Advance(match, 0.25);
        var hit = match.Snapshot().Entities.Single(actor => actor.Id == target.Id);
        Assert.Equal(55, hit.Hp);
        var stun = Assert.Single(hit.Statuses);
        Assert.Equal("Stunned", stun.Kind);
        Assert.Equal(12, stun.EndsAtTick - match.Tick);
        Assert.Contains(match.DrainEvents(), evt => evt.Kind == "ProjectileImpact" && evt.TargetIds.Contains(target.Id));
    }

    [Theory]
    [InlineData("runner", "EnemyCrushed")]
    [InlineData("armored", "CrushBlocked")]
    public void TankResolvesItsActualContactUsingTargetSize(string type, string outcome)
    {
        using var fixture = new ChangedContent();
        var pack = fixture.Load(game =>
        {
            ChangedContent.FirstSpawn(game, type, 9, 17);
            game["enemies"]!.AsArray().Single(enemy => enemy!["id"]!.ToString() == type)!["hp"] = 200;
        });
        var match = Lobby(pack: pack);
        var tank = Build(match, "tank", "A5", "Бублик");
        Apply(match, new GameOrder(Player, "StartWave"));
        Apply(match, new GameOrder(Player, "Crush", Sector: "D5", EntityId: tank.Id));
        Advance(match, 3);
        var events = match.DrainEvents();
        Assert.Contains(events, evt => evt.Kind == "CrushStarted" && evt.SourceEntityId == tank.Id);
        Assert.Contains(events, evt => evt.Kind == outcome && evt.SourceEntityId == tank.Id && evt.TargetIds.Length == 1);
        var live = match.Snapshot().Entities.Any(actor => actor.TypeId == type);
        Assert.Equal(type == "armored", live);
    }

    [Fact]
    public void GroupsFreezeMemberIdsAndRejectCommandsFromAnotherOwner()
    {
        var match = Lobby();
        var tank = Build(match, "tank", "A11", "Бублик");
        var second = Build(match, "tank", "A9", "Ремба");
        Apply(match, new GameOrder(Player, "DefineGroup", Callsign: "Север", MemberIds: [tank.Id, second.Id]));
        var group = Assert.Single(match.Snapshot().Groups!);
        var move = new GameOrder(Player, "GroupHold", Sector: "B9", GroupId: group.Id);
        var prepared = Preview(match, move);
        Assert.Equal(new[] { tank.Id, second.Id }, prepared.Order.MemberIds);
        Assert.Equal("GroupUnavailable", match.Preview(move with { OwnerId = "spectator" }).Code);
        Apply(match, new GameOrder(Player, "DefineGroup", Callsign: "Север", GroupId: group.Id, MemberIds: [second.Id]));
        Assert.Equal("GroupChanged", match.Schedule("obsolete-members", prepared).Code);
        Apply(match, move);
        var actors = match.Snapshot().Entities;
        Assert.Null(actors.Single(actor => actor.Id == tank.Id).TemporaryOrder);
        Assert.Equal("Hold", actors.Single(actor => actor.Id == second.Id).TemporaryOrder);
    }

    [Fact]
    public void RealBalancePermitsWinningBothMapsInTheSameRun()
    {
        var match = Lobby(preset: 1);
        Built("thunder", "B4", "B6", "A8", "C6");
        Built("frost", "B5", "A5");
        Built("bastion", "B7");
        Defend("tank");
        Built("thunder", "A7");
        Defend("bastion");
        Defend("vortex");

        var before = match.Snapshot();
        Assert.Equal("LevelComplete", before.Phase);
        var priorLevelDraft = new PreparedOrder(new GameOrder(Player, "StartWave"), before.LevelInstanceId);
        Apply(match, new GameOrder(Player, "NextLevel"));
        var newLevel = match.Snapshot();
        Assert.Equal("Loadout", newLevel.Phase);
        Assert.Equal(before.RunId, newLevel.RunId);
        Assert.Equal(before.Upgrades, newLevel.Upgrades);
        Assert.Equal(before.Seed, newLevel.Seed);
        Assert.Equal(Pack.Rules.InitialMaterials, newLevel.Materials);
        Assert.Empty(newLevel.Entities);
        Assert.Empty(newLevel.Programs);
        Assert.Equal("OldLevel", match.Schedule("previous-level", priorLevelDraft).Code);

        Apply(match, new GameOrder(Player, "Loadout", Deck: ["thunder", "frost", "spark", "barracks", "infantry", "bastion"]));
        Built("thunder", "B4", "B6", "A8");
        Built("frost", "B5");
        Built("spark", "A7");
        Built("barracks", "A4");
        var barracks = match.Snapshot().Entities.Single(actor => actor.TypeId == "barracks").Id;
        Recruit(2, "Тропа");
        Defend("infantry");
        Built("spark", "B7");
        Recruit(3, "Щит");
        Defend("barracks");
        Built("spark", "B7");
        Recruit(3, "Рубеж");
        Defend("frost");
        Assert.Equal("Victory", match.Snapshot().Phase);

        void Built(string type, params string[] sectors)
        {
            foreach (var sector in sectors)
                Apply(match, new GameOrder(Player, "Build", type, sector, Callsign: $"Маяк {commands}"));
        }

        void Recruit(int count, string callsign)
        {
            Advance(match, 5);
            Apply(match, new GameOrder(Player, "Rally", Sector: "A5", EntityId: barracks));
            Apply(match, new GameOrder(Player, "Produce", EntityId: barracks, Count: count,
                Callsign: string.Join(", ", Enumerable.Range(1, count).Select(index => $"{callsign} {index}"))));
        }

        void Defend(string upgradeType)
        {
            Apply(match, new GameOrder(Player, "StartWave"));
            for (var i = 0; i < 2000 && match.Snapshot().Phase == "Wave"; i++)
                match.Step();
            Assert.Equal("Intermission", match.Snapshot().Phase);
            Assert.Contains(match.DrainEvents(), evt => evt.Kind == "TargetKilled");
            var upgrade = match.Snapshot().Offers.Single(offer => offer.TypeId == upgradeType);
            Apply(match, new GameOrder(Player, "ChooseUpgrade", ChoiceId: upgrade.Id));
        }
    }

    private Match Lobby(double delay = 0, int preset = 0, ContentPack? pack = null)
    {
        var content = pack ?? Pack;
        var match = new Match(content, 22, delay);
        Apply(match, new GameOrder(Player, "Loadout", Deck: content.DeckPresets[preset]));
        return match;
    }

    private static PreparedOrder Preview(Match match, GameOrder order)
    {
        var result = match.Preview(order);
        Assert.True(result.Ok, result.Message);
        return Assert.IsType<PreparedOrder>(result.Prepared);
    }

    private void Apply(Match match, GameOrder order)
    {
        var id = $"cmd-{++commands}";
        var prepared = Preview(match, order);
        var result = match.Schedule(id, prepared);
        Assert.True(result.Ok, result.Message);
        while (match.Tick < result.ApplyAtTick)
            match.Step();
        result = match.Schedule(id, prepared);
        Assert.Equal("Applied", result.Code);
    }

    private EntityView Build(Match match, string type, string? sector, string name, int support = 0)
    {
        Apply(match, new GameOrder(Player, "Build", type, sector, Callsign: name, SupportEntityId: support));
        Advance(match, Pack.Units.Single(unit => unit.Id == type).BuildSeconds);
        return match.Snapshot().Entities.Single(actor => actor.Callsign == name);
    }

    private static void Advance(Match match, double seconds)
    {
        var ticks = (int)Math.Round(seconds * match.Pack.Rules.TickRate);
        for (var i = 0; i < ticks; i++)
            match.Step();
    }
}
