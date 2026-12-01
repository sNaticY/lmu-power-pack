using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using LMUPowerPack.Tests.Support;
using Xunit;

namespace LMUPowerPack.Tests.Settlement;

public sealed class SyntheticSettlementTests : IDisposable
{
    private readonly string _dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Temp", "opencode", "synthetic-settlement-tests", Guid.NewGuid().ToString("N"));
    private static readonly CareerId A = new("career-a");
    private static readonly CareerId B = new("career-b");
    private static readonly EventId Event = new("event");
    private static readonly StageId Stage = new("stage");
    private static readonly StableGoalId FinishGoal = new("goal-finish");
    private static readonly StableGoalId PodiumGoal = new("goal-podium");
    private static readonly StableGoalId WinGoal = new("goal-win");
    private static readonly DateTime Now = new(2026, 10, 22, 12, 0, 0, DateTimeKind.Utc);

    private static readonly IReadOnlyDictionary<StableGoalId, SyntheticGoalPredicate> Plan =
        new Dictionary<StableGoalId, SyntheticGoalPredicate>
        {
            [FinishGoal] = new(SyntheticGoalPredicateKind.Finished),
            [PodiumGoal] = new(SyntheticGoalPredicateKind.ClassPositionAtMost, 3),
            [WinGoal] = new(SyntheticGoalPredicateKind.ClassPositionAtMost, 1)
        };

    private static EventDefinition Definition => new(
        Event, "Event", EventType.Single, LicenseGrade.R, 0, [], OwnershipRequirements.None,
        [new StageDefinition(Stage, "Stage",
            [new(FinishGoal, "Finish"), new(PodiumGoal, "Podium"), new(WinGoal, "Win")])
            { RaceInfo = new("Venue", "Race", 10) }], []);

    private static ContentCatalog Catalog => new([Definition]);

    private const string RaceXml = """
        <rFactorXML><RaceResults><TimeString>2026/01/01 12:00:00</TimeString>
        <TrackVenue>Venue</TrackVenue><TrackEvent>Event</TrackEvent><GameVersion>1.4000</GameVersion>
        <Race><Minutes>10</Minutes><Driver><Name>Player</Name><isPlayer>1</isPlayer>
        <VehFile>car-1.VEH</VehFile><VehName>Car</VehName><CarClass>GT3</CarClass>
        <Position>4</Position><ClassPosition>1</ClassPosition><GridPos>8</GridPos><ClassGridPos>2</ClassGridPos>
        <FinishStatus>Finished Normally</FinishStatus><Laps>1</Laps></Driver></Race></RaceResults></rFactorXML>
        """;

    private const string QualifyingXml = """
        <rFactorXML><RaceResults><TimeString>2026/01/01 12:00:00</TimeString>
        <TrackVenue>Venue</TrackVenue><TrackEvent>Event</TrackEvent><GameVersion>1.4000</GameVersion>
        <Qualify1><Minutes>10</Minutes><Driver><Name>Player</Name><isPlayer>1</isPlayer>
        <VehFile>car-1.VEH</VehFile><VehName>Car</VehName><CarClass>GT3</CarClass>
        <Position>4</Position><ClassPosition>2</ClassPosition><GridPos>8</GridPos><ClassGridPos>2</ClassGridPos>
        <FinishStatus>Finished Normally</FinishStatus><Laps>1</Laps></Driver></Qualify1></RaceResults></rFactorXML>
        """;

    private sealed class Bridge(IReadOnlyDictionary<SessionKind, LmuCollectedSession> sessions) : ILmuBridge
    {
        public string SimulatorId => "LMU";
        public Task<LmuSimulatorStatus> ProbeAsync(CancellationToken ct) => Task.FromResult(new LmuSimulatorStatus(true, "fake"));
        public Task<LmuWeekendSetupReport> SetUpWeekendAsync(LmuWeekendSetupRequest request, CancellationToken ct) =>
            Task.FromResult(new LmuWeekendSetupReport(true, [], new[] { "Season", "Track", "Car", "Length", "Sessions", "AI difficulty" }
                .Select(s => new LmuSettingCheck(s, "same", "same", LmuCheckStatus.Verified)).ToArray(), ["Event"]));
        public Task<LmuCollectedSession> AwaitSessionResultAsync(LmuSessionExpectation expectation, CancellationToken ct) =>
            Task.FromResult(sessions[expectation.Kind]);
    }

    private sealed class Launcher : ILmuGameLauncher
    {
        public string SteamLaunchUri => "unused";
        public string? ResolveExecutablePath(string directory) => Path.Combine(directory, "LeMansUltimate.exe");
        public Task LaunchAsync(string directory, CancellationToken ct) => throw new InvalidOperationException("No real launch permitted");
    }

    private sealed record BindingHarness(OfficialCareerStore Store, LmuEvidenceStore Evidence,
        OfficialEntryService Entry, SyntheticSettlementHarness Settlement, OfficialAttemptBinding Binding,
        OfficialCareerSnapshot Snapshot);

    private sealed record RunHarness(BindingHarness Binding, LmuRunStore Runs, OfficialReviewService Reviews,
        OfficialRunService OfficialRuns, LmuAutomationCoordinator Coordinator);

    private async Task<BindingHarness> BindAsync(bool withQualifying = true, OfficialCareerStore? store = null,
        bool synthetic = true)
    {
        Directory.CreateDirectory(_dir);
        store ??= new OfficialCareerStore(_dir);
        if (await store.LoadAsync(A) is null)
        {
            if (synthetic) await store.CreateSyntheticAsync(A, Ownership.Empty);
            else await store.CreateAsync(A, Ownership.Empty);
        }
        var evidence = new LmuEvidenceStore(_dir);
        var entry = new OfficialEntryService(store, Catalog, () => Now);
        var before = (await store.LoadAsync(A))!;
        var sessions = withQualifying
            ? new[] { SessionKind.Qualifying, SessionKind.Race }
            : new[] { SessionKind.Race };
        var result = await entry.BeginAsync(A, Event, sessions, "rules-v0.5", before.Revision);
        var binding = Assert.IsType<OfficialEntryResult.Bound>(result).Binding;
        var settled = (await store.LoadAsync(A))!;
        return new(store, evidence, entry, new SyntheticSettlementHarness(store, evidence, () => Now.AddMinutes(2)),
            binding, settled);
    }

