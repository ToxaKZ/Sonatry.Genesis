using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Genesis.Contracts;
using UnityEngine;
using UnityEngine.UIElements;

namespace Genesis.Client
{
    internal sealed partial class MissionControl
    {
        private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
        private VisualElement root, mapView, connection, roster, deckCards, inspector, radioLog, modalHost, modal,
            dialoguePanel, namingPanel, hullFill, voiceLamp, micFill;
        private ScrollView radioScroll, transcriptScroll;
        private VisualElement radioPane, tacticStrip;
        private Label coreMetric, waveMetric, materialsMetric, linkMetric, mapTitle, phaseCaption, clockLabel, missionPrompt,
            voiceStatus, voiceHint, transcriptLabel, deckDetail, pendingStatus, inspectorLive, inspectorTitle, connectionMessage,
            radioName, tacticTitle, tacticActors, tacticAction, tacticStatus;
        private TextField endpointField;
        private DropdownField presetField, microphoneField;
        private readonly Dictionary<int, (Label name, Label status, VisualElement tile)> rosterUnits = new();
        private readonly VisualElement[] waveSteps = new VisualElement[3];
        private string[] visibleDeck;
        private string modalKind, rosterMode = "all";

        private void CreateHud()
        {
            gameObject.SetActive(false);
            var settings = ScriptableObject.CreateInstance<PanelSettings>();
            settings.scaleMode = PanelScaleMode.ScaleWithScreenSize;
            settings.referenceResolution = new Vector2Int(1440, 900);
            settings.screenMatchMode = PanelScreenMatchMode.MatchWidthOrHeight;
            settings.match = 0;
            settings.themeStyleSheet = Resources.Load<ThemeStyleSheet>("DefaultRuntimeTheme");
            var document = gameObject.AddComponent<UIDocument>();
            document.panelSettings = settings;
            gameObject.SetActive(true);

            root = document.rootVisualElement;
            root.AddToClassList("genesis");
            root.styleSheets.Add(Resources.Load<StyleSheet>("MissionControl"));
            mapView = Add(root, "map");

            var mission = Add(root, "mission-name");
            mapTitle = Text(mission, "Sonatry Genesis", "mission-title");
            phaseCaption = Text(mission, "", "quiet", "micro");
            linkMetric = Text(mission, "Соединение с Землёй", "signal", "micro");

            var vitals = Add(root, "vitals", "row");
            var hull = Add(vitals, "hull");
            var hullCaption = Add(hull, "row", "spread");
            Text(hullCaption, "Ядро", "quiet", "micro");
            coreMetric = Text(hullCaption, "—", "strong");
            hullFill = Add(Add(hull, "hull-track"), "hull-fill");
            var wave = Add(vitals, "wave-status");
            waveMetric = Text(wave, "Волна —", "quiet", "micro");
            clockLabel = Text(wave, "—", "clock");
            var waveTrack = Add(wave, "row", "wave-track");
            for (int i = 0; i < waveSteps.Length; i++)
                waveSteps[i] = Add(waveTrack, "wave-step");
            var stock = Add(vitals, "stock");
            Text(stock, "Материалы", "quiet", "micro");
            materialsMetric = Text(stock, "—", "stock-value");
            CreateTacticBookButton(vitals);

            tacticStrip = Add(root, "panel", "tactic-strip");
            tacticStrip.pickingMode = PickingMode.Ignore;
            var tacticHead = Add(tacticStrip, "row", "spread");
            tacticTitle = Text(tacticHead, "Тактика", "grow", "strong", "ellipsis");
            Text(tacticHead, "«Покажи тактику»", "quiet", "micro", "tactic-hint");
            tacticActors = Text(tacticStrip, "", "cyan", "strong", "ellipsis");
            tacticAction = Text(tacticStrip, "", "quiet", "micro", "ellipsis");
            tacticStatus = Text(tacticStrip, "", "cyan", "micro", "wrap", "tactic-status");
            Visible(tacticStrip, false);

            var rosterScroll = new ScrollView(ScrollViewMode.Horizontal)
            {
                horizontalScrollerVisibility = ScrollerVisibility.Hidden,
                verticalScrollerVisibility = ScrollerVisibility.Hidden,
                focusable = false
            };
            rosterScroll.AddToClassList("roster");
            rosterScroll.contentContainer.style.flexDirection = FlexDirection.Row;
            roster = rosterScroll.contentContainer;
            root.Add(rosterScroll);

            inspector = Add(root, "panel", "inspector");
            InspectorSelection();

            var voice = Add(root, "panel", "voice");
            var voiceTop = Add(voice, "row");
            var voiceKey = Add(voiceTop, "voice-key");
            Text(voiceKey, "V", "voice-key-letter");
            Visible(voiceKey, !spectator);
            var indication = Add(voiceTop, "grow");
            var signal = Add(indication, "row");
            voiceLamp = Add(signal, "voice-lamp");
            voiceStatus = Text(signal, "Микрофон выключен", "ellipsis", "grow");
            voiceHint = Text(indication, "", "quiet", "micro", "wrap");
            micFill = Add(Add(indication, "mic-track"), "mic-fill");
            transcriptScroll = new ScrollView(ScrollViewMode.Vertical)
            {
                horizontalScrollerVisibility = ScrollerVisibility.Hidden,
                verticalScrollerVisibility = ScrollerVisibility.Auto,
                focusable = false
            };
            transcriptScroll.AddToClassList("transcript-scroll");
            voice.Add(transcriptScroll);
            transcriptLabel = Text(transcriptScroll, "", "transcript", "wrap");
            Visible(transcriptScroll, false);
            pendingStatus = Text(voice, "", "quiet", "micro", "wrap");
            microphoneField = new DropdownField(new List<string> { "По умолчанию" }, 0) { tooltip = "Устройство ввода" };
            microphoneField.RegisterValueChangedCallback(evt =>
            {
                if (speech != null)
                    speech.Device = evt.newValue == "По умолчанию" ? null : evt.newValue;
            });
            voice.Add(microphoneField);

            var deck = Add(root, "deck");
            missionPrompt = Text(deck, "", "command-cue", "wrap");
            Visible(missionPrompt, false);
            deckDetail = Text(deck, "", "deck-detail", "wrap", "micro");
            Visible(deckDetail, false);
            deckCards = Add(deck, "row", "card-list");

            radioPane = Add(root, "panel", "radio", "idle");
            var radioHead = Add(radioPane, "row", "spread");
            Text(radioHead, "Радио", "strong");
            radioName = Text(radioHead, "Весь отряд", "micro", "quiet", "ellipsis");
            radioScroll = new ScrollView
            {
                horizontalScrollerVisibility = ScrollerVisibility.Hidden,
                verticalScrollerVisibility = ScrollerVisibility.Hidden,
                focusable = false
            };
            radioScroll.style.flexGrow = 1;
            radioScroll.AddToClassList("radio-scroll");
            radioLog = radioScroll.contentContainer;
            radioPane.Add(radioScroll);

            modalHost = Add(root, "modal-host");
            modalHost.pickingMode = PickingMode.Ignore;
            dialoguePanel = Add(root, "panel", "cardlet");
            voice.RegisterCallback<GeometryChangedEvent>(evt =>
                dialoguePanel.style.bottom = Mathf.Max(250f, root.layout.height - evt.newRect.yMin + 10f));
            namingPanel = Add(root, "panel", "naming");
            Visible(dialoguePanel, false);
            Visible(namingPanel, false);

            connection = Add(root, "panel", "connection");
            Text(connection, "Связь с Землёй", "modal-title");
            connectionMessage = Text(connection, "", "wrap", "quiet");
            endpointField = new TextField("Сервер");
            endpointField.SetValueWithoutNotify(endpoint);
            connection.Add(endpointField);
            presetField = new DropdownField("Задержка", new List<string> { "Земля · 1,5 / 0,5 с", "Диагностика · 0 с", "Дальняя связь · 3 / 3 с" },
                preset == "instant" ? 1 : preset == "slow" ? 2 : 0);
            connection.Add(presetField);
            var connect = new Button(ManualConnect) { text = "Подключиться" };
            connect.AddToClassList("connect-button");
            connection.Add(connect);
        }

