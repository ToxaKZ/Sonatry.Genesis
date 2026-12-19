using System.Security.Cryptography;
using System.Text.Json;

namespace Genesis.Simulation;

public sealed record PackManifest(int SchemaVersion, string PackId, string PackVersion, int ProtocolMajor,
    string RulesVersion, string MinClientVersion, string MinServerVersion, string[] Dependencies, PackFile[] Files);
public sealed record PackFile(string Path, string Sha256, int Size);

public sealed class ContentPack
{
    private const int FileLimit = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] Opcodes = ["Explosion", "Freeze", "Pull", "Flame", "Shot"];

    private ContentPack(PackManifest manifest, byte[] manifestBytes, Dictionary<string, byte[]> files, GameData data)
    {
        Manifest = manifest;
        ManifestBytes = manifestBytes;
        ManifestHash = Convert.ToHexString(SHA256.HashData(manifestBytes)).ToLowerInvariant();
        Files = files;
        Rules = data.Rules;
        Units = data.Units;
        Enemies = data.Enemies;
        Maps = data.Maps;
        Statuses = data.Statuses;
        Upgrades = data.Upgrades;
        SectorAliases = data.SectorAliases;
        DeckPresets = data.DeckPresets;
        UnitById = Units.ToDictionary(u => u.Id, StringComparer.Ordinal);
        EnemyById = Enemies.ToDictionary(u => u.Id, StringComparer.Ordinal);
        StatusById = Statuses.ToDictionary(u => u.Id, StringComparer.Ordinal);
        Validate();
    }

    public PackManifest Manifest { get; }
    public byte[] ManifestBytes { get; }
    public string ManifestHash { get; }
    public IReadOnlyDictionary<string, byte[]> Files { get; }
    public GameRules Rules { get; }
    public UnitDefinition[] Units { get; }
    public EnemyDefinition[] Enemies { get; }
    public MapDefinition[] Maps { get; }
    public StatusDefinition[] Statuses { get; }
    public UpgradeDefinition[] Upgrades { get; }
    public Dictionary<string, string[]> SectorAliases { get; }
    public string[][] DeckPresets { get; }
    internal IReadOnlyDictionary<string, UnitDefinition> UnitById { get; }
    internal IReadOnlyDictionary<string, EnemyDefinition> EnemyById { get; }
    internal IReadOnlyDictionary<string, StatusDefinition> StatusById { get; }

    public static ContentPack Load(string directory)
    {
        var root = Path.GetFullPath(directory);
        var manifestBytes = ReadWithin(root, "manifest.json", FileLimit);
        var manifest = JsonSerializer.Deserialize<PackManifest>(manifestBytes, Json)
            ?? throw new InvalidDataException("Манифест пуст.");
        if (manifest.SchemaVersion != 1 || manifest.ProtocolMajor != 1
            || !Version.TryParse(manifest.PackVersion, out _)
            || !Version.TryParse(manifest.RulesVersion, out var rulesVersion) || rulesVersion.Major != 0
            || !Version.TryParse(manifest.MinClientVersion, out var minClient) || minClient > new Version(0, 1, 0)
            || !Version.TryParse(manifest.MinServerVersion, out var minServer) || minServer > new Version(0, 1, 0)
            || string.IsNullOrWhiteSpace(manifest.PackId) || manifest.Dependencies is not { Length: 0 }
            || manifest.Files is not { Length: > 0 and <= 64 })
            throw new InvalidDataException("Несовместимый манифест контента.");

        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        long size = 0;
        foreach (var file in manifest.Files)
        {
            if (file is null || file.Size is <= 0 or > FileLimit || file.Sha256 is not { Length: 64 }
                || (size += file.Size) > 4 * FileLimit)
                throw new InvalidDataException("Недопустимый размер файла или пакета.");
            var bytes = ReadWithin(root, file.Path, file.Size);
            if (file.Size != bytes.Length
                || !file.Sha256.Equals(Convert.ToHexString(SHA256.HashData(bytes)), StringComparison.OrdinalIgnoreCase)
                || !files.TryAdd(file.Path, bytes))
                throw new InvalidDataException($"Не совпал размер, хэш или путь файла «{file.Path}».");
        }
        if (!files.TryGetValue("game.json", out var game))
            throw new InvalidDataException("В пакете отсутствует game.json.");
        var data = JsonSerializer.Deserialize<GameData>(game, Json)
            ?? throw new InvalidDataException("Пакет пуст.");
        ValidateShape(data);
        return new ContentPack(manifest, manifestBytes, files, data);
    }

    private static void ValidateShape(GameData data)
    {
        if (data.Rules is null || data.Units is null || data.Enemies is null || data.Maps is null
            || data.Statuses is null || data.Upgrades is null || data.DeckPresets is null || data.SectorAliases is null
            || data.Units.Any(unit => unit is null || !ValidId(unit.Id) || string.IsNullOrWhiteSpace(unit.Name)
                || unit.Actions is null || unit.Events is null || unit.Examples is null
                || unit.Ability is not null && (!ValidId(unit.Ability.Id) || string.IsNullOrWhiteSpace(unit.Ability.DamageType)))
            || data.Enemies.Any(enemy => enemy is null || !ValidId(enemy.Id) || string.IsNullOrWhiteSpace(enemy.Name)
                || enemy.DamageResistances is null || enemy.StatusResistances is null)
            || data.Maps.Any(map => map is null || !ValidId(map.Id) || string.IsNullOrWhiteSpace(map.Name)
                || map.Core is null || map.Spawns is null || map.Terrain is null || map.Ramps is null || map.NoBuild is null
                || map.Terrain.Concat(map.Ramps).Concat(map.NoBuild).Any(area => area is null)
                || map.Waves is null || map.Waves.Any(wave => wave is null || wave.Spawns is null
                    || wave.Spawns.Any(spawn => spawn is null || !ValidId(spawn.EnemyId))))
            || data.Statuses.Any(status => status is null || !ValidId(status.Id) || string.IsNullOrWhiteSpace(status.Name))
            || data.Upgrades.Any(upgrade => upgrade is null || !ValidId(upgrade.Id) || !ValidId(upgrade.TypeId)
                || string.IsNullOrWhiteSpace(upgrade.Description) || upgrade.Multipliers is null)
            || data.DeckPresets.Any(deck => deck is null)
            || data.SectorAliases.Any(alias => alias.Key.Length != 1 || alias.Key[0] is < 'A' or > 'Z'
                || alias.Value is null || alias.Value.Any(word => string.IsNullOrWhiteSpace(word) || word.Length > 32)))
            throw new InvalidDataException("Не заполнены обязательные данные пакета.");
    }

    private static bool ValidId(string id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 96;

    private static byte[] ReadWithin(string root, string path, int limit)
    {
        if (string.IsNullOrEmpty(path) || path.Contains('\\') || path.Contains(':') || path.Contains('\0')
            || path.Split('/').Any(segment => segment is "" or "." or ".."))
            throw new InvalidDataException("Недопустимый путь файла в пакете.");

        var resolved = root;
        foreach (var segment in path.Split('/'))
        {
            resolved = Path.Combine(resolved, segment);
            if ((File.GetAttributes(resolved) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Символьные ссылки запрещены внутри пакета.");
        }
        using var stream = File.OpenRead(resolved);
        if (stream.Length > limit)
            throw new InvalidDataException($"Файл «{path}» превышает допустимый размер.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
            throw new InvalidDataException($"Размер файла «{path}» изменился при загрузке.");
        return bytes;
    }

    private void Validate()
    {
        if (Rules.TickRate is < 5 or > 100 || Rules.SnapshotRate < 1 || Rules.SnapshotRate > Rules.TickRate
            || Rules.SectorSize is < 2 or > 8 || Rules.DeckSize is < 3 or > 12
            || Rules.InitialMaterials is <= 0 or > 1_000_000 || Rules.CoreHp is <= 0 or > 1_000_000
            || Rules.WaveReward is < 0 or > 10_000 || Rules.KillReward is < 0 or > 10_000 || Rules.ActionBudget is < 1 or > 256
            || Rules.MaxChainDepth is < 1 or > 32 || Rules.MaxRules is < 1 or > 32
            || Rules.ProductionQueue is < 1 or > 10 || Rules.PreparationSeconds is <= 0 or > 600
            || Rules.IntermissionSeconds is <= 0 or > 600 || Rules.RouteReviewSeconds is <= 0 or > 30
            || Rules.NoRouteSeconds is <= 0 or > 180 || Rules.BlockerHoldSeconds is < 0 or > 30
            || Rules.RouteGainRatio is < 0 or > 1 || Rules.RouteGainSeconds is < 0 or > 30
            || Rules.CommandDelaySeconds is < 0 or > 30 || Rules.ObservationDelaySeconds is < 0 or > 30
            || Rules.DismantleRefund is < 0 or > 1 || Rules.ProductionRefund is < 0 or > 1
            || Rules.PlatformHpBonus is < 0 or > 1 || Rules.PlatformRangeBonus is < 0 or > 1
            || Rules.FallDamage is < 0 or > 1 || Rules.FallStunSeconds is < 0 or > 30
            || Rules.EventWindowSeconds <= 0 || Rules.OverrideSeconds <= 0
            || Rules.CrushSeconds <= 0 || Rules.CrushCooldown <= 0 || Rules.CrushSpeed <= 0
            || Rules.CrushDistance <= 0 || Rules.CrushMaxMass <= 0)
            throw new InvalidDataException("Недопустимые настройки правил.");
        if (Units.Length > 64 || !new[] { "thunder", "frost", "vortex", "spark", "bastion", "barracks", "infantry", "tank" }.All(UnitById.ContainsKey))
            throw new InvalidDataException("Отсутствуют обязательные архетипы.");
        var abilityIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var unit in Units)
        {
            if (unit.Width < 1 || unit.Width > Rules.SectorSize || unit.Depth < 1 || unit.Depth > Rules.SectorSize
                || unit.Hp is <= 0 or > 100_000 || unit.Cost is < 0 or > 100_000
                || unit.BuildSeconds is <= 0 or > 600 || unit.Range is < 0 or > 200 || unit.Speed is < 0 or > 25
                || unit.CollisionRadius < 0 || 2 * unit.CollisionRadius > Math.Min(unit.Width, unit.Depth))
                throw new InvalidDataException($"Недопустимый архетип «{unit.Id}».");
            if (unit.Ability is { } ability && (!abilityIds.Add(ability.Id) || !Opcodes.Contains(ability.Opcode)
                || ability.Cooldown is <= 0 or > 600 || ability.Radius is < 0 or > 40 || ability.Damage is < 0 or > 100_000
                || ability.Duration is < 0 or > 30 || (ability.Opcode == "Flame" && ability.Duration <= 0)
                || (ability.Opcode == "Pull" && (ability.MaxTargets is < 1 or > 32 || ability.Distance is <= 0 or > 5))
                || (ability.Status is not null && (!StatusById.ContainsKey(ability.Status) || ability.StatusSeconds <= 0))))
                throw new InvalidDataException($"Неизвестная или недопустимая способность «{ability.Id}».");
        }
        foreach (var enemy in Enemies)
        {
            if (enemy.Width is < 1 or > 4 || enemy.Depth is < 1 or > 4 || enemy.Speed <= 0
                || enemy.Hp <= 0 || enemy.StructureDps <= 0 || enemy.CoreDps <= 0 || enemy.Mass <= 0
                || enemy.DamageResistances.Values.Any(value => value is < 0 or > 10)
                || enemy.StatusResistances.Any(pair => (!StatusById.ContainsKey(pair.Key) && pair.Key != "Pull") || pair.Value is < 0 or > 1))
                throw new InvalidDataException($"Недопустимый враг «{enemy.Id}».");
        }
        if (!new[] { "Frozen", "Burning", "Rooted", "Stunned" }.All(StatusById.ContainsKey)
            || Statuses.Any(status => status.MaxSeconds <= 0 || status.Damage < 0
                || (status.Damage > 0 && (status.Interval <= 0 || string.IsNullOrEmpty(status.DamageType)))))
            throw new InvalidDataException("Недопустимые состояния.");
        if (DeckPresets.Length < 2 || DeckPresets.Any(deck => !ValidDeck(deck)))
            throw new InvalidDataException("Недопустимый пресет колоды.");
        if (Upgrades.Select(upgrade => upgrade.Id).Distinct().Count() != Upgrades.Length
            || Upgrades.Any(upgrade => !UnitById.ContainsKey(upgrade.TypeId)
                || upgrade.Multipliers.Count == 0 || upgrade.Multipliers.Any(pair => !StatKeys.Contains(pair.Key) || pair.Value is <= 0 or > 4)))
            throw new InvalidDataException("Недопустимое улучшение.");
        if (Maps.Length != 2 || Maps.Select(map => map.Id).Distinct().Count() != Maps.Length)
            throw new InvalidDataException("В пакете должны быть две разные карты.");
        foreach (var map in Maps)
        {
            if (map.Columns is < 1 or > 26 || map.Rows is < 1 or > 32 || map.Spawns is not { Length: > 0 and <= 8 }
                || map.Waves.Length != 3 || !Inside(map, map.Core)
                || map.Terrain.Concat(map.Ramps).Concat(map.NoBuild).Any(area => !Inside(map, area))
                || map.Spawns.Any(cell => !Inside(map, new Area(cell.X, cell.Z, 1, 1))))
                throw new InvalidDataException($"Недопустимая карта «{map.Id}».");
            var terrain = new TerrainGrid(map, Rules.SectorSize);
            foreach (var spawn in map.Waves.SelectMany(wave => wave.Spawns).DistinctBy(wave => (wave.Spawn, wave.EnemyId)))
            {
                if (spawn.Spawn < 0 || spawn.Spawn >= map.Spawns.Length || !EnemyById.TryGetValue(spawn.EnemyId, out var enemy)
                    || !RouteSearch.TerrainReachable(terrain, map.Spawns[spawn.Spawn], enemy.Width, enemy.Depth))
                    throw new InvalidDataException($"Нет пути к ядру на карте «{map.Id}» для {spawn.EnemyId} от входа {spawn.Spawn + 1}.");
            }
            if (map.Waves.Any(wave => wave.Spawns.Length == 0
                || wave.Spawns.Any(spawn => spawn.Count is < 1 or > 60 || spawn.StartSeconds < 0 || spawn.IntervalSeconds <= 0
                    || spawn.StartSeconds + spawn.Count * spawn.IntervalSeconds > 600)))
                throw new InvalidDataException($"Недопустимая волна «{map.Id}».");
        }
    }

    private static readonly string[] StatKeys = ["Hp", "Range", "Cost", "BuildSeconds", "Speed", "Cooldown",
        "Radius", "StatusSeconds", "MaxTargets", "ProductionSeconds", "CrushSpeed"];

    internal bool ValidDeck(string[] deck) => deck.Length == Rules.DeckSize
        && deck.Distinct(StringComparer.Ordinal).Count() == deck.Length
        && deck.All(id => id is not null && UnitById.ContainsKey(id))
        && (!deck.Contains("infantry") || deck.Contains("barracks"));

    private bool Inside(MapDefinition map, Area area) => area.X >= 0 && area.Z >= 0
        && area.Width > 0 && area.Depth > 0 && area.X + (long)area.Width <= map.Columns * Rules.SectorSize
        && area.Z + (long)area.Depth <= map.Rows * Rules.SectorSize && area.Height is >= 0 and <= 2;

    private sealed record GameData(GameRules Rules, UnitDefinition[] Units, EnemyDefinition[] Enemies,
        MapDefinition[] Maps, StatusDefinition[] Statuses, UpgradeDefinition[] Upgrades,
        Dictionary<string, string[]> SectorAliases, string[][] DeckPresets);
}
