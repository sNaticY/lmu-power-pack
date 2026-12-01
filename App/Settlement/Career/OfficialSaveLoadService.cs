using System.Security.Cryptography;
using System.Text.Json.Nodes;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Lmu.Availability;
using LMUPowerPack.Lmu.OfficialUi;
using LMUPowerPack.Lmu.NativeContext;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.Settlement.Finality;
using LMUPowerPack.Settlement.SaveRefresh;

namespace LMUPowerPack.Settlement.Career;

public sealed record OfficialSaveLoadIntent(CareerId CareerId, AttemptId AttemptId, SessionId SessionId,
    string RunId, long Revision, string RefreshId, string SaveSha256);
public enum OfficialSaveLoadStatus { Blocked, Submitted, Uncertain, Restored }
public sealed record OfficialSaveLoadResult(OfficialSaveLoadStatus Status, string Reason);

/// <summary>Exact existing-save loading through the REST/context handoff. Never generates a weekend
/// or starts driving. A submitted request is not restored proof; confirmation requires the loaded monitor.</summary>
public sealed partial class OfficialSaveLoadService
{
    private readonly OfficialCareerStore _careers;
    private readonly OfficialRunService _runs;
    private readonly LmuAutomationCoordinator _coordinator;
    private readonly LmuRestClient _rest;
    private readonly ILmuAvailabilityVerifier _availability;
    private readonly CareerCapabilities _capabilities;
    private readonly ILmuOfficialUiHandoff? _officialUi;
    // A possibly applied mutation consumes this confirmation even when the HTTP reply is lost.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(CareerId, SessionId, string), byte> _usedRefreshes = new();
    public bool IsEnabled => _capabilities.DispatchEnabled;
    public bool RequiresRefresh(CareerId career, SessionId session, string refreshId) =>
        _usedRefreshes.ContainsKey((career, session, refreshId));

    public OfficialSaveLoadService(OfficialCareerStore careers, OfficialRunService runs,
        LmuAutomationCoordinator coordinator, LmuRestClient rest, ILmuAvailabilityVerifier availability)
        : this(careers, runs, coordinator, rest, availability, CareerCapabilities.Current) { }

    internal OfficialSaveLoadService(OfficialCareerStore careers, OfficialRunService runs,
        LmuAutomationCoordinator coordinator, LmuRestClient rest, ILmuAvailabilityVerifier availability,
        CareerCapabilities capabilities, ILmuOfficialUiHandoff? officialUi = null)
    {
        _careers = careers; _runs = runs; _coordinator = coordinator; _rest = rest;
        _availability = availability; _capabilities = capabilities;
        _officialUi = officialUi;
    }

    public async Task<OfficialSaveLoadResult> LoadAsync(OfficialSaveLoadIntent intent, CancellationToken ct = default)
    {
        if (!IsEnabled) return Blocked("Saved-race loading is disabled by the central dispatch capability.");
        try { return await _coordinator.WithOperationLeaseAsync(token => LoadUnderLeaseAsync(intent, token), ct).ConfigureAwait(false); }
        catch (LmuAutomationPreAdmissionException ex) { return Blocked(ex.Message); }
    }

