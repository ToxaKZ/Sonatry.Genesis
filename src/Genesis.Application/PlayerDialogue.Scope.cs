using Genesis.Contracts;
using Genesis.Simulation;
using Frame = Genesis.Simulation.WorldSnapshot;
using Plan = Genesis.Simulation.TacticPlan;

namespace Genesis.Application;

public sealed partial class PlayerDialogue
{
    private const string TowerOrderHint = "С карточки башни доступны огонь, возврат к программе и демонтаж.";

    private sealed record ScopedTarget(string Kind, int EntityId = 0, string? ProgramId = null, int ProgramVersion = 0);

    private void SubmitScoped(Utterance input, string request, Frame frame)
    {
        ScopedTarget target;
        Plan? program = null;
        switch (input.scope)
        {
            case "towerName":
            case "towerOrder":
                var tower = frame.Entities.FirstOrDefault(entity => entity.Id == input.entityId && entity.OwnerId == owner);
                if (tower is null || !match.Pack.Units.Any(unit => unit.Id == tower.TypeId && unit.Speed == 0 && unit.Range > 0))
                {
                    Reject(request, "ScopeTargetUnavailable", "Выберите свою башню.");
                    return;
                }
                target = new(input.scope, tower.Id);
                break;
            case "tactic":
                program = frame.Programs.FirstOrDefault(item => item.OwnerId == owner && item.Plan.ProgramId == input.programId)?.Plan;
                if (program is null)
                {
                    Reject(request, "ScopeTargetUnavailable", "Откройте свою установленную тактику.");
                    return;
                }
                target = new(input.scope, ProgramId: program.ProgramId, ProgramVersion: program.BaseVersion);
                break;
            default:
                Reject(request, "InvalidScope", "Неизвестная голосовая панель.");
                return;
        }

        Conversation? existing = null;
        if (!string.IsNullOrEmpty(input.dialogueId))
        {
            existing = Locate(input.dialogueId);
            if (existing is null || existing.Scope != target || existing.Expires <= match.Tick)
            {
                Reject(request, "ScopeMismatch", "Вопрос относится к другой цели или версия тактики изменилась.");
                return;
            }
        }
        else if (current is { Waiting: not null } pending && pending.Scope == target)
        {
            existing = pending;
        }

        if (input.scope == "towerName")
        {
            var name = new GameOrder(owner, "Name", EntityId: target.EntityId, Callsign: VoiceOrders.ScopedCallsign(input));
            var rename = name.Callsign is null ? new VoiceDecision(name, "callsign", "Как назвать выбранную башню?") : new(name);
            ApplyDecision(OpenScoped(request, input, existing, target), rename, frame, sendImmediately: true);
            return;
        }

        if (program is not null)
        {
            if (VoiceOrders.Normalize(input.text.Trim().TrimEnd('.', '?', '!')) is "проверь" or "проверь тактику" or "пробный бой" or "испытаем тактику")
            {
                var summary = "Пробный бой доступен в подготовке и между волнами.";
                if (frame.Phase is "Preparation" or "Intermission")
                {
                    var preview = match.Preview(new(owner, "Install", Plan: program));
                    summary = preview.Prepared is { } prepared ? TrialSummary(prepared) : preview.Message;
                }
                Notify(request, "Info", summary, "TacticTrial", value: program.ProgramId);
                return;
            }
            input.entityId = 0;
            input.sector = null!;
            var context = voice.Context(owner, input, frame, existing?.Original, program);
            StartCompile(OpenScoped(request, input, existing, target), input, context, program);
            return;
        }

        var decision = voice.Parse(owner, input, frame, existing?.Waiting, existing?.Original);
        if (decision is { Order: null, Info: "Message" })
        {
            Notify(request, "Info", decision.Message);
            return;
        }
        if (decision.Order is { } order && !IsOrderForTower(order, target.EntityId)
            || decision.Order is null && !decision.Remote)
        {
            Reject(request, "ScopedOrderUnavailable", TowerOrderHint);
            return;
        }
        if (decision.Remote)
        {
            var context = voice.Context(owner, input, frame, existing?.Original, null);
            if (context.CallsignMentions?.Any(mention => mention.EntityId != target.EntityId) == true)
            {
                Reject(request, "ScopedOrderUnavailable", TowerOrderHint);
                return;
            }
            StartCompile(OpenScoped(request, input, existing, target), input, context, null);
            return;
        }
        ApplyDecision(OpenScoped(request, input, existing, target), decision, frame, sendImmediately: true);
    }

