using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using LMUPowerPack.Tests.Support;
using Xunit;

namespace LMUPowerPack.Tests.Settlement;

public sealed class OfficialReviewTests : IDisposable
{
    private readonly string _dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Temp", "opencode", "official-review-tests", Guid.NewGuid().ToString("N"));
    private static readonly CareerId Career = new("career");
    private const string Xml = """
        <rFactorXML><RaceResults><TimeString>2026/01/01 12:00:00</TimeString>
        <TrackVenue>Venue</TrackVenue><TrackEvent>Event</TrackEvent><GameVersion>1.4000</GameVersion>
        <Race><Minutes>10</Minutes><Driver><Name>Player</Name><isPlayer>1</isPlayer>
        <VehFile>car-1.VEH</VehFile><VehName>Car</VehName><CarClass>GT3</CarClass>
        <Position>4</Position><ClassPosition>1</ClassPosition><GridPos>8</GridPos><ClassGridPos>2</ClassGridPos>
        <FinishStatus>Finished Normally</FinishStatus><Laps>1</Laps></Driver></Race></RaceResults></rFactorXML>
        """;

    private sealed class Bridge(Func<Task<LmuCollectedSession>> collect) : ILmuBridge
    {
        public string SimulatorId => "LMU";
        public Task<LmuSimulatorStatus> ProbeAsync(CancellationToken ct) => Task.FromResult(new LmuSimulatorStatus(true, "fake"));
        public Task<LmuWeekendSetupReport> SetUpWeekendAsync(LmuWeekendSetupRequest request, CancellationToken ct) =>
            Task.FromResult(new LmuWeekendSetupReport(true, [], new[] { "Season", "Track", "Car", "Length", "Sessions", "AI difficulty" }
                .Select(s => new LmuSettingCheck(s, "same", "same", LmuCheckStatus.Verified)).ToArray(), ["Event"]));
        public Task<LmuCollectedSession> AwaitSessionResultAsync(LmuSessionExpectation expectation, CancellationToken ct) => collect();
    }

    private sealed class Launcher : ILmuGameLauncher
    {
        public string SteamLaunchUri => "unused";
        public string? ResolveExecutablePath(string directory) => Path.Combine(directory, "LeMansUltimate.exe");
        public Task LaunchAsync(string directory, CancellationToken ct) => throw new InvalidOperationException("No real launch permitted");
    }

    private sealed record Harness(OfficialCareerStore Store, LmuEvidenceStore Evidence, LmuRunStore Runs,
        OfficialReviewService Reviews, OfficialRunService OfficialRuns, LmuAutomationCoordinator Coordinator,
        OfficialAttemptBinding Binding);

    private async Task<LmuCollectedSession> Collect(string xml)
    {
        var source = Path.Combine(_dir, "source.xml");
        await File.WriteAllTextAsync(source, xml, Encoding.UTF8);
        var bytes = await File.ReadAllBytesAsync(source);
        return new(new LmuSessionResult(99, false, 999, []), [],
            new LmuEvidenceFile(source, bytes.Length, File.GetLastWriteTimeUtc(source), Convert.ToHexString(SHA256.HashData(bytes)),
                "1.4000", "Race", new DateTime(2026, 1, 1)));
    }

