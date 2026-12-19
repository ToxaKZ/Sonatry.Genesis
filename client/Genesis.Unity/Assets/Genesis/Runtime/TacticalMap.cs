using System;
using System.Collections.Generic;
using System.Linq;
using Genesis.Contracts;
using UnityEngine;
using UnityEngine.UIElements;

namespace Genesis.Client
{
    internal sealed partial class TacticalMap : IDisposable
    {
        private const float Elevation = 1.44f;
        private const float Rock = 1;
        private const float GriddedRock = 2;
        private const float WeatheredMetal = 3;
        private const float ExteriorRock = 4;

        private static readonly Color Sky = new Color32(13, 20, 29, 255);
        private static readonly Color Basalt = new Color32(44, 55, 65, 255);
        private static readonly Color Alloy = new Color32(53, 71, 78, 255);
        private static readonly Color PaleAlloy = new Color32(150, 172, 162, 255);
        private static readonly Color Ochre = new Color32(157, 107, 72, 255);
        private static readonly Color Coral = new Color32(250, 139, 79, 255);
        private static readonly Color Selected = new Color32(138, 246, 217, 255);
        private static readonly Color Ghost = new Color32(122, 251, 218, 101);

        private sealed class Actor
        {
            public Transform root;
            public Vector3 target;
            public EntityView entity;
            public Label label;
            public VisualElement health, healthFill;
            public float labelHeight;
            public readonly List<(Renderer renderer, Color color, float glow, float surface)> parts = new();
        }

        private sealed class Flash
        {
            public LineRenderer line;
            public Vector3 center;
            public Color color;
            public float time, duration, radius, width;
        }

        private readonly VisualElement viewport;
        private readonly VisualElement markers;
        private readonly Camera camera;
        private readonly Material opaque, transparent;
        private readonly Mesh bevel, crystal, shadow;
        private readonly Transform stage, terrain, bodies, effects;
        private readonly GameObject preview;
        private readonly LineRenderer range, sectorOutline, placementOutline;
        private readonly Dictionary<int, Actor> actors = new();
        private readonly Dictionary<long, Vector3> chains = new();
        private readonly List<(Label label, Vector3 point)> pins = new();
        private readonly List<Flash> flashes = new();
        private readonly List<Mesh> landscapeMeshes = new();
        private readonly Stack<LineRenderer> spareFlashes = new();
        private readonly MaterialPropertyBlock properties = new();
        private MapInfo map;
        private string mapContent;
        private int[,] heights;
        private Transform reactor;
        private Vector3 target, center;
        private float zoom = 1, zoomTarget = 1, elapsed;
        private int selected;

        public TacticalMap(VisualElement viewport)
        {
            this.viewport = viewport;
            markers = new VisualElement { pickingMode = PickingMode.Ignore };
            markers.StretchToParentSize();
            viewport.Insert(0, markers);

            var cameraObject = new GameObject("Камера колонии", typeof(Camera), typeof(AudioListener));
            camera = cameraObject.GetComponent<Camera>();
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = Sky;
            camera.orthographic = true;
            camera.nearClipPlane = 0.1f;
            camera.farClipPlane = 190;
            cameraObject.transform.rotation = OverviewRotation();

            var shader = Resources.Load<Shader>("BoardSurface");
            opaque = new Material(shader);
            transparent = new Material(shader) { renderQueue = 3100 };
            transparent.SetFloat("_ZWrite", 0);

            bevel = MakeBevel();
            crystal = MakeCrystal();
            shadow = MakeShadow();
            stage = new GameObject("Колония").transform;
            terrain = Section("Местность", stage);
            bodies = Section("Оборона и противник", stage);
            effects = Section("Тактические сигналы", stage);
            preview = Prism(effects, Vector3.zero, Vector3.one, Ghost, 0, 0.8f);
            preview.SetActive(false);
            range = Line("Радиус действия", WithAlpha(Selected, 0.57f), 0.063f);
            sectorOutline = Line("Активный сектор", WithAlpha(Selected, 0.70f), 0.10f);
            placementOutline = Line("Контур постройки", Selected, 0.10f);
            range.enabled = sectorOutline.enabled = placementOutline.enabled = false;
        }

        public static Color TypeColor(string typeId) => typeId switch
        {
            "thunder" => new Color32(245, 186, 104, 255),
            "frost" => new Color32(119, 224, 244, 255),
            "vortex" => new Color32(194, 161, 251, 255),
            "spark" => new Color32(252, 116, 98, 255),
            "bastion" => new Color32(123, 204, 188, 255),
            "barracks" => new Color32(151, 182, 236, 255),
            "infantry" => new Color32(185, 231, 140, 255),
            "tank" => new Color32(222, 208, 116, 255),
            _ => Coral
        };

