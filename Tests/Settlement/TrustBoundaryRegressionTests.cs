using System.Globalization;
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
using LMUPowerPack.Tests.Lmu.Availability;
using LMUPowerPack.Tests.Settlement.VerifiedSettlement;
using Xunit;

namespace LMUPowerPack.Tests.Settlement;

/// <summary>
/// Adversarial regressions for the two 2026-10-27 trust-boundary defects repaired in this change:
/// (1) a Q→Race proof's execution start must equal the durable dispatch request, so neither a
/// backdated context nor a rehashed persisted lifecycle can put observations before dispatch;
/// (2) an Enrollment admission's season/track/car must satisfy the exact frozen asset requirement,
/// and ambiguous (empty or multi-valued) requirements fail closed instead of matching an arbitrary
/// member. Each mutation recomputes every versioned fingerprint so a checksum-only defence cannot
/// make these pass. Legitimate exact-context and exact-asset positives guard against overrejection.
/// </summary>
public sealed class TrustBoundaryRegressionTests : IDisposable
{
    private const string LifecycleSource = "trust-boundary-test";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "opencode",
        "trust-boundary-regressions", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Qualifying_end_record_rejects_backdated_start_with_observations_before_durable_request()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root);
        var snapshot = await fixture.LoadAsync();
        var execution = Assert.IsType<OfficialRunExecution>(snapshot.ActiveExecution);
        var durableRequest = new DateTimeOffset(execution.RequestedAtUtc);
        var backdatedStart = durableRequest.AddMinutes(-30);
        Assert.True(backdatedStart.AddMinutes(5) < durableRequest,
            "fixture invariant: both observations must predate the durable request");
        var proof = BuildProof(fixture, execution, backdatedStart);
        Assert.Equal(QToRaceLifecycleState.Observed, proof.State);
        var before = await fixture.SnapshotBytesAsync();

        var result = await fixture.QualifyingEnd.RecordQualifyingEndAsync(
            VerifiedSettlementFixture.Career, fixture.Binding.AttemptId, fixture.QualifyingSession,
            Guid.NewGuid(), snapshot.Revision,
            new OfficialQualifyingEndObservation(OfficialQualifyingTransition.QualifyingToRace, proof));

        Assert.Equal(OfficialQualifyingEndStatus.Blocked, result.Status);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
        Assert.Equal(before, await fixture.SnapshotBytesAsync());
        Assert.Empty((await fixture.LoadAsync()).Verified?.QualifyingEnds ?? []);
    }

    [Fact]
    public async Task Qualifying_end_record_and_reload_accept_start_at_the_durable_request()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root);
        var snapshot = await fixture.LoadAsync();
        var execution = Assert.IsType<OfficialRunExecution>(snapshot.ActiveExecution);
        var durableRequest = new DateTimeOffset(execution.RequestedAtUtc);
        var proof = BuildProof(fixture, execution, durableRequest);

        var result = await fixture.QualifyingEnd.RecordQualifyingEndAsync(
            VerifiedSettlementFixture.Career, fixture.Binding.AttemptId, fixture.QualifyingSession,
            Guid.NewGuid(), snapshot.Revision,
            new OfficialQualifyingEndObservation(OfficialQualifyingTransition.QualifyingToRace, proof));

        Assert.Equal(OfficialQualifyingEndStatus.Applied, result.Status);
        var persisted = Assert.Single((await fixture.LoadAsync()).Verified!.QualifyingEnds);
        Assert.Equal(durableRequest, persisted.Lifecycle!.ExecutionStartedAtUtc);
        Assert.Equal(execution.RequestedAtUtc, persisted.Lifecycle.ExecutionStartedAtUtc.UtcDateTime);
        var reloaded = await new OfficialCareerStore(fixture.Root)
            .LoadAsync(VerifiedSettlementFixture.Career);
        Assert.NotNull(reloaded);
        Assert.Equal(persisted.QualifyingEndId,
            Assert.Single(reloaded.Verified!.QualifyingEnds).QualifyingEndId);
    }

    [Fact]
    public async Task Qualifying_end_load_rejects_rehashed_backdated_start_whose_observations_predate_durable_request()
    {
        using var fixture = await VerifiedSettlementFixture.CreateAsync(_root);
        var recorded = await fixture.RecordQualifyingEndAsync();
        Assert.Equal(OfficialQualifyingEndStatus.Applied, recorded.Status);
        var snapshot = await fixture.LoadAsync();
        var execution = Assert.IsType<OfficialRunExecution>(snapshot.ActiveExecution);
        var durableRequest = new DateTimeOffset(execution.RequestedAtUtc);
        var backdatedStart = durableRequest.AddMinutes(-30);
        Assert.True(backdatedStart.AddMinutes(5) < durableRequest,
            "tamper invariant: both persisted observations must predate the durable request");
        var end = Assert.Single(snapshot.Verified!.QualifyingEnds);
        var lifecycle = Assert.IsType<OfficialQToRaceLifecycleRecord>(end.Lifecycle);

        var tamperedLifecycle = lifecycle with
        {
            QualifyingAtUtc = backdatedStart.AddMinutes(1),
            RaceAtUtc = backdatedStart.AddMinutes(5),
            ExecutionStartedAtUtc = backdatedStart,
            Fingerprint = string.Empty
        };
        tamperedLifecycle = tamperedLifecycle with
        {
            Fingerprint = OfficialVerifiedFingerprints.Lifecycle(tamperedLifecycle)
        };
        var tamperedEnd = end with
        {
            Lifecycle = tamperedLifecycle, QualifyingEndId = string.Empty, RequestFingerprint = string.Empty
        };
        tamperedEnd = tamperedEnd with
        {
            QualifyingEndId = OfficialVerifiedFingerprints.QualifyingEnd(tamperedEnd)
        };
        tamperedEnd = tamperedEnd with { RequestFingerprint = tamperedEnd.QualifyingEndId };
        Assert.Equal(tamperedEnd.QualifyingEndId, OfficialVerifiedFingerprints.QualifyingEnd(tamperedEnd));

        var path = fixture.SnapshotPath;
        var node = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        var endNode = node["verified"]!["qualifyingEnds"]![0]!;
        endNode["lifecycle"]!["qualifyingAtUtc"] = Iso(tamperedLifecycle.QualifyingAtUtc);
        endNode["lifecycle"]!["raceAtUtc"] = Iso(tamperedLifecycle.RaceAtUtc);
        endNode["lifecycle"]!["executionStartedAtUtc"] = Iso(tamperedLifecycle.ExecutionStartedAtUtc);
        endNode["lifecycle"]!["fingerprint"] = tamperedLifecycle.Fingerprint;
        endNode["qualifyingEndId"] = tamperedEnd.QualifyingEndId;
        endNode["requestFingerprint"] = tamperedEnd.RequestFingerprint;
        await File.WriteAllTextAsync(path, node.ToJsonString());

        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            new OfficialCareerStore(fixture.Root).LoadAsync(VerifiedSettlementFixture.Career));
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
    }

    [Fact]
    public async Task Enrollment_admission_matching_frozen_asset_requirements_reloads_successfully()
    {
        var (careerId, careers) = await CreateEnrolledCareerAsync();
        var snapshot = (await careers.LoadAsync(careerId))!;
        var admission = Assert.Single(snapshot.Verified!.Admissions!.Value);
        var ownership = snapshot.ActiveBinding!.Content.Ownership;
        Assert.Equal("Enrollment", admission.Purpose);
        Assert.Equal(Assert.Single(ownership.Seasons), admission.SeasonId);
        Assert.Equal(Assert.Single(ownership.Tracks), admission.TrackAssetId);
        Assert.Equal(Assert.Single(ownership.Cars), admission.CarAssetId);

        var restarted = (await new OfficialCareerStore(careers.DirectoryPath).LoadAsync(careerId))!;
        var reloadedAdmission = Assert.Single(restarted.Verified!.Admissions!.Value);
        Assert.Equal(admission.Fingerprint, reloadedAdmission.Fingerprint);
        Assert.Equal(admission.SeasonId, reloadedAdmission.SeasonId);
        Assert.Equal(admission.TrackAssetId, reloadedAdmission.TrackAssetId);
        Assert.Equal(admission.CarAssetId, reloadedAdmission.CarAssetId);
    }

    [Theory]
    [InlineData("seasonId", "not-the-frozen-season")]
    [InlineData("trackAssetId", "not-the-frozen-track")]
    [InlineData("carAssetId", "not-the-frozen-car")]
    public async Task Enrollment_admission_with_each_rehashed_asset_mismatch_fails_closed(
        string field, string wrongValue)
    {
        var (careerId, careers) = await CreateEnrolledCareerAsync();
        var snapshot = (await careers.LoadAsync(careerId))!;
        var admission = Assert.Single(snapshot.Verified!.Admissions!.Value);
        Assert.Equal("Enrollment", admission.Purpose);

        var tampered = field switch
        {
            "seasonId" => admission with { SeasonId = wrongValue },
            "trackAssetId" => admission with { TrackAssetId = wrongValue },
            "carAssetId" => admission with { CarAssetId = wrongValue },
            _ => throw new ArgumentOutOfRangeException(nameof(field), field, "unsupported mutation")
        };
        Assert.Equal(admission.AttemptId, tampered.AttemptId);
        Assert.Equal(admission.ContentSha256, tampered.ContentSha256);
        Assert.Equal(admission.EventId, tampered.EventId);
        Assert.NotEqual(field switch
        {
            "seasonId" => admission.SeasonId,
            "trackAssetId" => admission.TrackAssetId,
            "carAssetId" => admission.CarAssetId,
            _ => string.Empty
        }, field switch
        {
            "seasonId" => tampered.SeasonId,
            "trackAssetId" => tampered.TrackAssetId,
            "carAssetId" => tampered.CarAssetId,
            _ => string.Empty
        });
        tampered = tampered with
        {
            RequestFingerprint = OfficialVerifiedFingerprints.AdmissionRequest(
                tampered.Purpose, tampered.RequestId, tampered.SeasonId, tampered.TrackAssetId,
                tampered.CarAssetId, tampered.ContentSha256),
            Fingerprint = string.Empty
        };
        tampered = tampered with { Fingerprint = OfficialVerifiedFingerprints.Admission(tampered) };

        var path = careers.SnapshotPath(careerId);
        var node = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        var admissionNode = node["verified"]!["admissions"]![0]!;
        admissionNode[field] = wrongValue;
        admissionNode["requestFingerprint"] = tampered.RequestFingerprint;
        admissionNode["fingerprint"] = tampered.Fingerprint;
        await File.WriteAllTextAsync(path, node.ToJsonString());

        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            new OfficialCareerStore(careers.DirectoryPath).LoadAsync(careerId));
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
    }

    [Fact]
    public async Task Enrollment_admission_with_multi_valued_frozen_requirements_fails_closed()
    {
        var (careerId, careers) = await CreateEnrolledCareerAsync();
        var snapshot = (await careers.LoadAsync(careerId))!;
        var binding = Assert.IsType<OfficialAttemptBinding>(snapshot.ActiveBinding);
        var admission = Assert.Single(snapshot.Verified!.Admissions!.Value);

        var ambiguousOwnership = new FrozenOwnership(
            binding.Content.Ownership.Dlc,
            binding.Content.Ownership.Cars,
            binding.Content.Ownership.Tracks,
            binding.Content.Ownership.Seasons.Add("decoy-season"),
            binding.Content.Ownership.ContentLicenses);
        var ambiguousContent = binding.Content with { Ownership = ambiguousOwnership };
        var ambiguousBinding = binding with
        {
            Content = ambiguousContent,
            ContentSha256 = OfficialCareerStore.ContentFingerprint(ambiguousContent)
        };
        // A membership-only check would accept because the admission names one of the required
        // seasons; the exact single-asset requirement must reject the ambiguity instead.
        Assert.Contains(admission.SeasonId, ambiguousOwnership.Seasons);
        var tampered = admission with
        {
            ContentSha256 = ambiguousBinding.ContentSha256,
            RequestFingerprint = string.Empty,
            Fingerprint = string.Empty
        };
        tampered = tampered with
        {
            RequestFingerprint = OfficialVerifiedFingerprints.AdmissionRequest(
                tampered.Purpose, tampered.RequestId, tampered.SeasonId, tampered.TrackAssetId,
                tampered.CarAssetId, tampered.ContentSha256)
        };
        tampered = tampered with { Fingerprint = OfficialVerifiedFingerprints.Admission(tampered) };

        var path = careers.SnapshotPath(careerId);
        var node = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        var seasons = new JsonArray();
        foreach (var season in ambiguousOwnership.Seasons) seasons.Add(season);
        node["activeBinding"]!["content"]!["ownership"]!["seasons"] = seasons;
        node["activeBinding"]!["contentSha256"] = ambiguousBinding.ContentSha256;
        var admissionNode = node["verified"]!["admissions"]![0]!;
        admissionNode["contentSha256"] = tampered.ContentSha256;
        admissionNode["requestFingerprint"] = tampered.RequestFingerprint;
        admissionNode["fingerprint"] = tampered.Fingerprint;
        await File.WriteAllTextAsync(path, node.ToJsonString());

        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() =>
            new OfficialCareerStore(careers.DirectoryPath).LoadAsync(careerId));
        Assert.Equal(OfficialPersistenceError.CorruptFile, error.Error);
    }

    private static QToRaceLifecycleProof BuildProof(VerifiedSettlementFixture fixture,
        OfficialRunExecution execution, DateTimeOffset started)
    {
        var raceSession = fixture.Binding.Sessions.Single(s => s.Kind == SessionKind.Race).SessionId;
        var context = new QToRaceLifecycleContext(VerifiedSettlementFixture.Career,
            fixture.Binding.AttemptId, fixture.QualifyingSession, raceSession, execution.RunId,
            execution.Eligibility!.Fingerprint, started);
        return QToRaceLifecycleEvaluator.Evaluate(
            [
                new LmuSessionLifecycleObservation(LmuSessionPhase.Qualifying, "boundary-q",
                    started.AddMinutes(1), LifecycleSource, LmuLifecycleDigest.Of("boundary-q")),
                new LmuSessionLifecycleObservation(LmuSessionPhase.Race, "boundary-r",
                    started.AddMinutes(5), LifecycleSource, LmuLifecycleDigest.Of("boundary-r"))
            ], context);
    }

    private static string Iso(DateTimeOffset value) =>
        value.ToString("O", CultureInfo.InvariantCulture);

    private async Task<(CareerId CareerId, OfficialCareerStore Careers)> CreateEnrolledCareerAsync()
    {
        Directory.CreateDirectory(_root);
        var install = Path.Combine(_root, "install");
        Directory.CreateDirectory(install);
        await File.WriteAllTextAsync(Path.Combine(install, "LeMansUltimate.exe"), "fake; never launched");
        var settings = new LmuSettingsStore(_root);
        await settings.SaveAsync(LmuSettings.Default(LmuSettingsStore.CurrentSchemaVersion) with
        {
            InstallDirectory = install
        });
        var runs = new LmuRunStore(_root);
        var evidence = new LmuEvidenceStore(_root);
        var careers = new OfficialCareerStore(Path.Combine(_root, "careers"));
        var availability = new LmuAvailabilityService(
            new ScriptedAvailabilityHttp(LmuAvailabilityTestData.ValidResponses()));
        var coordinator = new OfficialCareerCoordinator(
            careers, TestContentSource.Instance, availability,
            new OfficialRunService(careers,
                new LmuAutomationCoordinator(new ThrowingBridge(), new ThrowingLauncher(), settings, runs, evidence),
                runs),
            new OfficialQualifyingEndService(careers, evidence),
            CareerCapabilities.IsolatedTest);

        var create = await coordinator.CreateCareerAsync(Guid.NewGuid());
        Assert.Equal(CareerOperationStatus.Succeeded, create.Status);
        var careerId = create.CareerId!.Value;
        var enroll = await coordinator.EnrollAsync(Guid.NewGuid(), careerId);
        Assert.True(enroll.IsSuccess, enroll.Reason);
        return (careerId, careers);
    }

    private sealed class ThrowingBridge : ILmuBridge
    {
        public string SimulatorId => "unused";
        public Task<LmuSimulatorStatus> ProbeAsync(CancellationToken ct) =>
            throw new InvalidOperationException("Enrollment admission test must not probe LMU.");
        public Task<LmuWeekendSetupReport> SetUpWeekendAsync(LmuWeekendSetupRequest request,
            CancellationToken ct) =>
            throw new InvalidOperationException("Enrollment admission test must not configure LMU.");
        public Task<LmuCollectedSession> AwaitSessionResultAsync(LmuSessionExpectation expectation,
            CancellationToken ct) =>
            throw new InvalidOperationException("Enrollment admission test must not collect LMU results.");
    }

    private sealed class ThrowingLauncher : ILmuGameLauncher
    {
        public string SteamLaunchUri => "unused";
        public string? ResolveExecutablePath(string installDirectory) =>
            throw new InvalidOperationException("Enrollment admission test must not resolve a launcher.");
        public Task LaunchAsync(string installDirectory, CancellationToken ct) =>
            throw new InvalidOperationException("Enrollment admission test must not launch LMU.");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
