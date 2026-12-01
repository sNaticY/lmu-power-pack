using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using LMUPowerPack.Tests.Support;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.Compatibility;

/// <summary>
/// Fixed offline fixture for compatibility fences. Every identity and timestamp that can reach a
/// fingerprint is pinned here, so the expected digests are hardcoded from current behavior rather
/// than compared with a second computation of the same production helper.
/// </summary>
internal static class CompatibilityFixture
{
    internal static readonly CareerId Career = new("compat-career");
    internal static readonly EventId Event = new("compat-legacy-event");
    internal static readonly StageId Stage = new("compat-stage");
    internal static readonly AttemptId Attempt = new("compat-attempt");
    internal static readonly SessionId RaceSession = new("compat-session");
    internal static readonly StableGoalId FinishGoal = new("compat-goal-finish");
    internal static readonly StableGoalId OverallGoal = new("compat-goal-overall");
    internal static readonly StableGoalId PodiumGoal = new("compat-goal-podium");
    internal static readonly StableGoalId WinGoal = new("compat-goal-win");
    internal static readonly DateTime Now = new(2026, 10, 27, 12, 0, 0, DateTimeKind.Utc);
    internal static readonly Guid RequestId = new("11111111-1111-1111-1111-111111111111");

    internal const string RulesVersion = "rules-v0.5";

    // Existing authored content shapes: nullable/optional additions must not move this digest.
    // Captured from the current ContentFingerprint of Definition below.
    internal const string ContentDigestGolden = "FEE8D13A3FE0791A58F8A8290DC8C63A562620203E5B4555A8E9915977C7A95B";
    // Captured from the current FactsDigest of RaceFacts() below.
    internal const string FactsDigestGolden = "0EA13E156C8AE07F8FA2534343AAB3CA09D59C388F1AA2584BB59BBD6120358A";
    // Captured from the current RequestFingerprint of the pinned receipt built by CreateRunAsync.
    internal const string RequestFingerprintGolden = "E96E1B66AB3A87C2DBD3532224448254CD776557A8651AF7A0A88D635DF69C6E";

    internal static readonly IReadOnlyDictionary<StableGoalId, SyntheticGoalPredicate> Plan =
        new Dictionary<StableGoalId, SyntheticGoalPredicate>
        {
            [FinishGoal] = new(SyntheticGoalPredicateKind.Finished),
            [PodiumGoal] = new(SyntheticGoalPredicateKind.ClassPositionAtMost, 3),
            [WinGoal] = new(SyntheticGoalPredicateKind.ClassPositionAtMost, 1),
            [OverallGoal] = new(SyntheticGoalPredicateKind.Finished)
        };

    internal static OwnershipRequirements Requirements => OwnershipRequirements.Of(
        dlc: ["dlc-2", "dlc-1"], cars: ["car-1"], tracks: ["track-1"], seasons: ["season-1"], licenses: ["license-1"]);

    internal static Ownership Owned => Ownership.Of(
        dlc: ["dlc-2", "dlc-1"], cars: ["car-1"], tracks: ["track-1"], seasons: ["season-1"], licenses: ["license-1"]);

    internal static EventDefinition Definition => new(
        Event, "Compatibility Legacy Event", EventType.Single, LicenseGrade.R, 0, [], Requirements,
        [new StageDefinition(Stage, "Compatibility Stage",
            [new(FinishGoal, "Finish"), new(PodiumGoal, "Podium"), new(WinGoal, "Win", 2)])
        {
            RaceInfo = new("Venue", "Race", 10)
        }],
        [new GoalDefinition(OverallGoal, "Overall Finish", 3)]);

    internal static ContentCatalog Catalog => new([Definition]);

    // Fixed XML and fixed request fields make the review evidence fingerprint and setup hash fixed.
    internal const string RaceXml = """
        <rFactorXML><RaceResults><TimeString>2026/01/01 12:00:00</TimeString>
        <TrackVenue>Venue</TrackVenue><TrackEvent>Event</TrackEvent><GameVersion>1.4000</GameVersion>
        <Race><Minutes>10</Minutes><Driver><Name>Player</Name><isPlayer>1</isPlayer>
        <VehFile>car-1.VEH</VehFile><VehName>Car</VehName><CarClass>GT3</CarClass>
        <Position>4</Position><ClassPosition>1</ClassPosition><GridPos>8</GridPos><ClassGridPos>2</ClassGridPos>
        <FinishStatus>Finished Normally</FinishStatus><Laps>1</Laps></Driver></Race></RaceResults></rFactorXML>
        """;

    internal static SyntheticSessionFacts RaceFacts(int classPosition = 1) => new(
        SessionKind.Race,
        Enumerable.Repeat(new SafetyRecord(SafetyRecordKind.Corner), 10)
            .Concat(Enumerable.Repeat(new SafetyRecord(SafetyRecordKind.X), 2)).ToImmutableArray(),
        false, true, classPosition, FactSource.SyntheticFixture);

    private sealed class FixedBridge(string fixturePath) : ILmuBridge
    {
        public string SimulatorId => "LMU";

        public Task<LmuSimulatorStatus> ProbeAsync(CancellationToken ct) =>
            Task.FromResult(new LmuSimulatorStatus(true, "compat fixture"));

