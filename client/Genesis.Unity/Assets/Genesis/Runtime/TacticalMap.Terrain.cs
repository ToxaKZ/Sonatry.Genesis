using System.Collections.Generic;
using UnityEngine;

namespace Genesis.Client
{
    internal sealed partial class TacticalMap
    {
        private void DrawSurroundingTerrain(Color plateau, bool rift)
        {
            var xs = GroundSamples(Width);
            var zs = GroundSamples(Depth);
            var vertices = new List<Vector3>(xs.Count * zs.Count);
            var triangles = new List<int>((xs.Count - 1) * (zs.Count - 1) * 6);

            foreach (float z in zs)
            foreach (float x in xs)
                vertices.Add(Point(x, z, ExteriorHeight(x, z, rift)));

            for (int z = 0; z < zs.Count - 1; z++)
            for (int x = 0; x < xs.Count - 1; x++)
            {
                if (xs[x] >= 0 && xs[x + 1] <= Width && zs[z] >= 0 && zs[z + 1] <= Depth)
                    continue;

                int a = z * xs.Count + x;
                int b = a + 1;
                int c = a + xs.Count;
                int d = c + 1;
                if (((x + z) & 1) == 0)
                {
                    Triangle(triangles, a, b, c);
                    Triangle(triangles, b, d, c);
                }
                else
                {
                    Triangle(triangles, a, b, d);
                    Triangle(triangles, a, d, c);
                }
            }

            var ravineColor = rift ? new Color32(61, 61, 83, 255) : new Color32(87, 68, 65, 255);
            SurfaceMesh("Окрестности колонии", vertices, triangles, ravineColor, ExteriorRock);
            DrawScree(plateau, ravineColor, rift);
        }

        private static List<float> GroundSamples(float length)
        {
            const float spacing = 1.8f;
            const int margin = 31;
            int interior = Mathf.CeilToInt(length / spacing);
            var positions = new List<float>(margin * 2 + 1 + interior);
            for (int i = margin; i > 0; i--)
                positions.Add(-i * spacing);
            for (int i = 0; i <= interior; i++)
                positions.Add(i == interior ? length : i * length / interior);
            for (int i = 1; i <= margin; i++)
                positions.Add(length + i * spacing);
            return positions;
        }

        private float ExteriorHeight(float x, float z, bool rift)
        {
            float dx = Mathf.Max(0, Mathf.Max(-x, x - Width));
            float dz = Mathf.Max(0, Mathf.Max(-z, z - Depth));
            float distance = Mathf.Sqrt(dx * dx + dz * dz);
            float shelf = Mathf.SmoothStep(0, 1, distance / 9);
            float hills = Mathf.PerlinNoise(x * 0.052f + 17, z * 0.039f + 28);
            float chips = Mathf.PerlinNoise(x * 0.26f + 31, z * 0.31f + 7);
            float warp = Mathf.PerlinNoise(x * 0.085f + 19, z * 0.099f + 46) - 0.5f;
            float channel = Mathf.Abs(Mathf.Sin(x * 0.19f + z * 0.086f + warp * 2.7f));
            float ravine = 1 - Mathf.SmoothStep(0, 1, channel / (rift ? 0.66f : 0.49f));
            float gulch = ravine * (rift ? 5.8f : 4.1f);

            return -3.29f + (chips - 0.5f) * 0.22f
                + shelf * ((hills - 0.67f) * 4.5f + (chips - 0.5f) * 1.27f - gulch);
        }

        private void DrawScree(Color plateau, Color rock, bool rift)
        {
            var random = new System.Random(rift ? 1151 : 975);
            for (int cluster = 0; cluster < 25; cluster++)
            {
                int edge = cluster % 4;
                float along = 2 + (float)random.NextDouble() * (edge < 2 ? Depth - 4 : Width - 4);
                float outwards = 3.8f + (float)random.NextDouble() * 16;
                float x = edge == 0 ? -outwards : edge == 1 ? Width + outwards : along;
                float z = edge == 2 ? -outwards : edge == 3 ? Depth + outwards : along;
                for (int i = 0; i < 3; i++)
                {
                    float size = 0.45f + (float)random.NextDouble() * 1.9f / (i + 1);
                    float gx = x + ((float)random.NextDouble() - 0.5f) * 2.8f;
                    float gz = z + ((float)random.NextDouble() - 0.5f) * 2.8f;
                    float ground = ExteriorHeight(gx, gz, rift);
                    Color tint = Color.Lerp(rock, plateau, 0.09f + (float)random.NextDouble() * 0.24f);
                    var stone = Gem(terrain, Point(gx, gz, ground + size * 0.16f),
                        new Vector3(size * 1.66f, size * 0.77f, size * 1.12f), tint, ExteriorRock);
                    stone.transform.localRotation = Quaternion.Euler(14, (float)random.NextDouble() * 360, -19);
                }
            }
        }