    private async Task<Harness> CreateAsync(string? xml = null, bool interruptAfterCollection = false, HookedStore? store = null)
    {
        Directory.CreateDirectory(_dir);
        var careers = store ?? new OfficialCareerStore(_dir);
        var evidence = new LmuEvidenceStore(_dir);
        var runs = new LmuRunStore(_dir);
        var settings = new LmuSettingsStore(_dir);
        var install = Path.Combine(_dir, "fake-install");
        Directory.CreateDirectory(install);
        await settings.SaveAsync(LmuSettings.Default(1) with { InstallDirectory = install });
        await careers.CreateAsync(Career, Ownership.Empty);
        var eventId = new EventId("event");
        var definition = new EventDefinition(eventId, "Event", EventType.Single, LicenseGrade.R, 0, [], OwnershipRequirements.None,
            [new StageDefinition(new StageId("stage"), "Stage", [new(new StableGoalId("finish"), "Finish")]) { RaceInfo = new("Display", "Race", 10) }], []);
        var entry = await new OfficialEntryService(careers, new ContentCatalog([definition]))
            .BeginAsync(Career, eventId, [SessionKind.Race], "rules-v0.5", 0);
        var binding = Assert.IsType<OfficialEntryResult.Bound>(entry).Binding;
        var coordinator = new LmuAutomationCoordinator(new Bridge(() => Collect(xml ?? Xml)), new Launcher(), settings, runs, evidence);
        if (interruptAfterCollection)
        {
            bool interrupted = false;
            coordinator.Changed += (_, run) =>
            {
                if (!interrupted && run.Status == LmuRunStatus.AwaitingResult && run.Sessions.Count > 0)
                { interrupted = true; throw new OperationCanceledException("Fixture restart after collection"); }
            };
        }
        var officialRuns = new OfficialRunService(careers, coordinator, runs);
        await officialRuns.StartAsync(Career, binding.AttemptId, new LmuWeekendSetupRequest("season", "track", "car-1", "GT3",
            ["GT3"], 10, 80, [LmuSessionDefaults.Session(SessionKind.Race, TimeSpan.FromMinutes(10))]), false, 1);
        return new(careers, evidence, runs, new OfficialReviewService(careers, evidence), officialRuns, coordinator, binding);
    }

    private static async Task<OfficialReviewCase> Verify(Harness h)
    {
        var snapshot = (await h.Store.LoadAsync(Career))!;
        return await h.Reviews.VerifyAsync(Career, Assert.Single(snapshot.Reviews).Id, snapshot.Revision);
    }

    private static async Task<OfficialReviewDecisionRequest> Decision(Harness h, OfficialReviewDecisionKind kind = OfficialReviewDecisionKind.AcceptAnomalies)
    {
        var snapshot = (await h.Store.LoadAsync(Career))!;
        var review = Assert.Single(snapshot.Reviews);
        return new(Guid.NewGuid(), review.Id, review.SubjectFingerprint, review.Evaluation!.Fingerprint,
            review.Version, snapshot.Revision, kind, "Explicit fixture reason");
    }

    [Fact]
    public async Task Every_collected_scoring_session_has_a_fixed_review_before_latest_notifications()
    {
        var h = await CreateAsync();
        var snapshot = (await h.Store.LoadAsync(Career))!;
        var review = Assert.Single(snapshot.Reviews);
        Assert.Equal(OfficialReviewStatus.PendingVerification, review.Status);
        Assert.Equal(h.Binding.Sessions[0].SessionId, review.Context.SessionId);
        Assert.Equal(h.Binding.AttemptId, review.Context.AttemptId);
        Assert.Equal(snapshot.ActiveExecution!.RunId, review.Evidence.RunId);
        Assert.Equal("rules-v0.5", review.Context.RulesVersion);
        Assert.Equal(99, review.Candidate.FinishPosition);
        await h.Runs.ClearAsync();
        var verified = await Verify(h);
        Assert.Equal(1, verified.Evaluation!.Facts!.ClassPosition);
        Assert.Equal(4, verified.Evaluation.Facts.OverallPosition);
        Assert.Contains(verified.Evaluation.Issues, i => i.Code == OfficialReviewIssueCode.CachedSummaryMismatch);
        Assert.Equal(OfficialReviewStatus.PendingAdjudication, verified.Status);
        Assert.Contains(verified.Evaluation.Issues, i => i.Code == OfficialReviewIssueCode.FinalityUnknown);
        Assert.Contains(verified.Evaluation.Issues, i => i.Code == OfficialReviewIssueCode.OrderedSafetyFactsUnknown);
        Assert.Empty((await h.Store.LoadAsync(Career))!.Career.ClaimedGoals);
        Assert.Empty((await h.Store.LoadAsync(Career))!.SafetyLedger);
    }

