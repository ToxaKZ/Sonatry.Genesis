using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Genesis.Contracts;
using Genesis.Speech;
using Genesis.Transport;
using Sonatry.Unity;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

namespace Genesis.Client
{
    internal sealed partial class MissionControl : MonoBehaviour
    {
        private const string TowerNameScope = "towerName";
        private const string TowerOrderScope = "towerOrder";
        private const string TacticScope = "tactic";
        private readonly CancellationTokenSource stopped = new();
        private readonly Dictionary<string, CommandUpdate> pending = new();
        private readonly HashSet<string> acceptedRadioCommands = new();
        private readonly Dictionary<string, int> completedDialogues = new();
        private readonly Dictionary<string, UnitCard> cards = new();
        private readonly Dictionary<string, EnemyCard> enemies = new();
        private readonly HashSet<int> seenNames = new();
        private readonly Dictionary<int, string> knownNames = new();
        private readonly Dictionary<long, long> frozenChains = new();
        private readonly Dictionary<string, long> lastRadio = new();
        private TacticalMap board;
        private GameClient client;
        private SonatrySpeech speech;
        private UnitRadio radio;
        private InputActionMap inputs;
        private MatchInfo match;
        private WorldSnapshot world;
        private DialogueUpdate dialogue;
        private string endpoint, preset, ownerId, resumeToken, selectedSector;
        private string connectionError, lastCommandText;
        private int selectedEntity, namingEntity, seed;
        private bool connecting, joined, spectator, leaving, keyboardRecording;
        private (string scope, int entityId, string programId, int levelId) captureTarget;
        private float lastSnapshot, nextConnect, joinDeadline, nextUi, nextResync;
        private long lastChainId, lastRadioEventId;
        private string selectedOfferKey;

        private int TickRate => Math.Max(1, match?.tickRate ?? 20);
        private int DeckSize => Math.Max(1, match?.deckSize ?? 6);
        private bool CanCommand => joined && client?.Connected == true && !spectator && world != null;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void StartClient()
        {
            new GameObject("Центр управления").AddComponent<MissionControl>();
        }

        private void Start()
        {
            Application.targetFrameRate = 60;
            ConfigureFullscreen();
            endpoint = Option("-genesisServer") ?? Environment.GetEnvironmentVariable("GENESIS_SERVER_URL") ?? Protocol.LocalEndpoint;
            preset = Option("-genesisPreset") ?? Environment.GetEnvironmentVariable("GENESIS_LINK_PRESET") ?? "standard";
            spectator = Environment.GetCommandLineArgs().Contains("-genesisSpectator");
            int.TryParse(Option("-genesisSeed"), out seed);

            CreateHud();
            board = new TacticalMap(mapView);
            radio = gameObject.AddComponent<UnitRadio>();
            speech = gameObject.AddComponent<SonatrySpeech>();
            speech.ModelPath = Environment.GetEnvironmentVariable("GENESIS_SONATRY_MODEL");
            speech.FinalTranscript += FinalSpeech;
            speech.Error += error =>
            {
                captureTarget = default;
                keyboardRecording = false;
                lastCommandText = error.Message;
                pendingStatus.text = error.Message;
            };
            speech.CaptureChanged += radio.SetCaptureActive;
            SetupTowerInspection();
            SetupInput();
            Connect(false);
        }

        private static void ConfigureFullscreen()
        {
            if (Application.isEditor || Application.isBatchMode || Environment.GetCommandLineArgs().Any(arg =>
                    arg.StartsWith("-screen-", StringComparison.OrdinalIgnoreCase)
                    || arg.StartsWith("-window-mode", StringComparison.OrdinalIgnoreCase)))
                return;

            var display = Screen.currentResolution;
            Screen.SetResolution(display.width, display.height, FullScreenMode.FullScreenWindow);
        }

        private static string Option(string key)
        {
            var args = Environment.GetCommandLineArgs();
            int index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }

