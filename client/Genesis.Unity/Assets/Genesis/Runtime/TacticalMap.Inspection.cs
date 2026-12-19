using System;
using Genesis.Contracts;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

namespace Genesis.Client
{
    internal sealed partial class TacticalMap
    {
        private Func<EntityView, bool> inspectableTower;
        private Func<bool> towerPointerAllowed;
        private Action<EntityView, Vector2> towerHovered;
        private Action<int> towerClicked;
        private int hoveredTowerId;
        private bool pointerLeftMap;

        public void InspectTowers(Func<EntityView, bool> inspectable, Func<bool> allowed,
            Action<EntityView, Vector2> hover, Action<int> click)
        {
            inspectableTower = inspectable;
            towerPointerAllowed = allowed;
            towerHovered = hover;
            towerClicked = click;
            viewport.RegisterCallback<PointerDownEvent>(ClickTower);
            viewport.RegisterCallback<PointerEnterEvent>(EnterTowerMap);
            viewport.RegisterCallback<PointerLeaveEvent>(LeaveTowerMap);
        }

        private bool CanInspectTowerOnMap() => towerPointerAllowed?.Invoke() ?? true;

        private Actor UpdateTowerPointer(float scale)
        {
            if (inspectableTower == null || pointerLeftMap || !CanInspectTowerOnMap() || !Application.isFocused ||
                Mouse.current == null)
            {
                ClearTowerHover();
                return null;
            }

            var screen = Mouse.current.position.ReadValue();
            var position = new Vector2(screen.x / scale, (Screen.height - screen.y) / scale);
            var hit = TowerAt(position, screen);
            if (hit == null)
            {
                ClearTowerHover();
                return null;
            }

            hoveredTowerId = hit.entity.id;
            towerHovered?.Invoke(hit.entity, position);
            return hit;
        }

        private void EnterTowerMap(PointerEnterEvent evt)
        {
            if (evt.pointerId == PointerId.mousePointerId && evt.target == viewport)
                pointerLeftMap = false;
        }

        private void LeaveTowerMap(PointerLeaveEvent evt)
        {
            if (evt.pointerId != PointerId.mousePointerId || evt.target != viewport)
                return;
            pointerLeftMap = true;
            ClearTowerHover();
        }

        private void ClickTower(PointerDownEvent evt)
        {
            if (evt.button != 0 || evt.pointerId != PointerId.mousePointerId || !CanInspectTowerOnMap() ||
                viewport.panel == null || !camera)
                return;

            float scale = Screen.width / viewport.panel.visualTree.layout.width;
            if (!float.IsFinite(scale) || scale <= 0)
                return;
            Vector2 position = evt.position;
            var hit = TowerAt(position, new Vector2(position.x * scale, Screen.height - position.y * scale));
            if (hit == null)
                return;
            evt.StopPropagation();
            towerClicked?.Invoke(hit.entity.id);
        }

        private Actor TowerAt(Vector2 panelPosition, Vector2 screen)
        {
            if (inspectableTower == null || !camera.pixelRect.Contains(screen) ||
                viewport.panel?.Pick(panelPosition) != viewport)
                return null;

            var ray = camera.ScreenPointToRay(screen);
            float nearest = float.PositiveInfinity;
            Actor hit = null;
            foreach (var actor in actors.Values)
            {
                var entity = actor.entity;
                float height = Mathf.Max(0.50f, actor.labelHeight - 0.18f);
                var bounds = new Bounds(actor.root.position + Vector3.up * (height * 0.5f),
                    new Vector3(entity.width, height, entity.depth));
                if (!bounds.IntersectRay(ray, out float distance) || distance >= nearest)
                    continue;
                nearest = distance;
                hit = actor;
            }
            return hit != null && inspectableTower(hit.entity) ? hit : null;
        }

        private void ClearTowerHover(int id = 0)
        {
            if (hoveredTowerId == 0 || (id != 0 && hoveredTowerId != id))
                return;
            hoveredTowerId = 0;
            towerHovered?.Invoke(null, default);
        }

        private void DisposeTowerPointer()
        {
            viewport.UnregisterCallback<PointerDownEvent>(ClickTower);
            viewport.UnregisterCallback<PointerEnterEvent>(EnterTowerMap);
            viewport.UnregisterCallback<PointerLeaveEvent>(LeaveTowerMap);
            ClearTowerHover();
        }
    }
}