    [Theory]
    [InlineData("ClassPosition")]
    [InlineData("Laps")]
    [InlineData("Minutes")]
    [InlineData("FinishStatus")]
    [InlineData("isPlayer")]
    public async Task Missing_fields_stay_unknown_not_zero_or_final(string field)
    {
        var xml = System.Xml.Linq.XDocument.Parse(Xml);
        xml.Descendants(field).Remove();
        var h = await CreateAsync(xml.ToString());
        var result = await Verify(h);
        var facts = result.Evaluation!.Facts!;
        Assert.Contains(result.Evaluation.Issues, i => i.Code == OfficialReviewIssueCode.MissingOrInvalidField);
        switch (field)
        {
            case "ClassPosition": Assert.Null(facts.ClassPosition); break;
            case "Laps": Assert.Null(facts.CompletedLaps); break;
            case "Minutes": Assert.Null(facts.Minutes); break;
            case "FinishStatus": Assert.Null(facts.FinishStatus); break;
            default: Assert.Null(facts.PlayerName); Assert.Null(facts.CompletedLaps); break;
        }
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("garbage")]
    public async Task Invalid_numeric_minutes_are_unknown(string value)
    {
        var h = await CreateAsync(Xml.Replace("<Minutes>10</Minutes>", $"<Minutes>{value}</Minutes>"));
        Assert.Null((await Verify(h)).Evaluation!.Facts!.Minutes);
    }

