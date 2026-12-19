using System;
using System.Linq;
using Genesis.Contracts;
using UnityEngine;
using UnityEngine.UIElements;

namespace Genesis.Client
{
    internal sealed partial class MissionControl
    {
        private VisualElement towerTooltip, towerNameEditor;
        private Label towerTooltipTitle, towerTooltipStatus, towerCardSubtitle, towerTactic;
        private Button towerOrderButton, towerNameMic, towerNameSend, towerRenameButton;
        private TextField towerNameField;
        private EntityView towerTooltipUnit;
        private int inspectedEntity, renamingTower;
        private string originalTowerName;

        private void SetupTowerInspection()
        {
            towerTooltip = Add(mapView, "tower-tooltip");
            towerTooltip.pickingMode = PickingMode.Ignore;
            towerTooltipTitle = Text(towerTooltip, "", "strong", "wrap");
            towerTooltipStatus = Text(towerTooltip, "", "micro", "wrap");
            Visible(towerTooltip, false);
            board.InspectTowers(IsOwnTower, CanInspectTower, ShowTowerHover, id =>
            {
                if (selectedEntity != id)
                    SelectEntity(id, focus: false);
            });
        }

        private bool IsOwnTower(EntityView unit) =>
            !spectator && unit is { hp: > 0, range: > 0 } && Owned(unit) && Card(unit.typeId) is { mobile: false };

        private bool CanInspectTower() => CanCommand && (modal == null || modal.resolvedStyle.display == DisplayStyle.None);

        private void ShowTowerHover(EntityView unit, Vector2 pointer)
        {
            if (unit == null)
            {
                towerTooltipUnit = null;
                Visible(towerTooltip, false);
                return;
            }

            if (!ReferenceEquals(towerTooltipUnit, unit))
            {
                towerTooltipUnit = unit;
                var type = TypeName(unit.typeId);
                towerTooltipTitle.text = string.IsNullOrWhiteSpace(unit.callsign) ? type : $"{unit.callsign} / {type}";
                string states = TowerStates(unit);
                towerTooltipStatus.text = $"{unit.sector}   {unit.hp} / {unit.maxHp} HP\n" +
                    $"Радиус {unit.range.ToString("0.#", Russian)} м   {TowerReadiness(unit)}\n{TowerTarget(unit)}" +
                    (states.Length > 0 ? $"\n{states}" : "");
            }

            bool fits = PositionTowerTooltip(pointer);
            Visible(towerTooltip, fits);
        }

        private bool PositionTowerTooltip(Vector2 pointer)
        {
            var mapBounds = mapView.worldBound;
            float width = towerTooltip.layout.width > 0 ? towerTooltip.layout.width : 220f;
            float height = towerTooltip.layout.height > 0 ? towerTooltip.layout.height : 108f;
            const float inset = 8f;
            const float gap = 14f;
            if (mapBounds.width < width + inset * 2 || mapBounds.height < height + inset * 2)
                return false;

            for (int corner = 0; corner < 4; corner++)
            {
                float x = corner % 2 == 0 ? pointer.x + gap : pointer.x - width - gap;
                float y = corner < 2 ? pointer.y - height - gap : pointer.y + gap;
                var placement = new Rect(
                    Mathf.Clamp(x, mapBounds.xMin + inset, mapBounds.xMax - width - inset),
                    Mathf.Clamp(y, mapBounds.yMin + inset, mapBounds.yMax - height - inset),
                    width, height);
                if (placement.Contains(pointer) || TowerTooltipOverlapsHud(placement))
                    continue;

                var local = mapView.WorldToLocal(placement.position);
                towerTooltip.style.left = local.x;
                towerTooltip.style.top = local.y;
                return true;
            }
            return false;
        }

        private bool TowerTooltipOverlapsHud(Rect placement)
        {
            foreach (var child in root.Children())
            {
                if (child == mapView || child == modalHost || child.resolvedStyle.display == DisplayStyle.None)
                    continue;
                if (child.worldBound.Overlaps(placement))
                    return true;
            }
            return false;
        }

        private string TowerReadiness(EntityView unit) => unit.lifeState switch
        {
            "Constructing" => $"Строится {Clock(unit.builtAtTick)}",
            "AwaitingCallsign" => "Нужен позывной",
            "Active" => unit.readyAtTick > world.tick ? $"Перезарядка {Clock(unit.readyAtTick)}" : "Готов",
            _ => unit.lifeState ?? "—"
        };

        private string TowerTarget(EntityView unit) => unit.targetId > 0 ? $"Цель {EntityName(unit.targetId)}" : "Цель не захвачена";

        private string TowerStates(EntityView unit) => string.Join(", ", (unit.statuses ?? Array.Empty<StatusView>())
            .Where(status => status.endsAtTick > world.tick)
            .Select(status => $"{StateName(status.kind)} {Clock(status.endsAtTick)}"));

        private void ResetTowerCard(int entityId)
        {
            if (renamingTower != entityId)
                CloseTowerRename();
            towerOrderButton = towerRenameButton = towerNameMic = towerNameSend = null;
            towerNameEditor = null;
            towerNameField = null;
            towerTactic = null;
        }