        private static VisualElement Add(VisualElement parent, params string[] classes)
        {
            var element = new VisualElement();
            foreach (string name in classes)
                element.AddToClassList(name);
            parent.Add(element);
            return element;
        }

        private static Label Text(VisualElement parent, string value, params string[] classes)
        {
            var label = new Label(value) { pickingMode = PickingMode.Ignore };
            foreach (string name in classes)
                label.AddToClassList(name);
            parent.Add(label);
            return label;
        }

        private static void Visible(VisualElement element, bool value) =>
            element.style.display = value ? DisplayStyle.Flex : DisplayStyle.None;

        private void RefreshHeader()
        {
            linkMetric.text = joined ? $"Связь {client.PingMs} мс" : connecting ? "Соединение с Землёй" : "Нет связи";
            linkMetric.EnableInClassList("connected", joined);
            connectionMessage.text = connectionError ?? "Укажите адрес сервера миссии.";
            Visible(connection, !joined && !connecting);
            if (world == null)
                return;

            coreMetric.text = $"{world.coreHp} / {world.coreMaxHp}";
            float hull = world.coreMaxHp > 0 ? world.coreHp / (float)world.coreMaxHp : 0;
            hullFill.style.width = Length.Percent(Mathf.Clamp01(hull) * 100);
            hullFill.EnableInClassList("critical", hull <= 0.25f);
            materialsMetric.text = world.reservedMaterials > 0 ? $"{world.materials} −{world.reservedMaterials}" : world.materials.ToString();
            waveMetric.text = world.wave > 0 ? $"Волна {world.wave} / 3" : "До высадки";
            clockLabel.text = world.phaseEndsAt > 0 ? Clock(world.phaseEndsAt) : world.phase == "Wave" ? "Атака" : "—";
            for (int i = 0; i < waveSteps.Length; i++)
                waveSteps[i].EnableInClassList("wave-reached", i < world.wave);
            double age = (match?.downlinkTicks ?? 0) / (double)TickRate + Math.Max(0, Time.realtimeSinceStartup - lastSnapshot);
            if (joined)
                linkMetric.text += $"   /   телеметрия {age.ToString("0.0", Russian)} с";
            linkMetric.EnableInClassList("stale", age > 4);
            var phase = world.phase switch
            {
                "Loadout" => "Выбор колоды",
                "Preparation" => "Подготовка обороны",
                "Wave" => "Атака на ядро",
                "Intermission" => "Передышка",
                "LevelComplete" or "Victory" => "Ядро защищено",
                "Defeat" => "Ядро потеряно",
                _ => world.phase
            };
            phaseCaption.text = $"Уровень {world.levelIndex + 1}   /   {phase}";
            RefreshPendingStatus();
        }

