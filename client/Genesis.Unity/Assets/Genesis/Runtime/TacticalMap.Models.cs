using System;
using System.Collections.Generic;
using Genesis.Contracts;
using UnityEngine;

namespace Genesis.Client
{
    internal sealed partial class TacticalMap
    {
        private static readonly Color Graphite = new Color32(47, 46, 49, 255);
        private static readonly Color Gunmetal = new Color32(74, 80, 80, 255);
        private static readonly Color Bronze = new Color32(139, 100, 78, 255);
        private static readonly Color BronzeEdge = new Color32(183, 132, 97, 255);
        private static readonly Color SandPlate = new Color32(195, 170, 140, 255);
        private static readonly Color DarkSand = new Color32(139, 123, 106, 255);
        private static readonly Color ColonySlate = new Color32(90, 108, 108, 255);
        private static readonly Color MossArmor = new Color32(113, 117, 86, 255);
        private static readonly Color CoolSteel = new Color32(132, 160, 170, 255);
        private static readonly Color IceGlass = new Color32(99, 181, 207, 255);
        private static readonly Color WarmVisor = new Color32(245, 161, 66, 255);
        private static readonly Color VioletGlass = new Color32(121, 66, 173, 255);

        private readonly Dictionary<(string type, float width, float depth), FriendlyModel> friendlyModels = new();
        private Mesh modelCylinder, modelRing, modelMuzzle, modelDish, modelHelmet, modelProng, modelProngLight;

        private sealed class FriendlyModel
        {
            public float labelHeight;
            public Vector3 scale;
            public readonly List<(Mesh mesh, Color color, float glow, float surface)> parts = new();
        }

        // The recipes use footprint fractions horizontally and board units vertically.
        // Colored, emissive, and weathered pieces are batched once per model and shared by its instances.
        private sealed class ModelDraft
        {
            private readonly TacticalMap map;
            private readonly float w, d;
            private readonly Dictionary<(Color color, float glow, float surface), List<CombineInstance>> pieces = new();
            public float labelHeight = 2.1f;

            public ModelDraft(TacticalMap map, float width, float depth)
            {
                this.map = map;
                w = width;
                d = depth;
            }

            public void Armor(float x, float y, float z, float width, float height, float depth, Color color,
                float pitch = 0, float yaw = 0, float roll = 0) =>
                Shape(map.bevel, x, y, z, width, height, depth, color, 0, WeatheredMetal, pitch, yaw, roll);

            public void Light(float x, float y, float z, float width, float height, float depth, Color color,
                float pitch = 0, float yaw = 0, float roll = 0) =>
                Shape(map.bevel, x, y, z, width, height, depth, color, 0.94f, 0, pitch, yaw, roll);

            public void Round(float x, float y, float z, float width, float height, float depth, Color color,
                float pitch = 0, float yaw = 0, float roll = 0, float glow = 0) =>
                Shape(map.modelCylinder, x, y, z, width, height, depth, color, glow,
                    glow > 0 ? 0 : WeatheredMetal, pitch, yaw, roll);

            public void Ring(float x, float y, float z, float width, float height, float depth, Color color,
                float glow = 0, float pitch = 0) =>
                Shape(map.modelRing, x, y, z, width, height, depth, color, glow,
                    glow > 0 ? 0 : WeatheredMetal, pitch, 0, 0);

            public void Dish(float x, float y, float z, float width, float height, float depth, Color color) =>
                Shape(map.modelDish, x, y, z, width, height, depth, color, 0.26f, WeatheredMetal, 54, 0, -14);

            public void Helmet(float x, float y, float z, float width, float height, float depth, Color color) =>
                Shape(map.modelHelmet, x, y, z, width, height, depth, color, 0, WeatheredMetal, 0, 0, 0);