        private static Color EnemyColor(string typeId) => typeId switch
        {
            "biter" => new Color32(250, 142, 91, 255),
            "armored" => new Color32(241, 163, 111, 255),
            "rime" => new Color32(209, 195, 239, 255),
            "coal" => new Color32(246, 103, 69, 255),
            "damper" => new Color32(220, 139, 191, 255),
            "seismic" => new Color32(245, 108, 128, 255),
            _ => Coral
        };

        private static Vector3 Point(float x, float z, float y = 0) => new(x, y, -z);
        private static Vector3 Center(EntityView entity) => Point(
            entity.x + entity.width * 0.5f, entity.z + entity.depth * 0.5f, entity.height * Elevation);
        private static Color WithAlpha(Color color, float alpha) => new(color.r, color.g, color.b, alpha);
        private float Width => map.columns * map.sectorSize;
        private float Depth => map.rows * map.sectorSize;

        public void Load(MapInfo next, string contentHash)
        {
            if (next == null || next.columns < 1 || next.rows < 1 || next.sectorSize < 1 ||
                (map?.id == next.id && mapContent == contentHash))
                return;
            foreach (Transform child in terrain)
                UnityEngine.Object.Destroy(child.gameObject);
            ReleaseLandscapeMeshes();
            foreach (var pin in pins)
                pin.label.RemoveFromHierarchy();
            pins.Clear();
            ClearActors();
            map = next;
            mapContent = contentHash;
            reactor = null;
            heights = new int[(int)Width, (int)Depth];
            opaque.SetFloat("_GridSize", map.sectorSize);
            transparent.SetFloat("_GridSize", map.sectorSize);
            Recenter();
            center = target;
            zoom = zoomTarget;

            DrawLandscape();
            DrawRamps();
            DrawLandmarks();
            for (int x = 0; x < map.columns; x++)
                Pin(((char)('A' + x)).ToString(), Point((x + 0.5f) * map.sectorSize, 0.55f, 0.14f), "marker-sector");
            for (int z = 0; z < map.rows; z++)
                Pin((z + 1).ToString(), Point(0.55f, (z + 0.5f) * map.sectorSize, 0.14f), "marker-sector");
        }

        private void DrawLandscape()
        {
            Vector3 center = Point(Width * 0.5f, Depth * 0.5f);
            bool rift = map.id == "rift";
            Color baseColor = rift ? new Color32(125, 111, 127, 255) : Ochre;
            Color atmosphere = rift ? new Color32(28, 30, 51, 255) : new Color32(32, 38, 48, 255);
            camera.backgroundColor = atmosphere;
            opaque.SetColor("_Atmosphere", atmosphere);
            opaque.SetVector("_Plateau", new Vector4(Width * 0.5f, Depth * 0.5f, 0, 0));
            DrawSurroundingTerrain(baseColor, rift);
            DrawCliff(0, 0, Width, Depth, -0.16f, -4.2f, Color.Lerp(Basalt, baseColor, 0.42f));
            Box(terrain, center - Vector3.up * 0.12f, new Vector3(Width, 0.24f, Depth), baseColor, GriddedRock);

            foreach (var area in map.terrain ?? Array.Empty<GridRect>())
            {
                for (int x = area.x; x < area.x + area.width; x++)
                for (int z = area.z; z < area.z + area.depth; z++)
                    heights[x, z] = area.height;

                float top = area.height * Elevation;
                if (top <= 0 && !area.blocked)
                    continue;
                Color surfaceColor = area.blocked
                    ? Color.Lerp(baseColor, Basalt, 0.57f)
                    : Color.Lerp(baseColor, PaleAlloy, 0.15f * area.height);
                float surfaceHeight = top + (area.blocked ? 0.16f : 0);
                DrawCliff(area.x, area.z, area.width, area.depth, surfaceHeight - 0.09f,
                    -0.09f, Color.Lerp(surfaceColor, Basalt, 0.30f));
                Box(terrain, Point(area.x + area.width * 0.5f, area.z + area.depth * 0.5f, surfaceHeight - 0.045f),
                    new Vector3(area.width, 0.09f, area.depth), surfaceColor, area.blocked ? Rock : GriddedRock);
            }

            DrawPerimeterLights(baseColor, rift);

            for (int z = 0; z < map.rows; z++)
            {
                float along = (z + 0.5f) * map.sectorSize;
                Box(terrain, Point(-0.61f, along, -0.23f), new Vector3(0.48f, 0.11f, 0.12f), PaleAlloy, 0, 0.58f);
                Box(terrain, Point(Width + 0.60f, along, -0.23f), new Vector3(0.48f, 0.11f, 0.12f), Basalt);
            }
        }

