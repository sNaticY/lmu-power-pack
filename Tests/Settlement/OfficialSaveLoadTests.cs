using System.Net;
using System.Text.Json.Nodes;
using System.Text.Json;
using LMUPowerPack.App.Ui.Career;
using LMUPowerPack.App.Ui.Official;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Lmu.Availability;
using LMUPowerPack.Lmu.Practice;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.Tests.Support;
using LMUPowerPack.Settlement.Finality;
using LMUPowerPack.Settlement.SaveRefresh;
using LMUPowerPack.Tests.Lmu.Availability;
using LMUPowerPack.Tests.Settlement.SaveRefresh;
using LMUPowerPack.Telemetry;
using Xunit;

namespace LMUPowerPack.Tests.Settlement;

public sealed class OfficialSaveLoadTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "opencode", "save-load-tests", Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    [Theory]
    [InlineData(2426641870L, true)]
    [InlineData(9999L, false)]
    public async Task Missed_confirmation_can_recover_from_bound_recording_without_loading_or_awarding(long nativeId, bool accepted)
    {
        var h = await CreateAsync();
        var before = (await h.Careers.LoadAsync(h.Intent.CareerId))!;
        var binding = before.ActiveBinding!;
        var execution = before.ActiveExecution!;
        var observation = before.Finality!.CurrentObservationFor(h.Intent.SessionId)!;
        var time = observation.BaselineCapturedAtUtc.UtcDateTime.AddSeconds(2);
        var recordings = new TelemetryRecordingStore(_root);
        var identity = new TelemetryBinding(h.Intent.CareerId.Value, binding.EventId.Value, binding.AttemptId.Value,
            binding.StageId.Value, h.Intent.SessionId.Value, SessionKind.Race, execution.RunId, nativeId, binding.ContentSha256);
        var json = new JsonObject { ["capturedAtUtc"] = time, ["nativeSession"] = 10,
            ["track"] = execution.Checkpoint!.ExpectedTrackNames[0], ["phase"] = 3, ["sessionStarted"] = true,
            ["inRealtime"] = true, ["player"] = new JsonObject(), ["vehicles"] = new JsonArray(new JsonObject
                { ["isPlayer"] = true, ["vehicleFile"] = execution.Eligibility!.ExpectedVehicleFile }) };
        var frame = JsonSerializer.Deserialize<TelemetryFrame>(json, TelemetryRecordingStore.Json)!;
        using (var recording = recordings.Begin(identity, frame))
        {
            recording.Append(frame);
            recording.Close(true, "Native session ended.");
        }
        h.Http.Calls.Clear();
        var result = await h.Loader.RecoverRecordedLoadAsync(h.Intent.CareerId, h.Intent.AttemptId, recordings);
        Assert.Equal(accepted ? OfficialSaveLoadStatus.Restored : OfficialSaveLoadStatus.Blocked, result.Status);
        var after = (await h.Careers.LoadAsync(h.Intent.CareerId))!;
        Assert.Empty(h.Http.Calls);
        Assert.Empty(after.SafetyLedger);
        if (accepted)
        {
            Assert.Equal(nativeId, after.ActiveExecution!.ResumeLoad!.NativeSessionId);
            Assert.NotNull(after.ActiveExecution.ResumeLoad.IdentityRecordingId);
            Assert.Equal(observation.ObservationId, after.ActiveExecution.ResumeLoad.ObservationId);
            Assert.Equal(h.Intent.AttemptId, after.ActiveBinding!.AttemptId);
            var revision = after.Revision;
            await h.Loader.RecoverRecordedLoadAsync(h.Intent.CareerId, h.Intent.AttemptId, recordings);
            Assert.Equal(revision, (await h.Careers.LoadAsync(h.Intent.CareerId))!.Revision);
        }
        else Assert.Null(after.ActiveExecution!.ResumeLoad);
    }

    [Fact]
    public async Task CentralDisabledDoesNotReadNetworkOrMutate()
    {
        var h = await CreateAsync();
        var service = new OfficialSaveLoadService(h.Careers, h.Runs, h.Coordinator, h.Rest, h.Availability);
        Assert.Equal(OfficialSaveLoadStatus.Blocked, (await service.LoadAsync(h.Intent)).Status);
        Assert.Empty(h.Http.Calls);
        Assert.Empty(h.AvailabilityHttp.Calls);
    }

    [Fact]
    public async Task ExactConfirmedSaveAppliesItsPresetThenLoadsWithoutGeneratingOrChangingCareerOrRun()
    {
        var h = await CreateAsync();
        var files = SnapshotFiles(h);
        var result = await h.Loader.LoadAsync(h.Intent);
        Assert.Equal(OfficialSaveLoadStatus.Submitted, result.Status);
        Assert.Contains("待确认", result.Reason);
        Assert.Equal(new[] { "getEveryLocalSave", "getSaveFileJSONFromFilename", "state", "applyPreset", "loadGame" },
            h.Http.Calls.Select(x => x.Path.Split('/').Last()));
        var read = JsonNode.Parse(h.Http.Calls[1].Body!)!;
        Assert.Equal("api-display-name", read["filename"]!.GetValue<string>());
        var preset = JsonNode.Parse(h.Http.Calls[3].Body!);
        Assert.True(JsonNode.DeepEquals(h.Http.Save["SessionPreset"], preset));
        var load = JsonNode.Parse(h.Http.Calls[4].Body!)!;
        Assert.True(JsonNode.DeepEquals(h.Http.Save, load["save"]));
        Assert.Equal(90, load["patch"]!["aiStrength"]!.GetValue<int>());
        Assert.Null(load["patch"]!["coopGameID"]);
        foreach (var (path, bytes) in files) Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("preset-fail")]
    [InlineData("preset-timeout")]
    [InlineData("load-fail")]
    [InlineData("load-cancel")]
    public async Task FailedOrCancelledMutationIsUncertainAndNeverAutomaticallyReplayed(string failure)
    {
        var h = await CreateAsync();
        h.Http.Failure = failure;
        var result = await h.Loader.LoadAsync(h.Intent);
        Assert.Equal(OfficialSaveLoadStatus.Uncertain, result.Status);
        Assert.Single(h.Http.Calls, x => x.Path.EndsWith("applyPreset"));
        Assert.Equal(failure.StartsWith("preset") ? 0 : 1, h.Http.Calls.Count(x => x.Path.EndsWith("loadGame")));
        var count = h.Http.Calls.Count;
        Assert.True(h.Loader.RequiresRefresh(h.Intent.CareerId, h.Intent.SessionId, h.Intent.RefreshId));
        Assert.Equal(OfficialSaveLoadStatus.Blocked, (await h.Loader.LoadAsync(h.Intent)).Status);
        Assert.Equal(count, h.Http.Calls.Count);
    }

    [Fact]
    public async Task SubmittedLoadRequiresNewSaveRefreshBeforeAnotherConfirmationCanWrite()
    {
        var h = await CreateAsync();
        Assert.Equal(OfficialSaveLoadStatus.Submitted, (await h.Loader.LoadAsync(h.Intent)).Status);
        var count = h.Http.Calls.Count;
        Assert.Equal(OfficialSaveLoadStatus.Blocked, (await h.Loader.LoadAsync(h.Intent)).Status);
        Assert.Equal(count, h.Http.Calls.Count);
        var finality = new OfficialFinalityService(h.Careers, new LmuEvidenceStore(Path.Combine(_root, "unused-evidence")));
        await finality.RefreshSavesAsync(h.Intent.CareerId, h.Intent.AttemptId, Guid.NewGuid(), h.Intent.Revision);
        var snapshot = (await h.Careers.LoadAsync(h.Intent.CareerId))!;
        var intent = h.Intent with { Revision = snapshot.Revision, RefreshId = snapshot.Finality!.Refreshes.Last().RefreshId };
        Assert.False(h.Loader.RequiresRefresh(intent.CareerId, intent.SessionId, intent.RefreshId));
        h.Http.ReturnToMenu();
        Assert.Equal(OfficialSaveLoadStatus.Submitted, (await h.Loader.LoadAsync(intent)).Status);
        Assert.Equal(2, h.Http.Calls.Count(c => c.Path.EndsWith("loadGame")));
    }

    [Theory]
    [InlineData("stale-revision")]
    [InlineData("wrong-attempt")]
    [InlineData("wrong-run")]
    [InlineData("wrong-sha")]
    [InlineData("changed-file")]
    [InlineData("dto-mismatch")]
    [InlineData("wrong-api-path")]
    [InlineData("not-menu")]
    [InlineData("ownership-failed")]
    public async Task UnsafeOrStaleConfirmationNeverAppliesAnything(string failure)
    {
        var h = await CreateAsync();
        var intent = failure switch
        {
            "stale-revision" => h.Intent with { Revision = h.Intent.Revision - 1 },
            "wrong-attempt" => h.Intent with { AttemptId = new("another-attempt") },
            "wrong-run" => h.Intent with { RunId = "another-run" },
            "wrong-sha" => h.Intent with { SaveSha256 = new string('0', 64) },
            _ => h.Intent
        };
        h.Http.Failure = failure;
        if (failure == "changed-file") File.AppendAllText(h.SavePath, "changed");
        if (failure == "ownership-failed") h.AvailabilityHttp.Responses[LmuAvailabilityEndpoints.AvailableVehicles] = new(200, "[]");
        var result = await h.Loader.LoadAsync(intent);
        Assert.Equal(OfficialSaveLoadStatus.Blocked, result.Status);
        Assert.DoesNotContain(h.Http.Calls, x => x.Path.EndsWith("applyPreset") || x.Path.EndsWith("loadGame"));
    }

    [Fact]
    public async Task SharedOperationLeaseBlocksLoadWithoutNetwork()
    {
        var h = await CreateAsync();
        using var lease = new FileStream(Path.Combine(h.RunStore.DirectoryPath, "lmu-operation.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(OfficialSaveLoadStatus.Blocked, (await h.Loader.LoadAsync(h.Intent)).Status);
        Assert.Empty(h.Http.Calls);
    }

    [Fact]
    public async Task NativeLoadConfirmationPersistsIdentityButRejectsWrongLoadedStage()
    {
        var h = await CreateAsync();
        Assert.Equal(OfficialSaveLoadStatus.Submitted, (await h.Loader.LoadAsync(h.Intent)).Status);
        h.Http.Failure = "wrong-loaded-stage";
        Assert.Equal(OfficialSaveLoadStatus.Uncertain,
            (await h.Loader.ConfirmLoadedAsync(h.Intent, timeout: TimeSpan.FromSeconds(1))).Status);
        Assert.Null((await h.Careers.LoadAsync(h.Intent.CareerId))!.ActiveExecution!.ResumeLoad);
        h.Http.Failure = "";
        Assert.Equal(OfficialSaveLoadStatus.Restored,
            (await h.Loader.ConfirmLoadedAsync(h.Intent, timeout: TimeSpan.FromSeconds(1))).Status);
        var restarted = await new OfficialCareerStore(h.Careers.DirectoryPath).LoadAsync(h.Intent.CareerId);
        Assert.Equal(h.Intent.SessionId, restarted!.ActiveExecution!.ResumeLoad!.SessionId);
        Assert.Equal(2426641870L, restarted.ActiveExecution.ResumeLoad.NativeSessionId);
        Assert.Single(h.Http.Calls, c => c.Path.EndsWith("loadGame"));
    }

    [Fact]
    public async Task ALinkedMidSessionSaveCanLoadBeforeAnyResultXmlExists()
    {
        var h = await CreateAsync();
        var before = (await h.Careers.LoadAsync(h.Intent.CareerId))!;
        await h.Careers.MutateAsync(h.Intent.CareerId, before.Revision, (current, _) =>
            (current with { Reviews = [], ActiveExecution = current.ActiveExecution! with
                { Checkpoint = current.ActiveExecution!.Checkpoint! with { Sessions = [], Status = LmuRunStatus.Interrupted } },
                Revision = current.Revision + 1 }, true), default);
        var run = (await h.RunStore.LoadAsync())!;
        await h.RunStore.SaveAsync(run with { Sessions = [], Status = LmuRunStatus.Interrupted });
        var intent = h.Intent with { Revision = before.Revision + 1 };
        Assert.Equal(OfficialSaveLoadStatus.Submitted, (await h.Loader.LoadAsync(intent)).Status);
        Assert.Equal(OfficialSaveLoadStatus.Restored,
            (await h.Loader.ConfirmLoadedAsync(intent, timeout: TimeSpan.FromSeconds(1))).Status);
        Assert.Empty((await h.Careers.LoadAsync(intent.CareerId))!.SafetyLedger);
    }

    [Theory]
    [InlineData("linked")]
    [InlineData("missing")]
    [InlineData("old-failed")]
    public async Task Continue_from_idle_menu_restores_exact_save_in_one_operation_without_new_weekend(string runState)
    {
        var h = await CreateAsync();
        if (runState == "missing") await h.RunStore.ClearAsync();
        if (runState == "old-failed")
            await h.RunStore.SaveAsync((await h.RunStore.LoadAsync())! with { RunId = "old-failed-run", Status = LmuRunStatus.Failed, Sessions = [] });
        var result = await h.ContinueOperations.ContinueWeekendAsync(h.Intent.CareerId, h.Intent.AttemptId);
        var after = (await h.Careers.LoadAsync(h.Intent.CareerId))!;
        Assert.Equal(h.Intent.AttemptId, after.ActiveBinding!.AttemptId);
        Assert.NotNull(after.ActiveExecution!.ResumeLoad);
        Assert.Empty(after.SafetyLedger);
        Assert.Single(h.Http.Calls, c => c.Path.EndsWith("loadGame"));
        Assert.DoesNotContain(h.Http.Calls, c => c.Path.EndsWith("generate") || c.Path.EndsWith("startRace"));
        Assert.Contains("confirmed", result.Message!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Continue_loads_the_same_checkpoint_after_Lmu_moves_it_out_of_backup_saves()
    {
        var h = await CreateAsync(raceStartBackup: true);
        var expectedBytes = await File.ReadAllBytesAsync(h.SavePath);
        var saveRoot = Directory.GetParent(Path.GetDirectoryName(h.SavePath)!)!.FullName;
        var movedPath = Path.Combine(saveRoot, "Race Weekend Saves", "2426641870-AA.json");
        File.Move(h.SavePath, movedPath);
        h.Http.SavePath = movedPath;

        var result = await h.ContinueOperations.ContinueWeekendAsync(h.Intent.CareerId, h.Intent.AttemptId);

        Assert.True(result.WeekendReady, result.Message);
        Assert.Single(h.Http.Calls, call => call.Path.EndsWith("loadGame"));
        Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(movedPath));
        var after = (await h.Careers.LoadAsync(h.Intent.CareerId))!;
        var retained = Assert.Single(after.Finality!.SaveDecisions);
        Assert.Equal(h.SavePath, retained.SavePath);
        Assert.Equal(h.Intent.SaveSha256, after.ActiveExecution!.ResumeLoad!.SaveSha256);
    }

    [Fact]
    public async Task Continue_loads_new_progress_when_the_previously_loaded_checkpoint_is_still_on_disk()
    {
        var h = await CreateAsync();
        var first = await h.ContinueOperations.ContinueWeekendAsync(h.Intent.CareerId, h.Intent.AttemptId);
        Assert.True(first.WeekendReady, first.Message);
        var firstLoad = (await h.Careers.LoadAsync(h.Intent.CareerId))!.ActiveExecution!.ResumeLoad;

        var saveRoot = Directory.GetParent(Path.GetDirectoryName(h.SavePath)!)!.FullName;
        var backup = Path.Combine(saveRoot, "Backup Saves", "2426641870.json");
        h.Http.Save["sessionET"] = h.Http.Save["sessionET"]!.GetValue<double>() + 150;
        var bytes = LmuSaveTestData.Envelope(h.Http.Save.ToJsonString());
        await File.WriteAllBytesAsync(backup, bytes);
        File.SetLastWriteTimeUtc(backup, DateTime.UtcNow);
        h.Http.SavePath = backup;

        var refreshed = await h.ContinueOperations.RefreshSavesAsync(h.Intent.CareerId, Guid.NewGuid());
        Assert.True(refreshed.Workspace.MatchFor(h.Intent.SessionId)!.CanSaveProgress);
        var activeDecision = await h.ContinueOperations.DecideSaveAsync(h.Intent.CareerId, h.Intent.SessionId,
            OfficialSaveDecisionKind.SaveProgress, "Keep newer save", Guid.NewGuid());
        Assert.Contains("Return to LMU's main menu", activeDecision.Message);
        Assert.Equal(firstLoad, (await h.Careers.LoadAsync(h.Intent.CareerId))!.ActiveExecution!.ResumeLoad);

        h.Http.ReturnToMenu();
        var second = await h.ContinueOperations.ContinueWeekendAsync(h.Intent.CareerId, h.Intent.AttemptId);

        Assert.True(second.WeekendReady, second.Message);
        var after = (await h.Careers.LoadAsync(h.Intent.CareerId))!;
        Assert.True(File.Exists(h.SavePath));
        Assert.Equal(2, after.Finality!.SaveDecisions.Length);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
            after.ActiveExecution!.ResumeLoad!.SaveSha256);

        File.Delete(backup);
        h.Http.ReturnToMenu();
        var olderOnly = await h.ContinueOperations.RefreshSavesAsync(h.Intent.CareerId, Guid.NewGuid());
        var match = olderOnly.Workspace.MatchFor(h.Intent.SessionId)!;
        Assert.False(match.CanSaveProgress);
        Assert.False(match.CanConfirmFinalDnf);
        Assert.Contains("Only older retained checkpoints", match.Reason);

        await h.RunStore.ClearAsync();
        var restartedCheck = await h.Runs.ReconcileContinuationAsync(h.Intent.CareerId, h.Intent.AttemptId, default);
        Assert.Equal(h.Intent.RunId, restartedCheck.Run!.RunId);
        Assert.Equal(after.ActiveExecution.ResumeLoad, restartedCheck.Career.ActiveExecution!.ResumeLoad);
    }

    [Fact]
    public async Task Failed_save_preparation_can_be_retried_without_a_consumed_confirmation()
    {
        var h = await CreateAsync();
        h.Http.Failure = "prepare-fail";
        Assert.Equal(OfficialSaveLoadStatus.Uncertain, (await h.Loader.LoadAsync(h.Intent)).Status);
        Assert.False(h.Loader.RequiresRefresh(h.Intent.CareerId, h.Intent.SessionId, h.Intent.RefreshId));
        Assert.DoesNotContain(h.Http.Calls, c => c.Path.EndsWith("loadGame"));
        h.Http.Failure = "";
        Assert.Equal(OfficialSaveLoadStatus.Submitted, (await h.Loader.LoadAsync(h.Intent)).Status);
        Assert.Single(h.Http.Calls, c => c.Path.EndsWith("loadGame"));
    }

    [Fact]
    public async Task Continue_never_reloads_or_replaces_another_loaded_weekend()
    {
        var h = await CreateAsync();
        Assert.Equal(OfficialSaveLoadStatus.Submitted, (await h.Loader.LoadAsync(h.Intent)).Status);
        h.Http.Save["uniqueSessionID"] = 999;
        h.Http.Calls.Clear();
        var result = await h.ContinueOperations.ContinueWeekendAsync(h.Intent.CareerId, h.Intent.AttemptId);
        Assert.Contains("Another LMU weekend", result.Message);
        Assert.DoesNotContain(h.Http.Calls, c => c.Path.EndsWith("applyPreset") || c.Path.EndsWith("loadGame"));
        Assert.Equal(2, h.Http.Calls.Count);
    }

    [Fact]
    public async Task Already_loaded_same_weekend_in_realtime_only_resumes_observation_and_never_writes()
    {
        var h = await CreateAsync();
        Assert.Equal(OfficialSaveLoadStatus.Submitted, (await h.Loader.LoadAsync(h.Intent)).Status);
        h.Http.Navigation = "NAV_REALTIME";
        h.Http.Calls.Clear();

        var state = await CareerContinueLiveState.InspectAsync(new LmuReadOnlyRest(h.Rest), 2426641870L, default);
        Assert.Equal(CareerContinueLocation.CurrentWeekend, state.Location);
        Assert.Contains("already loaded", state.Reason);

        h.Http.Calls.Clear();
        var result = await h.ContinueOperations.ContinueWeekendAsync(h.Intent.CareerId, h.Intent.AttemptId);
        Assert.Contains("observation", result.Message!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, h.Http.Calls.Count);

        h.Http.Loading = true;
        Assert.Equal(CareerContinueLocation.Blocked,
            (await CareerContinueLiveState.InspectAsync(new LmuReadOnlyRest(h.Rest), 2426641870L, default)).Location);
        h.Http.Loading = false;
        h.Http.Save["uniqueSessionID"] = 999;
        Assert.Equal(CareerContinueLocation.Blocked,
            (await CareerContinueLiveState.InspectAsync(new LmuReadOnlyRest(h.Rest), 2426641870L, default)).Location);

        Assert.DoesNotContain(h.Http.Calls, c => c.Path.EndsWith("applyPreset") || c.Path.EndsWith("loadGame")
            || c.Path.EndsWith("generate") || c.Path.EndsWith("startRace"));
    }

    private static Dictionary<string, byte[]> SnapshotFiles(Harness h) =>
        Directory.GetFiles(h.Careers.DirectoryPath, "*.json", SearchOption.AllDirectories)
            .Append(h.RunStore.FilePath).Append(h.SavePath).ToDictionary(x => x, File.ReadAllBytes);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Continue_can_load_a_newer_save_of_the_same_session_after_a_confirmed_load(bool finishNormally)
    {
        var h = await CreateAsync(raceStartBackup: true);
        var first = await h.ContinueOperations.ContinueWeekendAsync(h.Intent.CareerId, h.Intent.AttemptId);
        Assert.Contains("confirmed", first.Message!, StringComparison.OrdinalIgnoreCase);
        var before = (await h.Careers.LoadAsync(h.Intent.CareerId))!;
        var firstLoad = before.ActiveExecution!.ResumeLoad!;
        var finality = new OfficialFinalityService(h.Careers, new LmuEvidenceStore(h.RunStore.DirectoryPath));
        var original = before.ActiveExecution.Checkpoint!.Sessions.Single(s => s.Kind == SessionKind.Race).Evidence!;
        var exit = System.Xml.Linq.XDocument.Load(original.ArchivedPath);
        exit.Root!.Element("RaceResults")!.Element("TimeString")!.Value = firstLoad.LoadWindow.StartedAtUtc.ToLocalTime()
            .ToString("yyyy/MM/dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        await File.WriteAllTextAsync(Path.Combine(before.ActiveExecution.Checkpoint.ResultsRoot!, "first-resume-exit.xml"), exit.ToString());
        var captured = await finality.CaptureResumeEvidenceAsync(h.Intent.CareerId, h.Intent.AttemptId, h.Intent.SessionId,
            Guid.NewGuid(), firstLoad.ObservationId, before.Revision);
        Assert.NotEqual(OfficialFinalityStatus.Blocked, captured.Status);
        var firstBranch = Assert.Single((await h.Careers.LoadAsync(h.Intent.CareerId))!.Finality!.Branches);

        h.Http.ReturnToMenu();
        h.Http.Save["sessionET"] = 223.4125;
        await File.WriteAllBytesAsync(h.SavePath, LmuSaveTestData.Envelope(h.Http.Save.ToJsonString()));
        var savedBytes = await File.ReadAllBytesAsync(h.SavePath);

        var second = await h.ContinueOperations.ContinueWeekendAsync(h.Intent.CareerId, h.Intent.AttemptId);
        Assert.Contains("confirmed", second.Message!, StringComparison.OrdinalIgnoreCase);
        var after = (await h.Careers.LoadAsync(h.Intent.CareerId))!;
        Assert.Equal(h.Intent.AttemptId, after.ActiveBinding!.AttemptId);
        Assert.Equal(firstLoad.NativeSessionId, after.ActiveExecution!.ResumeLoad!.NativeSessionId);
        Assert.NotEqual(firstLoad.SaveSha256, after.ActiveExecution.ResumeLoad.SaveSha256);
        Assert.NotEqual(firstLoad.ObservationId, after.ActiveExecution.ResumeLoad.ObservationId);
        Assert.Equal(2, after.Finality!.SaveDecisions.Length);
        Assert.Equal(2, after.Finality.Observations.Length);
        Assert.Equal(OfficialCareerStore.PayloadFingerprint(firstBranch),
            OfficialCareerStore.PayloadFingerprint(Assert.Single(after.Finality.Branches)));
        Assert.Null(after.Finality.CurrentBranchFor(h.Intent.SessionId));
        Assert.Equal(2, h.Http.Calls.Count(c => c.Path.EndsWith("loadGame")));
        Assert.Equal(savedBytes, await File.ReadAllBytesAsync(h.SavePath));
        Assert.Empty(after.SafetyLedger);
        Assert.Empty(after.Finality.Finalities);
        var staleFinality = await finality.AssessNormalFinalityAsync(h.Intent.CareerId, h.Intent.AttemptId,
            h.Intent.SessionId, Guid.NewGuid(), after.Revision);
        Assert.Equal(OfficialFinalityStatus.Blocked, staleFinality.Status);
        Assert.Contains("captured resume branch", staleFinality.Reason);
        exit.Root!.Element("RaceResults")!.Element("TimeString")!.Value = after.ActiveExecution.ResumeLoad.LoadWindow.StartedAtUtc.ToLocalTime()
            .ToString("yyyy/MM/dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        var race = exit.Root.Element("RaceResults")!.Element("Race")!;
        var driver = race.Element("Driver")!;
        driver.Element("FinishStatus")!.Value = finishNormally ? "Finished Normally" : "DNF";
        driver.Element("Laps")!.Value = "3";
        driver.Add(new System.Xml.Linq.XElement("Lap", new System.Xml.Linq.XAttribute("num", "2"),
            new System.Xml.Linq.XAttribute("et", "100.0"), "1:30.000"));
        driver.Add(new System.Xml.Linq.XElement("Lap", new System.Xml.Linq.XAttribute("num", "3"),
            new System.Xml.Linq.XAttribute("et", "190.0"), "1:30.000"));
        await File.WriteAllTextAsync(Path.Combine(after.ActiveExecution.Checkpoint!.ResultsRoot!, "second-resume-finish.xml"), exit.ToString());
        var finished = await finality.CaptureResumeEvidenceAsync(h.Intent.CareerId, h.Intent.AttemptId, h.Intent.SessionId,
            Guid.NewGuid(), after.ActiveExecution.ResumeLoad.ObservationId, after.Revision);
        Assert.NotEqual(OfficialFinalityStatus.Blocked, finished.Status);
        var completed = (await h.Careers.LoadAsync(h.Intent.CareerId))!;
        Assert.Equal(2, completed.Finality!.Branches.Length);
        Assert.Equal(firstBranch.Evidence.Length + 1, completed.Finality.CurrentBranchFor(h.Intent.SessionId)!.Evidence.Length);
        if (!finishNormally)
        {
            var endedBranch = completed.Finality.CurrentBranchFor(h.Intent.SessionId)!;
            h.Http.ReturnToMenu();
            var retry = await h.ContinueOperations.ContinueWeekendAsync(h.Intent.CareerId, h.Intent.AttemptId);
            Assert.Contains("confirmed", retry.Message!, StringComparison.OrdinalIgnoreCase);
            var reloaded = (await h.Careers.LoadAsync(h.Intent.CareerId))!;
            Assert.Equal(3, h.Http.Calls.Count(c => c.Path.EndsWith("loadGame")));
            Assert.Equal(2, reloaded.Finality!.SaveDecisions.Length);
            Assert.Equal(3, reloaded.Finality.Observations.Length);
            Assert.Equal(2, reloaded.Finality.Branches.Length);
            Assert.Null(reloaded.Finality.CurrentBranchFor(h.Intent.SessionId));
            Assert.Equal(after.ActiveExecution.ResumeLoad.SaveSha256, reloaded.ActiveExecution!.ResumeLoad!.SaveSha256);
            Assert.Equal(savedBytes, await File.ReadAllBytesAsync(h.SavePath));
            Assert.Empty(reloaded.Finality.Finalities);
            Assert.Empty(reloaded.SafetyLedger);
            driver.Element("FinishStatus")!.Value = "Finished Normally";
            exit.Root.Element("RaceResults")!.Element("TimeString")!.Value = reloaded.ActiveExecution.ResumeLoad.LoadWindow.StartedAtUtc.ToLocalTime()
                .ToString("yyyy/MM/dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            await File.WriteAllTextAsync(Path.Combine(reloaded.ActiveExecution.Checkpoint!.ResultsRoot!, "retry-resume-finish.xml"), exit.ToString());
            var retryFinished = await finality.CaptureResumeEvidenceAsync(h.Intent.CareerId, h.Intent.AttemptId, h.Intent.SessionId,
                Guid.NewGuid(), reloaded.ActiveExecution.ResumeLoad.ObservationId, reloaded.Revision);
            Assert.NotEqual(OfficialFinalityStatus.Blocked, retryFinished.Status);
            completed = (await h.Careers.LoadAsync(h.Intent.CareerId))!;
            Assert.Equal(3, completed.Finality!.Branches.Length);
            Assert.Equal(endedBranch.Evidence.Length, completed.Finality.CurrentBranchFor(h.Intent.SessionId)!.Evidence.Length);
        }
        var assessed = await finality.AssessNormalFinalityAsync(h.Intent.CareerId, h.Intent.AttemptId,
            h.Intent.SessionId, Guid.NewGuid(), completed.Revision);
        Assert.NotEqual(OfficialFinalityStatus.Blocked, assessed.Status);
        Assert.Empty((await h.Careers.LoadAsync(h.Intent.CareerId))!.SafetyLedger);
        Assert.DoesNotContain(h.Http.Calls, c => c.Path.EndsWith("generate") || c.Path.EndsWith("startRace"));
    }

    [Fact]
    public async Task Before_race_backup_is_loaded_in_place_with_zero_elapsed_time()
    {
        var h = await CreateAsync(raceStartBackup: true);
        var bytes = await File.ReadAllBytesAsync(h.SavePath);
        var result = await h.ContinueOperations.ContinueWeekendAsync(h.Intent.CareerId, h.Intent.AttemptId);
        Assert.Contains("confirmed", result.Message!, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull((await h.Careers.LoadAsync(h.Intent.CareerId))!.ActiveExecution!.ResumeLoad);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(h.SavePath));
        Assert.Empty(Directory.GetFiles(Path.Combine(Path.GetDirectoryName(h.SavePath)!, "..", "Race Weekend Saves")));
        var read = Assert.Single(h.Http.Calls, c => c.Path.EndsWith("getSaveFileJSONFromFilename"));
        Assert.Equal("BACKUP", JsonNode.Parse(read.Body!)!["category"]!.GetValue<string>());
    }

    [Fact]
    public async Task Parked_saved_weekend_allows_practice_only_while_LMU_is_idle_and_keeps_binding()
    {
        var h = await CreateAsync(raceStartBackup: true);
        var before = await File.ReadAllBytesAsync(h.Careers.SnapshotPath(h.Intent.CareerId));
        var live = new LmuReadOnlyRest(h.Rest);
        Assert.Null(await PracticeSessionGuards.CheckFormalActiveAsync(h.RunStore, h.Careers, live: live));
        Assert.Equal(OfficialSaveLoadStatus.Submitted, (await h.Loader.LoadAsync(h.Intent)).Status);
        Assert.Contains("main menu", await PracticeSessionGuards.CheckFormalActiveAsync(h.RunStore, h.Careers, live: live));
        Assert.Equal(before, await File.ReadAllBytesAsync(h.Careers.SnapshotPath(h.Intent.CareerId)));
    }

    private async Task<Harness> CreateAsync(bool raceStartBackup = false)
    {
        var fixture = new OfficialFixtureRuntime(_root) { NativeSessionId = 2426641870L };
        fixture.EnsureScaffolding();
        var settings = new LmuSettingsStore(fixture.RuntimeDirectory);
        await settings.SaveAsync(LmuSettings.Default(LmuSettingsStore.CurrentSchemaVersion) with { InstallDirectory = fixture.InstallDirectory });
        var runStore = new LmuRunStore(fixture.RuntimeDirectory);
        var evidence = new LmuEvidenceStore(fixture.RuntimeDirectory);
        var careers = new OfficialCareerStore(fixture.CareerDirectory);
        var coordinator = new LmuAutomationCoordinator(fixture, new OfficialFixtureRuntime.Launcher(), settings,
            runStore, evidence, null, null, null, TimeSpan.FromMilliseconds(100));
        var runs = new OfficialRunService(careers, coordinator, runStore);
        var source = new IntegrationFixtureContentSource(SyntheticFixture.BuildCatalog());
        var entry = new OfficialEntryService(careers, source.Resolve().Catalog);
        var finality = new OfficialFinalityService(careers, evidence);
        var ui = new OfficialUiOperations(careers, entry, runs, finality, source, fixture);
        var workspace = await ui.CreateCareerAsync();
        var careerId = workspace.Workspace.SelectedCareerId!.Value;
        await ui.BeginAttemptAsync(careerId, SyntheticFixture.Rookie, [SessionKind.Race]);
        await ui.StartEligibleAsync(careerId, false);
        await fixture.WriteMidSessionSaveAsync();
        string? raceStartPath = null;
        if (raceStartBackup)
        {
            var mid = Directory.GetFiles(Path.Combine(fixture.SaveRoot, "Race Weekend Saves")).Single();
            var start = JsonNode.Parse(LmuSaveReader.Read(await File.ReadAllBytesAsync(mid)).InnerJson!)!;
            start["sessionET"] = 0;
            raceStartPath = Path.Combine(fixture.SaveRoot, "Backup Saves", "race-start.json");
            Directory.CreateDirectory(Path.GetDirectoryName(raceStartPath)!);
            await File.WriteAllBytesAsync(raceStartPath, LMUPowerPack.Tests.Settlement.SaveRefresh.LmuSaveTestData.Envelope(start.ToJsonString()));
            File.Delete(mid);
        }
        workspace = await ui.RefreshSavesAsync(careerId, Guid.NewGuid());
        var sessionId = workspace.Workspace.Binding!.Sessions.Single().SessionId;
        workspace = await ui.DecideSaveAsync(careerId, sessionId, OfficialSaveDecisionKind.SaveProgress, "pause", Guid.NewGuid());
        workspace = await ui.BeginObservationAsync(careerId, sessionId, Guid.NewGuid());
        var current = workspace.Workspace;
        var savePath = raceStartPath ?? Directory.GetFiles(Path.Combine(fixture.SaveRoot, "Race Weekend Saves")).Single();
        var saveJson = LmuSaveReader.Read(await File.ReadAllBytesAsync(savePath)).InnerJson!;
        var handler = new SaveHttp(savePath, JsonNode.Parse(saveJson)!.AsObject());
        var rest = new LmuRestClient(new HttpClient(handler) { BaseAddress = new Uri("http://offline.invalid") });
        var content = TestEventContent.Content with
        {
            Definition = source.Resolve().Catalog.TryGet(SyntheticFixture.Rookie)!,
            Execution = TestEventContent.Execution with { Season = "fixture-season", TrackAssetId = "fixture-track", CarAssetId = "fixture-car" }
        };
        var http = new ScriptedAvailabilityHttp(new()
        {
            [LmuAvailabilityEndpoints.CurrentSeason] = new(200, "\"fixture-season\""),
            [LmuAvailabilityEndpoints.TracksInSeries] = new(200, "[{\"id\":\"fixture-track\",\"isOwned\":true}]"),
            [LmuAvailabilityEndpoints.AvailableVehicles] = new(200, "[{\"id\":\"fixture-car\",\"isOwned\":true}]")
        });
        var availability = new LmuAvailabilityService(http);
        var loader = new OfficialSaveLoadService(careers, runs, coordinator, rest, availability,
            CareerCapabilities.IsolatedTest, new SaveUi(rest, handler));
        var intent = new OfficialSaveLoadIntent(careerId, current.Binding!.AttemptId, sessionId, current.RunId!, current.Revision,
            current.LastRefresh!.RefreshId, current.MatchFor(sessionId)!.MatchedSha256!);
        var continuation = new OfficialUiOperations(careers, entry, runs, finality, source, fixture,
            loader, live: new LmuReadOnlyRest(rest));
        return new(careers, runs, coordinator, runStore, rest, availability, content, http, handler, loader, intent, savePath, continuation);
    }

    private sealed record Harness(OfficialCareerStore Careers, OfficialRunService Runs, LmuAutomationCoordinator Coordinator,
        LmuRunStore RunStore, LmuRestClient Rest, LmuAvailabilityService Availability, EventContent Content,
        ScriptedAvailabilityHttp AvailabilityHttp, SaveHttp Http, OfficialSaveLoadService Loader, OfficialSaveLoadIntent Intent,
        string SavePath, OfficialUiOperations ContinueOperations);

    // Simulates the official page handlers, not an App fallback. No actual window/input is used.
    private sealed class SaveUi(LmuRestClient rest, SaveHttp http) : LMUPowerPack.Lmu.OfficialUi.ILmuOfficialUiHandoff
    {
        private readonly LMUPowerPack.Lmu.OfficialUi.LmuWindowSource source = new(42, 42, "test.exe", "fixture");
        public Task<LMUPowerPack.Lmu.OfficialUi.LmuOfficialUiPreparation> PrepareWeekendAsync(
            LMUPowerPack.Lmu.OfficialUi.LmuOfficialWeekendTarget target, Func<CancellationToken, Task> configure, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<LMUPowerPack.Lmu.OfficialUi.LmuOfficialUiPreparation> PrepareSaveAsync(
            LMUPowerPack.Lmu.OfficialUi.LmuOfficialSaveTarget target, CancellationToken ct = default) =>
            http.Failure == "prepare-fail" ? throw new IOException("Save preparation failed before loading.")
            : Task.FromResult(new LMUPowerPack.Lmu.OfficialUi.LmuOfficialUiPreparation(Guid.NewGuid(),
                LMUPowerPack.Lmu.OfficialUi.LmuOfficialUiPage.SavePreview, source, DateTimeOffset.UtcNow));
        public async Task<LMUPowerPack.Lmu.OfficialUi.LmuOfficialUiLoadReceipt> BeginLoadAsync(
            LMUPowerPack.Lmu.OfficialUi.LmuOfficialUiPreparation preparation, CancellationToken ct = default)
        {
            var applied = await rest.PostJsonAsync("/rest/sessions/SessionPresets/applyPreset", http.Save["SessionPreset"]!.DeepClone(), ct);
            if (!applied.IsSuccess) throw new IOException("Official preview preset application failed.");
            var started = DateTime.UtcNow;
            var response = await rest.PostJsonAsync("/rest/sessions/SaveLoad/loadGame", new JsonObject
                { ["save"] = http.Save.DeepClone(), ["patch"] = new JsonObject
                    { ["aiStrength"] = http.Save["playerVehicle"]?["drivers"]?[0]?["selectedAIStrength"]?.DeepClone() } }, ct);
            if (!response.IsSuccess) throw new IOException("Official preview loading failed.");
            return new(Guid.NewGuid(), source, started, "Continue Race");
        }
        public async Task<LMUPowerPack.Lmu.OfficialUi.LmuOfficialUiMonitorProof> WaitForMonitorAsync(
            LMUPowerPack.Lmu.OfficialUi.LmuOfficialUiLoadReceipt receipt, CancellationToken ct = default)
        {
            await rest.GetAsync("/navigation/state", ct);
            var native = await rest.GetAsync("/rest/sessions/SaveLoad/getSaveJSON", ct);
            return new(source, new string('a', 64), DateTime.UtcNow,
                new(receipt.StartedAtUtc, DateTime.UtcNow), native.Json()!.AsObject());
        }
    }

    private sealed class SaveHttp(string path, JsonObject save) : HttpMessageHandler
    {
        private bool loaded;
        internal void ReturnToMenu() => loaded = false;
        internal JsonObject Save => save;
        internal string SavePath { get; set; } = path;
        internal string? Navigation { get; set; }
        internal bool Loading { get; set; }
        internal string Failure { get; set; } = "";
        internal List<(string Path, string? Body)> Calls { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var endpoint = request.RequestUri!.AbsolutePath;
            Calls.Add((endpoint, request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));
            var body = "";
            var status = HttpStatusCode.OK;
            if (endpoint.EndsWith("getEveryLocalSave")) body = new JsonObject
            {
                [Path.GetFileName(Path.GetDirectoryName(SavePath)) == "Backup Saves" ? "BACKUP" : "RACE_WEEKEND"] =
                    new JsonArray(new JsonObject { ["name"] = "api-display-name", ["fullpath"] = Failure == "wrong-api-path" ? SavePath + ".other" : SavePath })
            }.ToJsonString();
            else if (endpoint.EndsWith("getSaveFileJSONFromFilename"))
            { var dto = save.DeepClone(); if (Failure == "dto-mismatch") dto["sessionET"] = 999; body = dto.ToJsonString(); }
            else if (endpoint.EndsWith("state")) body = new JsonObject
            {
                ["state"] = new JsonObject
                {
                    ["navigationState"] = Navigation ?? (loaded || Failure == "not-menu" ? "NAV_EVENT" : "NAV_MAIN_MENU"),
                    ["gameState"] = loaded ? "GSTATE_DYN" : "GSTATE_SETUP"
                },
                ["loadingStatus"] = new JsonObject { ["loading"] = Loading }
            }.ToJsonString();
            else if (endpoint.EndsWith("getSaveJSON"))
            { var dto = save.DeepClone(); if (Failure == "wrong-loaded-stage") dto["currentSession"] = 1; body = dto.ToJsonString(); }
            else if (endpoint.EndsWith("applyPreset"))
            { if (Failure == "preset-fail") status = HttpStatusCode.BadRequest; if (Failure == "preset-timeout") throw new HttpRequestException("timeout"); }
            else if (endpoint.EndsWith("loadGame"))
            { if (Failure == "load-fail") status = HttpStatusCode.BadRequest; if (Failure == "load-cancel") throw new OperationCanceledException("cancel after possible mutation"); loaded = status == HttpStatusCode.OK; }
            else throw new InvalidOperationException("Unexpected endpoint: " + endpoint);
            return new(status) { Content = new StringContent(body) };
        }
    }
}