    private async Task<RunHarness> StartRunAsync(BindingHarness binding, bool dnf = false, int classPosition = 1,
        string? raceStatus = "Finished Normally", string? qualifyingStatus = "Finished Normally")
    {
        var raceXml = FinishStatus(RaceXml.Replace("<ClassPosition>1</ClassPosition>",
            $"<ClassPosition>{classPosition}</ClassPosition>", StringComparison.Ordinal), dnf ? "DNF" : raceStatus);
        var race = await CollectAsync(SessionKind.Race, raceXml, classPosition, dnf);
        var sessions = new Dictionary<SessionKind, LmuCollectedSession>();
        foreach (var session in binding.Binding.Sessions)
            sessions[session.Kind] = session.Kind == SessionKind.Qualifying
                ? await CollectAsync(SessionKind.Qualifying, FinishStatus(QualifyingXml, qualifyingStatus), 2, false)
                : race;
        var settings = new LmuSettingsStore(_dir);
        var install = Path.Combine(_dir, "fake-install");
        Directory.CreateDirectory(install);
        await settings.SaveAsync(LmuSettings.Default(1) with { InstallDirectory = install });
        var runs = new LmuRunStore(_dir);
        var coordinator = new LmuAutomationCoordinator(new Bridge(sessions), new Launcher(), settings, runs, binding.Evidence);
        var official = new OfficialRunService(binding.Store, coordinator, runs, () => Now.AddMinutes(1));
        var request = new LmuWeekendSetupRequest("season", "track", "car-1", "GT3", ["GT3"], 10, 80,
            binding.Binding.Sessions.Select(s => LmuSessionDefaults.Session(s.Kind, TimeSpan.FromMinutes(10))).ToArray(), 1);
        var current = (await binding.Store.LoadAsync(A))!;
        await official.StartAsync(A, binding.Binding.AttemptId, request, false, current.Revision);
        return new(binding, runs, new OfficialReviewService(binding.Store, binding.Evidence, () => Now.AddMinutes(2)),
            official, coordinator);
    }

    private static string FinishStatus(string xml, string? status) => status is null
        ? xml.Replace("<FinishStatus>Finished Normally</FinishStatus>", "", StringComparison.Ordinal)
        : xml.Replace("Finished Normally", status, StringComparison.Ordinal);

    private async Task<LmuCollectedSession> CollectAsync(SessionKind kind, string xml, int classPosition, bool dnf)
    {
        var source = Path.Combine(_dir, $"source-{kind}-{Guid.NewGuid():N}.xml");
        await File.WriteAllTextAsync(source, xml, Encoding.UTF8);
        var bytes = await File.ReadAllBytesAsync(source);
        return new(new LmuSessionResult(classPosition, dnf, 0, []), [],
            new LmuEvidenceFile(source, bytes.Length, File.GetLastWriteTimeUtc(source), Convert.ToHexString(SHA256.HashData(bytes)),
                "1.4000", kind == SessionKind.Race ? "Race" : "Qualify1", new DateTime(2026, 1, 1)));
    }

    private async Task<RunHarness> CreateRunAsync(bool withQualifying = true, bool freeze = true, bool dnf = false,
        int classPosition = 1, OfficialCareerStore? store = null, string? raceStatus = "Finished Normally",
        string? qualifyingStatus = "Finished Normally")
    {
        var binding = await BindAsync(withQualifying, store);
        if (freeze)
        {
            var snapshot = (await binding.Store.LoadAsync(A))!;
            await binding.Settlement.FreezeGoalPlanAsync(A, binding.Binding.AttemptId, Plan, snapshot.Revision);
        }
        return await StartRunAsync(binding, dnf, classPosition, raceStatus, qualifyingStatus);
    }

    private static SyntheticSessionFacts Facts(SessionKind kind, int classPosition = 1, bool raceFinished = true,
        bool dnf = false, int corners = 10, int x = 2)
    {
        var records = Enumerable.Repeat(new SafetyRecord(SafetyRecordKind.Corner), corners)
            .Concat(Enumerable.Repeat(new SafetyRecord(SafetyRecordKind.X), x)).ToImmutableArray();
        return new(kind, records, dnf, kind == SessionKind.Race && raceFinished, classPosition, FactSource.SyntheticFixture);
    }

    private static async Task<OfficialSettlementProposal> ProposalAsync(BindingHarness binding, SessionKind kind,
        SyntheticSessionFacts facts, Guid? requestId = null, long? expectedRevision = null)
    {
        var snapshot = (await binding.Store.LoadAsync(A))!;
        var active = snapshot.ActiveBinding!;
        var session = active.Sessions.Single(s => s.Kind == kind);
        return await binding.Settlement.BuildProposalAsync(A, active.AttemptId, session.SessionId,
            requestId ?? Guid.NewGuid(), facts, expectedRevision ?? snapshot.Revision);
    }

    private static async Task<OfficialSettlementRecord> SettleAsync(BindingHarness binding, SessionKind kind,
        SyntheticSessionFacts facts, Guid? requestId = null)
    {
        var proposal = await ProposalAsync(binding, kind, facts, requestId);
        return await binding.Settlement.CommitAsync(proposal);
    }