        private void RefreshMissionGuide()
        {
            var program = world?.programs?.FirstOrDefault(value => value.plan?.rules?.Length > 0 &&
                (spectator || value.ownerId == ownerId));
            var rules = program?.plan.rules;
            Visible(tacticStrip, rules != null);
            inspector.EnableInClassList("below-tactic", rules != null);
            if (rules != null)
            {
                bool recent = world.tick - program.lastFiredTick < 4 * TickRate;
                var rule = (recent ? rules.FirstOrDefault(value => value.ruleId == program.lastRuleId) : null)
                    ?? rules.FirstOrDefault(value => value.@event == "EnemyGroupInRange")
                    ?? rules.FirstOrDefault(value => value.sourceEntityId > 0) ?? rules[0];
                string source = rule.sourceEntityId > 0 ? EntityName(rule.sourceEntityId) : "Поле боя";
                tacticTitle.text = string.IsNullOrWhiteSpace(program.plan.name)
                    ? $"Тактика / версия {program.plan.baseVersion}" : program.plan.name;
                tacticActors.text = $"{source} → {EntityName(rule.entityId)}";
                tacticAction.text = $"{EventName(rule.@event)} → {DisplayAction(rule.abilityId)}";
                int index = Array.IndexOf(rules, rule);
                tacticStatus.text = index < (program.ruleStatuses?.Length ?? 0) ? program.ruleStatuses[index] : "";
                Visible(tacticStatus, !string.IsNullOrWhiteSpace(tacticStatus.text));
            }

            string cue = "";
            if (!spectator && world != null)
            {
                cue = world.phase switch
                {
                    "Preparation" => "Закончил подготовку? Скажи «Начни волну».",
                    "Wave" when rules != null => "Башни выполняют тактику. Срабатывания видны в радио.",
                    "Wave" => "Враги идут к ядру. Активные башни атакуют в своей зоне.",
                    "Intermission" when world.offers?.Length > 0 => "Выбери улучшение голосом, например «Первое улучшение».",
                    "Intermission" => "Перед следующей атакой можно достроить оборону. «Начни волну» запускает её раньше.",
                    _ => ""
                };
                if (world.phase == "Preparation" && match?.map?.id == "perimeter" && rules == null &&
                    world.deck?.Contains("thunder") == true && world.deck.Contains("frost"))
                {
                    var units = (world.entities ?? Array.Empty<EntityView>()).Where(Owned).ToLookup(unit => unit.typeId);
                    var thunder = units["thunder"].FirstOrDefault();
                    var frost = units["frost"].FirstOrDefault();
                    if (thunder == null)
                        cue = "Поставь артиллерию у входа.\n«Построй Гром в секторе Дельта три, назови Молот»";
                    else if (frost == null)
                        cue = "Поставь криобашню рядом.\n«Построй Мороз в секторе Эхо три, назови Север»";
                    else if (thunder.lifeState == "Active" && frost.lifeState == "Active")
                    {
                        string artillery = units["thunder"].Count() == 1 ? "Гром" : EntityName(thunder.id);
                        string cryo = units["frost"].Count() == 1 ? "Мороз" : EntityName(frost.id);
                        cue = $"Задай связку.\n«Тактика. {cryo} замораживает врагов в радиусе. " +
                            $"{artillery} стреляет по ним после заморозки»\nКогда будешь готов, скажи «Начни волну».";
                    }
                    else
                        cue = "Дождись готовности башен. Если появится карточка имени, скажи «Назови» и имя.";
                }
            }
            missionPrompt.text = cue;
            Visible(missionPrompt, cue.Length > 0);
        }