            public void Prong(float angle, float height, Color color, Color light)
            {
                Shape(map.modelProng, 0, 0.06f, 0, 1, height, 1, color, 0, WeatheredMetal, 0, angle, 0);
                Shape(map.modelProngLight, 0, 0.06f, 0, 1, height, 1, light, 0.98f, 0, 0, angle, 0);
            }

            public void Pipe(float x, float y, float z, float endX, float endY, float endZ, float diameter,
                Color color, bool hollow = false)
            {
                var from = new Vector3(x * w, y, z * d);
                var to = new Vector3(endX * w, endY, endZ * d);
                var direction = to - from;
                float scale = diameter * w;
                Add(hollow ? map.modelMuzzle : map.modelCylinder, (from + to) * 0.5f,
                    Quaternion.FromToRotation(Vector3.up, direction), new Vector3(scale, direction.magnitude, scale),
                    color, 0, WeatheredMetal);
            }

            private void Shape(Mesh mesh, float x, float y, float z, float width, float height, float depth,
                Color color, float glow, float surface, float pitch, float yaw, float roll) =>
                Add(mesh, new Vector3(x * w, y, z * d), Quaternion.Euler(pitch, yaw, roll),
                    new Vector3(width * w, height, depth * d), color, glow, surface);

            private void Add(Mesh mesh, Vector3 position, Quaternion rotation, Vector3 size,
                Color color, float glow, float surface)
            {
                var style = (color, glow, surface);
                if (!pieces.TryGetValue(style, out var group))
                {
                    group = new List<CombineInstance>();
                    pieces.Add(style, group);
                }
                group.Add(new CombineInstance { mesh = mesh, transform = Matrix4x4.TRS(position, rotation, size) });
            }

            public FriendlyModel Finish(string id)
            {
                var model = new FriendlyModel { labelHeight = labelHeight };
                var extent = Vector3.zero;
                foreach (var group in pieces)
                {
                    var mesh = new Mesh { name = $"{id} / броня" };
                    mesh.CombineMeshes(group.Value.ToArray(), true, true);
                    mesh.RecalculateBounds();
                    extent = Vector3.Max(extent, Vector3.Max(-mesh.bounds.min, mesh.bounds.max));
                    mesh.UploadMeshData(true);
                    model.parts.Add((mesh, group.Key.color, group.Key.glow, group.Key.surface));
                }
                model.scale = new Vector3(w / Mathf.Max(w, extent.x * 2), 1, d / Mathf.Max(d, extent.z * 2));
                return model;
            }
        }

        private void BuildFriendlyModel(Actor actor, EntityView entity, float w, float d, Color accent)
        {
            var key = (entity.typeId, w, d);
            if (!friendlyModels.TryGetValue(key, out var model))
            {
                CreateModelMeshes();
                var draft = new ModelDraft(this, w, d);
                switch (entity.typeId)
                {
                    case "thunder": ModelThunder(draft, accent); break;
                    case "frost": ModelFrost(draft, accent); break;
                    case "vortex": ModelVortex(draft, accent); break;
                    case "spark": ModelSpark(draft, WarmVisor); break;
                    case "bastion": ModelBastion(draft, accent); break;
                    case "barracks": ModelBarracks(draft, Selected); break;
                    case "infantry": ModelInfantry(draft, Selected); break;
                    case "tank": ModelTank(draft, Selected); break;
                    default: MachineFoot(draft, accent); break;
                }
                model = draft.Finish(entity.typeId);
                friendlyModels.Add(key, model);
            }

            actor.labelHeight = model.labelHeight;
            var body = Section("Модель", actor.root);
            body.localRotation = Quaternion.Euler(0, 180, 0);
            body.localScale = model.scale;
            foreach (var part in model.parts)
            {
                var instance = MeshPart(part.mesh, body, Vector3.zero, Vector3.one, part.color, part.surface, part.glow);
                actor.parts.Add((instance.GetComponent<Renderer>(), part.color, part.glow, part.surface));
            }
        }

