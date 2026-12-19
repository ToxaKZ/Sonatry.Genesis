using Genesis.Application;
using Genesis.Contracts;
using Genesis.Simulation;
using Xunit;
using Draft = Genesis.Contracts.DraftCard;

namespace Genesis.Integration.Tests;

public sealed class VoiceDialogueTests
{
    [Fact]
    public void DeckAndWaveAreScheduledFromVoiceWithoutConfirmation()
    {
        var game = new Fixture();
        var choice = game.Say("Колода Связка");
        choice.Command("Scheduled");
        Assert.DoesNotContain(choice.Messages, message => message is DialogueUpdate { draft: not null });
        Assert.Equal("Loadout", game.Match.Snapshot().Phase);
        game.Step();
        Assert.Equal(game.Match.Pack.DeckPresets[1], game.Match.Snapshot().Deck);
        Assert.Equal("Preparation", game.Match.Snapshot().Phase);
        game.Say("Начни волну").Command("Scheduled");
        game.Step();
        Assert.Equal("Wave", game.Match.Snapshot().Phase);
    }

    [Fact]
    public void TacticScreenOpensAndClosesWithSingularSpokenCommands()
    {
        var game = new Fixture();
        Assert.Equal("Tactic", game.Say("Покажи тактику").Dialogue("Info").view);
        Assert.Equal("Tactic", game.Say("Где тактика?").Dialogue("Info").view);
        Assert.Equal("CloseTactic", game.Say("Закрой тактику").Dialogue("Info").view);
    }

    [Fact]
    public void OldDraftCannotBuildAfterSpokenRotation()
    {
        var game = new Fixture();
        game.Loadout();
        var original = game.Propose(new OrderInput { kind = "Build", typeId = "thunder", sector = "A12" }).Draft();
        var rotated = game.Say("Поверни на 90 градусов", original.draftId).Draft();
        Assert.Equal(original.draftId, rotated.draftId);
        Assert.Equal(original.draftRevision + 1, rotated.draftRevision);
        Assert.Equal(90, rotated.placement.rotation);
        game.Confirm(original).Command("DraftConflict");
        game.Confirm(rotated).Command("Scheduled");
        game.Step();
        var actor = Assert.Single(game.Match.Snapshot().Entities);
        Assert.Equal(rotated.placement.x, actor.X);
        Assert.Equal(rotated.placement.z, actor.Z);
        Assert.Equal(90, actor.Rotation);
    }

    [Fact]
    public void ExpiredDiagnosticDraftDoesNotReserveOrConstruct()
    {
        var game = new Fixture();
        game.Loadout();
        var card = game.Propose(new OrderInput { kind = "Build", typeId = "thunder", sector = "A12" }).Draft();
        for (long i = game.Match.Tick; i <= card.expiresAtTick; i++)
            game.Step();
        game.Confirm(card).Command("DraftConflict");
        Assert.Equal(600, game.Match.Snapshot().Materials);
        Assert.Empty(game.Match.Snapshot().Entities);
    }

    [Fact]
    public void RepeatedVoicePacketsAndOldSectorRepliesDoNotBuildTwice()
    {
        var game = new Fixture();
        game.Loadout();
        var question = game.Say("Построй Гром").Dialogue("NeedsClarification");
        string id = Guid.NewGuid().ToString("N");
        game.Say("Альфа двенадцать", question.dialogueId, id).Command("Scheduled");
        game.Say("Альфа двенадцать", question.dialogueId, id).Command("Scheduled");
        game.Say("Альфа двенадцать", question.dialogueId).Dialogue("Expired");
        Assert.DoesNotContain(game.Say("Да").Messages, message => message is CommandUpdate);
        game.Step();
        var actor = Assert.Single(game.Match.Snapshot().Entities);
        Assert.Equal(("thunder", "A12"), (actor.TypeId, actor.Sector));
        Assert.Equal(500, game.Match.Snapshot().Materials);
        game.Say("Начни волну", question.dialogueId).Command("Scheduled");
        game.Step();
        Assert.Equal("Wave", game.Match.Snapshot().Phase);
    }

