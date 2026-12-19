using System.Collections.Concurrent;
using System.Text.Json;
using Genesis.Contracts;
using Genesis.Simulation;
using Frame = Genesis.Simulation.WorldSnapshot;
using Plan = Genesis.Simulation.TacticPlan;
using Rule = Genesis.Simulation.TacticRule;
using SimEvent = Genesis.Simulation.WorldEvent;

namespace Genesis.Application;

public sealed partial class PlayerDialogue
{
    private const int DraftSeconds = 45;
    private const int MaxTrackedCommands = 8192;
    private readonly string owner;
    private readonly Match match;
    private readonly IIntentCompiler compiler;
    private readonly VoiceOrders voice;
    private readonly Action<string, string, object> send;
    private readonly Action<string> log;
    private readonly Dictionary<string, CommandStatus> commands = new(StringComparer.Ordinal);
    private readonly Dictionary<(string, int), string> sentDrafts = [];
    private readonly HashSet<string> inputIds = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<Compiled> compiled = new();
    private Conversation? current;
    private Conversation? suspended;
    private int level;
    private long lastPlacementTick = -100;
    private bool hasPendingCompile;

    public PlayerDialogue(string owner, Match match, IIntentCompiler compiler,
        Action<string, string, object> send, Action<string> log)
    {
        this.owner = owner;
        this.match = match;
        this.compiler = compiler;
        this.send = send;
        this.log = log;
        voice = new(match.Pack);
        level = match.LevelInstanceId;
    }

    public SessionState State() => new()
    {
        ownerId = owner,
        pending = commands.Values.Where(command => command.Level == level)
            .OrderByDescending(command => command.Message.receivedTick).Take(32).Select(command => command.Message).ToArray(),
        dialogue = current is not null ? Update(current) : null
    };

    public void Advance(Frame frame)
    {
        if (match.LevelInstanceId != level)
        {
            StopCompile(current);
            StopCompile(suspended);
            current = suspended = null;
            level = match.LevelInstanceId;
        }

        if (suspended is { } saved && saved.Expires <= match.Tick)
            suspended = null;
        if (current is { } open && open.Expires <= match.Tick)
        {
            StopCompile(open);
            current = null;
            Notify(open.Request, "Expired", "Срок проекта истёк. Повторите приказ.");
        }

        while (compiled.TryDequeue(out var result))
        {
            hasPendingCompile = false;
            if (current is not { } active || active.Id != result.DialogueId || active.Revision != result.Revision
                || result.Level != level || active.Expires <= match.Tick)
                continue;

            log($"compile request={result.Request} model={compiler.Model} tier={result.Result.Tier ?? "unknown"} ms={result.Result.Ms} input={result.Result.InputTokens} output={result.Result.OutputTokens} ok={result.Result.Intent is not null}");
            active.CompilationMs = result.Result.Ms;
            if (result.Result.Intent is null)
            {
                if (result.Fallback is { } fallback)
                    ApplyDecision(active, fallback, frame, sendImmediately: true);
                else
                {
                    active.State = "Rejected";
                    active.Message = result.Result.Error;
                    Send(active);
                }
                continue;
            }
            var decision = active.Scope is null
                ? voice.ModelResult(owner, result.Result.Intent, result.Input, frame, result.Program, result.Context)
                : ScopedCompilerDecision(active.Scope, result, frame);
            if (result.Result.Intent.Kind == "Unsupported" && result.Fallback is { } local)
                decision = local;
            ApplyDecision(active, decision, frame, sendImmediately: true);
        }
    }

    public void Handle(string type, string request, string json, Frame frame)
    {
        if (string.IsNullOrWhiteSpace(request))
            return;
        try
        {
            switch (type)
            {
                case "SubmitUtterance":
                    if (GameJson.Read<Utterance>(json) is { } utterance)
                        Submit(utterance, request, frame);
                    break;
                case "OrderProposal":
                    if (GameJson.Read<OrderInput>(json) is { } proposal)
                        Propose(proposal, request, frame);
                    break;
                case "ConfirmDraft":
                    if (GameJson.Read<DraftConfirmation>(json) is { } confirm)
                        Confirm(confirm, request);
                    break;
                case "CancelDraft":
                    if (GameJson.Read<DraftConfirmation>(json) is { } cancel)
                        Close(cancel, request);
                    break;
                case "CancelCommand":
                    if (GameJson.Read<CommandReference>(json) is { } command)
                        Cancel(command, request);
                    break;
                case "ResumeDialogue":
                    Resume(request);
                    break;
                case "PlacementQuery":
                    if (GameJson.Read<PlacementQuery>(json) is { } placement)
                        Placement(placement, request, frame);
                    break;
                case "PreviewTactic":
                    if (GameJson.Read<DraftConfirmation>(json) is { } trial)
                        PreviewTactic(trial, request, frame);
                    break;
            }
        }
        catch (JsonException)
        {
            Reject(request, "InvalidPayload", "Некорректный формат приказа.");
        }
    }