        private static void MachineFoot(ModelDraft m, Color trim)
        {
            m.Armor(0, 0.102f, 0, 0.96f, 0.20f, 0.96f, Graphite);
            m.Armor(0, 0.235f, 0, 0.90f, 0.25f, 0.88f, ColonySlate);
            for (int side = -1; side <= 1; side += 2)
            {
                m.Armor(side * 0.35f, 0.23f, 0, 0.23f, 0.27f, 0.77f, SandPlate, roll: side * 8);
                m.Armor(side * 0.27f, 0.24f, 0.39f, 0.26f, 0.21f, 0.12f, DarkSand);
            }
            m.Light(0, 0.28f, 0.435f, 0.25f, 0.071f, 0.027f, trim);
        }

        private static void ModelThunder(ModelDraft m, Color light)
        {
            MachineFoot(m, light);
            m.Round(0, 0.43f, -0.095f, 0.62f, 0.22f, 0.60f, Graphite);
            m.Armor(0, 0.60f, -0.12f, 0.69f, 0.39f, 0.57f, Bronze);
            m.Armor(0, 0.83f, -0.13f, 0.59f, 0.26f, 0.48f, BronzeEdge, pitch: 7);
            for (int side = -1; side <= 1; side += 2)
            {
                m.Armor(side * 0.29f, 0.59f, -0.13f, 0.16f, 0.44f, 0.38f, SandPlate,
                    pitch: -14, roll: side * 17);
                m.Pipe(side * 0.184f, 0.85f, -0.19f, side * 0.395f, 0.85f, -0.19f, 0.19f, Gunmetal);
                m.Pipe(side * 0.369f, 0.85f, -0.19f, side * 0.403f, 0.85f, -0.19f, 0.12f, BronzeEdge);
                for (int vent = 0; vent < 3; vent++)
                    m.Armor(side * 0.184f, 0.84f, -0.316f + vent * 0.052f, 0.079f, 0.11f, 0.024f, Graphite);
            }

            m.Armor(0, 1.04f, -0.21f, 0.49f, 0.29f, 0.40f, BronzeEdge);
            m.Armor(0, 1.15f, -0.21f, 0.34f, 0.12f, 0.31f, SandPlate);
            m.Light(0, 1.055f, -0.004f, 0.21f, 0.10f, 0.045f, light);
            m.Pipe(0, 0.98f, -0.08f, 0, 1.06f, 0.22f, 0.29f, Bronze);
            m.Pipe(0, 1.045f, 0.15f, 0, 1.125f, 0.456f, 0.20f, BronzeEdge);
            m.Pipe(0, 1.06f, 0.219f, 0, 1.076f, 0.277f, 0.25f, DarkSand);
            m.Pipe(0, 1.09f, 0.312f, 0, 1.103f, 0.36f, 0.235f, Graphite);
            m.Pipe(0, 1.112f, 0.395f, 0, 1.135f, 0.492f, 0.29f, BronzeEdge, hollow: true);
            m.Pipe(0, 1.13f, 0.467f, 0, 1.14f, 0.497f, 0.233f, Graphite, hollow: true);
            m.labelHeight = 1.55f;
        }

