// Ported from ace-career (commit 2bb5209):
//   src\AceCareer.Adapters\Racing\Lmu\LmuSimulatorBridge.cs
// Contract DTOs become local Lmu* types; SessionKind is LMUPowerPack.Domain.SessionKind; the old
// Simulator enum is replaced by SimulatorId; AwaitSessionResultAsync now returns an LmuEvidenceFile
// provenance record. No licence file in source; reuse authorised.

using System.Security.Cryptography;
using System.Text.Json.Nodes;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu.OfficialUi;
using LMUPowerPack.Lmu.NativeContext;

namespace LMUPowerPack.Lmu;

/// <summary>
/// Configures and loads Le Mans Ultimate through its local REST API, with fixed in-game
/// Coherent context initialization. Stops at the monitor; only the player starts driving.
/// <para>
/// <b>The step order is the game's own and must not be rearranged.</b> The season goes first: it
/// is a single global string that decides which cars exist, which entry list the grid is drawn
/// from, and which event id a venue takes, so every id chosen before it is set belongs to
/// whatever season the game happened to be left in.
/// </para>
/// <para>
/// Production reproduces the official Start handler through REST and a build-pinned context
/// bridge. It generates once, persists that response's native identity before loadGame, and
/// confirms native monitor plus real in-game UI context/available Drive without clicking it.
/// This bridge never calls
/// <c>/rest/garage/drive</c>, <c>/rest/race/startRace</c>, or MultiStintRace Drive, and never
/// automatically enters driving. Legacy visual handoff code is not a production fallback.
/// </para>
/// <para>
/// <b>Never POST <c>/rest/race/startRace</c>.</b> Single-player UI does not use it and calling it
/// directly crashes the game.
/// </para>
/// </summary>
public sealed partial class LmuSimulatorBridge : ILmuBridge
{
    /// <summary>
    /// After a race the preset and navigation endpoints answer 400 for a few minutes before
    /// recovering on their own. That is a cooldown to wait out, not a failure.
    /// </summary>
    private static readonly TimeSpan CooldownRetryDelay = TimeSpan.FromSeconds(5);
    private const int CooldownRetryAttempts = 24;

    /// <summary>
    /// The absolute-valued option behind AI strength. Deliberately not
    /// <c>SESSSET_AI_Strength</c> on <c>/rest/sessions/settings</c>: that one is a step
    /// <em>delta</em>, and feeding it an absolute percentage is what made the setting look
    /// non-monotonic for a whole day.
    /// </summary>
    private const string AiStrengthOption = "GAMEOPT_ai_driverstrength";

    /// <summary>
    /// The product's AI-strength range (docs/product-requirements.md). Enforced at entry — a request whose
    /// <see cref="AiStrengthOption"/> value is non-finite or outside [75, 100] is rejected before
    /// any REST call — and the write clamp below uses the same bound as a safety net. This is
    /// narrower than the game's own 75..105 range; a value in 101..105 must not reach the game.
    /// </summary>
    private const int MinAiDifficulty = 75;
    private const int MaxAiDifficulty = 100;

    private readonly LmuRestClient _rest;
    private readonly Func<string> _installDirectory;
    private readonly LmuRestLoadingHandoff? _officialUi;
    private readonly bool _allowLegacyRestSetup;

    /// <summary>
    /// Track names resolved during setup, kept so the result-file matcher can identify the track:
    /// the result XML carries names but never the hex id used to select it.
    /// </summary>
    private IReadOnlyList<string> _lastTrackNames = [];

    private IReadOnlyList<LmuSetupStep> _lastSteps = [];
    private long? _lastNativeSessionId;
    private LmuNativeLoadWindow? _lastNativeLoadWindow;

    public LmuSimulatorBridge(LmuRestClient rest, Func<string> installDirectory)
        : this(rest, installDirectory, null, allowLegacyRestSetup: true) { }

    public LmuSimulatorBridge(LmuRestClient rest, Func<string> installDirectory,
        LmuRestLoadingHandoff? officialUi)
        : this(rest, installDirectory, officialUi, allowLegacyRestSetup: false) { }

    private LmuSimulatorBridge(LmuRestClient rest, Func<string> installDirectory,
        LmuRestLoadingHandoff? officialUi, bool allowLegacyRestSetup)
    {
        _rest = rest;
        _installDirectory = installDirectory;
        _officialUi = officialUi;
        _allowLegacyRestSetup = allowLegacyRestSetup;
    }

    public string SimulatorId => "LMU";

    /// <summary>The last chain's steps, for the debug page to replay.</summary>
    public IReadOnlyList<LmuSetupStep> LastSetupSteps => _lastSteps;

    /// <summary>
    /// Sends this exact <c>WaterDepth</c> instead of deriving one, for every session of the next
    /// weekend. Null — the only value a career ever leaves it at — restores the normal rule in
    /// <see cref="WriteRoad"/>.
    /// <para>
    /// This exists because the axis cannot be calibrated without writing to it, and it has no UI
    /// in LMU to write from: what a positive depth means has never been measured, so pinning the
    /// steps needs somebody to send candidate numbers by hand and go and look.
    /// </para>
    /// </summary>
    public double? WaterDepthOverride { get; set; }

    public async Task<LmuSimulatorStatus> ProbeAsync(CancellationToken cancellationToken)
    {
        var response = await _rest.GetAsync("/rest/sessions/GetGameState", cancellationToken).ConfigureAwait(false);

        // 503 with a JSON body is the game's normal answer from the menus — it means "running,
        // just not in a session". Only a transport failure means LMU is not up.
        var running = response.Reached;
        var detail = running
            ? $"HTTP {response.StatusCode}: {response.Body}"
            : response.TransportError ?? "No response";

        return new LmuSimulatorStatus(running, detail);
    }