        private void RefreshRoster()
        {
            var units = (world?.entities ?? Array.Empty<EntityView>()).Where(Owned).Where(unit => rosterMode switch
                {
                    "turrets" => unit.typeId is "thunder" or "frost" or "vortex" or "spark",
                    "infantry" => unit.typeId == "infantry",
                    "vehicles" => unit.typeId == "tank",
                    "problems" => string.IsNullOrEmpty(unit.callsign) || unit.hp < unit.maxHp || (unit.statuses?.Length ?? 0) > 0,
                    _ => true
                })
                .OrderBy(entity => string.IsNullOrEmpty(entity.callsign) ? 0 : 1).ThenBy(entity => entity.id).ToArray();
            if (!rosterUnits.Keys.SequenceEqual(units.Select(entity => entity.id)))
            {
                roster.Clear();
                rosterUnits.Clear();
                foreach (var unit in units)
                {
                    var tile = Add(roster, "unit-strip");
                    tile.style.borderBottomColor = TacticalMap.TypeColor(unit.typeId);
                    rosterUnits.Add(unit.id, (Text(tile, "", "strong", "ellipsis"), Text(tile, "", "quiet", "micro", "ellipsis"), tile));
                }
            }

            foreach (var unit in units)
            {
                var item = rosterUnits[unit.id];
                bool unnamed = string.IsNullOrWhiteSpace(unit.callsign);
                item.name.text = unnamed ? $"{TypeName(unit.typeId)} / без позывного" : unit.callsign;
                item.status.text = $"{unit.sector}   {unit.hp} HP" + (unit.lifeState == "Constructing" ? $"   {Clock(unit.builtAtTick)}" :
                    (unit.statuses?.Length ?? 0) > 0 ? $"   {StateName(unit.statuses[0].kind)}" : unit.readyAtTick > world.tick ? $"   {Clock(unit.readyAtTick)}" : "");
                item.tile.EnableInClassList("unit-active", selectedEntity == unit.id);
                item.tile.EnableInClassList("unassigned", unnamed);
            }
        }