        private static void ModelFrost(ModelDraft m, Color light)
        {
            MachineFoot(m, light);
            m.Armor(0.08f, 0.54f, -0.143f, 0.69f, 0.44f, 0.47f, CoolSteel);
            Canister(-0.24f, -0.11f, 0.66f);
            Canister(0.12f, -0.28f, 0.80f);
            Canister(0.30f, 0.04f, 0.63f);
            m.Round(-0.12f, 0.56f, 0.262f, 0.23f, 0.39f, 0.23f, Gunmetal);
            m.Armor(-0.12f, 0.80f, 0.273f, 0.27f, 0.27f, 0.24f, Bronze);
            m.Dish(-0.12f, 0.99f, 0.250f, 0.605f, 0.65f, 0.608f, IceGlass);
            m.Pipe(-0.12f, 0.969f, 0.26f, -0.15f, 1.23f, 0.40f, 0.053f, Gunmetal);
            m.Round(-0.15f, 1.22f, 0.401f, 0.118f, 0.12f, 0.118f, light, pitch: 54, glow: 0.93f);
            m.labelHeight = 1.64f;

            void Canister(float x, float z, float height)
            {
                float baseY = 0.36f;
                m.Round(x, baseY + 0.15f, z, 0.29f, 0.13f, 0.29f, Bronze);
                m.Round(x, baseY + height * 0.48f, z, 0.26f, height, 0.26f, IceGlass, glow: 0.44f);
                m.Round(x, baseY + height - 0.03f, z, 0.288f, 0.13f, 0.288f, CoolSteel);
                m.Round(x, baseY + height + 0.07f, z, 0.142f, 0.105f, 0.142f, Gunmetal);
                m.Light(x, baseY + height * 0.50f, z + 0.133f, 0.06f, height * 0.49f, 0.018f, light);
            }
        }

        private static void ModelVortex(ModelDraft m, Color light)
        {
            MachineFoot(m, light);
            m.Round(0, 0.40f, 0, 0.83f, 0.30f, 0.83f, Bronze);
            m.Round(0, 0.535f, 0, 0.63f, 0.13f, 0.63f, Graphite);
            m.Ring(0, 0.565f, 0, 0.86f, 0.27f, 0.86f, SandPlate);
            m.Ring(0, 0.602f, 0, 0.64f, 0.080f, 0.64f, VioletGlass, 0.86f);
            m.Ring(0, 0.61f, 0, 0.465f, 0.071f, 0.465f, light, 0.99f);
            m.Ring(0, 0.588f, 0, 0.30f, 0.065f, 0.30f, VioletGlass, 0.90f);
            m.Round(0, 0.62f, 0, 0.14f, 0.027f, 0.14f, light, glow: 0.96f);
            m.Prong(180, 1.14f, SandPlate, light);
            m.Prong(59, 0.83f, DarkSand, light);
            m.Prong(301, 0.91f, SandPlate, light);
            m.labelHeight = 2.13f;
        }

        private static void ModelSpark(ModelDraft m, Color ember)
        {
            MachineFoot(m, ember);
            m.Armor(-0.045f, 0.64f, 0.078f, 0.61f, 0.53f, 0.57f, Bronze);
            m.Armor(-0.08f, 0.84f, 0.07f, 0.53f, 0.23f, 0.44f, BronzeEdge, pitch: 11);
            m.Pipe(-0.13f, 0.70f, 0.049f, -0.13f, 0.677f, 0.404f, 0.35f, Gunmetal);
            m.Pipe(-0.13f, 0.687f, 0.342f, -0.13f, 0.674f, 0.491f, 0.39f, BronzeEdge, hollow: true);
            m.Pipe(-0.13f, 0.676f, 0.459f, -0.13f, 0.668f, 0.495f, 0.29f, Graphite, hollow: true);
            m.Light(-0.13f, 0.676f, 0.457f, 0.19f, 0.16f, 0.017f, ember);
            for (int vent = 0; vent < 3; vent++)
                m.Light(-0.306f, 0.701f, 0.141f + vent * 0.066f, 0.035f, 0.13f, 0.043f, ember, roll: -13);

            Fuel(-0.24f, -0.278f, 0.68f);
            Fuel(0.25f, -0.160f, 0.82f);
            m.Pipe(0.25f, 1.24f, -0.160f, 0.25f, 1.43f, -0.159f, 0.086f, Bronze);
            m.Pipe(0.25f, 1.43f, -0.159f, 0.079f, 1.45f, -0.208f, 0.086f, Bronze);
            m.Pipe(0.079f, 1.45f, -0.208f, -0.175f, 1.42f, -0.257f, 0.083f, Bronze);
            m.Pipe(-0.175f, 1.42f, -0.257f, -0.24f, 1.15f, -0.278f, 0.083f, Bronze);
            m.labelHeight = 1.74f;

            void Fuel(float x, float z, float height)
            {
                const float foot = 0.47f;
                m.Round(x, foot + height * 0.5f, z, 0.314f, height, 0.314f, ember, glow: 0.67f);
                m.Round(x, foot + 0.065f, z, 0.35f, 0.14f, 0.35f, Bronze);
                m.Round(x, foot + height - 0.069f, z, 0.35f, 0.15f, 0.35f, Bronze);
                m.Round(x, foot + height + 0.025f, z, 0.212f, 0.09f, 0.212f, Graphite);
            }
        }