    private async Task<OfficialSaveLoadResult> LoadUnderLeaseAsync(OfficialSaveLoadIntent intent, CancellationToken ct)
    {
        if (_officialUi is null) return Blocked("REST/game-context loading service is not configured. Nothing was loaded.");
        if (RequiresRefresh(intent.CareerId, intent.SessionId, intent.RefreshId))
            return Blocked("A load was already attempted for this confirmation. Inspect LMU, refresh the save list and confirm again.");
        await _runs.RestoreMissingRunCopyUnderLeaseAsync(intent.CareerId, intent.AttemptId, ct).ConfigureAwait(false);
        var reconciled = await _runs.ReconcileSnapshotAsync(intent.CareerId, ct).ConfigureAwait(false);
        var snapshot = reconciled.Career;
        if (snapshot.SyntheticFixture || snapshot.Revision != intent.Revision
            || snapshot.ActiveBinding is not { } binding || binding.AttemptId != intent.AttemptId
            || !binding.Sessions.Any(s => s.SessionId == intent.SessionId)
            || snapshot.ActiveExecution is not { Eligibility: { } eligibility } execution
            || execution.AttemptId != intent.AttemptId || execution.RunId != intent.RunId
            || reconciled.Reconciliation.Status != OfficialReconciliationStatus.LinkedRunAvailable
            || reconciled.Run is not { } run || run.RunId != intent.RunId)
            return Blocked("The confirmed career/attempt/run identity changed or is not exactly linked. Refresh first.");
        if (execution.NativeSessionId is not > 0)
            return Blocked("This attempt has no persisted LMU uniqueSessionID; an existing save cannot supply its identity.");
        if (snapshot.Verified?.CompletedAttempts.Any(x => x.AttemptId == intent.AttemptId
                && x.StageId == binding.StageId) == true
            || snapshot.Verified?.Receipts.Any(x => x.AttemptId == intent.AttemptId && x.SessionId == intent.SessionId) == true
            || snapshot.Verified?.QualifyingEnds.Any(x => x.AttemptId == intent.AttemptId && x.SessionId == intent.SessionId) == true
            || snapshot.Finality?.Finalities.Any(x => x.SessionId == intent.SessionId) == true
            || snapshot.Finality?.CurrentBranchFor(intent.SessionId) is not null
            || snapshot.Finality?.CurrentObservationFor(intent.SessionId) is null
            || run.IsActive
            || snapshot.Finality?.SaveDecisions.LastOrDefault(x => x.SessionId == intent.SessionId)?.Decision != OfficialSaveDecisionKind.SaveProgress)
            return Blocked("Loading requires the active session's SaveProgress decision and no terminal decision.");
        var refresh = snapshot.Finality!.Refreshes.LastOrDefault();
        if (snapshot.Finality.SaveDecisions.LastOrDefault(x => x.SessionId == intent.SessionId)?.SaveSha256 != intent.SaveSha256)
            return Blocked("The selected save differs from the retained progress checkpoint; do not load a different snapshot as that checkpoint.");
        var match = refresh?.Matches.SingleOrDefault(x => x.SessionId == intent.SessionId);
        if (refresh?.RefreshId != intent.RefreshId || match?.CanSaveProgress != true
            || match.MatchedSha256 != intent.SaveSha256)
            return Blocked("The confirmed save is no longer the latest unique candidate. Refresh first.");
        if (run.Request.Season != execution.Setup.Season || run.Request.TrackAssetId != execution.Setup.TrackAssetId
            || run.Request.CarAssetId != execution.Setup.CarAssetId)
            return Blocked("The bound run does not match the reviewed event's exact LMU assets.");

        var scan = LmuSaveScanner.Scan(eligibility.SaveRoot);
        if (!scan.IsComplete || scan.SetDigest != refresh!.SetDigest) return Blocked("The save set changed; refresh and confirm again.");
        var currentMatch = OfficialFinalityService.BuildMatches(binding, execution, scan, snapshot.Finality)
            .Single(x => x.SessionId == intent.SessionId);
        if (!currentMatch.CanSaveProgress || currentMatch.MatchedSha256 != intent.SaveSha256
            || currentMatch.MatchFingerprint != match.MatchFingerprint)
            return Blocked("The save no longer uniquely matches the frozen attempt.");
        // LMU can move the same bytes between its save directories. The decision retains
        // the checkpoint hash, while the fresh unique match identifies its current file.
        var entry = scan.Entries.SingleOrDefault(x => x.Sha256 == intent.SaveSha256
            && LmuSaveFingerprints.Entry(x) == currentMatch.MatchFingerprint);
        if (entry is null) return Blocked("The exact matched race-weekend file is missing.");
        var bytes = new PhysicalLmuSaveFileSystem().ReadAllBytes(entry.AbsolutePath, LmuSaveReader.MaxInputBytes);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != intent.SaveSha256) return Blocked("The confirmed file changed while reading.");
        var local = LmuSaveReader.Read(bytes);
        if (!local.IsUsable || local.InnerJson is null) return Blocked("The confirmed save cannot be decoded safely.");
        if (LmuSaveMatcher.KindForNativeStage(local.Save?.CurrentSession)
            != binding.Sessions.Single(s => s.SessionId == intent.SessionId).Kind)
            return Blocked("The native save is for a different or unrecognised session stage.");