    public void Observe(SimEvent worldEvent, long observedTick)
    {
        if (worldEvent.OwnerId != owner || worldEvent.CommandId is not { } id || !commands.TryGetValue(id, out var command))
            return;

        if (worldEvent.Kind is "BuildAccepted" or "ProductionStarted")
        {
            command.Message.entityId = worldEvent.SourceEntityId;
            return;
        }

        string? code = worldEvent.Kind switch
        {
            "CommandApplied" => "Applied",
            "CommandRejected" => "Failed",
            "CommandCancelled" => "Cancelled",
            "CommandFailed" => "Failed",
            _ => null
        };
        if (code is null)
            return;

        command.Message.code = code;
        command.Message.observedTick = observedTick;
        if (command.Message.entityId == 0)
            command.Message.entityId = worldEvent.SourceEntityId;
        command.Message.message = code switch
        {
            "Applied" => "Приказ исполнен.",
            "Cancelled" => "Приказ отменён.",
            _ => worldEvent.Reason ?? "Приказ не удалось применить."
        };
        command.Type = code == "Failed" ? "CommandFailed" : "CommandApplied";
        if (command.Level == match.LevelInstanceId || code == "Applied")
            send(command.Type, id, command.Message);
        log($"applied command={id} result={code} tick={worldEvent.ServerTick} observed={observedTick}");
    }

