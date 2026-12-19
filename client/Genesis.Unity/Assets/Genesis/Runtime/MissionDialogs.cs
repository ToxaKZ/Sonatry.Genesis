using System;
using System.Collections.Generic;
using System.Linq;
using Genesis.Contracts;
using UnityEngine;
using UnityEngine.UIElements;

namespace Genesis.Client
{
    internal sealed partial class MissionControl
    {
        private int tacticEntityId;
        private string tacticProgramId;
        private bool waitingForTactic;
        private ProgramView[] openPrograms = Array.Empty<ProgramView>();
        private ScrollView tacticBookList;
        private VisualElement tacticBookDetail;
        private Button tacticMic;
        private Label tacticTrialLabel;
        private (string runId, int levelId, string programId, int version, string summary) tacticTrial;
        private float graphZoom = 1f;
        private readonly Dictionary<string, (Label status, Label action)> runtimeRules = new();
        private Label nameReady;
        private string nameBefore;
        private string radioChannel = "all";
        private int radioEntity;
        private string dialogueRequest;

        private void SetDialogue(DialogueUpdate update, string requestId = null)
        {
            if (update?.state == "Info")
            {
                if (dialogue?.state == "Resolving" && !string.IsNullOrEmpty(requestId) && requestId == dialogueRequest)
                    SetDialogue(null);
                ApplyInfo(update);
                return;
            }
            if (update?.state is "Closed" or "Cancelled" ||
                string.IsNullOrEmpty(update?.state) && string.IsNullOrEmpty(update?.message))
                update = null;
            if (update != null)
            {
                if (DialogueCompleted(update))
                    return;
                if (string.IsNullOrEmpty(update.draft?.draftId))
                    update.draft = null;
                else
                {
                    if (update.draft.placement?.width is null or 0)
                        update.draft.placement = null;
                    if ((update.draft.plan?.rules?.Length ?? 0) == 0)
                        update.draft.plan = null;
                }
            }

            dialogue = update;
            dialogueRequest = update != null ? requestId : null;
            dialoguePanel.Clear();
            dialoguePanel.EnableInClassList("wide", update?.draft?.plan != null);
            Visible(dialoguePanel, update != null);
            if (modal != null && modalKind == "deck")
                Visible(modal, update?.draft == null);
            board?.ShowPreview(update?.draft?.placement);
            if (update == null)
                return;

            if (update.draft != null || update.missing != null)
                Debug.Log($"genesis {(update.draft == null ? "clarificationRequested" : "draftReady")} dialogue={update.dialogueId} draft={update.draft?.draftId} timeMs={update.compilationMs} t={Time.realtimeSinceStartupAsDouble:F3}");

            if (update.draft is { } draft)
                DrawDraft(update, draft);
            else
                DrawQuestion(update);
        }

        private bool DialogueCompleted(DialogueUpdate update)
        {
            if (update == null)
                return false;
            int revision = Math.Max(update.revision, update.draft?.draftRevision ?? 0);
            return (update.dialogueId != null && completedDialogues.TryGetValue(update.dialogueId, out var closed) && closed >= revision)
                || (update.draft?.draftId != null && completedDialogues.TryGetValue(update.draft.draftId, out closed) && closed >= revision);
        }

