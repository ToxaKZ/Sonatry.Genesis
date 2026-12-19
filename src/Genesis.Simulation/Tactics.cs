using System.Globalization;
using System.Text;

namespace Genesis.Simulation;

public sealed partial class Match
{
    private readonly Dictionary<string, RunningProgram> programs = new(StringComparer.Ordinal);
    private readonly Queue<Trigger> triggers = new();
    private long chainSerial;

    private sealed class RunningProgram(string owner, TacticPlan plan)
    {
        public string Owner { get; } = owner;
        public TacticPlan Plan { get; } = plan;
        public string[] Statuses { get; } = Enumerable.Repeat("Ожидает условие", plan.Rules.Length).ToArray();
        public string? LastRule;
        public long LastFired;
    }

    private sealed record Trigger(string Program, int Version, int Rule, WorldEvent Event, int Depth, long ExpiresAt);

    private RunningProgram? ProgramFor(int id) => programs.Values.FirstOrDefault(program => program.Plan.Rules.Any(rule => rule.EntityId == id));

    private OrderResult? ValidateProgram(string owner, TacticPlan? plan)
    {
        if (plan is null || string.IsNullOrWhiteSpace(plan.ProgramId) || plan.ProgramId.Length > 96
            || plan.BaseVersion < 0 || plan.Rules is null || plan.Rules.Length > Rules.MaxRules
            || plan.Rules.Any(rule => rule is null || string.IsNullOrWhiteSpace(rule.RuleId) || rule.RuleId.Length > 96)
            || plan.Rules.Select(rule => rule.RuleId).Distinct(StringComparer.Ordinal).Count() != plan.Rules.Length)
            return Fail("InvalidProgram", $"Программа должна содержать до {Rules.MaxRules} правил с уникальными ID.");

        if (plan.Name is { } name && (name.Length > 160 || name.EnumerateRunes().Any(rune =>
            rune == Rune.ReplacementChar || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            || new StringInfo(DisplayName(name)).LengthInTextElements is < 1 or > 40))
            return Fail("InvalidProgramName", "Укажите название тактики длиной до 40 символов без переносов строк.");

        var current = programs.GetValueOrDefault(plan.ProgramId);
        if (current is not null && current.Owner != owner)
            return Fail("Forbidden", "Эта программа принадлежит другому игроку.");
        if ((current?.Plan.BaseVersion ?? 0) != plan.BaseVersion)
            return Fail("ProgramVersionConflict", "Версия программы изменилась. Откройте её снова.");
        if (current is null && (plan.Rules.Length == 0 || programs.Count >= 64))
            return Fail("InvalidProgram", "Укажите правила для новой программы.");

        foreach (var rule in plan.Rules)
        {
            if (!actors.TryGetValue(rule.EntityId, out var actor) || actor.Owner != owner || !actor.Active
                || actor.Unit?.Ability is not { } ability || ability.Id != rule.AbilityId)
                return Fail("UnknownAbility", "Участник отсутствует или у него нет такой способности.");
            if (ProgramFor(actor.Id) is { } other && other.Plan.ProgramId != plan.ProgramId)
                return Fail("ProgramAlreadyAssigned", "У участника уже есть программа. Измените её текущую версию.");

            if (rule.ValidForTicks < 1 || rule.ValidForTicks > Ticks(30) || rule.GroupSize is < 1 or > 16
                || (rule.Sector is not null && terrain.Sector(rule.Sector) is null))
                return Fail("InvalidCondition", "Некорректный сектор, размер группы или срок правила.");

            if (rule.Event == "EnemyGroupInRange")
            {
                if (rule.SourceEntityId != 0 && rule.SourceEntityId != rule.EntityId)
                    return Fail("InvalidSource", "Дальность проверяется у того же участника, который выполняет действие.");
                continue;
            }
            if (!SupportedRuleEvent(rule.Event) || !actors.TryGetValue(rule.SourceEntityId, out var source)
                || source.Owner != owner || !source.Active || source.Unit?.Events.Contains(rule.Event) != true)
                return Fail("UnknownEvent", "Источник не создаёт такое поддерживаемое событие.");
        }

        if (HasCycle(plan.Rules))
            return Fail("CyclicProgram", "Связь создаёт мгновенный цикл. Добавьте ожидание перезарядки.");
        return null;
    }

    private static bool SupportedRuleEvent(string kind) => kind is "GroupPulled" or "TargetsFrozen" or "ShotFired"
        or "BurningApplied" or "CooldownReady" or "Arrived" or "HpBelowThreshold" or "UnitProduced" or "QueueEmpty" or "TargetKilled";

    private static bool HasCycle(TacticRule[] rules)
    {
        var edges = rules.Where(rule => rule.Event is not ("EnemyGroupInRange" or "CooldownReady"))
            .ToLookup(rule => rule.SourceEntityId, rule => rule.EntityId);
        var current = new HashSet<int>();
        var seen = new HashSet<int>();
        return edges.Any(edge => Visit(edge.Key));

        bool Visit(int id)
        {
            if (current.Contains(id))
                return true;
            if (!seen.Add(id))
                return false;
            current.Add(id);
            if (edges[id].Any(Visit))
                return true;
            current.Remove(id);
            return false;
        }
    }

    private void Install(string owner, TacticPlan plan)
    {
        var name = plan.Name is null ? programs.GetValueOrDefault(plan.ProgramId)?.Plan.Name : DisplayName(plan.Name);
        var applied = Copy(plan) with { BaseVersion = plan.BaseVersion + 1, Name = name };
        programs[plan.ProgramId] = new RunningProgram(owner, applied);
        Emit("ProgramInstalled", null, reason: plan.ProgramId, owner: owner);
    }

    private void OfferEvent(WorldEvent entry, int depth)
    {
        if (depth >= Rules.MaxChainDepth || triggers.Count >= 256)
            return;
        foreach (var program in programs.Values)
        {
            for (var index = 0; index < program.Plan.Rules.Length && triggers.Count < 256; index++)
            {
                var rule = program.Plan.Rules[index];
                if (rule.Event != entry.Kind || rule.SourceEntityId != entry.SourceEntityId)
                    continue;
                // A waiting rule keeps its original targets instead of accumulating stale groups.
                if (triggers.Any(trigger => trigger.Program == program.Plan.ProgramId
                    && trigger.Version == program.Plan.BaseVersion && trigger.Rule == index))
                    continue;
                triggers.Enqueue(new Trigger(program.Plan.ProgramId, program.Plan.BaseVersion, index, entry, depth + 1,
                    entry.ServerTick + rule.ValidForTicks));
                program.Statuses[index] = "Получено событие";
            }
        }
    }

    private void TickTactics()
    {
        var budget = Rules.ActionBudget;
        var queued = triggers.Count;
        for (var i = 0; i < queued && budget > 0; i++)
        {
            var activation = triggers.Dequeue();
            if (!programs.TryGetValue(activation.Program, out var program) || program.Plan.BaseVersion != activation.Version)
                continue;

            var rule = program.Plan.Rules[activation.Rule];
            var actor = actors.GetValueOrDefault(rule.EntityId);
            if (actor?.Active != true || !actors.ContainsKey(rule.SourceEntityId))
            {
                program.Statuses[activation.Rule] = "Участник недоступен";
                continue;
            }
            if (Tick >= activation.ExpiresAt)
            {
                program.Statuses[activation.Rule] = "Срок события истёк";
                Emit("TacticRuleExpired", actor, activation.Event.TargetIds, activation.Event.ChainId, reason: rule.RuleId);
                continue;
            }
            if (actor.Order is not null || Incapacitated(actor) || actor.ReadyAt > Tick)
            {
                program.Statuses[activation.Rule] = actor.Order is null ? "Ждёт готовности" : "Временный приказ";
                if (rule.WaitForReady)
                    triggers.Enqueue(activation);
                continue;
            }

            var candidates = activation.Event.TargetIds.Length == 0
                ? InRange(actor, rule.Sector).Take(1).ToArray()
                : activation.Event.TargetIds.Select(id => actors.GetValueOrDefault(id)).OfType<Actor>()
                    .Where(target => target.Enemy is not null && CanTarget(actor, target) && InSector(target, rule.Sector)).ToArray();
            if (candidates.Length == 0)
            {
                program.Statuses[activation.Rule] = "Цель события недоступна";
                Emit("TacticRuleSkipped", actor, activation.Event.TargetIds, activation.Event.ChainId, reason: rule.RuleId);
                continue;
            }
            var chain = activation.Event.ChainId == 0 ? ++chainSerial : activation.Event.ChainId;
            if (ExecuteAbility(actor, candidates, chain, activation.Depth, activation.Event.TargetIds.Length != 0))
            {
                MarkFired(program, activation.Rule, actor, chain, candidates);
                budget--;
            }
        }

        foreach (var program in programs.Values)
        {
            for (var i = 0; i < program.Plan.Rules.Length && budget > 0; i++)
            {
                var rule = program.Plan.Rules[i];
                if (rule.Event != "EnemyGroupInRange")
                {
                    if (!actors.ContainsKey(rule.SourceEntityId) || !actors.ContainsKey(rule.EntityId))
                        program.Statuses[i] = "Участник недоступен";
                    continue;
                }
                var actor = actors.GetValueOrDefault(rule.EntityId);
                if (actor?.Active != true || actor.Order is not null || Incapacitated(actor) || actor.ReadyAt > Tick)
                {
                    program.Statuses[i] = actor?.Active != true ? "Участник недоступен"
                        : actor.Order is null ? "Ждёт готовности" : "Временный приказ";
                    continue;
                }

                var candidates = GroupFor(actor, rule.Sector);
                if (candidates.Length < rule.GroupSize)
                {
                    program.Statuses[i] = $"Целей в группе: {candidates.Length} из {rule.GroupSize}";
                    continue;
                }
                var chain = ++chainSerial;
                if (ExecuteAbility(actor, candidates, chain, 0))
                {
                    MarkFired(program, i, actor, chain, candidates);
                    budget--;
                }
            }
        }
    }

    private void MarkFired(RunningProgram program, int index, Actor actor, long chain, Actor[] targets)
    {
        var rule = program.Plan.Rules[index];
        program.Statuses[index] = "Выполнено";
        program.LastRule = rule.RuleId;
        program.LastFired = Tick;
        Emit("TacticRuleExecuted", actor, targets.Select(target => target.Id).ToArray(), chain, reason: rule.RuleId);
    }

    public WorldEvent[] PreviewTactic(PreparedOrder prepared)
    {
        if (phase is not ("Preparation" or "Intermission") || prepared.LevelInstanceId != LevelInstanceId
            || prepared.Order.Kind != "Install" || !Validate(prepared.Order, prepared, false).Ok)
            return [];

        var preview = new Match(Pack, Seed, 0)
        {
            LevelIndex = LevelIndex,
            terrain = new TerrainGrid(terrain.Map, Rules.SectorSize),
            phase = "Preparation",
            phaseEndsAt = long.MaxValue,
            deck = (string[])deck.Clone(),
            entitySerial = entitySerial,
        };
        preview.upgrades.AddRange(upgrades);
        foreach (var actor in actors.Values.Where(actor => actor.Active && actor.Unit is not null))
        {
            preview.actors.Add(actor.Id, new Actor
            {
                Id = actor.Id, Owner = actor.Owner, TypeId = actor.TypeId, Callsign = actor.Callsign,
                Unit = actor.Unit, Anchor = actor.Anchor, X = actor.X, Z = actor.Z, Height = actor.Height,
                Rotation = actor.Rotation, Support = actor.Support, Range = actor.Range,
                Constructed = true, Health = actor.Health, MaxHealth = actor.MaxHealth,
            });
        }

        var plan = prepared.Order.Plan!;
        var root = plan.Rules.FirstOrDefault(rule => rule.Event == "EnemyGroupInRange");
        var firstRule = root ?? plan.Rules.FirstOrDefault();
        if (firstRule is null)
            return [];
        var source = preview.actors.GetValueOrDefault(firstRule.SourceEntityId == 0 ? firstRule.EntityId : firstRule.SourceEntityId);
        if (source is null)
            return [];
        var area = preview.terrain.Sector(firstRule.Sector) ?? new Area(source.Anchor.X - 4, source.Anchor.Z - 4, 9, 9);
        var enemy = Pack.EnemyById["runner"];
        foreach (var cell in Centers(area, enemy.Width, enemy.Depth).Where(cell => preview.terrain.CanStand(cell, enemy.Width, enemy.Depth)
            && !preview.Occupants(cell, enemy.Width, enemy.Depth).Any()).Take(Math.Max(3, firstRule.GroupSize)))
        {
            var actor = new Actor
            {
                Id = ++preview.entitySerial, Owner = "", TypeId = enemy.Id, Enemy = enemy, X = cell.X, Z = cell.Z,
                Anchor = cell, Height = preview.terrain.HeightAt(cell), Health = enemy.Hp, MaxHealth = enemy.Hp, Constructed = true
            };
            preview.actors.Add(actor.Id, actor);
        }

        preview.Install(prepared.Order.OwnerId, plan);
        if (root is null && source.Unit?.Ability is not null)
            preview.ExecuteAbility(source, preview.GroupFor(source, firstRule.Sector), ++preview.chainSerial, 0);
        for (var step = 0; step < Ticks(3.5); step++)
        {
            preview.Tick++;
            preview.PrepareActors();
            preview.TickTactics();
            preview.ResolveProjectiles();
        }
        return preview.DrainEvents();
    }
}