    private void Submit(Utterance input, string request, Frame frame)
    {
        if (input.text is null || input.text.Trim().Length is < 1 or > 500 || input.text.Any(char.IsControl))
        {
            Reject(request, "InvalidUtterance", "Допустима одна фраза длиной до 500 символов.");
            return;
        }
        if (commands.TryGetValue(request, out var known))
        {
            send(known.Type, request, known.Message);
            return;
        }
        if (!NewInput(request))
            return;

        log($"intentReceived request={request} origin={(input.origin is "voice" or "speech" ? "speech" : input.origin == "corrected" ? "corrected" : "text")} asrMs={Math.Clamp(input.asrMs, 0, 120000)} tick={match.Tick}");
        if (!string.IsNullOrEmpty(input.scope))
        {
            SubmitScoped(input, request, frame);
            return;
        }
        var revise = System.Text.RegularExpressions.Regex.Match(input.text, @"^исправь[\s,:]+(.+)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (revise.Success)
        {
            input.text = revise.Groups[1].Value;
            input.editDraft = true;
        }
        var existing = !string.IsNullOrEmpty(input.dialogueId) ? Locate(input.dialogueId) : current;
        bool scopedDialogue = existing?.Scope is not null;
        if (scopedDialogue)
            existing = null;
        var waiting = existing?.Waiting;
        var decision = voice.Parse(owner, input, frame, waiting, existing?.Original);
        if (!string.IsNullOrEmpty(input.dialogueId) && existing is null
            && (input.editDraft || !VoiceOrders.CanStartAfterExpiredDialogue(input.text, decision)))
        {
            if (scopedDialogue)
                Reject(request, "ScopeMismatch", "Ответьте в карточке, где был задан вопрос.");
            else
                Notify(request, "Expired", "Этот диалог уже закрыт. Повторите команду целиком.");
            return;
        }
        if (decision.Info == "Cancel")
        {
            if (existing is not null)
                Close(new() { draftId = existing.Id, draftRevision = existing.Revision }, request);
            else
                Notify(request, "Info", "Сейчас нет открытого проекта.");
            return;
        }
        if (decision.Info == "ResumeDialogue")
        {
            Resume(request);
            return;
        }
        if (decision.Info == "DirectOrder")
            decision = decision with { Info = null };
        if (decision.Info == "Rotation")
        {
            if (existing?.Prepared?.Order is not { Kind: "Build" } building
                || !int.TryParse(decision.Value, out var angle))
            {
                Notify(request, "Info", "Поворот доступен до отправки постройки.");
                return;
            }
            var rotated = Open(request, input.text, existing, preserve: true);
            ApplyDecision(rotated, new(building with { Rotation = (building.Rotation + angle) % 360 }),
                frame, sendImmediately: false);
            return;
        }
        if (decision.Info == "TestTactic")
        {
            PreviewInstalledTactic(input.entityId, request, frame);
            return;
        }
        if (decision.Info == "Recall")
        {
            var pending = commands.Values.Where(command => command.Level == level && command.Message.applyAtTick > match.Tick
                && command.Message.code == "Scheduled").OrderByDescending(command => command.Message.receivedTick).FirstOrDefault();
            if (pending is not null)
                Cancel(new() { commandId = pending.Message.commandId }, request);
            else
                Notify(request, "Info", "Новых приказов в очереди нет.");
            return;
        }
        if (decision.Info is { } info)
        {
            if (decision.Answer && existing is not null)
                Close(new() { draftId = existing.Id, draftRevision = existing.Revision }, request);
            Notify(request, "Info", decision.Message, info, decision.Entity, decision.Value);
            return;
        }

        // An unrelated complete command can interrupt a question without changing its bound entity or partial fields.
        Plan? draftPlan = existing?.Prepared?.Order.Plan;
        bool edit = existing is not null && (decision.Answer || input.editDraft
            || draftPlan is not null && draftPlan.ProgramId == input.programId);
        if (!edit)
            draftPlan = null;
        var conversation = Open(request, input.text, edit ? existing : null, preserve: true);
        if (decision.Remote && (compiler.Configured || decision.Missing is null))
        {
            var program = decision.ProgramId is { } id ? frame.Programs
                .FirstOrDefault(item => item.OwnerId == owner && item.Plan.ProgramId == id)?.Plan : draftPlan;
            var context = voice.Context(owner, input, frame, decision.Value, program);
            if (VoiceOrders.UnfinishedTactic(context, waiting, program) is { } incomplete)
            {
                ApplyDecision(conversation, incomplete, frame, sendImmediately: true);
                return;
            }
            StartCompile(conversation, input, context, program, decision.Missing is null ? null : decision);
            return;
        }
        ApplyDecision(conversation, decision, frame, sendImmediately: true);
    }

    private void StartCompile(Conversation conversation, Utterance input, CompileContext context,
        Plan? program, VoiceDecision? fallback = null)
    {
        if (hasPendingCompile)
        {
            conversation.State = "Rejected";
            conversation.Message = "Компилятор заканчивает предыдущий запрос. Повторите через секунду.";
            Send(conversation);
            return;
        }
        conversation.State = "Resolving";
        conversation.Message = "Разбираю приказ…";
        Send(conversation);
        var cancel = new CancellationTokenSource();
        conversation.Cancellation = cancel;
        hasPendingCompile = true;
        _ = Compile(context, input, conversation.Request, conversation.Id, conversation.Revision, level, program, fallback, cancel);
    }

    private async Task Compile(CompileContext context, Utterance input, string request, string id, int revision, int instance,
        Plan? program, VoiceDecision? fallback, CancellationTokenSource cancel)
    {
        CompileResult result;
        try
        {
            result = await compiler.CompileAsync(context, cancel.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            result = new(null, "Компилятор не смог обработать приказ. Повторите формулировку.", 0);
        }
        finally
        {
            cancel.Dispose();
        }
        compiled.Enqueue(new(id, revision, instance, input, request, result, program, fallback, context));
    }

    private void Propose(OrderInput input, string request, Frame frame)
    {
        if (commands.TryGetValue(request, out var known))
        {
            send(known.Type, request, known.Message);
            return;
        }
        if (!NewInput(request))
            return;
        if (input.kind is null || input.callsign?.Length > 100 || input.typeId?.Length > 80
            || input.sector?.Length > 12 || input.deck?.Length > 12 || input.memberIds?.Length > 32 || input.plan?.rules?.Length > match.Pack.Rules.MaxRules
            || input.plan?.rules?.Any(rule => rule is null || rule.ruleId?.Length > 64
                || rule.abilityId?.Length > 60 || rule.@event?.Length > 60 || rule.sector?.Length > 12) == true)
        {
            Reject(request, "InvalidOrder", "Некорректные параметры приказа.");
            return;
        }

        Plan? plan = input.plan is null || input.plan.schemaVersion != 1 || input.plan.rules is null ? null
            : new(input.plan.programId, input.plan.baseVersion, input.plan.rules.Select(rule => new Rule(
                rule.ruleId, rule.@event, rule.sourceEntityId, rule.entityId, rule.abilityId, rule.validForTicks,
                rule.groupSize, VoiceOrders.Empty(rule.sector), rule.waitForReady)).ToArray(), VoiceOrders.Empty(input.plan.name));
        var order = new GameOrder(owner, input.kind, VoiceOrders.Empty(input.typeId), VoiceOrders.Empty(input.sector),
            input.entityId, VoiceOrders.Empty(input.callsign), input.supportEntityId, input.rotation, input.deck,
            input.choiceId, plan, input.targetId, input.durationTicks, input.count, GroupId: input.groupId, MemberIds: input.memberIds, GroundOnly: input.groundOnly);
        if (order.Kind is "Loadout" or "StartWave" or "ChooseUpgrade" or "NextLevel")
        {
            var preview = match.Preview(order);
            if (preview.Prepared is { } prepared)
                Schedule(request, request, prepared, null);
            else
                Reject(request, preview.Code, preview.Message);
            return;
        }

        var existing = Locate(input.draftId);
        if (!string.IsNullOrEmpty(input.draftId) && (existing is null || input.draftRevision != existing.Revision))
        {
            Reject(request, "DraftConflict", "Эта версия проекта устарела. Откройте актуальную версию.");
            return;
        }
        var conversation = Open(request, DescribeOrder(order, frame), existing, preserve: true);
        bool quick = input.quick && order.Kind is "Move" or "Hold" or "Fire" or "Crush" or "Resume" or "GroupMove" or "GroupHold" or "GroupFire";
        ApplyDecision(conversation, new(order), frame, sendImmediately: quick);
    }

    private void ApplyDecision(Conversation conversation, VoiceDecision decision, Frame frame, bool sendImmediately)
    {
        if (decision.Info is { } info)
        {
            current = null;
            Notify(conversation.Request, "Info", decision.Message, info, decision.Entity, decision.Value);
            return;
        }
        if (decision.Missing is not null)
        {
            conversation.Waiting = decision;
            conversation.Message = decision.Message;
            conversation.State = "NeedsClarification";
            log($"clarificationRequested request={conversation.Request} field={decision.Missing}");
            Send(conversation);
            return;
        }
        if (decision.Order is not { } order || string.IsNullOrEmpty(order.Kind))
        {
            conversation.State = "Rejected";
            conversation.Message = decision.Message ?? "Уточните приказ целиком.";
            Send(conversation);
            return;
        }

        var preview = match.Preview(order);
        if (!preview.Ok || preview.Prepared is null)
        {
            conversation.State = "Rejected";
            conversation.Message = Explain(preview, order, frame);
            if (preview.Code == "NeedsSurface")
            {
                conversation.State = "NeedsClarification";
                var options = frame.Entities
                    .Where(entity => entity.OwnerId == owner && entity.TypeId == "bastion" && entity.Sector == order.Sector && entity.LifeState == "Active")
                    .Select(entity => Participant(entity.Id, frame)).ToList();
                if (match.Preview(order with { GroundOnly = true, SupportEntityId = 0 }).Ok)
                    options.Insert(0, new() { label = "На земле", value = "на земле" });
                conversation.Waiting = new(order, "support", preview.Message, options.ToArray());
            }
            else if (preview.Code == "NoPlacement" && order.Kind == "Build")
            {
                conversation.State = "NeedsClarification";
                conversation.Waiting = new(order, "sector", preview.Message, NeighborOptions(order, frame));
            }
            else if (order.Kind == "Name" && preview.Code is "InvalidName" or "DuplicateCallsign" or "ReservedName")
            {
                conversation.State = "NeedsClarification";
                conversation.Waiting = new(order, "callsign", preview.Message);
            }

            Send(conversation);
            return;
        }

        if (sendImmediately)
        {
            bool sent = Schedule(conversation.Request, conversation.Request, preview.Prepared, conversation);
            current = null;
            if (sent && suspended is not null)
                Notify(conversation.Request, "Info", "Приказ передан. Можно вернуться к отложенному диалогу.");
            return;
        }

        conversation.Expires = match.Tick + DraftSeconds * match.Pack.Rules.TickRate;
        conversation.Prepared = preview.Prepared;
        conversation.Draft = Card(conversation, preview.Prepared, frame);
        conversation.State = "DraftReady";
        conversation.Message = preview.Warning ?? "Проверьте приказ перед передачей.";
        log($"draftReady request={conversation.Request} draft={conversation.Id} version={conversation.Revision} kind={order.Kind} asrCompileMs={conversation.CompilationMs} tick={match.Tick}");

        Send(conversation);
    }

    private void Confirm(DraftConfirmation input, string request)
    {
        string id = SafeId(input.commandId) ? input.commandId : request;
        if (commands.TryGetValue(id, out var known))
        {
            send(known.Type, request, known.Message);
            return;
        }
        if (!string.IsNullOrEmpty(input.draftId)
            && sentDrafts.TryGetValue((input.draftId, input.draftRevision), out string? command)
            && commands.TryGetValue(command, out var prior))
        {
            send(prior.Type, request, prior.Message);
            return;
        }

        var conversation = Locate(input.draftId);
        if (conversation?.Prepared is not { } prepared || conversation.Revision != input.draftRevision
            || conversation.Expires <= match.Tick || prepared.LevelInstanceId != match.LevelInstanceId)
        {
            Reject(request, "DraftConflict", "Срок или версия проекта изменились. Откройте актуальный проект.");
            return;
        }
        log($"confirmed request={request} draft={conversation.Id} version={conversation.Revision} tick={match.Tick}");
        if (!Schedule(id, request, prepared, conversation))
            return;
        sentDrafts[(conversation.Id, conversation.Revision)] = id;
        if (current == conversation)
            current = null;
        else
            suspended = null;
        if (suspended is not null)
            Notify(request, "Info", "Приказ передан. Можно вернуться к отложенному диалогу.");
    }

    private bool Schedule(string id, string request, PreparedOrder prepared, Conversation? conversation)
    {
        if (!SafeId(id) || commands.Count >= MaxTrackedCommands)
        {
            Reject(request, "CommandLimit", "Очередь приказов заполнена или идентификатор недопустим.", conversation);
            return false;
        }
        var result = match.Schedule(id, prepared);
        if (!result.Ok)
        {
            Reject(request, result.Code, result.Message, conversation);
            return false;
        }
        var status = new CommandUpdate
        {
            commandId = id, code = result.Code, message = result.Message, draftId = conversation?.Id,
            draftRevision = conversation?.Revision ?? 0, applyAtTick = result.ApplyAtTick, receivedTick = match.Tick,
            observedTick = match.Tick, entityId = prepared.Order.EntityId
        };
        commands.Add(id, new(level, "CommandAccepted", status));
        send("CommandAccepted", request, status);
        log($"commandAccepted command={id} tick={match.Tick} apply={result.ApplyAtTick}");
        return true;
    }

    private void Cancel(CommandReference input, string request)
    {
        if (!SafeId(input.commandId))
        {
            Reject(request, "InvalidCommandId", "Выберите приказ в очереди.");
            return;
        }
        var result = match.Cancel(owner, input.commandId);
        if (!result.Ok)
            Reject(request, result.Code, result.Message);
    }

    private void Close(DraftConfirmation input, string request)
    {
        var conversation = Locate(input.draftId);
        if (conversation is null || conversation.Revision != input.draftRevision && !(input.draftRevision == 0 && conversation.Draft is null))
        {
            Reject(request, "DraftConflict", "Этот проект уже закрыт или изменён.");
            return;
        }
        StopCompile(conversation);
        if (current == conversation)
            current = null;
        else
            suspended = null;
        Notify(request, "Closed", "Проект отменён.");
    }

    private void Resume(string request)
    {
        if (suspended is not { } saved)
        {
            Notify(request, "Info", "Нет отложенного диалога.");
            return;
        }
        if (current is { State: "Resolving" })
            StopCompile(current);
        (current, suspended) = (saved, current?.State == "Resolving" ? null : current);
        saved.Request = request;
        Send(saved);
    }

    private Conversation Open(string request, string original, Conversation? existing, bool preserve)
    {
        if (existing is not null)
        {
            StopCompile(existing);
            if (suspended == existing)
                suspended = null;
        }
        if (current is not null && current != existing && preserve
            && current.State is "NeedsClarification" or "DraftReady")
            suspended = current;
        else if (current is { State: "Resolving" })
            StopCompile(current);
        string? previousText = existing?.Waiting is { Missing: not null } ? existing.Original : null;
        current = new()
        {
            Id = existing?.Id ?? Guid.NewGuid().ToString("N"),
            Request = request, Original = previousText is null ? original : $"{previousText} / {original}",
            Revision = (existing?.Revision ?? 0) + 1,
            Expires = match.Tick + DraftSeconds * match.Pack.Rules.TickRate
        };
        return current;
    }

    private void Placement(PlacementQuery query, string request, Frame frame)
    {
        if (match.Tick - lastPlacementTick < match.Pack.Rules.TickRate / 4)
            return;
        lastPlacementTick = match.Tick;
        var map = match.Pack.Maps[frame.LevelIndex];
        var placements = new List<PlacementView>();
        for (int z = 1; z <= map.Rows; z++)
        for (int x = 0; x < map.Columns && placements.Count < 100; x++)
        {
            var order = new GameOrder(owner, "Build", query.typeId, $"{(char)('A' + x)}{z}",
                SupportEntityId: query.supportEntityId, Rotation: query.rotation);
            var result = match.Preview(order);
            if (result.Code == "NeedsSurface")
                result = match.Preview(order with { GroundOnly = true });
            if (result.Prepared?.Placement is { } placement)
                placements.Add(View(placement));
        }
        send("PlacementOptions", request, new PlacementOptions { typeId = query.typeId, placements = placements.ToArray() });
    }

    private void PreviewInstalledTactic(int entity, string request, Frame frame)
    {
        if (frame.Phase is not ("Preparation" or "Intermission"))
        {
            Notify(request, "Info", "Пробный бой доступен в подготовке и между волнами.");
            return;
        }
        var programs = frame.Programs.Where(program => program.OwnerId == owner).ToArray();
        if (programs.Length > 1)
            programs = programs.Where(program => program.Plan.Rules.Any(rule => rule.EntityId == entity || rule.SourceEntityId == entity)).ToArray();
        if (programs.Length != 1)
        {
            Notify(request, "Info", "Задай тактику или выбери башню с установленной тактикой.");
            return;
        }
        var result = match.Preview(new(owner, "Install", Plan: programs[0].Plan));
        Notify(request, "Info", result.Prepared is { } prepared ? TrialSummary(prepared) : result.Message);
    }

    private void PreviewTactic(DraftConfirmation input, string request, Frame frame)
    {
        var conversation = Locate(input.draftId);
        if (frame.Phase is not ("Preparation" or "Intermission") || conversation?.Prepared is not { Order.Kind: "Install" } prepared
            || input.draftRevision != conversation.Revision)
        {
            Notify(request, "Info", "Проверка проекта доступна в подготовке и между волнами.");
            return;
        }
        conversation.Message = TrialSummary(prepared);
        Send(conversation);
    }

    private string TrialSummary(PreparedOrder prepared)
    {
        var summary = match.PreviewTactic(prepared)
            .Where(e => e.Kind is "GroupPulled" or "TargetsFrozen" or "ShotFired" or "ColdImmuneTargetDetected")
            .Take(8).Select(e => LabelEvent(e.Kind)).ToArray();
        return summary.Length == 0 ? "В пробном бою условия пока не сработали." : "Пробный бой: " + string.Join(" → ", summary);
    }

    private DraftCard Card(Conversation conversation, PreparedOrder prepared, Frame frame)
    {
        var order = prepared.Order;
        var pack = match.Pack;
        var details = new List<string>();
        int constructionTicks = (int)prepared.ConstructionTicks;
        if (prepared.Placement is { } placement)
            details.Add($"Сектор {placement.Sector}, клетка {placement.X + 1}/{placement.Z + 1}, высота {placement.Height}, поворот {placement.Rotation}°.");
        if (prepared.Cost > 0)
            details.Add($"Материалы {prepared.Cost}.");
        if (order.Kind is "Build" or "Produce")
        {
            details.Add(string.IsNullOrWhiteSpace(order.Callsign) ? "После начала понадобится позывной." : $"Позывной «{order.Callsign}».");
        }
        if (order.Assignments is { } names)
            foreach (var name in names)
                details.Add($"{Participant(name.EntityId, frame).label} получает позывной «{name.Callsign}».");
        if (order.Kind is "Move" or "Hold" or "Fire" or "Crush" or "GroupMove" or "GroupHold" or "GroupFire")
        {
            double seconds = order.DurationTicks > 0 ? order.DurationTicks / (double)pack.Rules.TickRate
                : order.Kind == "Crush" ? pack.Rules.CrushSeconds : pack.Rules.OverrideSeconds;
            details.Add($"Действует {seconds:0.#} с после доставки. Затем вернётся предыдущая программа.");
            if (order.TargetId != 0)
                details.Add($"Цель #{order.TargetId}. Если она недоступна, приоритет завершится.");
        }

        var participants = new List<int>();
        if (order.EntityId != 0) participants.Add(order.EntityId);
        if (order.SupportEntityId > 0) participants.Add(order.SupportEntityId);
        if (order.MemberIds is not null) participants.AddRange(order.MemberIds);
        if (order.Assignments is { } assignments) participants.AddRange(assignments.Select(assignment => assignment.EntityId));
        if (order.Plan is { } plan)
        {
            details.Add(plan.BaseVersion == 0 ? "Установить новую программу." : $"Заменить программу версии {plan.BaseVersion} на {plan.BaseVersion + 1}.");
            foreach (var rule in plan.Rules)
            {
                participants.Add(rule.EntityId);
                if (rule.SourceEntityId != 0)
                    participants.Add(rule.SourceEntityId);
                string trigger = rule.SourceEntityId == 0 ? $"Группа от {rule.GroupSize}" : $"{Participant(rule.SourceEntityId, frame).label} — {LabelEvent(rule.Event)}";
                string destination = rule.Sector is { Length: > 0 } sector ? $" в {sector}" : "";
                string timing = rule.WaitForReady ? $"ожидать до {rule.ValidForTicks / (double)pack.Rules.TickRate:0.#} с" : "пропустить при перезарядке";
                details.Add($"{trigger}{destination} → {Participant(rule.EntityId, frame).label}: {LabelAbility(rule.AbilityId)}. {timing}.");
            }
            details.Add("Зависимые действия используют фактические цели события. Если подходящих целей нет, действие пропускается.");
        }

        return new()
        {
            draftId = conversation.Id, draftRevision = conversation.Revision, kind = order.Kind,
            title = DescribeOrder(order, frame), original = conversation.Original, expiresAtTick = conversation.Expires,
            applyDelayTicks = (int)Math.Ceiling(match.CommandDelaySeconds * pack.Rules.TickRate),
            constructionTicks = constructionTicks, cost = prepared.Cost, placement = prepared.Placement is { } placed ? View(placed) : null,
            details = details.ToArray(), participants = participants.Distinct().Select(id => Participant(id, frame)).ToArray(),
            plan = order.Plan is null ? null : PlanView(order.Plan), baseProgramVersion = order.Plan?.BaseVersion ?? 0,
            entityId = order.EntityId, typeId = order.TypeId, sector = order.Sector, callsign = order.Callsign, groupId = order.GroupId
        };
    }

    private Candidate Participant(int id, Frame frame)
    {
        var entity = frame.Entities.FirstOrDefault(item => item.Id == id);
        if (entity is null)
            return new() { entityId = id, label = $"Объект #{id}", value = $"#{id}" };
        string type = match.Pack.Units.FirstOrDefault(card => card.Id == entity.TypeId)?.Name ?? entity.TypeId;
        return new()
        {
            entityId = id, value = entity.Callsign ?? $"#{id}",
            label = $"{entity.Callsign ?? $"#{id}"} · {type} · {entity.Sector}"
        };
    }

    private string DescribeOrder(GameOrder order, Frame frame)
    {
        string actor = Participant(order.EntityId, frame).label;
        string type = match.Pack.Units.FirstOrDefault(unit => unit.Id == order.TypeId)?.Name ?? order.TypeId ?? "объект";
        return order.Kind switch
        {
            "Loadout" => "Колода перед высадкой",
            "Build" => $"Построить {type} в {order.Sector}",
            "Name" => $"Назвать {actor} «{order.Callsign}»",
            "NameBatch" => $"Назвать бойцов ({order.Assignments?.Length ?? 0})",
            "Produce" => $"{actor} выпускает пехоту ({order.Count})",
            "Move" => $"{actor} идёт в {order.Sector}",
            "Hold" => $"{actor} держит {order.Sector}",
            "Fire" => $"{actor} получает приоритет огня",
            "Crush" => $"{actor} таранит врагов в {order.Sector}",
            "Rally" => $"{actor} меняет точку сбора на {order.Sector}",
            "Resume" => $"{actor} возвращается к программе",
            "Install" => "Установить тактику",
            "Dismantle" => $"Демонтировать {actor}",
            "DefineGroup" => $"Собрать группу «{order.Callsign}»",
            "GroupMove" => $"Группа идёт в {order.Sector}",
            "GroupHold" => $"Группа держит {order.Sector}",
            "GroupFire" => "Группа получает приоритет огня",
            _ => "Игровой приказ"
        };
    }

    private string Explain(OrderResult preview, GameOrder order, Frame frame)
    {
        if (preview.Code is not ("CannotMove" or "CannotFire" or "CannotCrush"))
            return preview.Message;
        var type = frame.Entities.FirstOrDefault(entity => entity.Id == order.EntityId)?.TypeId;
        var actions = match.Pack.Units.FirstOrDefault(unit => unit.Id == type)?.Actions ?? [];
        return actions.Length == 0 ? preview.Message : $"{preview.Message} Доступно: {string.Join(", ", actions)}.";
    }

    private Candidate[] NeighborOptions(GameOrder order, Frame frame)
    {
        if (order.Sector is not { Length: >= 2 } value || !int.TryParse(value[1..], out int row))
            return [];
        var map = match.Pack.Maps[frame.LevelIndex];
        var options = new List<Candidate>();
        foreach (var (column, line) in new (int, int)[] { (value[0] - 1, row), (value[0] + 1, row), (value[0], row - 1), (value[0], row + 1) })
        {
            if (column < 'A' || column >= 'A' + map.Columns || line < 1 || line > map.Rows)
                continue;
            string sector = $"{(char)column}{line}";
            if (match.Preview(order with { Sector = sector }).Ok)
                options.Add(new() { label = sector, value = sector });
            if (options.Count == 2)
                break;
        }
        return options.ToArray();
    }

    private void Send(Conversation conversation) =>
        send(conversation.Draft is not null ? "DraftPlan" : "ClarificationRequest", conversation.Request, Update(conversation));

    private DialogueUpdate Update(Conversation conversation) => new()
    {
        dialogueId = conversation.Id, state = conversation.State, message = conversation.Message, original = conversation.Original,
        draft = conversation.Draft, revision = conversation.Revision, hasSuspended = suspended is not null, compilationMs = conversation.CompilationMs,
        candidates = conversation.Waiting?.Options, missing = conversation.Waiting?.Missing
    };

    private void Notify(string request, string state, string? message, string? view = null, int entity = 0, string? value = null) =>
        send("ClarificationRequest", request, new DialogueUpdate
        {
            state = state, message = message, hasSuspended = suspended is not null,
            view = view, viewEntityId = entity, viewId = value
        });

    private void Reject(string request, string code, string message, Conversation? conversation = null) =>
        send("CommandRejected", request, new CommandUpdate
        {
            commandId = request, code = code, message = message, draftId = conversation?.Id,
            draftRevision = conversation?.Revision ?? 0, receivedTick = match.Tick, observedTick = match.Tick
        });

    private Conversation? Locate(string? id) => id is null ? null : current?.Id == id ? current : suspended?.Id == id ? suspended : null;
    private bool NewInput(string request) => inputIds.Count < MaxTrackedCommands && inputIds.Add(request);
    private static bool SafeId(string? value) => !string.IsNullOrEmpty(value) && value.Length <= 64
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static void StopCompile(Conversation? conversation)
    {
        try { conversation?.Cancellation?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public static PlacementView View(Genesis.Simulation.Placement placement) => new()
    {
        x = placement.X, z = placement.Z, width = placement.Width, depth = placement.Depth, height = placement.Height,
        rotation = placement.Rotation, sector = placement.Sector, supportEntityId = placement.SupportEntityId, surfaceId = placement.SurfaceId
    };

    public static Genesis.Contracts.TacticPlan PlanView(Plan plan) => new()
    {
        programId = plan.ProgramId, name = plan.Name, baseVersion = plan.BaseVersion,
        rules = plan.Rules.Select(rule => new Genesis.Contracts.TacticRule
        {
            ruleId = rule.RuleId, @event = rule.Event, sourceEntityId = rule.SourceEntityId, entityId = rule.EntityId,
            abilityId = rule.AbilityId, validForTicks = rule.ValidForTicks, groupSize = rule.GroupSize, sector = rule.Sector,
            waitForReady = rule.WaitForReady
        }).ToArray()
    };

    public static string LabelAbility(string ability) => ability switch
    {
        "bombard" => "залп", "freeze_pulse" => "заморозка", "pull_group" => "стягивание",
        "flame_burst" => "огненная струя", "rifle" => "стрельба", "cannon" => "выстрел из пушки", _ => ability
    };

    public static string LabelEvent(string kind) => kind switch
    {
        "GroupPulled" => "группа стянута", "TargetsFrozen" => "цели заморожены", "ShotFired" => "залп",
        "ColdImmuneTargetDetected" => "цель устойчива к заморозке", "EnemyGroupInRange" => "группа в зоне действия",
        _ => kind
    };

    private sealed class Conversation
    {
        public required string Id, Request, Original;
        public int Revision, CompilationMs;
        public long Expires;
        public string State = "Resolving";
        public string? Message;
        public VoiceDecision? Waiting;
        public DraftCard? Draft;
        public PreparedOrder? Prepared;
        public ScopedTarget? Scope;
        public CancellationTokenSource? Cancellation;
    }

    private sealed record Compiled(string DialogueId, int Revision, int Level, Utterance Input, string Request,
        CompileResult Result, Plan? Program, VoiceDecision? Fallback, CompileContext Context);
    private sealed record CommandStatus(int Level, string InitialType, CommandUpdate Message)
    {
        public string Type = InitialType;
    }
}
