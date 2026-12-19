using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using Genesis.Application;
using Genesis.Contracts;
using Genesis.Simulation;
using Genesis.Transport;
using LiteNetLib;
using Frame = Genesis.Simulation.WorldSnapshot;
using SimEvent = Genesis.Simulation.WorldEvent;

[assembly: InternalsVisibleTo("Genesis.Integration.Tests")]

namespace Genesis.Server;

public sealed class GameLoop : BackgroundService
{
    private const int MaxRuns = 8;
    private readonly Channel<Action> work = Channel.CreateBounded<Action>(128);
    private readonly Dictionary<string, Run> runs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Session> sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Ticket> tickets = new(StringComparer.Ordinal);
    private readonly Dictionary<int, Link> links = [];
    private readonly IIntentCompiler compiler;
    private readonly ILogger<GameLoop> log;
    private readonly NetManager udp;
    public int Port { get; }
    public bool Listening { get; private set; }

    public GameLoop(IConfiguration configuration, IIntentCompiler compiler, ILogger<GameLoop> log)
    {
        Port = configuration.GetValue("GENESIS_UDP_PORT", Protocol.UdpPort);
        this.compiler = compiler;
        this.log = log;

        var listener = new EventBasedNetListener();
        udp = new NetManager(listener)
        {
            IPv6Enabled = false, AutoRecycle = true, ChannelsCount = Wire.Channels, MtuOverride = Wire.Mtu,
            DisconnectTimeout = 6000
        };
        listener.ConnectionRequestEvent += Accept;
        listener.NetworkReceiveEvent += Receive;
        listener.PeerDisconnectedEvent += (peer, _) => Disconnect(peer);
    }

    public Task<JoinTicket> IssueAsync(JoinRequest request, ContentPack pack, string[]? deck, CancellationToken cancellation)
        => Invoke(() => Issue(request, pack, deck, DateTimeOffset.UtcNow), cancellation);

    public Task<Frame?> ResultAsync(string matchId, string resume, CancellationToken cancellation)
        => Invoke(() => sessions.TryGetValue(resume, out var session) && session.Run.Id == matchId
            && session.Run.Observed.Phase is "Victory" or "Defeat" or "InvalidScenario" ? session.Run.Observed : null, cancellation);

