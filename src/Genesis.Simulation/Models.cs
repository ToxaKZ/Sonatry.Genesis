namespace Genesis.Simulation;

public sealed record GameOrder(
    string OwnerId, string Kind, string? TypeId = null, string? Sector = null, int EntityId = 0,
    string? Callsign = null, int SupportEntityId = 0, int Rotation = 0, string[]? Deck = null,
    string? ChoiceId = null, TacticPlan? Plan = null, int TargetId = 0, int DurationTicks = 0, int Count = 1,
    CallsignAssignment[]? Assignments = null, string? GroupId = null, int[]? MemberIds = null, bool GroundOnly = false);

public sealed record CallsignAssignment(int EntityId, string Callsign);
public sealed record NamingTask(int EntityId, string TypeId, string Sector, string OwnerPlayerId,
    long CreatedAtTick, string State = "Pending", string? SuggestedName = null)
{
    public string NamingTaskId => $"name-{EntityId}";
}

public sealed record OrderResult(bool Ok, string Code, string Message, PreparedOrder? Prepared = null, long ApplyAtTick = 0,
    string? Warning = null);
public sealed record PreparedOrder(GameOrder Order, int LevelInstanceId, Placement? Placement = null, int Cost = 0,
    long ConstructionTicks = 0);
public sealed record Placement(int X, int Z, int Width, int Depth, int Height, int Rotation,
    string SurfaceId, int SupportEntityId, string Sector);

public sealed record TacticPlan(string ProgramId, int BaseVersion, TacticRule[] Rules, string? Name = null);
public sealed record TacticRule(string RuleId, string Event, int SourceEntityId, int EntityId, string AbilityId,
    int ValidForTicks, int GroupSize = 1, string? Sector = null, bool WaitForReady = true);

public sealed record GroupView(string Id, string Callsign, string OwnerId, int[] MemberIds);
public readonly record struct EnemyRoutePoint(float X, float Z, int Height);
public sealed record EnemyRouteView(EnemyRoutePoint[] Points);
public sealed record WorldSnapshot(long Tick, int LevelInstanceId, int LevelIndex, int Seed, string RunId,
    string Phase, int Wave, long PhaseEndsAt, int Materials, int ReservedMaterials, int CoreHp, int CoreMaxHp,
    string[] Deck, EntityView[] Entities, ProgramView[] Programs, UpgradeView[] Offers, string[] Upgrades, string? Diagnostic,
    string? OfferId = null, string[]? Threats = null, NamingTask[]? NamingTasks = null, GroupView[]? Groups = null,
    EnemyRouteView[]? EnemyRoutes = null);

public sealed record EntityView(int Id, string TypeId, string OwnerId, string Team, string? Callsign, string LifeState,
    float X, float Z, int Height, int Width, int Depth, int Rotation, int SupportEntityId, string Sector,
    int Hp, int MaxHp, float Range, long ReadyAtTick, long BuiltAtTick, StatusView[] Statuses, int QueueCount,
    string? TemporaryOrder, long TemporaryUntilTick, int? TargetId, int? ProgramVersion, string? NavigationState = null,
    float Speed = 0, int Cost = 0, float Cooldown = 0, int AbilityRadius = 0, float EffectSeconds = 0, string? AssignedSector = null);

public sealed record StatusView(string Kind, int SourceEntityId, long EndsAtTick, long StartedAtTick = 0);
public sealed record ProgramView(string OwnerId, TacticPlan Plan, string[] RuleStatuses, string? LastRuleId, long LastFiredTick);
public sealed record UpgradeView(string Id, string TypeId, string Name, string Description);
public sealed record WorldEvent(long EventId, long ServerTick, string Kind, int SourceEntityId, int[] TargetIds,
    long ChainId, long ActionInstanceId, string? Reason = null, string? CommandId = null, string? OwnerId = null,
    float X = 0, float Z = 0, int LevelInstanceId = 0);

public readonly record struct Cell(int X, int Z);
public sealed record Area(int X, int Z, int Width, int Depth, int Height = 0, bool Blocked = false)
{
    public bool Contains(Cell cell) => cell.X >= X && cell.X < X + Width && cell.Z >= Z && cell.Z < Z + Depth;

    public IEnumerable<Cell> Cells()
    {
        for (var z = Z; z < Z + Depth; z++)
        for (var x = X; x < X + Width; x++)
            yield return new Cell(x, z);
    }
}

public sealed record MapDefinition(string Id, string Name, int Columns, int Rows, Area Core, Cell[] Spawns,
    Area[] Terrain, Area[] Ramps, WaveDefinition[] Waves, Area[] NoBuild);
public sealed record WaveDefinition(SpawnDefinition[] Spawns);
public sealed record SpawnDefinition(string EnemyId, int Spawn, int Count, float StartSeconds, float IntervalSeconds);

public sealed record AbilityDefinition(string Id, string Opcode, string DamageType, float Damage,
    int Radius, float Cooldown, string? Status = null, float StatusSeconds = 0, float Duration = 0,
    int MaxTargets = 0, float Distance = 0);
public sealed record UnitDefinition(string Id, string Name, string Role, int Cost, float BuildSeconds,
    int Hp, float Range, int Width, int Depth, float Speed, bool Platform, bool CanUsePlatform,
    AbilityDefinition? Ability, string[] Actions, string[] Events, string[] Examples, float CollisionRadius = 0);
public sealed record EnemyDefinition(string Id, string Name, int Hp, float Speed, float StructureDps,
    float CoreDps, int Width, int Depth, bool Crushable, float Mass, bool Boss,
    Dictionary<string, float> DamageResistances, Dictionary<string, float> StatusResistances);
public sealed record StatusDefinition(string Id, string Name, float MaxSeconds, float Damage,
    float Interval, string? DamageType = null);
public sealed record UpgradeDefinition(string Id, string TypeId, string Name, string Description,
    Dictionary<string, float> Multipliers);
public sealed record GameRules(int TickRate, int SnapshotRate, int SectorSize, int DeckSize,
    int InitialMaterials, int CoreHp, float PreparationSeconds, float IntermissionSeconds,
    float CommandDelaySeconds, float ObservationDelaySeconds, float EventWindowSeconds, int KillReward,
    int WaveReward, float DismantleRefund, int ProductionQueue, float ProductionRefund, float PlatformHpBonus,
    float PlatformRangeBonus, float FallDamage, float FallStunSeconds, float RouteReviewSeconds,
    float RouteGainRatio, float RouteGainSeconds, float BlockerHoldSeconds, float NoRouteSeconds,
    int MaxRules, int ActionBudget, int MaxChainDepth, float OverrideSeconds,
    float CrushSeconds, float CrushCooldown, float CrushSpeed, float CrushMaxMass, float CrushDistance);