        private void DrawCliff(float x, float z, float width, float depth, float top, float bottom, Color color)
        {
            if (top - bottom < 0.07f)
                return;

            var corners = new[] { new Vector2(x, z), new Vector2(x + width, z),
                new Vector2(x + width, z + depth), new Vector2(x, z + depth) };
            var vertices = new List<Vector3>();
            var triangles = new List<int>();
            float height = top - bottom;

            for (int side = 0; side < corners.Length; side++)
            {
                var from = corners[side];
                var to = corners[(side + 1) % corners.Length];
                var tangent = (to - from).normalized;
                var normal = new Vector2(tangent.y, -tangent.x);
                int panels = Mathf.CeilToInt(Vector2.Distance(from, to) / 1.1f);

                Vector3 Stratum(int panel, int layer)
                {
                    var point = Vector2.Lerp(from, to, panel / (float)panels);
                    float shape = Mathf.PerlinNoise(15 + point.x * 0.81f, 36 + point.y * 0.63f);
                    float grit = Mathf.PerlinNoise(41 + point.x * 2.13f, 7 + point.y * 1.62f);
                    float heightOffset = 0;
                    float ledge = 0;
                    switch (layer)
                    {
                        case 1:
                            heightOffset = -(0.19f + shape * 0.09f) * height;
                            ledge = (grit - 0.73f) * 0.36f;
                            break;
                        case 2:
                            heightOffset = -(0.60f + grit * 0.15f) * height;
                            ledge = (shape - 0.35f) * 0.48f;
                            break;
                        case 3:
                            heightOffset = -height;
                            ledge = (shape + 0.12f) * Mathf.Min(1.1f, height * 0.19f);
                            break;
                    }
                    if (panel == 0 || panel == panels)
                        ledge = 0;
                    point += normal * ledge;
                    return Point(point.x, point.y, top + heightOffset);
                }

                for (int n = 0; n < panels; n++)
                for (int layer = 0; layer < 3; layer++)
                {
                    int first = vertices.Count;
                    vertices.Add(Stratum(n, layer));
                    vertices.Add(Stratum(n + 1, layer));
                    vertices.Add(Stratum(n, layer + 1));
                    vertices.Add(Stratum(n + 1, layer + 1));
                    Triangle(triangles, first, first + 2, first + 1);
                    Triangle(triangles, first + 1, first + 2, first + 3);
                }
            }

            SurfaceMesh("Слои скалы", vertices, triangles, color, Rock);
        }

        private void DrawPerimeterLights(Color stone, bool rift)
        {
            Color paint = rift ? new Color32(185, 169, 206, 255) : new Color32(197, 148, 101, 255);
            Color frame = Color.Lerp(Basalt, stone, 0.32f);
            for (int x = 0; x <= map.columns; x++)
            for (int side = 0; side < 2; side++)
            {
                float along = x * map.sectorSize;
                float z = side == 0 ? -0.35f : Depth + 0.35f;
                var position = Point(along, z, -0.10f);
                Prism(terrain, position, new Vector3(0.71f, 0.23f, 0.60f), frame, WeatheredMetal);
                Box(terrain, position + Vector3.up * 0.13f, new Vector3(0.39f, 0.024f, 0.13f), paint, 0, 0.58f);
            }
        }

        private static void Triangle(List<int> buffer, int a, int b, int c)
        {
            buffer.Add(a);
            buffer.Add(b);
            buffer.Add(c);
        }

        private void SurfaceMesh(string name, List<Vector3> vertices, List<int> triangles, Color color, float surface)
        {
            var mesh = new Mesh { name = name };
            mesh.SetVertices(vertices);
            mesh.SetTriangles(triangles, 0);
            mesh.RecalculateNormals();
            landscapeMeshes.Add(mesh);
            MeshPart(mesh, terrain, Vector3.zero, Vector3.one, color, surface, 0);
        }

        private void ReleaseLandscapeMeshes()
        {
            foreach (var mesh in landscapeMeshes)
                UnityEngine.Object.Destroy(mesh);
            landscapeMeshes.Clear();
        }
    }
}
