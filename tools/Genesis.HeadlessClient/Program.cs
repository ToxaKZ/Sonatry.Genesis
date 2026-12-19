using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using Genesis.Application;
using Genesis.Contracts;
using Genesis.Transport;

const string endpoint = "http://127.0.0.1:5167";
bool loss = args.Contains("--loss");
bool offline = args.Contains("--offline");
string? synthetic = args.SkipWhile(arg => arg != "--synthetic").Skip(1).FirstOrDefault();
string? contentPath = args.SkipWhile(arg => arg != "--content").Skip(1).FirstOrDefault();
string url = args.SkipWhile(arg => arg != "--url").Skip(1).FirstOrDefault() ?? endpoint;
string cache = Directory.CreateTempSubdirectory("genesis-smoke-").FullName;
try
{
    using var players = new Smoke(url, cache, loss);
    await players.Join();
    if (synthetic is not null)
    {
        string report = args.SkipWhile(arg => arg != "--report").Skip(1).FirstOrDefault() ?? "artifacts/logs/synthetic-playtest.json";
        SyntheticSession.Run(players, synthetic, report);
        return;
    }
    var controller = players.Controller;
    var spectator = players.Spectator;
    var match = controller.Info!;
    var initial = controller.Frame!;
    Check(initial.phase == "Loadout" && initial.materials == 600, "Initial match content");
    if (loss)
    {
        players.Until(() => controller.Client.SnapshotResyncRequests > 0 && controller.Client.DeltaFrames > 0,
            "lost baseline requested a full frame, then deltas resumed");
        Check(controller.Client.SnapshotResyncRequests > 0, "Dropped baseline recovered with ResyncRequest");
    }
    var deck = match.deckPresets[1].cards;
    controller.Send("OrderProposal", new OrderInput { kind = "Loadout", deck = deck });
    players.Until(() => controller.Frame?.phase == "Preparation", "diagnostic loadout applied");

    var phrase = controller.Utterance("Построй Гром");
    var question = players.Dialogue(phrase, "NeedsClarification");
    Check(question.missing == "sector" && controller.Frame!.materials == 600 && controller.Frame.entities.Length == 0,
        "Incomplete build asked for sector without changing world or resources");
    string thunderRequest = controller.Utterance("Альфа 12", question.dialogueId);
    var thunder = players.Scheduled(thunderRequest);
    if (!loss)
    {
        long observed = controller.Frame!.tick;
        Check(controller.Frame.entities.Length == 0 && observed < thunder.applyAtTick,
            "Accepted and reserved before effect");
    }
    players.Until(() => controller.Frame!.entities.Any(entity => entity.typeId == "thunder" && entity.lifeState == "AwaitingCallsign"),
        "awaiting callsign after direct build", 16000);
    var first = controller.Frame!.entities.Single(entity => entity.typeId == "thunder");
    int thunderCost = match.units.Single(unit => unit.id == "thunder").cost;
    Check(first.sector == "A12" && controller.Frame.materials == initial.materials - thunderCost
        && controller.Frame.namingTasks.Any(task => task.entityId == first.id),
        "Spoken sector applied the build in A12 without confirmation");

    var negative = controller.Utterance("Не стреляй по боссу");
    Check(players.Dialogue(negative, "Info").draft == null, "Negation preserved");
    string other = spectator.Utterance("Построй Мороз в B12");
    players.Until(() => spectator.Status(other) is { code: "Forbidden" }, "spectator cannot control the deck");

    var frost = players.Draft(controller.Send("OrderProposal", new OrderInput { kind = "Build", typeId = "frost", sector = "B12" }));
    Check(frost.typeId == "frost" && frost.placement.sector == "B12" && frost.cost > 0, "Diagnostic draft locked placement");
    var outdated = controller.Send("ConfirmDraft", new DraftConfirmation { draftId = frost.draftId, draftRevision = frost.draftRevision - 1 });
    players.Until(() => controller.Status(outdated) is { code: "DraftConflict" }, "stale confirmation rejected");
    string buildId = Guid.NewGuid().ToString("N");
    string confirm = players.Confirm(frost, buildId);
    players.Until(() => controller.Status(confirm) is { code: "Scheduled" }, "diagnostic command scheduled");
    var repeat = players.Confirm(frost, buildId);
    players.Until(() => controller.Status(repeat)?.commandId == buildId, "same accepted result on duplicate id");
    var repeatCard = players.Confirm(frost);
    players.Until(() => controller.Status(repeatCard)?.commandId == buildId, "same accepted result on duplicate draft");
    players.Until(() => controller.Frame!.namingTasks.Length >= 2, "second persistent naming task", 16000);
    var frostEntity = controller.Frame!.entities.Single(e => e.typeId == "frost");
    Check(frostEntity.sector == "B12" && controller.Frame.materials == initial.materials - thunderCost - frost.cost
        && controller.Frame.namingTasks.Any(task => task.entityId == frostEntity.id),
        "Deduplication consumed one cost and naming persisted");
    string[] ids = controller.Frame.namingTasks.Select(task => task.entityId.ToString()).Order().ToArray();

    await players.Reconnect();
    Check(players.Controller.Ticket.resumeToken == controller.Ticket.resumeToken, "resume token retained");
    controller = players.Controller;
    Check(controller.Frame!.namingTasks.Select(task => task.entityId.ToString()).Order().SequenceEqual(ids), "all naming tasks restored by entity id");
    Check(controller.Session!.pending.Any(command => command.commandId == buildId && command.code == "Applied")
        && controller.Session.pending.Any(command => command.commandId == thunderRequest && command.code == "Applied"),
        "Direct and diagnostic commands restored after reconnect");
    players.Until(() => SameWorld(controller.Frame, spectator.Frame), "two clients agree on actors and HP");

    players.Scheduled(controller.Utterance("Назови, Тоха.", entity: first.id));
    players.Until(() => controller.Frame!.entities.Any(entity => entity.id == first.id && entity.callsign == "Тоха" && entity.lifeState == "Active"), "named artillery active");
    players.Scheduled(controller.Utterance("Назови Иней", entity: frostEntity.id));
    players.Until(() => controller.Frame!.entities.Any(entity => entity.id == frostEntity.id && entity.callsign == "Иней" && entity.lifeState == "Active"), "named cryotower active");
    players.Scheduled(controller.Utterance("Построй Воронка в A11, назови Омут"));
    players.Until(() => controller.Frame!.entities.Any(entity => entity.typeId == "vortex" && entity.sector == "A11"
        && entity.callsign == "Омут" && entity.lifeState == "Active"), "named vortex active", 16000);
    var vortex = controller.Frame!.entities.Single(entity => entity.callsign == "Омут");

    string tactics = "Когда у Омута будет трое врагов, Омут, стяни их. Иней, заморозь именно тех, кого стянул Омут. Тоха, стреляй по этой группе после заморозки Инеем.";
    if (!loss)
    {
        var request = controller.Utterance(tactics);
        if (offline)
        {
            var unavailable = players.Dialogue(request, "Rejected");
            Check(unavailable.message.Contains("OpenAI") || unavailable.message.Contains("Компилятор"), "provider unavailable surfaced in dialogue");
        }
        else
        {
            players.Scheduled(request, 22000);
            players.Until(() => controller.Frame!.programs.Any(program => program.plan.baseVersion == 1),
                "compiled graph installed without confirmation");
            var plan = controller.Frame!.programs.Single().plan;
            Check(plan.rules.Length == 3, "real model compiled and installed a three-node tactic");
            Check(plan.rules[0].groupSize == 3 && plan.rules[0].entityId == vortex.id
                  && plan.rules[1].@event == "GroupPulled" && plan.rules[1].sourceEntityId == vortex.id && plan.rules[1].entityId == frostEntity.id
                  && plan.rules[2].@event == "TargetsFrozen" && plan.rules[2].sourceEntityId == frostEntity.id && plan.rules[2].entityId == first.id,
                "validated graph preserved source events, group threshold and explicit targets");
            var trial = players.Dialogue(controller.Utterance("Проверь тактику", entity: first.id), "Info", 3000);
            Check(trial.message.Contains("Пробный бой", StringComparison.Ordinal), "practice graph executed against isolated simulation");
            Check(controller.Frame!.programs.Single().plan.baseVersion == 1, "practice left the installed version unchanged");
            players.Until(() => SameWorld(controller.Frame, spectator.Frame), "both clients saw same installed program");
        }
    }

    if (contentPath is not null)
    {
        await players.VerifyContentUpdate(contentPath);
        Check(controller.Frame!.coreMaxHp == initial.coreMaxHp, "existing match retained its original content");
    }
    Console.WriteLine(loss
        ? $"PASS real UDP, two clients, seeded 5% loss / 150 ms added RTT; {players.ProxySummary}"
        : $"PASS real UDP, two clients, reconnect, stale and duplicate confirmation, naming, content validated; LLM {(offline ? "offline case" : "Luna")}");
}
catch (Exception trouble)
{
    Console.Error.WriteLine(trouble.Message);
    Environment.ExitCode = 1;
}
finally
{
    Directory.Delete(cache, true);
}