        // Names are display/API identities, NOT disk basenames (e.g. as -> 318054640-as.json).
        var list = await _rest.PostEmptyAsync("/rest/sessions/SaveLoad/getEveryLocalSave", ct).ConfigureAwait(false);
        var category = entry.Category == LmuSaveCategory.Backup ? "BACKUP" : "RACE_WEEKEND";
        if (!list.IsSuccess || list.Json()?[category] is not JsonArray candidates)
            return Blocked("LMU did not return a complete race-weekend save list.");
        var exact = candidates.OfType<JsonObject>().Where(x => x["fullpath"]?.GetValue<string>() is { } path
            && Path.IsPathFullyQualified(path) && string.Equals(Path.GetFullPath(path), entry.AbsolutePath, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (exact.Length != 1 || exact[0]["name"]?.GetValue<string>() is not { Length: > 0 } name)
            return Blocked("LMU's list does not identify the exact confirmed file uniquely.");
        var read = await _rest.PostJsonAsync("/rest/sessions/SaveLoad/getSaveFileJSONFromFilename",
            new JsonObject { ["filename"] = name, ["category"] = category }, ct).ConfigureAwait(false);
        if (!read.IsSuccess || read.Json() is not JsonObject save || !JsonNode.DeepEquals(save, JsonNode.Parse(local.InnerJson)))
            return Blocked("LMU's returned save differs from the confirmed local file; nothing was applied.");
        if (execution.NativeSessionId is { } nativeId && local.Save?.UniqueSessionId != nativeId)
            return Blocked("The save belongs to a different or unknown LMU uniqueSessionID; nothing was applied.");
        if (save["SessionPreset"] is not JsonObject preset || save["coopGameID"]?.GetValue<string>() != ""
            || (save["coop"] is not null && save["coop"]!.GetValue<bool>())
            || save["playerVehicle"]?["drivers"]?[0]?["selectedAIStrength"]?.GetValue<double>() is not { } ai
             || !double.IsFinite(ai) || ai < 0 || ai > 120)
             return Blocked("Only an explicit single-player save with its own AI strength can be loaded.");
        if (Math.Abs(ai - execution.Setup.AiDifficulty) >= 0.5)
            return Blocked("The saved AI differs from this attempt's frozen AI. Loading cannot override formal difficulty.");

        var nav = await _rest.GetAsync("/navigation/state", ct).ConfigureAwait(false);
        var state = nav.Json();
        if (!nav.IsSuccess || state?["state"]?["navigationState"]?.GetValue<string>() != "NAV_MAIN_MENU"
            || state?["state"]?["gameState"]?.GetValue<string>() != "GSTATE_SETUP"
            || state?["loadingStatus"]?["loading"]?.GetValue<bool>() != false)
            return Blocked("LMU must explicitly be idle in the main menu before loading.");
        var seasonBlock = await _coordinator.PrepareSeasonUnderLeaseAsync(execution.Setup.Season, ct).ConfigureAwait(false);
        if (seasonBlock is not null) return Blocked(seasonBlock);
        var request = new LmuAvailabilityRequest(Guid.NewGuid(), run.Request.Season, run.Request.TrackAssetId, run.Request.CarAssetId);
        var proof = await _availability.VerifyPreDispatchAsync(request, ct).ConfigureAwait(false);
        if (!proof.IsVerified || proof.Request != request || proof.Purpose != LmuAvailabilityPurpose.PreDispatchRecheck
            || !proof.IsUsableAt(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(2)))
            return Blocked("Fresh LIVE ownership of the exact event assets was not verified.");
        // Re-read after the HTTP preflight. No broadening of a stale UI confirmation.
        var latest = await _careers.LoadAsync(intent.CareerId, ct).ConfigureAwait(false);
        if (latest?.Revision != intent.Revision || LmuSaveScanner.Scan(eligibility.SaveRoot).SetDigest != scan.SetDigest)
            return Blocked("Career or saves changed during preflight; refresh and confirm again.");
        ct.ThrowIfCancellationRequested();
        LmuOfficialUiPreparation? preparation = null;
        try
        {
            var savedAt = exact[0]["age"]?.GetValue<long>() is { } age
                ? DateTimeOffset.FromUnixTimeSeconds(age) : (DateTimeOffset?)null;
            var displayName = exact[0]["displayName"]?.GetValue<string>() ?? name;
            if (category == "BACKUP")
            {
                var ordered = candidates.OfType<JsonObject>().OrderByDescending(x => x["age"]?.GetValue<long>() ?? 0).ToArray();
                displayName = $"Backup Save #{Array.IndexOf(ordered, exact[0]) + 1}";
            }
            preparation = await _officialUi.PrepareSaveAsync(new(name, category, displayName,
                entry.AbsolutePath, intent.SaveSha256, execution.NativeSessionId.Value,
                binding.Sessions.Single(s => s.SessionId == intent.SessionId).Kind,
                execution.Setup.TrackAssetId, execution.Setup.CarAssetId, savedAt), ct).ConfigureAwait(false);
            var afterPreset = await _careers.LoadAsync(intent.CareerId, ct).ConfigureAwait(false);
            if (afterPreset?.Revision != intent.Revision || LmuSaveScanner.Scan(eligibility.SaveRoot).SetDigest != scan.SetDigest)
            {
                if (_officialUi is LmuRestLoadingHandoff restLoading)
                    await restLoading.AbortPreparationAsync(preparation).ConfigureAwait(false);
                return Uncertain("Career or saves changed after preset application; no load was sent. Inspect LMU and refresh.");
            }
            _usedRefreshes.TryAdd((intent.CareerId, intent.SessionId, intent.RefreshId), 0);
            var receipt = await _officialUi.BeginLoadAsync(preparation, ct).ConfigureAwait(false);
            _loadReceipts[(intent.CareerId, intent.SessionId, intent.RefreshId)] = receipt;
            return new(OfficialSaveLoadStatus.Submitted, "官方读档已启动，监控／车库状态待确认；开始驾驶由玩家点击。");
        }
        catch (Exception ex)
        {
            var detail = ex.Message;
            if (_officialUi is LmuRestLoadingHandoff restLoading && preparation is not null)
            {
                try { await restLoading.AbortPreparationAsync(preparation).ConfigureAwait(false); }
                catch (Exception cleanup) { detail += " Prepared context restoration: " + cleanup.Message; }
            }
            return Uncertain("Loading was interrupted after a possible game mutation. Inspect LMU before retrying. " + detail);
        }
    }

    /// <summary>Read back the actual load before associating new XML with the same native weekend.
    /// Called only after this process submitted the explicitly confirmed load; never retries it.</summary>
    public async Task<OfficialSaveLoadResult> ConfirmLoadedAsync(OfficialSaveLoadIntent intent,
        CancellationToken ct = default, TimeSpan? timeout = null)
    {
        if (!IsEnabled || !RequiresRefresh(intent.CareerId, intent.SessionId, intent.RefreshId))
            return Blocked("No submitted load exists for this confirmation.");
        try
        {
            return await _coordinator.WithOperationLeaseAsync(async token =>
            {
                var current = await _careers.LoadAsync(intent.CareerId, token).ConfigureAwait(false);
                if (current?.ActiveBinding?.AttemptId != intent.AttemptId
                    || current.ActiveExecution is not { NativeSessionId: > 0 } execution
                    || execution.RunId != intent.RunId || current.Revision != intent.Revision)
                    return Blocked("The bound attempt changed after submitting the load.");
                var session = current.ActiveBinding.Sessions.Single(s => s.SessionId == intent.SessionId);
                var observation = current.Finality?.CurrentObservationFor(intent.SessionId);
                if (observation is null) return Blocked("The pre-load observation baseline is missing.");
                var receipt = _loadReceipts.GetValueOrDefault((intent.CareerId, intent.SessionId, intent.RefreshId));
                if (receipt is null || _officialUi is null) return Blocked("The submitted load has no official UI receipt.");
                using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
                waiting.CancelAfter(timeout ?? TimeSpan.FromMinutes(15));
                var monitor = await _officialUi.WaitForMonitorAsync(receipt, waiting.Token).ConfigureAwait(false);
                var saved = monitor.NativeSave;
                if ((monitor.ContextReceipt is null && string.IsNullOrWhiteSpace(monitor.FrameSha256)) || monitor.Source != receipt.Source
                    || saved["uniqueSessionID"]?.GetValue<long>() != execution.NativeSessionId
                    || LmuSaveMatcher.KindForNativeStage(saved["currentSession"]?.GetValue<int>()) != session.Kind)
                    return Uncertain("LMU loaded a different or unrecognised native weekend/session. Monitoring was not started.");
                var confirmed = new OfficialConfirmedSaveLoad(intent.SessionId, intent.SaveSha256,
                    observation.ObservationId, execution.NativeSessionId.Value, monitor.LoadWindow);
                confirmed = confirmed with { Fingerprint = OfficialCareerStore.PayloadFingerprint(confirmed) };
                await _careers.MutateAsync(intent.CareerId, intent.Revision, (snapshot, _) =>
                    (snapshot with { ActiveExecution = execution with { ResumeLoad = confirmed },
                        Revision = checked(snapshot.Revision + 1) }, true), token).ConfigureAwait(false);
                return new OfficialSaveLoadResult(OfficialSaveLoadStatus.Restored,
                    monitor.PlayerAlreadyDriving
                        ? "Saved weekend identity confirmed in LMU. The player is already driving; continuing result observation."
                        : "Saved weekend and session confirmed in LMU. Continuing result observation; click Drive yourself.");
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return Uncertain("Official loading did not reach a verified monitor in time. Inspect LMU; no automatic reload or driving action."); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { return Uncertain("Load confirmation failed; inspect LMU before retrying. " + ex.Message); }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<(CareerId, SessionId, string), LmuOfficialUiLoadReceipt> _loadReceipts = new();

    private static OfficialSaveLoadResult Blocked(string reason) => new(OfficialSaveLoadStatus.Blocked, reason);
    private static OfficialSaveLoadResult Uncertain(string reason) => new(OfficialSaveLoadStatus.Uncertain, reason);
}
