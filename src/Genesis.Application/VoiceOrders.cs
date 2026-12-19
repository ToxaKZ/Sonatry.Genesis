using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Genesis.Contracts;
using Genesis.Simulation;
using Entity = Genesis.Simulation.EntityView;
using Frame = Genesis.Simulation.WorldSnapshot;
using Plan = Genesis.Simulation.TacticPlan;

namespace Genesis.Application;

internal sealed record VoiceDecision(GameOrder? Order = null, string? Missing = null, string? Message = null,
    Candidate[]? Options = null, string? Info = null, int Entity = 0, string? Value = null, bool Remote = false, bool Answer = false,
    string? ProgramId = null);

internal sealed class VoiceOrders(ContentPack pack)
{
    private static readonly TimeSpan PatternLimit = TimeSpan.FromMilliseconds(30);
    private static readonly Regex BuildWord = Pattern(@"^(?:пожалуйста\s+)?(?:построй(?:те)?|возведи|разверни|поставь(?:те)?)\b");
    private static readonly Regex NameWord = Pattern(@"^(?:назови(?:те)?|имя|позывной|переименуй)\b");
    private static readonly Regex ScopedNamePrefix = Pattern(@"^(?:назови(?:те)?|переименуй(?:те)?|имя|позывной)\b[\s,:]*(?:(?:его|ее|её|башню)[\s,]+)?(?:в\s+)?");
    private static readonly Regex NameSuffix = Pattern(@"(?:,?\s+)(?:назови(?:те)?|назвать|с\s+позывным)[\s,:]+(?:(?:его|ее|её)[\s,]+)?");
    private static readonly Regex Tactical = Pattern(@"\b(?:после|если|когда|программу|тактик[ауеи]|каждый\s+раз|как\s+только)\b");
    private static readonly Regex TacticObject = Pattern(@"\b(?:тактик\w*|программ\w*|связк\w*)\b");
    private static readonly Regex TacticEditWord = Pattern(@"^(?:пожалуйста[\s,]+)?(?:измени|изменить|поправь|поменяй|замени|исправь|дополни|отредактируй|обнови|переименуй|добавь|убери)\b");
    private static readonly Regex NameTactic = Pattern(@"^(?:назови(?:те)?|дай\s+название)\s+(?:тактик\w*|программ\w*)\b");
    private static readonly Regex QuotedTactic = Pattern(@"\b(?:тактик\w*|программ\w*)\s+(?:под\s+названием\s+)?[«""]([^»""]+)[»""]");
    private static readonly Regex SimpleTacticHeading = Pattern(@"^(?:(?:сделай|создай|задай|собери)(?:\s+(?:мне|нам|новую))*\s+)?(?:тактик[ау]|связк[ау])$");
    private static readonly Regex FreezeClause = Pattern(@"^(?<actor>.+?)\s+(?:морозит|заморозь|замораживает|замораживай)(?:\s+(?:врагов|цели|группу|их|в\s+радиусе))*$");
    private static readonly Regex VolleyClause = Pattern(@"^(?:(?:а|и|потом|затем)\s+)*(?<actor>.+?)\s+(?:стреляет|стреляй|бьет|бей|делает\s+залп)(?:\s+по\s+(?:ним|замороженным(?:\s+(?:врагам|целям))?))?$");
    private static readonly Regex CoordinateHint = Pattern(@"\b(?:сектор\w*|квадрат\w*|клетк\w*|\d{1,2}|один|два|три|четыре|пять|шесть|семь|восемь|девять|десять|одиннадцать|двенадцать)\b");
    private static readonly Regex Negative = Pattern(@"\b(?:не|никогда\s+не)\s+(?:строй|построй|стрел|атак|бей|двиг|иди|дави|замора|замор|стяг|стяни|сожги|сноси|назови|создай|выпусти)\w*");
    private static readonly Regex SectorCode = Pattern(@"(?<![\p{L}\d])([a-zа-я])\s*(\d{1,2})(?![\p{L}\d])");
    private static readonly Regex ActionWord = Pattern(@"\b(?:иди|едь|двигайся|держи(?:те)?|прикрой|дави|дави́|тарань|стреляй|бей|атакуй|открой\s+огонь|веди\s+огонь|создай|выпусти|произведи|вернись|отбой|снеси|демонтируй|точка\s+сбора)\b");
    private static readonly Regex Seconds = Pattern(@"\b(\d{1,2}|одну|две|три|четыре|пять|шесть|семь|восемь|девять|десять|двенадцать|пятнадцать|двадцать)\s+секунд(?:у|ы)?\b");
    private static readonly string[] Numbers = ["ноль", "один", "два", "три", "четыре", "пять", "шесть", "семь", "восемь", "девять",
        "десять", "одиннадцать", "двенадцать", "тринадцать", "четырнадцать", "пятнадцать", "шестнадцать", "семнадцать", "восемнадцать", "девятнадцать"];
    private static readonly Dictionary<string, string> Roles = new()
    {
        ["артиллерия"] = "thunder", ["криобашня"] = "frost", ["стена"] = "bastion", ["пехота"] = "infantry"
    };
    private static readonly Dictionary<string, string[]> BuildNouns = new()
    {
        ["thunder"] = ["артиллерия", "артиллерию"],
        ["vortex"] = ["воронку"],
        ["spark"] = ["искру"],
        ["bastion"] = ["стена", "стену"],
        ["barracks"] = ["казарму", "казармы"],
        ["infantry"] = ["пехотинца", "пехоту"]
    };
    private readonly Dictionary<string, string> sectorAliases = pack.SectorAliases
        .SelectMany(pair => pair.Value.Append(pair.Key.ToLowerInvariant()).Select(spoken => (Spoken: Normalize(spoken), Column: pair.Key)))
        .DistinctBy(pair => pair.Spoken).ToDictionary(pair => pair.Spoken, pair => pair.Column);
    private readonly Regex spokenSector = Pattern(@"(?<![\p{L}\d])("
        + string.Join("|", pack.SectorAliases.SelectMany(pair => pair.Value.Append(pair.Key.ToLowerInvariant()))
            .Select(Normalize).Distinct().OrderByDescending(value => value.Length).Select(Regex.Escape))
        + @")[\s,.:\-]+(\d{1,2}|двадцать\s+[а-я]+|тридцать\s+[а-я]+|" + string.Join("|", Numbers.Skip(1).OrderByDescending(value => value.Length))
        + @"|двадцать|тридцать)(?![\p{L}\d])");