    [Fact]
    public void ShortOrderCanInterruptAndResumeThePreviousDialogue()
    {
        var game = new Fixture();
        game.Loadout();
        game.Say("Построй Гром в A12, назови Тоха").Command("Scheduled");
        game.Step(80);
        var question = game.Say("Построй Мороз").Dialogue("NeedsClarification");
        Assert.Equal("sector", question.missing);
        var fire = game.Say("Тоха, веди огонь в D6", question.dialogueId).Command("Scheduled");
        Assert.NotEqual(question.dialogueId, fire.draftId);
        var resumed = game.Say("Продолжить").Dialogue("NeedsClarification");
        Assert.Equal(question.dialogueId, resumed.dialogueId);
        var frost = game.Say("Чарли 5", resumed.dialogueId).Command("Scheduled");
        Assert.Equal(question.dialogueId, frost.draftId);
        game.Step();
        Assert.Contains(game.Match.Snapshot().Entities, entity => entity.TypeId == "frost" && entity.Sector == "C5");
    }

    [Theory]
    [InlineData("псотрой гром ц 4, назови его Хуй", true)]
    [InlineData("Построй Гром, цэ четыре, назови его Хуй", false)]
    public void BuildPreservesTheSpokenCallsignWithAndWithoutTheCompiler(string phrase, bool usesCompiler)
    {
        var compiler = new RecordingCompiler(_ => new Intent("Build", 0, "thunder", "C4", "Хуи", 0, 0, 1, "", []));
        var game = new Fixture(compiler);
        game.Loadout();

        var result = game.Say(phrase);
        if (usesCompiler)
        {
            result.Dialogue("Resolving");
            var request = Assert.Single(compiler.Requests);
            Assert.Equal(phrase, request.Text);
            Assert.Contains("C4", request.MentionedSectors!);
        }
        else
        {
            result.Command("Scheduled");
        }

        game.Step(64);
        var tower = Assert.Single(game.Match.Snapshot().Entities);
        Assert.Equal(("thunder", "C4", "Хуй", "Active"), (tower.TypeId, tower.Sector, tower.Callsign, tower.LifeState));
        Assert.Equal(usesCompiler ? 1 : 0, compiler.Requests.Count);
    }

    [Fact]
    public void ScopedTypedRenameTreatsTheTextAsTheSelectedTowersLiteralCallsign()
    {
        var game = new Fixture();
        game.Loadout();
        game.Say("Построй Гром в D3, назови Молот").Command("Scheduled");
        game.Step(62);
        var tower = Assert.Single(game.Match.Snapshot().Entities);
        var unrelated = game.Say("Построй Мороз").Dialogue("NeedsClarification");

        game.Say("Назови Вихрь", unrelated.dialogueId, scope: "towerName", entityId: tower.Id, origin: "text")
            .Command("ScopeMismatch");
        game.Say("Назови Вихрь", scope: "towerName", entityId: tower.Id, origin: "text").Command("Scheduled");
        game.Step();

        Assert.Equal("Назови Вихрь", Assert.Single(game.Match.Snapshot().Entities).Callsign);
        Assert.Equal(unrelated.dialogueId, game.Say("Продолжить").Dialogue("NeedsClarification").dialogueId);
        game.Say("Переименуй его в Вихрь", scope: "towerName", entityId: tower.Id).Command("Scheduled");
        game.Step();
        Assert.Equal("Вихрь", Assert.Single(game.Match.Snapshot().Entities).Callsign);
    }