        private void ApplyInfo(DialogueUpdate update)
        {
            lastCommandText = update.message;
            switch (update.view)
            {
                case "Tactic":
                    if (world?.phase == "Loadout")
                    {
                        lastCommandText = "Выбери колоду и поставь башни. Схема появится, когда задашь тактику.";
                        break;
                    }
                    if (update.viewEntityId > 0)
                        SelectEntity(update.viewEntityId);
                    ShowPrograms(update.viewEntityId, update.viewId);
                    break;
                case "CloseTactic":
                    CloseTacticBook();
                    break;
                case "ZoomTactic":
                    if (modalKind == "programs")
                    {
                        graphZoom = update.viewId switch
                        {
                            "in" => Mathf.Min(1.6f, graphZoom + 0.18f),
                            "out" => Mathf.Max(0.7f, graphZoom - 0.18f),
                            _ => 1f
                        };
                        DrawTacticDetail();
                    }
                    break;
                case "TacticTrial":
                    var tested = world?.programs?.FirstOrDefault(program => program.plan?.programId == update.viewId);
                    tacticTrial = (world?.runId, world?.levelInstanceId ?? 0, update.viewId,
                        tested?.plan.baseVersion ?? 0, update.message);
                    RefreshTacticTrial();
                    break;
                case "Inspect":
                    SelectEntity(update.viewEntityId);
                    break;
                case "Map":
                    SelectEntity(0);
                    board.Recenter();
                    break;
                case "Sector":
                    SelectEntity(0);
                    selectedSector = update.viewId;
                    board.FocusSector(selectedSector);
                    break;
                case "Name":
                    OpenNaming(update.viewEntityId);
                    break;
                case "CloseNaming":
                    CloseNaming();
                    break;
                case "Radio":
                    SetRadioFilter(update.viewId, update.viewEntityId);
                    break;
                case "Roster":
                    rosterMode = update.viewId ?? "all";
                    RefreshRoster();
                    break;
                case "Restart":
                    seed = 0;
                    Connect(true);
                    break;
            }
        }

        private void DrawQuestion(DialogueUpdate update)
        {
            string title = update.state switch
            {
                "Rejected" => "Приказ отклонён",
                "Expired" => "Проект просрочен",
                "Resolving" or "Compiling" => "Разбор приказа",
                _ => "Уточните приказ"
            };
            Text(dialoguePanel, title, "title", "cyan");
            if (!string.IsNullOrWhiteSpace(update.message))
                Text(dialoguePanel, update.message, "wrap");
            foreach (var candidate in (update.candidates ?? Array.Empty<Candidate>()).Take(5))
                Text(dialoguePanel, $"«{candidate.label ?? candidate.value}»", "quiet", "wrap");
            if (update.hasSuspended)
                Text(dialoguePanel, "«Продолжи»", "command-cue");
        }

        private void DrawDraft(DialogueUpdate update, DraftCard draft)
        {
            Text(dialoguePanel, draft.title ?? "Сведения о приказе", "title", "cyan", "wrap");
            if (!string.IsNullOrWhiteSpace(draft.original ?? update.original))
                Text(dialoguePanel, $"«{draft.original ?? update.original}»", "quiet", "micro", "wrap");
            var body = new ScrollView
            {
                horizontalScrollerVisibility = ScrollerVisibility.Hidden,
                verticalScrollerVisibility = ScrollerVisibility.Hidden,
                focusable = false
            };
            body.style.maxHeight = 212;
            dialoguePanel.Add(body);
            foreach (string detail in draft.details ?? Array.Empty<string>())
                Text(body, detail, "wrap");
            if (draft.constructionTicks > 0)
                Text(body, $"Строительство {Seconds(draft.constructionTicks)}", "amber");
            if ((draft.participants?.Length ?? 0) > 0)
                Text(body, string.Join("   /   ", draft.participants.Select(participant => participant.label)), "quiet", "micro", "wrap");
            if (draft.plan != null)
            {
                Text(body, $"Версия программы {draft.baseProgramVersion} → {draft.baseProgramVersion + 1}", "amber", "micro");
                DrawGraph(body, draft.plan, null);
            }
        }

        private string Seconds(long ticks) => $"{(ticks / (double)TickRate).ToString("0.##", Russian)} с";

