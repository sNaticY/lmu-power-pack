using System.Text;
using System.Text.Json;
using LMUPowerPack.Domain;
using LMUPowerPack.Persistence;
using LMUPowerPack.Telemetry;
using Xunit;

namespace LMUPowerPack.Tests.Telemetry;

public sealed class TelemetryTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "opencode", "telemetry-tests", Guid.NewGuid().ToString("N"));
    private static readonly TelemetryBinding Binding = new("career", "event", "attempt", "stage", "session",
        SessionKind.Race, "run", 123, "content-hash");

    private static TelemetryFrame Frame(byte phase = 5) => new(DateTime.UtcNow, 14200, 10, "Monza", 10, 5793,
        phase, 0, true, 3600, new(42, 10, 1, 2, 4000, .8, .2, -.1, 0, 40,
            new(1, 2, 3), new(0, 0, -30), 0, 0, false, 0), [], false, false, false, 12345);

    [Fact]
    public void Official_layout_joins_player_by_slot_id_and_keeps_opponent_identity()
    {
        var data = new byte[LmuTelemetryReader.LayoutSize];
        void I(int o, int n) => BitConverter.GetBytes(n).CopyTo(data, o);
        void D(int o, double n) => BitConverter.GetBytes(n).CopyTo(data, o);
        var s = LmuTelemetryReader.ScoringOffset;
        I(s + 64, 10); I(s + 104, 2); D(s + 68, 25); D(s + 88, 5793);
        data[s + 108] = 5;
        Encoding.UTF8.GetBytes("Monza").CopyTo(data, s);
        var rival = s + 560;
        I(rival, 42); data[rival + 199] = 1; data[rival + 198] = 1;
        var player = rival + 584;
        I(player, 71); data[player + 196] = 1; data[player + 199] = 2;
        Encoding.UTF8.GetBytes("GT3").CopyTo(data, player + 200);
        var t = LmuTelemetryReader.TelemetryOffset;
        data[t] = 2; data[t + 1] = 0; data[t + 2] = 1;
        I(t + 4, 71); D(t + 4 + 12, 25); D(t + 4 + 388, .75);
        var frame = Assert.IsType<TelemetryFrame>(LmuTelemetryReader.Decode(data, DateTime.UtcNow));
        Assert.Equal(71, frame.Player!.VehicleId);
        Assert.Equal(.75, frame.Player.Throttle);
        Assert.True(frame.Vehicles[0].InPits);
        Assert.Equal("GT3", frame.Vehicles[1].Class);
        I(t + 4, 99);
        Assert.Null(LmuTelemetryReader.Decode(data, DateTime.UtcNow)!.Player);
        I(s + 104, 105);
        Assert.Throws<InvalidDataException>(() => LmuTelemetryReader.Decode(data, DateTime.UtcNow));
    }

    [Fact]
    public async Task Recording_is_append_only_bound_and_partial_is_not_complete()
    {
        var store = new TelemetryRecordingStore(root);
        using (var first = store.Begin(Binding, Frame()))
        {
            first.Append(Frame());
            first.MarkGap("Lost data");
            first.Append(Frame(8));
            first.Close(true, "End observed after gap");
        }
        using (var second = store.Begin(Binding, Frame(0)))
        {
            second.Append(Frame(0)); second.Append(Frame(8)); second.Close(true, "End observed");
        }
        var summaries = await store.ReadAsync("attempt", "Race");
        Assert.Equal(2, summaries.Count);
        Assert.Single(summaries, s => s.Complete);
        Assert.Single(summaries, s => s.HasGaps && !s.Complete);
        Assert.Empty(await store.ReadAsync("other-attempt", "Race"));
        foreach (var summary in summaries)
        {
            var lines = await File.ReadAllLinesAsync(Path.Combine(store.DirectoryPath, summary.RecordingId, "frames.jsonl"));
            Assert.Equal(2, lines.Length);
            using var json = JsonDocument.Parse(lines[0]);
            Assert.False(json.RootElement.TryGetProperty("gameWindow", out _));
        }
    }

    [Fact]
    public async Task Unclosed_crash_summary_cannot_be_claimed_as_complete()
    {
        var store = new TelemetryRecordingStore(root);
        using var recording = store.Begin(Binding, Frame(0));
        recording.Append(Frame(8));
        var persisted = Assert.Single(await store.ReadAsync("attempt", "Race"));
        Assert.Equal("Recording", persisted.State);
        Assert.False(persisted.Complete);
    }

    [Fact]
    public async Task Binding_requires_exact_native_attempt_and_formal_session_kind()
    {
        var career = await new OfficialCareerStore(root).CreateAsync(new("career"), Ownership.Empty);
        var definition = new EventDefinition(new("event"), "Race", EventType.Single, LicenseGrade.R, 0,
            [], OwnershipRequirements.None, [new(new("stage"), "Race", [])], []);
        var binding = new OfficialAttemptBinding(new("career"), new("event"), new("attempt"), new("stage"),
            OfficialEntryIntent.LoadWeekend, DateTime.UtcNow, FrozenOfficialEvent.Capture(definition, "test"), "hash",
            [new(new("session"), SessionKind.Race)]);
        var setup = new OfficialRunSetup("wec2025", "track", "car", "GT3", ["GT3"], 20, 90, [], 1);
        career = career with { ActiveBinding = binding, ActiveExecution = new(new("attempt"), "run", DateTime.UtcNow,
            setup, "setup-hash", false, null, NativeSessionId: 123) };
        Assert.Equal("session", TelemetryCaptureService.Bind(career, 123, 10)!.SessionId);
        Assert.Null(TelemetryCaptureService.Bind(career, 124, 10));
        Assert.Null(TelemetryCaptureService.Bind(career, 123, 1));
        Assert.Null(TelemetryCaptureService.Bind(career, 123, 5));
        Assert.Null(TelemetryCaptureService.Bind(career with { ActiveExecution = career.ActiveExecution with { AttemptId = new("other") } }, 123, 10));
    }

    [Fact]
    public async Task Hud_position_preferences_survive_restart_without_changing_game_settings()
    {
        var store = new HudPreferencesStore(root);
        Assert.Equal(new HudPreferences(), store.Current);
        var saved = new HudPreferences(Anchor: HudAnchor.TopCenter, OffsetX: -20, OffsetY: 12);
        await store.SaveAsync(saved);
        Assert.Equal(saved, store.Current);
        Assert.Equal(saved, new HudPreferencesStore(root).Current);
        Assert.False(File.Exists(Path.Combine(root, "lmu-settings.json")));
        var before = await File.ReadAllTextAsync(store.FilePath);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.SaveAsync(saved with { OffsetY = -1 }));
        Assert.Equal(before, await File.ReadAllTextAsync(store.FilePath));
        await File.WriteAllTextAsync(store.FilePath, "{broken");
        var corrupt = new HudPreferencesStore(root);
        Assert.NotNull(corrupt.LoadError);
        await Assert.ThrowsAsync<InvalidDataException>(() => corrupt.SaveAsync(saved));
        Assert.Equal("{broken", await File.ReadAllTextAsync(store.FilePath));
    }

    [Fact]
    public void Hud_anchors_use_monitor_bounds_and_keep_badge_on_screen()
    {
        Assert.True(TelemetryHud.CoversScreen(0, 0, 2560, 1440, 0, 0, 2560, 1440));
        Assert.False(TelemetryHud.CoversScreen(0, 0, 1440, 900, 0, 0, 2560, 1440));
        Assert.False(TelemetryHud.CoversScreen(0, 0, 2560, 1400, 0, 0, 2560, 1440));
        Assert.Equal((24, 24), TelemetryHud.Position(new(), 0, 0, 2560, 1440));
        Assert.Equal((1095, 12), TelemetryHud.Position(new(Anchor: HudAnchor.TopCenter, OffsetX: 0, OffsetY: 12), 0, 0, 2560, 1440));
        Assert.Equal((-1135, -176), TelemetryHud.Position(new(Anchor: HudAnchor.TopCenter, OffsetX: 10), -1920, -200, 0, 880));
        Assert.Equal((0, 1402), TelemetryHud.Position(new(OffsetX: -8192, OffsetY: 8192), 0, 0, 2560, 1440));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); }
        catch (IOException) { }
    }
}