        private void DrawRamps()
        {
            int width = (int)Width, depth = (int)Depth;
            var blocked = new bool[width, depth];
            var ramps = new bool[width, depth];
            foreach (var area in map.terrain ?? Array.Empty<GridRect>())
            for (int x = area.x; x < area.x + area.width; x++)
            for (int z = area.z; z < area.z + area.depth; z++)
                blocked[x, z] = area.blocked;
            foreach (var area in map.ramps ?? Array.Empty<GridRect>())
            for (int x = area.x; x < area.x + area.width; x++)
            for (int z = area.z; z < area.z + area.depth; z++)
                ramps[x, z] = true;

            void Connect(int x, int z, int a, int b)
            {
                if (a >= width || b >= depth || blocked[x, z] || blocked[a, b] || !(ramps[x, z] || ramps[a, b]))
                    return;
                int delta = heights[a, b] - heights[x, z];
                if (Math.Abs(delta) != 1)
                    return;
                var from = Point(x + 0.5f, z + 0.5f, heights[x, z] * Elevation + 0.06f);
                var to = Point(a + 0.5f, b + 0.5f, heights[a, b] * Elevation + 0.06f);
                var heading = Point(a - x, b - z);
                if (delta > 0)
                {
                    from -= heading * 0.48f;
                    to -= heading * 0.43f;
                }
                else
                {
                    from += heading * 0.43f;
                    to += heading * 0.48f;
                }

                var slope = Section("Пандус", terrain);
                slope.position = (from + to) * 0.5f;
                slope.rotation = Quaternion.LookRotation(to - from);
                float length = (to - from).magnitude + 0.08f;
                Box(slope, Vector3.zero, new Vector3(0.95f, 0.15f, length), Alloy, WeatheredMetal);
                Box(slope, new Vector3(0, 0.085f, 0), new Vector3(0.70f, 0.036f, length - 0.13f),
                    new Color32(177, 154, 109, 255), WeatheredMetal);
                for (int i = -1; i <= 1; i++)
                    Box(slope, new Vector3(0, 0.11f, i * length * 0.27f), new Vector3(0.58f, 0.023f, 0.049f), Basalt);
                for (int edge = -1; edge <= 1; edge += 2)
                    Box(slope, new Vector3(edge * 0.416f, 0.108f, 0),
                        new Vector3(0.038f, 0.038f, length - 0.10f), new Color32(218, 172, 111, 255), 0, 0.47f);
            }

            for (int x = 0; x < width; x++)
            for (int z = 0; z < depth; z++)
            {
                Connect(x, z, x + 1, z);
                Connect(x, z, x, z + 1);
            }
        }

        private void DrawLandmarks()
        {
            foreach (var area in map.noBuild ?? Array.Empty<GridRect>())
            {
                var center = Point(area.x + area.width * 0.5f, area.z + area.depth * 0.5f, 0.042f);
                Prism(terrain, center, new Vector3(area.width - 0.09f, 0.08f, area.depth - 0.09f),
                    new Color32(92, 53, 49, 202), 0);
                var border = Line("Граница входа", WithAlpha(Coral, 0.46f), 0.067f, terrain);
                Rectangle(border, center + Vector3.up * 0.10f, area.width - 0.25f, area.depth - 0.25f);
            }

            if (map.core != null)
            {
                var area = map.core;
                var origin = Point(area.x + area.width * 0.5f, area.z + area.depth * 0.5f, area.height * Elevation);
                var core = Section("Реактор", terrain);
                core.position = origin;
                Shadow(core, area.width, area.depth);
                Prism(core, new Vector3(0, 0.19f, 0), new Vector3(area.width + 0.25f, 0.38f, area.depth + 0.25f),
                    Alloy, WeatheredMetal);
                Prism(core, new Vector3(0, 0.35f, 0), new Vector3(area.width * 0.92f, 0.14f, area.depth * 0.92f),
                    new Color32(136, 133, 116, 255), WeatheredMetal);
                Primitive(PrimitiveType.Cylinder, core, new Vector3(0, 0.45f, 0), new Vector3(1.55f, 0.28f, 1.55f),
                    new Color32(42, 111, 108, 255), WeatheredMetal);
                var outline = Line("Подсветка реактора", WithAlpha(Selected, 0.55f), 0.037f, core);
                Circle(outline, origin + Vector3.up * 0.405f, 1.07f);
                for (int i = 0; i < 4; i++)
                {
                    float theta = i * Mathf.PI * 0.5f + Mathf.PI * 0.25f;
                    var leg = new Vector3(Mathf.Cos(theta), 0.67f, Mathf.Sin(theta)) * 0.93f;
                    Prism(core, leg, new Vector3(0.28f, 1.08f, 0.28f), PaleAlloy);
                    Box(core, leg + Vector3.up * 0.56f, new Vector3(0.24f, 0.10f, 0.24f), Selected, 0, 1);
                }
                reactor = Gem(core, Vector3.up * 1.36f, new Vector3(0.97f, 1.76f, 0.97f), Selected, 0, 0.88f).transform;
                Gem(core, Vector3.up * 1.34f, new Vector3(1.38f, 2.06f, 1.38f), WithAlpha(Selected, 0.17f), 0, 1);
                Circle(Line("Контур ядра", Selected, 0.067f, terrain), origin + Vector3.up * 0.51f, 1.02f);
                Pin("Ядро", origin + Vector3.up * 2.69f, "marker-core");
            }

            foreach (var spawn in map.spawns ?? Array.Empty<GridRect>())
            {
                var point = Point(spawn.x + 0.5f, spawn.z + 0.5f, 0.16f);
                var marker = Section("Линия вторжения", terrain);
                marker.position = point;
                var center = Point(Width * 0.5f, Depth * 0.5f);
                var inbound = new Vector3(center.x - point.x, 0, center.z - point.z);
                if (inbound.sqrMagnitude > 0.0001f)
                    marker.rotation = Quaternion.LookRotation(inbound);
                Prism(marker, Vector3.zero, new Vector3(1.65f, 0.13f, 1.65f), Basalt);
                for (int n = 0; n < 2; n++)
                {
                    float z = 0.05f + n * 0.55f;
                    var left = Box(marker, new Vector3(-0.26f, 0.10f, z), new Vector3(0.10f, 0.04f, 0.72f), Coral, 0, 0.9f);
                    var right = Box(marker, new Vector3(0.26f, 0.10f, z), new Vector3(0.10f, 0.04f, 0.72f), Coral, 0, 0.9f);
                    left.transform.localRotation = Quaternion.Euler(0, 42, 0);
                    right.transform.localRotation = Quaternion.Euler(0, -42, 0);
                }
                Pin("Вход", point + Vector3.up * 0.66f, "marker-enemy");
            }
        }

