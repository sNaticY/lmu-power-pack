using System.Collections.Immutable;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Career;

namespace LMUPowerPack.Settlement;

public sealed partial class OfficialRunService
{
    // Only repairs the disposable latest-run copy; the persisted career remains authoritative.
    internal async Task RestoreMissingRunCopyUnderLeaseAsync(CareerId careerId, AttemptId? expectedAttempt, CancellationToken ct)
    {
        var snapshot = await careers.LoadAsync(careerId, ct).ConfigureAwait(false);
        if (snapshot is not { SyntheticFixture: false, ActiveBinding: { } binding,
                ActiveExecution: { Eligibility: not null, NativeSessionId: > 0, Checkpoint: { } checkpoint } execution }
            || execution.AttemptId != binding.AttemptId || expectedAttempt is { } attempt && binding.AttemptId != attempt
            || checkpoint.NativeSessionId != execution.NativeSessionId) return;
        var latest = await runs.LoadAsync(ct).ConfigureAwait(false);
        if (latest is not null && (latest.RunId == execution.RunId || latest.IsUnresolved)) return;
        if ((await careers.LoadAllAsync(ct).ConfigureAwait(false)).Any(other => other.Career.Id != careerId
            && other.ActiveExecution is not null)) return;
        await runs.RestoreNativeCopyAsync(RunFromCheckpoint(execution), OfficialCareerStore.PayloadFingerprint(latest), ct).ConfigureAwait(false);
    }

