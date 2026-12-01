using System.Xml.Linq;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using LMUPowerPack.Settlement.Finality;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.VerifiedSettlement;

public sealed class NativeSaveContinuationTests
{
    [Theory]
    [InlineData(0)] // Already collected exit XML.
    [InlineData(1)] // No exit XML at all.
    [InlineData(2)] // Exit XML appeared while the app was closed, but is not yet in the checkpoint.
    [InlineData(3)] // An older watcher marked the weekend Failed after qualifying; a save was then confirmed.
    public async Task Confirmed_native_continuation_retains_original_or_first_result_and_settles_once(int scenario)
    {
        var missingRaceXml = scenario != 0;
        var root = Path.Combine(Path.GetTempPath(), "opencode", "native-continuation", Guid.NewGuid().ToString("N"));
        using var h = await VerifiedSettlementFixture.CreateAsync(root,
            kind => kind == SessionKind.Qualifying ? VerifiedSettlementFixture.QualifyingXml()
                : VerifiedSettlementFixture.RaceXml("DNF"), nativeSessionId: 2426641870L, interruptRace: missingRaceXml);
        var original = await h.LoadAsync();
        if (scenario == 3)
        {
            var runs = new LmuRunStore(root);
            var failed = (await runs.LoadAsync())! with { Status = LmuRunStatus.Failed,
                Detail = "LMU exited the session without a matching result." };
            await runs.SaveAsync(failed);
            await h.Store.MutateAsync(VerifiedSettlementFixture.Career, original.Revision, (current, _) =>
                (current with { ActiveExecution = current.ActiveExecution! with
                    { Checkpoint = current.ActiveExecution.Checkpoint! with { Status = LmuRunStatus.Failed, Detail = failed.Detail } },
                    Revision = current.Revision + 1 }, true), default);
            original = await h.LoadAsync();
            // A failed run cannot be revived by ordinary observation before a save is confirmed.
            await Assert.ThrowsAsync<LmuAutomationException>(() => h.Runs!.ResumeMonitoringAsync(
                VerifiedSettlementFixture.Career, h.Binding.AttemptId));
        }
        var originalRace = original.ActiveExecution!.Checkpoint!.Sessions.SingleOrDefault(s => s.SessionId == h.RaceSession)?.Evidence;
        Assert.Equal(missingRaceXml, originalRace is null);
        if (scenario == 2)
        {
            var exit = XDocument.Parse(VerifiedSettlementFixture.RaceXml("DNF"));
            exit.Root!.Element("RaceResults")!.AddFirst(new XElement("TimeString",
                original.ActiveExecution.Checkpoint.NativeLoadWindow!.StartedAtUtc.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss")));
            await h.WriteResultAsync("exit-before-restart.xml", exit.ToString());
        }
        await h.WriteSaveAsync("mid-race.json");
        var refresh = await h.Finality.RefreshSavesAsync(VerifiedSettlementFixture.Career, h.Binding.AttemptId,
            Guid.NewGuid(), original.Revision);
        var match = refresh.Sessions.Single(s => s.SessionId == h.RaceSession);
        Assert.True(match.CanSaveProgress, match.Reason);
        var decision = await h.Finality.DecideSaveAsync(VerifiedSettlementFixture.Career, h.Binding.AttemptId,
            h.RaceSession, Guid.NewGuid(), refresh.Revision, refresh.RefreshId!, OfficialSaveDecisionKind.SaveProgress, "pause");
        Assert.Equal(OfficialFinalityStatus.Applied, decision.Status);
        var observation = await h.Finality.BeginResumeObservationAsync(VerifiedSettlementFixture.Career,
            h.Binding.AttemptId, h.RaceSession, Guid.NewGuid(), decision.Revision);
        Assert.Equal(OfficialFinalityStatus.Applied, observation.Status);

        // The loader's network/read-back contract is exercised by OfficialSaveLoadTests.
        // Here retain that confirmed association and exercise the actual facts/settlement boundary.
        var confirmed = new OfficialConfirmedSaveLoad(h.RaceSession, match.MatchedSha256!, observation.ObservationId!,
            2426641870L, new LmuNativeLoadWindow(DateTime.UtcNow.AddSeconds(-1), DateTime.UtcNow.AddSeconds(1)));
        confirmed = confirmed with { Fingerprint = OfficialCareerStore.PayloadFingerprint(confirmed) };
        await h.Store.MutateAsync(VerifiedSettlementFixture.Career, observation.Revision, (current, _) =>
            (current with { ActiveExecution = current.ActiveExecution! with { ResumeLoad = confirmed },
                Revision = current.Revision + 1 }, true), default);
        var resumed = XDocument.Parse(VerifiedSettlementFixture.RaceXml(laps: 3));
        resumed.Root!.Element("RaceResults")!.AddFirst(new XElement("TimeString", DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss")));
        await h.WriteResultAsync("resumed.xml", resumed.ToString());
        var restarted = (await new OfficialCareerStore(root).LoadAsync(VerifiedSettlementFixture.Career))!;
        var capture = await h.Finality.CaptureResumeEvidenceAsync(VerifiedSettlementFixture.Career, h.Binding.AttemptId,
            h.RaceSession, Guid.NewGuid(), observation.ObservationId!, restarted.Revision);
        Assert.Equal(OfficialFinalityStatus.Applied, capture.Status);
        var branch = Assert.Single((await h.LoadAsync()).Finality!.Branches);
        Assert.Equal(scenario is 1 or 3 ? 1 : 2, branch.Evidence.Length);
        Assert.True(branch.SafetyFactsReady);
        var archivedResults = await LmuSessionHistoryReader.AddArchivedAsync(new([], ""), h.Evidence,
            restarted.ActiveExecution!.RunId, [(branch.LeafSha256, branch.LeafLength)]);
        Assert.Equal("Finished Normally", Assert.Single(archivedResults.Entries).Result.Player!.FinishStatus);
        await h.Runs!.RetainFirstResumeResultAsync(VerifiedSettlementFixture.Career, h.Binding.AttemptId,
            h.RaceSession, h.Evidence, default);
        await h.Runs.RetainFirstResumeResultAsync(VerifiedSettlementFixture.Career, h.Binding.AttemptId,
            h.RaceSession, h.Evidence, default);
        if (scenario == 3)
            Assert.Equal(LmuRunStatus.EvidenceCaptured, (await new LmuRunStore(root).LoadAsync())!.Status);
        var candidate = (await h.LoadAsync()).ActiveExecution!.Checkpoint!.Sessions.Single(s => s.SessionId == h.RaceSession);
        if (originalRace is not null) Assert.Equal(originalRace, candidate.Evidence);
        else Assert.Equal(2426641870L, candidate.Evidence!.NativeSessionId);
        var q = await h.SettleQualifyingAsync();
        Assert.Equal(OfficialSettlementStatus.Applied, q.Status);
        var finality = await h.AssessRaceFinalityAsync();
        Assert.Equal(OfficialFinalityStatus.Applied, finality.Status);
        var request = Guid.NewGuid();
        var result = await h.SettleRaceAsync(request);
        Assert.Equal(OfficialSettlementStatus.Applied, result.Status);
        Assert.Equal(OfficialSettlementStatus.Replayed, (await h.SettleRaceAsync(request)).Status);
        var settled = await h.LoadAsync();
        Assert.Equal(2, settled.SafetyLedger.Length);
        Assert.Equal(2, settled.Verified!.Receipts.Length);
        Assert.Equal(9, settled.SafetyLedger.Single(l => l.SessionId == h.RaceSession).Settlement.Fingerprint.RecordSequence.Count(c => c == 'C'));
    }
}