        public void Apply(EntityView[] entities, Func<string, string> typeName, Func<string, EnemyCard> enemyInfo)
        {
            var alive = new HashSet<int>();
            foreach (var entity in entities)
            {
                if (entity.hp <= 0)
                    continue;
                alive.Add(entity.id);
                if (!actors.TryGetValue(entity.id, out var actor))
                {
                    actor = CreateActor(entity);
                    actors.Add(entity.id, actor);
                }
                actor.entity = entity;
                actor.target = Center(entity);
                actor.root.rotation = Quaternion.Euler(0, entity.rotation, 0);
                if ((actor.root.position - actor.target).sqrMagnitude > 16)
                    actor.root.position = actor.target;

                var statuses = entity.statuses ?? Array.Empty<StatusView>();
                var enemy = enemyInfo(entity.typeId);
                string state = string.Join(" ", statuses.Select(status => StateMark(status.kind)));
                string name = string.IsNullOrWhiteSpace(entity.callsign) ? typeName(entity.typeId) : entity.callsign;
                bool immune = (enemy?.damageImmunities?.Length ?? 0) + (enemy?.statusImmunities?.Length ?? 0) > 0;
                actor.label.text = (name + (enemy?.boss == true ? " ★" : "") + (immune ? " ◈" : "") +
                    (string.IsNullOrWhiteSpace(entity.callsign) && !IsHostile(entity) ? " ?" : "") + " " + state).TrimEnd();
                bool damaged = entity.maxHp > 0 && entity.hp < entity.maxHp;
                actor.health.style.display = damaged ? DisplayStyle.Flex : DisplayStyle.None;
                if (damaged)
                    actor.healthFill.style.width = Length.Percent(100f * entity.hp / entity.maxHp);

                bool frozen = statuses.Any(status => status.kind == "Frozen");
                foreach (var part in actor.parts)
                {
                    Color color = part.color;
                    if (entity.lifeState == "Constructing")
                        color = Color.Lerp(color, Basalt, 0.54f);
                    if (frozen)
                        color = Color.Lerp(color, TypeColor("frost"), 0.60f);
                    if (entity.id == selected)
                        color = Color.Lerp(color, Selected, 0.24f);
                    Paint(part.renderer, color, part.surface, part.glow);
                }
            }

            foreach (var id in actors.Keys.Where(id => !alive.Contains(id)).ToArray())
                RemoveActor(id);
        }

        private static string StateMark(string state) => state switch
        {
            "Frozen" => "❄",
            "Burning" => "▲",
            "Rooted" => "▧",
            "Stunned" => "!",
            _ => "•"
        };

        private static bool IsHostile(EntityView entity) =>
            string.Equals(entity.team, "enemy", StringComparison.OrdinalIgnoreCase);

