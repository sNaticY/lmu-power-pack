using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Facts;

namespace LMUPowerPack.Tests.Settlement.Facts;

/// <summary>Synthetic archive XML plus frozen binding/setup fixtures for the facts slice.</summary>
internal static class FactsTestData
{
    internal const string TrackData = @"C:\LMU\Installed\Locations\Test\layoutTest.mas";

    internal static readonly CareerId Career = new("facts-career");
    internal static readonly EventId Event = new("facts-event");
    internal static readonly StageId Stage = new("facts-stage");
    internal static readonly AttemptId Attempt = new("facts-attempt");
    internal static readonly SessionId RaceSession = new("facts-race-session");
    internal static readonly SessionId QualifyingSession = new("facts-qualifying-session");
    internal static readonly StableGoalId FinishGoal = new("facts-goal-finish");
    internal static readonly StableGoalId ClassGoal = new("facts-goal-class");
    internal static readonly DateTime Now = new(2026, 10, 27, 12, 0, 0, DateTimeKind.Utc);

    internal static string Document(
        string sessionTag = "Race",
        string? classPosition = "3",
        string? overallPosition = "7",
        string? finishStatus = "Finished Normally",
        string? carClass = "GT3",
        string stream = "<Stream></Stream>")
    {
        var classPositionXml = classPosition is null ? "" : $"<ClassPosition>{classPosition}</ClassPosition>";
        var overallPositionXml = overallPosition is null ? "" : $"<Position>{overallPosition}</Position>";
        var finishStatusXml = finishStatus is null ? "" : $"<FinishStatus>{finishStatus}</FinishStatus>";
        var carClassXml = carClass is null ? "" : $"<CarClass>{carClass}</CarClass>";
        return $"""
            <rFactorXML><RaceResults><TrackVenue>Test Venue</TrackVenue><TrackEvent>Test Event</TrackEvent>
            <TrackData>{TrackData}</TrackData>
            <{sessionTag}><Minutes>10</Minutes>
            <Driver><Name>Player</Name><isPlayer>1</isPlayer><Laps>1</Laps>
            <Lap num="1" et="0">50.0000</Lap>{overallPositionXml}{classPositionXml}{finishStatusXml}{carClassXml}</Driver>
            <Driver><Name>Other</Name><isPlayer>0</isPlayer><Laps>0</Laps></Driver>
            {stream}</{sessionTag}>
            </RaceResults></rFactorXML>
            """;
    }

    internal static EventDefinition Definition(params GoalDefinition[] goals) => new(
        Event, "Facts Event", EventType.Single, LicenseGrade.R, 0, [], OwnershipRequirements.None,
        [new StageDefinition(Stage, "Round", goals.Length == 0 ? [new GoalDefinition(FinishGoal, "Finish")] : goals)],
        []);

    internal static OfficialAttemptBinding Binding(
        SessionKind kind = SessionKind.Race, params GoalDefinition[] goals)
    {
        var content = FrozenOfficialEvent.Capture(Definition(goals), "rules-v0.5");
        var session = kind == SessionKind.Race ? RaceSession : QualifyingSession;
        return new OfficialAttemptBinding(Career, Event, Attempt, Stage, OfficialEntryIntent.LoadWeekend,
            Now, content, new string('A', 64), [new OfficialSessionBinding(session, kind)]);
    }

    internal static OfficialRunExecution Execution(
        SessionKind kind = SessionKind.Race,
        string? requiredTrackData = TrackData,
        string carClass = "GT3")
    {
        var setup = new OfficialRunSetup("season", "track-asset", "car-1", carClass, ["GT3"], 20, 80,
            [new OfficialSessionSetup(kind, ImmutableArray<LmuWeatherNode>.Empty,
                new LmuRoadState(LmuTrackRubber.Natural, LmuStandingWater.Dry),
                TimeSpan.FromMinutes(10), LmuRaceStartTime.Default)], 1);
        var baseline = new OfficialSaveBaselineRecord(@"C:\saves", DateTimeOffset.UnixEpoch, [],
            new string('B', 64), "lmu-save-match-v1", true, []);
        var mapping = new OfficialSaveSessionMapping(kind, "scene", "car", 10);
        var layout = requiredTrackData is null
            ? null
            : new OfficialLayoutMapping("test-layout", 3, "test-source", "test-rules", requiredTrackData);
        var eligibility = new OfficialExecutionEligibility("official-finality-v1", @"C:\saves",
            "mapping-v1", "config-digest", "Player", "car.VEH", baseline, [mapping], layout,
            new string('C', 64));
        return new OfficialRunExecution(Attempt, "facts-run", Now, setup, new string('D', 64), false,
            null, eligibility);
    }

    internal static async Task<LmuArchivedEvidence> ArchiveAsync(string root, string xml)
    {
        Directory.CreateDirectory(root);
        var source = Path.Combine(root, Guid.NewGuid().ToString("N") + ".xml");
        await File.WriteAllTextAsync(source, xml, new UTF8Encoding(false));
        var bytes = await File.ReadAllBytesAsync(source);
        var evidence = new LmuEvidenceFile(source, bytes.LongLength, File.GetLastWriteTimeUtc(source),
            Convert.ToHexString(SHA256.HashData(bytes)), "1.4000",
            xml.Contains("<Qualify", StringComparison.Ordinal) ? "Qualify" : "Race",
            new DateTime(2026, 1, 1, 12, 0, 0));
        return await new LmuEvidenceStore(root).ArchiveAsync("facts-run", evidence);
    }

    internal static async Task<VerifiedArchiveLease> LeaseAsync(string root, string xml)
    {
        var archived = await ArchiveAsync(root, xml);
        return await VerifiedArchiveLease.OpenAsync(new LmuEvidenceStore(root), archived);
    }

    internal static string Sequence(ImmutableArray<SafetyRecord> records) =>
        records.IsDefault
            ? ""
            : string.Concat(records.Select(record => record.Kind == SafetyRecordKind.Corner ? 'C' : 'X'));
}
