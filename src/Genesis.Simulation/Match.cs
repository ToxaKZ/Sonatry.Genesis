using System.Globalization;
using System.Text;

namespace Genesis.Simulation;

public sealed partial class Match
{
    private readonly Dictionary<int, Actor> actors = new();
    private readonly Dictionary<string, GroupView> groups = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Owner, string Id), OrderResult> orderHistory = new();
    private readonly Dictionary<(string Owner, string Id), Scheduled> pending = new();
    private readonly PriorityQueue<Scheduled, (long Tick, long Sequence)> delivery = new();
    private readonly List<WorldEvent> events = new();
    private readonly List<UpgradeDefinition> upgrades = new();
    private readonly Queue<Spawn> spawns = new();
    private readonly double commandDelay;
    private TerrainGrid terrain;
    private readonly string runId = Guid.NewGuid().ToString("N");
    private string phase = "Loadout";
    private string[] deck = [];
    private UpgradeDefinition[] offers = [];
    private string? offerId;
    private long phaseEndsAt;
    private float coreHealth;
    private int materials;
    private int reserved;
    private long eventSerial;
    private long actionSerial;
    private long commandSerial;
    private int entitySerial;
    private int groupSerial;
    private int navigationRevision;
    private string? diagnostic;
    private string? deckOwner;

    public Match(ContentPack pack, int seed, double? commandDelaySeconds = null)
    {
        Pack = pack;
        Seed = seed;
        commandDelay = commandDelaySeconds ?? pack.Rules.CommandDelaySeconds;
        if (!double.IsFinite(commandDelay) || commandDelay is < 0 or > 30)
            throw new ArgumentOutOfRangeException(nameof(commandDelaySeconds));

        terrain = new TerrainGrid(pack.Maps[0], Rules.SectorSize);
        coreHealth = Rules.CoreHp;
        materials = Rules.InitialMaterials;
    }

    public ContentPack Pack { get; }
    public int Seed { get; }
    public long Tick { get; private set; }
    public int LevelIndex { get; private set; }
    public int LevelInstanceId => LevelIndex + 1;
    public int Wave { get; private set; }
    public double CommandDelaySeconds => commandDelay;
    private GameRules Rules => Pack.Rules;
    private bool Ended => phase is "Victory" or "Defeat" or "InvalidScenario";
    private bool Playable => phase is "Preparation" or "Wave" or "Intermission";
    private int Available => materials - reserved;
    private long Ticks(double seconds) => (long)Math.Ceiling(seconds * Rules.TickRate - 0.000001);

    public WorldSnapshot Snapshot()
    {
        var views = actors.Values.Select(actor => new EntityView(
            actor.Id, actor.TypeId, actor.Owner, actor.Enemy is null ? "Player" : "Enemy", actor.Callsign,
            actor.LifeState, actor.X, actor.Z, actor.Height, actor.Width, actor.Depth, actor.Rotation * 90,
            actor.Support, terrain.SectorAt(actor.Anchor), RoundHealth(actor.Health), actor.MaxHealth, actor.Range,
            actor.ReadyAt, actor.CompleteAt, actor.Effects.Values.Select(effect => new StatusView(effect.Kind, effect.SourceId,
                effect.Until, effect.StartedAt)).ToArray(),
            actor.Jobs.Count, actor.Order?.Kind, actor.Order?.Until ?? 0, ObservedTarget(actor),
            ProgramFor(actor.Id)?.Plan.BaseVersion, actor.NavigationState, Speed(actor), actor.Unit is null ? 0 : Cost(actor.Unit.Id),
            actor.Unit?.Ability is { } ability ? ability.Cooldown * Factor(actor.TypeId, "Cooldown") : 0,
            actor.Unit?.Ability is { } area ? Radius(actor.TypeId, area) : 0,
            actor.Unit?.Ability is { } effect ? effect.StatusSeconds * Factor(actor.TypeId, "StatusSeconds") : 0,
            actor.AssignedSector)
        ).ToArray();

        var upcoming = Wave == 0 ? 1 : phase == "Intermission" ? Wave + 1 : Wave;
        return new WorldSnapshot(Tick, LevelInstanceId, LevelIndex, Seed, runId, phase, phase == "Preparation" ? 1 : Wave,
            phaseEndsAt, materials, reserved, RoundHealth(coreHealth), Rules.CoreHp, (string[])deck.Clone(), views,
            programs.Values.Select(program => new ProgramView(program.Owner, Copy(program.Plan),
                (string[])program.Statuses.Clone(), program.LastRule, program.LastFired)).ToArray(),
            offers.Select(offer => new UpgradeView(offer.Id, offer.TypeId, offer.Name, offer.Description)).ToArray(),
            upgrades.Select(upgrade => upgrade.Id).ToArray(), diagnostic, offerId,
            upcoming <= terrain.Map.Waves.Length
                ? terrain.Map.Waves[upcoming - 1].Spawns.Select(spawn => spawn.EnemyId).Distinct().ToArray() : [],
            views.Where(view => view.Team == "Player" && view.Callsign is null)
                .Select(view => new NamingTask(view.Id, view.TypeId, view.Sector, view.OwnerId, actors[view.Id].SpawnTick)).ToArray(),
            groups.Values.Select(group => group with { MemberIds = (int[])group.MemberIds.Clone() }).ToArray(),
            PreviewEnemyRoutes(upcoming));
    }

    private int? ObservedTarget(Actor actor)
    {
        var id = actor.Order is { Kind: "Fire", TargetId: > 0 } order && order.Until > Tick ? order.TargetId
            : actor.ReadyAt > Tick || actor.Burst?.Until > Tick ? actor.AttackTarget : 0;
        return id != 0 && actors.TryGetValue(id, out var target) && target.Enemy is not null ? id : null;
    }

    public WorldEvent[] DrainEvents()
    {
        var result = events.ToArray();
        events.Clear();
        return result;
    }

    public OrderResult Preview(GameOrder order) => Validate(order, null, false);

    public OrderResult Schedule(string commandId, PreparedOrder prepared)
    {
        var order = prepared.Order;
        if (string.IsNullOrWhiteSpace(commandId) || commandId.Length > 96)
            return Fail("InvalidCommandId", "Недопустимый идентификатор приказа.");
        var key = (order.OwnerId, commandId);
        if (orderHistory.TryGetValue(key, out var known))
            return known.Prepared is null ? known : known with { Prepared = Clone(known.Prepared) };
        if (orderHistory.Count >= 8192 || pending.Count >= 256)
            return Fail("CommandLimit", "Очередь приказов заполнена.");
        if (prepared.LevelInstanceId != LevelInstanceId)
            return Fail("OldLevel", "Приказ относится к предыдущему уровню.");

        var checkedOrder = Validate(order, prepared, false);
        if (!checkedOrder.Ok)
            return checkedOrder;

        var saved = checkedOrder.Prepared!;
        reserved += saved.Cost;
        var applyAt = Tick + Math.Max(1, Ticks(commandDelay));
        var accepted = new OrderResult(true, "Scheduled", "Приказ передан.", saved, applyAt);
        var item = new Scheduled(commandId, saved, applyAt);
        pending.Add(key, item);
        orderHistory.Add(key, accepted);
        delivery.Enqueue(item, (applyAt, ++commandSerial));
        Emit("CommandAccepted", actors.GetValueOrDefault(order.EntityId), commandId: commandId, owner: order.OwnerId);
        return accepted with { Prepared = Clone(saved) };
    }

    public OrderResult Cancel(string ownerId, string commandId)
    {
        var key = (ownerId, commandId);
        if (pending.Remove(key, out var item))
        {
            reserved -= item.Prepared.Cost;
            var cancelled = new OrderResult(true, "Cancelled", "Приказ отменён.");
            orderHistory[key] = cancelled;
            Emit("CommandCancelled", null, commandId: commandId, owner: ownerId);
            return cancelled;
        }

        return orderHistory.GetValueOrDefault(key)?.Code == "Cancelled"
            ? orderHistory[key] : Fail("NotPending", "Приказ уже исполнен или неизвестен.");
    }

    public void Step()
    {
        Tick++;
        while (delivery.TryPeek(out var item, out var priority) && priority.Tick <= Tick)
        {
            delivery.Dequeue();
            var order = item.Prepared.Order;
            var key = (order.OwnerId, item.Id);
            if (!pending.Remove(key))
                continue;
            reserved -= item.Prepared.Cost;
            var result = item.Prepared.LevelInstanceId == LevelInstanceId
                ? Validate(order, item.Prepared, true) : Fail("OldLevel", "Приказ относится к предыдущему уровню.");
            if (result.Ok)
            {
                materials -= item.Prepared.Cost;
                Apply(item);
                orderHistory[key] = new OrderResult(true, "Applied", "Приказ исполнен.", ApplyAtTick: item.At);
                Emit("CommandApplied", actors.GetValueOrDefault(order.EntityId), commandId: item.Id, owner: order.OwnerId);
            }
            else
            {
                orderHistory[key] = result;
                Emit("CommandRejected", actors.GetValueOrDefault(order.EntityId), reason: result.Message, commandId: item.Id, owner: order.OwnerId);
            }
        }

        if (!Playable)
            return;

        if ((phase == "Preparation" || phase == "Intermission" && offers.Length == 0)
            && Tick >= phaseEndsAt)
            StartWave();

        PrepareActors();
        if (phase == "Wave")
            SpawnDue();
        TickActions();
        if (phase == "Wave" && spawns.Count == 0 && actors.Values.All(actor => actor.Enemy is null))
            FinishWave();
    }

    private OrderResult Validate(GameOrder order, PreparedOrder? locked, bool applying)
    {
        if (string.IsNullOrWhiteSpace(order.OwnerId) || order.OwnerId.Length > 64)
            return Fail("Forbidden", "У приказа нет игрока.");
        if (Ended)
            return Fail("MatchEnded", "Забег завершён.");

        var seat = deckOwner is null || deckOwner == order.OwnerId;
        Placement? placement = null;
        var cost = 0;
        switch (order.Kind)
        {
            case "Loadout":
                if (phase != "Loadout" || !seat)
                    return Fail("DeckLocked", "Колода этого уровня уже выбрана.");
                if (order.Deck is null || !Pack.ValidDeck(order.Deck))
                    return Fail("InvalidDeck", $"Выберите {Rules.DeckSize} разных карт. Для пехоты нужна Казарма.");
                if (!DeckCanCounter(order.Deck))
                    return Fail("InvalidDeck", "Выберите оружие, способное повреждать каждого врага уровня.");
                break;
            case "NextLevel":
                if (phase != "LevelComplete" || !seat)
                    return Fail("LevelUnavailable", "Следующий уровень пока недоступен.");
                break;
            case "StartWave":
                if (!seat || (phase != "Preparation" && !(phase == "Intermission" && offers.Length == 0)))
                    return Fail("WaveUnavailable", "Сначала завершите текущую волну или выберите улучшение.");
                break;
            case "ChooseUpgrade":
                if (!seat || phase != "Intermission" || !offers.Any(offer => offer.Id == order.ChoiceId))
                    return Fail("InvalidUpgrade", "Такого улучшения сейчас нет в предложении.");
                break;
            default:
                if (!Playable)
                    return Fail("Phase", "Сначала выберите колоду и начните уровень.");
                var result = ValidateActorOrder(order, locked, out placement, out cost);
                if (result is not null)
                    return result;
                break;
        }

        var constructionTicks = order.Kind switch
        {
            "Build" => Ticks(BuildSeconds(order.TypeId!)),
            "Produce" => Ticks(BuildSeconds("infantry") * Factor("barracks", "ProductionSeconds")),
            _ => 0L,
        };
        if (locked is not null && (locked.Cost != cost || locked.ConstructionTicks != constructionTicks))
            return Fail("PriceChanged", "Стоимость или время создания изменились. Проверьте новый проект.");
        if (cost > Available)
            return Fail("InsufficientMaterials", $"Нужно {cost} материалов, доступно {Available}.");
        if (order.Kind is "GroupMove" or "GroupHold" or "GroupFire")
            order = order with { MemberIds = groups[order.GroupId!].MemberIds };
        if (order.Kind == "Crush")
            order = order with { Sector = order.Sector ?? actors[order.EntityId].AssignedSector };
        var prepared = new PreparedOrder(Copy(order), LevelInstanceId, placement, cost, constructionTicks);
        var warning = !applying && order.Callsign is not null && order.Kind is ("Build" or "Name" or "DefineGroup")
            ? NameWarning(order.Callsign, order.EntityId, order.GroupId) : null;
        return new OrderResult(true, applying ? "Ready" : "Draft", "Приказ проверен.", prepared, Warning: warning);
    }

    private OrderResult? ValidateActorOrder(GameOrder order, PreparedOrder? locked, out Placement? placement, out int cost)
    {
        placement = null;
        cost = 0;
        if (order.Kind == "Build")
        {
            if (order.TypeId is null || !Pack.UnitById.TryGetValue(order.TypeId, out var unit) || !deck.Contains(unit.Id))
                return Fail("UnavailableCard", "Этого чертежа нет в колоде.");
            if (unit.Id == "infantry")
                return Fail("NeedsBarracks", "Пехотинца выпускает активная Казарма.");
            if (order.Callsign is not null && NameError(order.Callsign) is { } badName)
                return badName;
            if (locked is not null && locked.Placement is null)
                return Fail("PlacementMissing", "Не подтверждена площадка строительства.");
            var result = Locate(order, unit, locked?.Placement, out placement);
            cost = Cost(unit.Id);
            return result;
        }

        if (order.Kind == "Install")
            return ValidateProgram(order.OwnerId, order.Plan);

        if (order.Kind == "DefineGroup")
        {
            if (order.GroupId is not null && (!groups.TryGetValue(order.GroupId, out var edited) || edited.OwnerId != order.OwnerId))
                return Fail("GroupUnavailable", "Группа не найдена или принадлежит другому игроку.");
            if (order.GroupId is null && groups.Count >= 24)
                return Fail("GroupLimit", "В матче уже 24 группы.");
            if (order.MemberIds is not { Length: >= 1 and <= 12 } members
                || members.Distinct().Count() != members.Length
                || members.Any(id => !actors.TryGetValue(id, out var member) || member.Owner != order.OwnerId || !member.Active))
                return Fail("InvalidGroup", "Выберите до 12 разных активных объектов игрока.");
            return NameError(order.Callsign, exceptGroupId: order.GroupId);
        }

        if (order.Kind is "GroupMove" or "GroupHold" or "GroupFire")
        {
            if (order.GroupId is null || !groups.TryGetValue(order.GroupId, out var group) || group.OwnerId != order.OwnerId)
                return Fail("GroupUnavailable", "Группа не найдена или принадлежит другому игроку.");
            if (order.MemberIds is not null && !group.MemberIds.SequenceEqual(order.MemberIds))
                return Fail("GroupChanged", "Состав группы изменился. Проверьте новый приказ.");
            foreach (var member in group.MemberIds)
            {
                var invalid = ValidateActorOrder(MemberOrder(order, member), null, out _, out _);
                if (invalid is not null)
                    return invalid;
            }
            return null;
        }

        if (order.Kind == "NameBatch")
        {
            if (order.Assignments is not { Length: >= 1 and <= 12 } assignments
                || assignments.Any(assignment => assignment is null)
                || assignments.Select(assignment => assignment.EntityId).Distinct().Count() != assignments.Length)
                return Fail("InvalidNames", "Укажите отдельный позывной для каждого объекта.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var assignment in assignments)
            {
                if (!actors.TryGetValue(assignment.EntityId, out var recipient)
                    || recipient.Owner != order.OwnerId || recipient.Callsign is not null)
                    return Fail("CannotName", "Объект не найден, уже именован или принадлежит другому игроку.");
                if (NameError(assignment.Callsign) is { } invalid)
                    return invalid;
                if (!names.Add(CanonicalName(assignment.Callsign)))
                    return Fail("DuplicateCallsign", "Позывные группы должны быть уникальными.");
            }
            return null;
        }

        if (!actors.TryGetValue(order.EntityId, out var actor) || actor.Owner != order.OwnerId)
            return Fail("Forbidden", "Объект не найден или принадлежит другому игроку.");

        if (order.Kind == "Name")
            return NameError(order.Callsign, actor.Id);
        if (order.Kind == "Dismantle")
            return actor.Constructed ? null : Fail("Constructing", "Демонтаж доступен после завершения строительства.");
        if (!actor.Active)
            return Fail("Inactive", "Дождитесь завершения строительства и назначьте позывной.");

        switch (order.Kind)
        {
            case "Produce":
                if (actor.TypeId != "barracks" || !deck.Contains("infantry") || !deck.Contains("barracks"))
                    return Fail("NeedsBarracks", "Нужны активная Казарма и обе карты в колоде.");
                if (order.Count < 1 || order.Count + actor.Jobs.Count > Rules.ProductionQueue)
                    return Fail("QueueFull", $"В очереди Казармы не больше {Rules.ProductionQueue} заказов.");
                if (order.Callsign is not null)
                {
                    var names = ProductionNames(order);
                    if (names.Length != order.Count || names.DistinctBy(CanonicalName).Count() != names.Length)
                        return Fail("InvalidName", "Укажите отдельный позывной для каждого бойца.");
                    foreach (var name in names)
                    {
                        if (NameError(name) is { } invalid)
                            return invalid;
                    }
                }
                cost = Cost("infantry") * order.Count;
                break;
            case "Move":
            case "Hold":
            case "Crush":
            case "Rally":
                if (order.Kind == "Rally" ? actor.TypeId != "barracks" : actor.Unit!.Speed <= 0)
                    return Fail("CannotMove", "Эта команда недоступна объекту.");
                if (order.Kind == "Crush" && actor.TypeId != "tank")
                    return Fail("CannotCrush", "Таран доступен только танку.");
                if (order.Kind == "Crush" && actor.CrushReadyAt > Tick)
                    return Fail("CoolingDown", "Танк ещё не готов к тарану.");
                if (order.Kind == "Crush" && order.DurationTicks > Ticks(Rules.CrushSeconds))
                    return Fail("InvalidDuration", $"Таран может длиться до {Rules.CrushSeconds:g} с.");
                if (terrain.Sector(order.Sector ?? (order.Kind == "Crush" ? actor.AssignedSector : null)) is null)
                    return Fail("MissingSector", "Укажите сектор назначения.");
                break;
            case "Fire":
                if (actor.Unit!.Ability is null)
                    return Fail("CannotFire", "У объекта нет боевой способности.");
                if (order.TargetId != 0 && (!actors.TryGetValue(order.TargetId, out var target) || target.Enemy is null))
                    return Fail("InvalidTarget", "Указанная цель недоступна.");
                if (order.TargetId == 0 && order.TypeId != "boss" && (order.TypeId is null || !Pack.EnemyById.ContainsKey(order.TypeId))
                    && terrain.Sector(order.Sector) is null)
                    return Fail("MissingTarget", "Укажите цель или сектор.");
                break;
            case "Resume":
                break;
            default:
                return Fail("UnknownOrder", "Неизвестный приказ.");
        }
        if (order.DurationTicks < 0 || order.DurationTicks > Ticks(60))
            return Fail("InvalidDuration", "Укажите длительность до 60 секунд.");
        return null;
    }

    private bool DeckCanCounter(string[] selected)
    {
        var damageTypes = selected.Select(id => Pack.UnitById[id].Ability?.DamageType).OfType<string>().ToHashSet();
        return terrain.Map.Waves.SelectMany(wave => wave.Spawns).Select(spawn => spawn.EnemyId).Distinct()
            .All(id => damageTypes.Any(type => type != "PhysicalBite" && Pack.EnemyById[id].DamageResistances.GetValueOrDefault(type, 1) > 0));
    }

    private void Apply(Scheduled item)
    {
        var order = item.Prepared.Order;
        var actor = actors.GetValueOrDefault(order.EntityId);
        switch (order.Kind)
        {
            case "Loadout":
                deck = (string[])order.Deck!.Clone();
                deckOwner = order.OwnerId;
                phase = "Preparation";
                phaseEndsAt = Tick + Ticks(Rules.PreparationSeconds);
                Emit("PreparationStarted", null, reason: terrain.Map.Name);
                break;
            case "StartWave":
                StartWave();
                break;
            case "ChooseUpgrade":
                ChooseUpgrade(order.ChoiceId!);
                break;
            case "NextLevel":
                NextLevel();
                break;
            case "Build":
                var created = CreateUnit(Pack.UnitById[order.TypeId!], order.OwnerId, item.Prepared.Placement!,
                    order.Callsign, Tick + item.Prepared.ConstructionTicks);
                Emit("BuildAccepted", created, commandId: item.Id, owner: order.OwnerId);
                NeedName(created);
                break;
            case "Name":
                AssignName(actor!, order.Callsign!, item.Id);
                break;
            case "NameBatch":
                foreach (var assignment in order.Assignments!)
                    AssignName(actors[assignment.EntityId], assignment.Callsign, item.Id);
                break;
            case "Dismantle":
                materials += (int)Math.Floor(actor!.PaidCost * Rules.DismantleRefund);
                Destroy(actor, "Dismantled", null);
                break;
            case "Produce":
                var names = order.Callsign is null ? [] : ProductionNames(order);
                for (var i = 0; i < order.Count; i++)
                    actor!.Jobs.Enqueue(new ProductionJob(++actionSerial, i < names.Length ? names[i] : null,
                        item.Prepared.Cost / order.Count, item.Prepared.ConstructionTicks));
                StartJob(actor!);
                break;
            case "Install":
                Install(order.OwnerId, order.Plan!);
                break;
            case "DefineGroup":
                var groupId = order.GroupId ?? $"group-{++groupSerial}";
                var group = new GroupView(groupId, DisplayName(order.Callsign!), order.OwnerId, (int[])order.MemberIds!.Clone());
                groups[groupId] = group;
                Emit("GroupDefined", null, group.MemberIds, reason: group.Callsign, owner: order.OwnerId);
                break;
            case "GroupMove":
            case "GroupHold":
            case "GroupFire":
                foreach (var member in order.MemberIds!)
                    BeginOverride(actors[member], MemberOrder(order, member));
                break;
            case "Rally":
                actor!.AssignedSector = order.Sector;
                Emit("RallySet", actor, reason: order.Sector);
                break;
            case "Resume":
                FinishOverride(actor!, "Отменён игроком.");
                break;
            default:
                BeginOverride(actor!, order);
                break;
        }
    }

    private static GameOrder MemberOrder(GameOrder order, int id) => order with { Kind = order.Kind[5..], EntityId = id };

    private void AssignName(Actor actor, string callsign, string commandId)
    {
        var wasActive = actor.Active;
        actor.Callsign = DisplayName(callsign);
        RefreshSupport(actor);
        Emit("CallsignAssigned", actor, reason: actor.Callsign, commandId: commandId, owner: actor.Owner);
        if (!wasActive && actor.Active)
            Emit("Active", actor, owner: actor.Owner);
    }

    private static string[] ProductionNames(GameOrder order) => order.Callsign!.Split(',', StringSplitOptions.TrimEntries);
    private static int RoundHealth(float value) => Math.Max(0, (int)Math.Ceiling(value));
    private static int RoundStat(float value) => (int)Math.Round(value, MidpointRounding.AwayFromZero);
    private static OrderResult Fail(string code, string message) => new(false, code, message);
    private static PreparedOrder Clone(PreparedOrder prepared) => prepared with { Order = Copy(prepared.Order) };
    private static GameOrder Copy(GameOrder order) => order with
    {
        Deck = order.Deck is null ? null : (string[])order.Deck.Clone(),
        Plan = order.Plan is null ? null : Copy(order.Plan),
        Assignments = order.Assignments is null ? null : (CallsignAssignment[])order.Assignments.Clone(),
        MemberIds = order.MemberIds is null ? null : (int[])order.MemberIds.Clone(),
    };
    private static TacticPlan Copy(TacticPlan plan) => plan with { Rules = (TacticRule[])plan.Rules.Clone() };

    private static string DisplayName(string input) => string.Join(' ', input.Normalize(NormalizationForm.FormKC)
        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    public static string CanonicalName(string input) => DisplayName(input).ToLowerInvariant().Replace('ё', 'е');

    private OrderResult? NameError(string? name, int exceptId = 0, string? exceptGroupId = null)
    {
        if (name is null || name.Length > 128 || name.EnumerateRunes().Any(rune => Rune.GetUnicodeCategory(rune)
            is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse))
            return Fail("InvalidName", "Позывной должен содержать от 2 до 24 видимых символов.");
        var normalized = CanonicalName(name);
        if (new StringInfo(normalized).LengthInTextElements is < 2 or > 24)
            return Fail("InvalidName", "Позывной должен содержать от 2 до 24 видимых символов.");
        if (normalized is "да" or "нет" or "отмена" or "всем" or "подтвердить" || terrain.Sector(normalized) is not null
            || Pack.SectorAliases.Any(pair => pair.Value.Any(alias => normalized.StartsWith(alias, StringComparison.Ordinal)
                && terrain.Sector(pair.Key + normalized[alias.Length..].Trim()) is not null))
            || normalized == deckOwner)
            return Fail("ReservedName", "Этот позывной зарезервирован для команды, сектора или игрока.");
        var used = actors.Values.FirstOrDefault(actor => actor.Id != exceptId && actor.Callsign is not null && CanonicalName(actor.Callsign) == normalized);
        if (used is not null)
            return Fail("DuplicateCallsign", $"Позывной «{used.Callsign}» занят в секторе {terrain.SectorAt(used.Anchor)}. Попробуйте «{used.Callsign} два».");
        if (groups.Values.Any(group => group.Id != exceptGroupId && CanonicalName(group.Callsign) == normalized))
            return Fail("DuplicateCallsign", "Позывной уже назначен группе.");
        if (actors.Values.Any(actor => actor.Jobs.Any(job => job.Callsign is not null && CanonicalName(job.Callsign) == normalized)))
            return Fail("DuplicateCallsign", "Позывной уже назначен бойцу в очереди Казармы.");
        return null;
    }

    private string? NameWarning(string name, int exceptId, string? exceptGroupId)
    {
        var sound = Sound(name);
        if (sound.Length < 3)
            return null;
        var close = actors.Values.Where(actor => actor.Id != exceptId).Select(actor => actor.Callsign).OfType<string>()
            .Concat(groups.Values.Where(group => group.Id != exceptGroupId).Select(group => group.Callsign))
            .FirstOrDefault(other => Sound(other) == sound);
        return close is null ? null : $"Позывной похож по звучанию на «{close}». Можно выбрать более различимое имя.";
    }

    private static string Sound(string name) => new(CanonicalName(name).Replace("ph", "f").Replace("kh", "h")
        .Replace("sh", "ш").Replace("ch", "ч").Replace("zh", "ж").Replace("th", "t").Replace("ts", "ц")
        .Select(character => character switch
        {
            'a' or 'o' or 'а' or 'о' => 'а', 'b' => 'б', 'v' or 'w' => 'в', 'g' => 'г', 'd' => 'д',
            'e' or 'i' or 'y' or 'е' or 'и' or 'ы' => 'и', 'k' or 'c' or 'q' => 'к',
            'l' => 'л', 'm' => 'м', 'n' => 'н', 'p' => 'п', 'r' => 'р', 's' => 'с', 't' => 'т',
            'u' or 'у' or 'ю' => 'у', 'f' => 'ф', 'h' or 'x' => 'х', 'z' => 'з',
            _ => character,
        }).Where(char.IsLetterOrDigit).ToArray());

    private void Emit(string kind, Actor? source, int[]? targets = null, long chain = 0, long action = 0,
        string? reason = null, string? commandId = null, string? owner = null, int chainDepth = 0)
    {
        var entry = new WorldEvent(++eventSerial, Tick, kind, source?.Id ?? 0, targets ?? [], chain, action,
            reason, commandId, owner ?? source?.Owner, source?.X ?? 0, source?.Z ?? 0, LevelInstanceId);
        events.Add(entry);
        if (kind is "GroupPulled" or "TargetsFrozen" or "ShotFired" or "CooldownReady" or "TargetKilled"
            or "Arrived" or "BurningApplied" or "HpBelowThreshold" or "UnitProduced" or "QueueEmpty")
            OfferEvent(entry, chainDepth);
    }

    private float Factor(string typeId, string stat)
    {
        var factor = 1f;
        foreach (var upgrade in upgrades)
            if (upgrade.TypeId == typeId && upgrade.Multipliers.TryGetValue(stat, out var multiplicative))
                factor *= multiplicative;
        return factor;
    }

    private int Cost(string typeId) => RoundStat(Pack.UnitById[typeId].Cost * Factor(typeId, "Cost"));
    private float BuildSeconds(string typeId) => Pack.UnitById[typeId].BuildSeconds * Factor(typeId, "BuildSeconds");
    private float Speed(Actor actor) => actor.Enemy?.Speed ?? actor.Unit!.Speed * Factor(actor.TypeId, "Speed");
    private int Radius(string typeId, AbilityDefinition ability) => RoundStat(ability.Radius * Factor(typeId, "Radius"));

    private sealed record Scheduled(string Id, PreparedOrder Prepared, long At);
    private sealed record Spawn(int Entry, string Type, long At);
    private sealed record ProductionJob(long Id, string? Callsign, int Price, long DurationTicks);
    private sealed record FieldOrder(string Kind, string? Sector, string? TargetType, int TargetId, long Until);
    private sealed record Effect(string Kind, int SourceId, long StartedAt, long Until, long NextPulse, float Damage);
    private sealed record Burst(int TargetId, float X, float Z, long Until, long Chain, long Action, int ChainDepth,
        int[]? Targets, HashSet<int> Affected);
    private sealed class Actor
    {
        public required int Id;
        public required string Owner;
        public required string TypeId;
        public UnitDefinition? Unit;
        public EnemyDefinition? Enemy;
        public string? Callsign;
        public Cell Anchor;
        public float X;
        public float Z;
        public int Height;
        public int Rotation;
        public int Width => Rotation % 2 == 0 ? Unit?.Width ?? Enemy!.Width : Unit?.Depth ?? Enemy!.Depth;
        public int Depth => Rotation % 2 == 0 ? Unit?.Depth ?? Enemy!.Depth : Unit?.Width ?? Enemy!.Width;
        public float CenterX => X + Width * 0.5f;
        public float CenterZ => Z + Depth * 0.5f;
        public long SpawnTick;
        public int Support;
        public float Health;
        public int MaxHealth;
        public int PaidCost;
        public float Range;
        public long CompleteAt;
        public bool Constructed;
        public bool Active => Constructed && (Enemy is not null || Callsign is not null);
        public string LifeState => !Constructed ? "Constructing" : Active ? "Active" : "AwaitingCallsign";
        public long ReadyAt;
        public int AttackTarget;
        public long CrushReadyAt;
        public Burst? Burst;
        public int? LastSpotted;
        public Dictionary<string, Effect> Effects = new(StringComparer.Ordinal);
        public Queue<ProductionJob> Jobs = new();
        public long JobAt;
        public bool WaitingForExit;
        public string? AssignedSector;
        public FieldOrder? Order;
        public float OrderDistance;
        public string? ArrivedSector;
        public Cell? CrushSweep;
        public string? NavigationState;
        public NavRoute? Route;
        public int RouteIndex;
        public Cell? TravellingTo;
        public long NextRouteAt;
        public int RouteRevision;
        public int NoRouteEntry;
        public long NoRouteSince;
        public int AttackBlocker;
        public long AttackCommittedUntil;
        public HashSet<int> CrushContacts = [];
    }
}