        private Actor CreateActor(EntityView entity)
        {
            bool hostile = IsHostile(entity);
            var root = Section($"Сущность {entity.id}", bodies);
            root.position = Center(entity);
            var actor = new Actor
            {
                root = root, target = root.position, entity = entity, labelHeight = 2.1f,
                label = Marker("", hostile ? "marker-enemy" : "marker-own")
            };
            actor.health = new VisualElement { pickingMode = PickingMode.Ignore };
            actor.health.style.height = 2;
            actor.health.style.minWidth = 18;
            actor.health.style.marginTop = 1;
            actor.health.style.backgroundColor = WithAlpha(Sky, 0.82f);
            actor.healthFill = new VisualElement { pickingMode = PickingMode.Ignore };
            actor.healthFill.style.height = 2;
            actor.healthFill.style.backgroundColor = hostile ? Coral : Selected;
            actor.health.Add(actor.healthFill);
            actor.label.Add(actor.health);

            bool halfTurn = entity.rotation % 180 != 0;
            float w = halfTurn ? entity.depth : entity.width;
            float d = halfTurn ? entity.width : entity.depth;
            Color accent = hostile ? EnemyColor(entity.typeId) : TypeColor(entity.typeId);
            Shadow(root, w, d);

            void Add(GameObject part, Color color, float glow) =>
                actor.parts.Add((part.GetComponent<Renderer>(), color, glow, 0));
            void Armor(float x, float y, float z, float width, float height, float depth, Color color) =>
                Add(Prism(root, new Vector3(x, y, z), new Vector3(width, height, depth), color), color, 0);
            void Beam(float x, float y, float z, float width, float height, float depth, Color color, float glow = 0) =>
                Add(Box(root, new Vector3(x, y, z), new Vector3(width, height, depth), color, 0, glow), color, glow);
            void PrismLight(float x, float y, float z, float width, float height, float depth, Color color) =>
                Add(Gem(root, new Vector3(x, y, z), new Vector3(width, height, depth), color, 0, 0.80f), color, 0.80f);

            if (hostile)
            {
                bool heavy = entity.width > 1 || entity.depth > 1;
                float body = heavy ? 1.04f : 0.64f;
                Color shell = Color.Lerp(Basalt, accent, 0.37f);
                Armor(0, body * 0.52f, 0, w * 0.66f, body, d * 0.75f, shell);
                for (int i = -1; i <= 1; i += 2)
                {
                    Armor(i * w * 0.35f, body * 0.34f, -d * 0.08f, w * 0.23f, body * 0.68f, d * 0.64f, shell);
                    Beam(i * w * 0.36f, body * 0.76f, d * 0.09f, w * 0.12f, 0.10f, d * 0.30f, accent, 0.72f);
                }
                PrismLight(0, body * 0.9f, d * 0.24f, w * 0.52f, body * 0.82f, d * 0.48f, accent);
                if (heavy)
                    Armor(0, body * 1.26f, -d * 0.15f, w * 0.66f, body * 0.45f, d * 0.58f,
                        Color.Lerp(shell, PaleAlloy, 0.26f));
                if (entity.typeId == "seismic")
                    PrismLight(0, 1.55f, -d * 0.05f, w * 0.42f, 1.35f, d * 0.54f, accent);
                actor.labelHeight = entity.typeId == "seismic" ? 2.42f : body + 0.48f;
                return actor;
            }

            BuildFriendlyModel(actor, entity, w, d, accent);
            return actor;
        }

        public void ShowPreview(PlacementView placement)
        {
            preview.SetActive(placement != null);
            placementOutline.enabled = placement != null;
            if (placement == null)
                return;
            var origin = Point(placement.x + placement.width * 0.5f, placement.z + placement.depth * 0.5f,
                placement.height * Elevation);
            preview.transform.position = origin + Vector3.up * 0.42f;
            preview.transform.localScale = new Vector3(placement.width, 0.81f, placement.depth);
            Rectangle(placementOutline, origin + Vector3.up * 0.10f, placement.width, placement.depth);
        }

        public void Select(int id, bool focus)
        {
            selected = id;
            sectorOutline.enabled = false;
            if (focus && actors.TryGetValue(id, out var actor))
            {
                target = actor.target;
                zoomTarget = 1.68f;
            }
        }

        public void FocusSector(string sector)
        {
            if (!TrySector(sector, out int x, out int z))
                return;
            selected = 0;
            float size = map.sectorSize;
            float y = heights[x * map.sectorSize + map.sectorSize / 2, z * map.sectorSize + map.sectorSize / 2] * Elevation;
            target = Point((x + 0.5f) * size, (z + 0.5f) * size, y);
            zoomTarget = 1.62f;
            Rectangle(sectorOutline, target + Vector3.up * 0.20f, size, size);
            sectorOutline.enabled = true;
        }

        public void Recenter()
        {
            sectorOutline.enabled = false;
            zoomTarget = 1;
            if (map != null)
                target = Point(Width * 0.5f, Depth * 0.5f, 0.80f);
        }

        private bool TrySector(string sector, out int x, out int z)
        {
            x = z = 0;
            if (map == null || string.IsNullOrEmpty(sector) || sector.Length < 2 || !int.TryParse(sector.AsSpan(1), out int row))
                return false;
            x = char.ToUpperInvariant(sector[0]) - 'A';
            z = row - 1;
            return x >= 0 && x < map.columns && z >= 0 && z < map.rows;
        }

