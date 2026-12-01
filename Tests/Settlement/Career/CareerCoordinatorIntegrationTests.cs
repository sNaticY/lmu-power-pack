using System.Text;
using System.Text.Json.Nodes;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Lmu.Availability;
using LMUPowerPack.Lmu.Lifecycle;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.Tests.Support;
using LMUPowerPack.Settlement.Finality;
using System.Collections.Immutable;
using LMUPowerPack.Tests.Lmu.Availability;
using LMUPowerPack.Tests.Settlement.Facts;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.Career;

public sealed class CareerCoordinatorIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "opencode",
        "career-coordinator-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Authored_map_can_create_a_career_without_the_test_fixture_event()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "careers.json");
        var seed = TestContentPack.SingleEvent().Events[0];
        var replacement = seed with
        {
            Id = "S01",
            StageId = "S01-race",
            Title = "Replacement career event",
            Prerequisites = [],
            Goals = seed.Goals.Select(goal => goal with { Id = "S01-" + goal.Id }).ToArray()
        };
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(
            new CareerContentPack(1, CareerContentStore.RequiredContentVersion,
                CareerContentStore.RequiredRulesVersion, [replacement]), CareerContentStore.JsonOptions));
        var content = new CareerContentStore(path);
        var careers = new OfficialCareerStore(Path.Combine(_root, "official"));
        var settings = new LmuSettingsStore(_root);
        var runs = new LmuRunStore(_root);
        var evidence = new LmuEvidenceStore(_root);
        var automation = new LmuAutomationCoordinator(new FakeQrBridge(Path.Combine(_root, "results")),
            new FakeLauncher(), settings, runs, evidence);
        var coordinator = new OfficialCareerCoordinator(careers, content,
            new LmuAvailabilityService(new ScriptedAvailabilityHttp(LmuAvailabilityTestData.ValidResponses())),
            new OfficialRunService(careers, automation, runs),
            new OfficialQualifyingEndService(careers, evidence), CareerCapabilities.IsolatedTest);
        var result = await coordinator.CreateCareerAsync(Guid.NewGuid(), "New map driver");
        Assert.True(result.IsSuccess, result.Reason);
        Assert.Single(result.Workspace.Events);
        Assert.DoesNotContain(content.Pack.Events, e => e.Id == TestEventContent.EventId.Value);
        Assert.Equal(LicenseGrade.R, (await careers.LoadAsync(result.CareerId!.Value))!.Safety.Grade);
    }

    [Fact]
    public void Test_source_exposes_only_the_isolated_fixture_event()
    {
        var availability = TestContentSource.Instance.Resolve();

        Assert.True(availability.IsConfigured);
        Assert.False(availability.IsIntegrationFixture);
        Assert.Single(availability.Catalog.Events);
        Assert.Equal(TestEventContent.EventId, availability.Catalog.Events[0].Id);
        Assert.Equal("Isolated test content", availability.Reason);
    }

    [Theory]
    [InlineData("Race Weekend Saves", 100)]
    [InlineData("Backup Saves", 0)]
    public async Task Fake_bridge_create_enroll_exact_dispatch_Q_R_projection_and_restart_read(string saveCategory, double sessionET)
    {
        Directory.CreateDirectory(_root);
        var install = Path.Combine(_root, "install");
        Directory.CreateDirectory(install);
        await File.WriteAllTextAsync(Path.Combine(install, "LeMansUltimate.exe"), "fake; never launched");
        var saves = Path.Combine(_root, "saves");
        Directory.CreateDirectory(Path.Combine(saves, "Race Weekend Saves"));
        Directory.CreateDirectory(Path.Combine(saves, "Backup Saves"));

        var settings = new LmuSettingsStore(_root);
        await settings.SaveAsync(LmuSettings.Default(LmuSettingsStore.CurrentSchemaVersion) with
        {
            InstallDirectory = install,
            Season = "elms2025",
            TrackAssetId = "wrong-track",
            CarAssetId = "wrong-car",
            GridFilterNames = ["GT3"],
            AiDifficulty = 75
        });
        var runStore = new LmuRunStore(_root);
        var evidenceStore = new LmuEvidenceStore(_root);
        var bridge = new FakeQrBridge(Path.Combine(_root, "results"));
        var launcher = new FakeLauncher();
        var automation = new LmuAutomationCoordinator(bridge, launcher, settings, runStore, evidenceStore);
        var careersRoot = Path.Combine(_root, "careers");
        var careers = new OfficialCareerStore(careersRoot);
        var runService = new OfficialRunService(careers, automation, runStore);
        var qualifyingEnds = new OfficialQualifyingEndService(careers, evidenceStore);
        var availabilityHttp = new ScriptedAvailabilityHttp(LmuAvailabilityTestData.ValidResponses());
        var availability = new LmuAvailabilityService(availabilityHttp);
        var contentPath = Path.Combine(_root, "content.json");
        File.WriteAllText(contentPath, System.Text.Json.JsonSerializer.Serialize(
            TestContentPack.SingleEvent(), CareerContentStore.JsonOptions));
        var content = new CareerContentStore(contentPath);
        var coordinator = new OfficialCareerCoordinator(
            careers, content, availability,
            runService, qualifyingEnds,
            CareerCapabilities.IsolatedTest);

        var createRequestId = Guid.NewGuid();
        var create = await coordinator.CreateCareerAsync(createRequestId, "Test driver");
        Assert.Equal(CareerOperationStatus.Succeeded, create.Status);
        var careerReplay = await coordinator.CreateCareerAsync(createRequestId, "Test driver");
        Assert.Equal(CareerOperationStatus.Replayed, careerReplay.Status);
        Assert.Equal(create.CareerId, careerReplay.CareerId);
        var careerId = create.CareerId!.Value;
        Assert.True(Guid.TryParse(careerId.Value["career-".Length..], out _));
        var createdSnapshot = await careers.LoadAsync(careerId);
        Assert.NotNull(createdSnapshot);
        Assert.Equal(LicenseGrade.R, createdSnapshot!.Career.Grade);
        Assert.Equal(2.5m, createdSnapshot.Safety.GradeScore);
        Assert.Empty(createdSnapshot.Career.ClaimedGoals);
        Assert.False(createdSnapshot.Career.OwnershipConfirmed);
        Assert.Empty(createdSnapshot.Career.Owned.Cars);
        Assert.Empty(createdSnapshot.Career.Owned.Tracks);
        Assert.Empty(createdSnapshot.Career.Owned.Seasons);
        Assert.Null(createdSnapshot.Verified?.Creation);
        Assert.Null(createdSnapshot.Entry!.InitialAi);
        Assert.Single(createdSnapshot.Verified!.Operations!.Value);
        Assert.Equal("CreateCareer", createdSnapshot.Verified.Operations!.Value[0].Kind);
        Assert.Equal(0, bridge.SetupCalls);
        Assert.Equal(0, bridge.CollectCalls);
        Assert.Equal(0, launcher.LaunchCalls);

        await coordinator.ConfirmManualAiAsync(careerId, "Test driver", 80);
        var rated = (await careers.LoadAsync(careerId))!;
        await coordinator.SetAiAdjustmentAsync(careerId, 3, rated.Revision);

        var enrollRequestId = Guid.NewGuid();
        var enroll = await coordinator.EnrollAsync(enrollRequestId, careerId);
        Assert.True(enroll.IsSuccess, enroll.Reason);
        Assert.NotNull(enroll.Availability);
        Assert.True(enroll.Availability!.IsVerified);
        var enrollReplay = await coordinator.EnrollAsync(enrollRequestId, careerId);
        Assert.Equal(CareerOperationStatus.Replayed, enrollReplay.Status);
        Assert.Equal(enroll.AttemptId, enrollReplay.AttemptId);
        var boundSnapshot = await careers.LoadAsync(careerId);
        Assert.NotNull(boundSnapshot!.ActiveBinding);
        Assert.False(boundSnapshot.Career.OwnershipConfirmed);
        Assert.Empty(boundSnapshot.Career.Owned.Cars);
        Assert.Empty(boundSnapshot.Career.Owned.Tracks);
        Assert.Empty(boundSnapshot.Career.Owned.Seasons);
        Assert.Equal(2, boundSnapshot.Verified!.Operations!.Value.Length);
        Assert.Single(boundSnapshot.Verified.Admissions!.Value);
        Assert.Equal("Enrollment", boundSnapshot.Verified.Admissions!.Value[0].Purpose);
        var binding = boundSnapshot.ActiveBinding!;
        Assert.Equal(binding.AttemptId, boundSnapshot.Verified.Admissions!.Value[0].AttemptId);
        var qualifyingSession = binding.Sessions.Single(session => session.Kind == SessionKind.Qualifying).SessionId;
        var raceSession = binding.Sessions.Single(session => session.Kind == SessionKind.Race).SessionId;

        var preDispatchReadiness = await coordinator.GetReadinessAsync(careerId, binding.AttemptId, qualifyingSession);
        Assert.True(preDispatchReadiness.SessionBound);
        Assert.False(preDispatchReadiness.EvidenceCollected);
        Assert.True(preDispatchReadiness.SettlementBlocked);
        Assert.Equal(CareerReadinessState.AwaitingDispatch, preDispatchReadiness.State);
        Assert.Contains("No dispatch", preDispatchReadiness.Reason);

        var config = new CareerDispatchConfiguration(
            saves, "mapping-v1", "Player",
            new ReviewedMapping(
                TestEventContent.TrackAssetId,
                TestEventContent.CarAssetId,
                FactsTestData.TrackData,
                "TEST_REVIEWED_SCENE",
                TestEventContent.CarAssetId + ".VEH",
                "explicit isolated reviewed mapping"),
            [
                new CareerSaveSessionConfiguration(SessionKind.Qualifying, "TEST_REVIEWED_SCENE", "Mustang"),
                new CareerSaveSessionConfiguration(SessionKind.Race, "TEST_REVIEWED_SCENE", "Mustang")
            ]);
        var current = content.Pack;
        var renamed = current.Events[0] with { Title = "Monza Middle Distance", StageTitle = "Monza Middle Distance" };
        content.Save(current with { Events = [renamed] });
        var dispatchRequestId = Guid.NewGuid();
        var dispatch = await coordinator.PreDispatchAsync(dispatchRequestId, careerId, config);
        Assert.True(dispatch.IsSuccess, dispatch.Reason);
        Assert.Equal(CareerOperationStatus.Succeeded, dispatch.Status);
        Assert.NotNull(dispatch.Run);
        Assert.Equal(LmuRunStatus.EvidenceCaptured, dispatch.Run!.Status);
        var dispatchReplay = await coordinator.PreDispatchAsync(dispatchRequestId, careerId, config);
        Assert.Equal(CareerOperationStatus.Replayed, dispatchReplay.Status);
        Assert.Equal(dispatch.Run.RunId, dispatchReplay.Run!.RunId);
        Assert.Equal(1, bridge.SetupCalls);
        Assert.Equal(2, bridge.CollectCalls);
        Assert.Equal(0, launcher.LaunchCalls);
        var dispatchState = await careers.LoadAsync(careerId);
        Assert.Equal(binding.ContentSha256, dispatchState!.ActiveBinding!.ContentSha256);
        Assert.Equal(3, dispatchState!.Verified!.Operations!.Value.Length);
        Assert.Equal(2, dispatchState.Verified.Admissions!.Value.Length);
        Assert.Equal("PreDispatchRecheck", dispatchState.Verified.Admissions!.Value[1].Purpose);
        Assert.Equal(5, dispatchState.Verified.Admissions!.Value[1].ReadDigests.Length);
        var conflict = await coordinator.PreDispatchAsync(dispatchRequestId, careerId,
            config with { SaveRoot = Path.Combine(_root, "other-saves") });
        Assert.Equal(CareerOperationStatus.Conflict, conflict.Status);
        Assert.Contains("different operation", conflict.Reason, StringComparison.Ordinal);
        Assert.Equal(1, bridge.SetupCalls);

        var availabilityBeforeGuard = availabilityHttp.Calls.Count;
        var productionGuard = new OfficialCareerCoordinator(
            careers, content, availability,
            runService, qualifyingEnds);
        var guardedRequest = Guid.NewGuid();
        var guarded = await productionGuard.PreDispatchAsync(guardedRequest, careerId, config);
        Assert.Equal(CareerOperationStatus.Blocked, guarded.Status);
        Assert.Contains("central capability", guarded.Reason, StringComparison.OrdinalIgnoreCase);
        var guardedRepeat = await productionGuard.PreDispatchAsync(guardedRequest, careerId, config);
        Assert.Equal(CareerOperationStatus.Blocked, guardedRepeat.Status);
        var disabledHistoricalReplay = await productionGuard.PreDispatchAsync(dispatchRequestId, careerId, config);
        Assert.Equal(CareerOperationStatus.Blocked, disabledHistoricalReplay.Status);
        Assert.Equal(availabilityBeforeGuard, availabilityHttp.Calls.Count);
        Assert.Equal(1, bridge.SetupCalls);
        Assert.Equal("wec2025", bridge.LastRequest!.Season);
        Assert.Equal(TestEventContent.TrackAssetId, bridge.LastRequest.TrackAssetId);
        Assert.Equal(TestEventContent.CarAssetId, bridge.LastRequest.CarAssetId);
        Assert.Equal("LMGT3", bridge.LastRequest.CarClass);
        Assert.Equal(83, bridge.LastRequest.AiDifficulty);
        Assert.Equal(83, dispatchState.ActiveExecution!.Setup.AiDifficulty);
        await coordinator.SetAiAdjustmentAsync(careerId, -2, dispatchState.Revision);
        var adjustedDuringAttempt = (await new OfficialCareerStore(careersRoot).LoadAsync(careerId))!;
        Assert.Equal(78, adjustedDuringAttempt.Entry!.EffectiveAi(0));
        Assert.Equal(83, adjustedDuringAttempt.ActiveExecution!.Setup.AiDifficulty);
        Assert.Equal(OfficialCareerStore.PayloadFingerprint(dispatchState.ActiveBinding),
            OfficialCareerStore.PayloadFingerprint(adjustedDuringAttempt.ActiveBinding));
        Assert.Equal(OfficialCareerStore.PayloadFingerprint(dispatchState.Safety),
            OfficialCareerStore.PayloadFingerprint(adjustedDuringAttempt.Safety));
        Assert.Equal([SessionKind.Qualifying, SessionKind.Race],
            bridge.LastRequest.Sessions.Select(session => session.Kind).ToArray());
        Assert.Equal(TimeSpan.FromMinutes(5), bridge.LastRequest.Sessions[0].Length);
        Assert.Equal(TimeSpan.FromMinutes(3), bridge.LastRequest.Sessions[1].Length);

        var availabilityCallsBeforeProjection = availabilityHttp.Calls.Count;
        var afterDispatch = await coordinator.LoadAsync(careerId);
        Assert.Equal(availabilityCallsBeforeProjection, availabilityHttp.Calls.Count);
        Assert.Equal(careerId, afterDispatch.SelectedCareerId);
        var detail = afterDispatch.Selected!;
        Assert.NotNull(detail.Binding);
        Assert.NotNull(detail.Execution);
        Assert.NotNull(detail.Ai);
        Assert.Equal(80, detail.Ai!.InitialValue);
        Assert.Equal(0, detail.Ai.EventDelta);
        Assert.Equal(3, detail.CurrentGoals.Length);
        Assert.Equal(2, detail.Reviews.Length);
        Assert.Equal("NativeBound", detail.Lifecycle.State);
        Assert.Contains(CareerCapabilities.Current.SettlementDisabledReason, detail.DisabledReasons);

        var postDispatchReadiness = await coordinator.GetReadinessAsync(careerId, binding.AttemptId, qualifyingSession);
        Assert.True(postDispatchReadiness.EvidenceCollected);
        Assert.True(postDispatchReadiness.ReviewPresent);
        Assert.True(postDispatchReadiness.SettlementBlocked);

        var dispatchExecution = (await careers.LoadAsync(careerId))!.ActiveExecution
            ?? throw new InvalidOperationException("dispatch execution missing");
        var started = new DateTimeOffset(dispatchExecution.RequestedAtUtc);
        var proof = QToRaceLifecycleEvaluator.Evaluate(
            [
                new LmuSessionLifecycleObservation(LmuSessionPhase.Qualifying, "QUALIFY1",
                    started.AddMinutes(1), "fake-lifecycle", LmuLifecycleDigest.Of("q")),
                new LmuSessionLifecycleObservation(LmuSessionPhase.Race, "RACE1",
                    started.AddMinutes(10), "fake-lifecycle", LmuLifecycleDigest.Of("r"))
            ], new QToRaceLifecycleContext(careerId, binding.AttemptId, qualifyingSession,
                raceSession, dispatchExecution.RunId, dispatchExecution.Eligibility!.Fingerprint, started));
        Assert.Equal(QToRaceLifecycleState.Observed, proof.State);

        var recorded = await coordinator.RecordQualifyingEndAsync(
            Guid.NewGuid(), careerId, binding.AttemptId, qualifyingSession, proof);
        Assert.True(recorded.IsSuccess);
        var withEnd = await coordinator.LoadAsync(careerId);
        Assert.Equal("Recorded", withEnd.Selected!.Lifecycle.State);
        Assert.Single(withEnd.Selected.Lifecycle.QualifyingEnds);
        var persistedEnd = Assert.Single((await careers.LoadAsync(careerId))!.Verified!.QualifyingEnds);
        Assert.NotNull(persistedEnd.Lifecycle);
        Assert.Equal("fake-lifecycle", persistedEnd.Lifecycle!.Source);
        Assert.NotEqual(persistedEnd.Lifecycle.QualifyingDigest, persistedEnd.Lifecycle.RaceDigest);

        var revisionBeforeSettle = (await careers.LoadAsync(careerId))!.Revision;
        var settle = await coordinator.SettleAsync(Guid.NewGuid(), careerId, binding.AttemptId, qualifyingSession);
        Assert.Equal(CareerOperationStatus.Blocked, settle.Status);
        Assert.Equal(CareerCapabilities.Current.SettlementDisabledReason, settle.Reason);
        Assert.Equal(revisionBeforeSettle, (await careers.LoadAsync(careerId))!.Revision);

        var restartedCareers = new OfficialCareerStore(careersRoot);
        var restarted = new OfficialCareerCoordinator(
            restartedCareers, content, availability,
            new OfficialRunService(restartedCareers, automation, runStore),
            new OfficialQualifyingEndService(restartedCareers, evidenceStore),
            CareerCapabilities.IsolatedTest);
        var restartedWorkspace = await restarted.LoadAsync(careerId);
        Assert.Equal(careerId, restartedWorkspace.SelectedCareerId);
        Assert.Equal(withEnd.Selected.Lifecycle.State, restartedWorkspace.Selected!.Lifecycle.State);
        Assert.Equal(2, restartedWorkspace.Selected.Reviews.Length);
        var createReplayAfterRestart = await restarted.CreateCareerAsync(createRequestId, "Test driver");
        Assert.Equal(CareerOperationStatus.Replayed, createReplayAfterRestart.Status);
        var enrollReplayAfterRestart = await restarted.EnrollAsync(enrollRequestId, careerId);
        Assert.Equal(CareerOperationStatus.Replayed, enrollReplayAfterRestart.Status);
        var dispatchReplayAfterRestart = await restarted.PreDispatchAsync(dispatchRequestId, careerId, config);
        Assert.Equal(CareerOperationStatus.Replayed, dispatchReplayAfterRestart.Status);
        Assert.Equal(availabilityCallsBeforeProjection, availabilityHttp.Calls.Count);
        Assert.Equal(1, bridge.SetupCalls);
        Assert.Equal(2, bridge.CollectCalls);
        Assert.Equal(0, launcher.LaunchCalls);

        var anotherCareer = (await coordinator.CreateCareerAsync(Guid.NewGuid())).CareerId!.Value;
        var beforeBusyReads = availabilityHttp.Calls.Count;
        var anotherRevision = (await careers.LoadAsync(anotherCareer))!.Revision;
        var blockedEnrollment = await coordinator.EnrollAsync(Guid.NewGuid(), anotherCareer);
        Assert.False(blockedEnrollment.IsSuccess);
        Assert.Contains("Another formal attempt", blockedEnrollment.Reason);
        Assert.Equal(beforeBusyReads, availabilityHttp.Calls.Count);
        Assert.Equal(anotherRevision, (await careers.LoadAsync(anotherCareer))!.Revision);
        Assert.Null((await careers.LoadAsync(anotherCareer))!.ActiveBinding);
        Assert.Single(await careers.LoadAllAsync(), c => c.ActiveBinding is not null);

        var resumeRevision = (await careers.LoadAsync(careerId))!.Revision;
        var missingSave = await coordinator.GetResumeStateAsync(careerId);
        Assert.False(missingSave.HasMatchedSave);
        Assert.False(missingSave.CanRestartWithoutSave); // Collected results must be handled before restarting.
        var savePath = Path.Combine(saves, saveCategory, "active.json");
        var saveBytes = LMUPowerPack.Tests.Settlement.SaveRefresh.LmuSaveTestData.Envelope(
            LMUPowerPack.Tests.Settlement.SaveRefresh.LmuSaveTestData.InnerJson(
                 uniqueSessionId: FakeQrBridge.NativeId,
                  sessionFinished: false, sessionET: sessionET, scene: "TEST_REVIEWED_SCENE", vehicle: "Mustang",
                 raceTime: (int)TestEventContent.Execution.Sessions.Single(s => s.Kind == SessionKind.Race).Length.TotalMinutes));
        await File.WriteAllBytesAsync(savePath, saveBytes);
        File.SetLastWriteTimeUtc(savePath, DateTime.UtcNow);
        var resume = await coordinator.GetResumeStateAsync(careerId);
        Assert.True(resume.HasMatchedSave, resume.Reason);
        Assert.Equal(binding.Sessions.Single(s => s.Kind == SessionKind.Race).SessionId, resume.MatchedSave?.SessionId);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(saveBytes)), resume.MatchedSaveSha256);
        Assert.False(resume.CanRestartWithoutSave);
        Assert.Equal(binding.AttemptId, resume.AttemptId);
        Assert.Equal(resumeRevision, (await careers.LoadAsync(careerId))!.Revision);
        Assert.Equal(saveBytes, await File.ReadAllBytesAsync(savePath));
        var duplicatePath = Path.Combine(saves, "Race Weekend Saves", "duplicate.json");
        await File.WriteAllBytesAsync(duplicatePath, saveBytes);
        File.SetLastWriteTimeUtc(duplicatePath, DateTime.UtcNow);
        var ambiguousSave = await coordinator.GetResumeStateAsync(careerId);
        Assert.False(ambiguousSave.HasMatchedSave);
        Assert.True(ambiguousSave.HasAmbiguousSaves);
        Assert.Null(ambiguousSave.MatchedSave);
        Assert.Null(ambiguousSave.MatchedSaveSha256);
        Assert.False(ambiguousSave.CanRestartWithoutSave);
        Assert.Equal(resumeRevision, (await careers.LoadAsync(careerId))!.Revision);

        var admissionState = await careers.LoadAsync(careerId);
        var admission = admissionState!.Verified!.Admissions!.Value[0];
        var tamperedAdmission = admission with
        {
            AttemptId = new AttemptId("rehashed-wrong-attempt"), Fingerprint = string.Empty
        };
        tamperedAdmission = tamperedAdmission with
        {
            Fingerprint = OfficialVerifiedFingerprints.Admission(tamperedAdmission)
        };
        var snapshotPath = careers.SnapshotPath(careerId);
        var admissionNode = JsonNode.Parse(await File.ReadAllTextAsync(snapshotPath))!;
        admissionNode["verified"]!["admissions"]![0]!["attemptId"]!["value"] = tamperedAdmission.AttemptId!.Value.Value;
        admissionNode["verified"]!["admissions"]![0]!["fingerprint"] = tamperedAdmission.Fingerprint;
        await File.WriteAllTextAsync(snapshotPath, admissionNode.ToJsonString());
        var edited = await File.ReadAllBytesAsync(snapshotPath);
        var admissionError = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            new OfficialCareerStore(careersRoot).LoadAsync(careerId));
        Assert.Equal(OfficialPersistenceError.CorruptFile, admissionError.Error);
        Assert.Equal(edited, await File.ReadAllBytesAsync(snapshotPath));
    }

    [Fact]
    public async Task Unresolved_mapping_blocks_dispatch_without_starting_the_run()
    {
        Directory.CreateDirectory(_root);
        var install = Path.Combine(_root, "install");
        Directory.CreateDirectory(install);
        await File.WriteAllTextAsync(Path.Combine(install, "LeMansUltimate.exe"), "fake");
        var settings = new LmuSettingsStore(_root);
        await settings.SaveAsync(LmuSettings.Default(LmuSettingsStore.CurrentSchemaVersion) with
        {
            InstallDirectory = install
        });
        var runStore = new LmuRunStore(_root);
        var evidenceStore = new LmuEvidenceStore(_root);
        var bridge = new FakeQrBridge(Path.Combine(_root, "results"));
        var automation = new LmuAutomationCoordinator(bridge, new FakeLauncher(), settings, runStore, evidenceStore);
        var careers = new OfficialCareerStore(Path.Combine(_root, "careers"));
        var availability = new LmuAvailabilityService(
            new ScriptedAvailabilityHttp(LmuAvailabilityTestData.ValidResponses()));
        var coordinator = new OfficialCareerCoordinator(
            careers, TestContentSource.Instance,
            availability,
            new OfficialRunService(careers, automation, runStore),
            new OfficialQualifyingEndService(careers, evidenceStore),
            CareerCapabilities.IsolatedTest);

        var create = await coordinator.CreateCareerAsync(Guid.NewGuid());
        var careerId = create.CareerId!.Value;
        Assert.True((await coordinator.EnrollAsync(Guid.NewGuid(), careerId)).IsSuccess);
        var plainCareer = new CareerId("plain-career-without-creation-provenance");
        await careers.CreateAsync(plainCareer);
        var plainWorkspace = await coordinator.LoadAsync(plainCareer);
        Assert.Null(plainWorkspace.Selected!.Ai);
        var config = new CareerDispatchConfiguration(
            Path.Combine(_root, "saves"), "mapping-v1", "Player", null,
            [new CareerSaveSessionConfiguration(SessionKind.Qualifying, "scene", "car")]);

        var dispatch = await coordinator.PreDispatchAsync(Guid.NewGuid(), careerId, config);

        Assert.Equal(CareerOperationStatus.Blocked, dispatch.Status);
        Assert.Contains("mapping", dispatch.Reason, StringComparison.OrdinalIgnoreCase);
        var dispatchRequest = Guid.NewGuid();
        var blocked = await coordinator.PreDispatchAsync(dispatchRequest, careerId, config);
        Assert.Equal(CareerOperationStatus.Blocked, blocked.Status);
        var blockedRepeat = await coordinator.PreDispatchAsync(dispatchRequest, careerId, config);
        Assert.Equal(CareerOperationStatus.Blocked, blockedRepeat.Status);
        Assert.NotEqual(CareerOperationStatus.Replayed, blockedRepeat.Status);
        Assert.Equal(0, bridge.SetupCalls);
        Assert.Equal(0, bridge.CollectCalls);

        // Separate store so single-active admission does not mask the proof identity checks.
        var admissionCareers = new OfficialCareerStore(Path.Combine(_root, "admission-careers"));
        var wrongPurposeCoordinator = new OfficialCareerCoordinator(
            admissionCareers, TestContentSource.Instance,
            new WrongAvailabilityVerifier(availability, wrongPurpose: true, wrongRequest: false),
            new OfficialRunService(admissionCareers, automation, runStore),
            new OfficialQualifyingEndService(admissionCareers, evidenceStore),
            CareerCapabilities.IsolatedTest);
        var wrongPurposeCareer = await wrongPurposeCoordinator.CreateCareerAsync(Guid.NewGuid());
        var wrongPurposeEnroll = await wrongPurposeCoordinator.EnrollAsync(
            Guid.NewGuid(), wrongPurposeCareer.CareerId!.Value);
        Assert.Equal(CareerOperationStatus.Blocked, wrongPurposeEnroll.Status);
        Assert.Contains("issued", wrongPurposeEnroll.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Null((await admissionCareers.LoadAsync(wrongPurposeCareer.CareerId!.Value))!.ActiveBinding);

        var wrongRequestCoordinator = new OfficialCareerCoordinator(
            admissionCareers, TestContentSource.Instance,
            new WrongAvailabilityVerifier(availability, wrongPurpose: false, wrongRequest: true),
            new OfficialRunService(admissionCareers, automation, runStore),
            new OfficialQualifyingEndService(admissionCareers, evidenceStore),
            CareerCapabilities.IsolatedTest);
        var wrongRequestCareer = await wrongRequestCoordinator.CreateCareerAsync(Guid.NewGuid());
        var wrongRequestEnroll = await wrongRequestCoordinator.EnrollAsync(
            Guid.NewGuid(), wrongRequestCareer.CareerId!.Value);
        Assert.Equal(CareerOperationStatus.Blocked, wrongRequestEnroll.Status);
        Assert.Contains("issued", wrongRequestEnroll.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Null((await admissionCareers.LoadAsync(wrongRequestCareer.CareerId!.Value))!.ActiveBinding);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_start_is_discarded_and_retries_work_after_restarting_the_app(bool generatedBeforeFailure)
    {
        Directory.CreateDirectory(_root);
        var install = Path.Combine(_root, "install");
        Directory.CreateDirectory(install);
        await File.WriteAllTextAsync(Path.Combine(install, "LeMansUltimate.exe"), "fake");
        var settings = new LmuSettingsStore(_root);
        await settings.SaveAsync(LmuSettings.Default(LmuSettingsStore.CurrentSchemaVersion) with
        {
            InstallDirectory = install
        });
        var runStore = new LmuRunStore(_root);
        var evidenceStore = new LmuEvidenceStore(_root);
        var bridge = new FakeQrBridge(Path.Combine(_root, "results"))
        { FailSetup = true, GeneratedBeforeFailure = generatedBeforeFailure };
        var automation = new LmuAutomationCoordinator(bridge, new FakeLauncher(), settings, runStore, evidenceStore);
        var careersRoot = Path.Combine(_root, "careers");
        var careers = new OfficialCareerStore(careersRoot);
        var availability = new LmuAvailabilityService(
            new ScriptedAvailabilityHttp(LmuAvailabilityTestData.ValidResponses()));
        var coordinator = new OfficialCareerCoordinator(careers, TestContentSource.Instance,
            availability, new OfficialRunService(careers, automation, runStore),
            new OfficialQualifyingEndService(careers, evidenceStore),
            CareerCapabilities.IsolatedTest);
        var create = await coordinator.CreateCareerAsync(Guid.NewGuid());
        var careerId = create.CareerId!.Value;
        Assert.Equal(CareerOperationStatus.Succeeded, create.Status);
        var enroll = await coordinator.EnrollAsync(Guid.NewGuid(), careerId);
        Assert.True(enroll.IsSuccess, enroll.Reason);
        var saves = Path.Combine(_root, "saves");
        Directory.CreateDirectory(Path.Combine(saves, "Race Weekend Saves"));
        Directory.CreateDirectory(Path.Combine(saves, "Backup Saves"));
        var config = new CareerDispatchConfiguration(
            saves, "mapping-v1", "Player",
            new ReviewedMapping(
                TestEventContent.TrackAssetId,
                TestEventContent.CarAssetId,
                FactsTestData.TrackData,
                "TEST_REVIEWED_SCENE",
                TestEventContent.CarAssetId + ".VEH",
                "explicit isolated reviewed mapping"),
            [
                new CareerSaveSessionConfiguration(SessionKind.Qualifying, "TEST_REVIEWED_SCENE", "Mustang"),
                new CareerSaveSessionConfiguration(SessionKind.Race, "TEST_REVIEWED_SCENE", "Mustang")
            ]);
        var dispatchRequest = Guid.NewGuid();
        var dispatch = await coordinator.PreDispatchAsync(dispatchRequest, careerId, config);
        Assert.Equal(CareerOperationStatus.Blocked, dispatch.Status);
        Assert.Equal(1, bridge.SetupCalls);
        var discarded = (await careers.LoadAsync(careerId))!;
        Assert.Null(discarded.ActiveExecution);
        Assert.Null(discarded.ActiveBinding);
        Assert.Null(discarded.Career.ActiveAttempt);
        Assert.Empty(discarded.Reviews);
        Assert.Empty(discarded.Verified!.Admissions ?? []);
        Assert.Empty(discarded.Verified.ClosedAttempts ?? []);
        Assert.Null(await runStore.LoadAsync());
        Assert.Null(automation.Current);
        Assert.Null(dispatch.Workspace.ActiveCareerId);
        Assert.Equal(generatedBeforeFailure ? FakeQrBridge.NativeId : (long?)null, dispatch.Run!.NativeSessionId);

        var restartedCareers = new OfficialCareerStore(careersRoot);
        var restarted = new OfficialCareerCoordinator(restartedCareers,
            TestContentSource.Instance, availability,
            new OfficialRunService(restartedCareers, automation, runStore),
            new OfficialQualifyingEndService(restartedCareers, evidenceStore),
            CareerCapabilities.IsolatedTest,
            profile: new TestProfileSource(new(DispatchProfile.Version, config.ReviewedMapping!,
                config.SaveRoot, config.ExpectedPlayerName, config.Sessions, ImmutableDictionary<string, LmuSessionPhase>.Empty)),
            activity: new TestActivity());
        var replay = await restarted.PreDispatchAsync(dispatchRequest, careerId, config);
        Assert.Equal(CareerOperationStatus.Blocked, replay.Status);
        Assert.NotEqual(CareerOperationStatus.Replayed, replay.Status);
        Assert.Equal(1, bridge.SetupCalls);
        Assert.Equal(0, bridge.CollectCalls);

        // A crash between clearing the career and clearing the run must not leave another lock.
        var orphanedAt = DateTime.UtcNow;
        await runStore.SaveAsync(dispatch.Run with { Status = LmuRunStatus.Interrupted,
            NativeSessionId = FakeQrBridge.NativeId, NativeLoadWindow = new(orphanedAt, orphanedAt) });
        await restarted.DiscardFailedStartsAsync();
        Assert.Null(await runStore.LoadAsync());

        // Reproduce a failed attempt persisted by the old app, before cleanup existed.
        var oldEnrollment = await restarted.EnrollAsync(Guid.NewGuid(), careerId);
        var oldSnapshot = (await restartedCareers.LoadAsync(careerId))!;
        await new OfficialRunService(restartedCareers, automation, runStore).StartAsync(careerId,
            oldEnrollment.AttemptId!.Value, TestEventContent.Content.Execution.ToWeekendSetupRequest(),
            false, oldSnapshot.Revision);
        Assert.NotNull((await restartedCareers.LoadAsync(careerId))!.ActiveExecution);
        await restarted.DiscardFailedStartsAsync();
        Assert.Null((await restartedCareers.LoadAsync(careerId))!.Career.ActiveAttempt);
        Assert.Null(await runStore.LoadAsync());

        // The loaded weekend can be gone while its saved status still says AwaitingResult.
        var inactiveEnrollment = await restarted.EnrollAsync(Guid.NewGuid(), careerId);
        var inactiveSnapshot = (await restartedCareers.LoadAsync(careerId))!;
        await new OfficialRunService(restartedCareers, automation, runStore).StartAsync(careerId,
            inactiveEnrollment.AttemptId!.Value, TestEventContent.Content.Execution.ToWeekendSetupRequest(), false, inactiveSnapshot.Revision);
        var inactive = (await restartedCareers.LoadAsync(careerId))!;
        var window = new LmuNativeLoadWindow(DateTime.UtcNow.AddSeconds(-2), DateTime.UtcNow.AddSeconds(-1));
        await restartedCareers.MutateAsync(careerId, inactive.Revision, (current, _) =>
            (current with { ActiveExecution = current.ActiveExecution! with { NativeSessionId = FakeQrBridge.NativeId,
                Checkpoint = current.ActiveExecution.Checkpoint! with { Status = LmuRunStatus.AwaitingResult,
                    NativeSessionId = FakeQrBridge.NativeId, NativeLoadWindow = window,
                    ExpectedTrackNames = ["Autodromo Nazionale Monza"] } }, Revision = current.Revision + 1 }, true), default);
        await runStore.SaveAsync((await runStore.LoadAsync())! with
            { Status = LmuRunStatus.AwaitingResult, NativeSessionId = FakeQrBridge.NativeId, NativeLoadWindow = window,
                ExpectedTrackNames = ["Autodromo Nazionale Monza"] });
        await restarted.DiscardFailedStartsAsync();
        Assert.Null((await restartedCareers.LoadAsync(careerId))!.Career.ActiveAttempt);
        Assert.Null(await runStore.LoadAsync());

        for (var retry = 0; retry < 2; retry++)
        {
            var failure = await restarted.BeginWeekendAsync(Guid.NewGuid(), careerId);
            Assert.Equal(CareerOperationStatus.Blocked, failure.Status);
            Assert.Null((await restartedCareers.LoadAsync(careerId))!.Career.ActiveAttempt);
        }
        bridge.FailSetup = false;
        var success = await restarted.BeginWeekendAsync(Guid.NewGuid(), careerId);
        Assert.True(success.IsSuccess, success.Reason);
        Assert.Equal(6, bridge.SetupCalls);
        Assert.Equal(2, bridge.CollectCalls);
        var recorded = (await restartedCareers.LoadAsync(careerId))!;
        await restarted.DiscardFailedStartsAsync();
        Assert.Equal(recorded.Revision, (await restartedCareers.LoadAsync(careerId))!.Revision);
        Assert.Equal(2, (await runStore.LoadAsync())!.Sessions.Count);
        var goodRun = (await runStore.LoadAsync())!;
        await runStore.SaveAsync(goodRun with { RunId = "orphaned-result", Status = LmuRunStatus.PendingReview });
        await restarted.DiscardFailedStartsAsync();
        Assert.Equal(goodRun.RunId, (await runStore.LoadAsync())!.RunId);
        Assert.Equal(recorded.Revision, (await restartedCareers.LoadAsync(careerId))!.Revision);
        Assert.All(goodRun.Sessions, session => Assert.True(File.Exists(session.Evidence!.ArchivedPath)));
    }

    [Fact]
    public async Task Json_event_selection_dispatches_its_own_profile_and_freezes_its_identity()
    {
        Directory.CreateDirectory(_root);
        var install = Path.Combine(_root, "install");
        Directory.CreateDirectory(install);
        await File.WriteAllTextAsync(Path.Combine(install, "LeMansUltimate.exe"), "offline fake");
        Directory.CreateDirectory(LmuResultWatcher.ResultsDirectoryFor(install));
        var saves = Path.Combine(_root, "saves");
        Directory.CreateDirectory(Path.Combine(saves, "Race Weekend Saves"));
        Directory.CreateDirectory(Path.Combine(saves, "Backup Saves"));
        var settings = new LmuSettingsStore(_root);
        await settings.SaveAsync(LmuSettings.Default(1) with { InstallDirectory = install });
        var runs = new LmuRunStore(_root);
        var evidence = new LmuEvidenceStore(_root);
        var bridge = new FakeQrBridge(LmuResultWatcher.ResultsDirectoryFor(install));
        var automation = new LmuAutomationCoordinator(bridge, new FakeLauncher(), settings, runs, evidence);
        var careers = new OfficialCareerStore(Path.Combine(_root, "careers"));
        var contentPath = Path.Combine(_root, "content.json");
        File.WriteAllText(contentPath, System.Text.Json.JsonSerializer.Serialize(
            TestContentPack.SingleEvent(), CareerContentStore.JsonOptions));
        var source = new CareerContentStore(contentPath);
        var pack = source.Pack;
        var seed = pack.Events[0];
        var second = seed with { Id = "second-race", StageId = "second-stage", Title = "Wet second race",
            Goals = seed.Goals.Select(g => g with { Id = "second-" + g.Id }).ToArray(),
            Execution = seed.Execution with { Ai = AiProfile.Manual(95, -4),
                Sessions = seed.Execution.Sessions.SetItem(1, seed.Execution.Sessions[1] with {
                    Length = TimeSpan.FromMinutes(12), Weather = seed.Execution.Sessions[1].Weather.SetItem(4, new(LmuSkyCover.Rain, 80, 20)) }) } };
        source.Save(pack with { Events = [seed, second] });
        var profile = new TestProfileSource(new(DispatchProfile.Version,
            new(seed.Execution.TrackAssetId, seed.Execution.CarAssetId, FactsTestData.TrackData, "TEST_REVIEWED_SCENE",
                seed.Execution.CarAssetId + ".VEH", "offline review"), saves, "Player",
            [new(SessionKind.Qualifying, "TEST_REVIEWED_SCENE", "Mustang"), new(SessionKind.Race, "TEST_REVIEWED_SCENE", "Mustang")],
            ImmutableDictionary<string, LmuSessionPhase>.Empty));
        var responses = LmuAvailabilityTestData.ValidResponses();
        var nativeCars = JsonNode.Parse(LmuAvailabilityTestData.CarsJson)!.AsArray();
        var nativeCar = nativeCars.OfType<JsonObject>().Single(c => c["id"]?.GetValue<string>() == seed.Execution.CarAssetId);
        nativeCar["vehFile"] = Path.Combine(install, seed.Execution.CarAssetId + ".VEH");
        responses[LmuAvailabilityEndpoints.AvailableVehicles] = new(200, nativeCars.ToJsonString());
        var coordinator = new OfficialCareerCoordinator(careers, source,
            new LmuAvailabilityService(new ScriptedAvailabilityHttp(responses)),
            new OfficialRunService(careers, automation, runs),
            new OfficialQualifyingEndService(careers, evidence), CareerCapabilities.IsolatedTest, profile: profile);
        var created = await coordinator.CreateCareerAsync(Guid.NewGuid());
        var result = await coordinator.BeginWeekendAsync(Guid.NewGuid(), created.CareerId!.Value, new EventId(second.Id), seed.Execution.CarAssetId);
        Assert.True(result.IsSuccess, result.Reason);
        Assert.Equal(TimeSpan.FromMinutes(12), bridge.LastRequest!.Sessions[1].Length);
        Assert.Equal(80, bridge.LastRequest.Sessions[1].Weather[4].RainChance);
        Assert.Equal(91, bridge.LastRequest.AiDifficulty);
        var snapshot = (await careers.LoadAsync(created.CareerId.Value))!;
        Assert.Equal(new EventId(second.Id), snapshot.ActiveBinding!.EventId);
        Assert.NotNull(snapshot.ActiveBinding.ExecutionProfileSha256);
        Assert.Equal(12, snapshot.ActiveExecution!.Setup.Sessions[1].Length.TotalMinutes);
        var editable = source.Pack;
        await coordinator.SaveContentAsync(editable with { Events = [
            editable.Events[0] with { Title = "Updated unrelated race" },
            editable.Events[1] with { X = editable.Events[1].X + 112 }
        ] });
        Assert.Equal("Updated unrelated race", source.Pack.Events[0].Title);
        var active = source.Pack.Events[1];
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.SaveContentAsync(source.Pack with { Events = [
            source.Pack.Events[0], active with { Execution = active.Execution with { WearMultiplier = 2 } }
        ] }));
        Assert.Equal(snapshot.ActiveExecution.SetupSha256, (await careers.LoadAsync(created.CareerId.Value))!.ActiveExecution!.SetupSha256);
    }

    [Theory]
    [InlineData(false, false, false, false, null, 2)]
    [InlineData(false, false, true, false, null, 2)]
    [InlineData(true, false, true, false, null, 2)]
    [InlineData(false, true, true, false, null, 2)]
    [InlineData(false, false, false, true, null, 2)]
    [InlineData(false, true, false, true, null, 2)]
    [InlineData(false, false, false, false, "60_25_IRON3680959B", 2)]
    [InlineData(false, false, false, false, "59_25_UNITEB30E8CF", 2)]
    [InlineData(false, false, false, false, "59_25_UNITEB30E8CF", 7)]
    public async Task Native_weekend_identity_survives_restart_and_settles_without_lifecycle(bool restartBeforeSettle, bool failRecording, bool preEnrolled, bool failRaceSettlement, string? selectedCar, int racePosition)
    {
        Directory.CreateDirectory(_root);
        var install = Path.Combine(_root, "install");
        Directory.CreateDirectory(install);
        await File.WriteAllTextAsync(Path.Combine(install, "LeMansUltimate.exe"), "offline fake");
        Directory.CreateDirectory(LmuResultWatcher.ResultsDirectoryFor(install));
        var saves = Path.Combine(_root, "saves");
        Directory.CreateDirectory(Path.Combine(saves, "Race Weekend Saves"));
        Directory.CreateDirectory(Path.Combine(saves, "Backup Saves"));
        var settings = new LmuSettingsStore(_root);
        await settings.SaveAsync(LmuSettings.Default(1) with { InstallDirectory = install });
        var runStore = new LmuRunStore(_root);
        var evidence = new LmuEvidenceStore(_root);
        var observer = new ControlledObserver();
        var activity = new TestActivity();
        var bridge = new FakeQrBridge(LmuResultWatcher.ResultsDirectoryFor(install)) { RaceClassPosition = racePosition };
        var launcher = new FakeLauncher();
        LmuAutomationCoordinator OpenAutomation() => new(bridge, launcher, settings, runStore, evidence,
            startupTimeout: null, operationLockPath: null, operationGuard: null, operationLeaseTimeout: null,
            manualResultChecks: restartBeforeSettle);
        var automation = OpenAutomation();
        var careers = new FailQEndOnceStore(Path.Combine(_root, "careers"))
        { FailNextQEnd = failRecording, FailNextRaceReceipt = failRaceSettlement };
        var responses = LmuAvailabilityTestData.ValidResponses();
        if (selectedCar is not null)
        {
            var cars = JsonNode.Parse(LmuAvailabilityTestData.CarsJson)!.AsArray();
            cars.Add(new JsonObject { ["id"] = selectedCar, ["desc"] = "Selected GT3",
                ["fullPathTree"] = "WEC 2025, GT3, Selected GT3", ["isOwned"] = true,
                ["vehFile"] = Path.Combine(install, "Installed", selectedCar + ".VEH") });
            responses[LmuAvailabilityEndpoints.AvailableVehicles] = new(200, cars.ToJsonString());
        }
        var availabilityHttp = new ScriptedAvailabilityHttp(responses);
        var availability = new LmuAvailabilityService(availabilityHttp);
        var profile = new TestProfileSource(new(DispatchProfile.Version,
            new(TestEventContent.TrackAssetId, TestEventContent.CarAssetId,
                FactsTestData.TrackData, "TEST_REVIEWED_SCENE", TestEventContent.CarAssetId + ".VEH", "offline review"),
            saves, "Player", [new(SessionKind.Qualifying, "TEST_REVIEWED_SCENE", "Mustang"), new(SessionKind.Race, "TEST_REVIEWED_SCENE", "Mustang")],
            new Dictionary<string, LmuSessionPhase> { ["q"] = LmuSessionPhase.Qualifying, ["r"] = LmuSessionPhase.Race }.ToImmutableDictionary()));
        OfficialCareerCoordinator Make(bool configured = true, bool enabled = true, LmuAutomationCoordinator? runCoordinator = null) => new(careers,
            TestContentSource.Instance, availability, new OfficialRunService(careers, runCoordinator ?? automation, runStore), new OfficialQualifyingEndService(careers, evidence),
            enabled ? CareerCapabilities.IsolatedTest with { SettlementEnabled = true } : CareerCapabilities.Current,
            profile: configured ? profile : null, lifecycleObserver: observer,
            finality: new OfficialFinalityService(careers, evidence), settlement: new OfficialSettlementService(careers, evidence), activity: activity);
        var coordinator = Make();
        var created = await coordinator.CreateCareerAsync(Guid.NewGuid());
        var careerId = created.CareerId!.Value;
        var fresh = (await careers.LoadAsync(careerId))!;
        Assert.Equal(2.50m, fresh.Safety.GradeScore);
        Assert.Empty(fresh.Career.ClaimedGoals);
        var beforeBegin = (await careers.LoadAsync(careerId))!.Revision;
        var readsBeforeBegin = availabilityHttp.Calls.Count;
        Assert.False((await Make(enabled: false).BeginWeekendAsync(Guid.NewGuid(), careerId)).IsSuccess);
        Assert.False((await Make(configured: false).BeginWeekendAsync(Guid.NewGuid(), careerId)).IsSuccess);
        Assert.Equal(beforeBegin, (await careers.LoadAsync(careerId))!.Revision);
        Assert.Equal(readsBeforeBegin, availabilityHttp.Calls.Count);
        if (preEnrolled) Assert.True((await coordinator.EnrollAsync(Guid.NewGuid(), careerId)).IsSuccess);
        var readsBefore = availabilityHttp.Calls.Count;
        var revisionBefore = (await careers.LoadAsync(careerId))!.Revision;
        Assert.False((await Make(configured: false).PreDispatchAsync(Guid.NewGuid(), careerId)).IsSuccess);
        Assert.False((await Make(enabled: false).PreDispatchAsync(Guid.NewGuid(), careerId)).IsSuccess);
        Assert.Equal(readsBefore, availabilityHttp.Calls.Count);
        Assert.Equal(revisionBefore, (await careers.LoadAsync(careerId))!.Revision);
        var ready = await coordinator.LoadAsync(careerId);
        Assert.True(ready.Capabilities.DispatchEnabled);
        Assert.True(ready.Selected!.DefaultExecutionMapping.IsReady);
        var dispatchId = Guid.NewGuid();
        var dispatch = selectedCar is null ? await coordinator.BeginWeekendAsync(dispatchId, careerId)
            : await coordinator.BeginWeekendAsync(dispatchId, careerId, selectedCar);
        Assert.True(dispatch.IsSuccess, dispatch.Reason);
        Assert.Equal(1, bridge.SetupCalls);
        Assert.Equal(0, launcher.LaunchCalls);
        var settlementCoordinator = coordinator;
        if (restartBeforeSettle)
        {
            var beforeRestart = (await careers.LoadAsync(careerId))!;
            Assert.Equal(LmuRunStatus.AwaitingResult, (await runStore.LoadAsync())!.Status);
            var restarted = OpenAutomation();
            await restarted.InitializeAsync();
            var attempt = beforeRestart.ActiveBinding!.AttemptId;
            settlementCoordinator = Make(runCoordinator: restarted);
            Assert.Equal(LmuRunStatus.Interrupted,
                (await settlementCoordinator.ReadRunForStatusCheckAsync(careerId, attempt, CancellationToken.None))!.Status);
            var recovered = await settlementCoordinator.ResumeWeekendObservationAsync(Guid.NewGuid(), careerId, attempt);
            Assert.True(recovered.IsSuccess, recovered.Reason);
            Assert.Equal(LmuRunStatus.EvidenceCaptured, (await runStore.LoadAsync())!.Status);
        }
        var captured = (await careers.LoadAsync(careerId))!;
        var binding = captured.ActiveBinding!;
        Assert.NotNull(binding);
        var expectedCar = selectedCar ?? TestEventContent.CarAssetId;
        Assert.Equal([expectedCar], binding.Content.Ownership.Cars.ToArray());
        Assert.Equal(expectedCar, bridge.LastRequest!.CarAssetId);
        Assert.Equal(expectedCar + ".VEH", captured.ActiveExecution!.Eligibility!.ExpectedVehicleFile);
        Assert.All(captured.ActiveExecution.Eligibility.Sessions, session => Assert.Equal(expectedCar, session.ExpectedCarAssetId));
        if (selectedCar is not null)
        {
            var changedCar = await coordinator.BeginWeekendAsync(Guid.NewGuid(), careerId, TestEventContent.CarAssetId);
            Assert.False(changedCar.IsSuccess);
            Assert.Equal(1, bridge.SetupCalls);
            Assert.Equal(expectedCar, (await careers.LoadAsync(careerId))!.ActiveExecution!.Setup.CarAssetId);
        }
        Assert.Empty(captured.Verified!.Receipts);
        Assert.Empty(captured.Career.ClaimedGoals);
        Assert.Empty(captured.Verified.QualifyingEnds);
        Assert.False(coordinator.HasPendingLifecycle(careerId, binding.AttemptId));
        Assert.Equal("NativeBound", dispatch.Workspace.Selected!.Lifecycle.State);
        Assert.Equal(FakeQrBridge.NativeId, dispatch.Workspace.Selected.Execution!.NativeSessionId);
        Assert.Equal(FakeQrBridge.NativeId, captured.ActiveExecution.NativeSessionId);
        Assert.Equal(FakeQrBridge.NativeId, (await runStore.LoadAsync())!.NativeSessionId);
        Assert.All(captured.ActiveExecution.Checkpoint!.Sessions,
            candidate => Assert.Equal(FakeQrBridge.NativeId, candidate.Evidence!.NativeSessionId));
        // The obsolete Q-end write seam is never reached, even when configured to fail.
        Assert.Equal(failRecording, careers.FailNextQEnd);
        var restartedSnapshot = await new OfficialCareerStore(Path.Combine(_root, "careers")).LoadAsync(careerId);
        Assert.Equal(FakeQrBridge.NativeId, restartedSnapshot!.ActiveExecution!.NativeSessionId);
        if (failRecording && !failRaceSettlement)
        {
            static LmuArchivedEvidence Strip(LmuArchivedEvidence a) => a with { NativeSessionId = null, NativeLoadTimestamp = null };
            await careers.MutateAsync(careerId, null, (s, _) =>
            {
                var execution = s.ActiveExecution!;
                return (s with { ActiveExecution = execution with { NativeSessionId = null,
                    Checkpoint = execution.Checkpoint! with { NativeSessionId = null,
                        Sessions = execution.Checkpoint.Sessions.Select(c => c with { Evidence = Strip(c.Evidence!) }).ToImmutableArray() } },
                    Reviews = s.Reviews.Select(r => r with { Evidence = r.Evidence with { Archive = Strip(r.Evidence.Archive) } }).ToImmutableArray(),
                    Revision = s.Revision + 1 }, true);
            }, CancellationToken.None);
            var lost = (await runStore.LoadAsync())!;
            lost = lost with { NativeSessionId = null, Sessions = lost.Sessions.Select(s => s with { Evidence = Strip(s.Evidence!) }).ToList() };
            await runStore.SaveAsync(lost);
            await runStore.SaveAsync(lost); // no surviving ID in the latest-run backup either
            var preview = await coordinator.PreviewCloseAttemptAsync(careerId, binding.AttemptId);
            Assert.NotNull(preview.Intent);
            var beforeClose = (await careers.LoadAsync(careerId))!;
            activity.Active = true;
            Assert.Null((await coordinator.PreviewCloseAttemptAsync(careerId, binding.AttemptId)).Intent);
            var closeRequest = Guid.NewGuid();
            Assert.False((await coordinator.CloseAttemptAsync(closeRequest, preview.Intent!)).IsSuccess);
            Assert.Equal(beforeClose.Revision, (await careers.LoadAsync(careerId))!.Revision);
            activity.Active = false;
            var closed = await coordinator.CloseAttemptAsync(closeRequest, preview.Intent!);
            Assert.True(closed.IsSuccess, closed.Reason);
            var preserved = (await careers.LoadAsync(careerId))!;
            Assert.Null(preserved.ActiveBinding);
            Assert.Single(preserved.Verified!.ClosedAttempts!.Value);
            Assert.Empty(preserved.Verified.Receipts);
            Assert.Equal(OfficialCareerStore.PayloadFingerprint(beforeClose.Safety), OfficialCareerStore.PayloadFingerprint(preserved.Safety));
            var rows = LMUPowerPack.App.Ui.Career.CareerResultsProjection.Build(closed.Workspace.Selected, [], await runStore.LoadAsync(), null);
            Assert.Equal(2, rows.Length);
            Assert.All(rows, row => { Assert.True(row.ClosedWithoutSettlement); Assert.NotEqual("Pending", row.Safety); });
            Assert.True((await Make().CloseAttemptAsync(closeRequest, preview.Intent!)).IsSuccess);
            Assert.Equal(preserved.Revision, (await careers.LoadAsync(careerId))!.Revision);
            var next = await coordinator.BeginWeekendAsync(Guid.NewGuid(), careerId);
            Assert.True(next.IsSuccess, next.Reason);
            Assert.Equal(2, bridge.SetupCalls);
            return;
        }
        var settleId = Guid.NewGuid();
        var beforeGuard = captured.Revision;
        Assert.False((await Make(enabled: false).SettleAttemptAsync(settleId, careerId, binding.AttemptId)).IsSuccess);
        Assert.Equal(beforeGuard, (await careers.LoadAsync(careerId))!.Revision);
        if (restartBeforeSettle)
        {
            Assert.Equal(FakeQrBridge.NativeId, (await settlementCoordinator.LoadAsync(careerId)).Selected!.Execution!.NativeSessionId);
            await careers.MutateAsync(careerId, null, (s, _) =>
            {
                static LmuArchivedEvidence Strip(LmuArchivedEvidence a) => a with { NativeSessionId = null, NativeLoadTimestamp = null };
                var execution = s.ActiveExecution!;
                return (s with
                {
                    ActiveExecution = execution with { NativeSessionId = null,
                        Checkpoint = execution.Checkpoint! with { NativeSessionId = null,
                            Sessions = execution.Checkpoint.Sessions.Select(c => c with { Evidence = Strip(c.Evidence!) }).ToImmutableArray() } },
                    Reviews = s.Reviews.Select(r => r with { Evidence = r.Evidence with { Archive = Strip(r.Evidence.Archive) } }).ToImmutableArray(),
                    Revision = s.Revision + 1
                }, true);
            }, CancellationToken.None);
            var recovery = await settlementCoordinator.PreviewNativeBindingRecoveryAsync(careerId, binding.AttemptId);
            Assert.NotNull(recovery.Intent);
            Assert.True((await settlementCoordinator.RecoverNativeBindingAsync(Guid.NewGuid(), recovery.Intent!)).IsSuccess);
            var recovered = (await careers.LoadAsync(careerId))!;
            Assert.Empty(recovered.Verified!.Receipts); // repair does not award anything
            Assert.Empty(recovered.Verified.QualifyingEnds);
        }
        CareerOperationResult settled = null!;
        await using var controller = new LMUPowerPack.App.Ui.Career.CareerSessionController(
            settlementCoordinator.BeginWeekendAsync,
            async (id, career, attempt, ct) =>
            {
                settleId = id;
                return settled = await settlementCoordinator.SettleAttemptAsync(id, career, attempt, ct);
            }, settlementCoordinator.RecordLifecycleAsync);
        var settlementCard = LMUPowerPack.App.Ui.Career.CareerUiProjection.Project(
            await settlementCoordinator.LoadAsync(careerId), TestEventContent.Content);
        Assert.True(settlementCard.CanSettle);
        var checkedResults = await settlementCoordinator.ResumeWeekendObservationAsync(Guid.NewGuid(), careerId, binding.AttemptId);
        Assert.True(checkedResults.IsSuccess, checkedResults.Reason);
        var waiting = (await careers.LoadAsync(careerId))!;
        Assert.Empty(waiting.Verified!.Receipts);
        Assert.Empty(waiting.SafetyLedger);
        Assert.Empty(waiting.Career.ClaimedGoals);

        Assert.True(controller.SettleAttempt(careerId, binding.AttemptId));
        await controller.Completion;
        if (failRaceSettlement)
        {
            Assert.False(settled.IsSuccess);
            Assert.Contains("commit failed", settled.Reason);
            Assert.False(careers.FailNextRaceReceipt);
            var partial = (await careers.LoadAsync(careerId))!;
            var qReceipt = Assert.Single(partial.Verified!.Receipts);
            Assert.Equal(SessionKind.Qualifying, qReceipt.Kind);
            Assert.Equal(OfficialCareerCoordinator.StepRequestId(settleId, "settle:" + binding.Sessions[0].SessionId.Value), qReceipt.RequestId);
            Assert.Single(partial.Finality!.Finalities);
            if (failRecording)
            {
                var preview = await coordinator.PreviewCloseAttemptAsync(careerId, binding.AttemptId);
                Assert.NotNull(preview.Intent);
                var closed = await coordinator.CloseAttemptAsync(Guid.NewGuid(), preview.Intent!);
                Assert.True(closed.IsSuccess, closed.Reason);
                var preserved = (await careers.LoadAsync(careerId))!;
                Assert.Single(preserved.Verified!.Receipts);
                Assert.Equal(qReceipt.RequestFingerprint, preserved.Verified.Receipts[0].RequestFingerprint);
                Assert.Equal(OfficialCareerStore.PayloadFingerprint(partial.Safety), OfficialCareerStore.PayloadFingerprint(preserved.Safety));
                Assert.True(Assert.Single(preserved.Verified.ClosedAttempts!.Value).OriginalFinality.HasState);
                Assert.True((await coordinator.EnrollAsync(Guid.NewGuid(), careerId)).IsSuccess);
                return;
            }
            var beforeRetry = partial.Revision;
            settled = await Make().SettleAttemptAsync(settleId, careerId, binding.AttemptId);
            var afterRetry = (await careers.LoadAsync(careerId))!;
            Assert.Equal(beforeRetry + 1, afterRetry.Revision);
            Assert.Equal(qReceipt.RequestFingerprint, afterRetry.Verified!.Receipts.Single(receipt => receipt.Kind == SessionKind.Qualifying).RequestFingerprint);
            Assert.Null(afterRetry.Finality); // terminal settlement clears active finality state
            Assert.Single(afterRetry.Verified.CompletedAttempts);
            Assert.Equal(OfficialCareerCoordinator.StepRequestId(settleId, "settle:" + binding.Sessions[1].SessionId.Value),
                afterRetry.Verified.Receipts.Single(receipt => receipt.Kind == SessionKind.Race).RequestId);
        }
        {
            Assert.True(settled.IsSuccess, settled.Reason);
            var final = (await careers.LoadAsync(careerId))!;
            Assert.Equal(2, final.Verified!.Receipts.Length);
            var expectedStars = 1 + (racePosition <= 3 ? 1 : 0) + (racePosition == 1 ? 1 : 0);
            Assert.Equal(expectedStars, final.Career.ClaimedGoals.Count);
            Assert.Contains(TestEventContent.FinishGoal, final.Career.ClaimedGoals);
            var raceReceipt = settled.Workspace.Selected!.Receipts.Single(receipt =>
                receipt.Source == CareerReceiptSource.VerifiedLmu && receipt.Kind == SessionKind.Race);
            Assert.True(raceReceipt.GoalDetailsAvailable);
            Assert.Equal(expectedStars, raceReceipt.GoalDetails.Count(goal => goal.Status == CareerReceiptGoalStatus.Met));
            Assert.Contains(raceReceipt.GoalDetails, goal => goal.GoalId == TestEventContent.FinishGoal && goal.Stars > 0);
            var resultRows = LMUPowerPack.App.Ui.Career.CareerResultsProjection.Build(settled.Workspace.Selected, [], null, null);
            Assert.Equal(expectedStars, resultRows.Single(row => row.Key == "receipt:" + raceReceipt.SessionId.Value).AwardedStars);
            var summary = LMUPowerPack.App.Ui.Career.CareerWeekendSummary.Build(settled.Workspace.Selected, [], binding.AttemptId)!;
            var race = summary.Sessions.Single(s => s.Kind == SessionKind.Race);
            Assert.Equal(expectedStars, race.AwardedStars);
            Assert.Equal(racePosition, race.Position);
            Assert.Equal(2.50m, summary.Sessions[0].SafetyRating!.BeforeScore);
            Assert.Single(final.Verified.CompletedAttempts);
            if (restartBeforeSettle)
                Assert.Single(final.Verified.CompletedAttempts[0].OriginalExecution.NativeBindingRecoveries!.Value);
            var replay = await coordinator.SettleAttemptAsync(settleId, careerId, binding.AttemptId);
            Assert.Equal(CareerOperationStatus.Replayed, replay.Status);
            Assert.Equal(final.Revision, (await careers.LoadAsync(careerId))!.Revision);
            var restartedReplay = await Make().SettleAttemptAsync(Guid.NewGuid(), careerId, binding.AttemptId);
            Assert.Equal(CareerOperationStatus.Replayed, restartedReplay.Status);
            Assert.Equal(final.Revision, (await careers.LoadAsync(careerId))!.Revision);
        }
        Assert.True((selectedCar is null ? await coordinator.BeginWeekendAsync(dispatchId, careerId)
            : await coordinator.BeginWeekendAsync(dispatchId, careerId, selectedCar)).IsSuccess);
        Assert.Equal(1, bridge.SetupCalls);
        {
            var next = await coordinator.EnrollAsync(Guid.NewGuid(), careerId);
            Assert.True(next.IsSuccess, next.Reason);
            Assert.NotEqual(binding.AttemptId, next.AttemptId);
            Assert.Equal("Unknown", next.Workspace.Selected!.Lifecycle.State);
            Assert.Empty(next.Workspace.Selected.Lifecycle.QualifyingEnds);
            var wrongSession = await coordinator.GetReadinessAsync(careerId, next.AttemptId!.Value,
                binding.Sessions[0].SessionId);
            Assert.False(wrongSession.SessionBound);
            Assert.False(wrongSession.EvidenceCollected);
            Assert.False(wrongSession.ReviewPresent);
            Assert.False(wrongSession.FinalityPresent);
            Assert.False(wrongSession.QualifyingEndPresent);
            Assert.Single(await careers.LoadAllAsync(), c => c.ActiveBinding is not null);
            var closeNewEnrollment = await coordinator.PreviewCloseAttemptAsync(careerId, next.AttemptId.Value);
            Assert.NotNull(closeNewEnrollment.Intent);
            var released = await coordinator.CloseAttemptAsync(Guid.NewGuid(), closeNewEnrollment.Intent!);
            Assert.True(released.IsSuccess, released.Reason);
            var releasedSnapshot = (await careers.LoadAsync(careerId))!;
            Assert.Null(releasedSnapshot.ActiveBinding);
            Assert.Equal(ResultState.Finished, releasedSnapshot.Career.Stages[binding.StageId].Result);
        }
    }

    private sealed record TestProfileSource(DispatchProfile Current) : IDispatchProfileSource
    {
        public string Reason => "offline configured";
    }

    private sealed class TestActivity : ILmuAttemptActivity
    {
        internal bool Active;
        public Task<LmuAttemptActivity> ObserveAsync(long? nativeId, CancellationToken ct) => Task.FromResult(
            new LmuAttemptActivity(Active, false, Active ? "LMU is still running this attempt." : "LMU is idle.") { IsIdle = !Active });
    }

    [Fact]
    public async Task Creation_committed_but_reply_failed_reconciles_same_request_without_duplicate_career()
    {
        var careers = new CommitThenFailStore(Path.Combine(_root, "careers"));
        var settings = new LmuSettingsStore(_root);
        var runStore = new LmuRunStore(_root);
        var evidence = new LmuEvidenceStore(_root);
        var automation = new LmuAutomationCoordinator(new FakeQrBridge(Path.Combine(_root, "results")),
            new FakeLauncher(), settings, runStore, evidence);
        var coordinator = new OfficialCareerCoordinator(careers, TestContentSource.Instance,
            new LmuAvailabilityService(new ScriptedAvailabilityHttp(LmuAvailabilityTestData.ValidResponses())),
            new OfficialRunService(careers, automation, runStore),
            new OfficialQualifyingEndService(careers, evidence));
        var requestId = Guid.NewGuid();
        var first = await coordinator.CreateCareerAsync(requestId);
        Assert.True(first.IsSuccess, first.Reason);
        var retry = await coordinator.CreateCareerAsync(requestId);
        Assert.Equal(first.CareerId, retry.CareerId);
        Assert.Equal(CareerOperationStatus.Replayed, retry.Status);
        Assert.Single(await careers.LoadAllAsync());
    }

    [Fact]
    public async Task Named_entry_persists_pending_then_locks_manual_AI_and_preserves_legacy_data()
    {
        var careers = new OfficialCareerStore(Path.Combine(_root, "careers"));
        var settings = new LmuSettingsStore(_root);
        var runs = new LmuRunStore(_root);
        var evidence = new LmuEvidenceStore(_root);
        var automation = new LmuAutomationCoordinator(new FakeQrBridge(Path.Combine(_root, "results")),
            new FakeLauncher(), settings, runs, evidence);
        var coordinator = new OfficialCareerCoordinator(careers, TestContentSource.Instance,
            new LmuAvailabilityService(new ScriptedAvailabilityHttp(LmuAvailabilityTestData.ValidResponses())),
            new OfficialRunService(careers, automation, runs),
            new OfficialQualifyingEndService(careers, evidence), CareerCapabilities.IsolatedTest);
        var legacyId = new CareerId("legacy");
        await careers.CreateAsync(legacyId);
        var legacyBytes = await File.ReadAllBytesAsync(careers.SnapshotPath(legacyId));
        await Assert.ThrowsAsync<OfficialPersistenceException>(() => coordinator.CreateCareerAsync(Guid.NewGuid(), "   "));
        var created = await coordinator.CreateCareerAsync(Guid.NewGuid(), "  New driver  ");
        var id = created.CareerId!.Value;
        var pending = (await new OfficialCareerStore(careers.DirectoryPath).LoadAsync(id))!;
        Assert.Equal("New driver", pending.Entry!.Name);
        Assert.Null(pending.Entry.InitialAi);
        Assert.Null(pending.Verified!.Creation); // Pending must not claim a manual 95.
        Assert.Null(pending.ActiveBinding);
        Assert.Equal(2.5m, pending.Safety.GradeScore);
        Assert.Empty(pending.Career.ClaimedGoals);
        var blocked = await coordinator.EnrollAsync(Guid.NewGuid(), id);
        Assert.False(blocked.IsSuccess);
        Assert.Null((await careers.LoadAsync(id))!.ActiveBinding);
        await coordinator.ConfirmManualAiAsync(id, "ignored rename", 80);
        var rated = (await careers.LoadAsync(id))!;
        Assert.Equal("New driver", rated.Entry!.Name);
        Assert.Equal("Manual", rated.Entry.AiSource);
        Assert.Equal(80, rated.Entry.EffectiveAi(0));
        Assert.Equal(100, rated.Entry.EffectiveAi(30));
        await Assert.ThrowsAsync<OfficialPersistenceException>(() => coordinator.ConfirmManualAiAsync(id, "New driver", 90));
        Assert.Equal(legacyBytes, await File.ReadAllBytesAsync(careers.SnapshotPath(legacyId)));
        await coordinator.ConfirmManualAiAsync(legacyId, "Legacy driver", 85);
        Assert.Equal("Legacy driver", (await careers.LoadAsync(legacyId))!.Entry!.Name);
        Assert.Empty((await careers.LoadAsync(id))!.SafetyLedger);
        await Assert.ThrowsAsync<OfficialPersistenceException>(() => careers.DeleteAsync(id, id, rated.Revision, runs, evidence, default));
        await careers.DeleteAsync(id, legacyId, rated.Revision, runs, evidence, default);
        Assert.Null(await careers.LoadAsync(id));
        Assert.False(File.Exists(careers.SnapshotPath(id) + ".bak"));
        Assert.Equal(85, (await careers.LoadAsync(legacyId))!.Entry!.InitialAi);
    }

    [Fact]
    public async Task Placement_AI_adjustment_keeps_baseline_and_bounds_and_survives_restart()
    {
        var careers = new OfficialCareerStore(Path.Combine(_root, "careers"));
        var runs = new LmuRunStore(_root);
        var evidence = new LmuEvidenceStore(_root);
        var automation = new LmuAutomationCoordinator(new FakeQrBridge(Path.Combine(_root, "results")),
            new FakeLauncher(), new LmuSettingsStore(_root), runs, evidence);
        var coordinator = new OfficialCareerCoordinator(careers, TestContentSource.Instance,
            new LmuAvailabilityService(new ScriptedAvailabilityHttp(LmuAvailabilityTestData.ValidResponses())),
            new OfficialRunService(careers, automation, runs), new OfficialQualifyingEndService(careers, evidence));
        var created = await coordinator.CreateCareerAsync(Guid.NewGuid(), "Placement driver");
        var id = created.CareerId!.Value;
        await Assert.ThrowsAsync<OfficialPersistenceException>(() => coordinator.SetAiAdjustmentAsync(id, 1, 0));
        await coordinator.ConfirmPlacementAsync(id, 90, "measured-test-v1", 115.123, default);
        var before = (await careers.LoadAsync(id))!;
        await coordinator.SetAiAdjustmentAsync(id, -5, before.Revision);
        var reloaded = (await new OfficialCareerStore(careers.DirectoryPath).LoadAsync(id))!;
        Assert.Equal(before.Entry! with { AiAdjustment = -5 }, reloaded.Entry);
        Assert.Equal(85, reloaded.Entry!.EffectiveAi(0));
        Assert.Equal(87, reloaded.Entry.EffectiveAi(2));
        var projected = (await coordinator.LoadAsync(id)).Selected!.Ai!;
        Assert.Equal(90, projected.InitialValue);
        Assert.Equal(-5, projected.CareerAdjustment);
        Assert.Equal(85, projected.EffectiveValue);
        Assert.True(projected.IsConsistent);
        await Assert.ThrowsAsync<OfficialPersistenceException>(() => coordinator.SetAiAdjustmentAsync(id, 0, before.Revision));
        await Assert.ThrowsAsync<OfficialPersistenceException>(() => coordinator.SetAiAdjustmentAsync(id, 6, reloaded.Revision));
        Assert.Equal(reloaded.Revision, (await careers.LoadAsync(id))!.Revision);
        await coordinator.SetAiAdjustmentAsync(id, 0, reloaded.Revision);
        Assert.Equal(before.Entry, (await careers.LoadAsync(id))!.Entry);
        Assert.Throws<OfficialPersistenceException>(() => new CareerEntry("Low", 75, "Manual") { AiAdjustment = -1 }.Validate());
        Assert.Throws<OfficialPersistenceException>(() => new CareerEntry("High", 100, "Manual") { AiAdjustment = 1 }.Validate());
    }

    [Fact]
    public void Measured_placement_baseline_uses_nearest_lower_tie_and_clamps_endpoints()
    {
        var baseline = new LMUPowerPack.App.Ui.Career.PlacementBaseline("measured-test-v1", "wec2025", "track", "monza-gp",
            "car", LMUPowerPack.App.Ui.Career.PlacementSessionService.Conditions, 95, "content",
            new[] { 75, 80, 85, 90, 95, 100 }.Select(ai => new LMUPowerPack.App.Ui.Career.PlacementReferenceLap(ai, 200 - ai)).ToArray(),
            "isolated unit-test reference; not production baseline");
        Assert.Equal(80, LMUPowerPack.App.Ui.Career.PlacementSessionService.Match(baseline, 119.5));
        Assert.Equal(75, LMUPowerPack.App.Ui.Career.PlacementSessionService.Match(baseline, 160));
        Assert.Equal(100, LMUPowerPack.App.Ui.Career.PlacementSessionService.Match(baseline, 90));
        Assert.Throws<InvalidDataException>(() => LMUPowerPack.App.Ui.Career.PlacementSessionService.Match(baseline with { Laps = [] }, 110));
    }

    [Theory]
    [InlineData(126.559, 75)]
    [InlineData(122.154, 80)]
    [InlineData(118.369, 85)]
    [InlineData(115.123, 90)]
    [InlineData(112.863, 95)]
    [InlineData(111.045, 100)]
    [InlineData(120, 83)]
    [InlineData(112.1358, 97)]
    [InlineData(112.3176, 96)]
    [InlineData(140, 75)]
    [InlineData(100, 100)]
    public void Shipped_shared_GT3_anchors_interpolate_integer_AI(double seconds, int expected)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Content", "placement-baselines.json");
        var baselines = System.Text.Json.JsonSerializer.Deserialize<LMUPowerPack.App.Ui.Career.PlacementBaseline[]>(
            File.ReadAllText(path), new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        var baseline = Assert.Single(baselines!);
        Assert.Equal("*", baseline.CarAssetId);
        Assert.Equal(LMUPowerPack.App.Ui.Career.PlacementSessionService.Conditions, baseline.Conditions);
        Assert.Equal(6, baseline.Laps.Count);
        Assert.Equal(expected, LMUPowerPack.App.Ui.Career.PlacementSessionService.Match(baseline, seconds));
    }

    [Fact]
    public async Task Deletion_removes_only_target_evidence_and_keeps_shared_backup_and_global_run_references()
    {
        var store = new OfficialCareerStore(Path.Combine(_root, "official"));
        var target = await store.CreateAsync(new CareerId("target"));
        var selected = await store.CreateAsync(new CareerId("selected"));
        var evidence = new LmuEvidenceStore(_root);
        var runs = new LmuRunStore(_root);
        var hash = new string('A', 64);
        var own = evidence.ArchivePathFor("own", hash);
        var shared = evidence.ArchivePathFor("shared", hash);
        var global = evidence.ArchivePathFor("global", hash);
        foreach (var path in new[] { own, shared, global })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "archive fixture");
        }
        // Only reference scanning is under test: backups are never promoted into snapshots.
        await File.WriteAllTextAsync(store.SnapshotPath(target.Career.Id) + ".bak",
            System.Text.Json.JsonSerializer.Serialize(new { archivedPath = own, runId = "shared", sha256 = hash,
                evidence = new { archivedPath = global } }));
        await File.WriteAllTextAsync(store.SnapshotPath(selected.Career.Id) + ".bak",
            System.Text.Json.JsonSerializer.Serialize(new { runId = "shared", sha256 = hash }));
        await File.WriteAllTextAsync(runs.FilePath + ".bak",
            System.Text.Json.JsonSerializer.Serialize(new { archivedPath = global }));
        await store.DeleteAsync(target.Career.Id, selected.Career.Id, target.Revision, runs, evidence, default);
        Assert.False(File.Exists(own));
        Assert.True(File.Exists(shared));
        Assert.True(File.Exists(global));
        Assert.Single(await store.LoadAllAsync());
    }

    private sealed class CommitThenFailStore(string root) : OfficialCareerStore(root)
    {
        private bool _fail = true;
        protected override void CommitSnapshot(string tempPath, string targetPath, bool targetExists)
        {
            base.CommitSnapshot(tempPath, targetPath, targetExists);
            if (_fail) { _fail = false; throw new IOException("offline lost commit reply"); }
        }
    }

    private sealed class FailQEndOnceStore(string root) : OfficialCareerStore(root)
    {
        internal bool FailNextQEnd;
        internal bool FailNextRaceReceipt;
        protected override void CommitSnapshot(string tempPath, string targetPath, bool targetExists)
        {
            var json = JsonNode.Parse(File.ReadAllText(tempPath));
            if (FailNextQEnd && json?["verified"]?["qualifyingEnds"] is JsonArray { Count: > 0 })
            {
                FailNextQEnd = false;
                throw new IOException("offline injected Q-end commit failure");
            }
            if (FailNextRaceReceipt && json?["verified"]?["receipts"] is JsonArray receipts
                && receipts.Any(receipt => receipt?["kind"]?.ToString() == "Race"))
            {
                FailNextRaceReceipt = false;
                throw new IOException("offline injected Race receipt commit failure");
            }
            base.CommitSnapshot(tempPath, targetPath, targetExists);
        }
    }

    private sealed class ControlledObserver : ILmuSessionLifecycleObserver
    {
        private readonly object _sync = new();
        private LmuSessionPhase _phase;
        private TaskCompletionSource _observed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal async Task AdvanceAsync(LmuSessionPhase phase, CancellationToken ct)
        {
            Task wait;
            lock (_sync) { _phase = phase; _observed = new(TaskCreationOptions.RunContinuationsAsynchronously); wait = _observed.Task; }
            await wait.WaitAsync(TimeSpan.FromSeconds(10), ct);
            // ObserveAsync signals just before its caller appends; allow the caller to continue.
            await Task.Delay(20, ct);
        }
        public Task<LmuSessionLifecycleObservation> ObserveAsync(CancellationToken ct)
        {
            lock (_sync)
            {
                var result = new LmuSessionLifecycleObservation(_phase, _phase.ToString(), DateTimeOffset.UtcNow,
                    "offline-controlled", LmuLifecycleDigest.Of(_phase.ToString()));
                _observed.TrySetResult();
                return Task.FromResult(result);
            }
        }
    }

    private sealed class WrongAvailabilityVerifier(
        ILmuAvailabilityVerifier inner, bool wrongPurpose, bool wrongRequest) : ILmuAvailabilityVerifier
    {
        public async Task<LmuAvailabilitySnapshot> VerifyEnrollmentAsync(
            LmuAvailabilityRequest request, CancellationToken ct = default)
        {
            var effective = wrongRequest
                ? new LmuAvailabilityRequest(Guid.NewGuid(), request.SeasonId, request.TrackAssetId, request.CarAssetId)
                : request;
            return wrongPurpose
                ? await inner.VerifyPreDispatchAsync(effective, ct)
                : await inner.VerifyEnrollmentAsync(effective, ct);
        }

        public async Task<LmuAvailabilitySnapshot> VerifyPreDispatchAsync(
            LmuAvailabilityRequest request, CancellationToken ct = default)
        {
            var effective = wrongRequest
                ? new LmuAvailabilityRequest(Guid.NewGuid(), request.SeasonId, request.TrackAssetId, request.CarAssetId)
                : request;
            return wrongPurpose
                ? await inner.VerifyEnrollmentAsync(effective, ct)
                : await inner.VerifyPreDispatchAsync(effective, ct);
        }
    }

    private sealed class FakeLauncher : ILmuGameLauncher
    {
        internal int LaunchCalls;
        public string SteamLaunchUri => "unused";
        public string? ResolveExecutablePath(string installDirectory) =>
            Path.Combine(installDirectory, "LeMansUltimate.exe");
        public Task LaunchAsync(string installDirectory, CancellationToken ct)
        {
            LaunchCalls++;
            throw new InvalidOperationException("No launch is permitted by the coordinator test.");
        }
    }

    private sealed class FakeQrBridge(string resultsRoot) : ILmuBridge
    {
        internal const long NativeId = 1234567890;
        internal int SetupCalls;
        internal int CollectCalls;
        internal bool FailSetup;
        internal bool GeneratedBeforeFailure;
        internal int RaceClassPosition = 2;
        internal LmuWeekendSetupRequest? LastRequest;

        public string SimulatorId => "LMU";

        public Task<LmuSimulatorStatus> ProbeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new LmuSimulatorStatus(true, "fake"));

        public async Task<LmuWeekendSetupReport> SetUpWeekendAsync(LmuWeekendSetupRequest request,
            CancellationToken cancellationToken, Func<long, CancellationToken, Task>? persistNativeIdentity)
        {
            if (FailSetup && GeneratedBeforeFailure && persistNativeIdentity is not null)
                await persistNativeIdentity(NativeId, cancellationToken);
            return await SetUpWeekendAsync(request, cancellationToken);
        }

        public Task<LmuWeekendSetupReport> SetUpWeekendAsync(
            LmuWeekendSetupRequest request, CancellationToken cancellationToken)
        {
            SetupCalls++;
            LastRequest = request;
            if (FailSetup) throw new LmuAutomationException("fake setup failure after reservation");
            return Task.FromResult(new LmuWeekendSetupReport(true, [], new[]
            {
                new LmuSettingCheck("Season", "wec2025", "wec2025", LmuCheckStatus.Verified),
                new LmuSettingCheck("Track", "track", "track", LmuCheckStatus.Verified),
                new LmuSettingCheck("Car", "car", "car", LmuCheckStatus.Verified),
                new LmuSettingCheck("Length", "length", "length", LmuCheckStatus.Verified),
                new LmuSettingCheck("Sessions", "sessions", "sessions", LmuCheckStatus.Verified),
                new LmuSettingCheck("AI difficulty", request.AiDifficulty.ToString(), request.AiDifficulty.ToString(), LmuCheckStatus.Verified)
            }, ["Autodromo Nazionale Monza"], NativeId));
        }

        public async Task<LmuCollectedSession> AwaitSessionResultAsync(
            LmuSessionExpectation expectation, CancellationToken cancellationToken)
        {
            CollectCalls++;
            Directory.CreateDirectory(resultsRoot);
            var path = Path.Combine(resultsRoot, $"{expectation.Kind}-{Guid.NewGuid():N}.xml");
            await File.WriteAllTextAsync(path, Xml(expectation.Kind, expectation.CarAssetId, expectation.Length), Encoding.UTF8, cancellationToken);
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
            return new LmuCollectedSession(
                new LmuSessionResult(1, false, 0, []), [],
                new LmuEvidenceFile(path, bytes.LongLength, File.GetLastWriteTimeUtc(path),
                    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
                    "1.4000", expectation.Kind == SessionKind.Qualifying ? "Qualify" : "Race",
                     new DateTime(2026, 1, 1, 12, 0, 0), expectation.NativeSessionId));
        }

        private string Xml(SessionKind kind, string carAssetId, TimeSpan length)
        {
            var tag = kind == SessionKind.Qualifying ? "Qualify" : "Race";
            var minutes = (int)length.TotalMinutes;
            var classPosition = kind == SessionKind.Qualifying ? 1 : RaceClassPosition;
            return $"""
                <rFactorXML><RaceResults><TimeString>2026/01/01 12:00:00</TimeString>
                <TrackVenue>Autodromo Nazionale Monza</TrackVenue><TrackEvent>6 Hours of Monza</TrackEvent>
                <TrackData>{FactsTestData.TrackData}</TrackData>
                <{tag}><Minutes>{minutes}</Minutes>
                <Driver><Name>Player</Name><isPlayer>1</isPlayer>
                <VehFile>{carAssetId}.VEH</VehFile><VehName>GT3</VehName>
                <CarClass>GT3</CarClass><Position>1</Position><ClassPosition>{classPosition}</ClassPosition>
                <GridPos>1</GridPos><FinishStatus>Finished Normally</FinishStatus><Laps>1</Laps>
                <Lap num="1" et="0">50.0000</Lap></Driver>
                <Stream></Stream></{tag}>
                </RaceResults></rFactorXML>
                """;
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