    [Fact]
    public void ScopedTowerOrderCanClarifyFireButCannotSwitchTowersOrBuild()
    {
        var compiler = new RecordingCompiler(_ => new Intent("Build", 0, "thunder", "A8", "", 0, 0, 0, "", []));
        var (game, frost, thunder) = FourNamedTowers(compiler);

        game.Say("Стреляй в Дельта три", scope: "towerOrder", entityId: thunder).Command("Scheduled");
        game.Step();
        Assert.Equal("Fire", game.Match.Snapshot().Entities.Single(entity => entity.Id == thunder).TemporaryOrder);
        Assert.Null(game.Match.Snapshot().Entities.Single(entity => entity.Id == frost).TemporaryOrder);
        game.Say("Построй Гром в A8", scope: "towerOrder", entityId: thunder).Command("ScopedOrderUnavailable");
        game.Say("Морозилка, стреляй в Дельта три", scope: "towerOrder", entityId: thunder).Command("ScopedOrderUnavailable");

        var question = game.Say("Стреляй", scope: "towerOrder", entityId: thunder).Dialogue("NeedsClarification");
        Assert.Equal("sector", question.missing);
        game.Say("Дельта три", question.dialogueId, scope: "towerOrder", entityId: frost).Command("ScopeMismatch");
        game.Say("Дельта три", question.dialogueId).Command("ScopeMismatch");
        game.Say("Начни волну", question.dialogueId).Command("Scheduled");
        game.Step();
        Assert.Equal("Wave", game.Match.Snapshot().Phase);
        game.Say("Дельта три", question.dialogueId, scope: "towerOrder", entityId: thunder).Command("Scheduled");
        game.Step();
        Assert.Empty(compiler.Requests);

        game.Say("Сосредоточь огонь в районе точки", scope: "towerOrder", entityId: thunder).Dialogue("Resolving");
        game.Step(2);
        Assert.Equal(thunder, Assert.Single(compiler.Requests).SelectedEntity);
        Assert.Equal(4, game.Match.Snapshot().Entities.Count(entity => entity.Team == "Player"));
    }

    [Fact]
    public void ACompiledVoiceTacticIsInstalledAndCanBeTestedWithoutConfirmation()
    {
        var game = new Fixture(new FreezeVolleyCompiler());
        game.Loadout();
        game.Say("Построй Гром в D3, назови Молот").Command("Scheduled");
        game.Say("Построй Мороз в E3, назови Север").Command("Scheduled");
        game.Step(62);
        var units = game.Match.Snapshot().Entities.ToDictionary(unit => unit.TypeId);

        game.Say("Гром стреляет по врагам после заморозки Морозом").Dialogue("Resolving");
        game.Step(2);
        var program = Assert.Single(game.Match.Snapshot().Programs);
        var rule = Assert.Single(program.Plan.Rules);
        Assert.Equal("TargetsFrozen", rule.Event);
        Assert.Equal(units["frost"].Id, rule.SourceEntityId);
        Assert.Equal(units["thunder"].Id, rule.EntityId);
        Assert.Contains("пробн", game.Say("Проверь тактику").Dialogue("Info").message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, Assert.Single(game.Match.Snapshot().Programs).Plan.BaseVersion);
    }

    [Fact]
    public void ShortTacticBindsTheExactCallsignsEvenIfTheCompilerAsksWhoActs()
    {
        var compiler = new RecordingCompiler(_ => new Intent("Clarify", 0, "", "", "", 0, 0, 0, "entity", [],
            TacticName: "Холодный залп"));
        var (game, frost, thunder) = FourNamedTowers(compiler);

        game.Say("Сделай новую тактику. Морозилка морозит, Громила стреляет по замороженным").Dialogue("Resolving");

        AssertGroundedVolley(game, compiler, frost, thunder, "Холодный залп");
    }

