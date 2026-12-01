using System.Xml.Linq;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Telemetry;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.VerifiedSettlement;

public sealed class FailedResultRecoveryTests
{
    [Fact]
    public async Task Failed_run_requires_bound_telemetry_then_recovers_xml_and_settles_once()
    {
        var root = Path.Combine(Path.GetTempPath(), "opencode", "failed-recovery", Guid.NewGuid().ToString("N"));
        using var h = await VerifiedSettlementFixture.CreateAsync(root, nativeSessionId: 1234);
        var snapshot = await h.LoadAsync();
        var original = snapshot.ActiveExecution!;
        var runStore = new LmuRunStore(root);
        var latest = (await runStore.LoadAsync())!;
        var failed = latest with { Status = LmuRunStatus.Failed, Sessions = [], ExpectedTrackNames = [], NativeLoadWindow = null };
        await runStore.SaveAsync(failed);
        await h.Store.MutateAsync(VerifiedSettlementFixture.Career, snapshot.Revision, (current, _) =>
            (current with { ActiveExecution = original with { Checkpoint = original.Checkpoint! with
                { Status = LmuRunStatus.Failed, Sessions = [], ExpectedTrackNames = [], NativeLoadWindow = null } },
                Reviews = [], Revision = current.Revision + 1 }, true), default);
        await Assert.ThrowsAsync<OfficialPersistenceException>(() => h.Runs!.RecoverFailedResultsAsync(
            VerifiedSettlementFixture.Career, h.Binding.AttemptId, h.Evidence, default));

        foreach (var session in h.Binding.Sessions)
        {
            var now = DateTime.UtcNow;
            var vector = new TelemetryVector(0, 0, 0);
            var vehicle = new VehicleTelemetry(0, "Player", "Car", "car-1.VEH", "GT3", "", true,
                0, 1, 0, 0, false, false, 0, 0, 0, false, 0, 0, 0, 0, vector, vector);
            var frame = new TelemetryFrame(now, 1, session.Kind == SessionKind.Qualifying ? 5 : 10,
                "Test Venue", 0, 1, 0, 0, false, 0, null, [vehicle], true, false, false, 0);
            var binding = new TelemetryBinding(VerifiedSettlementFixture.Career.Value, h.Binding.EventId.Value,
                h.Binding.AttemptId.Value, h.Binding.StageId.Value, session.SessionId.Value, session.Kind,
                original.RunId, 1234, h.Binding.ContentSha256);
            using (var recording = new TelemetryRecordingStore(root).Begin(binding, frame))
            {
                recording.Append(frame);
                recording.Close(true, "finished");
            }
            var xml = XDocument.Parse(session.Kind == SessionKind.Qualifying
                ? VerifiedSettlementFixture.QualifyingXml() : VerifiedSettlementFixture.RaceXml());
            var results = xml.Root!.Element("RaceResults")!;
            results.AddFirst(new XElement("TimeString", now.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss")));
            results.Elements().Single(e => e.Elements("Driver").Any()).AddFirst(
                new XElement("TimeString", now.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss")));
            await h.WriteResultAsync(session.Kind + ".xml", xml.ToString());
            if (session.Kind == SessionKind.Race)
                File.SetLastWriteTimeUtc(Path.Combine(h.ResultsRoot, session.Kind + ".xml"), now.AddMinutes(10));
        }
        var summaryPath = Directory.EnumerateFiles(Path.Combine(root, "telemetry"), "summary.json", SearchOption.AllDirectories).First();
        var originalSummary = await File.ReadAllTextAsync(summaryPath);
        var wrongSummary = System.Text.Json.Nodes.JsonNode.Parse(originalSummary)!;
        wrongSummary["binding"]!["nativeSessionId"] = 9999;
        await File.WriteAllTextAsync(summaryPath, wrongSummary.ToJsonString());
        await Assert.ThrowsAsync<OfficialPersistenceException>(() => h.Runs!.RecoverFailedResultsAsync(
            VerifiedSettlementFixture.Career, h.Binding.AttemptId, h.Evidence, default));
        Assert.Equal(LmuRunStatus.Failed, (await h.LoadAsync()).ActiveExecution!.Checkpoint!.Status);
        await File.WriteAllTextAsync(summaryPath, originalSummary);
        var secondId = Guid.NewGuid().ToString("N");
        var secondDirectory = Path.Combine(root, "telemetry", secondId);
        Directory.CreateDirectory(secondDirectory);
        var secondSummary = System.Text.Json.Nodes.JsonNode.Parse(originalSummary)!;
        secondSummary["recordingId"] = secondId;
        await File.WriteAllTextAsync(Path.Combine(secondDirectory, "summary.json"), secondSummary.ToJsonString());
        File.Copy(Path.Combine(Path.GetDirectoryName(summaryPath)!, "frames.jsonl"), Path.Combine(secondDirectory, "frames.jsonl"));
        var ambiguous = Path.Combine(h.ResultsRoot, "duplicate-race.xml");
        File.Copy(Path.Combine(h.ResultsRoot, SessionKind.Race + ".xml"), ambiguous);
        File.SetLastWriteTimeUtc(ambiguous, DateTime.UtcNow.AddMinutes(10));
        await Assert.ThrowsAsync<OfficialPersistenceException>(() => h.Runs!.RecoverFailedResultsAsync(
            VerifiedSettlementFixture.Career, h.Binding.AttemptId, h.Evidence, default));
        File.Delete(ambiguous);
        await h.Runs!.RecoverFailedResultsAsync(VerifiedSettlementFixture.Career, h.Binding.AttemptId, h.Evidence, default);
        var recovered = await h.LoadAsync();
        Assert.Equal(LmuRunStatus.EvidenceCaptured, recovered.ActiveExecution!.Checkpoint!.Status);
        Assert.Equal(2, recovered.Reviews.Length);
        Assert.All(recovered.ActiveExecution.Checkpoint.Sessions, s => Assert.Equal(1234, s.Evidence!.NativeSessionId));
        Assert.True((await h.SettleQualifyingAsync()).Status == LMUPowerPack.Settlement.OfficialSettlementStatus.Applied);
        Assert.Equal(LMUPowerPack.Settlement.Finality.OfficialFinalityStatus.Applied, (await h.AssessRaceFinalityAsync()).Status);
        var request = Guid.NewGuid();
        Assert.Equal(LMUPowerPack.Settlement.OfficialSettlementStatus.Applied, (await h.SettleRaceAsync(request)).Status);
        Assert.Equal(LMUPowerPack.Settlement.OfficialSettlementStatus.Replayed, (await h.SettleRaceAsync(request)).Status);
    }
}