    /// <summary>Called under the shared operation lease before season-scoped ownership reads.</summary>
    internal async Task<string?> PrepareSeasonAsync(string season, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(season)) return "An exact LMU season is required.";
        var nav = await _rest.GetAsync("/navigation/state", ct).ConfigureAwait(false);
        var state = nav.Json();
        if (nav.IsSuccess && state?["state"]?["navigationState"]?.GetValue<string>() == "NAV_EVENT"
            && state["state"]?["gameState"]?.GetValue<string>() == "GSTATE_DYN"
            && state["state"]?["gamePhase"]?.GetValue<string>() == "CHECKERED"
            && state["state"]?["settingMode"]?.GetValue<string>() == "SETTING_GRANDPRIX"
            && state["loadingStatus"]?["loading"]?.GetValue<bool>() == false)
        {
            // Finished single-player garage only, never realtime/cooldown driving. Follow the
            // game's exit sequence so a completed loaded session cannot strand the next start.
            var monitor = await _rest.PostEmptyAsync("/rest/sessions/returnToMonitor", ct).ConfigureAwait(false);
            if (!monitor.IsSuccess) return "LMU did not acknowledge leaving the finished garage. No new session was loaded.";
            var game = await _rest.GetAsync("/rest/sessions/GetGameState", ct).ConfigureAwait(false);
            if (game.Json()?["MultiStintState"]?.GetValue<string>() is { } stint && stint != "DISABLED")
            {
                await _rest.PostEmptyAsync("/navigation/action/NAV_BACK_TO_EVENT", ct).ConfigureAwait(false);
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
            var menu = await _rest.PostEmptyAsync("/navigation/action/NAV_TO_MAIN_MENU", ct).ConfigureAwait(false);
            if (!menu.IsSuccess) return "LMU did not return to the main menu. No new session was loaded.";
            for (var i = 0; i < 15; i++)
            {
                nav = await _rest.GetAsync("/navigation/state", ct).ConfigureAwait(false);
                state = nav.Json();
                if (state?["state"]?["gameState"]?.GetValue<string>() == "GSTATE_SETUP") break;
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
        }
        if (!nav.IsSuccess || state?["state"]?["navigationState"]?.GetValue<string>() != "NAV_MAIN_MENU"
            || state?["state"]?["gameState"]?.GetValue<string>() != "GSTATE_SETUP"
            || state?["loadingStatus"]?["loading"]?.GetValue<bool>() != false)
            return "LMU must be idle in the main menu before starting a new session.";

        var current = await ReadBackSeasonAsync(season, ct).ConfigureAwait(false);
        if (current.Status == LmuCheckStatus.Verified) return null;
        var post = await _rest.PostJsonAsync("/rest/sessions/Championship/setCurrentChampionshipTemplate",
            new JsonObject { ["name"] = season }, ct).ConfigureAwait(false);
        if (!post.IsSuccess) return $"Could not select LMU season '{season}' (HTTP {post.StatusCode}).";
        var check = await ReadBackSeasonAsync(season, ct).ConfigureAwait(false);
        return check.Status == LmuCheckStatus.Verified ? null
            : $"LMU did not confirm season '{season}'; ownership was not checked.";
    }

    public Task<LmuWeekendSetupReport> SetUpWeekendAsync(LmuWeekendSetupRequest request, CancellationToken cancellationToken) =>
        SetUpWeekendAsync(request, cancellationToken, null);

    public async Task<LmuWeekendSetupReport> SetUpWeekendAsync(LmuWeekendSetupRequest request, CancellationToken cancellationToken,
        Func<long, CancellationToken, Task>? persistNativeIdentity)
    {
        var steps = new List<LmuSetupStep>();
        var checks = new List<LmuSettingCheck>();

        // Pure entry validation: an invalid request must make zero REST calls and must not clobber
        // the previous run's step trail or track names.
        if (!ValidateRequest(request, steps))
            return Fail(steps, checks);

        _lastSteps = steps;
        _lastTrackNames = [];
        _lastNativeSessionId = null;
        _lastNativeLoadWindow = null;

        if (_officialUi is null && _allowLegacyRestSetup)
        {
            if (!await RunLegacyRestWeekendSetupAsync(request, steps, checks,
                    persistNativeIdentity, cancellationToken).ConfigureAwait(false))
                return Fail(steps, checks);
        }
        else if (!await RunOfficialWeekendHandoffAsync(request, steps, checks, persistNativeIdentity, cancellationToken)
                .ConfigureAwait(false))
            return Fail(steps, checks);

        return new LmuWeekendSetupReport(Ok: true, steps, checks, _lastTrackNames, _lastNativeSessionId, _lastNativeLoadWindow);
    }

    public async Task<LmuCollectedSession> AwaitSessionResultAsync(LmuSessionExpectation expectation, CancellationToken cancellationToken)
    {
        // The coordinator persists the resolved track names so a result can be matched across a
        // restart; when absent (plain in-process use) fall back to the names resolved by setup.
        var trackNames = expectation.ExpectedTrackNames ?? _lastTrackNames;

        // The frozen results root (from the run's snapshot) wins over the live settings-derived
        // directory, so resume never reads results from a mutable install path.
        var resultsRoot = expectation.ResultsRoot ?? LmuResultWatcher.ResultsDirectoryFor(_installDirectory());
        var watcher = new LmuResultWatcher(resultsRoot);

        var criteria = new LmuResultCriteria(
            expectation.Kind,
            trackNames,
            expectation.CarAssetId,
            expectation.NotBefore,
            expectation.NativeSessionId is > 0 ? expectation.NotBefore : null);

        DateTimeOffset? endedSince = null;
        async Task<string?> SessionEnded(CancellationToken token)
        {
            using var read = CancellationTokenSource.CreateLinkedTokenSource(token);
            read.CancelAfter(TimeSpan.FromSeconds(3));
            LmuRestClient.Response navigation;
            try { navigation = await _rest.GetAsync("/navigation/state", read.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { navigation = new(0, string.Empty, "LMU is unavailable."); }
            var nav = navigation.Json();
            var ended = !navigation.Reached || navigation.IsSuccess
                && nav?["loadingStatus"]?["loading"]?.GetValue<bool>() == false
                && nav?["state"]?["navigationState"]?.GetValue<string>() == "NAV_MAIN_MENU"
                && nav?["state"]?["gameState"]?.GetValue<string>() == "GSTATE_SETUP";
            if (!ended) { endedSince = null; return null; }
            endedSince ??= DateTimeOffset.UtcNow;
            return DateTimeOffset.UtcNow - endedSince >= TimeSpan.FromSeconds(10)
                ? "LMU exited the session without a matching result. Observation stopped; you can start another weekend." : null;
        }
        var match = expectation.CheckOnce
            ? await watcher.ScanForMatchAsync(criteria, cancellationToken).ConfigureAwait(false)
                ?? throw new LmuResultNotReadyException()
            : await watcher.WaitForResultAsync(criteria, cancellationToken, SessionEnded).ConfigureAwait(false);

        if (expectation.NativeSessionId is { } nativeId)
        {
            // XML has no native ID. Bind a new load's header only while LMU confirms the exact
            // frozen native weekend. Persisted header associations also work after returning to
            // the menu/restarting the app; the header itself is NOT a cross-load weekend ID.
            var current = await _rest.GetAsync("/rest/sessions/SaveLoad/getSaveJSON", cancellationToken).ConfigureAwait(false);
            var observed = ReadNativeSessionId(current.Json());
            if (observed is { } other && other != nativeId)
                throw new InvalidOperationException("LMU is running a different native weekend; result was not adopted.");
            var known = expectation.KnownNativeLoadTimestamps?.Contains(match.Document.Timestamp) == true
                || expectation.NativeLoadWindow?.Contains(match.Document.Timestamp) == true;
            if (match.Document.Timestamp == DateTime.MinValue || (!known && observed != nativeId))
                throw new InvalidOperationException("Result has no persisted association with this native weekend; no result was adopted.");
        }

        // Build provenance from the exact bytes the watcher parsed, so phase 2 can archive and
        // reparse them without a second (racy) read of the source file.
        var evidence = new LmuEvidenceFile(
            Path: match.FilePath,
            Length: match.RawContent.LongLength,
            LastWriteTimeUtc: match.LastWriteTimeUtc,
            Sha256: Convert.ToHexString(SHA256.HashData(match.RawContent)),
            GameVersion: match.Document.GameVersion,
            SessionTag: match.Document.SessionTag,
            HeaderTimestamp: match.Document.Timestamp,
            NativeSessionId: expectation.NativeSessionId);

        // Use the SAME resolved track names for the post-check that the criteria matcher used:
        // a stale bridge-side _lastTrackNames would report Mismatch on a valid resumed run.
        return new LmuCollectedSession(
            LmuRaceResultMapper.ToSessionResult(match.Document),
            LmuPostRaceCheck.Build(match.Document, expectation, trackNames),
            evidence);
    }

    // ---- validation --------------------------------------------------------

    /// <summary>
    /// Pure, side-effect-free validation of the whole request, exposed so the coordinator can run
    /// the SAME full validation <em>before</em> it persists a run, probes, or launches (not just
    /// the identity fields). Returns every violation; an empty list means the request is
    /// acceptable. The instance wrapper <see cref="ValidateRequest"/> records these as a single
    /// failing "Validate request" step so <see cref="SetUpWeekendAsync"/> stops having made zero
    /// REST calls and zero game mutations.
    /// <para>
    /// Cover: required fields/collections (including non-blank grid-class entries and a non-null
    /// weather curve), a finite in-product-range AI value, and per-session kind uniqueness, a
    /// duration whose encoded rounded minute count is positive and fits an int, and defined enum
    /// values for start time, road surface, and weather sky. <c>RainChance</c> is bounded 0..100
    /// (the game's own percentage scale).
    /// </para>
    /// </summary>
    public static IReadOnlyList<string> Validate(LmuWeekendSetupRequest request)
    {
        var errors = new List<string>();
        if (request.Rules is { IsValid: false }) errors.Add("Fuel/tyre multipliers must be 1–3, formation mode 0–4 and time scale 1–60.");
        if (!Enum.IsDefined(request.GridMode)) errors.Add("GridMode must be SeasonPreset or FullGrid.");

        if (string.IsNullOrWhiteSpace(request.Season))
            errors.Add("The request names no LMU season.");

        if (string.IsNullOrWhiteSpace(request.TrackAssetId))
            errors.Add("TrackAssetId is required.");

        if (string.IsNullOrWhiteSpace(request.CarAssetId))
            errors.Add("CarAssetId is required.");

        if (request.GridClasses is null || request.GridClasses.Count == 0)
            errors.Add("GridClasses must name at least one class.");
        else if (request.GridClasses.Any(name => string.IsNullOrWhiteSpace(name)))
            errors.Add("GridClasses must not contain null or blank entries.");

        if (request.Sessions is null || request.Sessions.Count == 0)
            errors.Add("Sessions must contain at least one session.");

        if (double.IsNaN(request.AiDifficulty) || double.IsInfinity(request.AiDifficulty))
            errors.Add($"AiDifficulty '{request.AiDifficulty}' is not a finite number.");
        else if (request.AiDifficulty < MinAiDifficulty || request.AiDifficulty > MaxAiDifficulty)
            errors.Add($"AiDifficulty {request.AiDifficulty:0.##} is outside the product range {MinAiDifficulty}..{MaxAiDifficulty}.");

        if (request.Sessions is not null)
        {
            var seen = new HashSet<SessionKind>();
            for (var i = 0; i < request.Sessions.Count; i++)
            {
                var session = request.Sessions[i];
                var where = $"Sessions[{i}]";

                if (!Enum.IsDefined(session.Kind))
                    errors.Add($"{where}.Kind '{session.Kind}' is not a known session kind.");
                else if (!seen.Add(session.Kind))
                    errors.Add($"{where}.Kind '{session.Kind}' duplicates an earlier session.");

                // The bridge encodes length as an int minute count (Math.Round(TotalMinutes)); the
                // encoded value must be positive and representable, with no invented game caps.
                if (session.Length <= TimeSpan.Zero)
                    errors.Add($"{where}.Length {session.Length} is not a positive duration.");
                else
                {
                    var encodedMinutes = Math.Round(session.Length.TotalMinutes);
                    if (encodedMinutes <= 0)
                        errors.Add($"{where}.Length {session.Length} rounds to {encodedMinutes:0.##} minute(s); the encoded length must be positive.");
                    else if (encodedMinutes > int.MaxValue)
                        errors.Add($"{where}.Length {session.Length} rounds to {encodedMinutes:0.##} minutes, which is not representable as an int.");
                }

                if (!Enum.IsDefined(session.StartTime))
                    errors.Add($"{where}.StartTime '{session.StartTime}' is not a known start time.");

                if (!Enum.IsDefined(session.Road.Rubber))
                    errors.Add($"{where}.Road.Rubber '{session.Road.Rubber}' is not a known rubber level.");

                if (!Enum.IsDefined(session.Road.Water))
                    errors.Add($"{where}.Road.Water '{session.Road.Water}' is not a known water level.");

                if (session.Weather is null)
                {
                    // A null curve is dereferenced by WriteWeather after session writes; reject it here.
                    errors.Add($"{where}.Weather is required.");
                }
                else
                {
                    for (var n = 0; n < session.Weather.Count; n++)
                    {
                        var node = session.Weather[n];
                        if (!Enum.IsDefined(node.Sky))
                            errors.Add($"{where}.Weather[{n}].Sky '{node.Sky}' is not a known sky value.");
                        if (node.RainChance is < 0 or > 100)
                            errors.Add($"{where}.Weather[{n}].RainChance {node.RainChance} is outside 0..100.");
                    }
                }
            }
        }

        return errors;
    }

    private static bool ValidateRequest(LmuWeekendSetupRequest request, List<LmuSetupStep> steps)
    {
        var errors = Validate(request).ToList();
        if (request.Rules is { IsValid: true, FormationLap: not (2 or 4) }
            && request.Sessions?.Any(session => session.Kind == SessionKind.Race) == true)
            errors.Add("LMU single-player supports only rolling and fast rolling starts; this event's start procedure is unsupported.");
        if (errors.Count == 0)
            return true;

        steps.Add(new LmuSetupStep("Validate request", false, string.Join(" ", errors)));
        return false;
    }

    /// <summary>
    /// Minimum structural guard for a preset the game handed back before it is posted to
    /// <c>applyPreset</c>: it must carry the two sections the chain relies on. Rejects <c>{}</c>,
    /// a bare error object, or a partial preset, while accepting the full preset schema the real
    /// game returns (which always carries both <c>Player/Game Options</c> and
    /// <c>Player/Race Conditions</c>).
    /// </summary>
    private static bool HasPresetSections(JsonObject preset) =>
        preset["Player"]?["Game Options"] is JsonObject
        && preset["Player"]?["Race Conditions"] is JsonObject;

    // ---- chain steps -------------------------------------------------------

    /// <summary>
    /// Puts the game into the weekend's content season — the first call of the chain, and the
    /// one everything after it depends on.
    /// <para>
    /// A mismatching read-back stops the chain rather than colouring a review row, unlike most
    /// checks: the track and car ids in the request were resolved <em>for</em> this season, so a
    /// game sitting in a different one would be handed ids naming other assets entirely.
    /// </para>
    /// </summary>
    private async Task<bool> SelectSeasonAsync(
        LmuWeekendSetupRequest request, List<LmuSetupStep> steps, List<LmuSettingCheck> checks, CancellationToken cancellationToken)
    {
        if (request.Season is not { Length: > 0 } season)
        {
            steps.Add(new LmuSetupStep("Select season", false,
                "The request names no LMU season. Continuing would race in whichever season the game "
                + "was last left in, which is exactly what silently swaps the car and the track event."));
            return false;
        }

        var post = await _rest.PostJsonAsync("/rest/sessions/Championship/setCurrentChampionshipTemplate",
            new JsonObject { ["name"] = season }, cancellationToken).ConfigureAwait(false);
        steps.Add(new LmuSetupStep("Select season", post.IsSuccess, $"{season} → HTTP {post.StatusCode}"));
        if (!post.IsSuccess) return false;

        var check = await ReadBackSeasonAsync(season, cancellationToken).ConfigureAwait(false);
        checks.Add(check);

        if (check.Status == LmuCheckStatus.Mismatch)
        {
            steps.Add(new LmuSetupStep("Select season", false,
                $"Season read back as '{check.Actual}', expected '{season}'. Every track and car id in "
                + "this request was resolved for the expected season, so they name other assets here."));
            return false;
        }

        return true;
    }

    /// <summary>
    /// Fetches a default preset and hands it straight back through <c>applyPreset</c>, which is
    /// what the game's own UI does at two points: once with no body after picking the season, and
    /// once per track with <c>{"trackName": sceneDesc}</c>. The second is the only thing that ever
    /// populates the event's default <c>Grid</c>.
    /// </summary>
    private async Task<bool> ApplyDefaultPresetAsync(
        string? sceneDesc, string stepName, List<LmuSetupStep> steps, CancellationToken cancellationToken, string? seasonTrackId = null)
    {
        var payload = sceneDesc is null ? null : new JsonObject { ["trackName"] = sceneDesc };

        // Shares requestPreset's post-race cooldown; every preset endpoint answers 400 for a while.
        var requested = await PostThroughCooldownAsync(
            "/rest/sessions/SessionPresets/getDefaultPresetForTrack", payload, steps, stepName, cancellationToken)
            .ConfigureAwait(false);
        if (requested is null) return false;

        var preset = requested.Json() as JsonObject;
        if (seasonTrackId is not null && preset?["Player"] is JsonObject player
            && player.ContainsKey("Game Options") && player["Game Options"] is null
            && player.ContainsKey("Race Conditions") && player["Race Conditions"] is null)
        {
            var tracks = await _rest.GetAsync("/rest/sessions/getTracksInSeries", cancellationToken).ConfigureAwait(false);
            var track = tracks.IsSuccess ? LmuAssets.Resolve(LmuAssets.ParseTracks(tracks.Json()), seasonTrackId) : null;
            if (track is not null && !string.IsNullOrWhiteSpace(track.SceneDesc))
            {
                requested = await PostThroughCooldownAsync("/rest/sessions/SessionPresets/getDefaultPresetForTrack",
                    new JsonObject { ["trackName"] = track.SceneDesc }, steps, stepName, cancellationToken).ConfigureAwait(false);
                if (requested is null) return false;
                preset = requested.Json() as JsonObject;
            }
        }
        if (preset is null)
        {
            steps.Add(new LmuSetupStep(stepName, false,
                $"HTTP {requested.StatusCode} but body is '{Truncate(requested.Body)}' — no default preset came back."));
            return false;
        }

        // Reject partial/empty/error bodies before posting them: an object without the two sections
        // the chain relies on would otherwise be forwarded to applyPreset verbatim.
        if (!HasPresetSections(preset))
        {
            steps.Add(new LmuSetupStep(stepName, false,
                $"HTTP {requested.StatusCode} but body is '{Truncate(requested.Body)}' — not a full session preset."));
            return false;
        }

        var applied = await _rest.PostJsonAsync(
            "/rest/sessions/SessionPresets/applyPreset", preset, cancellationToken).ConfigureAwait(false);
        steps.Add(new LmuSetupStep(stepName, applied.IsSuccess, $"applyPreset → HTTP {applied.StatusCode}"));
        return applied.IsSuccess;
    }

    private async Task<LmuAsset?> SelectTrackAsync(
        LmuWeekendSetupRequest request, List<LmuSetupStep> steps, List<LmuSettingCheck> checks, CancellationToken cancellationToken)
    {
        // getTracksInSeries, not the season-blind /rest/race/track: the full table carries both
        // series' events for the venues that have one of each (Spa 6H and Spa 4H are separate
        // event ids), and matching against it would pick the wrong one.
        var list = await _rest.GetAsync("/rest/sessions/getTracksInSeries", cancellationToken).ConfigureAwait(false);
        var track = LmuAssets.Resolve(LmuAssets.ParseTracks(list.Json()), request.TrackAssetId);

        if (track is null)
        {
            steps.Add(new LmuSetupStep("Select track", false,
                $"No owned track in the {request.Season} series matches '{request.TrackAssetId}'."));
            return null;
        }

        _lastTrackNames = track.Names;

        // This endpoint takes the id as a bare body, not JSON.
        var post = await _rest.PostRawAsync("/rest/race/track", track.Id, cancellationToken).ConfigureAwait(false);
        steps.Add(new LmuSetupStep("Select track", post.IsSuccess, $"{track.Name} ({track.Id}) → HTTP {post.StatusCode}"));

        checks.Add(await ReadBackTrackAsync(track, cancellationToken).ConfigureAwait(false));
        return post.IsSuccess ? track : null;
    }

    private async Task<LmuAsset?> SelectCarAsync(
        LmuWeekendSetupRequest request, List<LmuSetupStep> steps, List<LmuSettingCheck> checks, CancellationToken cancellationToken)
    {
        // The season-filtered list, requested exactly as the UI does: a bare JSON string body.
        // Picking off the unfiltered getAllVehicles is what lets the game swap the car for a
        // default one without saying so.
        var list = await _rest.PostJsonAsync("/rest/sessions/getAllAvailableVehicles",
            JsonValue.Create("ActiveChampTemplate"), cancellationToken).ConfigureAwait(false);
        var car = LmuAssets.Resolve(LmuAssets.ParseVehicles(list.Json()), request.CarAssetId);

        if (car is null)
        {
            steps.Add(new LmuSetupStep("Select car", false,
                $"No owned vehicle in season '{request.Season}' matches '{request.CarAssetId}'."));
            return null;
        }

        var post = await _rest.PostJsonAsync("/rest/garage/SetCurrentVehicle",
            new JsonObject { ["id"] = car.Id }, cancellationToken).ConfigureAwait(false);
        steps.Add(new LmuSetupStep("Select car", post.IsSuccess, $"{car.Name} ({car.Id}) → HTTP {post.StatusCode}"));

        checks.Add(await ReadBackCarAsync(car, cancellationToken).ConfigureAwait(false));
        return post.IsSuccess ? car : null;
    }

    /// <summary>
    /// Fetches this event's real entry list for the classes sharing this weekend. The field is
    /// <em>taken</em>, not specified: <c>fullGrid:false</c> is the game's "&lt;year&gt; Season"
    /// option and its size is the event's own, which is why the request's
    /// <see cref="LmuWeekendSetupRequest.ParticipantCount"/> is compared rather than applied.
    /// <para>
    /// A grid with no entries is a circuit-breaker, and the likeliest one to fire:
    /// an entry list is per <em>event</em>, so a track that is not in the current season's series
    /// answers <c>{"grid":[]}</c> with HTTP 200 rather than rejecting the track selection.
    /// The key is present and empty in that case, which is why emptiness — not just absence — has
    /// to stop the chain.
    /// </para>
    /// </summary>
    private async Task<JsonArray?> BuildGridAsync(
        LmuWeekendSetupRequest request, List<LmuSetupStep> steps, List<LmuSettingCheck> checks, CancellationToken cancellationToken)
    {
        if (request.Solo)
        {
            // getGrid also updates the official UI's classesSelection. Leaving GT3 selected
            // makes the settings page's mount effect silently rebuild a full opponent grid.
            var cleared = await _rest.PostJsonAsync("/rest/sessions/Championship/getGrid",
                new JsonObject { ["fullGrid"] = false, ["Filter"] = new JsonArray() }, cancellationToken).ConfigureAwait(false);
            if (!cleared.IsSuccess || cleared.Json()?["grid"] is not JsonArray soloGrid || soloGrid.Count != 0)
            {
                steps.Add(new("Build grid", false, "LMU did not confirm an empty official class selection for the solo session."));
                return null;
            }
            steps.Add(new LmuSetupStep("Build grid", true, "Solo session: official class selection cleared; no opponents."));
            return new JsonArray();
        }

        if (request.GridClasses.Count == 0)
        {
            steps.Add(new LmuSetupStep("Build grid", false,
                "The request names no grid classes, and an empty Filter asks the game for an empty field."));
            return null;
        }

        var filter = new JsonArray();
        foreach (var name in request.GridClasses) filter.Add(name);

        var response = await _rest.PostJsonAsync("/rest/sessions/Championship/getGrid",
            new JsonObject { ["fullGrid"] = request.GridMode == LmuGridMode.FullGrid, ["Filter"] = filter }, cancellationToken).ConfigureAwait(false);

        if (response.Json()?["grid"] is not JsonArray { Count: > 0 } grid)
        {
            steps.Add(new LmuSetupStep("Build grid", false,
                $"HTTP {response.StatusCode} but the body carries no grid entries ('{Truncate(response.Body)}'). "
                + "Refusing to continue: the weekend would load with no field to race against. "
                + $"The usual cause is that the track is not part of {request.Season}'s series, or that "
                + $"[{string.Join(", ", request.GridClasses)}] does not enter this particular event."));
            return null;
        }

        steps.Add(new LmuSetupStep("Build grid", true,
            $"{grid.Count} entries for {string.Join(", ", request.GridClasses)}"));

        // getGrid returns opponents only. requestPreset adds the player's VEH id separately.
        // Keep the historical check name for persisted reports, but compare opponents, not total cars.
        checks.Add(new LmuSettingCheck(
            "Participants",
            request.ParticipantCount > 0 ? request.ParticipantCount.ToString() : request.GridMode.ToString(),
            grid.Count.ToString(),
            request.ParticipantCount <= 0 || grid.Count == request.ParticipantCount ? LmuCheckStatus.Verified : LmuCheckStatus.Mismatch));

        return grid;
    }

    private async Task SetAiDifficultyAsync(
        LmuWeekendSetupRequest request, List<LmuSetupStep> steps, List<LmuSettingCheck> checks, CancellationToken cancellationToken)
    {
        var target = Math.Clamp((int)Math.Round(request.AiDifficulty), MinAiDifficulty, MaxAiDifficulty);

        var post = await _rest.PostJsonAsync("/rest/options/long",
            new JsonObject { ["optionEntry"] = AiStrengthOption, ["value"] = target }, cancellationToken).ConfigureAwait(false);
        steps.Add(new LmuSetupStep("Set AI difficulty", post.IsSuccess, $"{target}% → HTTP {post.StatusCode}"));

        checks.Add(await ReadBackAiDifficultyAsync(target, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Reads the absolute AI option back; no write, so the same comparison can gate the load.</summary>
    private async Task<LmuSettingCheck> ReadBackAiDifficultyAsync(int target, CancellationToken cancellationToken)
    {
        var settings = await _rest.GetAsync("/rest/options/settings", cancellationToken).ConfigureAwait(false);
        var actual = ReadSettingValue(settings.Json(), AiStrengthOption);

        return new LmuSettingCheck(
            "AI difficulty",
            $"{target}%",
            actual is null ? string.Empty : $"{actual.Value:0}%",
            actual is null ? LmuCheckStatus.Unverified
                : Math.Abs(actual.Value - target) < 0.5 ? LmuCheckStatus.Verified
                : LmuCheckStatus.Mismatch);
    }

    /// <summary>
    /// Asks the game for the current preset, overwrites the grid and length keys on it, and hands
    /// the whole object back. Returns the applied preset, which the next step needs verbatim.
    /// <para>
    /// <b>The preset is never constructed here.</b> Posting just the fields to change is what died:
    /// <c>requestPreset</c> answered 200 with a bare <c>null</c>, nothing took, and generating a
    /// save from that state killed the process. The name is literal — you <em>request</em> a preset
    /// <em>from</em> it, with no body, and it answers with the full object.
    /// </para>
    /// </summary>
    private async Task<JsonObject?> ApplyPresetAsync(
        LmuWeekendSetupRequest request, JsonArray grid, List<LmuSetupStep> steps, List<LmuSettingCheck> checks, CancellationToken cancellationToken)
    {
        var raceSession = request.Sessions.LastOrDefault(session => session.Kind == SessionKind.Race)
            ?? request.Sessions.LastOrDefault();

        // requestPreset is the call that hits the post-race cooldown.
        var requested = await PostThroughCooldownAsync(
            "/rest/sessions/SessionPresets/requestPreset", null, steps, "Request preset", cancellationToken)
            .ConfigureAwait(false);
        if (requested is null) return null;

        // A 200 whose body is the bare literal `null` means no preset came back. Continuing from
        // there is what crashed the game, so stop instead.
        if (requested.Json() is not JsonObject preset)
        {
            steps.Add(new LmuSetupStep("Request preset", false,
                $"HTTP {requested.StatusCode} but body is '{Truncate(requested.Body)}' — no preset was produced. "
                + "Refusing to continue: the official Start handler would generate a save from this empty preset."));
            return null;
        }

        if (!TryWritePresetKeys(preset, request, grid, raceSession, steps)) return null;

        var applied = await _rest.PostJsonAsync("/rest/sessions/SessionPresets/applyPreset", preset, cancellationToken).ConfigureAwait(false);
        steps.Add(new LmuSetupStep("Apply preset", applied.IsSuccess, $"HTTP {applied.StatusCode}"));
        if (!applied.IsSuccess) return null;

        checks.Add(await ReadBackSessionsAsync(request, cancellationToken).ConfigureAwait(false));
        checks.AddRange(await ReadBackWeatherAsync(request, cancellationToken).ConfigureAwait(false));

        // One re-request feeding every read-back that has to come off the preset itself, rather
        // than one per check: the game is documented as fragile under repeated requests, and the
        // two checks want the same snapshot anyway.
        var reread = await _rest.PostJsonAsync(
            "/rest/sessions/SessionPresets/requestPreset", null, cancellationToken).ConfigureAwait(false);
        var live = reread.Json() as JsonObject;
        if (request.Rules is { } rules)
        {
            var options = live?["Player"]?["Game Options"];
            var conditions = live?["Player"]?["Race Conditions"];
            var expected = new (string Name, JsonNode? Value, int Expected)[]
            {
                ("Fuel multiplier", options?["Fuel Consumption Multiplier"], rules.FuelMultiplier),
                ("Tyre multiplier", options?["Tire Wear Multiplier"], rules.TyreMultiplier),
                ("Private qualifying", conditions?["PrivateQualifying"], rules.PrivateQualifying ? 1 : 0),
                ("Formation lap", conditions?["Formation Lap"], rules.FormationLap == 4 ? 1 : 0)
            };
            var verified = true;
            foreach (var item in expected)
            {
                if (item.Name == "Formation lap" && !request.Sessions.Any(session => session.Kind == SessionKind.Race))
                    continue;
                var actual = item.Value is JsonValue value && value.TryGetValue<int>(out var n) ? (int?)n : null;
                var ok = actual == item.Expected;
                checks.Add(new(item.Name, item.Expected.ToString(), actual?.ToString() ?? "Missing", ok ? LmuCheckStatus.Verified : LmuCheckStatus.Unverified));
                verified &= ok;
            }
            if (rules.TimeScale is { } timeScale && request.Sessions.Any(session => session.Kind == SessionKind.Race))
            {
                var actual = conditions?["RaceTimeScale"] is JsonValue value && value.TryGetValue<int>(out var n) ? (int?)n : null;
                var ok = actual == timeScale;
                checks.Add(new("Time scale", timeScale.ToString(), actual?.ToString() ?? "Missing", ok ? LmuCheckStatus.Verified : LmuCheckStatus.Unverified));
                verified &= ok;
            }
            if (!verified)
            {
                steps.Add(new("Apply preset", false, "Authored race settings did not read back; refusing to load."));
                return null;
            }
        }

        if (request.Solo)
        {
            // LMU normalises a player-only Grid to [] plus Opponents=0 on this build.
            // Never accept an empty/unknown grid without that explicit zero read-back.
            var soloVerified = live?["Grid"] is JsonArray liveGrid && (liveGrid.Count == 1
                && liveGrid[0] is JsonValue player && player.TryGetValue<string>(out var car)
                && car == request.CarAssetId
                || liveGrid.Count == 0 && live?["Player"]?["Game Options"]?["Opponents"] is JsonValue opponents
                && opponents.TryGetValue<int>(out var count) && count == 0);
            checks.Add(new LmuSettingCheck("Participants", "0", soloVerified ? "0" : "Player-only grid not confirmed",
                soloVerified ? LmuCheckStatus.Verified : LmuCheckStatus.Unverified));
            if (!soloVerified)
            {
                steps.Add(new LmuSetupStep("Apply preset", false, "Solo grid did not read back as the selected player only; refusing to load opponents."));
                return null;
            }
        }

        checks.AddRange(ReadBackRoad(request, live));

        var lengthCheck = ReadBackLength(raceSession, live);
        checks.Add(lengthCheck);

        // The read-back is not merely informational here. A preset that did not take is the exact
        // state that crashes the next step, so a Mismatch has to stop the chain rather than just
        // colour a row in the review table.
        if (lengthCheck.Status == LmuCheckStatus.Mismatch)
        {
            steps.Add(new LmuSetupStep("Apply preset", false,
                $"Length read back as {lengthCheck.Actual}, expected {lengthCheck.Expected}. "
                + "The preset did not take; refusing to start the official load from it."));
            return null;
        }

        return preset;
    }

    private static string Truncate(string body) =>
        body.Length <= 80 ? body.Trim() : body[..80].Trim() + "…";

    /// <summary>
    /// Overwrites the grid and length keys on a preset the game just handed back.
    /// <para>
    /// Both have to travel inside the preset. Writing length through
    /// <c>POST /rest/sessions/settings</c> instead looks like it works and then does not:
    /// <c>applyPreset</c> overwrites anything set that way, which is how a 10-minute request ends up
    /// running the preset's 30.
    /// </para>
    /// <para>
    /// Length is <b>three</b> keys, not one — <c>Race Length</c> (a fraction of a day),
    /// <c>Race Finish Criteria</c> and <c>Race Time</c> (minutes) — plus the two lower-cased
    /// <c>practice length</c> / <c>qualifying length</c>.
    /// </para>
    /// </summary>
    internal bool TryWritePresetKeys(
        JsonObject preset, LmuWeekendSetupRequest request, JsonArray grid, LmuWeekendSession? session, List<LmuSetupStep> steps)
    {
        if (preset["Player"]?["Game Options"] is not JsonObject options)
        {
            steps.Add(new LmuSetupStep("Request preset", false,
                "Preset came back without a Player/\"Game Options\" section; refusing to guess at its shape."));
            return false;
        }

        if (preset["Player"]?["Race Conditions"] is not JsonObject conditions)
        {
            steps.Add(new LmuSetupStep("Request preset", false,
                "Preset came back without a Player/\"Race Conditions\" section, which is where the sessions "
                + "are switched on. Continuing would load a weekend missing the practice or qualifying "
                + "session the career expects, and AwaitSessionResultAsync would wait for it forever."));
            return false;
        }

        // Detached, because a node still owned by the getGrid response cannot be re-parented.
        var field = new JsonArray { request.CarAssetId };
        foreach (var opponent in grid) field.Add(opponent?.DeepClone());
        preset["Grid"] = field;
        if (request.Solo) options["Opponents"] = 0;

        WriteSessionSwitches(conditions, request);
        WriteTrackLimitRules(conditions);
        WriteWeather(preset, conditions, request);
        WriteStartTimes(conditions, request);

        if (session is not null)
        {
            var minutes = (int)Math.Round(session.Length.TotalMinutes);
            // A fraction of a 1440-minute day, per the UI's own conversion.
            options["Race Length"] = minutes / 1440.0;
            // 2 = finish on time. The game's own scale is -2=%laps, -1=%time, 0=%laps&time,
            // 1=laps, 2=time, 3=laps&time.
            options["Race Finish Criteria"] = 2;
            options["Race Time"] = minutes;
        }

        // Lower-cased on purpose: that is how the game spells these two, next to the title-cased
        // race keys above.
        if (SessionMinutes(request, SessionKind.Practice) is { } practice) options["practice length"] = practice;
        if (SessionMinutes(request, SessionKind.Qualifying) is { } qualifying) options["qualifying length"] = qualifying;

        WriteWearMultipliers(options, request.WearMultiplier, request.Rules);
        if (request.Rules is { } raceRules)
        {
            conditions["PrivateQualifying"] = raceRules.PrivateQualifying ? 1 : 0;
            // Single-player preset values differ from the authored multiplayer start-mode values.
            if (request.Sessions.Any(s => s.Kind == SessionKind.Race))
            {
                conditions["Formation Lap"] = raceRules.FormationLap == 4 ? 1 : 0;
                if (raceRules.TimeScale is { } timeScale) conditions["RaceTimeScale"] = timeScale;
            }
        }

        // What LMU's own start path forces before applying, and not recoverable from the request:
        // the career always fields one driver per car.
        options["Drivers Per Vehicle AI"] = 1;
        options["Drivers Per Vehicle Player"] = 1;
        // A non-empty Grid is authoritative. As in the native preset, its first entry is the
        // player, followed by the getGrid opponent list; normal races do not set an arbitrary
        // Opponents value. Solo explicitly writes zero for LMU's normalised empty-grid read-back.

        return true;
    }

    /// <summary>
    /// Switches the weekend's sessions on and off to match what the championship authorised.
    /// <para>
    /// These live in <c>Race Conditions</c>, and <c>Game Options</c>' <c>practice length</c> /
    /// <c>qualifying length</c> are lengths, not switches — writing only those is why a weekend
    /// authorised for practice loaded without one.
    /// </para>
    /// <para>
    /// The counts are deliberately written even when they already hold the right value: the season
    /// and track default presets this chain applies earlier carry their own, and whichever ran last
    /// decides them otherwise.
    /// </para>
    /// </summary>
    private static void WriteSessionSwitches(JsonObject conditions, LmuWeekendSetupRequest request)
    {
        var kinds = request.Sessions.Select(session => session.Kind).ToHashSet();

        conditions["Run Practice1"] = kinds.Contains(SessionKind.Practice);
        // The career models a single practice session; leaving the others as the previous weekend
        // left them would schedule sessions nothing will ever collect a result for.
        conditions["Run Practice2"] = false;
        conditions["Run Practice3"] = false;
        conditions["Run Practice4"] = false;
        conditions["Run Warmup"] = false;

        conditions["Num Qual Sessions"] = kinds.Contains(SessionKind.Qualifying) ? 1 : 0;
        conditions["Num Race Sessions"] = kinds.Contains(SessionKind.Race) ? 1 : 0;
    }

    /// <summary>
    /// Writes each session's authored start time into its own <c>*StartingTime</c> key. Written
    /// unconditionally, for the same reason as <see cref="WriteSessionSwitches"/>: whichever preset
    /// ran last otherwise decides it.
    /// <para>
    /// The keys take minutes-since-midnight, or -1 for "leave it at the track/RFM default".
    /// <see cref="LmuRaceStartTime.Default"/> maps to that -1 rather than to a chosen clock time.
    /// </para>
    /// </summary>
    private static void WriteStartTimes(JsonObject conditions, LmuWeekendSetupRequest request)
    {
        conditions["Practice1StartingTime"] = MinutesSinceMidnight(
            request.Sessions.LastOrDefault(session => session.Kind == SessionKind.Practice)?.StartTime);
        conditions["QualifyingStartingTime"] = MinutesSinceMidnight(
            request.Sessions.LastOrDefault(session => session.Kind == SessionKind.Qualifying)?.StartTime);
        conditions["RaceStartingTime"] = MinutesSinceMidnight(
            request.Sessions.LastOrDefault(session => session.Kind == SessionKind.Race)?.StartTime);
    }

    /// <summary>
    /// Canonical clock times for the four non-default values — approximations, not measured
    /// sunset times (see <see cref="LmuRaceStartTime"/>). Night is deliberately late enough that
    /// most track/season combinations are visibly dark well before a session of realistic
    /// length ends.
    /// </summary>
    private static int MinutesSinceMidnight(LmuRaceStartTime? startTime) => startTime switch
    {
        null or LmuRaceStartTime.Default => -1,
        LmuRaceStartTime.Morning => 9 * 60,
        LmuRaceStartTime.Afternoon => 14 * 60,
        LmuRaceStartTime.Evening => 18 * 60,
        LmuRaceStartTime.Night => 21 * 60,
        _ => throw new ArgumentOutOfRangeException(nameof(startTime), startTime, "Unknown LmuRaceStartTime case."),
    };

    /// <summary>
    /// Turns track-limit enforcement on, because with it off the career loses an input it is
    /// built around.
    /// <para>
    /// The result file's <c>TrackLimits</c> elements are what mark a lap dirty for anything other
    /// than contact (<c>LmuRaceResultMapper.BuildLaps</c>), and dirty laps are what the safety
    /// rating is computed from. The game ships <c>Track Limits Rules = 0 (Disabled)</c>, so without
    /// this write the whole branch is unreachable.
    /// </para>
    /// </summary>
    private static void WriteTrackLimitRules(JsonObject conditions) =>
        conditions["Track Limits Rules"] = DefaultTrackLimitRules;

    /// <summary>
    /// 1 = Default on the game's own scale (0 disabled, 1 default, 2 strict, 3 relaxed), read off
    /// the <c>#</c> sibling key in <c>UserData\player\Settings.JSON</c>.
    /// </summary>
    private const int DefaultTrackLimitRules = 1;

    /// <summary>
    /// Writes each session's drawn weather curve, and the surface it starts on, onto the preset's
    /// <c>Weather</c> block.
    /// <para>
    /// <b>Only <c>Sky</c>, <c>RainChance</c>, and — for the rare session that authored one —
    /// <c>Temperature</c> are touched on the curve nodes.</b> Humidity, wind direction and wind
    /// speed are always left alone, and <c>Temperature</c> is too for every session that did not
    /// set one. All four are carrying the venue's real climate at this moment, put there by the
    /// track default preset this chain applied a few steps earlier: the career authorises the
    /// weather, the track supplies the climate.
    /// </para>
    /// <para>
    /// <c>Race Conditions["Weather"]</c> has to go to 4 (Scripted) alongside, or the per-node
    /// curve is dead content: the master switch's other settings decide the weather by themselves.
    /// </para>
    /// <para>
    /// Written into the preset rather than through <c>POST /rest/sessions/weather/…</c>, which
    /// would be dozens of separate writes for one weekend — against the "never loop a write
    /// endpoint" rule — and would then be overwritten by <c>applyPreset</c> anyway.
    /// </para>
    /// </summary>
    private void WriteWeather(JsonObject preset, JsonObject conditions, LmuWeekendSetupRequest request)
    {
        if (preset["Weather"] is not JsonObject weather) return;

        foreach (var (kind, sectionName, _) in WeatherSections)
        {
            if (weather[sectionName] is not JsonObject section) continue;

            var session = request.Sessions.LastOrDefault(candidate => candidate.Kind == kind);
            if (session is null) continue;

            if (section["Weather"] is JsonArray nodes)
            {
                for (var index = 0; index < nodes.Count && index < session.Weather.Count; index++)
                {
                    if (nodes[index] is not JsonObject node) continue;

                    node["Sky"] = (int)session.Weather[index].Sky;
                    node["RainChance"] = session.Weather[index].RainChance;
                    // Left alone for every other session — temperature stays the track's to supply
                    // almost everywhere.
                    if (session.Weather[index].Temperature is int temperature)
                        node["Temperature"] = temperature;
                }
            }

            WriteRoad(section, session.Road);
        }

        conditions["Weather"] = ScriptedWeather;
    }

    /// <summary>
    /// Writes the surface this session starts on into its <c>Road</c> block — the sibling of the
    /// curve, and a genuinely separate axis from it.
    /// <para>
    /// <c>WaterDepth</c> goes through <see cref="WaterDepths"/>. Note that <c>-0.01</c> is
    /// <em>not</em> the dry value however much it looks like one — it is the game's "Default",
    /// i.e. "you decide nothing, I will"; Dry is <c>0</c>, and the two are separate options.
    /// </para>
    /// </summary>
    private void WriteRoad(JsonObject section, LmuRoadState road)
    {
        if (section["Road"] is not JsonObject block) return;

        block["RealRoad"] = RealRoadPresets[(int)road.Rubber];
        block["WaterDepth"] = WaterDepthOverride ?? WaterDepths[(int)road.Water];
    }

    /// <summary>
    /// LMU's own <c>WaterDepth</c> value for each <see cref="LmuStandingWater"/> step, calibrated
    /// against a live game by writing a value and reading the label the game put on it back:
    /// <code>
    ///   -0.01 → "Default"          0.1  → "Slightly wet"
    ///    0    → "Dry"              0.2  → "Wet"
    ///    0.01 → "Damp"             0.5  → "Very wet"
    ///    0.05 → "Damp"             1.0  → "Extremely wet"
    /// </code>
    /// <para>
    /// The game's projection of this key is exactly <c>value × 100</c> — <c>0.2</c> reads back as
    /// <c>currentValue 20</c> — and the seven labels are buckets over that. <b>What the unit is
    /// remains unidentified</b>, which is why these four are chosen by the <em>label</em> the game
    /// gives them and not by magnitude — the label is the game describing its own state.
    /// </para>
    /// </summary>
    private static readonly double[] WaterDepths =
    [
        0.0,  // Dry
        0.05, // Damp
        0.2,  // Wet
        1.0,  // Flooded → "Extremely wet"
    ];

    /// <summary>
    /// LMU's own <c>RealRoad</c> vocabulary, indexed by <see cref="LmuTrackRubber"/>. The first two
    /// carry no <c>preset:</c> prefix because they are engine built-ins rather than files, and the
    /// game reads the whole set case-insensitively.
    /// </summary>
    private static readonly string[] RealRoadPresets =
    [
        "green",
        "natural",
        "preset:LIGHT.RRBIN",
        "preset:MEDIUM.RRBIN",
        "preset:HEAVY.RRBIN",
        "preset:SATURATED.RRBIN",
    ];


    /// <summary>
    /// 4 = Scripted on the game's own scale (0 sun, 1 cloud, 2 rain, 3 track default), the only
    /// setting under which the five-node curves are read at all.
    /// </summary>
    private const int ScriptedWeather = 4;

    /// <summary>
    /// How each session is spelled on the two faces of the same state: the preset writes
    /// <c>Qualifying</c> where <c>/rest/sessions/weather</c> reads <c>QUALIFY</c>.
    /// <para>
    /// Both spellings are kept in one table on purpose. Two endpoints carrying the same data under
    /// different field names, with the code only taught one set, is exactly how
    /// <c>getTracksInSeries</c> parsed 32 tracks as unowned for two rounds without erroring.
    /// </para>
    /// </summary>
    private static readonly (SessionKind Kind, string PresetSection, string EndpointKey)[] WeatherSections =
    [
        (SessionKind.Practice, "Practice", "PRACTICE"),
        (SessionKind.Qualifying, "Qualifying", "QUALIFY"),
        (SessionKind.Race, "Race", "RACE"),
    ];

    /// <summary>
    /// Tyre wear and fuel use, which is what keeps a compressed endurance race an endurance race.
    /// Both live in the preset for the same reason the length keys do: <c>applyPreset</c>
    /// overwrites anything set through <c>POST /rest/sessions/settings</c>.
    /// The shipped UI renders 1 as Realistic and other values as xN. Authored rules keep the
    /// two independent values; the legacy single multiplier is retained only for older profiles.
    /// </summary>
    private static void WriteWearMultipliers(JsonObject options, int wearMultiplier, LmuRaceRules? rules = null)
    {
        options["Tire Wear Multiplier"] = rules?.TyreMultiplier ?? wearMultiplier;
        options["Fuel Consumption Multiplier"] = rules?.FuelMultiplier ?? wearMultiplier;
    }

    private static int? SessionMinutes(LmuWeekendSetupRequest request, SessionKind kind) =>
        request.Sessions.LastOrDefault(session => session.Kind == kind) is { } session
            ? (int)Math.Round(session.Length.TotalMinutes)
            : null;

    private static long? ReadNativeSessionId(JsonNode? save) =>
        save?["uniqueSessionID"] is JsonValue value && value.TryGetValue<long>(out var id) && id > 0
            ? id : null;

    // ---- read-backs --------------------------------------------------------

    /// <summary>
    /// Reads the season back. The endpoint answers with a <em>bare string</em> rather than an
    /// object — the game's own UI treats it as one, stripping "wec" off it to build a display
    /// label.
    /// </summary>
    private async Task<LmuSettingCheck> ReadBackSeasonAsync(string season, CancellationToken cancellationToken)
    {
        var response = await _rest.PostJsonAsync(
            "/rest/sessions/Championship/getCurrentChampTemplate", null, cancellationToken).ConfigureAwait(false);

        // Quoted it parses as a JSON string; unquoted the raw body is already the answer.
        var actual = response.Json() is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : response.Body.Trim().Trim('"');

        return Compare("Season", season, actual,
            (expected, got) => string.Equals(expected, got, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<LmuSettingCheck> ReadBackTrackAsync(LmuAsset track, CancellationToken cancellationToken)
    {
        var state = await _rest.GetAsync("/navigation/state", cancellationToken).ConfigureAwait(false);
        var actual = state.Json()?["loadingStatus"]?["track"]?["track"]?.ToString();

        return Compare("Track", track.Name, actual, (expected, got) =>
            track.Matches(got) || track.ContainsName(got));
    }

    private async Task<LmuSettingCheck> ReadBackCarAsync(LmuAsset car, CancellationToken cancellationToken)
    {
        var state = await _rest.GetAsync("/navigation/state", cancellationToken).ConfigureAwait(false);

        // loadingData is a JSON document embedded as a *string*, so it needs a second parse.
        var loadingData = state.Json()?["loadingStatus"]?["loadingData"]?.ToString();
        var actual = TryParse(loadingData)?["selectedCar"]?["desc"]?.ToString();

        return Compare("Car", car.Name, actual, (expected, got) => car.Matches(got) || car.ContainsName(got));
    }

    /// <summary>
    /// Confirms the weekend really is scheduling the sessions the championship authorised, reading
    /// <c>GET /rest/sessions/amount</c> — the game's own session count, arrived at independently of
    /// the preset we just posted, and therefore worth more than re-reading our own write.
    /// <para>
    /// This reports rather than stops inside the bridge: the session amount is the game's own fact
    /// and the row is kept for the review table. The coordinator's KeyChecks nevertheless treats
    /// "Sessions" as a hard requirement — a missing, Mismatch or Unverified row fails setup after
    /// this report returns. Weather/Road/Participants remain report-only.
    /// </para>
    /// </summary>
    private async Task<LmuSettingCheck> ReadBackSessionsAsync(
        LmuWeekendSetupRequest request, CancellationToken cancellationToken)
    {
        var kinds = request.Sessions.Select(session => session.Kind).ToHashSet();
        var wanted = new (string Key, bool On)[]
        {
            ("PRACTICE", kinds.Contains(SessionKind.Practice)),
            ("QUALIFY", kinds.Contains(SessionKind.Qualifying)),
            ("RACE", kinds.Contains(SessionKind.Race)),
        };

        var expected = Describe(wanted.Where(entry => entry.On).Select(entry => entry.Key));

        var response = await _rest.GetAsync("/rest/sessions/amount", cancellationToken).ConfigureAwait(false);
        if (response.Json() is not JsonObject amounts)
            return new LmuSettingCheck("Sessions", expected, string.Empty, LmuCheckStatus.Unverified);

        var actual = Describe(wanted
            .Where(entry => amounts[entry.Key] is JsonValue value && value.TryGetValue<int>(out var count) && count > 0)
            .Select(entry => entry.Key));

        return new LmuSettingCheck("Sessions", expected, actual,
            expected == actual ? LmuCheckStatus.Verified : LmuCheckStatus.Mismatch);

        static string Describe(IEnumerable<string> keys)
        {
            var joined = string.Join(" + ", keys);
            return joined.Length == 0 ? "none" : joined;
        }
    }

    /// <summary>
    /// Confirms each authorised session's weather curve took, reading
    /// <c>GET /rest/sessions/weather</c> — the game's own view of the same state, computed
    /// independently of the preset we just posted, for the same reason the sessions check reads
    /// <c>/rest/sessions/amount</c>.
    /// <para>
    /// One row per session the weekend authorised, because <see cref="WriteWeather"/> writes one
    /// curve per session and a single RACE row cannot tell whether the other two arrived. Sessions
    /// the weekend did not authorise get no row.
    /// </para>
    /// <para>
    /// Only the sky ladder is compared. Rain chance rides along with it (the game zeroes it
    /// under a dry sky regardless of what was sent), and the ambient fields were never ours to
    /// claim — comparing what the track supplied against what we did not request would report a
    /// mismatch on every correct run.
    /// </para>
    /// </summary>
    private async Task<IReadOnlyList<LmuSettingCheck>> ReadBackWeatherAsync(
        LmuWeekendSetupRequest request, CancellationToken cancellationToken)
    {
        var authorised = new List<(string EndpointKey, LmuWeekendSession Session)>();
        foreach (var (kind, _, endpointKey) in WeatherSections)
        {
            if (request.Sessions.LastOrDefault(candidate => candidate.Kind == kind) is { Weather.Count: > 0 } session)
                authorised.Add((endpointKey, session));
        }

        if (authorised.Count == 0) return [];

        var response = await _rest.GetAsync("/rest/sessions/weather", cancellationToken).ConfigureAwait(false);
        var weather = response.Json() as JsonObject;

        return authorised
            .Select(entry => Compare(entry.EndpointKey, entry.Session, weather?[entry.EndpointKey]))
            .ToList();

        static LmuSettingCheck Compare(string endpointKey, LmuWeekendSession session, JsonNode? read)
        {
            var name = $"Weather ({endpointKey})";
            var expected = Describe(session.Weather.Select(node => (int)node.Sky));

            if (read is not JsonObject nodes)
                return new LmuSettingCheck(name, expected, string.Empty, LmuCheckStatus.Unverified);

            // The endpoint keys nodes by name, so read them in curve order rather than trusting
            // whatever order the object happens to serialise in.
            var actualNodes = new List<int>();
            foreach (var nodeName in WeatherNodeNames)
            {
                if (nodes[nodeName]?["WNV_SKY"]?["currentValue"] is JsonValue value
                    && value.TryGetValue<int>(out var sky))
                    actualNodes.Add(sky);
            }

            if (actualNodes.Count != session.Weather.Count)
                return new LmuSettingCheck(name, expected, Describe(actualNodes), LmuCheckStatus.Unverified);

            var actual = Describe(actualNodes);
            return new LmuSettingCheck(name, expected, actual,
                expected == actual ? LmuCheckStatus.Verified : LmuCheckStatus.Mismatch);
        }

        static string Describe(IEnumerable<int> skies) => string.Join(", ", skies);
    }

    /// <summary>
    /// The curve's node names as <c>/rest/sessions/weather</c> keys them — the same five points
    /// the preset carries as a plain array, in the same order.
    /// </summary>
    private static readonly string[] WeatherNodeNames =
        ["START", "NODE_25", "NODE_50", "NODE_75", "FINISH"];

    /// <summary>
    /// Reads the length off the re-requested preset rather than <c>SESSSET_race_timer</c> on
    /// <c>/rest/sessions/?</c>. The preset is what the official loader will actually consume, so
    /// it is the only read-back that proves the length took.
    /// </summary>
    private static LmuSettingCheck ReadBackLength(LmuWeekendSession? session, JsonObject? live)
    {
        if (session is null)
            return new LmuSettingCheck("Length", string.Empty, string.Empty, LmuCheckStatus.Unverified);

        var minutes = live?["Player"]?["Game Options"]?["Race Time"] is JsonValue value
                      && value.TryGetValue<double>(out var number)
            ? number
            : (double?)null;

        var expected = $"{session.Length.TotalMinutes:0.#} min";
        if (minutes is null) return new LmuSettingCheck("Length", expected, string.Empty, LmuCheckStatus.Unverified);

        var actual = $"{minutes.Value:0.#} min";
        var status = Math.Abs(minutes.Value - session.Length.TotalMinutes) <= 0.5
            ? LmuCheckStatus.Verified
            : LmuCheckStatus.Mismatch;

        return new LmuSettingCheck("Length", expected, actual, status);
    }

    /// <summary>
    /// Confirms each authorised session's surface survived <c>applyPreset</c>, off the same
    /// re-requested preset the length is read from.
    /// <para>
    /// Read from the preset rather than from <c>SESSSET_{pract1,qual1,race}_realroad_init</c> on
    /// <c>/rest/sessions/?</c> — the opposite of what the weather check does, and permanently so.
    /// Those keys carry no stable value to compare against.
    /// </para>
    /// <para>
    /// Standing water gets its own row rather than sharing the rubber one: they are separate
    /// keys that can independently fail to take.
    /// </para>
    /// </summary>
    private IReadOnlyList<LmuSettingCheck> ReadBackRoad(LmuWeekendSetupRequest request, JsonObject? live)
    {
        var checks = new List<LmuSettingCheck>();

        foreach (var (kind, sectionName, endpointKey) in WeatherSections)
        {
            if (request.Sessions.LastOrDefault(candidate => candidate.Kind == kind) is not { } session)
                continue;

            var road = live?["Weather"]?[sectionName]?["Road"];
            var expected = RealRoadPresets[(int)session.Road.Rubber];
            var actual = road?["RealRoad"]?.GetValue<string>();

            checks.Add(Compare($"Road ({endpointKey})", expected, actual,
                (want, got) => string.Equals(want, got, StringComparison.OrdinalIgnoreCase)));

            var sent = WaterDepthOverride ?? WaterDepths[(int)session.Road.Water];
            var depth = road?["WaterDepth"] is JsonValue value && value.TryGetValue<double>(out var number)
                ? number
                : (double?)null;

            checks.Add(new LmuSettingCheck($"Standing water ({endpointKey})",
                sent.ToString("0.###"), depth?.ToString("0.###") ?? string.Empty,
                depth is null ? LmuCheckStatus.Unverified
                    // The game stores this as a float, so a round trip through JSON comes back a
                    // few ulps off what was sent — -0.01 reads as -0.009999999776482582.
                    : Math.Abs(depth.Value - sent) < 1e-6 ? LmuCheckStatus.Verified
                    : LmuCheckStatus.Mismatch));
        }

        return checks;
    }

    private static LmuSettingCheck Compare(string name, string expected, string? actual, Func<string, string, bool> matches) =>
        string.IsNullOrWhiteSpace(actual)
            ? new LmuSettingCheck(name, expected, string.Empty, LmuCheckStatus.Unverified)
            : new LmuSettingCheck(name, expected, actual,
                matches(expected, actual) ? LmuCheckStatus.Verified : LmuCheckStatus.Mismatch);

    // ---- helpers -----------------------------------------------------------

    private static double? ReadSettingValue(JsonNode? settings, string setting) =>
        settings?[setting]?["currentValue"] is JsonValue value && value.TryGetValue<double>(out var number)
            ? number
            : null;

    /// <summary>Retries a POST while the game answers 400, which after a race means "cooling down".</summary>
    private async Task<LmuRestClient.Response?> PostThroughCooldownAsync(
        string path, JsonNode? payload, List<LmuSetupStep> steps, string stepName, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < CooldownRetryAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var response = await _rest.PostJsonAsync(path, payload?.DeepClone(), cancellationToken).ConfigureAwait(false);
            if (response.IsSuccess)
            {
                var note = attempt == 0 ? $"HTTP {response.StatusCode}" : $"HTTP {response.StatusCode} after {attempt} cooldown retries";
                steps.Add(new LmuSetupStep(stepName, true, note));
                return response;
            }

            if (response.StatusCode != 400)
            {
                steps.Add(new LmuSetupStep(stepName, false, $"HTTP {response.StatusCode}: {response.Body}"));
                return null;
            }

            await Task.Delay(CooldownRetryDelay, cancellationToken).ConfigureAwait(false);
        }

        steps.Add(new LmuSetupStep(stepName, false,
            $"Still HTTP 400 after {CooldownRetryAttempts * CooldownRetryDelay.TotalSeconds:0} s of post-race cooldown"));
        return null;
    }

    private static JsonNode? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonNode.Parse(json); }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static LmuWeekendSetupReport Fail(List<LmuSetupStep> steps, List<LmuSettingCheck> checks) =>
        new(Ok: false, steps, checks);
}