    [Fact]
    public void ClarifyingTheMissingActionKeepsBothRecognizedCallsigns()
    {
        var compiler = new RecordingCompiler(context =>
        {
            var decoyFrost = context.Units.Single(unit => unit.Name == "холодильник");
            var decoyThunder = context.Units.Single(unit => unit.Name == "малыш");
            return new Intent("Install", 0, "", "", "", 0, 0, 0, "",
                [
                    new(decoyThunder.Id, "bombard", 0, "EnemyGroupInRange", 1, "", 3, true),
                    new(decoyFrost.Id, "freeze_pulse", decoyThunder.Id, "ShotFired", 1, "", 3, true)
                ], TacticName: "Ледяная очередь");
        });
        var (game, frost, thunder) = FourNamedTowers(compiler);

        var question = game.Say("Сделай новую тактику. Морозилка морозит, Громила").Dialogue("NeedsClarification");
        Assert.Equal("tacticAction", question.missing);
        Assert.Contains("Громила", question.message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(compiler.Requests);

        var processing = game.Say("Стреляй по замороженным", question.dialogueId).Dialogue("Resolving");
        Assert.Equal(question.dialogueId, processing.dialogueId);
        AssertGroundedVolley(game, compiler, frost, thunder, "Ледяная очередь");
    }

    private static (Fixture Game, int Frost, int Thunder) FourNamedTowers(RecordingCompiler compiler)
    {
        var game = new Fixture(compiler);
        game.Loadout();
        foreach (string order in new[]
        {
            "Построй Мороз в E3, назови морозилка",
            "Построй Гром в D3, назови громила",
            "Построй Мороз в B3, назови холодильник",
            "Построй Гром в A3, назови малыш"
        })
            game.Say(order).Command("Scheduled");
        game.Step(62);
        var towers = game.Match.Snapshot().Entities;
        Assert.Equal(4, towers.Length);
        Assert.All(towers, tower => Assert.Equal("Active", tower.LifeState));
        return (game, towers.Single(tower => tower.Callsign == "морозилка").Id,
            towers.Single(tower => tower.Callsign == "громила").Id);
    }

    private static void AssertGroundedVolley(Fixture game, RecordingCompiler compiler, int frost, int thunder, string name)
    {
        var request = Assert.Single(compiler.Requests);
        Assert.Collection(request.CallsignMentions!,
            mention => Assert.Equal(("морозилка", frost), (mention.Text, mention.EntityId)),
            mention => Assert.Equal(("громила", thunder), (mention.Text, mention.EntityId)));
        var freeze = (frost, "freeze_pulse", 0, "EnemyGroupInRange");
        var shot = (thunder, "bombard", frost, "TargetsFrozen");
        Assert.Collection(request.GroundedRules!,
            rule => Assert.Equal(freeze, (rule.Actor, rule.Ability, rule.After, rule.Trigger)),
            rule => Assert.Equal(shot, (rule.Actor, rule.Ability, rule.After, rule.Trigger)));

        game.Step(2);
        var plan = Assert.Single(game.Match.Snapshot().Programs).Plan;
        Assert.Equal(name, plan.Name);
        Assert.Collection(plan.Rules,
            rule => Assert.Equal(freeze, (rule.EntityId, rule.AbilityId, rule.SourceEntityId, rule.Event)),
            rule => Assert.Equal(shot, (rule.EntityId, rule.AbilityId, rule.SourceEntityId, rule.Event)));
    }

    [Fact]
    public void VoiceCanOpenEditAndRenameOneOfTwoNamedTactics()
    {
        var compiler = new RecordingCompiler(context =>
        {
            if (context.Text.StartsWith("Переименуй", StringComparison.Ordinal))
                return new Intent("RenameTactic", 0, "", "", "", 0, 0, 0, "", [], TacticName: "Ночной залп");

            var thunder = context.Units.Single(unit => unit.Name == "Молот");
            bool editing = context.Program is not null;
            return new Intent("Install", 0, "", "", "", 0, 0, 0, "",
                [new(thunder.Id, thunder.Ability, 0, "EnemyGroupInRange", editing ? 3 : 1, "", 3, true)],
                TacticName: editing ? "Неточное название" : "Точный залп");
        });
        var game = new Fixture(compiler);
        game.Loadout();
        game.Say("Построй Гром в D3, назови Рубеж").Command("Scheduled");
        game.Say("Построй Гром в C4, назови Молот").Command("Scheduled");
        game.Step(62);

        var other = game.Match.Snapshot().Entities.Single(unit => unit.Callsign == "Рубеж");
        var otherPlan = new Genesis.Simulation.TacticPlan("reserve", 0,
            [new("reserve-shot", "EnemyGroupInRange", 0, other.Id, "bombard", 60)], "Ранний залп");
        var ready = game.Match.Preview(new("player-1", "Install", Plan: otherPlan));
        Assert.True(ready.Ok, ready.Message);
        Assert.True(game.Match.Schedule("install-reserve", ready.Prepared!).Ok);
        game.Step();

        game.Say("Когда враг в радиусе, Молот, стреляй").Dialogue("Resolving");
        game.Step(2);
        var created = game.Match.Snapshot().Programs.Single(program => program.Plan.ProgramId != otherPlan.ProgramId).Plan;
        Assert.Equal("Точный залп", created.Name);
        Assert.Equal(1, created.BaseVersion);
        Assert.Equal(1, Assert.Single(created.Rules).GroupSize);
        var shown = game.Say("Покажи тактику Точный залп").Dialogue("Info");
        Assert.Equal(("Tactic", created.ProgramId), (shown.view, shown.viewId));

        game.Say("Измени тактику Точный залп, жди троих врагов").Dialogue("Resolving");
        game.Step(2);
        var edited = game.Match.Snapshot().Programs.Single(program => program.Plan.ProgramId == created.ProgramId).Plan;
        Assert.Equal(created.Name, edited.Name);
        Assert.Equal(2, edited.BaseVersion);
        Assert.Equal(3, Assert.Single(edited.Rules).GroupSize);

        game.Say("Переименуй тактику Точный залп в Ночной залп").Dialogue("Resolving");
        game.Step(2);
        var named = game.Match.Snapshot().Programs.Single(program => program.Plan.ProgramId == created.ProgramId).Plan;
        Assert.Equal("Ночной залп", named.Name);
        Assert.Equal(3, named.BaseVersion);
        Assert.Equal(edited.Rules, named.Rules);
        Assert.Equal(created.ProgramId, game.Say("Покажи тактику Ночной залп").Dialogue("Info").viewId);
        Assert.Equal(1, game.Match.Snapshot().Programs.Single(program => program.Plan.ProgramId == otherPlan.ProgramId).Plan.BaseVersion);
        Assert.Collection(compiler.Requests,
            request => Assert.Null(request.Program),
            request => Assert.Equal(created.ProgramId, Assert.IsType<Genesis.Simulation.TacticPlan>(request.Program).ProgramId),
            request => Assert.Equal(edited.BaseVersion, Assert.IsType<Genesis.Simulation.TacticPlan>(request.Program).BaseVersion));
    }

    [Fact]
    public void ScopedTacticEditsAndTrialsOnlyTheSelectedProgram()
    {
        var compiler = new RecordingCompiler(context =>
        {
            if (context.Text.StartsWith("Переименуй", StringComparison.Ordinal))
                return new Intent("RenameTactic", 0, "", "", "", 0, 0, 0, "", [], TacticName: "Холодный рубеж");
            var frost = context.Units.Single(unit => unit.Name == "морозилка");
            return new Intent("Install", 0, "", "", "", 0, 0, 0, "",
                [new(frost.Id, "freeze_pulse", 0, "EnemyGroupInRange", 2, "", 0, true)],
                TacticName: "Ненужное новое имя");
        });
        var (game, frost, thunder) = FourNamedTowers(compiler);
        var mortar = game.Match.Snapshot().Entities.Single(entity => entity.Callsign == "малыш");
        var decoy = new Genesis.Simulation.TacticPlan("reserve", 0,
            [new("reserve-shot", "EnemyGroupInRange", 0, mortar.Id, "bombard", 60)], "Резерв");
        var shot = new Genesis.Simulation.TacticRule("follow", "TargetsFrozen", frost, thunder, "bombard", 60);
        var selected = new Genesis.Simulation.TacticPlan("volley", 0,
            [new("root", "EnemyGroupInRange", 0, frost, "freeze_pulse", 80), shot], "Стужа");
        foreach (var plan in new[] { decoy, selected })
        {
            var preview = game.Match.Preview(new("player-1", "Install", Plan: plan));
            Assert.True(preview.Ok, preview.Message);
            Assert.True(game.Match.Schedule($"test-{plan.ProgramId}", preview.Prepared!).Ok);
        }
        game.Step();

        game.Say("Жди двоих врагов", scope: "tactic", programId: selected.ProgramId).Dialogue("Resolving");
        var request = Assert.Single(compiler.Requests);
        Assert.Equal(selected.ProgramId, Assert.IsType<Genesis.Simulation.TacticPlan>(request.Program).ProgramId);
        game.Step(2);
        var installed = game.Match.Snapshot().Programs.Single(program => program.Plan.ProgramId == selected.ProgramId).Plan;
        Assert.Equal(("Стужа", 2), (installed.Name, installed.BaseVersion));
        Assert.Equal(new[] { selected.Rules[0] with { GroupSize = 2 }, shot }, installed.Rules);
        Assert.Equal(1, game.Match.Snapshot().Programs.Single(program => program.Plan.ProgramId == decoy.ProgramId).Plan.BaseVersion);

        var trial = game.Say("Проверь", scope: "tactic", programId: selected.ProgramId).Dialogue("Info");
        Assert.Equal(("TacticTrial", selected.ProgramId), (trial.view, trial.viewId));
        Assert.Contains("пробн", trial.message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(compiler.Requests);

        game.Say("Переименуй в Холодный рубеж", scope: "tactic", programId: selected.ProgramId).Dialogue("Resolving");
        game.Step(2);
        var renamed = game.Match.Snapshot().Programs.Single(program => program.Plan.ProgramId == selected.ProgramId).Plan;
        Assert.Equal(("Холодный рубеж", 3), (renamed.Name, renamed.BaseVersion));
        Assert.Equal(installed.Rules, renamed.Rules);
        Assert.Equal(1, game.Match.Snapshot().Programs.Single(program => program.Plan.ProgramId == decoy.ProgramId).Plan.BaseVersion);
    }

    [Fact]
    public void AutomaticArtilleryReportsItsLiveTargetUntilTheTargetDies()
    {
        var game = new Fixture();
        game.Loadout();
        game.Say("Построй Гром в D3, назови Молот").Command("Scheduled");
        game.Step(62);
        Assert.Null(Assert.Single(game.Match.Snapshot().Entities).TargetId);

        game.Say("Начни волну").Command("Scheduled");
        game.Step();
        var first = game.Match.Snapshot().Entities;
        var target = Assert.Single(first, unit => unit.Team == "Enemy");
        Assert.Equal(target.Id, Assert.Single(first, unit => unit.TypeId == "thunder").TargetId);
        game.Step(6);
        var afterImpact = Assert.Single(game.Match.Snapshot().Entities);
        Assert.Null(afterImpact.TargetId);
        Assert.True(afterImpact.ReadyAtTick > game.Match.Tick);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FirstWaveAllowsDefaultFireButDoesNotMeetAProgramThatWaitsForTwoEnemies(bool waitForGroup)
    {
        var game = new Fixture();
        game.Loadout("Связка");
        foreach (string phrase in new[]
        {
            "Построй Гром в D3, назови Молот",
            "Построй Мороз в E3, назови Север",
            "Построй Воронку в E4, назови Омут"
        })
            game.Say(phrase).Command("Scheduled");
        game.Step(62);
        var units = game.Match.Snapshot().Entities.ToDictionary(entity => entity.TypeId);
        int thunder = units["thunder"].Id;
        int frost = units["frost"].Id;
        int vortex = units["vortex"].Id;
        if (waitForGroup)
        {
            var plan = new Genesis.Simulation.TacticPlan("wait-for-group", 0,
            [
                new("pull", "EnemyGroupInRange", 0, vortex, "pull_group", 60, GroupSize: 2),
                new("freeze", "GroupPulled", vortex, frost, "freeze_pulse", 60),
                new("shot", "TargetsFrozen", frost, thunder, "bombard", 60)
            ]);
            var preview = game.Match.Preview(new("player-1", "Install", Plan: plan));
            Assert.True(preview.Ok, preview.Message);
            Assert.True(game.Match.Schedule("group-test", preview.Prepared!).Ok);
            game.Step();
        }

        game.Say("Начни волну").Command("Scheduled");
        bool sawOneTarget = false;
        for (int i = 0; i < 300; i++)
        {
            game.Step();
            if (waitForGroup && !sawOneTarget)
                sawOneTarget = game.Match.Snapshot().Programs[0].RuleStatuses[0] == "Целей в группе: 1 из 2";
        }
        if (waitForGroup)
        {
            Assert.True(sawOneTarget);
            Assert.DoesNotContain(game.Events, entry => entry.Kind is "GroupPulled" or "TargetsFrozen" or "ShotFired");
        }
        else
        {
            Assert.Contains(game.Events, entry => entry.Kind == "ProjectileImpact" && entry.SourceEntityId == thunder && entry.TargetIds.Length > 0);
        }
    }

    [Fact]
    public void NegationDoesNotBecomeAScheduledFireOrder()
    {
        var game = new Fixture();
        game.Loadout();
        var outcome = game.Say("Нет, не стреляй по боссу").Dialogue("Info");
        Assert.StartsWith("Запрет", outcome.message);
        Assert.Null(outcome.draft);
    }

    [Fact]
    public void IceAndArtilleryRadioEventsCarryTheSameChainInAGroupedEnemyWave()
    {
        var game = new Fixture();
        game.Loadout("Связка");
        foreach (string words in new[]
        {
            "Построй Гром в D3, назови Молот",
            "Построй Мороз в Эха три, назови Север",
            "Построй Воронка в E4, назови Омут"
        })
        {
            game.Say(words).Command("Scheduled");
            game.Step(62);
        }
        var units = game.Match.Snapshot().Entities.ToDictionary(entity => entity.TypeId);
        var plan = new Genesis.Simulation.TacticPlan("test-chain", 0,
        [
            new("pull", "EnemyGroupInRange", 0, units["vortex"].Id, "pull_group", 60, GroupSize: 2),
            new("freeze", "GroupPulled", units["vortex"].Id, units["frost"].Id, "freeze_pulse", 60),
            new("shot", "TargetsFrozen", units["frost"].Id, units["thunder"].Id, "bombard", 60)
        ]);
        var preview = game.Match.Preview(new("player-1", "Install", Plan: plan));
        Assert.True(preview.Ok, preview.Message);
        Assert.True(game.Match.Schedule("chain-test", preview.Prepared!).Ok);
        game.Step();
        var spawn = game.Match.Pack.Maps[0].Waves[0].Spawns;
        spawn[0] = spawn[0] with { IntervalSeconds = 0.4f };
        game.Say("Начни волну").Command("Scheduled");
        game.Step(360);

        var frozen = game.Events.FirstOrDefault(frozen => frozen.Kind == "TargetsFrozen"
            && game.Events.Any(shot => shot.Kind == "ShotFired" && frozen.ChainId > 0
                && shot.ChainId == frozen.ChainId && shot.ServerTick >= frozen.ServerTick
                && shot.TargetIds.Intersect(frozen.TargetIds).Any()));
        Assert.True(frozen is not null, string.Join(", ", game.Events.Where(evt => evt.ChainId > 0)
            .Select(evt => $"{evt.ServerTick} {evt.Kind} #{evt.SourceEntityId} / {evt.ChainId}")));
        Assert.Equal(units["frost"].Id, frozen.SourceEntityId);
    }

    private sealed class Fixture
    {
        private const string Owner = "player-1";
        private readonly List<object> messages = [];
        private readonly PlayerDialogue dialogue;
        public Match Match { get; }
        public List<Genesis.Simulation.WorldEvent> Events { get; } = [];

        public Fixture(IIntentCompiler? compiler = null)
        {
            var pack = ContentPack.Load(Path.Combine(AppContext.BaseDirectory, "Content"));
            Match = new(pack, 24011, 0);
            dialogue = new(Owner, Match, compiler ?? new NoCompiler(), (_, _, value) => messages.Add(value), _ => { });
        }

        public void Loadout(string preset = "Периметр")
        {
            Say($"Колода {preset}").Command("Scheduled");
            Step();
        }

        public Outcome Say(string text, string? id = null, string? requestId = null, string? scope = null, int entityId = 0,
            string? programId = null, string origin = "voice") => Send("SubmitUtterance", new Utterance
        {
            text = text, dialogueId = id, origin = origin, scope = scope, entityId = entityId, programId = programId
        }, requestId);

        public Outcome Propose(OrderInput order) => Send("OrderProposal", order);

        public Outcome Confirm(Draft draft) => Send("ConfirmDraft", new DraftConfirmation
        {
            draftId = draft.draftId, draftRevision = draft.draftRevision, commandId = Guid.NewGuid().ToString("N")
        });

        private Outcome Send(string type, object request, string? requestId = null)
        {
            messages.Clear();
            dialogue.Handle(type, requestId ?? Guid.NewGuid().ToString("N"), GameJson.Write(request), Match.Snapshot());
            return new(messages.ToArray());
        }

        public void Step(int count = 1)
        {
            for (int i = 0; i < count; i++)
            {
                Match.Step();
                dialogue.Advance(Match.Snapshot());
                foreach (var result in Match.DrainEvents())
                {
                    Events.Add(result);
                    dialogue.Observe(result, Match.Tick);
                }
            }
        }
    }

    private sealed record Outcome(object[] Messages)
    {
        public DialogueUpdate Dialogue(string state) => Assert.Single(Messages.OfType<DialogueUpdate>(), message => message.state == state);
        public CommandUpdate Command(string code) => Assert.Single(Messages.OfType<CommandUpdate>(), message => message.code == code);
        public Draft Draft() => Dialogue("DraftReady").draft;
    }

    private sealed class FreezeVolleyCompiler : IIntentCompiler
    {
        public string Model => "test";
        public bool Configured => true;

        public Task<CompileResult> CompileAsync(CompileContext context, CancellationToken cancellation)
        {
            var frost = context.Units.Single(unit => unit.Type == "Мороз");
            var thunder = context.Units.Single(unit => unit.Type == "Гром");
            var intent = new Intent("Install", 0, "", "", "", 0, 0, 0, "",
                [new(thunder.Id, thunder.Ability, frost.Id, "TargetsFrozen", 1, "", 3, true)]);
            return Task.FromResult(new CompileResult(intent, null, 0));
        }
    }

    private sealed class RecordingCompiler(Func<CompileContext, Intent> resolve) : IIntentCompiler
    {
        public List<CompileContext> Requests { get; } = [];
        public string Model => "test";
        public bool Configured => true;

        public Task<CompileResult> CompileAsync(CompileContext context, CancellationToken cancellation)
        {
            Requests.Add(context);
            return Task.FromResult(new CompileResult(resolve(context), null, 0));
        }
    }
}