    internal async Task<OfficialRunReconciliationSnapshot> ReconcileContinuationAsync(CareerId careerId,
        AttemptId attemptId, CancellationToken ct)
    {
        var reconciled = await ReconcileSnapshotAsync(careerId, ct).ConfigureAwait(false);
        if (reconciled.Career.ActiveBinding?.AttemptId != attemptId
            || reconciled.Reconciliation.Status is not (OfficialReconciliationStatus.RunMissing
                or OfficialReconciliationStatus.LatestRunReplaced or OfficialReconciliationStatus.CandidateRetained)) return reconciled;
        return await WithAttemptCloseLeaseAsync(async token =>
        {
            await RestoreMissingRunCopyUnderLeaseAsync(careerId, attemptId, token).ConfigureAwait(false);
            return await ReconcileSnapshotAsync(careerId, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    internal const string NativeRecoveryVersion = "native-binding-recovery-v1";

    /// <summary>Only this attempt's frozen copies are candidates. Never queries the current game
    /// or adopts an unrelated save merely because its car/track happen to match.</summary>
    public async Task<NativeBindingRecoveryPreview> PreviewNativeBindingRecoveryAsync(
        CareerId careerId, AttemptId attemptId, CancellationToken ct = default)
    {
        try
        {
            var plan = await PlanNativeRecoveryAsync(careerId, attemptId, ct).ConfigureAwait(false);
            if (!plan.NeedsRepair)
                return new("Native weekend identity is already consistent; nothing needs recovery.", plan.Source);
            return new($"Recover LMU uniqueSessionID {plan.NativeId} from this attempt's {plan.Source}. "
                + "This repairs stored copies only; it does not load LMU, replace results or award points.",
                plan.Source, RecoveryIntent(plan));
        }
        catch (Exception ex) when (ex is OfficialPersistenceException or LmuPersistenceException)
        {
            return new(ex.Message, "");
        }
    }

    public Task<NativeBindingRecoveryResult> RecoverNativeBindingAsync(Guid requestId,
        NativeBindingRecoveryIntent intent, CancellationToken ct = default) =>
        coordinator.WithOperationLeaseAsync(async token =>
        {
            if (requestId == Guid.Empty) throw Invalid("A recovery RequestId is required.");
            var snapshot = await careers.LoadAsync(intent.CareerId, token).ConfigureAwait(false)
                ?? throw Invalid("The formal career does not exist.");
            var previous = RecoveryRecords(snapshot).SingleOrDefault(r => r.RequestId == requestId);
            if (previous is not null)
            {
                if (previous.AttemptId != intent.AttemptId || previous.RunId != intent.RunId
                    || previous.NativeSessionId != intent.NativeSessionId
                    || previous.ConfirmationFingerprint != intent.ConfirmationFingerprint)
                    throw Conflict("The recovery RequestId belongs to a different confirmation.");
                // A completed attempt is never reopened. A changed/newer latest run is never replaced.
                if (snapshot.ActiveExecution?.AttemptId != intent.AttemptId)
                    return new NativeBindingRecoveryResult(true, previous.NativeSessionId);
                var latest = await runs.LoadAsync(token).ConfigureAwait(false);
                var repaired = RunFromCheckpoint(snapshot.ActiveExecution);
                if (latest?.RunId == repaired.RunId && latest.NativeSessionId == repaired.NativeSessionId
                    && latest.NativeLoadWindow == repaired.NativeLoadWindow
                    && snapshot.ActiveExecution.Setup.Matches(latest.Request)
                    && CheckpointIdentityMatches(snapshot.ActiveExecution.Checkpoint, latest)
                    && TerminalStatusMatches(snapshot.ActiveExecution.Checkpoint, latest.Status)
                    && RetainedCandidatesMatch(snapshot.ActiveExecution.Checkpoint, BuildCheckpoint(snapshot.ActiveBinding!, latest)))
                    return new NativeBindingRecoveryResult(true, previous.NativeSessionId);
                if (OfficialCareerStore.PayloadFingerprint(repaired) != previous.RestoredRunFingerprint)
                    throw Conflict("The authoritative checkpoint advanced; refresh recovery instead of replaying an old copy.");
                await runs.RestoreNativeCopyAsync(repaired, previous.PreviousRunFingerprint, token).ConfigureAwait(false);
                return new NativeBindingRecoveryResult(true, previous.NativeSessionId);
            }

            var plan = await PlanNativeRecoveryAsync(intent.CareerId, intent.AttemptId, token).ConfigureAwait(false);
            if (!plan.NeedsRepair || RecoveryIntent(plan) != intent)
                throw Conflict("The recovery preview changed. Refresh and confirm the exact attempt again.");

            var record = new OfficialNativeBindingRecovery(NativeRecoveryVersion, requestId,
                intent.CareerId, intent.AttemptId, intent.RunId, plan.NativeId, intent.ExpectedRevision,
                plan.Source, intent.ConfirmationFingerprint, plan.PreviousRunFingerprint,
                OfficialCareerStore.PayloadFingerprint(plan.RestoredRun), DateTime.UtcNow, "");
            record = record with { Fingerprint = OfficialCareerStore.PayloadFingerprint(record) };

            await careers.MutateAsync(intent.CareerId, intent.ExpectedRevision, (current, all) =>
            {
                if (OfficialCareerStore.PayloadFingerprint(current.ActiveExecution)
                        != OfficialCareerStore.PayloadFingerprint(plan.Original.ActiveExecution)
                    || OfficialCareerStore.PayloadFingerprint(current.Reviews)
                        != OfficialCareerStore.PayloadFingerprint(plan.Original.Reviews))
                    throw Conflict("The attempt changed after preview; no binding was written.");
                if (all.Any(other =>
                        other.ActiveExecution is { } active && active.NativeSessionId == plan.NativeId
                            && (other.Career.Id != intent.CareerId || active.AttemptId != intent.AttemptId)
                        || other.Verified?.CompletedAttempts.Any(a =>
                            a.OriginalExecution.NativeSessionId == plan.NativeId
                            && (other.Career.Id != intent.CareerId || a.AttemptId != intent.AttemptId)) == true
                        || other.Verified?.ClosedAttempts?.Any(a => a.OriginalExecution?.NativeSessionId == plan.NativeId
                            && (other.Career.Id != intent.CareerId || a.AttemptId != intent.AttemptId)) == true))
                    throw Conflict("This native weekend already belongs to another attempt.");

                var restored = plan.RestoredExecution with
                {
                    NativeBindingRecoveries = (plan.RestoredExecution.NativeBindingRecoveries ?? []).Add(record)
                };
                return (current with { ActiveExecution = restored, Reviews = plan.RestoredReviews,
                    Revision = checked(current.Revision + 1) }, true);
            }, token).ConfigureAwait(false);

            // Authoritative career first, replaceable latest-run copy second. The durable record
            // above allows the SAME confirmation to finish this step after a failed promotion.
            await runs.RestoreNativeCopyAsync(plan.RestoredRun, plan.PreviousRunFingerprint, token).ConfigureAwait(false);
            return new NativeBindingRecoveryResult(false, plan.NativeId);
        }, ct);

    private async Task<NativeRecoveryPlan> PlanNativeRecoveryAsync(CareerId careerId, AttemptId attemptId,
        CancellationToken ct)
    {
        var snapshot = await careers.LoadAsync(careerId, ct).ConfigureAwait(false)
            ?? throw Invalid("The formal career does not exist.");
        var binding = RequireBinding(snapshot, attemptId);
        var execution = snapshot.ActiveExecution ?? throw Conflict("No frozen dispatch exists for this attempt.");
        if (snapshot.SyntheticFixture || execution.AttemptId != attemptId
            || snapshot.Verified?.CompletedAttempts.Any(a => a.AttemptId == attemptId
                && a.StageId == binding.StageId) == true)
            throw Conflict("Recovery is only available for the exact active formal attempt.");
        var latest = await runs.LoadAsync(ct).ConfigureAwait(false);
        if (latest is not null && (latest.RunId != execution.RunId || !execution.Setup.Matches(latest.Request)
            || latest.CreatedAtUtc < execution.RequestedAtUtc))
            throw Conflict("The latest run belongs to a different dispatch; it will not be overwritten.");

        var retainedRun = latest;
        var retainedSource = "bound run record";
        if (execution.NativeSessionId is null && latest?.NativeSessionId is not > 0)
        {
            // Explicit metadata recovery, NOT automatic backup promotion. A prior attempt's
            // backup is ignored even when it used exactly the same track and car.
            var backup = await new LmuRunStore(runs.DirectoryPath,
                System.IO.Path.GetFileName(runs.FilePath) + ".bak").LoadAsync(ct).ConfigureAwait(false);
            if (backup?.NativeSessionId is > 0 && backup.RunId == execution.RunId
                && execution.Setup.Matches(backup.Request) && backup.CreatedAtUtc >= execution.RequestedAtUtc)
            {
                retainedRun = backup;
                retainedSource = "run backup";
            }
        }

        var restored = execution;
        string source;
        if (execution.NativeSessionId is { } frozenNative)
        {
            source = "career checkpoint";
            if (execution.Checkpoint?.NativeSessionId != frozenNative)
                throw Conflict("The authoritative native identity has no matching checkpoint.");
            if (latest?.NativeSessionId is { } different && different != frozenNative)
                throw Conflict("Stored native identities conflict; recovery cannot choose one.");
            if (latest is not null)
            {
                if (latest.Status is LmuRunStatus.Abandoned or LmuRunStatus.Failed
                    or LmuRunStatus.EvidenceCaptured or LmuRunStatus.PendingReview
                    && latest.Status != execution.Checkpoint.Status)
                    throw Conflict("A different terminal run decision cannot be overwritten by identity recovery.");
                var incoming = BuildCheckpoint(binding, latest);
                if (!CopyContextMatches(execution.Checkpoint, incoming)
                    || !latest.Sessions.Where(s => s.Status == LmuRunSessionStatus.Collected).All(s =>
                        execution.Checkpoint.Sessions.Any(c => c.Kind == s.Kind
                            && CandidateFingerprint(c) == CandidateFingerprint(incoming.Sessions.Single(n => n.Kind == s.Kind))
                            && ArchiveCopyMatches(c.Evidence, s.Evidence))))
                    throw Conflict("The latest run has different retained results or dispatch context; no copy was replaced.");
            }
        }
        else if (retainedRun?.NativeSessionId is { } retainedNative)
        {
            source = retainedSource;
            if (snapshot.Verified?.Receipts.Any(r => r.AttemptId == attemptId
                    && r.StageId == binding.StageId) == true)
                throw Conflict("Recovery cannot reinterpret an already settled legacy attempt.");
            var incoming = BuildCheckpoint(binding, retainedRun);
            if (retainedSource == "run backup" && latest is not null
                && (OfficialCareerStore.PayloadFingerprint(WithoutNative(BuildCheckpoint(binding, latest)))
                    != OfficialCareerStore.PayloadFingerprint(WithoutNative(incoming))
                    || latest.Sessions.Any(c => !ArchiveCopyMatches(
                        incoming.Sessions.Single(n => n.Kind == c.Kind).Evidence, c.Evidence))))
                throw Conflict("The backup does not describe the exact current run state; no backup data was promoted.");
            if (execution.Checkpoint is { } original &&
                (OfficialCareerStore.PayloadFingerprint(WithoutNative(original))
                    != OfficialCareerStore.PayloadFingerprint(WithoutNative(incoming))
                    || original.Sessions.Any(c => !ArchiveCopyMatches(
                        incoming.Sessions.Single(n => n.Kind == c.Kind).Evidence, c.Evidence))))
                throw Conflict("The retained run is not the same frozen checkpoint; its native identity cannot be adopted.");
            restored = execution with { NativeSessionId = retainedNative, Checkpoint = incoming };
        }
        else
            throw Conflict("No original uniqueSessionID survives in this attempt's execution/checkpoint/run. "
                + "Recovery is unavailable; the current game and same-car/track saves cannot supply a missing historical identity.");

        var native = restored.NativeSessionId!.Value;
        var checkpoint = restored.Checkpoint!;
        var archives = checkpoint.Sessions.Where(c => c.Evidence is not null).Select(c => c.Evidence!).ToArray();
        var archiveStore = new LmuEvidenceStore(runs.DirectoryPath);
        foreach (var archive in archives)
        {
            if (archive.NativeSessionId != native || archive.NativeLoadTimestamp is null)
                throw Conflict("A result has no original native association. Recovery will not invent result ownership.");
            using var lease = await archiveStore.OpenVerifiedAsync(archive, ct).ConfigureAwait(false);
            if (lease.Parsed.Timestamp != archive.NativeLoadTimestamp)
                throw Conflict("The original native result association differs from the archived XML.");
        }

        var reviews = OfficialReviewCapture.Capture(snapshot.Reviews, binding, restored, checkpoint)
            .Select(review =>
            {
                if (review.Context.AttemptId != attemptId
                    || review.Context.StageId != binding.StageId
                    || !binding.Sessions.Any(session => session.SessionId == review.Context.SessionId))
                    return review;
                var original = review.Evidence.Archive;
                var archive = archives.SingleOrDefault(a => a.Sha256 == original.Sha256 && a.Length == original.Length);
                if (archive is null || !review.Conflicts.IsEmpty || !ArchiveCopyMatches(archive, original))
                    throw Conflict("Review evidence conflicts with the retained native copy; no evidence was replaced.");
                return review with { Evidence = review.Evidence with { Archive = archive } };
            }).ToImmutableArray();
        var run = RunFromCheckpoint(restored);
        var oldRunFingerprint = OfficialCareerStore.PayloadFingerprint(latest);
        var needs = OfficialCareerStore.PayloadFingerprint(latest is null ? null : latest with { Status = CopyStatus(latest.Status) })
                != OfficialCareerStore.PayloadFingerprint(run)
            || OfficialCareerStore.PayloadFingerprint(execution) != OfficialCareerStore.PayloadFingerprint(restored)
            || OfficialCareerStore.PayloadFingerprint(snapshot.Reviews) != OfficialCareerStore.PayloadFingerprint(reviews);
        return new(snapshot, restored, reviews, run, native, source, oldRunFingerprint, needs);
    }

    private static bool CopyContextMatches(OfficialRunCheckpoint authoritative, OfficialRunCheckpoint copy) =>
        authoritative.CreatedAtUtc == copy.CreatedAtUtc && authoritative.NotBeforeUtc == copy.NotBeforeUtc
        && authoritative.InstallDirectory == copy.InstallDirectory && authoritative.ResultsRoot == copy.ResultsRoot
        && (copy.NativeLoadWindow is null || copy.NativeLoadWindow == authoritative.NativeLoadWindow)
        && (copy.ExpectedTrackNames.IsEmpty || copy.ExpectedTrackNames.SequenceEqual(authoritative.ExpectedTrackNames));

    private static LmuArchivedEvidence WithoutNative(LmuArchivedEvidence archive) =>
        archive with { NativeSessionId = null, NativeLoadTimestamp = null };

    private static bool ArchiveCopyMatches(LmuArchivedEvidence? source, LmuArchivedEvidence? copy) =>
        source is null || copy is null ? source is null && copy is null
            : (copy.NativeSessionId is null || copy.NativeSessionId == source.NativeSessionId)
                && (copy.NativeLoadTimestamp is null || copy.NativeLoadTimestamp == source.NativeLoadTimestamp)
                && OfficialCareerStore.PayloadFingerprint(WithoutNative(source))
                    == OfficialCareerStore.PayloadFingerprint(WithoutNative(copy));

    private static OfficialRunCheckpoint WithoutNative(OfficialRunCheckpoint checkpoint) => checkpoint with
    {
        Status = CopyStatus(checkpoint.Status), NativeSessionId = null, NativeLoadWindow = null,
        Sessions = checkpoint.Sessions.Select(c => c with
        { Evidence = c.Evidence is { } a ? WithoutNative(a) : null }).ToImmutableArray()
    };

    private static LmuRunStatus CopyStatus(LmuRunStatus status) => status is LmuRunStatus.Created
        or LmuRunStatus.Launching or LmuRunStatus.SettingUp or LmuRunStatus.AwaitingResult
            ? LmuRunStatus.Interrupted : status;

    private static LmuRun RunFromCheckpoint(OfficialRunExecution execution)
    {
        var checkpoint = execution.Checkpoint ?? throw Conflict("There is no authoritative run checkpoint to recover.");
        return new LmuRun
        {
            SchemaVersion = LmuRunStore.CurrentSchemaVersion, RunId = execution.RunId,
            Status = CopyStatus(checkpoint.Status), CreatedAtUtc = checkpoint.CreatedAtUtc,
            NotBeforeUtc = checkpoint.NotBeforeUtc, InstallDirectory = checkpoint.InstallDirectory,
            ResultsRoot = checkpoint.ResultsRoot, ExpectedTrackNames = checkpoint.ExpectedTrackNames.ToList(),
            NativeSessionId = execution.NativeSessionId, NativeLoadWindow = checkpoint.NativeLoadWindow,
            Detail = checkpoint.Detail,
            Request = new(execution.Setup.Season, execution.Setup.TrackAssetId, execution.Setup.CarAssetId,
                execution.Setup.CarClass, execution.Setup.GridClasses.ToList(), execution.Setup.ParticipantCount,
                execution.Setup.AiDifficulty, execution.Setup.WearMultiplier,
                execution.Setup.Sessions.Select(s => new LmuRunSessionRequest(s.Kind, s.Length)).ToList(), execution.Setup.GridMode) { Rules = execution.Setup.Rules },
            Sessions = checkpoint.Sessions.Select(c => new LmuRunSession
            {
                Kind = c.Kind, Status = c.Status, Evidence = c.Evidence, Reason = c.Reason,
                PostChecks = c.PostChecks.ToList(), Result = c.Result is { } r
                    ? new LmuSessionResult(r.FinishPosition, r.DidNotFinish, r.IncidentCount, r.Laps) : null
            }).ToList()
        };
    }

    private static NativeBindingRecoveryIntent RecoveryIntent(NativeRecoveryPlan plan) => new(
        plan.Original.Career.Id, plan.RestoredExecution.AttemptId, plan.RestoredExecution.RunId,
        plan.Original.Revision, plan.NativeId, OfficialCareerStore.PayloadFingerprint(new
        {
            Version = NativeRecoveryVersion, plan.Original.Career.Id, plan.Original.Revision,
            plan.RestoredExecution.AttemptId, plan.RestoredExecution.RunId, plan.NativeId, plan.Source,
            plan.PreviousRunFingerprint, Execution = plan.Original.ActiveExecution,
            Reviews = plan.Original.Reviews, Restored = plan.RestoredRun
        }));

    private static IEnumerable<OfficialNativeBindingRecovery> RecoveryRecords(OfficialCareerSnapshot snapshot) =>
        (snapshot.ActiveExecution?.NativeBindingRecoveries ?? []).Concat(
            (snapshot.Verified?.CompletedAttempts ?? []).SelectMany(a => a.OriginalExecution.NativeBindingRecoveries ?? []))
            .Concat((snapshot.Verified?.ClosedAttempts ?? []).SelectMany(a => a.OriginalExecution?.NativeBindingRecoveries ?? []));

    private sealed record NativeRecoveryPlan(OfficialCareerSnapshot Original, OfficialRunExecution RestoredExecution,
        ImmutableArray<OfficialReviewCase> RestoredReviews, LmuRun RestoredRun, long NativeId,
        string Source, string PreviousRunFingerprint, bool NeedsRepair);
}