    [Fact]
    public async Task Goal_plan_must_map_every_authored_goal_before_collection_and_is_frozen()
    {
        var h = await BindAsync();
        var missing = Plan.Where(kv => kv.Key != WinGoal).ToDictionary();
        var extra = Plan.ToDictionary(); extra[new StableGoalId("unknown")] = new(SyntheticGoalPredicateKind.Finished);
        var before = await File.ReadAllBytesAsync(h.Store.SnapshotPath(A));
        var missingError = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            h.Settlement.FreezeGoalPlanAsync(A, h.Binding.AttemptId, missing, h.Snapshot.Revision));
        Assert.Equal(OfficialPersistenceError.InvalidInput, missingError.Error);
        var extraError = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            h.Settlement.FreezeGoalPlanAsync(A, h.Binding.AttemptId, extra, h.Snapshot.Revision));
        Assert.Equal(OfficialPersistenceError.InvalidInput, extraError.Error);
        Assert.Equal(before, await File.ReadAllBytesAsync(h.Store.SnapshotPath(A)));

        var plan = await h.Settlement.FreezeGoalPlanAsync(A, h.Binding.AttemptId, Plan, h.Snapshot.Revision);
        Assert.Equal(3, plan.Goals.Length);
        var frozenSnapshot = (await h.Store.LoadAsync(A))!;
        var replay = await h.Settlement.FreezeGoalPlanAsync(A, h.Binding.AttemptId, Plan, frozenSnapshot.Revision);
        Assert.Equal(plan.Fingerprint, replay.Fingerprint);
        var changed = new Dictionary<StableGoalId, SyntheticGoalPredicate>(Plan) { [WinGoal] = new(SyntheticGoalPredicateKind.Finished) };
        var conflict = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            h.Settlement.FreezeGoalPlanAsync(A, h.Binding.AttemptId, changed, frozenSnapshot.Revision));
        Assert.Equal(OfficialPersistenceError.Conflict, conflict.Error);
    }

    [Fact]
    public async Task Goal_plan_cannot_be_frozen_after_collection_starts_and_missing_plan_blocks()
    {
        var run = await CreateRunAsync(withQualifying: false, freeze: false);
        var snapshot = (await run.Binding.Store.LoadAsync(A))!;
        var late = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            run.Binding.Settlement.FreezeGoalPlanAsync(A, run.Binding.Binding.AttemptId, Plan, snapshot.Revision));
        Assert.Equal(OfficialPersistenceError.Conflict, late.Error);
        var missing = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            ProposalAsync(run.Binding, SessionKind.Race, Facts(SessionKind.Race)));
        Assert.Equal(OfficialPersistenceError.Conflict, missing.Error);
    }

    [Fact]
    public async Task Qualifying_settles_safety_and_receipt_only_then_race_waits_and_clears_all_active_fields()
    {
        var run = await CreateRunAsync();
        var h = run.Binding;
        var earlyRace = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            ProposalAsync(h, SessionKind.Race, Facts(SessionKind.Race)));
        Assert.Equal(OfficialPersistenceError.Conflict, earlyRace.Error);
        // Qualifying settles safety/receipt only; a class-position goal fact is not needed.
        var qualifyingFacts = Facts(SessionKind.Qualifying, classPosition: 2) with { ClassPosition = null };
        var qual = await SettleAsync(h, SessionKind.Qualifying, qualifyingFacts);
        var afterQual = (await h.Store.LoadAsync(A))!;
        Assert.Equal(SessionKind.Qualifying, qual.Kind);
        Assert.Equal(ResultState.None, qual.Result);
        Assert.Empty(qual.GoalsMet);
        Assert.Single(afterQual.Settlements);
        Assert.Single(afterQual.SafetyLedger);
        Assert.NotNull(afterQual.Career.ActiveAttempt);
        Assert.NotNull(afterQual.ActiveBinding);
        Assert.NotNull(afterQual.ActiveExecution);
        Assert.NotNull(afterQual.SyntheticGoalPlan);
        Assert.Empty(afterQual.Career.ClaimedGoals);
        Assert.Equal(ParticipationState.InProgress, afterQual.Career.Stages[Stage].Participation);

        // A second career is globally busy while the bound attempt lives.
        var otherStore = h.Store;
        await otherStore.CreateAsync(B, Ownership.Empty);
        var otherEntry = await new OfficialEntryService(otherStore, Catalog, () => Now)
            .BeginAsync(B, Event, [SessionKind.Race], "rules-v0.5", 0);
        Assert.IsType<OfficialEntryResult.Busy>(otherEntry);

        // Restart: a fresh store/service sees the committed qualifying receipt.
        var restarted = new SyntheticSettlementHarness(new OfficialCareerStore(_dir), new LmuEvidenceStore(_dir),
            () => Now.AddMinutes(3));
        var raceProposal = await restarted.BuildProposalAsync(A, afterQual.ActiveBinding!.AttemptId,
            afterQual.ActiveBinding.Sessions.Single(s => s.Kind == SessionKind.Race).SessionId, Guid.NewGuid(),
            Facts(SessionKind.Race), afterQual.Revision);
        var race = await restarted.CommitAsync(raceProposal);
        var done = (await h.Store.LoadAsync(A))!;
        Assert.Equal(2, done.Settlements.Length);
        Assert.Null(done.Career.ActiveAttempt);
        Assert.Null(done.ActiveBinding);
        Assert.Null(done.ActiveExecution);
        Assert.Null(done.SyntheticGoalPlan);
        Assert.Equal(ResultState.Finished, done.Career.Stages[Stage].Result);
        Assert.Equal(ParticipationState.Participated, done.Career.Participation[Event]);
        Assert.Equal(3, done.Career.ClaimedGoals.Count);
        Assert.Equal(2, done.SafetyLedger.Length);
        Assert.Equal(ResultState.Finished, race.Result);

        var secondCareer = await new OfficialEntryService(h.Store, Catalog, () => Now)
            .BeginAsync(B, Event, [SessionKind.Race], "rules-v0.5", (await h.Store.LoadAsync(B))!.Revision);
        Assert.IsType<OfficialEntryResult.Bound>(secondCareer);
    }

    [Fact]
    public async Task Race_multi_goal_award_and_retry_are_deduped_per_career()
    {
        var first = await CreateRunAsync(withQualifying: false, classPosition: 4);
        await SettleAsync(first.Binding, SessionKind.Race, Facts(SessionKind.Race, classPosition: 4));
        var afterFirst = (await first.Binding.Store.LoadAsync(A))!;
        Assert.Equal(FinishGoal, Assert.Single(afterFirst.Career.ClaimedGoals));

        var second = await BindAsync(withQualifying: false);
        await second.Settlement.FreezeGoalPlanAsync(A, second.Binding.AttemptId, Plan,
            (await second.Store.LoadAsync(A))!.Revision);
        var secondRun = await StartRunAsync(second);
        await SettleAsync(second, SessionKind.Race, Facts(SessionKind.Race, classPosition: 1));
        var afterSecond = (await second.Store.LoadAsync(A))!;
        Assert.Equal(3, afterSecond.Career.ClaimedGoals.Count);
        Assert.Equal(2, afterSecond.Settlements.Length);
        Assert.Equal(3, Catalog.GlobalStars(afterSecond.Career.ClaimedGoals));
    }

    [Fact]
    public async Task DNF_awards_no_goals_and_adds_extra_4x_exactly_once()
    {
        var run = await CreateRunAsync(withQualifying: false, dnf: true, classPosition: 4);
        var facts = Facts(SessionKind.Race, classPosition: 4, raceFinished: false, dnf: true, corners: 3, x: 1);
        var receipt = await SettleAsync(run.Binding, SessionKind.Race, facts);
        var snapshot = (await run.Binding.Store.LoadAsync(A))!;
        Assert.Equal(ResultState.Dnf, receipt.Result);
        Assert.Empty(receipt.GoalsMet);
        Assert.Empty(snapshot.Career.ClaimedGoals);
        var settled = Assert.Single(snapshot.SafetyLedger);
        Assert.Equal(4, settled.Settlement.Diagnostics.DnfExtraX);
        Assert.Equal(5, settled.Settlement.Diagnostics.AddedXCount);
        Assert.Equal(5, snapshot.Safety.History.Count(e => e.Kind == SafetyRecordKind.X));

        var replay = await run.Binding.Settlement.CommitAsync(OfficialSettlementProposal.FromRecord(receipt)
            with { RequestId = Guid.NewGuid() });
        Assert.Equal(receipt.RequestId, replay.RequestId);
        Assert.Single((await run.Binding.Store.LoadAsync(A))!.SafetyLedger);
        Assert.Equal(5, (await run.Binding.Store.LoadAsync(A))!.Safety.History.Count(e => e.Kind == SafetyRecordKind.X));
    }

    [Fact]
    public async Task Missing_class_position_fact_and_non_synthetic_source_are_blocked_without_writing()
    {
        var run = await CreateRunAsync(withQualifying: false);
        var before = await File.ReadAllBytesAsync(run.Binding.Store.SnapshotPath(A));
        var missingPosition = Facts(SessionKind.Race, classPosition: 1) with { ClassPosition = null };
        var proposal = await ProposalAsync(run.Binding, SessionKind.Race, missingPosition);
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            run.Binding.Settlement.CommitAsync(proposal));
        Assert.Equal(OfficialPersistenceError.Conflict, error.Error);
        Assert.Equal(before, await File.ReadAllBytesAsync(run.Binding.Store.SnapshotPath(A)));

        var verified = Facts(SessionKind.Race) with { Source = FactSource.VerifiedLmu };
        var sourceError = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            ProposalAsync(run.Binding, SessionKind.Race, verified));
        Assert.Equal(OfficialPersistenceError.InvalidInput, sourceError.Error);
        Assert.Equal(before, await File.ReadAllBytesAsync(run.Binding.Store.SnapshotPath(A)));
    }

    [Fact]
    public void Default_stores_with_trailing_separators_are_still_refused()
    {
        var careers = new OfficialCareerStore(OfficialCareerStore.DefaultDirectoryPath + Path.DirectorySeparatorChar);
        var evidence = new LmuEvidenceStore(LmuEvidenceStore.DefaultBaseDirectory + Path.DirectorySeparatorChar);
        Assert.True(careers.IsDefaultDirectory);
        Assert.True(evidence.UsesDefaultDirectory);
        Assert.Throws<InvalidOperationException>(() => new SyntheticSettlementHarness(careers, evidence));
    }

    [Fact]
    public async Task Unmarked_career_and_default_stores_are_refused()
    {
        Assert.Throws<InvalidOperationException>(() =>
            new SyntheticSettlementHarness(new OfficialCareerStore(), new LmuEvidenceStore()));
        var unmarked = await BindAsync(synthetic: false);
        var before = await File.ReadAllBytesAsync(unmarked.Store.SnapshotPath(A));
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            unmarked.Settlement.FreezeGoalPlanAsync(A, unmarked.Binding.AttemptId, Plan, unmarked.Snapshot.Revision));
        Assert.Equal(OfficialPersistenceError.Conflict, error.Error);
        Assert.Equal(before, await File.ReadAllBytesAsync(unmarked.Store.SnapshotPath(A)));
    }

    [Fact]
    public async Task Exact_replay_ignores_paths_runids_latest_and_survives_evidence_damage()
    {
        var run = await CreateRunAsync();
        var qualifying = await ProposalAsync(run.Binding, SessionKind.Qualifying, Facts(SessionKind.Qualifying, classPosition: 2));
        var receipt = await run.Binding.Settlement.CommitAsync(qualifying);
        var committedBytes = await File.ReadAllBytesAsync(run.Binding.Store.SnapshotPath(A));
        var archive = receipt.Evidence[0].Archive;
        var bytes = await File.ReadAllBytesAsync(archive.ArchivedPath);
        var movedPath = Path.Combine(_dir, "moved", Path.GetFileName(archive.ArchivedPath));
        Directory.CreateDirectory(Path.GetDirectoryName(movedPath)!);
        await File.WriteAllBytesAsync(movedPath, bytes);
        var moved = new LmuArchivedEvidence(movedPath, archive.SourcePath, archive.Sha256, archive.Length, archive.ArchivedAtUtc);
        var replayProposal = qualifying with
        {
            Evidence = [receipt.Evidence[0] with { RunId = "different-technical-run", Archive = moved }],
            RequestId = Guid.NewGuid()
        };
        Assert.Equal(qualifying.Fingerprint, replayProposal.Fingerprint);
        File.Delete(archive.ArchivedPath);
        await run.Runs.ClearAsync();
        var replay = await run.Binding.Settlement.CommitAsync(replayProposal);
        Assert.Equal(receipt.RequestId, replay.RequestId);
        Assert.Equal(committedBytes, await File.ReadAllBytesAsync(run.Binding.Store.SnapshotPath(A)));

        var reusedRequest = qualifying with { FactsDigest = "00" };
        Assert.Equal(OfficialPersistenceError.Conflict,
            (await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
                run.Binding.Settlement.CommitAsync(reusedRequest))).Error);
        var changedSession = qualifying with { RequestId = Guid.NewGuid(), FactsDigest = "00" };
        Assert.Equal(OfficialPersistenceError.Conflict,
            (await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
                run.Binding.Settlement.CommitAsync(changedSession))).Error);
        var changedFacts = qualifying.Facts with { ClassPosition = 1 };
        var changedFactsDigest = OfficialSettlementFingerprints.FactsDigest(changedFacts.Kind,
            changedFacts.SafetyRecords, changedFacts.HasFinalDnf, changedFacts.RaceFinished,
            changedFacts.ClassPosition, changedFacts.Source);
        var changedValid = qualifying with
        {
            RequestId = Guid.NewGuid(), Facts = changedFacts, FactsDigest = changedFactsDigest
        };
        Assert.Equal(OfficialPersistenceError.Conflict,
            (await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
                run.Binding.Settlement.CommitAsync(changedValid))).Error);
        Assert.Equal(committedBytes, await File.ReadAllBytesAsync(run.Binding.Store.SnapshotPath(A)));

        // The same damage blocks a NEW award, but the exact replay above was not revoked.
        var race = await ProposalAsync(run.Binding, SessionKind.Race, Facts(SessionKind.Race));
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            run.Binding.Settlement.CommitAsync(race));
        Assert.Equal(OfficialPersistenceError.Conflict, error.Error);
        Assert.Equal(committedBytes, await File.ReadAllBytesAsync(run.Binding.Store.SnapshotPath(A)));
    }

    [Fact]
    public async Task Stale_revision_tampered_digest_or_changed_archive_is_refused_without_write()
    {
        var run = await CreateRunAsync(withQualifying: false);
        var proposal = await ProposalAsync(run.Binding, SessionKind.Race, Facts(SessionKind.Race));
        var before = await File.ReadAllBytesAsync(run.Binding.Store.SnapshotPath(A));

        var stale = proposal with { ExpectedRevision = proposal.ExpectedRevision - 1 };
        var staleError = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            run.Binding.Settlement.CommitAsync(stale));
        Assert.Equal(OfficialPersistenceError.Conflict, staleError.Error);
        Assert.Equal(before, await File.ReadAllBytesAsync(run.Binding.Store.SnapshotPath(A)));

        var tampered = proposal with { FactsDigest = "00" };
        var tamperedError = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            run.Binding.Settlement.CommitAsync(tampered));
        Assert.Equal(OfficialPersistenceError.Conflict, tamperedError.Error);
        Assert.Equal(before, await File.ReadAllBytesAsync(run.Binding.Store.SnapshotPath(A)));

        var staleReview = proposal with { ReviewVersion = proposal.ReviewVersion - 1 };
        var reviewError = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            run.Binding.Settlement.CommitAsync(staleReview));
        Assert.Equal(OfficialPersistenceError.Conflict, reviewError.Error);
        Assert.Equal(before, await File.ReadAllBytesAsync(run.Binding.Store.SnapshotPath(A)));

        var archive = Assert.Single((await run.Binding.Store.LoadAsync(A))!.Reviews).Evidence.Archive;
        await File.WriteAllTextAsync(archive.ArchivedPath, RaceXml + "<!--changed after proposal-->");
        var evidenceError = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            run.Binding.Settlement.CommitAsync(proposal));
        Assert.Equal(OfficialPersistenceError.Conflict, evidenceError.Error);
        Assert.Equal(before, await File.ReadAllBytesAsync(run.Binding.Store.SnapshotPath(A)));
    }

    [Fact]
    public async Task Observed_class_position_mismatch_blocks_commit()
    {
        var run = await CreateRunAsync(withQualifying: false, classPosition: 1);
        var proposal = await ProposalAsync(run.Binding, SessionKind.Race, Facts(SessionKind.Race, classPosition: 2));
        var before = await File.ReadAllBytesAsync(run.Binding.Store.SnapshotPath(A));
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            run.Binding.Settlement.CommitAsync(proposal));
        Assert.Equal(OfficialPersistenceError.Conflict, error.Error);
        Assert.Equal(before, await File.ReadAllBytesAsync(run.Binding.Store.SnapshotPath(A)));
    }

    [Fact]
    public async Task Rejected_review_blocks_settlement_and_review_state_is_not_reused()
    {
        var run = await CreateRunAsync(withQualifying: false);
        var snapshot = (await run.Binding.Store.LoadAsync(A))!;
        var review = Assert.Single(snapshot.Reviews);
        await run.Reviews.VerifyAsync(A, review.Id, snapshot.Revision);
        var verified = (await run.Binding.Store.LoadAsync(A))!;
        review = Assert.Single(verified.Reviews);
        var request = new OfficialReviewDecisionRequest(Guid.NewGuid(), review.Id, review.SubjectFingerprint,
            review.Evaluation!.Fingerprint, review.Version, verified.Revision, OfficialReviewDecisionKind.Reject,
            "Explicit synthetic rejection");
        await run.Reviews.DecideAsync(A, request);
        var blocked = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            ProposalAsync(run.Binding, SessionKind.Race, Facts(SessionKind.Race)));
        Assert.Equal(OfficialPersistenceError.Conflict, blocked.Error);
        var after = (await run.Binding.Store.LoadAsync(A))!;
        Assert.Equal(OfficialReviewStatus.Rejected, Assert.Single(after.Reviews).Status);
        Assert.Empty(after.Settlements);
    }

    [Fact]
    public async Task Settlement_does_not_change_real_review_blockers()
    {
        var run = await CreateRunAsync(withQualifying: false);
        var snapshot = (await run.Binding.Store.LoadAsync(A))!;
        var review = Assert.Single(snapshot.Reviews);
        await run.Reviews.VerifyAsync(A, review.Id, snapshot.Revision);
        var before = (await run.Binding.Store.LoadAsync(A))!;
        var beforeReview = Assert.Single(before.Reviews);
        Assert.Contains(beforeReview.Evaluation!.Issues, i => i.Code == OfficialReviewIssueCode.FinalityUnknown);
        await SettleAsync(run.Binding, SessionKind.Race, Facts(SessionKind.Race));
        var after = (await run.Binding.Store.LoadAsync(A))!;
        var afterReview = Assert.Single(after.Reviews);
        Assert.Equal(beforeReview.Status, afterReview.Status);
        Assert.Equal(beforeReview.Version, afterReview.Version);
        Assert.Equal(beforeReview.Evaluation.Fingerprint, afterReview.Evaluation!.Fingerprint);
        Assert.Contains(afterReview.Evaluation.Issues, i => i.Code == OfficialReviewIssueCode.FinalityUnknown);
    }

    [Fact]
    public async Task Commit_holds_evidence_read_lease_through_atomic_snapshot_commit()
    {
        var store = new HookedStore(_dir);
        var run = await CreateRunAsync(withQualifying: false, store: store);
        var archive = Assert.Single((await store.LoadAsync(A))!.Reviews).Evidence.Archive;
        var proposal = await ProposalAsync(run.Binding, SessionKind.Race, Facts(SessionKind.Race));
        bool checkedLease = false;
        store.BeforeCommit = () =>
        {
            checkedLease = true;
            Assert.Throws<IOException>(() =>
            {
                using var writer = new FileStream(archive.ArchivedPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            });
            Assert.Throws<IOException>(() => File.Move(archive.ArchivedPath, archive.ArchivedPath + ".moved"));
        };
        await run.Binding.Settlement.CommitAsync(proposal);
        Assert.True(checkedLease);
        store.BeforeCommit = null;
        using var released = new FileStream(archive.ArchivedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
    }

    [Fact]
    public async Task Concurrent_exact_commits_produce_one_receipt_and_one_write()
    {
        var run = await CreateRunAsync(withQualifying: false);
        var before = (await run.Binding.Store.LoadAsync(A))!;
        var first = await ProposalAsync(run.Binding, SessionKind.Race, Facts(SessionKind.Race));
        var second = first with { RequestId = Guid.NewGuid() };
        var independent = new SyntheticSettlementHarness(new OfficialCareerStore(_dir),
            new LmuEvidenceStore(_dir), () => Now.AddMinutes(3));
        var results = await Task.WhenAll(
            run.Binding.Settlement.CommitAsync(first),
            independent.CommitAsync(second));
        Assert.Equal(results[0].RequestId, results[1].RequestId);
        var after = (await run.Binding.Store.LoadAsync(A))!;
        Assert.Single(after.Settlements);
        Assert.Equal(before.Revision + 1, after.Revision);
        Assert.Equal(results[0].RequestId, Assert.Single(after.Settlements).RequestId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Commit_failure_before_or_after_promotion_is_old_or_complete_new_snapshot(bool afterPromotion)
    {
        var store = new HookedStore(_dir);
        var run = await CreateRunAsync(withQualifying: false, store: store);
        var proposal = await ProposalAsync(run.Binding, SessionKind.Race, Facts(SessionKind.Race));
        var before = await File.ReadAllBytesAsync(store.SnapshotPath(A));
        store.Fail = true;
        store.AfterPromotion = afterPromotion;
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            run.Binding.Settlement.CommitAsync(proposal));
        Assert.Equal(OfficialPersistenceError.WriteFailed, error.Error);
        store.Fail = false;
        var loaded = (await store.LoadAsync(A))!;
        if (afterPromotion)
        {
            Assert.Single(loaded.Settlements);
            Assert.Single(loaded.SafetyLedger);
            Assert.Equal(3, loaded.Career.ClaimedGoals.Count);
            Assert.Equal(ResultState.Finished, loaded.Career.Stages[Stage].Result);
            Assert.Equal(ParticipationState.Participated, loaded.Career.Participation[Event]);
            Assert.Null(loaded.ActiveBinding);
            var bytes = await File.ReadAllBytesAsync(store.SnapshotPath(A));
            var replay = await run.Binding.Settlement.CommitAsync(proposal);
            Assert.Equal(proposal.RequestId, replay.RequestId);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(store.SnapshotPath(A)));
        }
        else
        {
            Assert.Empty(loaded.Settlements);
            Assert.Empty(loaded.SafetyLedger);
            Assert.Empty(loaded.Career.ClaimedGoals);
            Assert.NotNull(loaded.ActiveBinding);
            Assert.Equal(before, await File.ReadAllBytesAsync(store.SnapshotPath(A)));
            await run.Binding.Settlement.CommitAsync(proposal);
            Assert.Single((await store.LoadAsync(A))!.Settlements);
        }
    }

    [Theory]
    [InlineData("factsDigest")]
    [InlineData("requestFingerprint")]
    [InlineData("goalsMet")]
    [InlineData("reviewVersion")]
    [InlineData("ledgerFingerprint")]
    public async Task Tampered_committed_settlement_snapshot_is_rejected(string field)
    {
        var run = await CreateRunAsync(withQualifying: false);
        await SettleAsync(run.Binding, SessionKind.Race, Facts(SessionKind.Race));
        var path = run.Binding.Store.SnapshotPath(A);
        var node = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        var settlement = node["settlements"]![0]!;
        switch (field)
        {
            case "goalsMet":
                settlement["goalsMet"]![0]!["value"] = "unknown-goal";
                break;
            case "reviewVersion":
                settlement["reviewVersion"] = 999;
                break;
            case "ledgerFingerprint":
                node["safetyLedger"]![0]!["settlement"]!["fingerprint"]!["recordSequence"] = "X";
                break;
            default:
                settlement[field] = "00";
                break;
        }
        await File.WriteAllTextAsync(path, node.ToJsonString());
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            new OfficialCareerStore(_dir).LoadAsync(A));
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
    }

    [Fact]
    public async Task Tampered_goal_plan_after_qualifying_is_rejected()
    {
        var run = await CreateRunAsync();
        await SettleAsync(run.Binding, SessionKind.Qualifying, Facts(SessionKind.Qualifying, classPosition: 2));
        var path = run.Binding.Store.SnapshotPath(A);
        var node = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        node["syntheticGoalPlan"]!["fingerprint"] = "00";
        await File.WriteAllTextAsync(path, node.ToJsonString());
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            new OfficialCareerStore(_dir).LoadAsync(A));
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
    }

    [Fact]
    public async Task Old_snapshot_without_b2_fields_reads_and_draft_bytes_are_unchanged()
    {
        var draft = new DraftCareerStore(_dir);
        await draft.CreateAsync("Draft", 80);
        var draftBytes = await File.ReadAllBytesAsync(draft.FilePath);
        var binding = await BindAsync();
        var path = binding.Store.SnapshotPath(A);
        var node = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        node.AsObject().Remove("syntheticFixture");
        node.AsObject().Remove("syntheticGoalPlan");
        node.AsObject().Remove("settlements");
        await File.WriteAllTextAsync(path, node.ToJsonString());
        var oldBytes = await File.ReadAllBytesAsync(path);
        var loaded = (await new OfficialCareerStore(_dir).LoadAsync(A))!;
        Assert.False(loaded.SyntheticFixture);
        Assert.Null(loaded.SyntheticGoalPlan);
        Assert.Empty(loaded.Settlements);
        Assert.NotNull(loaded.ActiveBinding);
        Assert.Equal(oldBytes, await File.ReadAllBytesAsync(path));
        Assert.Equal(draftBytes, await File.ReadAllBytesAsync(draft.FilePath));
    }

    [Fact]
    public async Task Completed_qualifying_and_race_receipts_require_claim_stage_and_required_session_completeness()
    {
        var run = await CreateRunAsync();
        await SettleAsync(run.Binding, SessionKind.Qualifying, Facts(SessionKind.Qualifying, classPosition: 2));
        await SettleAsync(run.Binding, SessionKind.Race, Facts(SessionKind.Race));
        var path = run.Binding.Store.SnapshotPath(A);
        var original = await File.ReadAllTextAsync(path);

        async Task AssertCorrupt(Action<JsonNode> mutate)
        {
            var node = JsonNode.Parse(original)!;
            mutate(node);
            await File.WriteAllTextAsync(path, node.ToJsonString());
            var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
                new OfficialCareerStore(_dir).LoadAsync(A));
            Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
            await File.WriteAllTextAsync(path, original);
        }

        await AssertCorrupt(node => node["claimedGoals"] = new JsonArray());
        await AssertCorrupt(node => node["participation"] = new JsonArray());
        await AssertCorrupt(node =>
        {
            var settlements = node["settlements"]!.AsArray();
            var qualifying = settlements.First(s => (string?)s!["kind"] == "Qualifying");
            var qualifyingSession = (string)qualifying!["sessionId"]!["value"]!;
            settlements.Remove(qualifying);
            var ledger = node["safetyLedger"]!.AsArray();
            ledger.Remove(ledger.First(e => (string?)e!["sessionId"]!["value"] == qualifyingSession));
        });
        await AssertCorrupt(node =>
        {
            node["results"] = new JsonArray();
            node["stages"] = new JsonArray();
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Persisted_foreign_binding_is_rejected_in_both_filename_orders(bool foreignFileFirst)
    {
        var run = await CreateRunAsync(withQualifying: false);
        await SettleAsync(run.Binding, SessionKind.Race, Facts(SessionKind.Race));
        var ownerPath = run.Binding.Store.SnapshotPath(A);
        var owner = (await run.Binding.Store.LoadAsync(A))!;
        var settledSession = Assert.Single(owner.SafetyLedger).SessionId;
        static string Hash(CareerId id) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id.Value)));
        var ownerHash = Hash(A);
        CareerId FindForeign()
        {
            for (int i = 0; i < 5000; i++)
            {
                var candidate = new CareerId($"{foreignFileFirst}-foreign-{i}");
                var before = string.CompareOrdinal(Hash(candidate), ownerHash) < 0;
                if (before == foreignFileFirst) return candidate;
            }
            throw new InvalidOperationException("Could not find a career id with the requested hash order.");
        }
        var foreign = FindForeign();
        var foreignStore = new OfficialCareerStore(Path.Combine(_dir, "foreign-store"));
        await foreignStore.CreateSyntheticAsync(foreign, Ownership.Empty);
        var entry = await new OfficialEntryService(foreignStore, Catalog, () => Now)
            .BeginAsync(foreign, Event, [SessionKind.Race], "rules-v0.5", 0);
        Assert.IsType<OfficialEntryResult.Bound>(entry);
        var foreignPath = foreignStore.SnapshotPath(foreign);
        var node = JsonNode.Parse(await File.ReadAllTextAsync(foreignPath))!;
        node["activeBinding"]!["sessions"]![0]!["sessionId"]!["value"] = settledSession.Value;
        await File.WriteAllTextAsync(foreignPath, node.ToJsonString());

        var combined = Path.Combine(_dir, foreignFileFirst ? "combined-foreign-first" : "combined-owner-first");
        var careers = Path.Combine(combined, "careers");
        Directory.CreateDirectory(careers);
        File.Copy(ownerPath, Path.Combine(careers, Path.GetFileName(ownerPath)));
        File.Copy(foreignPath, Path.Combine(careers, Path.GetFileName(foreignPath)));
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            new OfficialCareerStore(combined).LoadAllAsync());
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
    }

    [Fact]
    public async Task Bound_session_cannot_reuse_another_careers_committed_ledger()
    {
        var run = await CreateRunAsync();
        await SettleAsync(run.Binding, SessionKind.Qualifying, Facts(SessionKind.Qualifying, classPosition: 2));
        var qualifyingSession = (await run.Binding.Store.LoadAsync(A))!.ActiveBinding!
            .Sessions.Single(s => s.Kind == SessionKind.Qualifying).SessionId;
        await SettleAsync(run.Binding, SessionKind.Race, Facts(SessionKind.Race, classPosition: 1));

        await run.Binding.Store.CreateSyntheticAsync(B, Ownership.Empty);
        var entry = await new OfficialEntryService(run.Binding.Store, Catalog, () => Now)
            .BeginAsync(B, Event, [SessionKind.Race], "rules-v0.5", 0);
        Assert.IsType<OfficialEntryResult.Bound>(entry);
        var before = await File.ReadAllBytesAsync(run.Binding.Store.SnapshotPath(B));
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            run.Binding.Store.MutateAsync<int>(B, null, (current, _) =>
            {
                var binding = current.ActiveBinding!;
                var forged = binding with
                {
                    Sessions = [new OfficialSessionBinding(qualifyingSession, SessionKind.Race)]
                };
                return (current with { ActiveBinding = forged, Revision = checked(current.Revision + 1) }, 0);
            }, CancellationToken.None));
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
        Assert.Equal(before, await File.ReadAllBytesAsync(run.Binding.Store.SnapshotPath(B)));
    }

    [Fact]
    public async Task Safety_grade_and_career_grade_are_updated_in_the_same_commit()
    {
        var run = await CreateRunAsync(withQualifying: false);
        await run.Binding.Store.MutateAsync<int>(A, null, (current, _) =>
            (current with
            {
                Career = current.Career with { Grade = LicenseGrade.R },
                Safety = new SafetyState
                {
                    Grade = LicenseGrade.R, GradeScore = 2.95m, History = Array.Empty<SafetyHistoryEntry>()
                },
                Revision = checked(current.Revision + 1)
            }, 0), CancellationToken.None);
        await SettleAsync(run.Binding, SessionKind.Race,
            Facts(SessionKind.Race, classPosition: 1, corners: 50, x: 0));
        var after = (await run.Binding.Store.LoadAsync(A))!;
        Assert.Equal(LicenseGrade.D, after.Safety.Grade);
        Assert.Equal(LicenseGrade.D, after.Career.Grade);
        var diagnostics = Assert.Single(after.SafetyLedger).Settlement.Diagnostics;
        Assert.Equal(1, diagnostics.GradeSteps);
    }

    [Fact]
    public async Task Unknown_race_finish_status_is_not_treated_as_a_finish()
    {
        var run = await CreateRunAsync(withQualifying: false, raceStatus: "Unknown");
        var before = await File.ReadAllBytesAsync(run.Binding.Store.SnapshotPath(A));
        var proposal = await ProposalAsync(run.Binding, SessionKind.Race, Facts(SessionKind.Race));
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            run.Binding.Settlement.CommitAsync(proposal));
        Assert.Equal(OfficialPersistenceError.Conflict, error.Error);
        Assert.Equal(before, await File.ReadAllBytesAsync(run.Binding.Store.SnapshotPath(A)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("None")]
    public async Task Qualifying_requires_an_affirmative_finished_status(string? status)
    {
        var run = await CreateRunAsync(qualifyingStatus: status);
        var before = await File.ReadAllBytesAsync(run.Binding.Store.SnapshotPath(A));
        var proposal = await ProposalAsync(run.Binding, SessionKind.Qualifying, Facts(SessionKind.Qualifying, classPosition: 2));
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            run.Binding.Settlement.CommitAsync(proposal));
        Assert.Equal(OfficialPersistenceError.Conflict, error.Error);
        Assert.Equal(before, await File.ReadAllBytesAsync(run.Binding.Store.SnapshotPath(A)));
    }

    [Fact]
    public async Task Reopened_evidence_with_wrong_track_configuration_is_refused()
    {
        var run = await CreateRunAsync(withQualifying: false);
        var snapshot = (await run.Binding.Store.LoadAsync(A))!;
        var review = Assert.Single(snapshot.Reviews);
        var wrongTrack = RaceXml.Replace("<TrackVenue>Venue</TrackVenue><TrackEvent>Event</TrackEvent>",
            "<TrackVenue>Other Circuit</TrackVenue><TrackEvent>Other Circuit</TrackEvent>", StringComparison.Ordinal);
        var path = Path.Combine(_dir, "wrong-track.xml");
        await File.WriteAllTextAsync(path, wrongTrack, Encoding.UTF8);
        var bytes = await File.ReadAllBytesAsync(path);
        var archive = new LmuArchivedEvidence(path, path, Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length, DateTime.UtcNow);
        var evidence = new OfficialReviewEvidence("different-run", archive,
            OfficialReviewCapture.EvidenceFingerprint(archive));
        var subject = OfficialReviewCapture.SubjectFingerprint(review.Context, evidence.Fingerprint);
        await run.Binding.Store.MutateAsync<int>(A, null, (current, _) =>
        {
            var replaced = Assert.Single(current.Reviews) with
            {
                Evidence = evidence, SubjectFingerprint = subject, Evaluation = null
            };
            return (current with { Reviews = [replaced], Revision = checked(current.Revision + 1) }, 0);
        }, CancellationToken.None);
        var proposal = await ProposalAsync(run.Binding, SessionKind.Race, Facts(SessionKind.Race));
        var before = await File.ReadAllBytesAsync(run.Binding.Store.SnapshotPath(A));
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            run.Binding.Settlement.CommitAsync(proposal));
        Assert.Equal(OfficialPersistenceError.Conflict, error.Error);
        Assert.Equal(before, await File.ReadAllBytesAsync(run.Binding.Store.SnapshotPath(A)));
    }

    private sealed class HookedStore(string directory) : OfficialCareerStore(directory)
    {
        public Action? BeforeCommit { get; set; }
        public bool Fail { get; set; }
        public bool AfterPromotion { get; set; }

        protected override void CommitSnapshot(string tempPath, string targetPath, bool targetExists)
        {
            BeforeCommit?.Invoke();
            if (Fail && !AfterPromotion) throw new IOException("Synthetic settlement fault before promotion");
            base.CommitSnapshot(tempPath, targetPath, targetExists);
            if (Fail) throw new IOException("Synthetic settlement fault after promotion");
        }
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
