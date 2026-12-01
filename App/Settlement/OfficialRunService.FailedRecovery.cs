using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.SaveRefresh;
using LMUPowerPack.Telemetry;

namespace LMUPowerPack.Settlement;

public sealed partial class OfficialRunService
{
    internal Task RecoverFailedResultsAsync(CareerId careerId, AttemptId attemptId, LmuEvidenceStore evidence, CancellationToken ct) =>
        coordinator.WithOperationLeaseAsync(async token =>
        {
            var snapshot = await careers.LoadAsync(careerId, token).ConfigureAwait(false) ?? throw Conflict("找不到生涯记录。");
            var binding = RequireBinding(snapshot, attemptId);
            var execution = snapshot.ActiveExecution ?? throw Conflict("找不到本次赛事记录。");
            var checkpoint = execution.Checkpoint;
            if (checkpoint?.Status != LmuRunStatus.Failed || execution.NativeSessionId is not > 0
                || execution.Eligibility?.Layout is not { } layout)
                throw Conflict("本次失败记录缺少身份信息，无法自动恢复。");
            var latest = await runs.LoadAsync(token).ConfigureAwait(false);
            if (latest is null || latest.RunId != execution.RunId || latest.Status != LmuRunStatus.Failed
                || latest.NativeSessionId != execution.NativeSessionId || !execution.Setup.Matches(latest.Request)
                || !CheckpointIdentityMatches(checkpoint, latest)
                || !RetainedCandidatesMatch(checkpoint, BuildCheckpoint(binding, latest))
                || !RetainedCandidatesMatch(BuildCheckpoint(binding, latest), checkpoint))
                throw Conflict("当前运行记录与本次尝试不一致，无法恢复。");
            var recordings = new TelemetryRecordingStore(runs.DirectoryPath);
            var candidates = new List<LmuRunSession>();
            var proof = new List<string>();
            var tracks = checkpoint.ExpectedTrackNames.ToList();
            foreach (var session in binding.Sessions)
            {
                if (latest.Sessions.SingleOrDefault(s => s.Kind == session.Kind && s.Status == LmuRunSessionStatus.Collected) is { } retained)
                {
                    if (retained.Evidence is not { } retainedEvidence || retainedEvidence.NativeSessionId != execution.NativeSessionId)
                        throw Conflict("已有成绩没有匹配的赛事身份。");
                    await evidence.VerifyAsync(retainedEvidence, token).ConfigureAwait(false);
                    candidates.Add(retained);
                    continue;
                }
                var witnesses = (await recordings.ReadAsync(attemptId.Value, session.Kind.ToString(), token).ConfigureAwait(false))
                    .Where(w => w.Binding.CareerId == careerId.Value && w.Binding.EventId == binding.EventId.Value
                        && w.Binding.StageId == binding.StageId.Value && w.Binding.SessionId == session.SessionId.Value
                        && w.Binding.RunId == execution.RunId && w.Binding.NativeSessionId == execution.NativeSessionId
                        && w.Binding.ContentSha256 == binding.ContentSha256 && w.State == "Closed" && w.Samples > 0
                        && w.EndedAtUtc is not null && w.StartedAtUtc >= checkpoint.NotBeforeUtc
                        && LmuSaveMatcher.KindForNativeStage(w.NativeSession) == session.Kind).ToArray();
                var found = new Dictionary<string, (byte[] Bytes, LmuResultDocument Document, DateTime Write,
                    string Track, string Proof)>(StringComparer.OrdinalIgnoreCase);
                foreach (var witness in witnesses)
                {
                    if (!Guid.TryParseExact(witness.RecordingId, "N", out _)) continue;
                    var directory = Path.Combine(recordings.DirectoryPath, witness.RecordingId);
                    byte[] summaryBytes;
                    string? line;
                    TelemetryFrame? frame;
                    try
                    {
                        summaryBytes = await File.ReadAllBytesAsync(Path.Combine(directory, "summary.json"), token).ConfigureAwait(false);
                        if (JsonSerializer.Deserialize<TelemetrySummary>(summaryBytes, TelemetryRecordingStore.Json) != witness) continue;
                        using var reader = File.OpenText(Path.Combine(directory, "frames.jsonl"));
                        line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                        frame = line is null ? null : JsonSerializer.Deserialize<TelemetryFrame>(line, TelemetryRecordingStore.Json);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { continue; }
                    var player = frame?.Vehicles.Where(v => v.IsPlayer).ToArray() ?? [];
                    if (frame is null || frame.CapturedAtUtc != witness.StartedAtUtc || frame.NativeSession != witness.NativeSession
                        || player.Length != 1 || !string.Equals(player[0].Driver, execution.Eligibility.ExpectedPlayerName, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(Path.GetFileNameWithoutExtension(player[0].VehicleFile), Path.GetFileNameWithoutExtension(execution.Eligibility.ExpectedVehicleFile), StringComparison.OrdinalIgnoreCase)
                        || string.IsNullOrWhiteSpace(frame.Track))
                        continue;
                    var length = execution.Setup.Sessions.Single(s => s.Kind == session.Kind).Length;
                    var expectation = new LmuSessionExpectation(session.Kind, execution.Setup.TrackAssetId,
                        execution.Setup.CarAssetId, length, checkpoint.NotBeforeUtc.ToLocalTime(), [frame.Track]);
                    foreach (var path in Directory.EnumerateFiles(checkpoint.ResultsRoot, "*.xml"))
                    {
                        token.ThrowIfCancellationRequested();
                        var write = File.GetLastWriteTimeUtc(path);
                        if (write < witness.StartedAtUtc) continue;
                        try
                        {
                            var bytes = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
                            var xml = LmuResultParser.ReadXml(bytes);
                            var document = LmuResultParser.Parse(xml);
                            var facts = OfficialEvidenceFactsReader.Read(xml);
                            var trackData = xml.Root?.Element("RaceResults")?.Element("TrackData")?.Value.Trim();
                            if (facts.SessionTimestamp is not { } started || started.ToUniversalTime() < checkpoint.NotBeforeUtc.AddSeconds(-1)
                                || started.ToUniversalTime() > witness.StartedAtUtc.AddSeconds(2)
                                || document.Timestamp.ToUniversalTime() < checkpoint.NotBeforeUtc.AddSeconds(-1)
                                || !string.Equals(trackData, layout.RequiredTrackData.Trim(), StringComparison.OrdinalIgnoreCase)
                                || !string.Equals(facts.PlayerName, execution.Eligibility.ExpectedPlayerName, StringComparison.OrdinalIgnoreCase)
                                || !LmuResultMatcher.Matches(document, write.ToLocalTime(), new(session.Kind, [frame.Track], execution.Setup.CarAssetId, checkpoint.NotBeforeUtc.ToLocalTime()))
                                || LmuPostRaceCheck.Build(document, expectation, [frame.Track]).Any(c => c.Status != LmuCheckStatus.Verified)) continue;
                            var fingerprint = witness.RecordingId + ":" + Convert.ToHexString(SHA256.HashData(summaryBytes)) + ":"
                                + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(line!)));
                            found.TryAdd(path, (bytes, document, write, frame.Track, fingerprint));
                        }
                        catch (Exception ex) when (ex is System.Xml.XmlException or FormatException or ArgumentException or OverflowException) { }
                    }
                }
                if (found.Count != 1) throw Conflict($"{session.Kind}没有唯一匹配的 XML 成绩（找到 {found.Count} 个）。");
                var (pathFound, match) = found.Single();
                if (tracks.Count == 0) tracks.Add(match.Track);
                var lengthFound = execution.Setup.Sessions.Single(s => s.Kind == session.Kind).Length;
                var expectationFound = new LmuSessionExpectation(session.Kind, execution.Setup.TrackAssetId,
                    execution.Setup.CarAssetId, lengthFound, checkpoint.NotBeforeUtc.ToLocalTime(), [match.Track]);
                var hash = Convert.ToHexString(SHA256.HashData(match.Bytes));
                var archived = await evidence.ArchiveAsync(execution.RunId, new LmuEvidenceFile(pathFound, match.Bytes.LongLength,
                    match.Write, hash, match.Document.GameVersion, match.Document.SessionTag, match.Document.Timestamp, execution.NativeSessionId), token).ConfigureAwait(false);
                archived = archived with { NativeSessionId = execution.NativeSessionId, NativeLoadTimestamp = match.Document.Timestamp };
                candidates.Add(new LmuRunSession { Kind = session.Kind, Status = LmuRunSessionStatus.Collected,
                    Evidence = archived, Result = LmuRaceResultMapper.ToSessionResult(match.Document),
                    PostChecks = LmuPostRaceCheck.Build(match.Document, expectationFound, [match.Track]).ToList() });
                proof.Add(match.Proof);
            }
            if (tracks.Count == 0) throw Conflict("没有可核验的赛道记录。");
            var recovered = latest with { Status = candidates.Any(c => c.Result!.DidNotFinish) ? LmuRunStatus.PendingReview : LmuRunStatus.EvidenceCaptured,
                ExpectedTrackNames = tracks, Sessions = candidates, Detail = "XML identity corroborated by telemetry: " + string.Join(", ", proof) };
            var restoredCheckpoint = BuildCheckpoint(binding, recovered);
            await careers.MutateAsync(careerId, snapshot.Revision, (current, _) =>
            {
                if (OfficialCareerStore.PayloadFingerprint(current.ActiveExecution) != OfficialCareerStore.PayloadFingerprint(execution))
                    throw Conflict("本次尝试已改变，请重新重试。");
                var reviews = OfficialReviewCapture.Capture(current.Reviews, binding, execution, restoredCheckpoint);
                if (reviews.Any(r => r.Context.AttemptId == attemptId && !r.Conflicts.IsEmpty))
                    throw Conflict("已有成绩与重试结果冲突，未覆盖原成绩。");
                return (current with { ActiveExecution = execution with { Checkpoint = restoredCheckpoint }, Reviews = reviews,
                    Revision = checked(current.Revision + 1) }, true);
            }, token).ConfigureAwait(false);
            await runs.RestoreNativeCopyAsync(recovered, OfficialCareerStore.PayloadFingerprint(latest), token).ConfigureAwait(false);
            return true;
        }, ct);
}