        private void InspectorSelection()
        {
            var unit = Entity(selectedEntity);
            if (unit != null && unit.id == inspectedEntity && inspectorLive?.panel != null)
            {
                RefreshInspector();
                return;
            }
            inspector.Clear();
            inspectedEntity = unit?.id ?? 0;
            ResetTowerCard(inspectedEntity);
            Visible(inspector, unit != null && modalKind != "programs");
            if (unit == null)
                return;

            var title = Add(inspector, "row");
            title.Add(UnitPortraits.Create(unit.typeId, "mini-portrait"));
            var heading = Add(title, "grow");
            inspectorTitle = Text(heading, "", "title", "wrap");
            towerCardSubtitle = Text(heading, "", "quiet", "micro", "wrap");
            var close = TowerButton(title, "×", () => SelectEntity(0, focus: false));
            close.AddToClassList("inspector-close");
            close.tooltip = "Закрыть карточку";

            var scroll = new ScrollView
            {
                horizontalScrollerVisibility = ScrollerVisibility.Hidden,
                verticalScrollerVisibility = ScrollerVisibility.Auto,
                focusable = false
            };
            scroll.AddToClassList("inspector-scroll");
            inspector.Add(scroll);
            inspectorLive = Text(scroll, "", "wrap", "inspector-live");

            if (IsOwnTower(unit))
                AddTowerControls(scroll, unit);

            var card = Card(unit.typeId);
            if (card != null)
            {
                if (!string.IsNullOrEmpty(card.abilityId))
                    Text(scroll, DisplayAction(card.abilityId), "strong", "wrap", "tower-card-section");
                var actions = card.actions ?? Array.Empty<string>();
                if (actions.Length > 0)
                {
                    Text(scroll, "Действия", "strong", "micro", "tower-card-section");
                    foreach (string action in actions)
                        Text(scroll, DisplayAction(action), "quiet", "wrap", "micro");
                }
                string events = string.Join(" / ", (card.events ?? Array.Empty<string>()).Select(EventName));
                if (!string.IsNullOrWhiteSpace(events))
                {
                    Text(scroll, "События", "strong", "micro", "tower-card-section");
                    Text(scroll, events, "wrap", "cyan", "micro");
                }
            }
            if (IsOwnTower(unit))
                Text(scroll, "«Стреляй в Дельта три»\n«Вернись к программе»\n«Демонтируй»", "command-cue", "wrap", "tower-card-section");
            RefreshInspector();
        }