        private static void ModelBastion(ModelDraft m, Color light)
        {
            m.Armor(0, 0.15f, 0, 0.99f, 0.30f, 0.99f, Graphite);
            m.Armor(0, 0.71f, 0, 0.83f, 1.20f, 0.83f, ColonySlate);
            for (int side = -1; side <= 1; side += 2)
            for (int step = -1; step <= 1; step++)
            {
                float span = step * 0.277f;
                m.Armor(span, 0.523f, side * 0.442f, 0.17f, 0.94f, 0.108f, DarkSand, pitch: -side * 14);
                m.Armor(side * 0.442f, 0.523f, span, 0.108f, 0.94f, 0.17f, DarkSand, roll: side * 14);
            }
            m.Armor(0, Elevation - 0.171f, 0, 0.96f, 0.30f, 0.96f, SandPlate);
            for (int x = -1; x <= 1; x += 2)
            for (int z = -1; z <= 1; z += 2)
            {
                m.Armor(x * 0.23f, Elevation - 0.038f, z * 0.23f, 0.45f, 0.076f, 0.45f,
                    x == z ? DarkSand : BronzeEdge);
                m.Armor(x * 0.432f, Elevation - 0.141f, z * 0.432f, 0.127f, 0.272f, 0.127f, ColonySlate);
                m.Light(x * 0.433f, Elevation - 0.122f, z * 0.494f, 0.067f, 0.072f, 0.009f, light);
                m.Light(x * 0.494f, Elevation - 0.122f, z * 0.433f, 0.009f, 0.072f, 0.067f, light);
            }
            m.labelHeight = Elevation + 0.44f;
        }

        private static void ModelBarracks(ModelDraft m, Color light)
        {
            MachineFoot(m, light);
            m.Armor(0, 0.65f, -0.02f, 0.97f, 0.93f, 0.92f, ColonySlate);
            m.Armor(0, 1.14f, -0.025f, 0.87f, 0.29f, 0.84f, SandPlate);
            m.Armor(0, 1.30f, -0.063f, 0.62f, 0.15f, 0.66f, DarkSand);
            m.Armor(0, 0.65f, 0.462f, 0.64f, 0.87f, 0.055f, Graphite);
            m.Armor(0, 1.145f, 0.429f, 0.68f, 0.22f, 0.155f, SandPlate);
            m.Light(0, 1.008f, 0.472f, 0.48f, 0.087f, 0.033f, light);

            for (int side = -1; side <= 1; side += 2)
            {
                m.Armor(side * 0.146f, 0.61f, 0.486f, 0.278f, 0.652f, 0.019f, ColonySlate);
                m.Armor(side * 0.34f, 0.67f, 0.444f, 0.104f, 0.92f, 0.095f, SandPlate, roll: side * 11);
                m.Armor(side * 0.474f, 0.67f, -0.179f, 0.052f, 0.29f, 0.37f, Graphite);
                m.Light(side * 0.499f, 0.71f, -0.179f, 0.009f, 0.095f, 0.278f, light);
                m.Armor(side * 0.170f, 0.475f, 0.496f, 0.12f, 0.106f, 0.006f, BronzeEdge, roll: -24);
            }
            m.Armor(-0.286f, 1.39f, -0.289f, 0.20f, 0.19f, 0.17f, Gunmetal);
            m.Pipe(-0.287f, 1.40f, -0.29f, -0.274f, 1.91f, -0.31f, 0.025f, Gunmetal);
            m.Light(-0.274f, 1.92f, -0.31f, 0.034f, 0.061f, 0.034f, light);
            m.labelHeight = 2.12f;
        }