        private void SetupInput()
        {
            inputs = new InputActionMap("Управление миссией");
            var ptt = inputs.AddAction("Голос", InputActionType.Button, "<Keyboard>/v");
            ptt.started += _ =>
            {
                for (var focus = root.focusController?.focusedElement as VisualElement; focus != null; focus = focus.parent)
                    if (focus is TextField)
                        return;
                keyboardRecording = StartVoice();
            };
            ptt.canceled += _ =>
            {
                if (keyboardRecording)
                    StopVoice();
                keyboardRecording = false;
            };
            inputs.Enable();
        }

        private bool StartVoice(string scope = null, int entityId = 0, string programId = null)
        {
            if (!CanCommand || speech.IsRecording)
                return false;
            if (!speech.Ready)
            {
                speech.Prepare();
                return false;
            }
            speech.StartUtterance();
            if (!speech.IsRecording)
                return false;
            captureTarget = (scope, entityId, programId, world.levelInstanceId);
            Debug.Log($"genesis speechStarted t={Time.realtimeSinceStartupAsDouble:F3}");
            return true;
        }

        private void StopVoice()
        {
            if (speech?.IsRecording == true)
            {
                Debug.Log($"genesis speechStopped t={Time.realtimeSinceStartupAsDouble:F3}");
                speech.StopUtterance();
            }
        }

        private bool IsScopedRecording(string scope, int entityId = 0, string programId = null) =>
            speech?.IsRecording == true && captureTarget.scope == scope && captureTarget.entityId == entityId &&
            captureTarget.programId == programId;

        private void CancelScopedRecording(string scope)
        {
            if (speech?.IsRecording == true && captureTarget.scope == scope)
            {
                speech.CancelUtterance();
                captureTarget = default;
            }
        }

        private void ToggleScopedMic(string scope, int entityId = 0, string programId = null)
        {
            if (IsScopedRecording(scope, entityId, programId))
            {
                StopVoice();
                return;
            }
            if (captureTarget.scope != null)
                CancelScopedRecording(captureTarget.scope);
            StartVoice(scope, entityId, programId);
        }

        private void ToggleTowerNameMic(int entityId)
        {
            if (Owned(Entity(entityId)))
                ToggleScopedMic(TowerNameScope, entityId);
        }

        private void ToggleTowerOrderMic(int entityId)
        {
            if (Owned(Entity(entityId)))
                ToggleScopedMic(TowerOrderScope, entityId);
        }

        private void ToggleTacticMic(string programId)
        {
            if (!string.IsNullOrEmpty(programId) && world?.programs?.Any(program => program.ownerId == ownerId &&
                    program.plan?.programId == programId) == true)
                ToggleScopedMic(TacticScope, programId: programId);
        }

        private void SubmitTowerName(int entityId, string name)
        {
            name = name?.Trim();
            if (!CanCommand || !Owned(Entity(entityId)) || string.IsNullOrEmpty(name))
                return;
            CancelScopedRecording(TowerNameScope);
            SendUtterance(new Utterance { text = name, entityId = entityId, scope = TowerNameScope, origin = "text" },
                Guid.NewGuid().ToString("N"));
        }