        private void RefreshInspector()
        {
            var unit = Entity(selectedEntity);
            RefreshTowerInspection(unit);
            if (unit == null || inspectorLive?.panel == null)
                return;

            inspectorTitle.text = string.IsNullOrWhiteSpace(unit.callsign) ? TypeName(unit.typeId) : unit.callsign;
            towerCardSubtitle.text = $"{TypeName(unit.typeId)} / {unit.sector}";
            string support = unit.supportEntityId > 0 ? $"\nОпора {EntityName(unit.supportEntityId)}" : "";
            string states = TowerStates(unit);
            string temporary = unit.temporaryUntilTick > world.tick ? $"\nПриказ {DisplayAction(unit.temporaryOrder)} {Clock(unit.temporaryUntilTick)}" : "";
            var enemy = Enemy(unit.typeId);
            string ability = unit.cooldown > 0 ? $"\nЦикл перезарядки {unit.cooldown.ToString("0.#", Russian)} с" : "";
            if (unit.abilityRadius > 0)
                ability += $"\nРадиус эффекта {unit.abilityRadius} м";
            if (unit.effectSeconds > 0)
                ability += $"\nДлительность эффекта {unit.effectSeconds.ToString("0.#", Russian)} с";
            string immunity = enemy == null ? "" :
                string.Concat((enemy.damageImmunities ?? Array.Empty<string>()).Select(DamageName)
                    .Concat((enemy.statusImmunities ?? Array.Empty<string>()).Select(StateName)).Select(value => $"\nИммунитет к воздействию «{value}»"));
            inspectorLive.text = $"{unit.hp} / {unit.maxHp} HP   {unit.width}×{unit.depth}\n" +
                $"Радиус {unit.range.ToString("0.#", Russian)} м   {TowerReadiness(unit)}{support}" +
                $"\n{TowerTarget(unit)}" + (unit.queueCount > 0 ? $"\nВ очереди {unit.queueCount}" : "") +
                (states.Length > 0 ? $"\n{states}" : "") + temporary + ability + immunity;
        }

        private void RefreshDeck(bool force = false)
        {
            var ids = world?.deck ?? Array.Empty<string>();
            if (!force && visibleDeck != null && visibleDeck.SequenceEqual(ids))
                return;
            visibleDeck = ids.ToArray();
            deckCards.Clear();
            ShowDeckDetail(null);
            foreach (string id in ids)
            {
                var card = Card(id);
                if (card == null)
                    continue;
                var tile = DrawCard(deckCards, card);
                tile.RegisterCallback<PointerEnterEvent>(_ => ShowDeckDetail(card));
                tile.RegisterCallback<PointerLeaveEvent>(_ => ShowDeckDetail(null));
            }
        }

        private static VisualElement DrawCard(VisualElement parent, UnitCard card)
        {
            var color = TacticalMap.TypeColor(card.id);
            var tile = Add(parent, "blueprint");
            tile.style.borderTopColor = color;
            tile.Add(UnitPortraits.Create(card.id, "blueprint-portrait"));
            Text(tile, card.name, "blueprint-name", "ellipsis");
            Text(tile, $"{card.cost} • {card.width}×{card.depth}", "blueprint-cost", "micro", "quiet");
            return tile;
        }

        private void ShowDeckDetail(UnitCard card)
        {
            Visible(deckDetail, card != null);
            if (card == null)
            {
                deckDetail.text = "";
                return;
            }
            string sector = selectedSector ?? "A12";
            string example = card.id == "infantry" ? "Казарма Север, выпусти пехотинца" : $"Построй {card.name} в {sector}";
            string unavailable = world != null && world.materials < card.cost ? "   Мало материалов" : "";
            deckDetail.text = $"«{example}»{unavailable}\n{card.role}";
        }

        private VisualElement OpenModal(string kind, string title, params string[] classes)
        {
            CloseModal();
            modalKind = kind;
            modal = Add(modalHost, "panel", "modal");
            foreach (string name in classes)
                modal.AddToClassList(name);
            Text(modal, title, "modal-title", "wrap");
            return modal;
        }