    internal VoiceDecision Parse(string owner, Utterance input, Frame frame, VoiceDecision? waiting, string? clarificationOriginal)
    {
        string raw = input.text.Trim().TrimEnd('.', '!', '?');
        string text = Normalize(raw);
        var owned = frame.Entities.Where(entity => entity.OwnerId == owner).ToArray();
        if (Negative.IsMatch(text))
            return Info("Запрет стрельбы или другого действия пока недоступен. Приказ не передан.");

        if (text is "да" or "подтверждаю" or "передай" or "подтвердить" or "применить")
            return Info("Готовые приказы передаются сразу.");
        if (text is "отмена" or "нет" or "отмени" or "другое имя")
            return new(Info: "Cancel");
        if (text is "продолжить" or "продолжи" or "верни диалог")
            return new(Info: "ResumeDialogue");

        if (text is "отмени приказ" or "отзови приказ" or "отзови передачу")
            return new(Info: "Recall");
        if (text is "вся карта" or "покажи карту" or "открой карту")
            return new(Info: "Map");
        string? roster = text switch
        {
            "покажи гарнизон" or "покажи всех" or "все объекты" => "all",
            "покажи башни" or "только башни" => "turrets",
            "покажи пехоту" or "только пехота" => "infantry",
            "покажи технику" or "только техника" => "vehicles",
            "покажи проблемы" or "проблемы гарнизона" => "problems",
            _ => null
        };
        if (roster is not null)
            return new(Info: "Roster", Value: roster);
        if (text is "закрой тактику" or "сверни тактику" or "закрой тактики" or "сверни тактики" or "закрой схему" or "сверни схему")
            return new(Info: "CloseTactic");
        if (text is "приблизь схему" or "увеличь схему")
            return new(Info: "ZoomTactic", Value: "in");
        if (text is "отдали схему" or "уменьши схему")
            return new(Info: "ZoomTactic", Value: "out");
        if (text is "схема целиком" or "покажи всю схему")
            return new(Info: "ZoomTactic", Value: "reset");
        var turn = Regex.Match(text, @"^(?:поверни|разверни)(?:\s+проект)?(?:\s+на)?\s+(90|180|270|0|девяносто|сто восемьдесят|двести семьдесят|ноль)(?:\s+градус\w*)?$");
        if (turn.Success)
        {
            string angle = turn.Groups[1].Value switch
            {
                "девяносто" => "90", "сто восемьдесят" => "180", "двести семьдесят" => "270", "ноль" => "0",
                var value => value
            };
            return new(Info: "Rotation", Value: angle);
        }
        if (text is "проверь тактику" or "пробный бой" or "испытаем тактику")
            return new(Info: "TestTactic");
        if (text is "сверни именование" or "отложи имя" or "сверни карточку имени")
            return new(Info: "CloseNaming");
        if (text is "верни именование" or "нужен позывной" or "следующее имя" or "кого назвать")
        {
            var next = frame.NamingTasks?.FirstOrDefault(task => task.OwnerPlayerId == owner);
            return next is not null ? new(Info: "Name", Entity: next.EntityId) : Info("Все объекты уже получили позывные.");
        }
        if (text is "включи быстрые приказы" or "быстрые приказы" or "выключи быстрые приказы" or "отключи быстрые приказы")
            return Info("Готовые приказы передаются сразу.");
        if (text is "выключи радио" or "радио тише" or "тишина")
            return new(Info: "Radio", Value: "off");
        if (text is "начни волну" or "начать волну" or "следующая волна" or "запусти волну")
            return new(new GameOrder(owner, "StartWave"), Info: "DirectOrder");
        if (text is "следующий уровень" or "начни следующий уровень" or "перейди на следующий уровень")
            return new(new GameOrder(owner, "NextLevel"), Info: "DirectOrder");
        if (text is "новый забег" or "начать новый забег" or "начни новый забег" or "заново")
            return frame.Phase is "Victory" or "Defeat" or "InvalidScenario" ? new(Info: "Restart") : Info("Текущий забег ещё идёт.");

        if (frame.Phase == "Loadout")
        {
            var loadout = Loadout(owner, text);
            if (loadout is not null)
                return loadout;
        }

        if (frame.Offers.Length > 0 && (text.Contains("улучшени", StringComparison.Ordinal)
            || text.StartsWith("выбери ", StringComparison.Ordinal)))
        {
            string choiceText = Regex.Replace(text, @"^(?:выбери(?:те)?\s+)?(?:улучшение\s+)?(?:номер\s+)?", "");
            int index = Ordinal(choiceText.Replace(" улучшение", ""));
            var selected = index >= 1 && index <= frame.Offers.Length ? frame.Offers[index - 1]
                : frame.Offers.FirstOrDefault(offer => Normalize(offer.Name) == choiceText);
            return selected is not null
                ? new(new GameOrder(owner, "ChooseUpgrade", ChoiceId: selected.Id), Info: "DirectOrder")
                : new(Missing: "upgrade", Message: "Назовите номер или название улучшения.",
                    Options: frame.Offers.Select((offer, i) => new Candidate
                    {
                        label = $"{i + 1}. {offer.Name}", value = $"{i + 1} улучшение"
                    }).ToArray());
        }

        if (Regex.IsMatch(text, @"^(?:покажи|приблизь|найди)[\s,:]+(?:сектор|квадрат)\b"))
        {
            var sectors = Sectors(text, frame);
            return sectors.Length == 1 ? new(Info: "Sector", Value: sectors[0])
                : new(Missing: "sector", Message: "Назовите сектор, например «Покажи сектор Альфа двенадцать».");
        }

        var tacticView = Regex.Match(text, @"^(?:покажи|открой)\s+тактику[\s,:]+(.+)$");
        if (tacticView.Success)
        {
            string address = ProgramWords(tacticView.Groups[1].Value);
            var named = Programs(owner, frame).Where(plan => plan.Name is not null && ProgramWords(plan.Name) == address).ToArray();
            if (named.Length == 1)
                return new(Info: "Tactic", Value: named[0].ProgramId);
            if (named.Length > 1)
                return AskProgram(named, viewing: true);
            return ResolveInfo("Tactic", tacticView.Groups[1].Value, owned, input.entityId);
        }
        if (text is "покажи тактику" or "открой тактику" or "где тактика" or "покажи тактики" or "открой тактики")
            return new(Info: "Tactic");
        if ((input.editDraft || TacticEditWord.IsMatch(text) || NameTactic.IsMatch(text)) &&
            (TacticObject.IsMatch(text) || !string.IsNullOrWhiteSpace(input.programId) ||
                Programs(owner, frame).Any(plan => MentionsProgram(text, plan))) &&
            !BuildWord.IsMatch(text))
            return EditProgram(owner, input, frame, text);
        if (text.StartsWith("что умеет "))
            return Inspect(text[10..], owned, input.entityId, frame);
        var inspect = Regex.Match(text, @"^(?:покажи|найди|выбери)[\s,:]+(?:объект\s+)?(.+)$");
        if (inspect.Success)
            return Inspect(inspect.Groups[1].Value, owned, input.entityId, frame);
        var definition = Regex.Match(raw, @"^(?:создай|собери|назови)\s+группу\s+(.+?)\s+из\s+(.+)$", RegexOptions.IgnoreCase);
        if (definition.Success)
        {
            string name = definition.Groups[1].Value.Trim(' ', ',', '"', '«', '»');
            var members = Regex.Split(definition.Groups[2].Value, @"\s*,\s*|\s+и\s+", RegexOptions.IgnoreCase)
                .Select(part => Resolve(Normalize(part), owned, 0)).ToArray();
            if (members.Any(matching => matching.Length != 1))
                return new(Missing: "entity", Message: "Назовите каждый объект группы точным позывным.", Options: ActorCandidates(owned));
            var previous = frame.Groups?.FirstOrDefault(group => group.OwnerId == owner && Normalize(group.Callsign) == Normalize(name));
            return new(new GameOrder(owner, "DefineGroup", Callsign: name, GroupId: previous?.Id,
                MemberIds: members.Select(entities => entities[0].Id).Distinct().ToArray()));
        }
        if (text.StartsWith("радио") || text.StartsWith("подключи волну") || text.StartsWith("включи радио") || text.StartsWith("подключи радио"))
        {
            string argument = Regex.Replace(text, @"^(?:подключи\s+волну|(?:включи|подключи)\s+радио|радио)\s*(?:группы\s+|отряда\s+)?", "");
            var group = frame.Groups?.FirstOrDefault(group => group.OwnerId == owner && Normalize(group.Callsign) == argument);
            if (group is not null)
                return new(Info: "Radio", Value: group.Id);
            if (argument.Length == 0 || argument is "все" or "всех" or "общая" or "цепочка" or "цепочки" or "цепочку")
                return new(Info: "Radio", Value: argument.StartsWith("цепоч", StringComparison.Ordinal) ? "chain" : "all");
            var radioActors = Resolve(argument, owned, 0);
            return radioActors.Length == 1 ? new(Info: "Radio", Entity: radioActors[0].Id)
                : new(Missing: "entity", Message: "Уточните группу или позывной для радио.");
        }

        var action = ActionWord.Match(text);
        if (waiting is { Missing: "tacticAction" } && action.Success && !Tactical.IsMatch(text))
        {
            string address = text[..action.Index].Trim(' ', ',', ':');
            if (address.Length == 0 || Resolve(address, owned, 0).Any(unit => unit.Id == waiting.Entity))
                return new(Remote: true, Answer: true, Value: clarificationOriginal, ProgramId: waiting.ProgramId);
        }
        if (waiting is { Missing: not null } && !BuildWord.IsMatch(text) && !NameWord.IsMatch(text) && !action.Success && !Tactical.IsMatch(text))
            return CompleteAnswer(owner, raw, input, frame, waiting, owned, clarificationOriginal) with { Answer = true };

        if (BuildWord.IsMatch(text) && !Tactical.IsMatch(text))
            return Build(owner, raw, input, frame, owned);
        if (NameWord.IsMatch(text))
        {
            string value = Regex.Replace(raw, @"^(?:назови(?:те)?|имя|позывной|переименуй)[\s,:]+(?:(?:их|его|ее|её)[\s,]+)?", "", RegexOptions.IgnoreCase);
            return Name(owner, value, input.entityId, owned);
        }

        if (text.EndsWith("вернись к программе") || text.EndsWith("вернитесь к программе"))
        {
            var prefix = text[..text.IndexOf("верни", StringComparison.Ordinal)].Trim(' ', ',');
            return ForActor(new(owner, "Resume"), Resolve(prefix, owned, input.entityId), owned);
        }
        if (Tactical.IsMatch(text))
            return new(Remote: true);

        if (action.Success)
        {
            string actor = text[..action.Index].Trim(' ', ',', ':');
            string verb = action.Value;
            var kind = verb switch
            {
                "иди" or "едь" or "двигайся" => "Move",
                "держи" or "держите" or "прикрой" => "Hold",
                "дави" or "тарань" => "Crush",
                "стреляй" or "бей" or "атакуй" or "открой огонь" or "веди огонь" => "Fire",
                "создай" or "выпусти" or "произведи" => "Produce",
                "вернись" or "отбой" => "Resume",
                "снеси" or "демонтируй" => "Dismantle",
                _ => "Rally"
            };
            if (kind == "Produce" && !text.Contains("пехот", StringComparison.Ordinal))
                return new(Remote: true);
            var addresses = kind is "Move" or "Hold" or "Crush" or "Rally" or "Fire" ? Sectors(text, frame) : [];
            var seconds = Seconds.Match(text);
            int duration = seconds.Success ? Number(seconds.Groups[1].Value) * pack.Rules.TickRate : 0;
            int count = kind == "Produce" ? ProductionCount(text) : 1;
            var order = new GameOrder(owner, kind, Sector: addresses.Length == 1 ? addresses[0] : null,
                TargetId: kind == "Fire" && text.Contains("босс", StringComparison.Ordinal) ? Boss(frame) : 0,
                DurationTicks: duration, Count: count);
            if (kind == "Fire" && order.TargetId == 0 && order.Sector is null
                && Regex.IsMatch(text[action.Index..], @"\bпо\s+", RegexOptions.CultureInvariant, PatternLimit))
            {
                if (text.Contains("босс", StringComparison.Ordinal))
                    return Info("В наблюдаемой телеметрии действующего босса пока нет.");
                return new(Remote: true);
            }

            var groupName = Regex.Replace(actor, @"^(?:группа|отряд)\s+", "");
            var group = frame.Groups?.FirstOrDefault(group => group.OwnerId == owner && Normalize(group.Callsign) == groupName);
            if (group is not null && kind is "Move" or "Hold" or "Fire")
            {
                order = order with { Kind = "Group" + kind, GroupId = group.Id };
                return order.Kind == "GroupFire" && order.TargetId != 0 || order.Sector is not null
                    ? new(order) : AskSector(order, addresses, frame);
            }
            if (actor.StartsWith("группа ") || actor.StartsWith("отряд "))
                return new(Missing: "entity", Message: "Группа не найдена. Уточните её позывной.");
            var candidates = Resolve(actor, owned, input.entityId);
            var decision = ForActor(order, candidates, owned);
            if (decision.Missing is not null)
                return decision with { Remote = candidates.Length == 0 && actor.Length > 0 &&
                    owned.Any(entity => entity.Callsign is not null) };
            if (kind == "Fire" && order.TargetId == 0 && order.Sector is null)
                return AskSector(decision.Order!, addresses, frame);
            if (kind is "Move" or "Hold" or "Rally" && order.Sector is null)
                return AskSector(decision.Order!, addresses, frame);
            return decision;
        }

        if (raw.Length is >= 2 and <= 24 && Sectors(text, frame).Length == 0 &&
            (input.entityId > 0 && owned.Any(entity => entity.Id == input.entityId && entity.Callsign is null)
            || owned.Count(entity => entity.Callsign is null) == 1) && Regex.IsMatch(raw, @"^[\p{L}\p{N}][\p{L}\p{N} -]*$"))
            return Name(owner, raw, input.entityId, owned);

        return new(Remote: true);
    }