static bool SameWorld(WorldSnapshot? a, WorldSnapshot? b)
{
    if (a is null || b is null || a.levelInstanceId != b.levelInstanceId || a.coreHp != b.coreHp
        || a.entities.Length != b.entities.Length || a.programs.Length != b.programs.Length)
        return false;
    return a.entities.Select(e => (e.id, e.hp, e.x, e.z, e.callsign)).SequenceEqual(b.entities.Select(e => (e.id, e.hp, e.x, e.z, e.callsign)))
        && a.programs.Select(p => (p.plan.programId, p.plan.baseVersion)).SequenceEqual(b.programs.Select(p => (p.plan.programId, p.plan.baseVersion)));
}

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException("FAIL " + message);
    Console.WriteLine("PASS " + message);
}

sealed class Smoke(string url, string cache, bool loss) : IDisposable
{
    private readonly List<DiagnosticClient> clients = [];
    private readonly List<UdpRelay> proxies = [];
    public DiagnosticClient Controller { get; private set; } = null!;
    public DiagnosticClient Spectator { get; private set; } = null!;
    public string ProxySummary => string.Join(", ", proxies.Select(proxy => proxy.Report));

    public async Task Join()
    {
        Controller = await Connect();
        Spectator = await Connect(spectator: true);
        Until(() => Controller.Session is not null && Spectator.Session is not null
            && Controller.Frame is not null && Spectator.Frame is not null
            && Controller.Info is not null && Spectator.Info is not null, "both joined and received snapshots");
        if (Controller.Info!.matchId != Spectator.Info!.matchId)
            throw new InvalidOperationException("clients connected to different matches");
    }