        private void CloseModal()
        {
            if (modalKind == "programs")
            {
                CancelScopedRecording(TacticScope);
                Visible(inspector, Entity(selectedEntity) != null);
            }
            modal?.RemoveFromHierarchy();
            modal = null;
            modalKind = null;
        }

        private void ShowLoadout()
        {
            if (match?.units == null || world?.phase != "Loadout")
                return;
            var pane = OpenModal("deck", world.levelIndex == 0 ? "Подготовка к высадке" : "Подготовка к миссии", "loadout");
            Text(pane, "Защити ядро от трёх волн. Голосом расставь башни и задай им тактику.", "wrap");
            Text(pane, "Держи V, пока говоришь. Отпусти, чтобы отправить приказ.", "quiet", "wrap");
            var cardsRow = Add(pane, "row", "loadout-cards");
            foreach (var card in match.units)
                DrawCard(cardsRow, card);
            var callouts = Add(pane, "row", "presets");
            foreach (var preset in match.deckPresets ?? Array.Empty<DeckPreset>())
                Text(callouts, $"«Колода {preset.name}»", "command-cue");
            Text(pane, $"Или скажи «Колода» и назови {DeckSize} разных типов.", "quiet", "micro", "wrap");
        }

        private string Clock(long through)
        {
            long seconds = (long)Math.Ceiling(Math.Max(0, through - (world?.tick ?? 0)) / (double)TickRate);
            return $"{seconds / 60:00}:{seconds % 60:00}";
        }

        private static string DamageName(string type) => type switch
        {
            "Fire" => "огонь",
            "Cold" => "холод",
            "Explosion" => "взрыв",
            "Bullet" => "пули",
            "Impact" => "удар",
            _ => type
        };

        private static string StateName(string key) => key switch
        {
            "Frozen" => "Заморожен",
            "Burning" => "Горит",
            "Rooted" => "Оцепенел",
            "Stunned" => "Оглушён",
            _ => key
        };

        private static string DisplayAction(string key) => key switch
        {
            "Build" => "Построить",
            "Produce" => "Произвести пехоту",
            "Move" => "Переместиться",
            "Hold" => "Держать сектор",
            "Fire" or "Attack" or "attack" => "Открыть огонь",
            "Crush" or "crush" => "Таран",
            "bombard" or "artillery" or "thunder" or "ArtilleryShot" => "Артиллерийский залп",
            "freeze_pulse" or "cryo" or "frost" or "CryoPulse" => "Криоимпульс",
            "pull_group" or "pull" or "vortex" or "GravityPull" => "Стянуть группу",
            "flame_burst" or "flame" or "spark" or "FlameBurst" => "Огненная струя",
            "Return" or "Resume" => "Вернуться к программе",
            null => "—",
            _ => key
        };

        private static string EventName(string key) => key switch
        {
            "EnemyGroupInRange" or "EnemyGroup" or "EnemyGroupEntered" or "GroupInRange" => "Группа в зоне",
            "GroupPulled" => "Группа стянута",
            "TargetsFrozen" => "Цели заморожены",
            "CryoPulseExecuted" => "Криоимпульс выполнен",
            "ShotFired" => "Выполнен выстрел",
            "TargetKilled" => "Цель уничтожена",
            "CooldownReady" => "Способность готова",
            "HpBelowThreshold" => "Мало HP",
            "Damaged" => "Получен урон",
            "SupportDestroyed" => "Опора разрушена",
            "BurstStarted" => "Огненная атака",
            "BurningApplied" => "Цели горят",
            "Arrived" => "Достигнут сектор",
            "UnitProduced" => "Юнит выпущен",
            "ProductionStarted" => "Производство начато",
            "QueueEmpty" => "Очередь пуста",
            "CrushStarted" => "Таран начался",
            "EnemyCrushed" => "Враг раздавлен",
            "CrushBlocked" => "Таран заблокирован",
            _ => key
        };
    }
}