        public void ShowEvent(WorldEvent evt)
        {
            if (!actors.TryGetValue(evt.sourceEntityId, out var actor))
                return;
            var origin = actor.root.position;
            var color = TypeColor(actor.entity.typeId);
            var source = origin + Vector3.up * (actor.labelHeight * 0.55f);
            if (evt.chainId != 0 && chains.TryGetValue(evt.chainId, out var prior) &&
                evt.kind is "TargetsFrozen" or "ShotFired")
                FlashBetween(prior, source, Selected, 0.055f, 0.64f, false);
            if (evt.chainId != 0 && evt.kind is "TargetsFrozen" or "GroupPulled")
            {
                if (chains.Count >= 32)
                    chains.Clear();
                chains[evt.chainId] = source;
            }

            float radius = evt.kind switch
            {
                "GroupPulled" => 2.4f,
                "TargetsFrozen" => 1.7f,
                "BurningApplied" or "EnemyCrushed" => 1.35f,
                "ShotFired" => 0.88f,
                _ => 0
            };
            if (radius <= 0)
                return;
            FlashRing(origin + Vector3.up * 0.20f, color, radius);
            foreach (int id in (evt.targetIds ?? Array.Empty<int>()).Take(8))
            {
                if (!actors.TryGetValue(id, out var victim))
                    continue;
                var victimPoint = victim.root.position + Vector3.up * 0.36f;
                bool shell = evt.kind == "ShotFired" && actor.entity.typeId == "thunder";
                FlashBetween(source, victimPoint, color, shell ? 0.092f : 0.058f, 0.42f, shell);
                if (evt.kind is "TargetsFrozen" or "EnemyCrushed")
                    FlashRing(victimPoint, color, 0.83f);
            }
        }

        private Flash GetFlash(Color color, float lifetime, float width)
        {
            if (flashes.Count >= 64)
                ReleaseFlash(0);
            var line = spareFlashes.Count > 0 ? spareFlashes.Pop() : Line("Тактическая отметка", color, width);
            var flash = new Flash { line = line, color = color, duration = lifetime, width = width };
            line.enabled = true;
            line.widthMultiplier = width;
            Paint(line, color, 0, 1);
            flashes.Add(flash);
            return flash;
        }

        private void FlashBetween(Vector3 from, Vector3 to, Color color, float width, float lifetime, bool shell)
        {
            var line = GetFlash(color, lifetime, width).line;
            int points = shell ? 9 : 2;
            line.positionCount = points;
            for (int n = 0; n < points; n++)
            {
                float t = n / (float)(points - 1);
                line.SetPosition(n, Vector3.Lerp(from, to, t) + Vector3.up * (shell ? Mathf.Sin(t * Mathf.PI) * 1.65f : 0));
            }
        }

        private void FlashRing(Vector3 center, Color color, float radius)
        {
            var flash = GetFlash(color, 0.48f, 0.085f);
            flash.center = center;
            flash.radius = radius;
            Circle(flash.line, center, 0.25f);
        }

        private void ReleaseFlash(int index)
        {
            var line = flashes[index].line;
            line.enabled = false;
            spareFlashes.Push(line);
            flashes.RemoveAt(index);
        }

        public void Render(float dt)
        {
            var rect = viewport.worldBound;
            if (!float.IsFinite(rect.width) || rect.width < 1 || rect.height < 1 || viewport.panel == null)
                return;
            float scale = Screen.width / viewport.panel.visualTree.layout.width;
            if (!float.IsFinite(scale) || scale <= 0)
                return;
            camera.pixelRect = new Rect(rect.x * scale, Screen.height - rect.yMax * scale,
                rect.width * scale, rect.height * scale);

            float follow = 1 - Mathf.Exp(-8 * dt);
            center = Vector3.Lerp(center, target, follow);
            zoom = Mathf.Lerp(zoom, zoomTarget, follow);
            PositionCamera(rect);

            elapsed += dt;
            RenderEnemyRoutes();
            if (reactor)
            {
                reactor.localRotation = Quaternion.Euler(0, elapsed * 29, 0);
                reactor.localPosition = Vector3.up * (1.36f + Mathf.Sin(elapsed * 1.72f) * 0.13f);
            }

            foreach (var pin in pins)
                PlaceLabel(pin.label, pin.point, rect, scale);
            foreach (var actor in actors.Values)
            {
                actor.root.position = Vector3.Lerp(actor.root.position, actor.target, 1 - Mathf.Exp(-15 * dt));
                PlaceLabel(actor.label, actor.root.position + Vector3.up * actor.labelHeight, rect, scale);
            }

            var hover = UpdateTowerPointer(scale);
            var focus = hover ?? (CanInspectTowerOnMap() && actors.TryGetValue(selected, out var active) ? active : null);
            range.enabled = focus != null && focus.entity.range > 0;
            if (range.enabled)
                Circle(range, focus.root.position + Vector3.up * 0.14f, focus.entity.range);

            for (int n = flashes.Count - 1; n >= 0; n--)
            {
                var flash = flashes[n];
                flash.time += dt;
                float progress = flash.time / flash.duration;
                if (progress >= 1)
                {
                    ReleaseFlash(n);
                    continue;
                }
                flash.line.widthMultiplier = flash.width * (1 - progress * 0.77f);
                Paint(flash.line, WithAlpha(flash.color, Mathf.SmoothStep(0.94f, 0, progress)), 0, 1);
                if (flash.radius > 0)
                    Circle(flash.line, flash.center, Mathf.Lerp(0.25f, flash.radius, Mathf.Sqrt(progress)));
            }
        }

