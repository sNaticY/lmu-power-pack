using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using LMUPowerPack.Tests.Support;
using LMUPowerPack.Settlement.Finality;
using LMUPowerPack.Settlement.SaveRefresh;
using LMUPowerPack.Tests.Settlement.SaveRefresh;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.Finality;

public sealed class OfficialFinalityServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "opencode", "official-finality-tests", Guid.NewGuid().ToString("N"));
    private static readonly CareerId Career = new("official-finality");
    private static readonly EventId Event = new("finality-single");

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string RaceXml(string trackData = "Monza", string player = "Player",
        string vehicle = "car.VEH", string finish = "Finished Normally", int laps = 1)
    {
        var lapXml = string.Concat(Enumerable.Range(0, laps).Select(i =>
            $"<Lap num=\"{i + 1}\" et=\"{i * 100}.0\">1:30.000</Lap>"));
        return $"""
            <rFactorXML version="1.0"><RaceResults>
            <TimeString>2026/10/22 12:00:00</TimeString><TrackVenue>Monza</TrackVenue>
            <TrackEvent>Finality Test</TrackEvent><GameVersion>1.4000</GameVersion>
            <TrackData>{trackData}</TrackData>
            <Race><Minutes>10</Minutes><TimeString>2026/10/22 12:00:05</TimeString>
            <Stream />
            <Driver><Name>{player}</Name><isPlayer>1</isPlayer><VehFile>{vehicle}</VehFile>
            <VehName>Car</VehName><CarClass>GT3</CarClass><CarType>GT3</CarType>
            <Position>1</Position><ClassPosition>1</ClassPosition><GridPos>1</GridPos><ClassGridPos>1</ClassGridPos>
            <FinishStatus>{finish}</FinishStatus><Laps>{laps}</Laps><Pitstops>0</Pitstops>
            {lapXml}</Driver></Race></RaceResults></rFactorXML>
            """;
    }

    private static LmuWeekendSetupRequest Request() => new("wec2025", "track-1", "car-1", "LMGT3",
        ["GT3"], 20, 95, [LmuSessionDefaults.Session(SessionKind.Race, TimeSpan.FromMinutes(10))]);

    private sealed class FakeBridge(string fixturePath) : ILmuBridge
    {
        public string SimulatorId => "LMU";
        public string FixtureXml { get; set; } = RaceXml();
        public Func<CancellationToken, Task<LmuSimulatorStatus>> Probe { get; set; } =
            _ => Task.FromResult(new LmuSimulatorStatus(true, "ready"));
        public Task<LmuSimulatorStatus> ProbeAsync(CancellationToken ct) => Probe(ct);
        public Task<LmuWeekendSetupReport> SetUpWeekendAsync(LmuWeekendSetupRequest request, CancellationToken ct) =>
            Task.FromResult(new LmuWeekendSetupReport(true, [],
                new[] { "Season", "Track", "Car", "Length", "Sessions", "AI difficulty" }
                    .Select(n => new LmuSettingCheck(n, "same", "same", LmuCheckStatus.Verified)).ToArray(),
                ["Monza"]));
        public async Task<LmuCollectedSession> AwaitSessionResultAsync(LmuSessionExpectation expectation, CancellationToken ct)
        {
            await File.WriteAllTextAsync(fixturePath, FixtureXml, ct);
            var bytes = await File.ReadAllBytesAsync(fixturePath, ct);
            return new LmuCollectedSession(new LmuSessionResult(1, false, 0, []), [],
                new LmuEvidenceFile(fixturePath, bytes.Length, File.GetLastWriteTimeUtc(fixturePath),
                    Convert.ToHexString(SHA256.HashData(bytes)), "1.4000", "Race", new DateTime(2026, 10, 22, 12, 0, 0)));
        }
    }

    private sealed class FakeLauncher : ILmuGameLauncher
    {
        public string SteamLaunchUri => "unused";
        public string? ResolveExecutablePath(string installDirectory) => Path.Combine(installDirectory, "LeMansUltimate.exe");
        public Task LaunchAsync(string installDirectory, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>Observation succeeds, then the results directory set appears to change.</summary>
    private sealed class FlakyResultsService(OfficialCareerStore careers, LmuEvidenceStore evidence)
        : OfficialFinalityService(careers, evidence)
    {
        public int Calls { get; private set; }
        public bool FailAfterFirst { get; set; }

        internal override OfficialResultScan ScanResults(string root)
        {
            Calls++;
            return FailAfterFirst && Calls > 1
                ? new OfficialResultScan(false, root, [], ["SetChangedDuringScan"])
                : base.ScanResults(root);
        }
    }

    private sealed class FlakyStore(string directory) : OfficialCareerStore(directory)
    {
        public bool Armed { get; set; }
        public bool FailBeforeCommit { get; set; }

        protected override void CommitSnapshot(string tempPath, string targetPath, bool targetExists)
        {
            if (FailBeforeCommit)
            {
                FailBeforeCommit = false;
                throw new IOException("simulated pre-commit failure");
            }
            base.CommitSnapshot(tempPath, targetPath, targetExists);
            if (!Armed) return;
            Armed = false;
            throw new IOException("simulated post-commit failure");
        }
    }

    private sealed record Harness(string Directory, OfficialCareerStore Careers, LmuEvidenceStore Evidence,
        OfficialFinalityService Finality, OfficialAttemptBinding Binding, LmuRun Run, string SaveRoot,
        string ResultsRoot, FakeBridge Bridge, string InstallDirectory);

    private async Task<Harness> CreateAsync(bool eligible = true, bool createSaveRoot = true,
        bool layout = true, OfficialCareerStore? store = null, string? fixtureXml = null)
    {
        Directory.CreateDirectory(_root);
        var dir = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var careers = store ?? new OfficialCareerStore(dir);
        var runs = new LmuRunStore(dir);
        var settings = new LmuSettingsStore(dir);
        var install = Path.Combine(dir, "install");
        Directory.CreateDirectory(install);
        var resultsRoot = LmuResultWatcher.ResultsDirectoryFor(install);
        Directory.CreateDirectory(resultsRoot);
        await File.WriteAllTextAsync(Path.Combine(install, "LeMansUltimate.exe"), "fake; never executed");
        await settings.SaveAsync(LmuSettings.Default(1) with { InstallDirectory = install });

        var saveRoot = Path.Combine(dir, "saves");
        if (createSaveRoot)
        {
            Directory.CreateDirectory(Path.Combine(saveRoot, LmuSaveScanner.RaceWeekendDirectory));
            Directory.CreateDirectory(Path.Combine(saveRoot, LmuSaveScanner.BackupDirectory));
        }

        await careers.CreateAsync(Career, Ownership.Empty);
        var definition = new EventDefinition(Event, "Race", EventType.Single, LicenseGrade.R, 0, [], OwnershipRequirements.None,
            [new StageDefinition(new StageId("stage"), "Stage", []) { RaceInfo = new("Monza", "Race", 10) }], []);
        var entry = await new OfficialEntryService(careers, new ContentCatalog([definition])).BeginAsync(
            Career, Event, [SessionKind.Race], "rules-v0.5", 0);
        var binding = Assert.IsType<OfficialEntryResult.Bound>(entry).Binding;

        var bridge = new FakeBridge(Path.Combine(dir, "fixture.xml"));
        if (fixtureXml is not null) bridge.FixtureXml = fixtureXml;
        var evidence = new LmuEvidenceStore(dir);
        var coordinator = new LmuAutomationCoordinator(bridge, new FakeLauncher(), settings, runs, evidence,
            TimeSpan.FromSeconds(1));
        var service = new OfficialRunService(careers, coordinator, runs);
        LmuRun run;
        if (eligible)
        {
            var control = new OfficialExecutionControl(saveRoot, "test-mapping-v1", "freeze-v1",
                [new OfficialSaveSessionMapping(SessionKind.Race, "MONZAWEC", "Proton Competition 2025 #88:LM", 10)],
                "Player", "car.VEH",
                layout ? new OfficialLayoutMapping("monza-gp", 11, "manual-review", "lmu-real-facts-v1", "Monza") : null);
            run = await service.StartEligibleAsync(Career, binding.AttemptId, Request(), control, false, binding is null ? 0 : 1);
        }
        else
        {
            run = await service.StartAsync(Career, binding.AttemptId, Request(), false, 1);
        }
        var finality = new OfficialFinalityService(careers, evidence);
        return new(dir, careers, evidence, finality, binding!, run, saveRoot, resultsRoot, bridge, install);
    }

    private static async Task<OfficialCareerSnapshot> Snapshot(Harness harness) =>
        (await harness.Careers.LoadAsync(Career))!;

    private static string WriteSave(Harness harness, string name = "race.json", double et = 100,
        double raceTime = 10, string scene = "MONZAWEC", string vehicle = "Proton Competition 2025 #88:LM",
        string folder = "Race Weekend Saves")
    {
        var path = Path.Combine(harness.SaveRoot, folder, name);
        var json = LmuSaveTestData.InnerJson(sessionFinished: false, sessionET: et, scene: scene,
            vehicle: vehicle, raceTime: raceTime);
        File.WriteAllBytes(path, LmuSaveTestData.Envelope(json));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        return path;
    }

    private static async Task WriteResultAsync(Harness harness, string name, string xml)
    {
        var path = Path.Combine(harness.ResultsRoot, name);
        await File.WriteAllTextAsync(path, xml);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
    }

    private static async Task<OfficialReviewCase> CaptureReviewAsync(Harness harness)
    {
        var snapshot = await Snapshot(harness);
        return (await new OfficialReviewService(harness.Careers, harness.Evidence)
            .CapturePendingAsync(Career, snapshot.Revision)).Single();
    }

    [Fact]
    public async Task LegacySchemaIsReadWithoutRewriteAndLegacyExecutionHasNoEligibility()
    {
        var harness = await CreateAsync(eligible: false);
        var path = harness.Careers.SnapshotPath(Career);
        var before = await File.ReadAllBytesAsync(path);
        var snapshot = await Snapshot(harness);
        var after = await File.ReadAllBytesAsync(path);

        Assert.Equal(before, after);
        Assert.Equal(1, snapshot.SchemaVersion);
        Assert.Null(snapshot.ActiveExecution!.Eligibility);
        var json = System.Text.Encoding.UTF8.GetString(after);
        Assert.DoesNotContain("\"eligibility\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"finality\"", json, StringComparison.Ordinal);

        var result = await harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId, Guid.NewGuid(),
            snapshot.Revision);
        Assert.Equal(OfficialFinalityStatus.Blocked, result.Status);
        Assert.Contains("eligibility", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EligibleReservationWritesSchemaTwo()
    {
        var harness = await CreateAsync();
        var json = await File.ReadAllTextAsync(harness.Careers.SnapshotPath(Career));
        using var document = JsonDocument.Parse(json);
        Assert.Equal(2, document.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(OfficialFinalityVersions.ProtocolVersion,
            (await Snapshot(harness)).ActiveExecution!.Eligibility!.ProtocolVersion);
    }

    [Fact]
    public async Task UnknownSchemaThreeIsRejected()
    {
        var harness = await CreateAsync();
        var path = harness.Careers.SnapshotPath(Career);
        var json = await File.ReadAllTextAsync(path);
        await File.WriteAllTextAsync(path, json.Replace("\"schemaVersion\": 2", "\"schemaVersion\": 3"));
        var store = new OfficialCareerStore(harness.Directory);
        var ex = await Assert.ThrowsAsync<OfficialPersistenceException>(() => store.LoadAsync(Career));
        Assert.Equal(OfficialPersistenceError.UnknownSchemaVersion, ex.Error);
    }

    [Fact]
    public async Task SchemaOneWithP2StateIsRejectedInsteadOfDowngraded()
    {
        var harness = await CreateAsync();
        var path = harness.Careers.SnapshotPath(Career);
        var json = await File.ReadAllTextAsync(path);
        await File.WriteAllTextAsync(path, json.Replace("\"schemaVersion\": 2", "\"schemaVersion\": 1"));
        var store = new OfficialCareerStore(harness.Directory);
        var ex = await Assert.ThrowsAsync<OfficialPersistenceException>(() => store.LoadAsync(Career));
        Assert.Equal(OfficialPersistenceError.CorruptFile, ex.Error);
    }

    [Fact]
    public async Task NormalFinishStoresFinalityWithoutTouchingLedgerOrRewards()
    {
        var harness = await CreateAsync();
        var before = await Snapshot(harness);
        Assert.True(harness.Run.Status == LmuRunStatus.EvidenceCaptured, harness.Run.Detail ?? harness.Run.Status.ToString());
        Assert.True(before.ActiveExecution!.Checkpoint is not null, "checkpoint missing");
        Assert.True(before.ActiveExecution.Checkpoint!.Sessions.Any(s => s.Kind == SessionKind.Race && s.Status == LmuRunSessionStatus.Collected),
            string.Join(",", before.ActiveExecution.Checkpoint.Sessions.Select(s => $"{s.Kind}:{s.Status}")));
        var result = await harness.Finality.AssessNormalFinalityAsync(Career, harness.Binding.AttemptId,
            harness.Binding.Sessions.Single().SessionId, Guid.NewGuid(), before.Revision);

        Assert.True(result.Status == OfficialFinalityStatus.Applied, result.Reason);
        Assert.Equal("Finished Normally", result.FinishStatus);
        Assert.True(result.SafetyFactsReady, "finality safety facts not ready");
        var after = await Snapshot(harness);
        Assert.Single(after.Finality!.Finalities);
        Assert.Empty(after.SafetyLedger);
        Assert.Empty(after.Settlements);
        Assert.Empty(after.Career.ClaimedGoals);
        Assert.Equal(before.Safety.GradeScore, after.Safety.GradeScore);
        Assert.Equal(2.5m, after.Safety.GradeScore);
    }

    [Fact]
    public async Task MissingSafetyFactsStillStoreFinalityButNotRewards()
    {
        var harness = await CreateAsync(layout: false);
        var before = await Snapshot(harness);
        var result = await harness.Finality.AssessNormalFinalityAsync(Career, harness.Binding.AttemptId,
            harness.Binding.Sessions.Single().SessionId, Guid.NewGuid(), before.Revision);

        Assert.Equal(OfficialFinalityStatus.Applied, result.Status);
        Assert.False(result.SafetyFactsReady);
        var after = await Snapshot(harness);
        Assert.Empty(after.SafetyLedger);
        Assert.Empty(after.Settlements);
        Assert.Equal(before.Career.Participation, after.Career.Participation);
        Assert.Equal(before.Career.Stages, after.Career.Stages);
        Assert.False(after.SyntheticFixture);
        Assert.Null(after.SyntheticGoalPlan);
    }

    [Fact]
    public async Task IncompleteBaselineAllowsNormalFinishButNeverSaveActions()
    {
        var harness = await CreateAsync(createSaveRoot: false);
        var snapshot = await Snapshot(harness);
        var refresh = await harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId, Guid.NewGuid(),
            snapshot.Revision);
        Assert.Equal(OfficialFinalityStatus.Applied, refresh.Status);
        Assert.All(refresh.Sessions, session =>
        {
            Assert.False(session.CanSaveProgress);
            Assert.False(session.CanConfirmFinalDnf);
        });

        var decision = await harness.Finality.DecideSaveAsync(Career, harness.Binding.AttemptId,
            harness.Binding.Sessions.Single().SessionId, Guid.NewGuid(), refresh.Revision, refresh.RefreshId!,
            OfficialSaveDecisionKind.FinalDnf, "user confirmed DNF");
        Assert.Equal(OfficialFinalityStatus.Blocked, decision.Status);

        var finality = await harness.Finality.AssessNormalFinalityAsync(Career, harness.Binding.AttemptId,
            harness.Binding.Sessions.Single().SessionId, Guid.NewGuid(), decision.Revision);
        Assert.Equal(OfficialFinalityStatus.Applied, finality.Status);
    }

    [Fact]
    public async Task UniqueSaveAllowsSaveProgressAndRetainsOnlyAReference()
    {
        var harness = await CreateAsync();
        var path = WriteSave(harness);
        var snapshot = await Snapshot(harness);
        var refresh = await harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId, Guid.NewGuid(),
            snapshot.Revision);
        var session = Assert.Single(refresh.Sessions);
        Assert.True(session.CanSaveProgress);
        Assert.Equal("UniqueMatch", session.Outcome);

        var decision = await harness.Finality.DecideSaveAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), refresh.Revision, refresh.RefreshId!, OfficialSaveDecisionKind.SaveProgress,
            "pause and save");
        Assert.Equal(OfficialFinalityStatus.Applied, decision.Status);
        var after = await Snapshot(harness);
        var receipt = Assert.Single(after.Finality!.SaveDecisions);
        Assert.Equal(OfficialSaveDecisionKind.SaveProgress, receipt.Decision);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path))), receipt.SaveSha256);
        Assert.Equal(100, receipt.SessionElapsedTime);
        Assert.Empty(after.SafetyLedger);
        Assert.Empty(after.Settlements);
    }

    [Fact]
    public async Task FinalDnfRequiresACompleteEmptyEnumeration()
    {
        var harness = await CreateAsync(fixtureXml: RaceXml(finish: "DNF"));
        var snapshot = await Snapshot(harness);
        var refresh = await harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId, Guid.NewGuid(),
            snapshot.Revision);
        var session = Assert.Single(refresh.Sessions);
        Assert.True(session.CanConfirmFinalDnf);
        var decision = await harness.Finality.DecideSaveAsync(Career, harness.Binding.AttemptId, session.SessionId,
            Guid.NewGuid(), refresh.Revision, refresh.RefreshId!, OfficialSaveDecisionKind.FinalDnf, "no save; DNF");
        Assert.Equal(OfficialFinalityStatus.Applied, decision.Status);

        var normal = await harness.Finality.AssessNormalFinalityAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), decision.Revision);
        Assert.Equal(OfficialFinalityStatus.Blocked, normal.Status);
    }

    [Fact]
    public async Task CorruptOrAmbiguousSavesBlockBothActions()
    {
        var harness = await CreateAsync();
        var bad = Path.Combine(harness.SaveRoot, LmuSaveScanner.RaceWeekendDirectory, "bad.json");
        await File.WriteAllBytesAsync(bad, "not a save"u8.ToArray());
        File.SetLastWriteTimeUtc(bad, DateTime.UtcNow);
        var snapshot = await Snapshot(harness);
        var corrupt = await harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId, Guid.NewGuid(),
            snapshot.Revision);
        Assert.Equal("Corrupt", Assert.Single(corrupt.Sessions).Outcome);
        Assert.False(corrupt.Sessions[0].CanSaveProgress);
        Assert.False(corrupt.Sessions[0].CanConfirmFinalDnf);

        File.Delete(bad);
        WriteSave(harness, "one.json");
        WriteSave(harness, "two.json");
        var ambiguous = await harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId, Guid.NewGuid(),
            corrupt.Revision);
        Assert.Equal("Ambiguous", Assert.Single(ambiguous.Sessions).Outcome);
        Assert.False(ambiguous.Sessions[0].CanSaveProgress);
        Assert.False(ambiguous.Sessions[0].CanConfirmFinalDnf);
    }

    [Fact]
    public async Task SaveSetChangeAfterRefreshBlocksTheDecision()
    {
        var harness = await CreateAsync();
        WriteSave(harness, "one.json");
        var snapshot = await Snapshot(harness);
        var refresh = await harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId, Guid.NewGuid(),
            snapshot.Revision);
        Assert.True(refresh.Sessions[0].CanSaveProgress);

        WriteSave(harness, "two.json", et: 120);
        var decision = await harness.Finality.DecideSaveAsync(Career, harness.Binding.AttemptId,
            refresh.Sessions[0].SessionId, Guid.NewGuid(), refresh.Revision, refresh.RefreshId!,
            OfficialSaveDecisionKind.SaveProgress, "stale");
        Assert.Equal(OfficialFinalityStatus.Blocked, decision.Status);
        Assert.Contains("changed", decision.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty((await Snapshot(harness)).Finality!.SaveDecisions);
    }

    [Fact]
    public async Task SaveProgressThenBranchCaptureLeavesReviewEvidenceUnchanged()
    {
        var harness = await CreateAsync();
        var review = await CaptureReviewAsync(harness);
        var reviewFingerprint = OfficialCareerStore.PayloadFingerprint(review);
        WriteSave(harness);
        var snapshot = await Snapshot(harness);
        var refresh = await harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId, Guid.NewGuid(),
            snapshot.Revision);
        var session = Assert.Single(refresh.Sessions);
        var saveDecision = await harness.Finality.DecideSaveAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), refresh.Revision, refresh.RefreshId!,
            OfficialSaveDecisionKind.SaveProgress, "pause");
        Assert.Equal(OfficialFinalityStatus.Applied, saveDecision.Status);

        var observation = await harness.Finality.BeginResumeObservationAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), saveDecision.Revision);
        Assert.Equal(OfficialFinalityStatus.Applied, observation.Status);

        await WriteResultAsync(harness, "finish.xml", RaceXml(laps: 2));
        var capture = await harness.Finality.CaptureResumeEvidenceAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), observation.ObservationId!, observation.Revision);
        Assert.Equal(OfficialFinalityStatus.Applied, capture.Status);
        Assert.True(capture.SafetyFactsReady);
        Assert.Equal(2, capture.EvidenceCount);

        var afterCapture = await Snapshot(harness);
        Assert.Equal(reviewFingerprint, OfficialCareerStore.PayloadFingerprint(afterCapture.Reviews.Single()));
        Assert.Equal(review.Decisions.Length, afterCapture.Reviews.Single().Decisions.Length);
        Assert.Single(afterCapture.Finality!.Branches);
        Assert.Empty(afterCapture.SafetyLedger);

        var finality = await harness.Finality.AssessNormalFinalityAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), capture.Revision);
        Assert.Equal(OfficialFinalityStatus.Applied, finality.Status);
        Assert.True(finality.FromResumeBranch);
        var afterFinality = await Snapshot(harness);
        Assert.Equal(reviewFingerprint, OfficialCareerStore.PayloadFingerprint(afterFinality.Reviews.Single()));
        Assert.Equal(review.Decisions.Length, afterFinality.Reviews.Single().Decisions.Length);
        Assert.Empty(afterFinality.Settlements);
    }

    [Fact]
    public async Task CaptureRequiresAChangeInsideTheFrozenResultsRootAndCheckpoint()
    {
        var harness = await CreateAsync();
        WriteSave(harness);
        var snapshot = await Snapshot(harness);
        var refresh = await harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId, Guid.NewGuid(),
            snapshot.Revision);
        var session = refresh.Sessions[0];
        var saveDecision = await harness.Finality.DecideSaveAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), refresh.Revision, refresh.RefreshId!,
            OfficialSaveDecisionKind.SaveProgress, "pause");
        var observation = await harness.Finality.BeginResumeObservationAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), saveDecision.Revision);

        await File.WriteAllTextAsync(Path.Combine(harness.Directory, "outside.xml"), RaceXml(laps: 2));
        var outside = await harness.Finality.CaptureResumeEvidenceAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), observation.ObservationId!, observation.Revision);
        Assert.Equal(OfficialFinalityStatus.Blocked, outside.Status);

        await WriteResultAsync(harness, "finish.xml", RaceXml(player: "Other Driver"));
        var wrongIdentity = await harness.Finality.CaptureResumeEvidenceAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), observation.ObservationId!, outside.Revision);
        Assert.Equal(OfficialFinalityStatus.Blocked, wrongIdentity.Status);
        Assert.Contains("identity", wrongIdentity.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StaleRevisionRefreshAndDecisionAreBlocked()
    {
        var harness = await CreateAsync();
        WriteSave(harness);
        var snapshot = await Snapshot(harness);
        var refresh = await harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId, Guid.NewGuid(),
            snapshot.Revision);
        Assert.Equal(OfficialFinalityStatus.Applied, refresh.Status);
        var stale = await harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId, Guid.NewGuid(),
            snapshot.Revision);
        Assert.Equal(OfficialFinalityStatus.Blocked, stale.Status);

        var second = await harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId, Guid.NewGuid(),
            refresh.Revision);
        Assert.Equal(OfficialFinalityStatus.Applied, second.Status);
        var decision = await harness.Finality.DecideSaveAsync(Career, harness.Binding.AttemptId,
            refresh.Sessions[0].SessionId, Guid.NewGuid(), second.Revision, refresh.RefreshId!,
            OfficialSaveDecisionKind.SaveProgress, "stale refresh");
        Assert.Equal(OfficialFinalityStatus.Blocked, decision.Status);
        var staleRevision = await harness.Finality.DecideSaveAsync(Career, harness.Binding.AttemptId,
            refresh.Sessions[0].SessionId, Guid.NewGuid(), refresh.Revision, second.RefreshId!,
            OfficialSaveDecisionKind.SaveProgress, "stale revision");
        Assert.Equal(OfficialFinalityStatus.Blocked, staleRevision.Status);
    }

    [Fact]
    public async Task RefreshIsIdempotentButSameRequestIdWithDifferentSemanticsIsRejected()
    {
        var harness = await CreateAsync();
        WriteSave(harness);
        var snapshot = await Snapshot(harness);
        var requestId = Guid.NewGuid();
        var first = await harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId, requestId, snapshot.Revision);
        Assert.Equal(OfficialFinalityStatus.Applied, first.Status);
        var replay = await harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId, requestId, first.Revision);
        Assert.Equal(OfficialFinalityStatus.Replayed, replay.Status);
        Assert.Equal(first.RefreshId, replay.RefreshId);
        Assert.Equal(first.Revision, replay.Revision);

        var misuse = await harness.Finality.DecideSaveAsync(Career, harness.Binding.AttemptId,
            first.Sessions[0].SessionId, requestId, replay.Revision, first.RefreshId!,
            OfficialSaveDecisionKind.SaveProgress, "same id");
        Assert.Equal(OfficialFinalityStatus.Blocked, misuse.Status);
    }

    [Fact]
    public async Task PostCommitFailureRetryReturnsTheOriginalReceipt()
    {
        var store = new FlakyStore(Path.Combine(_root, Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(store.DirectoryPath);
        var harness = await CreateAsync(store: store);
        store.Armed = true;
        var snapshot = await Snapshot(harness);
        var requestId = Guid.NewGuid();
        await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId, requestId, snapshot.Revision));

        var retry = await harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId, requestId, snapshot.Revision);
        Assert.Equal(OfficialFinalityStatus.Replayed, retry.Status);
        Assert.Single((await Snapshot(harness)).Finality!.Refreshes);
    }

    [Fact]
    public async Task AllFinalityOperationsReplayExactlyAndRejectDifferentSemantics()
    {
        var harness = await CreateAsync();
        WriteSave(harness);
        var snapshot = await Snapshot(harness);
        var refreshRequest = Guid.NewGuid();
        var decisionRequest = Guid.NewGuid();
        var observationRequest = Guid.NewGuid();
        var captureRequest = Guid.NewGuid();
        var finalityRequest = Guid.NewGuid();

        var refresh = await harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId, refreshRequest,
            snapshot.Revision);
        var session = refresh.Sessions[0];
        var decision = await harness.Finality.DecideSaveAsync(Career, harness.Binding.AttemptId, session.SessionId,
            decisionRequest, refresh.Revision, refresh.RefreshId!, OfficialSaveDecisionKind.SaveProgress, "pause");
        var observation = await harness.Finality.BeginResumeObservationAsync(Career, harness.Binding.AttemptId,
            session.SessionId, observationRequest, decision.Revision);
        await WriteResultAsync(harness, "finish.xml", RaceXml(laps: 2));
        var capture = await harness.Finality.CaptureResumeEvidenceAsync(Career, harness.Binding.AttemptId,
            session.SessionId, captureRequest, observation.ObservationId!, observation.Revision);
        var finality = await harness.Finality.AssessNormalFinalityAsync(Career, harness.Binding.AttemptId,
            session.SessionId, finalityRequest, capture.Revision);
        Assert.Equal(OfficialFinalityStatus.Applied, finality.Status);

        var replayRefresh = await harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId,
            refreshRequest, finality.Revision);
        var replayDecision = await harness.Finality.DecideSaveAsync(Career, harness.Binding.AttemptId,
            session.SessionId, decisionRequest, finality.Revision, refresh.RefreshId!,
            OfficialSaveDecisionKind.SaveProgress, "pause");
        var replayObservation = await harness.Finality.BeginResumeObservationAsync(Career, harness.Binding.AttemptId,
            session.SessionId, observationRequest, finality.Revision);
        var replayCapture = await harness.Finality.CaptureResumeEvidenceAsync(Career, harness.Binding.AttemptId,
            session.SessionId, captureRequest, observation.ObservationId!, finality.Revision);
        var replayFinality = await harness.Finality.AssessNormalFinalityAsync(Career, harness.Binding.AttemptId,
            session.SessionId, finalityRequest, finality.Revision);
        Assert.All([replayRefresh.Status, replayDecision.Status, replayObservation.Status, replayCapture.Status,
            replayFinality.Status], status => Assert.Equal(OfficialFinalityStatus.Replayed, status));

        var misuseDecision = await harness.Finality.DecideSaveAsync(Career, harness.Binding.AttemptId,
            session.SessionId, decisionRequest, finality.Revision, refresh.RefreshId!,
            OfficialSaveDecisionKind.FinalDnf, "different semantics");
        var misuseCapture = await harness.Finality.CaptureResumeEvidenceAsync(Career, harness.Binding.AttemptId,
            session.SessionId, captureRequest, observation.ObservationId! + "-other", finality.Revision);
        var misuseObservation = await harness.Finality.BeginResumeObservationAsync(Career, harness.Binding.AttemptId,
            new SessionId("other-session"), observationRequest, finality.Revision);
        var misuseFinality = await harness.Finality.AssessNormalFinalityAsync(Career, harness.Binding.AttemptId,
            new SessionId("other-session"), finalityRequest, finality.Revision);
        Assert.Equal(OfficialFinalityStatus.Blocked, misuseDecision.Status);
        Assert.Equal(OfficialFinalityStatus.Blocked, misuseCapture.Status);
        Assert.Equal(OfficialFinalityStatus.Blocked, misuseObservation.Status);
        Assert.Equal(OfficialFinalityStatus.Blocked, misuseFinality.Status);

        var after = await Snapshot(harness);
        Assert.Single(after.Finality!.Refreshes);
        Assert.Single(after.Finality.SaveDecisions);
        Assert.Single(after.Finality.Observations);
        Assert.Single(after.Finality.Branches);
        Assert.Single(after.Finality.Finalities);
    }

    [Fact]
    public async Task RejectedReviewBlocksNormalFinality()
    {
        var harness = await CreateAsync();
        var review = await CaptureReviewAsync(harness);
        var reviews = new OfficialReviewService(harness.Careers, harness.Evidence);
        var snapshot = await Snapshot(harness);
        var verified = await reviews.VerifyAsync(Career, review.Id, snapshot.Revision);
        snapshot = await Snapshot(harness);
        await reviews.DecideAsync(Career, new OfficialReviewDecisionRequest(Guid.NewGuid(), verified.Id,
            verified.SubjectFingerprint, verified.Evaluation!.Fingerprint, verified.Version, snapshot.Revision,
            OfficialReviewDecisionKind.Reject, "reject this evidence"));
        snapshot = await Snapshot(harness);
        Assert.Equal(OfficialReviewStatus.Rejected, snapshot.Reviews.Single().Status);

        var result = await harness.Finality.AssessNormalFinalityAsync(Career, harness.Binding.AttemptId,
            harness.Binding.Sessions.Single().SessionId, Guid.NewGuid(), snapshot.Revision);
        Assert.Equal(OfficialFinalityStatus.Blocked, result.Status);
        Assert.True(snapshot.Finality is null || snapshot.Finality.Finalities.IsEmpty);
    }

    [Fact]
    public async Task PreCommitFailureLeavesNoReceiptAndRetryAppliesOnce()
    {
        var store = new FlakyStore(Path.Combine(_root, Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(store.DirectoryPath);
        var harness = await CreateAsync(store: store);
        var snapshot = await Snapshot(harness);
        store.FailBeforeCommit = true;
        var requestId = Guid.NewGuid();
        await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId, requestId, snapshot.Revision));
        Assert.True((await Snapshot(harness)).Finality is null);

        var retry = await harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId, requestId,
            snapshot.Revision);
        Assert.Equal(OfficialFinalityStatus.Applied, retry.Status);
        Assert.Single((await Snapshot(harness)).Finality!.Refreshes);
    }

    [Fact]
    public async Task ModifiedArchiveBlocksFinalityAssessment()
    {
        var harness = await CreateAsync();
        WriteSave(harness);
        var snapshot = await Snapshot(harness);
        var refresh = await harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId, Guid.NewGuid(),
            snapshot.Revision);
        var session = refresh.Sessions[0];
        var saveDecision = await harness.Finality.DecideSaveAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), refresh.Revision, refresh.RefreshId!,
            OfficialSaveDecisionKind.SaveProgress, "pause");
        var observation = await harness.Finality.BeginResumeObservationAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), saveDecision.Revision);
        await WriteResultAsync(harness, "finish.xml", RaceXml(laps: 2));
        var capture = await harness.Finality.CaptureResumeEvidenceAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), observation.ObservationId!, observation.Revision);
        Assert.Equal(OfficialFinalityStatus.Applied, capture.Status);

        var snapshotAfter = await Snapshot(harness);
        var branch = snapshotAfter.Finality!.Branches.Single();
        var archive = harness.Evidence.ArchivePathFor(harness.Run.RunId, branch.LeafSha256);
        await File.WriteAllTextAsync(archive, RaceXml(laps: 2) + " ");
        var finality = await harness.Finality.AssessNormalFinalityAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), snapshotAfter.Revision);
        Assert.Equal(OfficialFinalityStatus.Blocked, finality.Status);
        Assert.Contains("verified", finality.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UnresolvedReviewConflictBlocksNormalFinality()
    {
        var harness = await CreateAsync();
        var review = await CaptureReviewAsync(harness);
        var conflictBytes = System.Text.Encoding.UTF8.GetBytes(RaceXml(laps: 2));
        var conflictPath = Path.Combine(harness.Directory, "conflict.xml");
        await File.WriteAllBytesAsync(conflictPath, conflictBytes);
        var archive = await harness.Evidence.ArchiveAsync(harness.Run.RunId,
            new LmuEvidenceFile(conflictPath, conflictBytes.Length, File.GetLastWriteTimeUtc(conflictPath),
                Convert.ToHexString(SHA256.HashData(conflictBytes)), "1.4000", "Race", DateTime.UtcNow));
        var snapshot = await Snapshot(harness);
        await harness.Careers.MutateAsync(Career, snapshot.Revision, (current, _) =>
        {
            var target = current.Reviews.Single(r => r.Id == review.Id);
            var next = target with
            {
                Conflicts = target.Conflicts.Add(new OfficialReviewEvidence("other-run", archive,
                    OfficialReviewCapture.EvidenceFingerprint(archive))),
                Status = OfficialReviewStatus.PendingAdjudication, Evaluation = null,
                Version = target.Version + 1
            };
            return (current with
            {
                Reviews = current.Reviews.Select(r => r.Id == target.Id ? next : r).ToImmutableArray(),
                Revision = current.Revision + 1
            }, true);
        }, CancellationToken.None);

        var revised = await Snapshot(harness);
        var result = await harness.Finality.AssessNormalFinalityAsync(Career, harness.Binding.AttemptId,
            harness.Binding.Sessions.Single().SessionId, Guid.NewGuid(), revised.Revision);
        Assert.Equal(OfficialFinalityStatus.Blocked, result.Status);
        Assert.Contains("conflict", result.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.True(revised.Finality is null || revised.Finality.Finalities.IsEmpty);
    }

    [Fact]
    public async Task DeletedArchiveBlocksFinalityAssessment()
    {
        var harness = await CreateAsync();
        WriteSave(harness);
        var snapshot = await Snapshot(harness);
        var refresh = await harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId, Guid.NewGuid(),
            snapshot.Revision);
        var session = refresh.Sessions[0];
        var saveDecision = await harness.Finality.DecideSaveAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), refresh.Revision, refresh.RefreshId!,
            OfficialSaveDecisionKind.SaveProgress, "pause");
        var observation = await harness.Finality.BeginResumeObservationAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), saveDecision.Revision);
        await WriteResultAsync(harness, "finish.xml", RaceXml(laps: 2));
        var capture = await harness.Finality.CaptureResumeEvidenceAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), observation.ObservationId!, observation.Revision);
        Assert.Equal(OfficialFinalityStatus.Applied, capture.Status);

        var afterCapture = await Snapshot(harness);
        var branch = afterCapture.Finality!.Branches.Single();
        File.Delete(harness.Evidence.ArchivePathFor(harness.Run.RunId, branch.LeafSha256));
        var finality = await harness.Finality.AssessNormalFinalityAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), afterCapture.Revision);
        Assert.Equal(OfficialFinalityStatus.Blocked, finality.Status);
        Assert.Contains("verified", finality.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty((await Snapshot(harness)).Finality!.Finalities);
    }

    [Fact]
    public async Task ResultsSetChangeAfterObservationBlocksCapture()
    {
        var harness = await CreateAsync();
        WriteSave(harness);
        var service = new FlakyResultsService(harness.Careers, harness.Evidence);
        var snapshot = await Snapshot(harness);
        var refresh = await service.RefreshSavesAsync(Career, harness.Binding.AttemptId, Guid.NewGuid(),
            snapshot.Revision);
        var session = refresh.Sessions[0];
        var saveDecision = await service.DecideSaveAsync(Career, harness.Binding.AttemptId, session.SessionId,
            Guid.NewGuid(), refresh.Revision, refresh.RefreshId!, OfficialSaveDecisionKind.SaveProgress, "pause");
        var observation = await service.BeginResumeObservationAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), saveDecision.Revision);
        Assert.Equal(OfficialFinalityStatus.Applied, observation.Status);

        service.FailAfterFirst = true;
        await WriteResultAsync(harness, "finish.xml", RaceXml(laps: 2));
        var capture = await service.CaptureResumeEvidenceAsync(Career, harness.Binding.AttemptId, session.SessionId,
            Guid.NewGuid(), observation.ObservationId!, observation.Revision);
        Assert.Equal(OfficialFinalityStatus.Blocked, capture.Status);
        Assert.Contains("incomplete", capture.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty((await Snapshot(harness)).Finality!.Branches);
    }

    [Fact]
    public async Task ChangedResultOlderThanEverySaveCheckpointIsRejected()
    {
        var harness = await CreateAsync();
        WriteSave(harness);
        var snapshot = await Snapshot(harness);
        var refresh = await harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId, Guid.NewGuid(),
            snapshot.Revision);
        var session = refresh.Sessions[0];
        var saveDecision = await harness.Finality.DecideSaveAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), refresh.Revision, refresh.RefreshId!,
            OfficialSaveDecisionKind.SaveProgress, "pause");
        var observation = await harness.Finality.BeginResumeObservationAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), saveDecision.Revision);

        await WriteResultAsync(harness, "finish.xml", RaceXml(laps: 2));
        File.SetLastWriteTimeUtc(Path.Combine(harness.ResultsRoot, "finish.xml"),
            DateTime.UtcNow.AddHours(-1));
        var capture = await harness.Finality.CaptureResumeEvidenceAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), observation.ObservationId!, observation.Revision);
        Assert.Equal(OfficialFinalityStatus.Blocked, capture.Status);
        Assert.Contains("checkpoint", capture.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty((await Snapshot(harness)).Finality!.Branches);
    }

    [Fact]
    public async Task UnreadableChangedResultBlocksCapture()
    {
        var harness = await CreateAsync();
        WriteSave(harness);
        var snapshot = await Snapshot(harness);
        var refresh = await harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId, Guid.NewGuid(),
            snapshot.Revision);
        var session = refresh.Sessions[0];
        var saveDecision = await harness.Finality.DecideSaveAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), refresh.Revision, refresh.RefreshId!,
            OfficialSaveDecisionKind.SaveProgress, "pause");
        var observation = await harness.Finality.BeginResumeObservationAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), saveDecision.Revision);

        await WriteResultAsync(harness, "finish.xml", "not a result document");
        var capture = await harness.Finality.CaptureResumeEvidenceAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), observation.ObservationId!, observation.Revision);
        Assert.Equal(OfficialFinalityStatus.Blocked, capture.Status);
        Assert.Contains("could not be parsed", capture.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty((await Snapshot(harness)).Finality!.Branches);
    }

    [Fact]
    public async Task StoreRejectsArbitraryParentsAndBaselineAfterDispatch()
    {
        var harness = await CreateAsync();
        var snapshot = await Snapshot(harness);
        var execution = snapshot.ActiveExecution!;

        var crossRoot = execution.Eligibility! with { SaveRoot = Path.Combine(harness.Directory, "other-root") };
        crossRoot = crossRoot with { Fingerprint = OfficialFinalityFingerprints.Eligibility(crossRoot) };
        var rootEx = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            harness.Careers.MutateAsync(Career, snapshot.Revision, (current, _) => (current with
            {
                ActiveExecution = execution with { Eligibility = crossRoot },
                Revision = current.Revision + 1
            }, true), CancellationToken.None));
        Assert.Equal(OfficialPersistenceError.CorruptFile, rootEx.Error);

        var afterStart = execution.Eligibility! with
        {
            Baseline = execution.Eligibility.Baseline with
            {
                CapturedAtUtc = new DateTimeOffset(execution.RequestedAtUtc.AddHours(1))
            }
        };
        afterStart = afterStart with { Fingerprint = OfficialFinalityFingerprints.Eligibility(afterStart) };
        var baselineEx = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            harness.Careers.MutateAsync(Career, snapshot.Revision, (current, _) => (current with
            {
                ActiveExecution = execution with { Eligibility = afterStart },
                Revision = current.Revision + 1
            }, true), CancellationToken.None));
        Assert.Equal(OfficialPersistenceError.CorruptFile, baselineEx.Error);

        WriteSave(harness);
        var current = await Snapshot(harness);
        var refresh = await harness.Finality.RefreshSavesAsync(Career, harness.Binding.AttemptId, Guid.NewGuid(),
            current.Revision);
        var session = refresh.Sessions[0];
        var decision = await harness.Finality.DecideSaveAsync(Career, harness.Binding.AttemptId, session.SessionId,
            Guid.NewGuid(), refresh.Revision, refresh.RefreshId!, OfficialSaveDecisionKind.SaveProgress, "pause");
        var observation = await harness.Finality.BeginResumeObservationAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), decision.Revision);
        await WriteResultAsync(harness, "finish.xml", RaceXml(laps: 2));
        var capture = await harness.Finality.CaptureResumeEvidenceAsync(Career, harness.Binding.AttemptId,
            session.SessionId, Guid.NewGuid(), observation.ObservationId!, observation.Revision);
        Assert.Equal(OfficialFinalityStatus.Applied, capture.Status);

        var withBranch = await Snapshot(harness);
        var branch = withBranch.Finality!.Branches.Single();
        var badCheckpoint = branch.Checkpoints.Single() with { ParentEvidenceSha256 = new string('0', 64) };
        var badBranch = branch with { Checkpoints = [badCheckpoint] };
        badBranch = badBranch with { BranchId = OfficialFinalityFingerprints.Branch(badBranch) };
        var branchEx = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            harness.Careers.MutateAsync(Career, withBranch.Revision, (snapshot2, _) => (snapshot2 with
            {
                Finality = snapshot2.Finality! with { Branches = [badBranch] },
                Revision = snapshot2.Revision + 1
            }, true), CancellationToken.None));
        Assert.Equal(OfficialPersistenceError.CorruptFile, branchEx.Error);
    }
}
