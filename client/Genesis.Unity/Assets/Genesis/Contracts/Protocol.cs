using System;

namespace Genesis.Contracts
{
    public static class Protocol
    {
        public const int Major = 1;
        public const string Version = "0.1.0";
        public const string LocalEndpoint = "http://127.0.0.1:5077";
        public const int UdpPort = 5078;
    }

    [Serializable]
    public sealed class JoinTicket
    {
        public string host, ticket, sessionId, matchId, contentHash, resumeToken, ownerId, manifestUrl;
        public int port;
    }

    [Serializable]
    public sealed class JoinRequest
    {
        public string resumeToken, matchId, preset;
        public int seed;
        public bool spectator;
    }

    [Serializable]
    public sealed class JoinHello
    {
        public string contentHash;
        public string clientVersion = Protocol.Version;
    }

    [Serializable]
    public sealed class Manifest
    {
        public int schemaVersion, protocolMajor;
        public string packId, packVersion, rulesVersion, minClientVersion, minServerVersion;
        public string[] dependencies;
        public ContentFile[] files;
    }

    [Serializable]
    public sealed class ContentFile
    {
        public string path, sha256;
        public int size;
    }

    [Serializable]
    public sealed class SessionState
    {
        public string ownerId;
        public bool spectator;
        public CommandUpdate[] pending;
        public DialogueUpdate dialogue;
    }

    [Serializable]
    public sealed class MatchInfo
    {
        public string matchId, ownerId, contentHash;
        public UnitCard[] units;
        public EnemyCard[] enemies;
        public DeckPreset[] deckPresets;
        public MapInfo map;
        public int tickRate, uplinkTicks, downlinkTicks, deckSize;
    }

    [Serializable]
    public sealed class UnitCard
    {
        public string id, name, role, description, ability, abilityId, hint, color;
        public string[] actions, events;
        public int cost, hp, width, depth, level;
        public float range, cooldown, buildSeconds;
        public bool mobile, platformAllowed;
    }

    [Serializable]
    public sealed class EnemyCard
    {
        public string id, name;
        public string[] damageImmunities, statusImmunities;
        public bool boss;
    }

    [Serializable]
    public sealed class DeckPreset
    {
        public string id, name;
        public string[] cards;
    }

    [Serializable]
    public sealed class MapInfo
    {
        public string id, name;
        public int columns, rows, sectorSize;
        public GridRect core;
        public GridRect[] spawns, terrain, ramps, noBuild;
    }

    [Serializable]
    public sealed class GridRect
    {
        public int x, z, width = 1, depth = 1, height;
        public bool blocked;
    }

    [Serializable]
    public sealed class WorldSnapshot
    {
        public long tick, phaseEndsAt;
        public int levelInstanceId, levelIndex, seed, wave, materials, reservedMaterials, coreHp, coreMaxHp;
        public string runId, phase, diagnostic, offerId;
        public string[] deck, upgrades, threats;
        public EntityView[] entities;
        public ProgramView[] programs;
        public UpgradeView[] offers;
        public NamingTask[] namingTasks;
        public GroupView[] groups;
        public EnemyRoute[] enemyRoutes;
    }

    [Serializable]
    public sealed class EnemyRoute
    {
        public EnemyRoutePoint[] points;
    }

    [Serializable]
    public struct EnemyRoutePoint
    {
        public float x, z;
        public int height;
    }

    [Serializable]
    public sealed class EntityView
    {
        public int id, height, width, depth, rotation, supportEntityId, hp, maxHp, queueCount, targetId, programVersion;
        public string typeId, ownerId, team, callsign, lifeState, sector, temporaryOrder, navigationState, assignedSector;
        public float x, z, range, speed, cooldown, effectSeconds;
        public int cost, abilityRadius;
        public long readyAtTick, builtAtTick, temporaryUntilTick;
        public StatusView[] statuses;
    }

    [Serializable]
    public sealed class GroupView
    {
        public string id, callsign, ownerId;
        public int[] memberIds;
    }

    [Serializable]
    public sealed class NamingTask
    {
        public int entityId;
        public string namingTaskId, ownerPlayerId, state, suggestedName, typeId, sector;
        public long createdAtTick;
    }

    [Serializable]
    public sealed class StatusView
    {
        public string kind;
        public int sourceEntityId;
        public long endsAtTick;
    }

    [Serializable]
    public sealed class UpgradeView
    {
        public string id, typeId, name, description;
    }

    [Serializable]
    public sealed class WorldEvent
    {
        public long eventId, serverTick, observedTick, chainId, actionInstanceId;
        public int sourceEntityId;
        public int[] targetIds;
        public float x, z;
        public string kind, reason, commandId, ownerId;
    }

    [Serializable]
    public sealed class Utterance
    {
        public string text, dialogueId, sector, origin, programId, scope;
        public int entityId, asrMs;
        public bool quick, editDraft;
    }

    [Serializable]
    public sealed class OrderInput
    {
        public string kind, typeId, sector, callsign, choiceId, groupId;
        public int[] memberIds;
        public int entityId, supportEntityId, rotation, targetId, durationTicks, count = 1;
        public string[] deck;
        public TacticPlan plan;
        public bool quick, groundOnly;
        public string draftId;
        public int draftRevision;
    }

    [Serializable]
    public sealed class TacticPlan
    {
        public string programId, name;
        public int schemaVersion = 1, baseVersion;
        public TacticRule[] rules;
    }

    [Serializable]
    public sealed class TacticRule
    {
        public string ruleId, @event, abilityId, sector;
        public int sourceEntityId, entityId, validForTicks, groupSize = 1;
        public bool waitForReady = true;
    }

    [Serializable]
    public sealed class ProgramView
    {
        public string ownerId, lastRuleId;
        public TacticPlan plan;
        public string[] ruleStatuses;
        public long lastFiredTick;
    }

    [Serializable]
    public sealed class DialogueUpdate
    {
        public string dialogueId, state, message, original, missing, view, viewId;
        public Candidate[] candidates;
        public DraftCard draft;
        public bool hasSuspended;
        public int compilationMs, viewEntityId, revision;
    }

    [Serializable]
    public sealed class Candidate
    {
        public int entityId;
        public string label, value;
    }

    [Serializable]
    public sealed class DraftCard
    {
        public string draftId, kind, title, original, typeId, sector, callsign, groupId;
        public int draftRevision, cost, applyDelayTicks, constructionTicks, baseProgramVersion, entityId;
        public long expiresAtTick;
        public PlacementView placement;
        public string[] details;
        public Candidate[] participants;
        public TacticPlan plan;
    }

    [Serializable]
    public sealed class PlacementView
    {
        public int x, z, width, depth, height, rotation, supportEntityId;
        public string sector, surfaceId;
    }

    [Serializable]
    public sealed class DraftConfirmation
    {
        public string draftId, commandId;
        public int draftRevision;
    }

    [Serializable]
    public sealed class CommandReference
    {
        public string commandId;
    }

    [Serializable]
    public sealed class CommandUpdate
    {
        public string commandId, code, message, draftId;
        public int entityId, draftRevision;
        public long applyAtTick, receivedTick, observedTick;
    }

    [Serializable]
    public sealed class PlacementQuery
    {
        public string typeId;
        public int supportEntityId, rotation;
    }

    [Serializable]
    public sealed class PlacementOptions
    {
        public string typeId;
        public PlacementView[] placements;
    }

    [Serializable]
    public sealed class Pong
    {
        public long serverTick;
    }
}