        private void PlaceLabel(Label label, Vector3 point, Rect rect, float scale)
        {
            Vector3 screen = camera.WorldToScreenPoint(point);
            float x = screen.x / scale - rect.x;
            float y = (Screen.height - screen.y) / scale - rect.y;
            bool visible = x >= 2 && x <= rect.width - 2 && y >= 2 && y <= rect.height - 2;
            label.style.display = visible ? DisplayStyle.Flex : DisplayStyle.None;
            if (!visible)
                return;
            label.style.left = x - (float.IsFinite(label.layout.width) ? label.layout.width / 2 : 13);
            label.style.top = y - 10;
        }

        private void Pin(string text, Vector3 point, string css) => pins.Add((Marker(text, css), point));

        private Label Marker(string text, string css)
        {
            var label = new Label(text) { pickingMode = PickingMode.Ignore };
            label.AddToClassList("marker");
            label.AddToClassList(css);
            markers.Add(label);
            return label;
        }

        private LineRenderer Line(string name, Color color, float width, Transform parent = null)
        {
            var item = new GameObject(name, typeof(LineRenderer));
            item.transform.SetParent(parent ?? effects, false);
            var line = item.GetComponent<LineRenderer>();
            line.sharedMaterial = transparent;
            line.widthMultiplier = width;
            line.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            Paint(line, color, 0, 1);
            return line;
        }

        private static void Circle(LineRenderer line, Vector3 center, float radius)
        {
            const int count = 41;
            line.positionCount = count;
            for (int n = 0; n < count; n++)
            {
                float theta = n * (Mathf.PI * 2 / (count - 1));
                line.SetPosition(n, center + new Vector3(Mathf.Cos(theta), 0, Mathf.Sin(theta)) * radius);
            }
        }

        private static void Rectangle(LineRenderer line, Vector3 center, float width, float depth)
        {
            width *= 0.5f;
            depth *= 0.5f;
            line.positionCount = 5;
            line.SetPosition(0, center + new Vector3(-width, 0, -depth));
            line.SetPosition(1, center + new Vector3(-width, 0, depth));
            line.SetPosition(2, center + new Vector3(width, 0, depth));
            line.SetPosition(3, center + new Vector3(width, 0, -depth));
            line.SetPosition(4, center + new Vector3(-width, 0, -depth));
        }

        private static Transform Section(string name, Transform parent)
        {
            var section = new GameObject(name).transform;
            section.SetParent(parent, false);
            return section;
        }

        private GameObject Box(Transform parent, Vector3 position, Vector3 size, Color color, float surface = 0, float glow = 0) =>
            Primitive(PrimitiveType.Cube, parent, position, size, color, surface, glow);

        private GameObject Prism(Transform parent, Vector3 position, Vector3 size, Color color, float surface = 0, float glow = 0) =>
            MeshPart(bevel, parent, position, size, color, surface, glow);

        private GameObject Gem(Transform parent, Vector3 position, Vector3 size, Color color, float surface = 0, float glow = 0) =>
            MeshPart(crystal, parent, position, size, color, surface, glow);

        private GameObject Primitive(PrimitiveType type, Transform parent, Vector3 position, Vector3 size,
            Color color, float surface = 0, float glow = 0)
        {
            var obj = GameObject.CreatePrimitive(type);
            if (obj.TryGetComponent<Collider>(out var collider))
            {
                collider.enabled = false;
                UnityEngine.Object.Destroy(collider);
            }
            return Setup(obj, parent, position, size, color, surface, glow);
        }

        private GameObject MeshPart(Mesh mesh, Transform parent, Vector3 position, Vector3 size, Color color, float surface, float glow)
        {
            var obj = new GameObject(mesh.name, typeof(MeshFilter), typeof(MeshRenderer));
            obj.GetComponent<MeshFilter>().sharedMesh = mesh;
            return Setup(obj, parent, position, size, color, surface, glow);
        }