        private void RefreshNamingQueue()
        {
            if (spectator)
                return;
            var tasks = (world.namingTasks ?? Array.Empty<NamingTask>()).Where(task => task.ownerPlayerId == ownerId).ToArray();
            if (namingEntity > 0)
            {
                var current = Entity(namingEntity);
                if (current == null || !string.Equals(current.callsign, nameBefore, StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(current.callsign))
                    CloseNaming();
                else if (nameReady != null)
                    nameReady.text = current.lifeState == "Constructing" ? $"Строится {Clock(current.builtAtTick)}" : "Готов к именованию";
            }
            if (namingEntity != 0)
                return;
            var next = tasks.Where(task => !seenNames.Contains(task.entityId)).OrderBy(task => task.createdAtTick).FirstOrDefault();
            if (next != null)
                OpenNaming(next.entityId);
        }

        private void OpenNaming(int id)
        {
            var entity = Entity(id);
            if (!Owned(entity) || namingEntity == id)
                return;
            namingEntity = id;
            nameBefore = entity.callsign;
            seenNames.Add(id);
            namingPanel.Clear();
            namingPanel.Add(UnitPortraits.Create(entity.typeId, "naming-portrait"));
            Text(namingPanel, $"{TypeName(entity.typeId)}   {entity.sector}", "title", "wrap");
            nameReady = Text(namingPanel, "", "micro", "quiet");
            Text(namingPanel, "Присвойте позывной", "quiet");
            Text(namingPanel, "«Назови Молот»", "command-cue");
            Text(namingPanel, "«Сверни именование»", "quiet", "micro");
            Visible(namingPanel, true);
        }

        private void CloseNaming()
        {
            namingEntity = 0;
            nameReady = null;
            namingPanel?.Clear();
            if (namingPanel != null)
                Visible(namingPanel, false);
        }

        private void CreateTacticBookButton(VisualElement vitals)
        {
            var button = new Button(() => ShowPrograms(0, null)) { text = "Книга тактик" };
            button.AddToClassList("tactic-book-open");
            vitals.Add(button);
        }

        private void ShowPrograms(int entityId, string programId)
        {
            tacticEntityId = string.IsNullOrEmpty(programId) ? entityId : 0;
            waitingForTactic = !string.IsNullOrEmpty(programId);
            if (waitingForTactic)
                SetTacticSelection(programId);
            if (modalKind != "programs")
            {
                var pane = OpenModal("programs", "Книга тактик", "programs");
                Visible(inspector, false);
                var close = new Button(CloseTacticBook) { text = "Закрыть" };
                close.AddToClassList("tactic-book-close");
                pane.Add(close);
                var body = Add(pane, "tactic-book-body");
                tacticBookList = new ScrollView(ScrollViewMode.Vertical)
                {
                    verticalScrollerVisibility = ScrollerVisibility.Auto,
                    horizontalScrollerVisibility = ScrollerVisibility.Hidden,
                    focusable = false
                };
                tacticBookList.AddToClassList("tactic-book-list");
                body.Add(tacticBookList);
                tacticBookDetail = Add(body, "grow", "tactic-book-detail");
            }
            DrawTacticBook(ActivePrograms());
        }

        private void CloseTacticBook()
        {
            if (modalKind != "programs")
                return;
            CancelScopedRecording(TacticScope);
            CloseModal();
            if (world == null)
                return;
            if (world.offers?.Length > 0)
            {
                selectedOfferKey = null;
                RefreshOffers();
            }
            else
                PhaseChanged();
        }

        private void SetTacticSelection(string id)
        {
            if (tacticProgramId == id)
                return;
            CancelScopedRecording(TacticScope);
            tacticProgramId = id;
        }

        private void DrawTacticBook(ProgramView[] programs)
        {
            openPrograms = programs;
            if (SelectedTactic(programs) != null)
                waitingForTactic = false;
            else if (!waitingForTactic)
                SetTacticSelection(programs.FirstOrDefault()?.plan.programId);

            tacticBookList.Clear();
            if (tacticEntityId > 0)
                Text(tacticBookList, EntityName(tacticEntityId), "quiet", "micro", "wrap");
            foreach (var program in openPrograms)
            {
                var plan = program.plan;
                string id = plan.programId;
                var item = new Button(() =>
                {
                    if (id == tacticProgramId)
                        return;
                    waitingForTactic = false;
                    SetTacticSelection(id);
                    DrawTacticDetail();
                }) { userData = id };
                item.AddToClassList("tactic-book-item");
                Text(item, TacticName(plan), "strong", "wrap");
                Text(item, string.Join(" · ", Participants(plan)), "quiet", "micro", "ellipsis");
                tacticBookList.Add(item);
            }
            DrawTacticDetail();
        }

        private void DrawTacticDetail()
        {
            foreach (var item in tacticBookList.contentContainer.Children().OfType<Button>())
                item.EnableInClassList("selected", Equals(item.userData, tacticProgramId));
            tacticBookDetail.Clear();
            runtimeRules.Clear();
            tacticMic = null;
            tacticTrialLabel = null;
            var program = SelectedTactic(openPrograms);
            if (program == null)
            {
                Text(tacticBookDetail, waitingForTactic ? "Жду сведения о выбранной тактике."
                    : "Назови башню, действие и условие. Заданные тактики появятся в книге.", "quiet", "wrap");
                return;
            }

            var plan = program.plan;
            Text(tacticBookDetail, TacticName(plan), "title", "wrap");
            Text(tacticBookDetail, $"Версия {plan.baseVersion} · {string.Join(" / ", Participants(plan))}", "quiet", "micro", "wrap");
            var graph = new ScrollView(ScrollViewMode.VerticalAndHorizontal)
            {
                verticalScrollerVisibility = ScrollerVisibility.Auto,
                horizontalScrollerVisibility = ScrollerVisibility.Auto,
                focusable = false
            };
            graph.AddToClassList("tactic-book-graph");
            tacticBookDetail.Add(graph);
            tacticTrialLabel = Text(graph, "", "tactic-book-trial", "micro", "wrap");
            RefreshTacticTrial();
            DrawGraph(graph, plan, program);

            if (!spectator && program.ownerId == ownerId)
            {
                var voice = Add(tacticBookDetail, "row", "tactic-book-edit");
                tacticMic = new Button(() =>
                {
                    ToggleTacticMic(plan.programId);
                    RefreshTacticMic();
                });
                tacticMic.AddToClassList("tactic-book-mic");
                voice.Add(tacticMic);
                Text(voice, "Скажи, что изменить, или «Проверь тактику».", "grow", "quiet", "micro", "wrap");
                RefreshTacticMic();
            }
        }

        private static string TacticName(TacticPlan plan) => string.IsNullOrWhiteSpace(plan.name) ? "Тактика" : plan.name;

        private ProgramView[] ActivePrograms() => (world?.programs ?? Array.Empty<ProgramView>())
            .Where(program => program.plan?.rules?.Length > 0 && (tacticEntityId <= 0 ||
                program.plan.rules.Any(rule => rule.entityId == tacticEntityId || rule.sourceEntityId == tacticEntityId)))
            .ToArray();

        private ProgramView SelectedTactic(ProgramView[] programs) =>
            programs.FirstOrDefault(program => program.plan.programId == tacticProgramId);

        private string ProgramBeingViewed() =>
            modalKind == "programs" && !spectator && SelectedTactic(openPrograms)?.ownerId == ownerId
                ? tacticProgramId : null;

        private void RefreshTacticMic()
        {
            if (tacticMic == null)
                return;
            bool recording = IsScopedRecording(TacticScope, programId: tacticProgramId);
            tacticMic.text = recording ? "Отправить" : "Изменить голосом";
            tacticMic.EnableInClassList("recording", recording);
            tacticMic.SetEnabled(CanCommand);
        }

        private void RefreshTacticTrial()
        {
            if (modalKind != "programs" || tacticTrialLabel == null)
                return;
            int version = SelectedTactic(openPrograms)?.plan.baseVersion ?? 0;
            string summary = (world?.runId, world?.levelInstanceId ?? 0, tacticProgramId, version) ==
                (tacticTrial.runId, tacticTrial.levelId, tacticTrial.programId, tacticTrial.version) ? tacticTrial.summary : null;
            tacticTrialLabel.text = summary ?? "";
            Visible(tacticTrialLabel, !string.IsNullOrWhiteSpace(summary));
        }

        private void RefreshProgramStatus()
        {
            if (modalKind != "programs")
                return;
            var programs = ActivePrograms();
            if (!programs.Select(program => (program.plan.programId, program.plan.baseVersion, program.plan.name))
                    .SequenceEqual(openPrograms.Select(program => (program.plan.programId, program.plan.baseVersion, program.plan.name))))
                DrawTacticBook(programs);
            RefreshTacticMic();
            var selected = SelectedTactic(programs);
            if (selected == null)
                return;
            for (int index = 0; index < selected.plan.rules.Length; index++)
            {
                var rule = selected.plan.rules[index];
                if (!runtimeRules.TryGetValue(selected.plan.programId + "/" + rule.ruleId, out var row))
                    continue;
                row.action.EnableInClassList("active", selected.lastRuleId == rule.ruleId);
                row.status.text = index < (selected.ruleStatuses?.Length ?? 0) ? selected.ruleStatuses[index] : "";
            }
        }

        private string[] Participants(TacticPlan plan) => plan.rules.SelectMany(rule => new[] { rule.sourceEntityId, rule.entityId })
            .Where(id => id > 0).Distinct().Select(EntityName).ToArray();

        private void DrawGraph(VisualElement parent, TacticPlan plan, ProgramView installed)
        {
            var rules = plan.rules ?? Array.Empty<TacticRule>();
            for (int index = 0; index < rules.Length; index++)
            {
                var rule = rules[index];
                var row = Add(parent, "rule");
                string source = rule.sourceEntityId == 0 ? "Поле" : EntityName(rule.sourceEntityId);
                string trigger = $"{source}\n{EventName(rule.@event)}";
                if (!string.IsNullOrWhiteSpace(rule.sector))
                    trigger += $" / {rule.sector}";
                if (rule.groupSize > 1)
                    trigger += $" / от {rule.groupSize} целей";
                var from = Text(row, trigger, "rule-node");
                Text(row, "→", "rule-arrow");
                var to = Text(row, $"{EntityName(rule.entityId)}\n{DisplayAction(rule.abilityId)}", "rule-node");
                if (installed != null)
                {
                    from.style.fontSize = to.style.fontSize = 14f * graphZoom;
                    from.style.minWidth = to.style.minWidth = 137f * graphZoom;
                }
                to.EnableInClassList("active", installed?.lastRuleId == rule.ruleId);
                var wait = rule.waitForReady ? "Ждать готовности" : "Пропустить при перезарядке";
                Text(parent, $"{wait} / окно {Seconds(rule.validForTicks)}", "micro", "quiet");
                if (installed != null)
                {
                    string status = index < (installed.ruleStatuses?.Length ?? 0) ? installed.ruleStatuses[index] : "";
                    var chip = Text(parent, status, "micro", "amber");
                    runtimeRules[plan.programId + "/" + rule.ruleId] = (chip, to);
                }
            }
        }

        private GroupView[] RadioGroups() => (world?.groups ?? Array.Empty<GroupView>())
            .Where(group => group.ownerId == ownerId).ToArray();

        private void RefreshRadioGroups()
        {
            var group = RadioGroups().FirstOrDefault(value => value.id == radioChannel);
            radioPane.EnableInClassList("idle", radioLog.childCount == 0);
            radioName.text = radio.Muted ? "Выключено" : radioEntity > 0 ? EntityName(radioEntity) :
                radioChannel == "chain" ? "Связка" : group?.callsign ?? "Весь отряд";
        }

        private void SetRadioFilter(string channel, int id)
        {
            radio.Muted = channel == "off";
            radioEntity = id;
            var group = RadioGroups().FirstOrDefault(value => value.id == channel ||
                string.Equals(value.callsign, channel, StringComparison.OrdinalIgnoreCase));
            radioChannel = group?.id ?? (channel?.Contains("связ", StringComparison.OrdinalIgnoreCase) == true || channel == "chain" ? "chain" : "all");
            RefreshRadioGroups();
        }

        private void RadioEvent(WorldEvent evt)
        {
            if (evt.eventId > 0)
            {
                if (evt.eventId <= lastRadioEventId)
                    return;
                lastRadioEventId = evt.eventId;
            }
            board.ShowEvent(evt);
            if (evt.chainId > 0 && evt.kind == "TargetsFrozen")
            {
                if (frozenChains.Count >= 32)
                    frozenChains.Clear();
                frozenChains[evt.chainId] = evt.serverTick;
            }

            bool grom = Entity(evt.sourceEntityId)?.typeId == "thunder";
            if (joined && (evt.kind != "ShotFired" || grom))
                radio.PlayBattle(evt.kind);
            bool chainedShot = grom && evt.chainId > 0 && frozenChains.ContainsKey(evt.chainId);
            if (evt.chainId > 0 && evt.kind is "GroupPulled" or "TargetsFrozen" or "ShotFired")
                lastChainId = evt.chainId;
            if (radio.Muted || radioEntity > 0 && evt.sourceEntityId != radioEntity &&
                evt.targetIds?.Contains(radioEntity) != true ||
                radioChannel == "chain" && (evt.chainId == 0 || evt.chainId != lastChainId))
                return;
            if (radioChannel is not ("all" or "chain"))
            {
                var group = RadioGroups().FirstOrDefault(value => value.id == radioChannel);
                if (group?.memberIds?.Contains(evt.sourceEntityId) != true &&
                    group?.memberIds?.Any(id => evt.targetIds?.Contains(id) == true) != true)
                    return;
            }

            string cue = evt.kind switch
            {
                "TargetsFrozen" when evt.targetIds?.Length > 0 => "Группа заморожена.",
                "ShotFired" when chainedShot => "Залп по замороженной группе.",
                "GroupPulled" => "Цели стянуты.",
                "ColdImmuneTargetDetected" => "Цель невосприимчива к заморозке.",
                "EnemyCrushed" => "Цель раздавлена.",
                "CrushBlocked" => "Таран остановлен.",
                "SupportDestroyed" => "Опора разрушена.",
                "BuildAccepted" => "Строительство началось.",
                "UnitProduced" => "Пехотинец готов к именованию.",
                "WaveCompleted" => evt.reason ?? "Волна закончилась.",
                "InvalidScenario" => evt.reason ?? "Обнаружена ошибка сценария.",
                _ => null
            };
            if (cue == null)
                return;

            string key = $"{evt.kind}:{evt.sourceEntityId}";
            if (lastRadio.TryGetValue(key, out long last) && evt.serverTick - last < TickRate * 2 && !chainedShot)
                return;
            if (lastRadio.Count > 96)
                lastRadio.Clear();
            lastRadio[key] = evt.serverTick;
            if (radioLog.childCount == 1 && (radioLog[0] as Label)?.text == "Эфир свободен")
                radioLog.Clear();
            string emitter = evt.sourceEntityId > 0 ? EntityName(evt.sourceEntityId) : "Центр";
            string channel = evt.chainId > 0 ? $" · #{evt.chainId}" : "";
            string stamp = TimeSpan.FromSeconds(evt.serverTick / (double)TickRate).ToString(@"mm\:ss");
            var entry = Text(radioLog, $"{stamp}{channel} · {emitter}\n{cue}", "wrap", "micro", "activity");
            if (evt.kind is "TargetsFrozen" or "ShotFired" or "ColdImmuneTargetDetected" or "SupportDestroyed")
                radio.Play(evt.kind, evt.kind == "SupportDestroyed");
            while (radioLog.childCount > 7)
                radioLog.RemoveAt(0);
            radioScroll.ScrollTo(entry);
        }
    }
}
