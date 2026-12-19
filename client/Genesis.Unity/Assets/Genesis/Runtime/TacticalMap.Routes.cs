using System;
using System.Collections.Generic;
using System.Linq;
using Genesis.Contracts;
using UnityEngine;

namespace Genesis.Client
{
    internal sealed partial class TacticalMap
    {
        private const float ChevronSpacing = 3.4f;
        private static readonly Color RouteColor = new Color32(250, 224, 180, 104);
        private readonly List<(Vector3[] points, float[] lengths, Transform[] marks)> routeTrails = new();
        private EnemyRoute[] shownRoutes = Array.Empty<EnemyRoute>();
        private Transform routeLayer;
        private Mesh routeChevron;

        public void ShowEnemyRoutes(EnemyRoute[] routes)
        {
            routes ??= Array.Empty<EnemyRoute>();
            if (SameRoutes(routes))
                return;

            shownRoutes = routes;
            routeTrails.Clear();
            if (routeLayer)
            {
                routeLayer.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(routeLayer.gameObject);
                routeLayer = null;
            }

            foreach (var route in routes)
            {
                if (route?.points is not { Length: > 1 } waypoints)
                    continue;

                var points = waypoints.Select(p => Point(p.x, p.z, p.height * Elevation + 0.16f)).ToArray();
                var lengths = new float[points.Length];
                for (int i = 1; i < points.Length; i++)
                    lengths[i] = lengths[i - 1] + Vector3.Distance(points[i - 1], points[i]);

                if (!routeLayer)
                    routeLayer = Section("Маршруты противника", effects);
                if (!routeChevron)
                    routeChevron = MakeRouteChevron();

                var marks = new Transform[Mathf.CeilToInt(lengths[lengths.Length - 1] / ChevronSpacing)];
                for (int i = 0; i < marks.Length; i++)
                    marks[i] = MeshPart(routeChevron, routeLayer, Vector3.zero, Vector3.one, RouteColor, 0, 0.62f).transform;
                routeTrails.Add((points, lengths, marks));
            }
        }

        private bool SameRoutes(EnemyRoute[] routes)
        {
            if (routes.Length != shownRoutes.Length)
                return false;

            for (int i = 0; i < routes.Length; i++)
            {
                var next = routes[i]?.points ?? Array.Empty<EnemyRoutePoint>();
                var shown = shownRoutes[i]?.points ?? Array.Empty<EnemyRoutePoint>();
                if (!next.SequenceEqual(shown))
                    return false;
            }
            return true;
        }

        private void RenderEnemyRoutes()
        {
            float offset = Mathf.Repeat(elapsed * 1.28f, ChevronSpacing);
            foreach (var (points, lengths, marks) in routeTrails)
            {
                float end = lengths[lengths.Length - 1];
                int segment = 0;
                for (int i = 0; i < marks.Length; i++)
                {
                    var mark = marks[i];
                    float distance = offset + i * ChevronSpacing;
                    bool visible = distance < end;
                    if (mark.gameObject.activeSelf != visible)
                        mark.gameObject.SetActive(visible);
                    if (!visible)
                        break;

                    while (distance >= lengths[segment + 1])
                        segment++;
                    var start = points[segment];
                    var finish = points[segment + 1];
                    float fraction = Mathf.InverseLerp(lengths[segment], lengths[segment + 1], distance);
                    mark.SetPositionAndRotation(Vector3.Lerp(start, finish, fraction), Quaternion.LookRotation(finish - start));
                    float scale = Mathf.SmoothStep(0, 1, Mathf.Clamp01(Mathf.Min(distance, end - distance) / 0.9f));
                    mark.localScale = new Vector3(scale, 1, scale);
                }
            }
        }

        private static Mesh MakeRouteChevron()
        {
            var mesh = new Mesh
            {
                name = "Стрелка маршрута",
                vertices = new Vector3[]
                {
                    new(-0.35f, 0, -0.21f), new(0, 0, 0.25f), new(0.35f, 0, -0.21f),
                    new(0.35f, 0, -0.36f), new(0, 0, 0.06f), new(-0.35f, 0, -0.36f)
                },
                triangles = new[] { 0, 1, 4, 0, 4, 5, 1, 2, 3, 1, 3, 4 }
            };
            mesh.RecalculateNormals();
            return mesh;
        }
    }
}