    internal CompileContext Context(string owner, Utterance input, Frame frame, string? original, Plan? program)
    {
        var types = pack.Units;
        var units = frame.Entities.Where(entity => entity.OwnerId == owner && !string.IsNullOrEmpty(entity.Callsign))
            .Take(48).Select(entity =>
            {
                var type = types.First(t => t.Id == entity.TypeId);
                return new CompileUnit(entity.Id, entity.Callsign!, type.Name, entity.Sector, type.Ability?.Id ?? "", type.Events);
            }).ToArray();
        string words = original is null ? input.text : $"{original.TrimEnd(' ', '.', ',', ';', '!', '?', ':')}\n{input.text}";
        var mentions = FindCallsignMentions(words, units);
        return new(input.text, units, types.Select(type => type.Id).ToArray(), input.sector, input.entityId, Boss(frame),
            (int)pack.Rules.EventWindowSeconds, (int)pack.Rules.OverrideSeconds, program, original, Sectors(input.text, frame),
            mentions, program is null ? GroundedFreezeVolley(words, units, mentions) : null);
    }

    private static ProposedRule[]? GroundedFreezeVolley(string text, CompileUnit[] units, CompileCallsign[] mentions)
    {
        if (mentions.Select(mention => mention.EntityId).Distinct().Count() != 2)
            return null;
        var clauses = text.Split([',', '.', ':', ';', '!', '?'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (clauses.Length == 3 && SimpleTacticHeading.IsMatch(ProgramWords(clauses[0])))
            clauses = clauses[1..];
        if (clauses.Length != 2)
            return null;

        var frost = Actor(FreezeClause.Match(ProgramWords(clauses[0])), "freeze_pulse");
        var grom = Actor(VolleyClause.Match(ProgramWords(clauses[1])), "bombard");
        return frost is not null && grom is not null
            ? [new(frost.Id, frost.Ability, 0, "EnemyGroupInRange", 1, "", 0, true),
                new(grom.Id, grom.Ability, frost.Id, "TargetsFrozen", 1, "", 0, true)]
            : null;

        CompileUnit? Actor(System.Text.RegularExpressions.Match match, string ability)
        {
            if (!match.Success)
                return null;
            string address = match.Groups["actor"].Value;
            var ids = mentions.Where(mention =>
            {
                string name = ProgramWords(mention.Text);
                return address == name || address == $"{name} {name}";
            }).Select(mention => mention.EntityId).Distinct().ToArray();
            return ids.Length == 1 ? units.FirstOrDefault(unit => unit.Id == ids[0] && unit.Ability == ability) : null;
        }
    }

    private static CompileCallsign[] FindCallsignMentions(string text, CompileUnit[] units)
    {
        var names = units.GroupBy(unit => Normalize(unit.Name)).ToDictionary(group => group.Key, group => group.ToArray());
        var aliases = units.SelectMany(unit => Genitive(Normalize(unit.Name)).Select(alias => (alias, unit)))
            .Where(item => !names.ContainsKey(item.alias)).GroupBy(item => item.alias);
        var bindings = names.Where(pair => pair.Value.Length == 1).ToDictionary(pair => pair.Key, pair => pair.Value[0].Id);
        foreach (var group in aliases)
        {
            var ids = group.Select(item => item.unit.Id).Distinct().ToArray();
            if (ids.Length == 1)
                bindings.Add(group.Key, ids[0]);
        }
        if (bindings.Count == 0)
            return [];
        string pattern = string.Join("|", bindings.Keys.OrderByDescending(key => key.Length).Select(Regex.Escape));
        return Pattern(@"(?<![\p{L}\d])(?:" + pattern + @")(?![\p{L}\d])").Matches(Normalize(text))
            .Select(match => new CompileCallsign(match.Value, bindings[match.Value])).Distinct().ToArray();
    }

    internal static VoiceDecision? UnfinishedTactic(CompileContext context, VoiceDecision? waiting, Plan? program)
    {
        if (!Tactical.IsMatch(Normalize(context.Text)) && waiting?.Missing != "tacticAction")
            return null;
        var clauses = context.Text.Split([',', '.', ':', ';', '!', '?'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (clauses.Length < 2 && waiting?.Missing != "tacticAction")
            return null;
        string last = Regex.Replace(Normalize(clauses.LastOrDefault() ?? ""), @"^(?:(?:а|и|затем|потом)\s+)+", "");
        var mention = context.CallsignMentions?.FirstOrDefault(item => item.Text == last);
        var unit = context.Units.FirstOrDefault(item => item.Id == mention?.EntityId);
        return unit is null ? null : new(Missing: "tacticAction", Message: $"Что должен сделать «{unit.Name}»?",
            Entity: unit.Id, ProgramId: program?.ProgramId);
    }

    internal VoiceDecision ModelResult(string owner, Intent intent, Utterance input, Frame frame, Plan? previous, CompileContext context)
    {
        if (context.GroundedRules is { Length: > 0 } fixedRules)
            intent = new("Install", 0, "", "", "", 0, 0, 0, "", fixedRules, Empty(intent.TacticName) ?? "Заморозка и залп");
        string? sector = ExactSector(intent.Sector, frame);
        var owned = frame.Entities.Where(entity => entity.OwnerId == owner).ToArray();
        var order = new GameOrder(owner, intent.Kind, Empty(intent.Type), sector, intent.Entity,
            Empty(intent.Callsign), TargetId: intent.Target, DurationTicks: Math.Clamp(intent.Seconds, 0, 60) * pack.Rules.TickRate,
            Count: Math.Max(1, intent.Count));
        if (intent.Kind == "Clarify" && intent.Missing is "entity" or "tactic" &&
            (previous is not null || Tactical.IsMatch(Normalize(input.text)) || Tactical.IsMatch(Normalize(context.Clarification ?? ""))))
        {
            var participants = (context.CallsignMentions ?? []).Select(mention => mention.EntityId).Distinct()
                .Select(id => owned.FirstOrDefault(unit => unit.Id == id)).OfType<Entity>().ToArray();
            if (participants.Length > 0)
            {
                string known = string.Join(", ", participants.Select(unit => $"«{unit.Callsign}»"));
                if (intent.Missing == "entity" && participants.Length == 1)
                    return new(Missing: "entity", Message: $"Распознал {known}. Кто выполняет второе действие?",
                        Options: ActorCandidates(owned.Where(unit => unit.Id != participants[0].Id).ToArray()), ProgramId: previous?.ProgramId);
                return new(Missing: "tactic", Message: $"Распознал {known}. Уточни действие или условие срабатывания.",
                    ProgramId: previous?.ProgramId);
            }
        }
        if (previous is not null && intent.Kind is not ("Install" or "RenameTactic"))
            return new(Missing: "tactic", Message: $"Что изменить в тактике «{previous.Name ?? "Тактика"}»?", ProgramId: previous.ProgramId);
        switch (intent.Kind)
        {
            case "Unsupported":
                return Info("Не понял приказ. Например, «Построй Гром в A12» или «Тоха, иди в C4».");
            case "Clarify":
                return intent.Missing switch
                {
                    "sector" => AskSector(order with { Kind = intent.Entity == 0 ? "Build" : "" }, Sectors(input.text, frame), frame),
                    "type" => new(order with { Kind = "Build" }, "type", "Какой чертёж использовать?", Types()),
                    "entity" => new(order with { Kind = "" }, "entity", "Уточните позывной объекта.", ActorCandidates(owned)),
                    "callsign" => new(order with { Kind = "Name" }, "callsign", "Какой позывной присвоить?"),
                    _ => new(Message: "Уточните цель или опишите условие и действие тактики.", Missing: "tactic")
                };
            case "Inspect":
            case "ShowTactic":
                if (intent.Entity > 0 && owned.All(entity => entity.Id != intent.Entity))
                    return new(Missing: "entity", Message: "Уточните позывной объекта.", Options: ActorCandidates(owned));
                return new(Info: intent.Kind == "Inspect" ? "Inspect" : "Tactic", Entity: intent.Entity);
            case "Radio":
                return new(Info: "Radio", Value: intent.Callsign);
            case "Build":
                string spoken = input.text.Trim().TrimEnd('.', '!', '?');
                var suffix = NameSuffix.Match(spoken);
                if (suffix.Success)
                    order = order with { Callsign = BuildCallsign(spoken, suffix) };
                var sectors = Sectors(suffix.Success ? spoken[..suffix.Index] : spoken, frame);
                if (intent.Entity != 0 || !pack.Units.Any(type => type.Id == intent.Type))
                    return new(order with { Kind = "Build", TypeId = null }, "type", "Какой чертёж использовать?", Types());
                if (sector is null || !sectors.Contains(sector) && !RefersToSelection(input, sector))
                    return AskSector(order, sectors, frame);
                return new(order);
            case "RenameTactic":
                if (previous is null)
                    return Info("Назови тактику, которую нужно переименовать.");
                return Empty(intent.TacticName) is { } newName
                    ? new(new(owner, "Install", Plan: previous with { Name = newName }))
                    : new(Missing: "tactic", Message: "Как назвать тактику?", ProgramId: previous.ProgramId);
            case "Install":
                if (intent.Rules is not { Length: > 0 } rules || rules.Length > pack.Rules.MaxRules
                    || rules.Any(rule => rule is null || rule.Window is < 0 or > 30))
                    return new(Message: "Опишите, что запускает тактику и кто действует.", Missing: "tactic", ProgramId: previous?.ProgramId);
                var title = QuotedTactic.Match(input.text);
                string name = previous?.Name ?? (title.Success ? title.Groups[1].Value : Empty(intent.TacticName)) ?? "Тактика";
                var program = new Plan(previous?.ProgramId ?? Guid.NewGuid().ToString("N"), previous?.BaseVersion ?? 0,
                    rules.Select((rule, index) => new Genesis.Simulation.TacticRule($"rule-{index + 1}", rule.Trigger, rule.After, rule.Actor,
                        rule.Ability, (rule.Window == 0 ? (int)pack.Rules.EventWindowSeconds : rule.Window) * pack.Rules.TickRate,
                        rule.Group == 0 && rule.After != 0 ? 1 : rule.Group, Empty(rule.Sector), rule.Wait)).ToArray(), name);
                return new(order with { Plan = program });
            case "Name":
            case "Produce":
            case "Move":
            case "Hold":
            case "Fire":
            case "Crush":
            case "Resume":
            case "Rally":
            case "Dismantle":
                if (!owned.Any(entity => entity.Id == intent.Entity))
                    return new(order, "entity", "Уточните позывной объекта.", ActorCandidates(owned));
                if (intent.Kind is "Move" or "Hold" or "Crush" or "Rally" &&
                    (sector is null || !Sectors(input.text, frame).Contains(sector) && !RefersToSelection(input, sector)))
                    return AskSector(order, Sectors(input.text, frame), frame);
                if (intent.Kind == "Fire" && intent.Target != 0 && !frame.Entities.Any(entity => entity.Id == intent.Target && entity.Team == "Enemy"))
                    return Info("Названная цель пока не видна в телеметрии.");
                return new(order);
            default:
                return Info("Этот тип приказа недоступен.");
        }
    }

    private VoiceDecision Build(string owner, string raw, Utterance input, Frame frame, Entity[] owned)
    {
        var suffix = NameSuffix.Match(raw);
        string before = suffix.Success ? raw[..suffix.Index] : raw;
        string text = Normalize(before);
        string? name = BuildCallsign(raw, suffix);
        var types = pack.Units.Where(type => HasWord(text, Normalize(type.Name))
            || BuildNouns.TryGetValue(type.Id, out var nouns) && nouns.Any(noun => HasWord(text, noun))).ToArray();
        var support = owned.Where(entity => entity.TypeId == "bastion" && entity.Callsign is not null &&
            Regex.IsMatch(text, @"\bна\s+(?:бастионе\s+)?" + Regex.Escape(Normalize(entity.Callsign)) + @"(?![\p{L}\d])")).ToArray();
        var sector = Sectors(text, frame);
        if (sector.Length == 0 && support.Length == 1)
            sector = [support[0].Sector];
        if (sector.Length == 0 && ExactSector(input.sector, frame) is { } selected
            && Regex.IsMatch(text, @"\b(?:там|здесь|выбранн\w+)\b"))
            sector = [selected];

        var order = new GameOrder(owner, "Build", types.Length == 1 ? types[0].Id : null,
            sector.Length == 1 ? sector[0] : null, Callsign: name,
            SupportEntityId: support.Length == 1 ? support[0].Id : 0,
            GroundOnly: Regex.IsMatch(text, @"\bна\s+земле\b"));
        if (types.Length != 1)
            return new(order, "type", "Какой чертёж использовать?", Types(),
                Remote: types.Length == 0 && text[BuildWord.Match(text).Length..].Trim(' ', ',').Length > 0);
        if (support.Length > 1 || support.Length == 0 && Regex.IsMatch(text, @"\bна (?:стене|бастионе|платформе)\b"))
            return new(order, "support", "На какой Бастион поставить башню?", ActorCandidates(owned.Where(e => e.TypeId == "bastion").ToArray()));
        if (sector.Length != 1)
            return AskSector(order, sector, frame) with { Remote = sector.Length == 0 && CoordinateHint.IsMatch(text) };
        return new(order);
    }

    private static string? BuildCallsign(string raw, System.Text.RegularExpressions.Match suffix) =>
        suffix.Success ? Empty(raw[(suffix.Index + suffix.Length)..].Trim(' ', ',', '"', '«', '»')) : null;

    private VoiceDecision Name(string owner, string value, int selected, Entity[] owned)
    {
        if (selected > 0 && owned.All(entity => entity.Id != selected))
            return Info("Объект больше недоступен. Уточните, кому нужен позывной.");
        var pending = owned.Where(entity => string.IsNullOrEmpty(entity.Callsign)).OrderBy(entity => entity.Id).ToArray();
        var names = Regex.Split(value, @"\s*,\s*|\s+и\s+", RegexOptions.IgnoreCase);
        if (names.Length > 1 && names.Length == pending.Length && pending.All(entity => entity.TypeId == "infantry"))
            return new(new GameOrder(owner, "NameBatch", Assignments: pending.Zip(names,
                (entity, callsign) => new CallsignAssignment(entity.Id, callsign.Trim())).ToArray()));

        int id = owned.Any(entity => entity.Id == selected) ? selected : pending.Length == 1 ? pending[0].Id : 0;
        if (id == 0)
            return new(new(owner, "Name", Callsign: Empty(value)), "entity", "Какому объекту присвоить позывной?", ActorCandidates(pending));
        if (string.IsNullOrWhiteSpace(value))
            return new(new(owner, "Name", EntityId: id), "callsign", "Какой позывной присвоить?");
        return new(new(owner, "Name", EntityId: id, Callsign: value.Trim(' ', '"', '«', '»')));
    }

    private VoiceDecision CompleteAnswer(string owner, string raw, Utterance input, Frame frame,
        VoiceDecision waiting, Entity[] owned, string? original)
    {
        var order = waiting.Order;
        var normalized = Normalize(raw);
        switch (waiting.Missing, order)
        {
            case ("sector", not null):
                var sectors = Sectors(raw, frame);
                return sectors.Length == 1 ? new(order with { Sector = sectors[0] }) :
                    AskSector(order, sectors, frame) with { Remote = sectors.Length == 0 && CoordinateHint.IsMatch(normalized), Value = original };
            case ("type", not null):
                var matches = pack.Units.Where(unit => Normalize(unit.Name) == normalized || unit.Id == normalized).ToArray();
                if (matches.Length != 1)
                    return waiting;
                order = order with { TypeId = matches[0].Id };
                return order.Sector is null ? AskSector(order, [], frame) : new(order);
            case ("entity", { Kind.Length: > 0 }):
                var candidates = Resolve(normalized, owned, 0);
                if (waiting.Options is { Length: > 0 } options)
                {
                    int index = Ordinal(normalized.Replace("номер ", ""));
                    if (index >= 1 && index <= options.Length)
                        candidates = owned.Where(entity => entity.Id == options[index - 1].entityId).ToArray();
                    else
                        candidates = candidates.Where(entity => options.Any(option => option.entityId == entity.Id)).ToArray();
                }
                if (candidates.Length != 1)
                    return waiting;
                order = order with { EntityId = candidates[0].Id };
                if (order.Kind == "Name" && string.IsNullOrWhiteSpace(order.Callsign))
                    return new(order, "callsign", "Какой позывной присвоить?");
                return order.Kind is "Move" or "Hold" or "Crush" or "Rally" && order.Sector is null
                    ? AskSector(order, [], frame) : new(order);
            case ("support", not null):
                if (normalized is "земля" or "на земле" or "землю")
                    return new(order with { GroundOnly = true, SupportEntityId = 0 });
                var support = Resolve(normalized, owned.Where(e => e.TypeId == "bastion").ToArray(), 0);
                return support.Length == 1 ? new(order with { SupportEntityId = support[0].Id, Sector = support[0].Sector }) : waiting;
            case ("callsign", not null):
                return order.EntityId > 0 && raw.Length <= 24 ? new(order with { Callsign = raw }) : Name(owner, raw, input.entityId, owned);
            case ("deck", _):
                return Loadout(owner, "колода " + normalized) ?? waiting;
            case ("upgrade", _):
                return Parse(owner, new Utterance { text = $"{raw} улучшение" }, frame, null, null);
            case ("program", _):
                return ChooseProgram(owner, normalized, frame, waiting, original);
            default:
                return new(Remote: true, Value: original, ProgramId: waiting.ProgramId);
        }
    }

    private VoiceDecision? Loadout(string owner, string text)
    {
        if (!Regex.IsMatch(text, @"\b(?:колода|колоду|колоды|пресет)\b")
            && text is not ("начни подготовку" or "начать подготовку"))
            return null;

        string[]? deck = null;
        if (HasWord(text, "периметр") || text is "начни подготовку" or "начать подготовку")
            deck = pack.DeckPresets[0];
        else if (HasWord(text, "связка") || HasWord(text, "связку"))
            deck = pack.DeckPresets[1];
        else
        {
            var types = pack.Units.Where(type => HasWord(text, Normalize(type.Name))
                || BuildNouns.TryGetValue(type.Id, out var nouns) && nouns.Any(noun => HasWord(text, noun)))
                .Select(type => type.Id).ToArray();
            if (types.Length == pack.Rules.DeckSize)
                deck = types;
        }

        return deck is not null ? new(new GameOrder(owner, "Loadout", Deck: deck))
            : new(Missing: "deck", Message: $"Скажите «Колода Периметр», «Колода Связка» или назовите {pack.Rules.DeckSize} чертежей.");
    }

    private static int Ordinal(string text) => text.Trim(' ', ',', '.') switch
    {
        "первое" or "первая" or "первый" or "один" or "1" => 1,
        "второе" or "вторая" or "второй" or "два" or "2" => 2,
        "третье" or "третья" or "третий" or "три" or "3" => 3,
        _ => 0
    };

    private VoiceDecision AskSector(GameOrder order, string[] sectors, Frame frame)
    {
        var map = pack.Maps[frame.LevelIndex];
        string range = $"Доступны A1–{(char)('A' + map.Columns - 1)}{map.Rows}.";
        var options = sectors.Select(sector => new Candidate { label = sector, value = sector }).ToArray();
        return new(order, "sector", sectors.Length > 1 ? "Какой из секторов выбрать?" : $"В каком секторе? {range}", options);
    }

    private string[] Sectors(string text, Frame frame)
    {
        string normalized = Normalize(text);
        var found = new List<string>();
        foreach (System.Text.RegularExpressions.Match match in SectorCode.Matches(normalized))
            if (sectorAliases.TryGetValue(match.Groups[1].Value, out var column))
                found.Add(column + Number(match.Groups[2].Value));
        foreach (System.Text.RegularExpressions.Match match in spokenSector.Matches(normalized))
            if (sectorAliases.TryGetValue(match.Groups[1].Value, out var column))
                found.Add(column + Number(match.Groups[2].Value));
        return found.Distinct(StringComparer.Ordinal).Where(sector => ExactSector(sector, frame) is not null).ToArray();
    }

    private string? ExactSector(string? sector, Frame frame)
    {
        if (sector is null || sector.Length is < 2 or > 3 || !int.TryParse(sector.AsSpan(1), out int row))
            return null;
        var map = pack.Maps[frame.LevelIndex];
        char column = char.ToUpperInvariant(sector[0]);
        return column >= 'A' && column < 'A' + map.Columns && row >= 1 && row <= map.Rows ? $"{column}{row}" : null;
    }

    private VoiceDecision Inspect(string text, Entity[] owned, int selected, Frame frame)
    {
        var result = ResolveInfo("Inspect", text, owned, selected);
        if (result.Info is not null)
            return result;
        string name = Normalize(text);
        var type = pack.Enemies.FirstOrDefault(enemy => Normalize(enemy.Name) == name || Genitive(Normalize(enemy.Name)).Contains(name));
        var enemy = frame.Entities.FirstOrDefault(entity => entity.Team == "Enemy" && entity.TypeId == type?.Id);
        return enemy is null ? result : new(Info: "Inspect", Entity: enemy.Id);
    }

    private VoiceDecision ResolveInfo(string view, string raw, Entity[] owned, int selected)
    {
        var text = Normalize(raw);
        var entities = Resolve(text, owned, selected);
        if (entities.Length == 0)
            entities = owned.Where(entity => entity.Callsign is not null && Genitive(Normalize(entity.Callsign)).Contains(text)).ToArray();
        return entities.Length == 1 ? new(Info: view, Entity: entities[0].Id)
            : new(Missing: "entity", Message: "Уточните позывной объекта.", Options: ActorCandidates(entities.Length > 0 ? entities : owned));
    }

    private VoiceDecision ForActor(GameOrder order, Entity[] actors, Entity[] owned) => actors.Length == 1
        ? new(order with { EntityId = actors[0].Id })
        : new(order, "entity", actors.Length == 0 ? "Назовите позывной объекта." : "Какому объекту отдать приказ?",
            ActorCandidates(actors.Length == 0 ? owned : actors));

    private static string[] Genitive(string name)
    {
        if (name.Length < 2 || name.Any(c => (c < 'а' || c > 'я') && c is not (' ' or '-')))
            return [];
        return name[^1] switch
        {
            'а' => [name[..^1] + "ы", name[..^1] + "и", name[..^1] + "у"],
            'я' => [name[..^1] + "и", name[..^1] + "ю"],
            'й' or 'ь' => [name[..^1] + "я"],
            _ => [name + "а"]
        };
    }

    private Entity[] Resolve(string actor, Entity[] entities, int selected)
    {
        if (string.IsNullOrWhiteSpace(actor))
            return entities.Where(entity => entity.Id == selected).ToArray();
        if (actor.StartsWith('#') && int.TryParse(actor.AsSpan(1), out int id))
            return entities.Where(entity => entity.Id == id).ToArray();
        var names = entities.Where(entity => entity.Callsign is not null && Normalize(entity.Callsign) == actor).ToArray();
        if (names.Length > 0)
            return names;
        var combined = entities.Where(entity => entity.Callsign is not null
            && Normalize(pack.Units.First(u => u.Id == entity.TypeId).Name) + " " + Normalize(entity.Callsign) == actor).ToArray();
        if (combined.Length > 0)
            return combined;
        string? type = pack.Units.FirstOrDefault(unit => Normalize(unit.Name) == actor)?.Id ?? Roles.GetValueOrDefault(actor);
        return entities.Where(entity => entity.TypeId == type && entity.Callsign is not null).ToArray();
    }

    private Candidate[] Types() => pack.Units.Select(unit => new Candidate { label = unit.Name, value = unit.Name }).ToArray();
    private static Candidate[] ActorCandidates(Entity[] entities) => entities.Take(16).Select(entity => new Candidate
    {
        entityId = entity.Id,
        label = $"{entity.Callsign ?? entity.TypeId} · {entity.Sector}",
        value = entity.Callsign ?? $"#{entity.Id}"
    }).ToArray();

    private static Plan[] Programs(string owner, Frame frame) =>
        frame.Programs.Where(program => program.OwnerId == owner).Select(program => program.Plan).ToArray();

    private static string ProgramWords(string text) =>
        Regex.Replace(Normalize(text), @"[^\p{L}\p{N}]+", " ").Trim();

    private static bool MentionsProgram(string text, Plan plan) =>
        plan.Name is { } name && ProgramWords(name) is { Length: > 0 } words && HasWord(ProgramWords(text), words);

    private static VoiceDecision EditProgram(string owner, Utterance input, Frame frame, string text)
    {
        var owned = Programs(owner, frame);
        if (owned.Length == 0)
            return Info("Сначала задай тактику.");
        var quoted = QuotedTactic.Match(text);
        var named = owned.Where(plan => quoted.Success
            ? plan.Name is { } name && ProgramWords(name) == ProgramWords(quoted.Groups[1].Value)
            : MentionsProgram(text, plan)).ToArray();
        if (named.Length == 1)
            return new(Remote: true, ProgramId: named[0].ProgramId);
        if (quoted.Success || named.Length > 1)
            return AskProgram(named.Length == 0 ? owned : named);
        if (owned.FirstOrDefault(plan => plan.ProgramId == input.programId) is { } selected)
            return new(Remote: true, ProgramId: selected.ProgramId);
        if (owned.Length == 1)
            return new(Remote: true, ProgramId: owned[0].ProgramId);
        var addressed = owned.Where(plan => plan.Rules.Any(rule => rule.EntityId == input.entityId || rule.SourceEntityId == input.entityId)).ToArray();
        return addressed.Length == 1 ? new(Remote: true, ProgramId: addressed[0].ProgramId) : AskProgram(owned);
    }

    private static VoiceDecision AskProgram(Plan[] plans, bool viewing = false) =>
        new(Missing: "program", Message: viewing ? "Какую тактику показать? Назови её или скажи номер." :
            "Какую тактику изменить? Назови её или скажи номер.",
            Options: plans.Take(12).Select((plan, index) => new Candidate
            {
                label = $"{index + 1}. {plan.Name ?? "Тактика"}",
                value = plan.ProgramId
            }).ToArray(), Value: viewing ? "view" : null);

    private static VoiceDecision ChooseProgram(string owner, string reply, Frame frame, VoiceDecision waiting, string? original)
    {
        var options = waiting.Options ?? [];
        var owned = Programs(owner, frame);
        int index = Ordinal(reply.Replace("номер ", ""));
        var selected = index >= 1 && index <= options.Length
            ? owned.Where(plan => plan.ProgramId == options[index - 1].value).ToArray()
            : owned.Where(plan => plan.Name is { } name && ProgramWords(name) == ProgramWords(reply)
                && options.Any(option => option.value == plan.ProgramId)).ToArray();
        if (selected.Length != 1)
            return waiting;
        return waiting.Value == "view"
            ? new(Info: "Tactic", Value: selected[0].ProgramId)
            : new(Remote: true, Value: original, ProgramId: selected[0].ProgramId);
    }

    private int Boss(Frame frame) =>
        frame.Entities.FirstOrDefault(entity => entity.Team == "Enemy" && pack.Enemies.Any(e => e.Id == entity.TypeId && e.Boss))?.Id ?? 0;

    private static int ProductionCount(string text)
    {
        var match = Regex.Match(text, @"\b(\d{1,2}|одного|двух|двое|троих|трех|трое|четырех|четверых)\s+пехот");
        return match.Success ? Math.Max(1, Number(match.Groups[1].Value)) : 1;
    }

    private static int Number(string text)
    {
        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            return number;
        if (text.StartsWith("двадцать ") || text.StartsWith("тридцать "))
            return (text.StartsWith("двадцать ") ? 20 : 30) + Math.Max(0, Array.IndexOf(Numbers, text[(text.IndexOf(' ') + 1)..]));
        return text switch
        {
            "двадцать" => 20, "тридцать" => 30, "одну" or "одного" => 1,
            "две" or "двух" or "двое" => 2, "троих" or "трех" or "трое" => 3, "четырех" or "четверых" => 4,
            _ => Array.IndexOf(Numbers, text)
        };
    }

    internal static bool CanStartAfterExpiredDialogue(string input, VoiceDecision decision)
    {
        if (decision.Info is "Cancel" or "Rotation"
            || decision.Order?.Kind is "Name" or "NameBatch")
            return false;
        if (decision.Order is not null || decision.Info is not null)
            return true;
        string normalized = Normalize(input);
        return decision.Remote && (Tactical.IsMatch(normalized) || ActionWord.IsMatch(normalized) ||
            TacticEditWord.IsMatch(normalized) || NameSuffix.IsMatch(normalized));
    }

    internal static string Normalize(string text) =>
        string.Join(' ', text.Normalize(NormalizationForm.FormC).ToLowerInvariant().Replace('ё', 'е')
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    internal static string? ScopedCallsign(Utterance input)
    {
        if (input.origin == "text")
            return input.text.Trim();
        string text = input.text.Trim().TrimEnd('.', '!', '?');
        var prefix = ScopedNamePrefix.Match(text);
        if (prefix.Success)
            return Empty(text[prefix.Length..].Trim(' ', ',', '"', '«', '»'));
        if (BuildWord.IsMatch(text) || ActionWord.IsMatch(text) || TacticEditWord.IsMatch(text)
            || Normalize(text) is "да" or "нет" or "отмена" or "начни волну" or "следующая волна")
            return null;
        return Empty(text);
    }

    internal static string? Empty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;
    private static bool RefersToSelection(Utterance input, string sector) =>
        string.Equals(input.sector, sector, StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(Normalize(input.text), @"\b(?:там|здесь|выбранн\w+)\b");
    private static bool HasWord(string text, string word) => Regex.IsMatch(text, @"(?<![\p{L}\d])" + Regex.Escape(word) + @"(?![\p{L}\d])");
    private static VoiceDecision Info(string message) => new(Message: message, Info: "Message");
    private static Regex Pattern(string text) => new(text, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, PatternLimit);
}