    [Fact]
    public async Task Observed_DNF_cannot_supply_finality_or_extra_safety_x_even_after_manual_acceptance()
    {
        var h = await CreateAsync(Xml.Replace("Finished Normally", "DNF"));
        var review = await Verify(h);
        Assert.Equal("DNF", review.Evaluation!.Facts!.FinishStatus);
        var receipt = await h.Reviews.DecideAsync(Career, await Decision(h));
        var snapshot = (await h.Store.LoadAsync(Career))!;
        var saved = Assert.Single(snapshot.Reviews);
        Assert.Equal(OfficialReviewStatus.PendingAdjudication, saved.Status);
        Assert.Equal(receipt.RequestId, Assert.Single(saved.Decisions).RequestId);
        Assert.Equal(receipt.EvidenceFingerprints.ToArray(), saved.Decisions[0].EvidenceFingerprints.ToArray());
        Assert.Contains(saved.Evaluation!.Issues, i => i.Code == OfficialReviewIssueCode.FinalityUnknown);
        Assert.Contains(saved.Evaluation.Issues, i => i.Code == OfficialReviewIssueCode.LayoutCornerCountUnknown);
        Assert.Empty(snapshot.Safety.History); Assert.Empty(snapshot.SafetyLedger); Assert.Empty(snapshot.Career.ClaimedGoals);
        Assert.Equal(2.5m, snapshot.Safety.GradeScore);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ambiguous_player_or_duplicate_scalar_blocks_fact_projection(bool duplicatePlayer)
    {
        var xml = System.Xml.Linq.XDocument.Parse(Xml);
        var driver = xml.Descendants("Driver").Single();
        if (duplicatePlayer) driver.AddAfterSelf(new System.Xml.Linq.XElement(driver));
        else driver.Add(new System.Xml.Linq.XElement("ClassPosition", 9));
        var h = await CreateAsync(xml.ToString());
        var review = await Verify(h);
        Assert.Null(review.Evaluation!.Facts);
        Assert.Contains(review.Evaluation.Issues, i => i.Code == OfficialReviewIssueCode.AmbiguousXml);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Corrupt_or_missing_archive_blocks_acceptance_without_falling_back_to_source(bool missing)
    {
        var h = await CreateAsync();
        var original = Assert.Single((await h.Store.LoadAsync(Career))!.Reviews).Evidence.Archive;
        if (missing) File.Delete(original.ArchivedPath);
        else await File.WriteAllTextAsync(original.ArchivedPath, Xml + "<!--changed-->");
        Assert.True(File.Exists(original.SourcePath));
        var review = await Verify(h);
        Assert.False(review.Evaluation!.EvidenceReadable);
        Assert.Null(review.Evaluation.Facts);
        var request = await Decision(h);
        await Assert.ThrowsAsync<OfficialPersistenceException>(() => h.Reviews.DecideAsync(Career, request));
        Assert.Empty(Assert.Single((await h.Store.LoadAsync(Career))!.Reviews).Decisions);
    }

    [Fact]
    public async Task Archive_change_after_verification_invalidates_confirmation_without_recording_receipt()
    {
        var h = await CreateAsync();
        await Verify(h);
        var request = await Decision(h);
        var before = await File.ReadAllBytesAsync(h.Store.SnapshotPath(Career));
        var archive = Assert.Single((await h.Store.LoadAsync(Career))!.Reviews).Evidence.Archive;
        await File.WriteAllTextAsync(archive.ArchivedPath, Xml + "<!--modified after review--> ");
        var error = await Assert.ThrowsAsync<OfficialPersistenceException>(() => h.Reviews.DecideAsync(Career, request));
        Assert.Equal(OfficialPersistenceError.Conflict, error.Error);
        Assert.Equal(before, await File.ReadAllBytesAsync(h.Store.SnapshotPath(Career)));
    }

    [Fact]
    public async Task Decision_holds_archive_read_lease_through_atomic_snapshot_commit()
    {
        var store = new HookedStore(_dir);
        var h = await CreateAsync(store: store);
        await Verify(h);
        var archive = Assert.Single((await h.Store.LoadAsync(Career))!.Reviews).Evidence.Archive;
        bool checkedLease = false;
        store.BeforeCommit = () =>
        {
            checkedLease = true;
            Assert.Throws<IOException>(() => { using var writer = new FileStream(archive.ArchivedPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); });
            Assert.Throws<IOException>(() => File.Move(archive.ArchivedPath, archive.ArchivedPath + ".moved"));
        };
        await h.Reviews.DecideAsync(Career, await Decision(h));
        Assert.True(checkedLease);
        store.BeforeCommit = null;
        using var released = new FileStream(archive.ArchivedPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
    }

    [Fact]
    public async Task Repeated_verify_and_decision_replay_after_restart_are_idempotent()
    {
        var h = await CreateAsync();
        await Verify(h);
        var verifiedBytes = await File.ReadAllBytesAsync(h.Store.SnapshotPath(Career));
        await Verify(h);
        Assert.Equal(verifiedBytes, await File.ReadAllBytesAsync(h.Store.SnapshotPath(Career)));
        var request = await Decision(h);
        var first = await h.Reviews.DecideAsync(Career, request);
        var bytes = await File.ReadAllBytesAsync(h.Store.SnapshotPath(Career));
        var restarted = new OfficialReviewService(new OfficialCareerStore(_dir), new LmuEvidenceStore(_dir));
        var replay = await restarted.DecideAsync(Career, request);
        Assert.Equal(first.RequestId, replay.RequestId);
        Assert.Equal(first.AtUtc, replay.AtUtc);
        Assert.Equal(first.ReviewVersion, replay.ReviewVersion);
        Assert.Equal(first.EvidenceFingerprints.ToArray(), replay.EvidenceFingerprints.ToArray());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(h.Store.SnapshotPath(Career)));
        await Assert.ThrowsAsync<OfficialPersistenceException>(() => restarted.DecideAsync(Career, request with { Reason = "Different intent" }));
    }

    [Fact]
    public async Task Rejection_is_explicit_persistent_and_does_not_unlock_attempt_or_award()
    {
        var h = await CreateAsync();
        await Verify(h);
        var request = await Decision(h, OfficialReviewDecisionKind.Reject);
        var receipt = await h.Reviews.DecideAsync(Career, request);
        var snapshot = (await h.Store.LoadAsync(Career))!;
        var review = Assert.Single(snapshot.Reviews);
        Assert.Equal(OfficialReviewStatus.Rejected, review.Status);
        Assert.Equal(request.Reason, receipt.Reason);
        Assert.Equal(review.SubjectFingerprint, receipt.SubjectFingerprint);
        Assert.Equal(review.Context.RulesVersion, receipt.RulesVersion);
        Assert.NotNull(snapshot.Career.ActiveAttempt);
        Assert.Empty(snapshot.SafetyLedger);
        Assert.Equal(OfficialReviewStatus.Rejected, (await Verify(h)).Status);
        var accept = await Decision(h);
        await Assert.ThrowsAsync<OfficialPersistenceException>(() => h.Reviews.DecideAsync(Career, accept));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manual_receipt_commit_failure_is_old_or_complete_and_post_commit_retry_returns_same_receipt(bool afterPromotion)
    {
        var store = new HookedStore(_dir);
        var h = await CreateAsync(store: store);
        await Verify(h);
        var request = await Decision(h);
        store.Fail = true; store.AfterPromotion = afterPromotion;
        await Assert.ThrowsAsync<OfficialPersistenceException>(() => h.Reviews.DecideAsync(Career, request));
        store.Fail = false;
        var snapshot = (await h.Store.LoadAsync(Career))!;
        Assert.Equal(afterPromotion ? 1 : 0, Assert.Single(snapshot.Reviews).Decisions.Length);
        var receipt = await h.Reviews.DecideAsync(Career, request);
        Assert.Equal(request.RequestId, receipt.RequestId);
        Assert.Single(Assert.Single((await h.Store.LoadAsync(Career))!.Reviews).Decisions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Same_session_variant_is_quarantined_but_same_bytes_at_new_path_are_idempotent(bool sameBytes)
    {
        var h = await CreateAsync(interruptAfterCollection: true);
        var snapshot = (await h.Store.LoadAsync(Career))!;
        var old = Assert.Single(snapshot.Reviews);
        var latest = (await h.Runs.LoadAsync())!;
        var alternate = await Collect(sameBytes ? Xml : Xml.Replace("<Laps>1</Laps>", "<Laps>2</Laps>"));
        var archived = await h.Evidence.ArchiveAsync("another-technical-path", alternate.Evidence);
        await h.Runs.SaveAsync(latest with { Sessions = [latest.Sessions[0] with { Evidence = archived }] });
        if (sameBytes)
            Assert.Equal(LmuRunStatus.EvidenceCaptured, (await h.OfficialRuns.ResumeMonitoringAsync(Career, h.Binding.AttemptId)).Status);
        else
            await Assert.ThrowsAsync<LmuAutomationException>(() => h.OfficialRuns.ResumeMonitoringAsync(Career, h.Binding.AttemptId));
        var after = Assert.Single((await h.Store.LoadAsync(Career))!.Reviews);
        Assert.Equal(old.Id, after.Id);
        Assert.Equal(old.SubjectFingerprint, after.SubjectFingerprint);
        Assert.Equal(old.Evidence, after.Evidence);
        Assert.Equal(sameBytes ? 0 : 1, after.Conflicts.Length);
        if (!sameBytes)
        {
            Assert.Equal(OfficialReviewStatus.PendingAdjudication, after.Status);
            Assert.Contains((await Verify(h)).Evaluation!.Issues, i => i.Code == OfficialReviewIssueCode.ConflictingEvidence);
        }
    }

    [Fact]
    public async Task Old_checkpoint_without_reviews_can_backfill_after_latest_is_deleted()
    {
        var h = await CreateAsync();
        var node = JsonNode.Parse(await File.ReadAllTextAsync(h.Store.SnapshotPath(Career)))!;
        node.AsObject().Remove("reviews");
        await File.WriteAllTextAsync(h.Store.SnapshotPath(Career), node.ToJsonString());
        await h.Runs.ClearAsync();
        var snapshot = (await h.Store.LoadAsync(Career))!;
        Assert.Empty(snapshot.Reviews);
        var reviews = await h.Reviews.CapturePendingAsync(Career, snapshot.Revision);
        Assert.Single(reviews);
        var bytes = await File.ReadAllBytesAsync(h.Store.SnapshotPath(Career));
        await h.Reviews.CapturePendingAsync(Career, (await h.Store.LoadAsync(Career))!.Revision);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(h.Store.SnapshotPath(Career)));
    }

    [Theory]
    [InlineData("utf8")]
    [InlineData("utf16")]
    public async Task Byte_parser_and_archive_read_support_BOM_and_real_internal_DTD(string encoding)
    {
        Directory.CreateDirectory(_dir);
        var fixture = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "TestData", "Lmu", "race-multiclass.xml"));
        var enc = encoding == "utf8" ? (Encoding)new UTF8Encoding(true) : new UnicodeEncoding(false, true);
        fixture = fixture.Replace("encoding=\"utf-8\"", $"encoding=\"{(encoding == "utf8" ? "utf-8" : "utf-16")}\"");
        var bytes = enc.GetPreamble().Concat(enc.GetBytes(fixture)).ToArray();
        Assert.NotNull(LmuResultParser.Parse(bytes).Player);
        var path = Path.Combine(_dir, "bom.xml");
        await File.WriteAllBytesAsync(path, bytes);
        var reference = new LmuArchivedEvidence(path, path, Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length, DateTime.UtcNow);
        using var lease = await new LmuEvidenceStore(_dir).OpenVerifiedAsync(reference);
        Assert.Equal("1.4000", lease.Parsed.GameVersion);
    }

    [Theory]
    [InlineData("subject")]
    [InlineData("evaluation")]
    [InlineData("review-version")]
    [InlineData("snapshot-version")]
    [InlineData("reason")]
    public async Task Stale_or_incomplete_decision_never_records_receipt(string change)
    {
        var h = await CreateAsync();
        await Verify(h);
        var request = await Decision(h);
        request = change switch
        {
            "subject" => request with { SubjectFingerprint = "different" },
            "evaluation" => request with { EvaluationFingerprint = "different" },
            "review-version" => request with { ReviewVersion = request.ReviewVersion - 1 },
            "snapshot-version" => request with { SnapshotRevision = request.SnapshotRevision - 1 },
            _ => request with { Reason = " " }
        };
        var bytes = await File.ReadAllBytesAsync(h.Store.SnapshotPath(Career));
        await Assert.ThrowsAsync<OfficialPersistenceException>(() => h.Reviews.DecideAsync(Career, request));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(h.Store.SnapshotPath(Career)));
    }

    [Fact]
    public async Task Review_id_from_another_career_cannot_be_verified_or_decided()
    {
        var h = await CreateAsync();
        await Verify(h);
        var other = new CareerId("other");
        await h.Store.CreateAsync(other, Ownership.Empty);
        var review = Assert.Single((await h.Store.LoadAsync(Career))!.Reviews);
        await Assert.ThrowsAsync<OfficialPersistenceException>(() => h.Reviews.VerifyAsync(other, review.Id, 0));
        var request = await Decision(h);
        await Assert.ThrowsAsync<OfficialPersistenceException>(() => h.Reviews.DecideAsync(other, request));
        Assert.Empty((await h.Store.LoadAsync(other))!.Reviews);
    }

    [Fact]
    public async Task Matching_hash_and_length_do_not_replace_archive_reparsing()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "not-a-result.xml");
        var bytes = Encoding.UTF8.GetBytes("<not-a-result/>");
        await File.WriteAllBytesAsync(path, bytes);
        var archive = new LmuArchivedEvidence(path, path, Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length, DateTime.UtcNow);
        var store = new LmuEvidenceStore(_dir);
        await store.VerifyAsync(archive); // Legacy hash-only check passes by design.
        var error = await Assert.ThrowsAsync<LmuPersistenceException>(() => store.OpenVerifiedAsync(archive));
        Assert.Equal(LmuPersistenceError.EvidenceMismatch, error.Error);
    }

    [Fact]
    public void Byte_parser_never_resolves_external_entities()
    {
        Directory.CreateDirectory(_dir);
        var secret = Path.Combine(_dir, "private-test-value.txt");
        File.WriteAllText(secret, "do-not-load-this-value");
        var xml = $"<!DOCTYPE rFactorXML [<!ENTITY external SYSTEM '{new Uri(secret).AbsoluteUri}'>]>" +
            Xml.Replace("<Name>Player</Name>", "<Name>&external;</Name>");
        Assert.NotEqual("do-not-load-this-value", LmuResultParser.Parse(Encoding.UTF8.GetBytes(xml)).Player!.Name);
    }

    [Fact]
    public async Task Each_confirmation_pins_exact_evidence_set_and_review_version_as_conflicts_grow()
    {
        var h = await CreateAsync(interruptAfterCollection: true);
        async Task AddConflict(int laps)
        {
            var alternate = await Collect(Xml.Replace("<Laps>1</Laps>", $"<Laps>{laps}</Laps>"));
            var archive = await h.Evidence.ArchiveAsync("variant-" + laps, alternate.Evidence);
            var latest = (await h.Runs.LoadAsync())!;
            await h.Runs.SaveAsync(latest with { Sessions = [latest.Sessions[0] with { Evidence = archive }] });
            await Assert.ThrowsAsync<LmuAutomationException>(() => h.OfficialRuns.ResumeMonitoringAsync(Career, h.Binding.AttemptId));
        }
        await AddConflict(2);
        var firstReview = await Verify(h);
        var request = await Decision(h);
        var receipt = await h.Reviews.DecideAsync(Career, request);
        Assert.Equal(2, receipt.EvidenceFingerprints.Length);
        Assert.Equal(firstReview.Version, receipt.ReviewVersion);
        await AddConflict(3);
        var secondReview = await Verify(h);
        Assert.NotEqual(firstReview.Evaluation!.Fingerprint, secondReview.Evaluation!.Fingerprint);
        Assert.Equal(3, secondReview.Evaluation.EvidenceFingerprints.Length);
        Assert.Equal(2, Assert.Single(secondReview.Decisions).EvidenceFingerprints.Length);
        Assert.Equal(firstReview.Version, secondReview.Decisions[0].ReviewVersion);
        var secondReceipt = await h.Reviews.DecideAsync(Career, await Decision(h));
        Assert.Equal(3, secondReceipt.EvidenceFingerprints.Length);
        Assert.Equal(secondReview.Version, secondReceipt.ReviewVersion);
        var before = await File.ReadAllBytesAsync(h.Store.SnapshotPath(Career));
        var replay = await h.Reviews.DecideAsync(Career, request);
        Assert.Equal(2, replay.EvidenceFingerprints.Length);
        Assert.Equal(receipt.EvaluationFingerprint, replay.EvaluationFingerprint);
        Assert.Equal(before, await File.ReadAllBytesAsync(h.Store.SnapshotPath(Career)));
    }

    [Fact]
    public async Task Session_timestamp_does_not_remove_blockers_or_authorize_manual_awards()
    {
        var fixture = await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "TestData", "Lmu", "race-multiclass.xml"));
        var h = await CreateAsync(fixture);
        var verified = await Verify(h);
        Assert.NotNull(verified.Evaluation!.Facts!.SessionTimestamp);
        Assert.Equal(DateTimeKind.Unspecified, verified.Evaluation.Facts.SessionTimestamp!.Value.Kind);
        Assert.Contains(verified.Evaluation.Issues, i => i.Code == OfficialReviewIssueCode.SourceTimingUnavailable);
        Assert.Contains(verified.Evaluation.Issues, i => i.Code == OfficialReviewIssueCode.FinalityUnknown);
        Assert.Contains(verified.Evaluation.Issues, i => i.Code == OfficialReviewIssueCode.LayoutCornerCountUnknown);
        Assert.Contains(verified.Evaluation.Issues, i => i.Code == OfficialReviewIssueCode.ValidCompletedLapsUnknown);
        Assert.Contains(verified.Evaluation.Issues, i => i.Code == OfficialReviewIssueCode.OrderedSafetyFactsUnknown);
        var receipt = await h.Reviews.DecideAsync(Career, await Decision(h));
        Assert.Equal(OfficialReviewDecisionKind.AcceptAnomalies, receipt.Kind);
        var snapshot = (await h.Store.LoadAsync(Career))!;
        Assert.Equal(OfficialReviewStatus.PendingAdjudication, Assert.Single(snapshot.Reviews).Status);
        Assert.Empty(snapshot.SafetyLedger);
        Assert.Empty(snapshot.Career.ClaimedGoals);
        Assert.Equal(2.5m, snapshot.Safety.GradeScore);
    }

    [Fact]
    public async Task Old_serialized_evaluation_without_session_timestamp_keeps_fingerprint_and_decision_replay()
    {
        const string oldFactsJson = """
            {
              "kind": "Race",
              "headerTimestamp": "2026-01-01T12:00:00",
              "minutes": 10,
              "trackVenue": "Venue",
              "trackEvent": "Event",
              "gameVersion": "1.4000",
              "playerName": "Player",
              "vehicleFile": "car-1.VEH",
              "carClass": "GT3",
              "overallPosition": 4,
              "classPosition": 1,
              "gridPosition": 8,
              "classGridPosition": 2,
              "finishStatus": "Finished Normally",
              "completedLaps": 1
            }
            """;
        Assert.DoesNotContain("sessionTimestamp", oldFactsJson, StringComparison.OrdinalIgnoreCase);

        var h = await CreateAsync();
        var snapshot = (await h.Store.LoadAsync(Career))!;
        var review = Assert.Single(snapshot.Reviews);
        var readOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
        };
        var oldFacts = JsonSerializer.Deserialize<OfficialObservedFacts>(oldFactsJson, readOptions)!;
        var issues = ImmutableArray.Create(new OfficialReviewIssue(OfficialReviewIssueCode.FinalityUnknown, "Finality"));
        var verifiedAt = new DateTime(2026, 10, 22, 12, 0, 0, DateTimeKind.Utc);
        var oldEvaluation = new OfficialReviewEvaluation("lmu-review-v1", true, oldFacts, [],
            issues, [review.Evidence.Fingerprint], "", verifiedAt);
        var fingerprint = OfficialCareerStore.EvaluationFingerprint(review.SubjectFingerprint, oldEvaluation);
        oldEvaluation = oldEvaluation with { Fingerprint = fingerprint };
        Assert.DoesNotContain("sessionTimestamp",
            JsonSerializer.Serialize(oldFacts, readOptions), StringComparison.OrdinalIgnoreCase);

        var path = h.Store.SnapshotPath(Career);
        var node = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        var reviewNode = node["reviews"]![0]!;
        var requestId = Guid.NewGuid();
        const string reason = "Old fixture acceptance";
        reviewNode["evaluation"] = new JsonObject
        {
            ["readerVersion"] = "lmu-review-v1",
            ["evidenceReadable"] = true,
            ["facts"] = JsonNode.Parse(oldFactsJson),
            ["checks"] = new JsonArray(),
            ["issues"] = new JsonArray(JsonNode.Parse("""{"code":"FinalityUnknown","field":"Finality"}""")),
            ["evidenceFingerprints"] = new JsonArray(review.Evidence.Fingerprint),
            ["fingerprint"] = fingerprint,
            ["verifiedAtUtc"] = "2026-10-22T12:00:00Z"
        };
        reviewNode["decisions"] = new JsonArray(new JsonObject
        {
            ["requestId"] = requestId.ToString(),
            ["reviewId"] = review.Id,
            ["kind"] = "AcceptAnomalies",
            ["reason"] = reason,
            ["rulesVersion"] = review.Context.RulesVersion,
            ["subjectFingerprint"] = review.SubjectFingerprint,
            ["evaluationFingerprint"] = fingerprint,
            ["evidenceSummary"] = review.Evidence.Fingerprint,
            ["reviewVersion"] = 0,
            ["evidenceFingerprints"] = new JsonArray(review.Evidence.Fingerprint),
            ["atUtc"] = "2026-10-22T12:00:00Z"
        });
        reviewNode["status"] = "PendingAdjudication";
        reviewNode["version"] = 1;
        node["revision"] = snapshot.Revision + 1;
        await File.WriteAllTextAsync(path, node.ToJsonString());

        var loaded = (await new OfficialCareerStore(_dir).LoadAsync(Career))!;
        var loadedReview = Assert.Single(loaded.Reviews);
        Assert.Equal("lmu-review-v1", loadedReview.Evaluation!.ReaderVersion);
        Assert.Equal(fingerprint, loadedReview.Evaluation.Fingerprint);
        Assert.Null(loadedReview.Evaluation.Facts!.SessionTimestamp);
        var before = await File.ReadAllBytesAsync(path);
        var restarted = new OfficialReviewService(new OfficialCareerStore(_dir), new LmuEvidenceStore(_dir));
        var request = new OfficialReviewDecisionRequest(requestId, loadedReview.Id, loadedReview.SubjectFingerprint,
            fingerprint, 0, loaded.Revision, OfficialReviewDecisionKind.AcceptAnomalies, reason);
        var replay = await restarted.DecideAsync(Career, request);
        Assert.Equal(requestId, replay.RequestId);
        Assert.Equal(fingerprint, replay.EvaluationFingerprint);
        Assert.Equal(reason, replay.Reason);
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
    }

    private sealed class HookedStore(string directory) : OfficialCareerStore(directory)
    {
        public Action? BeforeCommit { get; set; }
        public bool Fail { get; set; }
        public bool AfterPromotion { get; set; }
        protected override void CommitSnapshot(string tempPath, string targetPath, bool targetExists)
        {
            BeforeCommit?.Invoke();
            if (Fail && !AfterPromotion) throw new IOException("Before review promotion");
            base.CommitSnapshot(tempPath, targetPath, targetExists);
            if (Fail) throw new IOException("After review promotion");
        }
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
