using Genesis.Simulation;

namespace Genesis.Server;

public sealed class ContentRegistry
{
    private readonly object gate = new();
    private readonly Dictionary<string, ContentPack> known = new(StringComparer.Ordinal);
    private readonly string path;
    private ContentPack active;

    public ContentRegistry(string path)
    {
        this.path = path;
        active = ContentPack.Load(path);
        known.Add(active.ManifestHash, active);
    }

    public ContentPack Active
    {
        get { lock (gate) return active; }
    }

    public ContentPack Refresh(ILogger log)
    {
        ContentPack candidate;
        try
        {
            candidate = ContentPack.Load(path);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
        {
            log.LogWarning("Контент не обновился: {Reason}", error.Message);
            return Active;
        }

        lock (gate)
        {
            if (candidate.ManifestHash == active.ManifestHash)
                return active;
            if (known.Values.Any(pack => pack.Manifest.PackVersion == candidate.Manifest.PackVersion
                    && pack.ManifestHash != candidate.ManifestHash))
            {
                log.LogWarning("Версия контента {Version} уже связана с другим манифестом", candidate.Manifest.PackVersion);
                return active;
            }
            if (known.Count >= 16 && !known.ContainsKey(candidate.ManifestHash))
            {
                log.LogWarning("Достигнут предел версий контента в локальной сессии");
                return active;
            }
            known.TryAdd(candidate.ManifestHash, candidate);
            active = candidate;
            log.LogInformation("Активирован набор {Version} {Hash}", active.Manifest.PackVersion, active.ManifestHash);
            return active;
        }
    }

    public ContentPack? Manifest(string id)
    {
        lock (gate)
            return known.TryGetValue(id, out var pack) ? pack
                : known.Values.FirstOrDefault(candidate => candidate.Manifest.PackVersion == id);
    }

    public byte[]? Blob(string hash)
    {
        lock (gate)
        {
            foreach (var pack in known.Values)
                foreach (var file in pack.Manifest.Files)
                    if (file.Sha256.Equals(hash, StringComparison.OrdinalIgnoreCase))
                        return pack.Files[file.Path];
        }
        return null;
    }
}
