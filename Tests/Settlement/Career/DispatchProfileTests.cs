using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu.Lifecycle;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.Tests.Support;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.Career;

public sealed class DispatchProfileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "opencode", "dispatch-profile-tests", Guid.NewGuid().ToString("N"));
    private readonly EventContent _content = TestEventContent.Content;

    [Fact]
    public void Missing_profile_is_not_created()
    {
        var source = Load(null);
        Assert.Null(source.Current);
        Assert.Contains("missing", source.Reason);
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public void Exact_profile_is_frozen_once_and_does_not_touch_game_paths()
    {
        var source = Load(ValidJson());
        Assert.NotNull(source.Current);
        Assert.True(_content.ResolveExecutionMapping(source.Current!.ReviewedMapping).IsReady);
        Assert.Equal(_content.Execution.Layout.TurnCount,
            _content.ResolveExecutionMapping(source.Current.ReviewedMapping).Layout!.TurnCount);
        File.WriteAllText(Path.Combine(_root, "profile.json"), "invalid");
        Assert.Equal("Offline test player", source.Current.ExpectedPlayerName);
        Assert.Equal(2, source.Current.Configuration.Sessions.Length);
        Assert.False(Directory.Exists(source.Current.SaveRoot));
    }

    [Theory]
    [InlineData("version")]
    [InlineData("unknown-field")]
    [InlineData("relative-save")]
    [InlineData("relative-track")]
    [InlineData("wrong-vehicle")]
    [InlineData("blank-player")]
    [InlineData("blank-scene")]
    [InlineData("blank-provenance")]
    [InlineData("one-session")]
    [InlineData("duplicate-session")]
    [InlineData("same-phase")]
    [InlineData("numeric-phase")]
    [InlineData("unknown-phase")]
    [InlineData("blank-token")]
    [InlineData("null-session")]
    [InlineData("null-mapping")]
    public void Invalid_or_incomplete_profile_is_blocked(string mutation)
    {
        var json = JsonNode.Parse(ValidJson())!;
        switch (mutation)
        {
            case "version": json["profileVersion"] = "v999"; break;
            case "unknown-field": json["approved"] = true; break;
            case "relative-save": json["saveRoot"] = "relative"; break;
            case "relative-track": json["reviewedMapping"]!["trackData"] = "relative"; break;
            case "wrong-vehicle": json["reviewedMapping"]!["vehicleFile"] = "wrong.VEH"; break;
            case "blank-player": json["expectedPlayerName"] = " "; break;
            case "blank-scene": json["sessions"]![0]!["expectedScene"] = " "; break;
            case "blank-provenance": json["reviewedMapping"]!["provenance"] = " "; break;
            case "one-session": json["sessions"]!.AsArray().RemoveAt(1); break;
            case "duplicate-session": json["sessions"]![1]!["kind"] = "Qualifying"; break;
            case "same-phase": json["lifecycleTokens"]!["exact-r"] = "Qualifying"; break;
            case "numeric-phase": json["lifecycleTokens"]!["exact-r"] = 2; break;
            case "unknown-phase": json["lifecycleTokens"]!["exact-r"] = "Other"; break;
            case "blank-token": json["lifecycleTokens"]![" "] = "Race"; break;
            case "null-session": json["sessions"]![0] = null; break;
            case "null-mapping": json["reviewedMapping"] = null; break;
        }
        Assert.Null(Load(json.ToJsonString()).Current);
    }

    [Fact]
    public void NativeWeekendDispatchDoesNotRequireLegacyLifecycleTokens()
    {
        var json = JsonNode.Parse(ValidJson())!.AsObject();
        json.Remove("lifecycleTokens");
        var loaded = Load(json.ToJsonString());
        Assert.NotNull(loaded.Current);
        Assert.Empty(loaded.Current!.LifecycleTokens);
    }

    [Theory]
    [InlineData("{\"profileVersion\":\"a\",\"profileVersion\":\"b\"}")]
    [InlineData("{\"lifecycleTokens\":{\"token\":\"Qualifying\",\"token\":\"Race\"}}")]
    [InlineData("not json")]
    [InlineData("null")]
    public void Malformed_and_duplicate_JSON_rejected(string json) => Assert.Null(Load(json).Current);

    private FileDispatchProfileSource Load(string? json)
    {
        var path = Path.Combine(_root, "profile.json");
        if (json is not null) { Directory.CreateDirectory(_root); File.WriteAllText(path, json); }
        return new(path);
    }

    private string ValidJson()
    {
        var profile = new DispatchProfile(DispatchProfile.Version,
            new(_content.Execution.TrackAssetId, _content.Execution.CarAssetId,
                Path.Combine(_root, "never-read", "track.mas"), "REVIEWED_TEST_SCENE",
                _content.Execution.CarAssetId + ".VEH", "offline test review; not machine truth"),
            Path.Combine(_root, "never-created-saves"), "Offline test player",
            [new(SessionKind.Qualifying, "TEST_SCENE", "TEST_VEHICLE"), new(SessionKind.Race, "TEST_SCENE", "TEST_VEHICLE")],
            new Dictionary<string, LmuSessionPhase> { ["exact-q"] = LmuSessionPhase.Qualifying, ["exact-r"] = LmuSessionPhase.Race }.ToImmutableDictionary());
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        options.Converters.Add(new JsonStringEnumConverter());
        return JsonSerializer.Serialize(profile, options);
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
