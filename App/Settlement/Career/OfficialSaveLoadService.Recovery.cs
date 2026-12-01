using System.Security.Cryptography;
using System.Text.Json;
using LMUPowerPack.Domain;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.SaveRefresh;
using LMUPowerPack.Telemetry;

namespace LMUPowerPack.Settlement.Career;

public sealed partial class OfficialSaveLoadService
{
    /// <summary>Repairs a missed confirmation from an existing native-ID-bound recording.
    /// Does not load a game, change an attempt's identity, infer a finish, or award anything.
    /// The pre-load XML baseline and observed identity window still constrain XML collection.</summary>
    public Task<OfficialSaveLoadResult> RecoverRecordedLoadAsync(CareerId careerId, AttemptId attemptId,
        TelemetryRecordingStore recordings, CancellationToken ct = default) =>
        _coordinator.WithOperationLeaseAsync(async token =>
        {
            var reconciled = await _runs.ReconcileSnapshotAsync(careerId, token).ConfigureAwait(false);
            var snapshot = reconciled.Career;
            if (snapshot.SyntheticFixture || snapshot.ActiveBinding is not { } binding || binding.AttemptId != attemptId
                || snapshot.ActiveExecution is not { NativeSessionId: > 0 } execution || execution.AttemptId != attemptId
                || reconciled.Reconciliation.Status != OfficialReconciliationStatus.LinkedRunAvailable)
                return Blocked("No existing native-bound attempt is available for recorded identity recovery.");
            if (execution.ResumeLoad is { } existing && snapshot.Finality?.IsCurrentLoad(existing) == true)
                return new(OfficialSaveLoadStatus.Restored, "The current load identity is already confirmed.");
            if (snapshot.Finality is not { } finality || execution.Eligibility is not { } eligibility
                || execution.Checkpoint is not { } checkpoint)
                return Blocked("No pre-load save decision/results baseline is available. XML alone has no uniqueSessionID.");

            foreach (var session in binding.Sessions)
            {
                var observation = finality.CurrentObservationFor(session.SessionId);
                var decision = finality.SaveDecisions.LastOrDefault(d => d.SessionId == session.SessionId);
                if (observation is null || decision is not { Decision: OfficialSaveDecisionKind.SaveProgress, SaveSha256: not null }
                    || observation.SaveDecisionId != decision.DecisionId || finality.CurrentBranchFor(session.SessionId) is not null
                    || finality.Finalities.Any(f => f.SessionId == session.SessionId)) continue;
                var witnesses = await recordings.ReadAsync(attemptId.Value, session.Kind.ToString(), token).ConfigureAwait(false);
                foreach (var witness in witnesses.Where(w => w.Complete
                    && w.Binding.CareerId == careerId.Value && w.Binding.EventId == binding.EventId.Value
                    && w.Binding.StageId == binding.StageId.Value && w.Binding.SessionId == session.SessionId.Value
                    && w.Binding.RunId == execution.RunId && w.Binding.NativeSessionId == execution.NativeSessionId
                    && w.Binding.ContentSha256 == binding.ContentSha256
                    && LmuSaveMatcher.KindForNativeStage(w.NativeSession) == session.Kind
                    && w.StartedAtUtc >= observation.BaselineCapturedAtUtc.UtcDateTime).OrderBy(w => w.StartedAtUtc))
                {
                    if (!Guid.TryParseExact(witness.RecordingId, "N", out _)) continue;
                    var directory = Path.Combine(recordings.DirectoryPath, witness.RecordingId);
                    var summaryBytes = await File.ReadAllBytesAsync(Path.Combine(directory, "summary.json"), token).ConfigureAwait(false);
                    if (JsonSerializer.Deserialize<TelemetrySummary>(summaryBytes, TelemetryRecordingStore.Json) != witness) continue;
                    using var reader = File.OpenText(Path.Combine(directory, "frames.jsonl"));
                    var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                    var frame = line is null ? null : JsonSerializer.Deserialize<TelemetryFrame>(line, TelemetryRecordingStore.Json);
                    var players = frame?.Vehicles.Where(v => v.IsPlayer).ToArray() ?? [];
                    if (frame is null || frame.CapturedAtUtc != witness.StartedAtUtc || frame.NativeSession != witness.NativeSession
                        || !checkpoint.ExpectedTrackNames.Any(name => string.Equals(name.Trim(), frame.Track.Trim(), StringComparison.OrdinalIgnoreCase))
                        || players.Length != 1 || !string.Equals(Path.GetFileNameWithoutExtension(players[0].VehicleFile),
                            Path.GetFileNameWithoutExtension(eligibility.ExpectedVehicleFile), StringComparison.OrdinalIgnoreCase)) continue;

                    var recovered = new OfficialConfirmedSaveLoad(session.SessionId, decision.SaveSha256,
                        observation.ObservationId, execution.NativeSessionId.Value,
                        new(observation.BaselineCapturedAtUtc.UtcDateTime, witness.StartedAtUtc))
                    {
                        IdentityRecordingId = witness.RecordingId,
                        IdentityRecordingSha256 = Convert.ToHexString(SHA256.HashData(summaryBytes))
                    };
                    recovered = recovered with { Fingerprint = OfficialCareerStore.PayloadFingerprint(recovered) };
                    await _careers.MutateAsync(careerId, snapshot.Revision, (current, _) =>
                        (current with { ActiveExecution = execution with { ResumeLoad = recovered },
                            Revision = checked(current.Revision + 1) }, true), token).ConfigureAwait(false);
                    return new(OfficialSaveLoadStatus.Restored,
                        "Recovered the existing native weekend identity from its bound recording. XML collection/settlement remains separate.");
                }
            }
            return Blocked("No bound native-ID recording corroborates this save observation. XML alone cannot prove its uniqueSessionID.");
        }, ct);
}