        private static void ModelInfantry(ModelDraft m, Color light)
        {
            for (int side = -1; side <= 1; side += 2)
            {
                m.Armor(side * 0.167f, 0.103f, 0.021f, 0.25f, 0.20f, 0.48f, Graphite);
                m.Armor(side * 0.157f, 0.31f, -0.026f, 0.223f, 0.39f, 0.31f, MossArmor, roll: side * 5);
                m.Armor(side * 0.169f, 0.29f, 0.127f, 0.228f, 0.21f, 0.13f, SandPlate);
                m.Armor(side * 0.293f, 0.89f, 0.010f, 0.206f, 0.26f, 0.33f, SandPlate, roll: side * 17);
                m.Armor(side * 0.288f, 0.705f, 0.124f, 0.165f, 0.197f, 0.28f, ColonySlate, pitch: -23);
            }
            m.Armor(0, 0.55f, -0.035f, 0.52f, 0.22f, 0.45f, Graphite);
            m.Armor(0, 0.82f, 0.022f, 0.603f, 0.47f, 0.514f, MossArmor);
            m.Armor(0, 0.86f, 0.175f, 0.417f, 0.29f, 0.24f, SandPlate);
            m.Armor(0, 0.859f, -0.263f, 0.443f, 0.483f, 0.23f, Gunmetal);
            m.Light(-0.202f, 0.908f, -0.311f, 0.079f, 0.23f, 0.084f, light);
            m.Helmet(0, 1.233f, 0.024f, 0.46f, 0.445f, 0.444f, SandPlate);
            m.Armor(0, 1.248f, 0.22f, 0.36f, 0.151f, 0.101f, Graphite);
            m.Light(0, 1.247f, 0.273f, 0.25f, 0.093f, 0.024f, WarmVisor);
            m.Armor(0.247f, 0.767f, 0.273f, 0.19f, 0.137f, 0.433f, Gunmetal, yaw: -11);
            m.Light(0.196f, 0.782f, 0.436f, 0.092f, 0.072f, 0.064f, light, yaw: -11);
            m.labelHeight = 1.77f;
        }

        private static void ModelTank(ModelDraft m, Color light)
        {
            for (int side = -1; side <= 1; side += 2)
            {
                m.Armor(side * 0.35f, 0.33f, 0, 0.292f, 0.61f, 0.98f, Graphite);
                for (int step = -3; step <= 3; step++)
                {
                    float z = 0.123f * step;
                    m.Armor(side * 0.35f, 0.628f, z, 0.31f, 0.095f, 0.088f, Gunmetal);
                    m.Armor(side * 0.49f, 0.235f, z, 0.020f, 0.238f, 0.089f, Gunmetal);
                }
                for (int roller = -1; roller <= 1; roller++)
                {
                    float z = 0.28f * roller;
                    m.Pipe(side * 0.419f, 0.33f, z, side * 0.498f, 0.33f, z, 0.23f, DarkSand);
                    m.Pipe(side * 0.48f, 0.33f, z, side * 0.50f, 0.33f, z, 0.116f, Graphite);
                }
                m.Armor(side * 0.389f, 0.468f, 0, 0.215f, 0.26f, 0.77f, MossArmor);
                m.Armor(side * 0.495f, 0.489f, 0.153f, 0.014f, 0.108f, 0.126f, SandPlate, pitch: -17);
            }

            m.Armor(0, 0.544f, 0.02f, 0.78f, 0.54f, 0.85f, MossArmor);
            m.Armor(0, 0.731f, 0.28f, 0.63f, 0.31f, 0.36f, Bronze, pitch: 17);
            m.Armor(0, 0.897f, -0.145f, 0.62f, 0.23f, 0.50f, DarkSand);
            m.Round(0, 0.91f, -0.16f, 0.51f, 0.21f, 0.52f, Graphite);
            m.Armor(0, 1.186f, -0.15f, 0.56f, 0.54f, 0.52f, MossArmor);
            m.Armor(0, 1.395f, -0.18f, 0.44f, 0.22f, 0.40f, SandPlate);
            m.Armor(0, 1.30f, 0.092f, 0.51f, 0.33f, 0.13f, BronzeEdge);
            m.Light(0.138f, 1.284f, 0.166f, 0.18f, 0.078f, 0.04f, light);
            m.Pipe(0, 1.269f, 0.055f, 0, 1.3f, 0.292f, 0.27f, Gunmetal);
            m.Pipe(0, 1.295f, 0.23f, 0, 1.317f, 0.441f, 0.19f, Bronze);
            m.Pipe(0, 1.311f, 0.374f, 0, 1.332f, 0.489f, 0.27f, BronzeEdge, hollow: true);
            m.Pipe(0, 1.326f, 0.457f, 0, 1.34f, 0.493f, 0.235f, Graphite, hollow: true);
            m.Pipe(-0.206f, 1.369f, -0.326f, -0.224f, 1.91f, -0.404f, 0.022f, Gunmetal);
            m.labelHeight = 2.14f;
        }