        public Task<LmuWeekendSetupReport> SetUpWeekendAsync(LmuWeekendSetupRequest request, CancellationToken ct) =>
            Task.FromResult(new LmuWeekendSetupReport(true, [],
                new[] { "Season", "Track", "Car", "Length", "Sessions", "AI difficulty" }
                    .Select(n => new LmuSettingCheck(n, "same", "same", LmuCheckStatus.Verified)).ToArray(),
                ["Event"]));

        public async Task<LmuCollectedSession> AwaitSessionResultAsync(LmuSessionExpectation expectation, CancellationToken ct)
        {
            Assert.Equal(SessionKind.Race, expectation.Kind);
            await File.WriteAllTextAsync(fixturePath, RaceXml, Encoding.UTF8);
            var bytes = await File.ReadAllBytesAsync(fixturePath, ct);
            return new LmuCollectedSession(new LmuSessionResult(1, false, 0, []), [],
                new LmuEvidenceFile(fixturePath, bytes.Length, File.GetLastWriteTimeUtc(fixturePath),
                    Convert.ToHexString(SHA256.HashData(bytes)), "1.4000", "Race", new DateTime(2026, 10, 27, 12, 0, 0)));
        }
    }

    private sealed class FixedLauncher : ILmuGameLauncher
    {
        public string SteamLaunchUri => "unused";
        public string? ResolveExecutablePath(string directory) => Path.Combine(directory, "LeMansUltimate.exe");
        public Task LaunchAsync(string directory, CancellationToken ct) =>
            throw new InvalidOperationException("No real launch is permitted by the compatibility fixture.");
    }

    /// <summary>
    /// Builds a synthetic race attempt whose deterministic identities are pinned after entry and
    /// before collection, so a committed receipt has a reproducible request fingerprint.
    /// </summary>
    internal static async Task<CompatibilityRun> CreateRunAsync(string root)
    {
        var directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var store = new OfficialCareerStore(directory);
        var evidence = new LmuEvidenceStore(directory);
        await store.CreateSyntheticAsync(Career, Owned);

        var entry = new OfficialEntryService(store, Catalog, () => Now);
        var initial = (await store.LoadAsync(Career))!;
        var bound = Assert.IsType<OfficialEntryResult.Bound>(
            await entry.BeginAsync(Career, Event, [SessionKind.Race], RulesVersion, initial.Revision));
        Assert.Equal(ContentDigestGolden, bound.Binding.ContentSha256);

        // OfficialEntryService creates random attempt/session ids. Re-pin both before evidence is
        // collected so the fixed XML + fixed ids fully determine the review and receipt identity.
        await store.MutateAsync<int>(Career, initial.Revision + 1, (current, _) =>
        {
            var binding = current.ActiveBinding ?? throw new InvalidOperationException("compat binding missing");
            var attempt = current.Career.ActiveAttempt ?? throw new InvalidOperationException("compat attempt missing");
            var nextBinding = binding with
            {
                AttemptId = Attempt,
                Sessions = [new OfficialSessionBinding(RaceSession, SessionKind.Race)]
            };
            var career = current.Career with { ActiveAttempt = attempt with { Id = Attempt } };
            return (current with
            {
                Career = career,
                ActiveBinding = nextBinding,
                Revision = checked(current.Revision + 1)
            }, 0);
        }, CancellationToken.None);
        var pinned = (await store.LoadAsync(Career))!;

        var settlement = new SyntheticSettlementHarness(store, evidence, () => Now.AddMinutes(2));
        await settlement.FreezeGoalPlanAsync(Career, Attempt, Plan, pinned.Revision);

        var settings = new LmuSettingsStore(directory);
        var install = Path.Combine(directory, "fake-install");
        Directory.CreateDirectory(install);
        await File.WriteAllTextAsync(Path.Combine(install, "LeMansUltimate.exe"), "fake; never executed");
        await settings.SaveAsync(LmuSettings.Default(1) with { InstallDirectory = install });

        var runs = new LmuRunStore(directory);
        var coordinator = new LmuAutomationCoordinator(
            new FixedBridge(Path.Combine(directory, "fixture.xml")), new FixedLauncher(), settings, runs, evidence);
        var official = new OfficialRunService(store, coordinator, runs, () => Now.AddMinutes(1));
        var current = (await store.LoadAsync(Career))!;
        var request = new LmuWeekendSetupRequest("compat-season", "compat-track", "car-1", "GT3", ["GT3"], 10, 80,
            [LmuSessionDefaults.Session(SessionKind.Race, TimeSpan.FromMinutes(10))], 1);
        await official.StartAsync(Career, Attempt, request, false, current.Revision);

        var afterStart = (await store.LoadAsync(Career))!;
        Assert.NotNull(afterStart.ActiveExecution);
        Assert.Single(afterStart.Reviews);
        return new(directory, store, settlement,
            new OfficialReviewService(store, evidence, () => Now.AddMinutes(2)));
    }

    internal static async Task<OfficialSettlementRecord> SettleAsync(CompatibilityRun run)
    {
        var snapshot = (await run.Store.LoadAsync(Career))!;
        var proposal = await run.Settlement.BuildProposalAsync(
            Career, Attempt, RaceSession, RequestId, RaceFacts(), snapshot.Revision);
        return await run.Settlement.CommitAsync(proposal);
    }
}

internal sealed record CompatibilityRun(
    string Directory,
    OfficialCareerStore Store,
    SyntheticSettlementHarness Settlement,
    OfficialReviewService Reviews)
{
    internal string SnapshotPath => Store.SnapshotPath(CompatibilityFixture.Career);
}