        private GameObject Setup(GameObject obj, Transform parent, Vector3 position, Vector3 size,
            Color color, float surface, float glow)
        {
            var transform = obj.transform;
            transform.SetParent(parent, false);
            transform.localPosition = position;
            transform.localScale = size;
            var renderer = obj.GetComponent<Renderer>();
            renderer.sharedMaterial = color.a < 1 ? transparent : opaque;
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            Paint(renderer, color, surface, glow);
            return obj;
        }

        private void Paint(Renderer renderer, Color color, float surface, float glow)
        {
            properties.Clear();
            properties.SetColor("_Color", color);
            properties.SetFloat("_Surface", surface);
            properties.SetFloat("_Glow", glow);
            renderer.SetPropertyBlock(properties);
        }

        private void Shadow(Transform parent, float width, float depth) =>
            MeshPart(shadow, parent, new Vector3(0.18f, 0.018f, 0.13f),
                new Vector3(width + 0.85f, 1, depth + 0.85f), WithAlpha(Sky, 0.68f), -1, 0);

        private static Mesh MakeShadow()
        {
            var mesh = new Mesh
            {
                name = "Контактная тень",
                vertices = new[] { new Vector3(-0.5f, 0, -0.5f), new Vector3(-0.5f, 0, 0.5f),
                    new Vector3(0.5f, 0, 0.5f), new Vector3(0.5f, 0, -0.5f) },
                uv = new[] { Vector2.zero, Vector2.up, Vector2.one, Vector2.right },
                triangles = new[] { 0, 1, 2, 0, 2, 3 }
            };
            mesh.RecalculateNormals();
            return mesh;
        }

        private static Mesh MakeBevel()
        {
            var ring = new[]
            {
                new Vector3(-0.34f, 0, -0.5f), new Vector3(-0.5f, 0, -0.34f),
                new Vector3(-0.5f, 0, 0.34f), new Vector3(-0.34f, 0, 0.5f),
                new Vector3(0.34f, 0, 0.5f), new Vector3(0.5f, 0, 0.34f),
                new Vector3(0.5f, 0, -0.34f), new Vector3(0.34f, 0, -0.5f)
            };
            var top = Vector3.up * 0.5f;
            var bottom = Vector3.down * 0.5f;
            return FacetedMesh("Скошенный блок", ring.Length, (faces, at) =>
            {
                var a = ring[at];
                var b = ring[(at + 1) % ring.Length];
                faces.AddRange(new[] { top, top + a, top + b, bottom + a * 0.92f, top + b, top + a,
                    bottom + a * 0.92f, bottom + b * 0.92f, top + b });
            });
        }

        private static Mesh MakeCrystal()
        {
            var ring = new[] { Vector3.back * 0.5f, Vector3.left * 0.5f, Vector3.forward * 0.5f, Vector3.right * 0.5f };
            return FacetedMesh("Минеральная призма", ring.Length, (faces, at) =>
            {
                var a = ring[at];
                var b = ring[(at + 1) % ring.Length];
                faces.AddRange(new[] { Vector3.up * 0.5f, a, b, Vector3.down * 0.5f, b, a });
            });
        }

        private static Mesh FacetedMesh(string name, int edges, Action<List<Vector3>, int> addFaces)
        {
            var points = new List<Vector3>(edges * 9);
            for (int i = 0; i < edges; i++)
                addFaces(points, i);
            var mesh = new Mesh { name = name };
            mesh.SetVertices(points);
            mesh.SetTriangles(Enumerable.Range(0, points.Count).ToArray(), 0);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        private void RemoveActor(int id)
        {
            var actor = actors[id];
            UnityEngine.Object.Destroy(actor.root.gameObject);
            actor.label.RemoveFromHierarchy();
            actors.Remove(id);
            ClearTowerHover(id);
        }

        private void ClearActors()
        {
            foreach (var id in actors.Keys.ToArray())
                RemoveActor(id);
            chains.Clear();
            while (flashes.Count > 0)
                ReleaseFlash(flashes.Count - 1);
            selected = 0;
            sectorOutline.enabled = false;
            ShowPreview(null);
            ShowEnemyRoutes(null);
        }

        public void Reset() => ClearActors();

        public void Dispose()
        {
            DisposeTowerPointer();
            if (stage)
                UnityEngine.Object.Destroy(stage.gameObject);
            if (camera)
                UnityEngine.Object.Destroy(camera.gameObject);
            markers.RemoveFromHierarchy();
            ReleaseLandscapeMeshes();
            DisposeFriendlyModels();
            UnityEngine.Object.Destroy(bevel);
            UnityEngine.Object.Destroy(crystal);
            UnityEngine.Object.Destroy(shadow);
            if (routeChevron)
                UnityEngine.Object.Destroy(routeChevron);
            UnityEngine.Object.Destroy(opaque);
            UnityEngine.Object.Destroy(transparent);
        }
    }
}