    private Conversation OpenScoped(string request, Utterance input, Conversation? existing, ScopedTarget target)
    {
        var conversation = Open(request, input.text, existing, preserve: true);
        conversation.Scope = target;
        return conversation;
    }

    private static bool IsTowerOrder(string kind) => kind is "Fire" or "Resume" or "Dismantle";

    private static bool IsOrderForTower(GameOrder order, int entityId) => order.EntityId == entityId && IsTowerOrder(order.Kind);

    private VoiceDecision ScopedCompilerDecision(ScopedTarget target, Compiled compilation, Frame frame)
    {
        var intent = compilation.Result.Intent!;
        if (target.Kind == "tactic")
            return intent.Kind == "RenameTactic"
                ? voice.ModelResult(owner, intent, compilation.Input, frame, compilation.Program, compilation.Context)
                : UpdateScopedTactic(compilation.Program!, intent);
        if (intent.Kind == "Clarify")
        {
            if (intent.Missing == "target")
                return new(Missing: "target", Message: "Уточните, по какой цели стрелять.");
            return new(new(owner, "Fire", EntityId: target.EntityId), "sector", "Уточните сектор или цель выбранной башни.");
        }
        if (!IsTowerOrder(intent.Kind) || intent.Entity != 0 && intent.Entity != target.EntityId)
            return new(Message: TowerOrderHint);

        var bound = intent with { Entity = target.EntityId };
        var decision = voice.ModelResult(owner, bound, compilation.Input, frame, null, compilation.Context);
        return decision.Order is { } order && IsOrderForTower(order, target.EntityId) || decision.Info == "Message"
            ? decision : new(Message: TowerOrderHint);
    }

    private VoiceDecision UpdateScopedTactic(Plan current, Intent intent)
    {
        VoiceDecision Clarify(string message) => new(Missing: "tactic", Message: message, ProgramId: current.ProgramId);

        if (intent.Kind != "Install" || intent.Rules is not { Length: > 0 } updates
            || updates.Length > current.Rules.Length || updates.Any(rule => rule is null || rule.Window is < 0 or > 30))
            return Clarify("Какое условие выбранной тактики изменить?");

        var participants = current.Rules.SelectMany(rule => new[] { rule.EntityId, rule.SourceEntityId }).ToHashSet();
        var changed = new HashSet<int>();
        var rules = current.Rules.ToArray();
        foreach (var update in updates)
        {
            var candidates = Enumerable.Range(0, rules.Length).Where(i =>
                current.Rules[i].EntityId == update.Actor && current.Rules[i].AbilityId == update.Ability).ToArray();
            if (candidates.Length > 1)
                candidates = candidates.Where(i => current.Rules[i].Event == update.Trigger
                    && current.Rules[i].SourceEntityId == update.After).ToArray();
            if (candidates.Length != 1 || !participants.Contains(update.After) && update.After != 0 || !changed.Add(candidates[0]))
                return Clarify("Уточните условие одного из правил выбранной тактики.");

            int index = candidates[0];
            var rule = current.Rules[index];
            rules[index] = rule with
            {
                Event = update.Trigger,
                SourceEntityId = update.After,
                GroupSize = update.Group == 0 ? rule.GroupSize : update.Group,
                Sector = VoiceOrders.Empty(update.Sector) ?? rule.Sector,
                ValidForTicks = update.Window == 0 ? rule.ValidForTicks : update.Window * match.Pack.Rules.TickRate,
                WaitForReady = update.Wait
            };
        }
        return new(new(owner, "Install", Plan: current with { Rules = rules }));
    }
}
