using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;

namespace LMUPowerPack.Settlement;

public sealed partial class OfficialRunService
{
    // An older watcher could mark a saved weekend Failed simply because the player left the
    // menu after qualifying. Only the loader's exact confirmed reload and its captured branch
    // may supply that missing result. Ordinary observation still cannot reopen terminal runs.
    private static bool CanRetainConfirmedContinuation(OfficialCareerSnapshot snapshot, LmuRun run,
        OfficialConfirmedSaveLoad? load)
    {
        if (load is null || snapshot.ActiveExecution is not { Checkpoint.Status: LmuRunStatus.Failed } execution
            || execution.ResumeLoad != load || snapshot.Finality?.IsCurrentLoad(load) != true
            || run.Status is not (LmuRunStatus.EvidenceCaptured or LmuRunStatus.PendingReview or LmuRunStatus.Interrupted)
            || run.NativeSessionId != load.NativeSessionId
            || snapshot.Finality.CurrentBranchFor(load.SessionId) is not { Evidence.IsEmpty: false } branch
            || branch.ObservationId != load.ObservationId
            || branch.AttemptId != execution.AttemptId || branch.CareerId != snapshot.Career.Id
            || execution.Checkpoint.Sessions.Any(s => s.SessionId == load.SessionId && s.Evidence is not null))
            return false;
        var candidate = run.Sessions.SingleOrDefault(s => s.Kind == branch.Kind);
        return candidate is { Status: LmuRunSessionStatus.Collected, Evidence: { } archive }
            && archive.NativeSessionId == load.NativeSessionId
            && archive.Sha256 == branch.Evidence[0].Sha256 && archive.Length == branch.Evidence[0].Length;
    }

    /// <summary>Supply a previously missing candidate from the confirmed branch. Never replaces an
    /// original DNF/finish: that remains the review base and the branch supplies its continuation.</summary>
    internal async Task RetainFirstResumeResultAsync(CareerId careerId, AttemptId attemptId,
        SessionId sessionId, LmuEvidenceStore evidence, CancellationToken ct)
    {
        var snapshot = await careers.LoadAsync(careerId, ct).ConfigureAwait(false) ?? throw Invalid("Career missing.");
        var binding = RequireBinding(snapshot, attemptId);
        var execution = snapshot.ActiveExecution ?? throw Conflict("Execution missing.");
        if (execution.Checkpoint?.Sessions.Any(s => s.SessionId == sessionId && s.Evidence is not null) == true) return;
        var load = execution.ResumeLoad ?? throw Conflict("No confirmed native reload.");
        var branch = snapshot.Finality?.CurrentBranchFor(sessionId)
            ?? throw Conflict("No captured continuation.");
        if (branch.Evidence.IsDefaultOrEmpty || load.SessionId != sessionId || load.ObservationId != branch.ObservationId
            || snapshot.Finality?.IsCurrentLoad(load) != true)
            throw Conflict("A first resumed result requires its exact native-load branch.");
        var first = branch.Evidence[0];
        var original = snapshot.Finality?.Observations.Single(o => o.ObservationId == branch.ObservationId).OriginalEvidence;
        var archive = new LmuArchivedEvidence(evidence.ArchivePathFor(execution.RunId, first.Sha256),
            "", first.Sha256, first.Length, DateTime.UtcNow);
        using var lease = await evidence.OpenVerifiedAsync(archive, ct).ConfigureAwait(false);
        var document = LmuResultParser.Parse(lease.Xml);
        if (!load.LoadWindow.Contains(document.Timestamp) && !(original?.Sha256 == first.Sha256
            && original.NativeSessionId == load.NativeSessionId && original.NativeLoadTimestamp == document.Timestamp))
            throw Conflict("Resumed XML is outside its confirmed native load.");
        archive = archive with { NativeSessionId = load.NativeSessionId, NativeLoadTimestamp = document.Timestamp };
        var run = await runs.LoadAsync(ct).ConfigureAwait(false) ?? throw Conflict("Bound run missing.");
        if (run.RunId != execution.RunId) throw Conflict("Latest run was replaced.");
        var session = binding.Sessions.Single(s => s.SessionId == sessionId);
        var expectation = new LmuSessionExpectation(session.Kind, execution.Setup.TrackAssetId, execution.Setup.CarAssetId,
            execution.Setup.Sessions.Single(s => s.Kind == session.Kind).Length, DateTime.MinValue, run.ExpectedTrackNames);
        var sessions = run.Sessions.Where(s => s.Kind != session.Kind).Append(new LmuRunSession
        {
            Kind = session.Kind, Status = LmuRunSessionStatus.Collected, Evidence = archive,
            Result = LmuRaceResultMapper.ToSessionResult(document),
            PostChecks = LmuPostRaceCheck.Build(document, expectation, run.ExpectedTrackNames).ToList()
        }).ToList();
        var complete = run.Request.Sessions.All(s => sessions.Any(c => c.Kind == s.Kind && c.Status == LmuRunSessionStatus.Collected));
        run = run with { Sessions = sessions, Status = !complete ? LmuRunStatus.Interrupted
            : sessions.Any(s => s.Result?.DidNotFinish == true) ? LmuRunStatus.PendingReview : LmuRunStatus.EvidenceCaptured };
        await CaptureAsync(careerId, attemptId, execution.RunId, run, ct,
            strictResume: true, confirmedResume: load).ConfigureAwait(false);
        await runs.SaveAsync(run, ct).ConfigureAwait(false);
    }
}