        private void CreateModelMeshes()
        {
            if (modelCylinder != null)
                return;
            modelCylinder = Lathe("Скошенный цилиндр", 12, new[]
            {
                new Vector2(0, -0.5f), new Vector2(0.40f, -0.5f), new Vector2(0.5f, -0.33f),
                new Vector2(0.5f, 0.34f), new Vector2(0.40f, 0.5f), new Vector2(0, 0.5f)
            });
            modelRing = Lathe("Кольцевая броня", 20, new[]
            {
                new Vector2(0.35f, -0.45f), new Vector2(0.47f, -0.48f), new Vector2(0.50f, -0.18f),
                new Vector2(0.50f, 0.20f), new Vector2(0.46f, 0.48f), new Vector2(0.37f, 0.48f),
                new Vector2(0.34f, 0.18f), new Vector2(0.35f, -0.45f)
            });
            modelMuzzle = Lathe("Полая втулка", 10, new[]
            {
                new Vector2(0, -0.5f), new Vector2(0.48f, -0.5f), new Vector2(0.50f, -0.32f),
                new Vector2(0.50f, 0.33f), new Vector2(0.46f, 0.5f), new Vector2(0.31f, 0.5f),
                new Vector2(0.29f, 0.16f), new Vector2(0, 0.11f)
            });
            modelDish = Lathe("Криорефлектор", 16, new[]
            {
                new Vector2(0, -0.22f), new Vector2(0.23f, -0.19f), new Vector2(0.43f, -0.02f),
                new Vector2(0.50f, 0.17f), new Vector2(0.47f, 0.21f), new Vector2(0.37f, 0.095f),
                new Vector2(0.23f, -0.025f), new Vector2(0, -0.097f)
            });
            modelHelmet = Lathe("Бронешлем", 12, new[]
            {
                new Vector2(0, -0.50f), new Vector2(0.34f, -0.50f), new Vector2(0.47f, -0.29f),
                new Vector2(0.50f, 0.075f), new Vector2(0.41f, 0.33f), new Vector2(0.27f, 0.47f),
                new Vector2(0, 0.5f)
            });
            modelProng = VortexProng(emissive: false);
            modelProngLight = VortexProng(emissive: true);
        }