        private void AddTowerControls(VisualElement parent, EntityView unit)
        {
            int id = unit.id;
            towerTactic = Text(parent, "", "cyan", "wrap", "micro");
            var actions = Add(parent, "row", "tower-actions");
            towerOrderButton = TowerButton(actions, "Приказ голосом", () =>
            {
                if (CanInspectTower() && IsOwnTower(Entity(id)))
                    ToggleTowerOrderMic(id);
            });
            TowerButton(actions, "Тактика", () =>
            {
                if (!CanInspectTower() || !IsOwnTower(Entity(id)))
                    return;
                CancelScopedRecording(TowerNameScope);
                CancelScopedRecording(TowerOrderScope);
                ShowPrograms(id, null);
            });
            towerRenameButton = TowerButton(actions, "Переименовать", () =>
            {
                if (renamingTower == id)
                    CloseTowerRename();
                else if (CanInspectTower() && IsOwnTower(Entity(id)))
                    OpenTowerRename(Entity(id));
                RefreshTowerInspection(Entity(id));
            });

            towerNameEditor = Add(parent, "tower-rename");
            towerNameField = new TextField("Позывной")
            {
                maxLength = 128,
                selectAllOnFocus = true,
                tooltip = "От 2 до 24 видимых символов"
            };
            towerNameField.RegisterValueChangedCallback(_ => RefreshTowerInspection(Entity(id)));
            towerNameField.RegisterCallback<KeyDownEvent>(evt =>
            {
                if (evt.keyCode is not (KeyCode.Return or KeyCode.KeypadEnter))
                    return;
                evt.StopImmediatePropagation();
                SendTowerName(id);
            }, TrickleDown.TrickleDown);
            towerNameEditor.Add(towerNameField);
            var choices = Add(towerNameEditor, "row", "tower-actions");
            towerNameSend = TowerButton(choices, "Отправить", () => SendTowerName(id));
            towerNameMic = TowerButton(choices, "Микрофон", () =>
            {
                if (renamingTower == id && CanInspectTower() && IsOwnTower(Entity(id)))
                    ToggleTowerNameMic(id);
            });
            Visible(towerNameEditor, renamingTower == id);
        }

        private static Button TowerButton(VisualElement parent, string label, Action action)
        {
            var button = new Button(action) { text = label };
            button.AddToClassList("tower-button");
            parent.Add(button);
            return button;
        }

        private void OpenTowerRename(EntityView unit)
        {
            renamingTower = unit.id;
            originalTowerName = unit.callsign;
            towerNameField.SetValueWithoutNotify(unit.callsign ?? "");
            Visible(towerNameEditor, true);
            towerNameField.Focus();
        }

        private void CloseTowerRename()
        {
            if (renamingTower == 0)
                return;
            renamingTower = 0;
            originalTowerName = null;
            CancelScopedRecording(TowerNameScope);
            if (towerNameEditor != null)
                Visible(towerNameEditor, false);
        }

        private void SendTowerName(int id)
        {
            if (renamingTower != id || !CanInspectTower() || !IsOwnTower(Entity(id)) ||
                IsScopedRecording(TowerNameScope, id) || string.IsNullOrWhiteSpace(towerNameField?.value))
                return;
            SubmitTowerName(id, towerNameField.value.Trim());
        }

        private void RefreshTowerInspection(EntityView unit)
        {
            if (!IsOwnTower(unit) || towerOrderButton == null)
                return;

            int id = unit.id;
            bool available = CanInspectTower();
            bool recordingOrder = IsScopedRecording(TowerOrderScope, id);
            towerOrderButton.text = recordingOrder ? "Отправить приказ" : "Приказ голосом";
            towerOrderButton.SetEnabled(available && unit.lifeState == "Active");
            towerRenameButton.text = renamingTower == id ? "Закрыть" :
                string.IsNullOrWhiteSpace(unit.callsign) ? "Назвать" : "Переименовать";
            towerRenameButton.SetEnabled(available);
            var tactic = (world.programs ?? Array.Empty<ProgramView>()).FirstOrDefault(program =>
                program.plan?.rules?.Any(rule => rule.entityId == id || rule.sourceEntityId == id) == true);
            towerTactic.text = tactic == null ? "Тактика не назначена" :
                $"{(string.IsNullOrWhiteSpace(tactic.plan.name) ? "Тактика" : tactic.plan.name)} / версия {tactic.plan.baseVersion}";

            if (renamingTower != id)
                return;
            if (!string.Equals(originalTowerName, unit.callsign, StringComparison.Ordinal))
            {
                CloseTowerRename();
                return;
            }
            bool recordingName = IsScopedRecording(TowerNameScope, id);
            towerNameMic.text = recordingName ? "Отправить запись" : "Микрофон";
            towerNameMic.SetEnabled(available);
            towerNameSend.SetEnabled(available && !recordingName && !string.IsNullOrWhiteSpace(towerNameField.value));
        }
    }
}