        private void FinalSpeech(SpeechTranscript transcript)
        {
            var target = captureTarget;
            captureTarget = default;
            string value = transcript.Text?.Trim();
            if (!CanCommand || string.IsNullOrEmpty(value) || (target.scope != null && target.levelId != world.levelInstanceId))
                return;
            transcriptLabel.text = $"«{value}»";
            transcriptScroll.scrollOffset = Vector2.zero;
            Debug.Log($"genesis speechFinal utteranceId={transcript.UtteranceId} asrMs={transcript.RecognitionMs:F0} t={Time.realtimeSinceStartupAsDouble:F3}");

            bool correction = target.scope == null && (value.StartsWith("исправь ", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith("исправь,", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith("исправь:", StringComparison.OrdinalIgnoreCase));
            var utterance = new Utterance
            {
                text = value,
                scope = target.scope,
                dialogueId = target.scope == null ? dialogue?.dialogueId : null,
                entityId = target.scope != null ? target.entityId : namingEntity != 0 ? namingEntity : selectedEntity,
                sector = target.scope == null ? selectedSector : null,
                origin = correction ? "corrected" : "voice",
                asrMs = (int)transcript.RecognitionMs,
                programId = target.programId ?? (correction && modalKind == "programs" ? ProgramBeingViewed() : null)
            };
            if (dialogue?.state is "Expired" or "Rejected")
            {
                utterance.dialogueId = null;
                SetDialogue(null);
            }
            SendUtterance(utterance, transcript.UtteranceId);
        }

        private void SendUtterance(Utterance utterance, string requestId)
        {
            if (!Send("SubmitUtterance", utterance, requestId))
                return;
            lastCommandText = "Связь с центром…";
            pendingStatus.text = lastCommandText;
            Debug.Log($"genesis utteranceSubmitted requestId={requestId} origin={utterance.origin} t={Time.realtimeSinceStartupAsDouble:F3}");
        }

        private void ManualConnect()
        {
            string address = endpointField.value.Trim();
            var delay = presetField.index == 1 ? "instant" : presetField.index == 2 ? "slow" : "standard";
            bool fresh = address != endpoint || delay != preset;
            endpoint = address;
            preset = delay;
            Connect(fresh);
        }

        private async void Connect(bool fresh)
        {
            if (leaving || connecting)
                return;
            connecting = true;
            joined = false;
            joinDeadline = float.PositiveInfinity;
            connectionError = null;
            radio.StopPlayback();
            if (client != null)
            {
                client.Received -= Receive;
                client.Disconnected -= OnDisconnected;
                client.Dispose();
                client = null;
            }
            if (fresh)
            {
                resumeToken = null;
                acceptedRadioCommands.Clear();
                lastRadioEventId = 0;
                ResetLevel();
                match = null;
                world = null;
                RefreshDeck();
                RefreshMissionGuide();
            }
            RefreshHeader();

            try
            {
                var ticket = await Bootstrap.JoinAsync(endpoint, Path.Combine(Application.persistentDataPath, "content"),
                    (json, type) => JsonUtility.FromJson(json, type), resumeToken, spectator, seed, preset, stopped.Token);
                if (leaving)
                    return;
                ownerId = ticket.ownerId;
                resumeToken = ticket.resumeToken;
                client = new GameClient(payload => JsonUtility.ToJson(payload));
                client.Received += Receive;
                client.Disconnected += OnDisconnected;
                client.Connect(ticket.host, ticket.port, ticket.ticket, ticket.sessionId, ticket.matchId, ticket.contentHash);
                joinDeadline = Time.realtimeSinceStartup + 9;
            }
            catch (OperationCanceledException) when (leaving) { }
            catch (Exception exception) when (!leaving)
            {
                connecting = false;
                connectionError = exception.Message;
                if (!string.IsNullOrEmpty(resumeToken))
                    nextConnect = Time.realtimeSinceStartup + 2;
                Debug.LogWarning($"genesis bootstrapFailed {connectionError}");
            }
        }

        private void OnDisconnected(string reason)
        {
            joined = false;
            connecting = false;
            connectionError = $"Связь прервана ({reason})";
            nextConnect = Time.realtimeSinceStartup + 1.5f;
            radio.StopPlayback();
            speech?.CancelUtterance();
            captureTarget = default;
            keyboardRecording = false;
            Debug.Log($"genesis disconnected {reason}");
        }

        private void Update()
        {
            client?.Poll();
            float now = Time.realtimeSinceStartup;
            if (connecting && now > joinDeadline)
                OnDisconnected("истекло время ожидания UDP");
            if (!joined && !connecting && nextConnect > 0 && now >= nextConnect)
            {
                nextConnect = 0;
                Connect(false);
            }
            if (joined && world != null && now - lastSnapshot > 1.8f && now >= nextResync)
            {
                nextResync = now + 2;
                Send("ResyncRequest");
            }
            if (now < nextUi)
                return;
            nextUi = now + 0.12f;
            RefreshHeader();
            RefreshInspector();
            RefreshMicrophone();
            RefreshProgramStatus();
            if (!joined && !string.IsNullOrEmpty(connectionError))
                linkMetric.tooltip = connectionError;
        }

        private void LateUpdate() => board?.Render(Time.unscaledDeltaTime);

        private void RefreshMicrophone()
        {
            Visible(microphoneField, !spectator);
            if (spectator)
            {
                voiceStatus.text = "Режим наблюдения";
                voiceHint.text = "Голосовые команды доступны игроку.";
                return;
            }
            voiceStatus.text = speech.State switch
            {
                SpeechState.Ready => "Готов к записи",
                SpeechState.Preparing => "Загрузка Sonatry",
                SpeechState.RequestingPermission => "Разрешите доступ",
                SpeechState.Listening => "Слушаю…",
                SpeechState.Recognizing => "Распознаю…",
                SpeechState.TranscriptReady => "Фраза распознана",
                SpeechState.Error => "Ошибка микрофона",
                _ => "Микрофон выключен"
            };
            voiceHint.text = !CanCommand ? "Доступно после подключения." :
                speech.State == SpeechState.RequestingPermission ? "Проверь окно macOS." :
                speech.IsRecording ? captureTarget.scope != null ? "Нажми «Отправить», когда закончишь." :
                    "Отпусти V, чтобы отправить." : "Держи V и говори.";
            voiceStatus.tooltip = speech.Status;
            Visible(transcriptScroll, !string.IsNullOrWhiteSpace(transcriptLabel.text));
            Visible(pendingStatus, !string.IsNullOrWhiteSpace(pendingStatus.text));
            voiceLamp.EnableInClassList("capture", speech.IsRecording);
            voiceLamp.EnableInClassList("thinking", speech.State == SpeechState.Recognizing);
            micFill.style.width = Length.Percent(Mathf.Clamp01(speech.AudioLevel) * 100);
            var devices = new[] { "По умолчанию" }.Concat(speech.Devices).ToList();
            if (!microphoneField.choices.SequenceEqual(devices))
            {
                microphoneField.choices = devices;
                microphoneField.SetValueWithoutNotify(devices.Contains(speech.Device) ? speech.Device : devices[0]);
            }
        }

        private bool Send(string type, object payload = null, string request = null)
        {
            if (client?.Send(type, payload, request) == true)
                return true;
            lastCommandText = "Не удалось передать приказ";
            return false;
        }

        private bool Owned(EntityView entity) => entity != null && !string.IsNullOrEmpty(ownerId) && entity.ownerId == ownerId;
        private EntityView Entity(int id) => id <= 0 ? null : world?.entities?.FirstOrDefault(entity => entity.id == id);
        private UnitCard Card(string id) => id != null && cards.TryGetValue(id, out var card) ? card : null;
        private EnemyCard Enemy(string id) => id != null && enemies.TryGetValue(id, out var enemy) ? enemy : null;
        private string TypeName(string id) => Card(id)?.name ?? Enemy(id)?.name ?? id ?? "Объект";

        private string EntityName(int id)
        {
            var entity = Entity(id);
            if (entity != null)
                return string.IsNullOrWhiteSpace(entity.callsign) ? TypeName(entity.typeId) : entity.callsign;
            return knownNames.TryGetValue(id, out string name) ? name : $"Объект {id}";
        }

        private void Receive(WireMessage message)
        {
            try
            {
                switch (message.Type)
                {
                    case "JoinAccepted": Join(JsonUtility.FromJson<SessionState>(message.Json)); break;
                    case "MatchInfo": LoadMatch(JsonUtility.FromJson<MatchInfo>(message.Json)); break;
                    case "WorldSnapshot": Snapshot(JsonUtility.FromJson<WorldSnapshot>(message.Json)); break;
                    case "ClarificationRequest":
                    case "DraftPlan": SetDialogue(JsonUtility.FromJson<DialogueUpdate>(message.Json), message.RequestId); break;
                    case "CommandAccepted":
                    case "CommandApplied":
                    case "CommandRejected":
                    case "CommandFailed": CommandChanged(message.Type, JsonUtility.FromJson<CommandUpdate>(message.Json)); break;
                    case "WorldEvent": RadioEvent(JsonUtility.FromJson<WorldEvent>(message.Json)); break;
                    case "Pong": break;
                }
            }
            catch (ArgumentException exception)
            {
                Debug.LogWarning($"genesis malformedMessage type={message.Type} {exception.Message}");
            }
        }

        private void Join(SessionState state)
        {
            connecting = false;
            joined = true;
            nextConnect = 0;
            ownerId = state.ownerId;
            spectator = state.spectator;
            pending.Clear();
            foreach (var order in state.pending ?? Array.Empty<CommandUpdate>())
            {
                pending[order.commandId] = order;
                acceptedRadioCommands.Add(order.commandId);
            }
            SetDialogue(state.dialogue);
            Debug.Log($"genesis joined role={(spectator ? "spectator" : "player")}");
        }

        private void LoadMatch(MatchInfo information)
        {
            match = information;
            ownerId = match.ownerId;
            cards.Clear();
            enemies.Clear();
            foreach (var card in match.units ?? Array.Empty<UnitCard>())
                cards[card.id] = card;
            foreach (var enemy in match.enemies ?? Array.Empty<EnemyCard>())
                enemies[enemy.id] = enemy;
            board.Load(match.map, match.contentHash);
            mapTitle.text = match.map?.name ?? "ПОЛЕ МИССИИ";
            RefreshDeck(true);
            RefreshMissionGuide();
            if (world?.phase == "Loadout" && modalKind == null && !spectator)
                ShowLoadout();
        }

        private void Snapshot(WorldSnapshot next)
        {
            if (world != null && next.levelInstanceId == world.levelInstanceId && next.tick <= world.tick)
                return;
            bool first = world == null;
            bool changedLevel = !first && next.levelInstanceId != world.levelInstanceId;
            bool phaseChanged = first || next.phase != world.phase || changedLevel;
            if (changedLevel)
            {
                ResetLevel();
            }
            world = next;
            lastSnapshot = Time.realtimeSinceStartup;
            foreach (var e in world.entities ?? Array.Empty<EntityView>())
                if (Owned(e))
                    knownNames[e.id] = e.callsign ?? TypeName(e.typeId);

            board.Apply(world.entities ?? Array.Empty<EntityView>(), TypeName, Enemy);
            board.ShowEnemyRoutes(world.enemyRoutes);
            if (selectedEntity > 0 && Entity(selectedEntity) == null)
            {
                SelectEntity(0, false);
            }
            RefreshRoster();
            RefreshDeck();
            if (phaseChanged)
            {
                Debug.Log($"genesis telemetryShown level={next.levelIndex + 1} tick={next.tick} phase={next.phase} t={Time.realtimeSinceStartupAsDouble:F3}");
                PhaseChanged();
            }
            RefreshOffers();
            RefreshNamingQueue();
            RefreshRadioGroups();
            RefreshMissionGuide();
            RefreshHeader();
        }

        private void ResetLevel()
        {
            if (captureTarget.scope != null)
                CancelScopedRecording(captureTarget.scope);
            selectedEntity = namingEntity = 0;
            selectedSector = null;
            selectedOfferKey = null;
            transcriptLabel.text = "";
            board?.Reset();
            pending.Clear();
            completedDialogues.Clear();
            seenNames.Clear();
            knownNames.Clear();
            frozenChains.Clear();
            lastRadio.Clear();
            lastChainId = 0;
            SetDialogue(null);
            CloseNaming();
            CloseModal();
            radioLog.Clear();
            InspectorSelection();
        }

        private void PhaseChanged()
        {
            if (modalKind == "deck" && world.phase != "Loadout")
                CloseModal();
            if (spectator)
                return;
            switch (world.phase)
            {
                case "Loadout":
                    ShowLoadout();
                    break;
                case "LevelComplete":
                {
                    var panel = OpenModal("result", "Миссия выполнена");
                    Text(panel, "Улучшения сохранятся.", "quiet", "wrap");
                    Text(panel, "«Следующий уровень»", "command-cue");
                    break;
                }
                case "Victory":
                case "Defeat":
                case "InvalidScenario":
                {
                    string title = world.phase switch
                    {
                        "Victory" => "Колония удержана",
                        "Defeat" => "Ядро потеряно",
                        _ => "Ошибка сценария"
                    };
                    var panel = OpenModal("result", title);
                    Text(panel, world.diagnostic ?? $"Забег {world.seed}   /   уровень {world.levelIndex + 1}   /   волна {world.wave}", "quiet", "wrap");
                    Text(panel, "«Новый забег»", "command-cue");
                    break;
                }
            }
        }

        private void RefreshOffers()
        {
            if (spectator)
                return;
            if (world.offers == null || world.offers.Length == 0)
            {
                if (modalKind == "upgrade")
                    CloseModal();
                selectedOfferKey = null;
                return;
            }
            string key = $"{world.levelInstanceId}/{world.wave}/" + string.Join("/", world.offers.Select(offer => offer.id));
            if (selectedOfferKey == key)
                return;
            selectedOfferKey = key;
            var pane = OpenModal("upgrade", "Награда за волну", "upgrade");
            for (int i = 0; i < world.offers.Length; i++)
            {
                var offer = world.offers[i];
                var option = Add(pane, "row", "upgrade-option");
                Text(option, (i + 1).ToString(), "upgrade-number");
                option.Add(UnitPortraits.Create(offer.typeId, "mini-portrait"));
                var description = Add(option, "grow");
                Text(description, $"{offer.name} / {TypeName(offer.typeId)}", "strong", "wrap");
                Text(description, offer.description, "quiet", "wrap");
            }
            Text(pane, "«Первое улучшение», «Второе улучшение», «Третье улучшение»", "command-cue", "wrap");
        }

        private void SelectEntity(int id, bool focus = true)
        {
            if (selectedEntity != id)
            {
                CancelScopedRecording(TowerNameScope);
                CancelScopedRecording(TowerOrderScope);
            }
            selectedEntity = id;
            selectedSector = Entity(id)?.sector;
            board.Select(id, focus && id > 0);
            RefreshRoster();
            InspectorSelection();
        }

        private void CommandChanged(string state, CommandUpdate order)
        {
            if (state == "CommandAccepted" && !string.IsNullOrEmpty(order.commandId))
            {
                pending[order.commandId] = order;
                if (acceptedRadioCommands.Add(order.commandId) && joined && !spectator)
                    radio.Play("CommandAccepted");
            }
            else if (!string.IsNullOrEmpty(order.commandId))
                pending.Remove(order.commandId);
            var label = state switch
            {
                "CommandAccepted" => "Передача",
                "CommandApplied" => "Исполнено",
                "CommandRejected" => "Отклонено",
                _ => "Сбой"
            };
            lastCommandText = $"{label} · {order.message}";
            if (!string.IsNullOrEmpty(order.draftId))
            {
                completedDialogues.TryGetValue(order.draftId, out int revision);
                completedDialogues[order.draftId] = Math.Max(revision, order.draftRevision);
                if (DialogueCompleted(dialogue) ||
                    (order.draftRevision == 0 && (order.draftId == dialogue?.dialogueId || order.draftId == dialogue?.draft?.draftId)))
                    SetDialogue(null);
            }
            if (state is "CommandRejected" or "CommandFailed")
                Text(radioLog, lastCommandText, "wrap", "micro", "danger", "activity");
            RefreshPendingStatus();
            Debug.Log($"genesis {state} commandId={order.commandId} code={order.code} entity={order.entityId} received={order.receivedTick} applyAt={order.applyAtTick} observed={order.observedTick}");
        }

        private void RefreshPendingStatus()
        {
            var inFlight = pending.Values.OrderBy(x => x.applyAtTick).FirstOrDefault();
            pendingStatus.text = inFlight == null ? lastCommandText ?? "" : $"В пути {pending.Count} / {Clock(inFlight.applyAtTick)}";
            pendingStatus.tooltip = inFlight == null ? lastCommandText : inFlight.message;
        }

        private void OnApplicationFocus(bool focused)
        {
            if (!focused && speech?.IsRecording == true)
            {
                speech.CancelUtterance();
                captureTarget = default;
                keyboardRecording = false;
            }
        }

        private void OnDestroy()
        {
            leaving = true;
            stopped.Cancel();
            client?.Dispose();
            board?.Dispose();
            inputs?.Disable();
            stopped.Dispose();
        }
    }
}