        private static Mesh Lathe(string name, int sides, Vector2[] profile)
        {
            var points = new List<Vector3>(sides * (profile.Length - 1) * 4);
            var triangles = new List<int>(sides * (profile.Length - 1) * 6);
            for (int row = 0; row < profile.Length - 1; row++)
            for (int edge = 0; edge < sides; edge++)
            {
                Vector3 a = ProfilePoint(profile[row], edge);
                Vector3 b = ProfilePoint(profile[row + 1], edge);
                Vector3 c = ProfilePoint(profile[row + 1], edge + 1);
                Vector3 d = ProfilePoint(profile[row], edge + 1);
                AddQuad(points, triangles, a, b, c, d);
            }
            return Bake(name, points, triangles);

            Vector3 ProfilePoint(Vector2 point, int edge)
            {
                float angle = edge * 2 * Mathf.PI / sides;
                return new Vector3(point.x * Mathf.Cos(angle), point.y, point.x * Mathf.Sin(angle));
            }
        }

        private static Mesh VortexProng(bool emissive)
        {
            var path = new[]
            {
                new Vector3(0, 0.24f, 0.335f), new Vector3(0, 0.52f, 0.404f),
                new Vector3(0, 0.83f, 0.417f), new Vector3(0, 1.12f, 0.401f),
                new Vector3(0, 1.42f, 0.346f), new Vector3(0, 1.65f, 0.275f)
            };
            var profile = new Vector3[path.Length, 4];
            for (int i = 0; i < path.Length; i++)
            {
                var tangent = (path[Math.Min(i + 1, path.Length - 1)] - path[Math.Max(0, i - 1)]).normalized;
                var normal = Vector3.Cross(Vector3.right, tangent);
                float progress = i / (float)(path.Length - 1);
                float width = Mathf.Lerp(0.111f, 0.057f, progress);
                float depth = Mathf.Lerp(0.139f, 0.064f, progress);
                var center = path[i];
                if (emissive)
                {
                    center -= normal * (depth * 0.5f + 0.003f);
                    depth = 0.012f;
                    width *= 0.35f;
                }
                Vector3 x = Vector3.right * (width * 0.5f);
                Vector3 z = normal * (depth * 0.5f);
                profile[i, 0] = center - x - z;
                profile[i, 1] = center - x + z;
                profile[i, 2] = center + x + z;
                profile[i, 3] = center + x - z;
            }

            var points = new List<Vector3>();
            var triangles = new List<int>();
            int first = emissive ? 1 : 0;
            int end = path.Length - (emissive ? 2 : 1);
            for (int row = first; row < end; row++)
            for (int edge = 0; edge < 4; edge++)
            {
                int next = (edge + 1) % 4;
                AddQuad(points, triangles, profile[row, edge], profile[row, next],
                    profile[row + 1, next], profile[row + 1, edge]);
            }
            AddQuad(points, triangles, profile[first, 3], profile[first, 2], profile[first, 1], profile[first, 0]);
            AddQuad(points, triangles, profile[end, 0], profile[end, 1], profile[end, 2], profile[end, 3]);
            return Bake(emissive ? "Проводник Воронки" : "Дуга Воронки", points, triangles);
        }

        private static void AddQuad(List<Vector3> points, List<int> triangles, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            int start = points.Count;
            points.Add(a);
            points.Add(b);
            points.Add(c);
            points.Add(d);
            triangles.Add(start);
            triangles.Add(start + 1);
            triangles.Add(start + 2);
            triangles.Add(start);
            triangles.Add(start + 2);
            triangles.Add(start + 3);
        }

        private static Mesh Bake(string name, List<Vector3> points, List<int> triangles)
        {
            var mesh = new Mesh { name = name };
            mesh.SetVertices(points);
            mesh.SetTriangles(triangles, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        private void DisposeFriendlyModels()
        {
            foreach (var model in friendlyModels.Values)
            foreach (var part in model.parts)
                UnityEngine.Object.Destroy(part.mesh);
            friendlyModels.Clear();

            foreach (var mesh in new[] { modelCylinder, modelRing, modelMuzzle, modelDish, modelHelmet, modelProng, modelProngLight })
                if (mesh != null)
                    UnityEngine.Object.Destroy(mesh);
        }
    }
}
