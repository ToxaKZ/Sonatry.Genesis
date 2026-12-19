using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Genesis.Simulation;
using Xunit;

namespace Genesis.Simulation.Tests;

internal sealed class ChangedContent : IDisposable
{
    private readonly string source = Path.Combine(AppContext.BaseDirectory, "Content");
    public string DirectoryPath { get; } = Directory.CreateTempSubdirectory("genesis-fixture-").FullName;

    public ContentPack Load(Action<JsonNode> change)
    {
        var game = JsonNode.Parse(File.ReadAllText(Path.Combine(source, "game.json")))!;
        change(game);
        var path = Path.Combine(DirectoryPath, "game.json");
        File.WriteAllText(path, game.ToJsonString());
        var bytes = File.ReadAllBytes(path);

        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(source, "manifest.json")))!;
        manifest["packVersion"] = "0.1.1";
        manifest["files"]![0]!["sha256"] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        manifest["files"]![0]!["size"] = bytes.Length;
        File.WriteAllText(Path.Combine(DirectoryPath, "manifest.json"), manifest.ToJsonString());
        return ContentPack.Load(DirectoryPath);
    }

    public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);

    public static void FirstSpawn(JsonNode game, string type, int x, int z)
    {
        var map = game["maps"]![0]!;
        map["spawns"]![0] = new JsonObject { ["x"] = x, ["z"] = z };
        map["waves"]![0]!["spawns"] = new JsonArray(new JsonObject
        {
            ["enemyId"] = type, ["spawn"] = 0, ["count"] = 1, ["startSeconds"] = 0, ["intervalSeconds"] = 1,
        });
    }
}

public sealed class ContentTests
{
    [Fact]
    public void ChangedPackHasNewHashAndExistingMatchRetainsOldRules()
    {
        var original = ContentPack.Load(Path.Combine(AppContext.BaseDirectory, "Content"));
        using var fixture = new ChangedContent();
        var updated = fixture.Load(game => game["rules"]!["initialMaterials"] = 640);
        var beforeUpdate = new Match(original, 0).Snapshot();
        var afterUpdate = new Match(updated, 0).Snapshot();
        Assert.NotEqual(original.ManifestHash, updated.ManifestHash);
        Assert.Equal(600, beforeUpdate.Materials);
        Assert.Equal(640, afterUpdate.Materials);
        File.AppendAllText(Path.Combine(fixture.DirectoryPath, "game.json"), " ");
        Assert.Throws<InvalidDataException>(() => ContentPack.Load(fixture.DirectoryPath));
    }

    [Fact]
    public void ManifestRejectsUnknownAbilityOpcodeEvenWithMatchingHashes()
    {
        using var fixture = new ChangedContent();
        Assert.Throws<InvalidDataException>(() => fixture.Load(game =>
            game["units"]![0]!["ability"]!["opcode"] = "Unknown"));
    }

    [Fact]
    public void MissingDefinitionFieldsAreReportedAsInvalidData()
    {
        using var fixture = new ChangedContent();
        Assert.Throws<InvalidDataException>(() => fixture.Load(game =>
            game["units"]![0]!["events"] = null));
    }

    [Fact]
    public void AMapWithNoPassageForALargeSpawnIsRejected()
    {
        using var fixture = new ChangedContent();
        var error = Assert.Throws<InvalidDataException>(() => fixture.Load(game =>
        {
            game["maps"]![0]!["terrain"]!.AsArray().Add(new JsonObject
            {
                ["x"] = 7, ["z"] = 0, ["width"] = 1, ["depth"] = 48, ["height"] = 0, ["blocked"] = true,
            });
            game["maps"]![0]!["terrain"]!.AsArray().Add(new JsonObject
            {
                ["x"] = 7, ["z"] = 3, ["width"] = 1, ["depth"] = 1, ["height"] = 0, ["blocked"] = false,
            });
        }));
        Assert.Contains("armored", error.Message);
    }
}