    public async Task Reconnect()
    {
        string resume = Controller.Ticket.resumeToken;
        Controller.Dispose();
        clients.Remove(Controller);
        Controller = await Connect(resume: resume);
        Until(() => Controller.Session is not null && Controller.Frame is not null && Controller.Info is not null, "resumed session");
    }

    public DialogueUpdate Dialogue(string request, string state, int ms = 9000)
    {
        Until(() => Controller.Dialogues.TryGetValue(request, out var update)
            && (update.state == state || update.state == "Rejected" && state != "Rejected"), $"{state} for {request}", ms);
        var dialogue = Controller.Dialogues[request];
        if (dialogue.state != state)
            throw new InvalidOperationException($"Expected {state}, received {dialogue.state}: {dialogue.message}");
        return dialogue;
    }

    public DraftCard Draft(string request) => Dialogue(request, "DraftReady").draft;
    public CommandUpdate Scheduled(string request, int ms = 9000)
    {
        Until(() => Controller.Status(request) is not null || Controller.Dialogues.TryGetValue(request, out var dialogue)
            && dialogue.state != "Resolving", $"direct command {request}", ms);
        var status = Controller.Status(request);
        var update = Controller.Dialogues.GetValueOrDefault(request);
        if (status is not { code: "Scheduled" } || status.commandId != request || update?.draft is not null)
            throw new InvalidOperationException($"Expected a direct scheduled command, received {status?.code ?? update?.state}: "
                + (status?.message ?? update?.message));
        return status;
    }

    public string Confirm(DraftCard draft, string? id = null) => Controller.Send("ConfirmDraft", new DraftConfirmation
    {
        draftId = draft.draftId, draftRevision = draft.draftRevision, commandId = id ?? Guid.NewGuid().ToString("N")
    });

    private async Task<DiagnosticClient> Connect(bool spectator = false, string? resume = null, string? contentHash = null)
    {
        var ticket = await Bootstrap.JoinAsync(url, cache, JsonSerializerProxy, resume, spectator, 24011);
        var client = new DiagnosticClient(ticket);
        clients.Add(client);
        var port = ticket.port;
        if (loss)
        {
            var relay = new UdpRelay(new IPEndPoint(IPAddress.Loopback, ticket.port), 500 + proxies.Count);
            proxies.Add(relay);
            port = relay.Port;
        }
        client.Client.Connect(ticket.host, port, ticket.ticket, ticket.sessionId, ticket.matchId, contentHash ?? ticket.contentHash);
        return client;
    }