    private Task<T> Invoke<T>(Func<T> action, CancellationToken cancellation)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!work.Writer.TryWrite(() =>
        {
            if (cancellation.IsCancellationRequested)
            {
                result.TrySetCanceled(cancellation);
                return;
            }
            try { result.SetResult(action()); }
            catch (Exception error) { result.SetException(error); }
        }))
            throw new InvalidOperationException("Очередь локального сервера заполнена.");
        return result.Task.WaitAsync(cancellation);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!udp.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, Port))
            throw new InvalidOperationException($"Не удалось открыть игровой UDP-порт {Port}.");
        Listening = true;
        log.LogInformation("DevelopmentLocal UDP 127.0.0.1:{Port}. LLM {Model} configured={Configured}",
            Port, compiler.Model, compiler.Configured);
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(5));
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                udp.PollEvents();
                for (int count = 0; count < 16 && work.Reader.TryRead(out var action); count++)
                    action();

                double now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
                foreach (var run in runs.Values)
                {
                    for (int catchUp = 0; catchUp < 5 && now >= run.NextStep; catchUp++)
                    {
                        Step(run);
                        run.NextStep += 1.0 / run.Match.Pack.Rules.TickRate;
                    }
                    if (now - run.NextStep > 1)
                        run.NextStep = now;
                }
            }
        }
        finally
        {
            Listening = false;
            udp.Stop();
        }
    }

    internal JoinTicket Issue(JoinRequest request, ContentPack pack, string[]? deck, DateTimeOffset now)
    {
        foreach (var key in tickets.Where(item => item.Value.Expires <= now).Select(item => item.Key).ToArray())
            tickets.Remove(key);

        bool Occupied(Session slot) => slot.Link is not null || tickets.Values.Any(ticket => ticket.Session == slot);

        Session session;
        if (!string.IsNullOrWhiteSpace(request.resumeToken))
        {
            if (!sessions.TryGetValue(request.resumeToken, out var resumed)
                || !string.IsNullOrEmpty(request.matchId) && request.matchId != resumed.Run.Id)
                throw new InvalidOperationException("Сессия больше недоступна. Начните новый забег.");
            session = resumed;
            foreach (var key in tickets.Where(item => item.Value.Session == session).Select(item => item.Key).ToArray())
                tickets.Remove(key);
        }
        else
        {
            Run run;
            if (request.spectator || !string.IsNullOrEmpty(request.matchId))
            {
                if (!request.spectator)
                    throw new InvalidOperationException("Для возврата в этот матч нужен прежний билет сессии.");
                run = string.IsNullOrEmpty(request.matchId) ? runs.Values.LastOrDefault()!
                    : runs.GetValueOrDefault(request.matchId)!;
                if (run is null)
                    throw new InvalidOperationException("Подходящий локальный матч не найден.");
                var spectators = sessions.Values.Where(candidate => candidate.Run == run && candidate.Spectator).ToArray();
                if (spectators.Length >= 8)
                {
                    var idle = spectators.FirstOrDefault(candidate => !Occupied(candidate));
                    if (idle is null)
                        throw new InvalidOperationException("Достигнут предел наблюдателей матча.");
                    sessions.Remove(idle.Resume);
                }
            }
            else
            {
                Run? idle = null;
                if (runs.Count >= MaxRuns)
                {
                    idle = runs.Values.FirstOrDefault(candidate => !sessions.Values.Any(slot => slot.Run == candidate && Occupied(slot)));
                    if (idle is null)
                        throw new InvalidOperationException("Все локальные матчи заняты.");
                }
                int seed = request.seed == 0 ? RandomNumberGenerator.GetInt32(1, int.MaxValue) : request.seed;
                (double Uplink, double Downlink) preset = request.preset switch
                {
                    "instant" => (0.0, 0.0),
                    "slow" => (3.0, 3.0),
                    null or "" or "standard" => ((double)pack.Rules.CommandDelaySeconds, (double)pack.Rules.ObservationDelaySeconds),
                    _ => throw new InvalidOperationException("Неизвестный пресет радиозадержки.")
                };
                var match = new Match(pack, seed, preset.Uplink);
                if (deck is not null)
                {
                    var preview = match.Preview(new("player-1", "Loadout", Deck: deck));
                    if (!preview.Ok || preview.Prepared is null)
                        throw new InvalidOperationException(preview.Message);
                    match.Schedule(Guid.NewGuid().ToString("N"), preview.Prepared);
                }
                run = new(match, (int)Math.Ceiling(preset.Downlink * pack.Rules.TickRate));
                if (idle is not null)
                {
                    runs.Remove(idle.Id);
                    foreach (var key in sessions.Where(item => item.Value.Run == idle).Select(item => item.Key).ToArray())
                        sessions.Remove(key);
                }
                runs.Add(run.Id, run);
                log.LogInformation("matchCreated match={MatchId} seed={Seed} pack={Pack}", run.Id, seed, pack.Manifest.PackVersion);
            }
            session = new(run, request.spectator);
            if (!session.Spectator)
            {
                session.Dialogue = new("player-1", run.Match, compiler,
                    (type, id, data) =>
                    {
                        if (session.Link is { Ready: true } link)
                            Send(link, type, id, data);
                    }, message => log.LogInformation("{GameEvent} match={MatchId}", message, run.Id));
            }
            sessions.Add(session.Resume, session);
        }

        string oneTime = Token();
        tickets.Add(oneTime, new(session, now.AddMinutes(2)));
        return new()
        {
            host = "127.0.0.1", port = Port, ticket = oneTime, sessionId = session.Id, matchId = session.Run.Id,
            contentHash = session.Run.Match.Pack.ManifestHash, resumeToken = session.Resume,
            ownerId = session.Spectator ? "" : "player-1",
            manifestUrl = $"/api/v1/content/manifests/{session.Run.Match.Pack.ManifestHash}"
        };
    }

    private void Accept(ConnectionRequest request)
    {
        if (!IPAddress.IsLoopback(request.RemoteEndPoint.Address) || request.Data.AvailableBytes is < 4 or > 80)
        {
            request.Reject();
            return;
        }
        string key;
        try { key = request.Data.GetString(); }
        catch (Exception error) when (error is ArgumentException or IndexOutOfRangeException)
        {
            request.Reject();
            return;
        }
        if (!tickets.Remove(key, out var issued) || issued.Expires <= DateTimeOffset.UtcNow)
        {
            request.Reject();
            return;
        }
        if (issued.Session.Link is { } old)
        {
            Disconnect(old.Peer);
            old.Peer.Disconnect();
        }

        var peer = request.Accept();
        if (peer is null)
            return;
        var link = new Link(peer, issued.Session);
        issued.Session.Link = link;
        links[peer.Id] = link;
    }

    private void Disconnect(NetPeer peer)
    {
        if (links.TryGetValue(peer.Id, out var link) && link.Peer == peer)
        {
            links.Remove(peer.Id);
            if (link.Session.Link == link)
                link.Session.Link = null;
        }
    }

    private void Receive(NetPeer peer, NetPacketReader reader, byte _, DeliveryMethod __)
    {
        if (!links.TryGetValue(peer.Id, out var link) || link.Peer != peer || !Wire.TryRead(reader, out var packet)
            || packet.SessionId != link.Session.Id || packet.MatchId != link.Session.Run.Id
            || packet.RequestId.Length > 64 || packet.RequestId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            return;

        var run = link.Session.Run;
        if (!link.Ready)
        {
            if (packet.Type == "JoinHello")
                Hello(link, packet);
            return;
        }
        if (link.RequestTick != run.Match.Tick)
        {
            link.RequestTick = run.Match.Tick;
            link.Requests = 0;
        }
        if (++link.Requests > 16)
            return;
        if (packet.Type is "Ping" or "ResyncRequest")
        {
            if (packet.Type == "Ping")
                Send(link, "Pong", packet.RequestId, new Pong { serverTick = run.Match.Tick });
            else
                SendSnapshot(link, run, forceFull: true);
            return;
        }
        if (packet.LevelInstanceId != run.Match.LevelInstanceId)
        {
            Rejection(link, packet.RequestId, "OldLevel", "Приказ относится к другому уровню.");
            return;
        }
        if (link.Session.Dialogue is not { } dialogue)
        {
            Rejection(link, packet.RequestId, "Forbidden", "У наблюдателя нет права отдавать приказы.");
            return;
        }
        dialogue.Handle(packet.Type, packet.RequestId, packet.Json ?? "", run.Observed);
    }

    private void Hello(Link link, WireMessage packet)
    {
        JoinHello? hello;
        try { hello = GameJson.Read<JoinHello>(packet.Json); }
        catch (System.Text.Json.JsonException) { hello = null; }
        if (hello is null || !Version.TryParse(hello.clientVersion, out var version)
            || version < Version.Parse(link.Session.Run.Match.Pack.Manifest.MinClientVersion)
            || hello.contentHash != link.Session.Run.Match.Pack.ManifestHash)
        {
            Rejection(link, packet.RequestId, "ContentMismatch", "Версия игры или набора данных не совпадает. Обновите клиент и подключитесь снова.");
            return;
        }
        link.Ready = true;
        Sync(link, packet.RequestId);
        log.LogInformation("joined match={MatchId} spectator={Spectator}", link.Session.Run.Id, link.Session.Spectator);
    }

    private void Sync(Link link, string request)
    {
        var run = link.Session.Run;
        link.Level = run.Observed.LevelInstanceId;
        Send(link, "JoinAccepted", request, link.Session.Dialogue?.State()
            ?? new SessionState { ownerId = "", spectator = true, pending = [] });
        Send(link, "MatchInfo", request, Describe(link.Session));
        SendSnapshot(link, run, forceFull: true);
    }

    private void Step(Run run)
    {
        run.Match.Step();
        long tick = run.Match.Tick;
        var rules = run.Match.Pack.Rules;
        foreach (var item in run.Match.DrainEvents())
            if (item.Kind != "CommandAccepted")
                run.Events.Enqueue((item.ServerTick + run.Downlink, item));
        long snapshotId = tick * rules.SnapshotRate / rules.TickRate;
        if (snapshotId > run.Sample)
        {
            run.Sample = snapshotId;
            run.Frames.Enqueue((tick + run.Downlink, run.Match.Snapshot()));
        }
        var audience = links.Values.Where(link => link.Ready && link.Session.Run == run).ToArray();
        bool changed = false;
        while (run.Frames.TryPeek(out var next) && next.Due <= tick)
        {
            run.Frames.Dequeue();
            changed = true;
            run.Observed = next.Frame;
        }
        if (changed)
        {
            run.ObservedJson = GameJson.Write(run.Observed);
            foreach (var link in audience)
            {
                if (link.Level != run.Observed.LevelInstanceId)
                {
                    link.Level = run.Observed.LevelInstanceId;
                    Send(link, "MatchInfo", "", Describe(link.Session));
                }
                SendSnapshot(link, run);
            }
        }
        foreach (var session in sessions.Values.Where(session => session.Run == run))
            session.Dialogue?.Advance(run.Observed);

        while (run.Events.TryPeek(out var next) && next.Due <= tick)
        {
            run.Events.Dequeue();
            var item = next.Event;
            foreach (var session in sessions.Values.Where(session => session.Run == run))
                session.Dialogue?.Observe(item, tick);

            if (item.LevelInstanceId != run.Observed.LevelInstanceId)
                continue;
            var worldEvent = new Genesis.Contracts.WorldEvent
            {
                eventId = item.EventId, serverTick = item.ServerTick, observedTick = tick, chainId = item.ChainId,
                actionInstanceId = item.ActionInstanceId, sourceEntityId = item.SourceEntityId,
                targetIds = item.TargetIds, x = item.X, z = item.Z, kind = item.Kind, reason = item.Reason,
                commandId = item.CommandId, ownerId = item.OwnerId
            };
            foreach (var link in audience)
                Send(link, "WorldEvent", "", worldEvent);
        }
    }

    private static MatchInfo Describe(Session session)
    {
        var run = session.Run;
        var pack = run.Match.Pack;
        var map = pack.Maps[run.Observed.LevelIndex];
        return new()
        {
            matchId = run.Id, ownerId = session.Spectator ? "" : "player-1", contentHash = pack.ManifestHash,
            tickRate = pack.Rules.TickRate, uplinkTicks = (int)Math.Ceiling(run.Match.CommandDelaySeconds * pack.Rules.TickRate),
            downlinkTicks = run.Downlink, deckSize = pack.Rules.DeckSize,
            deckPresets = pack.DeckPresets.Select((cards, index) => new DeckPreset
            {
                id = (index + 1).ToString(), name = index == 0 ? "Периметр" : index == 1 ? "Связка" : $"Колода {index + 1}", cards = cards
            }).ToArray(),
            units = pack.Units.Select(unit => new UnitCard
            {
                id = unit.Id, name = unit.Name, role = unit.Role,
                description = $"{unit.Role}. {string.Join(", ", unit.Actions)}.",
                ability = unit.Ability is null ? "" : PlayerDialogue.LabelAbility(unit.Ability.Id),
                abilityId = unit.Ability?.Id, hint = unit.Examples.FirstOrDefault(), actions = unit.Actions, events = unit.Events,
                cost = unit.Cost, hp = unit.Hp, width = unit.Width, depth = unit.Depth, range = unit.Range,
                cooldown = unit.Ability?.Cooldown ?? 0, buildSeconds = unit.BuildSeconds, level = 1,
                mobile = unit.Speed > 0, platformAllowed = unit.CanUsePlatform
            }).ToArray(),
            enemies = pack.Enemies.Select(enemy => new EnemyCard
            {
                id = enemy.Id, name = enemy.Name, boss = enemy.Boss,
                damageImmunities = enemy.DamageResistances.Where(pair => pair.Value == 0).Select(pair => pair.Key).ToArray(),
                statusImmunities = enemy.StatusResistances.Where(pair => pair.Value == 0).Select(pair => pair.Key).ToArray()
            }).ToArray(),
            map = new()
            {
                id = map.Id, name = map.Name, columns = map.Columns, rows = map.Rows, sectorSize = pack.Rules.SectorSize,
                core = AreaView(map.Core), spawns = map.Spawns.Select(cell => new GridRect { x = cell.X, z = cell.Z }).ToArray(),
                terrain = map.Terrain.Select(AreaView).ToArray(), ramps = map.Ramps.Select(AreaView).ToArray(),
                noBuild = map.NoBuild.Select(AreaView).ToArray()
            }
        };
    }

    private static GridRect AreaView(Area area) => new()
    {
        x = area.X, z = area.Z, width = area.Width, depth = area.Depth, height = area.Height, blocked = area.Blocked
    };

    private void Rejection(Link link, string request, string code, string message) =>
        Send(link, "CommandRejected", request, new CommandUpdate { commandId = request, code = code, message = message });

    private void Send(Link link, string type, string request, object payload)
    {
        if (link.Peer.ConnectionState != ConnectionState.Connected)
            return;
        for (byte channel = 0; channel < Wire.Channels; channel++)
        {
            if (link.Peer.GetPacketsCountInReliableQueue(channel, true) <= 256)
                continue;
            link.Peer.Disconnect();
            return;
        }
        if (!Wire.Send(link.Peer, type, link.Session.Id, link.Session.Run.Id, link.Level, request, GameJson.Write(payload)))
            log.LogWarning("Сообщение {Type} превысило предел UDP-протокола", type);
    }

    private static void SendSnapshot(Link link, Run run, bool forceFull = false)
    {
        var frame = run.Observed;
        bool useBase = !forceFull && link.BaseLevel == frame.LevelInstanceId && frame.Tick > link.BaseTick
            && frame.Tick - link.BaseTick < run.Match.Pack.Rules.TickRate;
        if (Wire.SendSnapshot(link.Peer, link.Session.Id, run.Id, frame.LevelInstanceId, frame.Tick, run.ObservedJson,
            useBase ? link.BaseTick : -1, useBase ? link.BaseJson : null))
        {
            link.BaseTick = frame.Tick;
            link.BaseLevel = frame.LevelInstanceId;
            link.BaseJson = run.ObservedJson;
        }
    }

    private static string Token() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    private sealed class Run(Match match, int delay)
    {
        public readonly string Id = Guid.NewGuid().ToString("N");
        public readonly Match Match = match;
        public readonly int Downlink = delay;
        public Frame Observed = match.Snapshot();
        public string ObservedJson = GameJson.Write(match.Snapshot());
        public long Sample;
        public double NextStep = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        public readonly Queue<(long Due, Frame Frame)> Frames = new();
        public readonly Queue<(long Due, SimEvent Event)> Events = new();
    }

    private sealed class Session(Run run, bool spectator)
    {
        public readonly string Id = Guid.NewGuid().ToString("N");
        public readonly string Resume = Token();
        public readonly Run Run = run;
        public readonly bool Spectator = spectator;
        public Link? Link;
        public PlayerDialogue? Dialogue;
    }

    private sealed record Ticket(Session Session, DateTimeOffset Expires);

    private sealed class Link(NetPeer peer, Session session)
    {
        public readonly NetPeer Peer = peer;
        public readonly Session Session = session;
        public bool Ready;
        public int Level;
        public int Requests;
        public long RequestTick, BaseTick;
        public int BaseLevel;
        public string? BaseJson;
    }
}