    public async Task VerifyContentUpdate(string directory)
    {
        var bad = await Connect(contentHash: new string('9', 64));
        Until(() => bad.Statuses.Values.Any(status => status.code == "ContentMismatch"), "wrong content hash blocked UDP join");
        if (bad.Session is not null)
            throw new InvalidOperationException("incompatible client joined");

        string gamePath = Path.Combine(directory, "game.json");
        string manifestPath = Path.Combine(directory, "manifest.json");
        var game = JsonNode.Parse(File.ReadAllText(gamePath))!;
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!;
        game["rules"]!["coreHp"] = 517;
        byte[] gameBytes = JsonSerializer.SerializeToUtf8Bytes(game);
        string hash = Convert.ToHexString(SHA256.HashData(gameBytes)).ToLowerInvariant();
        manifest["packVersion"] = "0.1.91";
        manifest["files"]![0]!["sha256"] = hash;
        manifest["files"]![0]!["size"] = gameBytes.Length;
        File.WriteAllBytes(gamePath + ".next", gameBytes);
        File.Move(gamePath + ".next", gamePath, true);
        var fallback = await Connect();
        Until(() => fallback.Frame is not null, "invalid update kept previous verified data available");
        if (fallback.Ticket.contentHash != Controller.Ticket.contentHash)
            throw new InvalidOperationException("unverified data was activated");
        File.WriteAllText(manifestPath + ".next", manifest.ToJsonString());
        File.Move(manifestPath + ".next", manifestPath, true);

        var next = await Connect();
        Until(() => next.Frame?.coreMaxHp == 517, "fresh match used updated data, downloaded and checked the new manifest");
        if (next.Ticket.contentHash == Controller.Ticket.contentHash || !Directory.Exists(Path.Combine(cache, next.Ticket.contentHash)))
            throw new InvalidOperationException("new data was not installed as its own verified version");
    }

    public void Until(Func<bool> condition, string description, int ms = 9000)
    {
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < ms)
        {
            foreach (var client in clients)
                client.Client.Poll();
            if (condition())
                return;
            Thread.Sleep(8);
        }
        var detail = Controller?.Dialogues.Values.LastOrDefault(d => d.state is "Rejected" or "NeedsClarification");
        throw new InvalidOperationException($"Timeout waiting for {description}. Last dialogue: {detail?.message ?? "none"}");
    }

    public void Dispose()
    {
        foreach (var client in clients)
            client.Dispose();
        foreach (var relay in proxies)
            relay.Dispose();
    }

    private static object JsonSerializerProxy(string json, Type type) => JsonSerializer.Deserialize(json, type, GameJson.Options)!;
}

sealed class DiagnosticClient : IDisposable
{
    public readonly GameClient Client = new(GameJson.Write);
    public readonly JoinTicket Ticket;
    public readonly Dictionary<string, DialogueUpdate> Dialogues = new();
    public readonly Dictionary<string, CommandUpdate> Statuses = new();
    public WorldSnapshot? Frame;
    public SessionState? Session;
    public MatchInfo? Info;

    public DiagnosticClient(JoinTicket ticket)
    {
        Ticket = ticket;
        Client.Received += Message;
    }

    public string Send(string message, object? data)
    {
        string id = Guid.NewGuid().ToString("N");
        if (!Client.Send(message, data, id))
            throw new InvalidOperationException("Не удалось отправить " + message);
        return id;
    }

    public string Utterance(string text, string? dialogue = null, int entity = 0,
        string origin = "text", int asrMs = 0, string? program = null, bool edit = false)
        => Send("SubmitUtterance", new Utterance { text = text, dialogueId = dialogue, entityId = entity,
            origin = origin, asrMs = asrMs, programId = program, editDraft = edit });

    public CommandUpdate? Status(string id) => Statuses.GetValueOrDefault(id);
    public void Dispose() => Client.Dispose();

    private void Message(WireMessage packet)
    {
        switch (packet.Type)
        {
            case "JoinAccepted": Session = GameJson.Read<SessionState>(packet.Json); break;
            case "MatchInfo": Info = GameJson.Read<MatchInfo>(packet.Json); break;
            case "WorldSnapshot": Frame = GameJson.Read<WorldSnapshot>(packet.Json); break;
            case "DraftPlan":
            case "ClarificationRequest":
                Dialogues[packet.RequestId] = GameJson.Read<DialogueUpdate>(packet.Json)!;
                break;
            case "CommandAccepted":
            case "CommandApplied":
            case "CommandRejected":
            case "CommandFailed":
                Statuses[packet.RequestId] = GameJson.Read<CommandUpdate>(packet.Json)!;
                break;
        }
    }
}
