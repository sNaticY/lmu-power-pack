using System.Buffers;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using LMUPowerPack.Domain;

namespace LMUPowerPack.Telemetry;

/// <summary>
/// Turns one closed local recording into a durable, lower-bound star proof. This is deliberately
/// independent of the capture HUD and of XML/safety settlement: it streams the raw summary and
/// JSONL frame file, hashes the exact frame bytes while parsing, verifies full binding/identity/
/// coverage/sampling, and only then evaluates genuine same-class same-lap overtakes and conservative
/// passage-time following. Only three frames and a bounded following history are retained; a
/// full-length race is never materialized as a byte array plus an object graph.
/// Any missing, ambiguous or discontinuous evidence returns null (Unknown).
/// </summary>
public sealed class TelemetryGoalProofReader(TelemetryRecordingStore store) : ITelemetryGoalProofReader
{
    /// <summary>The capture target is ~20 Hz; more than this between sim timestamps is a hole.</summary>
    internal const double MaximumSampleGapSeconds = 0.5;

    /// <summary>Two cars whose scoring progress crosses must also be physically at the same place.
    /// This rejects pits/garage, rejoin and teleport artefacts rather than inventing a pass.</summary>
    private const double OvertakeProximityMetres = 50;

    private const double Tolerance = 1e-6;

    /// <summary>Unwrapped progress is accumulated in double precision; this only absorbs arithmetic
    /// noise when the player and rival pass the exact same sampled position, not a measurable gap.</summary>
    private const double ProgressTolerance = 1e-9;

    /// <summary>Results can be opened just before the capture loop closes the final segment.</summary>
    private const int FinalizationAttempts = 6;
    private static readonly TimeSpan FinalizationDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>One JSONL frame is small (well under 1 MB); this caps a hostile line without a
    /// full-file allocation. The raw file is streamed and hashed incrementally.</summary>
    private const int MaximumFrameLineBytes = 2_000_000;

    /// <summary>Following needs only the historical rival samples that can still satisfy the largest
    /// authored gap. A generous cap bounds memory for absurd/malicious thresholds; longer actual gaps
    /// simply remain unproven (Unknown), never a false failure.</summary>
    private const double MaximumFollowingHistorySeconds = 600;

    private const int MaximumHistoryIdentities = 1024;
    private const long MaximumHistorySamples = 1_000_000;
    private const int MaximumVehiclesPerFrame = 256;
    private const int MaximumOvertakeSlots = 4096;

    public async Task<TelemetryGoalProof?> ReadAsync(TelemetryGoalProofRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidRequest(request)) return null;
        var candidate = await FindUniqueRecordingAsync(request, cancellationToken).ConfigureAwait(false);
        if (candidate is not { } found) return null;
        if (!ValidSummary(found.Summary, found.DirectoryPath)) return null;

        var analyzer = new FrameStreamAnalyzer(found.Summary, request);
        FrameStreamResult? streaming;
        try
        {
            streaming = await ReadFramesAsync(Path.Combine(found.DirectoryPath, "frames.jsonl"), analyzer,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
        if (streaming is not { Length: > 0 } streamed) return null;
        if (!analyzer.Finish(out var overtakes, out var decisive, out var following)) return null;

        return new(
            TelemetryGoalProof.CurrentVersion,
            request.Binding,
            request.ExecutionFingerprint,
            found.Summary.RecordingId,
            Hash(found.SummaryBytes),
            found.SummaryBytes.LongLength,
            streamed.Sha256,
            streamed.Length,
            Complete: true,
            overtakes,
            decisive,
            following) { Services = analyzer.Services };
    }

    private static bool IsValidRequest(TelemetryGoalProofRequest request)
    {
        if (request?.Binding is not { } binding || request.ExpectedIdentity is not { } identity
            || string.IsNullOrWhiteSpace(request.ExecutionFingerprint))
            return false;
        if (binding.Kind != SessionKind.Race || binding.NativeSessionId <= 0
            || string.IsNullOrWhiteSpace(binding.CareerId) || string.IsNullOrWhiteSpace(binding.EventId)
            || string.IsNullOrWhiteSpace(binding.AttemptId) || string.IsNullOrWhiteSpace(binding.StageId)
            || string.IsNullOrWhiteSpace(binding.SessionId) || string.IsNullOrWhiteSpace(binding.RunId)
            || string.IsNullOrWhiteSpace(binding.ContentSha256))
            return false;
        if (string.IsNullOrWhiteSpace(identity.PlayerName) || string.IsNullOrWhiteSpace(identity.VehicleFile)
            || string.IsNullOrWhiteSpace(identity.CarAssetId) || string.IsNullOrWhiteSpace(identity.CarClass)
            || string.IsNullOrWhiteSpace(identity.TrackAssetId)
            || identity.TrackNames.IsDefaultOrEmpty
            || identity.TrackNames.Any(string.IsNullOrWhiteSpace))
            return false;
        if (request.FollowingGoals.IsDefault) return false;
        var goalIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var goal in request.FollowingGoals)
        {
            if (goal is null || string.IsNullOrWhiteSpace(goal.GoalId) || !goalIds.Add(goal.GoalId)
                || !double.IsFinite(goal.MaximumGapSeconds) || goal.MaximumGapSeconds <= 0
                || !double.IsFinite(goal.MinimumDurationSeconds) || goal.MinimumDurationSeconds <= 0)
                return false;
        }
        return true;
    }

    private static bool ValidSummary(TelemetrySummary summary, string directoryPath) =>
        summary.Version == 1 && summary.State == "Closed" && summary.Complete && !summary.HasGaps
        && summary.EndedAtUtc is not null
        && string.Equals(summary.RecordingId, Path.GetFileName(directoryPath), StringComparison.Ordinal);

    /// <summary>
    /// A race result can be opened before the capture loop has seen the final phase and closed the
    /// file. Poll briefly for a flushed complete segment; never stitch or return an open segment.
    /// A single complete full-session recording is unambiguous even if earlier/later partial
    /// segments for the same binding exist; two complete recordings are ambiguous.
    /// </summary>
    private async Task<RecordingCandidate?> FindUniqueRecordingAsync(TelemetryGoalProofRequest request,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(store.DirectoryPath)) return null;
        for (var attempt = 0; attempt < FinalizationAttempts; attempt++)
        {
            var matches = await FindMatchingRecordingsAsync(request, cancellationToken).ConfigureAwait(false);
            if (matches is null) return null;
            var complete = matches.Where(candidate => candidate.Summary is
                { Version: 1, State: "Closed", Complete: true, HasGaps: false, EndedAtUtc: not null })
                .ToArray();
            if (complete.Length > 1) return null;
            if (complete.Length == 1) return complete[0];
            if (attempt + 1 < FinalizationAttempts)
                await Task.Delay(FinalizationDelay, cancellationToken).ConfigureAwait(false);
        }
        return null;
    }

    private async Task<List<RecordingCandidate>?> FindMatchingRecordingsAsync(
        TelemetryGoalProofRequest request, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(store.DirectoryPath)) return [];
        string[] summaryPaths;
        try
        {
            summaryPaths = Directory.EnumerateFiles(store.DirectoryPath, "summary.json",
                SearchOption.AllDirectories).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        var matches = new List<RecordingCandidate>();
        foreach (var summaryPath in summaryPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] summaryBytes;
            TelemetrySummary? summary;
            try
            {
                var info = new FileInfo(summaryPath);
                if (info.Length <= 0 || info.Length > 1_000_000) continue;
                summaryBytes = await File.ReadAllBytesAsync(summaryPath, cancellationToken).ConfigureAwait(false);
                summary = JsonSerializer.Deserialize<TelemetrySummary>(summaryBytes, TelemetryRecordingStore.Json);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                           or NotSupportedException or ArgumentException)
            {
                continue;
            }
            if (summary is not { Version: 1 } || summary.Binding != request.Binding) continue;
            var directory = Path.GetDirectoryName(summaryPath);
            if (directory is null || !string.Equals(Path.GetFileName(directory), summary.RecordingId,
                    StringComparison.Ordinal))
                return null; // A matching binding in an unidentifiable directory is ambiguous evidence.
            matches.Add(new(directory, summaryBytes, summary));
        }
        return matches;
    }

    private sealed record RecordingCandidate(string DirectoryPath, byte[] SummaryBytes, TelemetrySummary Summary);

    private readonly record struct FrameStreamResult(long Length, string Sha256);

    /// <summary>
    /// Streams JSONL bytes through an incremental SHA-256, splits one bounded line at a time, parses
    /// one frame, and hands it to the analyzer. No raw byte array or complete frame list is retained.
    /// </summary>
    private static async Task<FrameStreamResult?> ReadFramesAsync(string path, FrameStreamAnalyzer analyzer,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) return null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.SequentialScan);
        var initialLength = stream.Length;
        if (initialLength <= 0) return null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var line = new MemoryStream(16 * 1024);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        long bytesRead = 0;
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0) break;
                bytesRead += read;
                hash.AppendData(buffer, 0, read);
                var start = 0;
                for (var i = 0; i < read; i++)
                {
                    if (buffer[i] != (byte)'\n') continue;
                    line.Write(buffer, start, i - start);
                    if (line.Length > MaximumFrameLineBytes
                        || !ProcessLine(line, analyzer, cancellationToken))
                        return null;
                    line.SetLength(0);
                    start = i + 1;
                }
                if (start < read)
                {
                    line.Write(buffer, start, read - start);
                    if (line.Length > MaximumFrameLineBytes) return null;
                }
            }
            if (line.Length > 0)
            {
                if (line.Length > MaximumFrameLineBytes
                    || !ProcessLine(line, analyzer, cancellationToken))
                    return null;
            }
            if (bytesRead != initialLength || stream.Length != initialLength) return null;
            return new(bytesRead, Convert.ToHexString(hash.GetHashAndReset()));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool ProcessLine(MemoryStream line, FrameStreamAnalyzer analyzer,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var span = new ReadOnlySpan<byte>(line.GetBuffer(), 0, checked((int)line.Length));
        if (span.Length > 0 && span[^1] == (byte)'\r') span = span[..^1];
        if (span.Length == 0) return false;
        TelemetryFrame? frame;
        try
        {
            frame = JsonSerializer.Deserialize<TelemetryFrame>(span, TelemetryRecordingStore.Json);
        }
        catch (JsonException)
        {
            return false;
        }
        return frame is not null && analyzer.Accept(frame);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private readonly record struct SlotIdentity(int Id, string Driver, string VehicleFile, string Class,
        string SteamId);

    private readonly record struct HistorySample(double Time, double Progress, bool Green,
        bool OnTrack, bool Yellow, bool Active, sbyte Control);

    private sealed class History
    {
        private readonly List<HistorySample> samples = [];
        private int start;

        internal int Count => samples.Count - start;
        internal HistorySample this[int index] => samples[start + index];
        internal void Add(HistorySample sample) => samples.Add(sample);

        internal int Trim(double minimumTime)
        {
            var previousStart = start;
            while (start < samples.Count && samples[start].Time < minimumTime) start++;
            var removed = start - previousStart;
            if (start == samples.Count)
            {
                samples.Clear();
                start = 0;
            }
            else if (start > 512 && start * 2 > samples.Count)
            {
                samples.RemoveRange(0, start);
                start = 0;
            }
            return removed;
        }
    }

    private sealed record HistoryKey(int Id, SlotIdentity Identity);

    private sealed class RivalRun
    {
        internal double LastEnd;
        internal double Duration;
    }

    private sealed class FollowingState(TelemetryFollowingGoal goal)
    {
        internal TelemetryFollowingGoal Goal { get; } = goal;
        internal Dictionary<HistoryKey, RivalRun> Runs { get; } = new();
        internal double Longest { get; set; }
        internal void ClearRuns() => Runs.Clear();
    }

    /// <summary>
    /// One-pass bounded analyzer. It retains only first/previous/current frames for triplet
    /// confirmation, bounded per-rival history for following, and rolling identity/crossing state.
    /// </summary>
    private sealed class ProgressState
    {
        internal SlotIdentity Identity;
        internal double Progress;
        internal double LastDistance;
    }

    private sealed class FrameStreamAnalyzer
    {
        private const int MaximumProgressSlots = 4096;

        private readonly TelemetrySummary summary;
        private readonly TelemetryGoalProofRequest request;
        private readonly ImmutableArray<FollowingState> following;
        private readonly Dictionary<HistoryKey, History>? histories;
        private readonly Dictionary<int, ProgressState> progressStates = new();
        private readonly double historyWindow;
        private readonly OvertakeAccumulator overtakes = new();
        private readonly TelemetryServiceAnalyzer services = new();
        internal TelemetryServiceProof? Services => services.Proof;

        private TelemetryFrame? first;
        private TelemetryFrame? previous;
        private TelemetryFrame? current;
        private Dictionary<int, double>? previousProgress;
        private Dictionary<int, double>? currentProgress;
        private SlotIdentity? playerIdentity;
        private int playerId = -1;
        private long samples;
        private long drivingSamples;
        private long historySamples;
        private bool sawGreen;

        internal FrameStreamAnalyzer(TelemetrySummary summary, TelemetryGoalProofRequest request)
        {
            this.summary = summary;
            this.request = request;
            following = request.FollowingGoals.OrderBy(goal => goal.GoalId, StringComparer.Ordinal)
                .Select(goal => new FollowingState(goal)).ToImmutableArray();
            if (following.Length > 0)
            {
                var maximumGap = following.Max(state => state.Goal.MaximumGapSeconds);
                historyWindow = Math.Min(maximumGap, MaximumFollowingHistorySeconds)
                    + MaximumSampleGapSeconds + Tolerance;
                histories = new();
            }
        }

        internal bool Accept(TelemetryFrame frame)
        {
            if (frame is null) return false;
            if (current is { } endingFrame
                && (endingFrame.Phase is 7 or 8 || endingFrame.SessionEnded || endingFrame.Unloaded))
                return false; // More samples after the end are not one closed recording.
            if (frame.Unloaded) return false;

            if (first is null)
            {
                first = frame;
                if (frame.Phase > 4) return false; // Late-start evidence cannot prove the beginning.
                if (frame.NativeSession is < 10 or > 13
                    || frame.NativeSession != summary.NativeSession) return false;
                if (!string.Equals(summary.Track, frame.Track, StringComparison.Ordinal)
                    || summary.StartedAtUtc != frame.CapturedAtUtc
                    || Math.Abs(summary.FirstSessionSeconds - frame.SessionSeconds) > Tolerance)
                    return false;
            }
            else
            {
                var last = current!;
                var dt = frame.SessionSeconds - last.SessionSeconds;
                if (!(dt >= 0) || dt > MaximumSampleGapSeconds) return false;
                if (last.InRealtime && frame.InRealtime
                    && last.Player is not null && frame.Player is not null)
                {
                    var playerDelta = frame.Player.ElapsedSeconds - last.Player.ElapsedSeconds;
                    if (!(playerDelta >= 0) || playerDelta > MaximumSampleGapSeconds) return false;
                }
            }

            if (frame.GameVersion <= 0 || frame.Phase > 9 || !double.IsFinite(frame.SessionSeconds)
                || !double.IsFinite(frame.TrackLength) || frame.TrackLength <= 0 || !float.IsFinite(frame.StartTime)
                || string.IsNullOrWhiteSpace(frame.Track) || !ExpectedTrack(frame.Track, request.ExpectedIdentity)
                || frame.Vehicles is null || frame.Vehicles.Length is 0 or > MaximumVehiclesPerFrame)
                return false;
            if (!string.Equals(frame.Track, first.Track, StringComparison.Ordinal)
                || frame.NativeSession != first.NativeSession || frame.StartTime != first.StartTime
                || Math.Abs(frame.TrackLength - first.TrackLength) > Tolerance)
                return false;

            var playerVehicles = frame.Vehicles
                .Where(vehicle => vehicle is not null && vehicle.IsPlayer).ToArray();
            if (playerVehicles.Length != 1) return false;
            var player = playerVehicles[0];
            if (frame.InRealtime && frame.Player is null) return false;
            if (frame.Player is { } telemetry
                && (telemetry.VehicleId != player.Id || telemetry.Position is null
                    || !double.IsFinite(telemetry.ElapsedSeconds) || !double.IsFinite(telemetry.Position.X)
                    || !double.IsFinite(telemetry.Position.Y) || !double.IsFinite(telemetry.Position.Z)
                    || (frame.InRealtime && Math.Abs(telemetry.ElapsedSeconds - frame.SessionSeconds) > 1)))
                return false;
            var slotIds = new HashSet<int>();
            foreach (var vehicle in frame.Vehicles)
            {
                if (vehicle is null || vehicle.Driver is null || vehicle.VehicleFile is null
                    || vehicle.Class is null || vehicle.DriverSteamId is null || vehicle.Position is null
                    || vehicle.Id < 0 || !slotIds.Add(vehicle.Id)
                    || vehicle.CompletedLaps < 0 || !double.IsFinite(vehicle.LapDistance)
                    || !double.IsFinite(vehicle.Position.X) || !double.IsFinite(vehicle.Position.Y)
                    || !double.IsFinite(vehicle.Position.Z))
                    return false;
            }

            var identity = Identify(player);
            if (string.IsNullOrWhiteSpace(identity.Driver) || string.IsNullOrWhiteSpace(identity.VehicleFile)
                || string.IsNullOrWhiteSpace(identity.Class))
                return false;
            if (playerIdentity is { } expected)
            {
                if (expected != identity) return false;
            }
            else
            {
                playerIdentity = identity;
                playerId = identity.Id;
                if (!FrozenIdentityMatches(identity, request.ExpectedIdentity)) return false;
            }

            var nextProgress = TrackProgress(frame);
            if (nextProgress is null) return false;
            samples++;
            if (frame.InRealtime && frame.Player is not null) drivingSamples++;
            sawGreen |= IsGreenRace(frame);

            if (histories is not null)
            {
                if (!AddHistory(frame, nextProgress)) return false;
                TrimHistory(frame.SessionSeconds);
                if (current is not null && currentProgress is not null
                    && !EvaluateFollowing(current, currentProgress, frame, nextProgress))
                    return false;
            }

            services.Accept(frame, player);
            overtakes.AcceptFrame(frame);
            if (previous is not null && current is not null
                && previousProgress is not null && currentProgress is not null)
                overtakes.Evaluate(previous, previousProgress, current, currentProgress, frame, nextProgress,
                    playerId);

            previous = current;
            previousProgress = currentProgress;
            current = frame;
            currentProgress = nextProgress;
            return true;
        }

        /// <summary>
        /// Maintains continuous, unwrapped per-car progress from observed lap-distance movement.
        /// CompletedLaps is only used to seed a newly seen car; counter updates at the start/finish
        /// line never reset the relationship. A wrap is a large negative distance jump, including
        /// the normal start line crossing after a close pair has temporarily different counters.
        /// </summary>
        private Dictionary<int, double>? TrackProgress(TelemetryFrame frame)
        {
            var progress = new Dictionary<int, double>(frame.Vehicles!.Length);
            foreach (var vehicle in frame.Vehicles)
            {
                var identity = Identify(vehicle);
                if (!progressStates.TryGetValue(vehicle.Id, out var state) || state.Identity != identity)
                {
                    if (progressStates.Count >= MaximumProgressSlots) return null;
                    state = new()
                    {
                        Identity = identity,
                        Progress = vehicle.CompletedLaps + vehicle.LapDistance / frame.TrackLength,
                        LastDistance = vehicle.LapDistance
                    };
                    progressStates[vehicle.Id] = state;
                }
                else
                {
                    var delta = vehicle.LapDistance - state.LastDistance;
                    state.Progress += delta < -frame.TrackLength / 2
                        ? 1 + delta / frame.TrackLength
                        : delta / frame.TrackLength;
                    state.LastDistance = vehicle.LapDistance;
                }
                progress[vehicle.Id] = state.Progress;
            }
            return progress;
        }

        internal bool Finish(out int overtakes, out bool decisive,
            out ImmutableArray<TelemetryGoalFollowing> followingProof)
        {
            overtakes = 0;
            decisive = false;
            followingProof = default;
            if (first is null || current is null || samples < 3 || summary.Samples != samples
                || summary.DrivingSamples != drivingSamples || !sawGreen
                || (!current.SessionEnded && current.Phase != 8)
                || Math.Abs(summary.LastSessionSeconds - current.SessionSeconds) > Tolerance
                || Math.Abs(summary.FirstSessionSeconds - first.SessionSeconds) > Tolerance
                || !string.Equals(summary.Track, first.Track, StringComparison.Ordinal)
                || summary.NativeSession != first.NativeSession)
                return false;

            if (previous is not null && previousProgress is not null && currentProgress is not null)
                this.overtakes.Evaluate(previous, previousProgress, current, currentProgress, null, null,
                    playerId);
            overtakes = this.overtakes.Count;
            decisive = !this.overtakes.Uncertain;
            followingProof = this.following.Select(state => new TelemetryGoalFollowing(state.Goal.GoalId,
                state.Goal.MaximumGapSeconds, state.Longest,
                Decisive: state.Longest >= state.Goal.MinimumDurationSeconds)).ToImmutableArray();
            return true;
        }

        private bool AddHistory(TelemetryFrame frame, IReadOnlyDictionary<int, double> progress)
        {
            foreach (var vehicle in frame.Vehicles!)
            {
                if (vehicle.IsPlayer || vehicle.Id == playerId) continue;
                if (string.IsNullOrWhiteSpace(vehicle.Class) || string.IsNullOrWhiteSpace(vehicle.Driver)
                    || string.IsNullOrWhiteSpace(vehicle.VehicleFile)
                    || !progress.TryGetValue(vehicle.Id, out var vehicleProgress))
                    continue;
                var key = new HistoryKey(vehicle.Id, Identify(vehicle));
                if (!histories!.TryGetValue(key, out var history))
                {
                    if (histories.Count >= MaximumHistoryIdentities) return false;
                    histories[key] = history = new();
                }
                history.Add(new(frame.SessionSeconds, vehicleProgress, IsGreenRace(frame), OnTrack(vehicle),
                    UnderCaution(frame, vehicle), IsRacing(vehicle.FinishStatus), vehicle.Control));
                historySamples++;
                if (historySamples > MaximumHistorySamples) return false;
            }
            return true;
        }

        private void TrimHistory(double now)
        {
            var minimumTime = now - historyWindow;
            List<HistoryKey>? remove = null;
            foreach (var (key, history) in histories!)
            {
                historySamples -= history.Trim(minimumTime);
                if (history.Count == 0) (remove ??= []).Add(key);
            }
            if (remove is null) return;
            foreach (var key in remove) histories.Remove(key);
        }

        private bool EvaluateFollowing(TelemetryFrame frame, IReadOnlyDictionary<int, double> progress,
            TelemetryFrame next, IReadOnlyDictionary<int, double> nextProgress)
        {
            var player = PlayerVehicle(frame);
            var nextPlayer = PlayerVehicle(next);
            var time = frame.SessionSeconds;
            var nextTime = next.SessionSeconds;
            var interval = nextTime - time;
            var startProgress = player is not null && progress.TryGetValue(player.Id, out var playerStart)
                ? playerStart : 0;
            var endProgress = nextPlayer is not null && nextProgress.TryGetValue(nextPlayer.Id, out var playerEnd)
                ? playerEnd : 0;
            var playerIntervalValid = player is not null && nextPlayer is not null
                && player.Id == playerId && nextPlayer.Id == playerId
                && CanRace(frame, player, true) && CanRace(next, nextPlayer, true)
                && endProgress > startProgress;
            if (!playerIntervalValid)
            {
                foreach (var state in following) state.ClearRuns();
                return true;
            }
            if (!(interval > 0)) return true; // Duplicate simulation timestamps never add time.

            foreach (var state in following)
            {
                var maximumGap = state.Goal.MaximumGapSeconds;
                var seen = new HashSet<HistoryKey>();
                foreach (var rival in frame.Vehicles!.Where(vehicle => !vehicle.IsPlayer && vehicle.Id != playerId))
                {
                    if (string.IsNullOrWhiteSpace(rival.Class)
                        || !string.Equals(rival.Class, player!.Class, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var key = new HistoryKey(rival.Id, Identify(rival));
                    if (!seen.Add(key)) continue;
                    if (string.IsNullOrWhiteSpace(key.Identity.Driver)
                        || string.IsNullOrWhiteSpace(key.Identity.VehicleFile))
                        continue;
                    var rivalNext = FindVehicle(next, rival.Id);
                    if (rivalNext is null || Identify(rivalNext) != key.Identity
                        || !string.Equals(rivalNext.Class, player.Class, StringComparison.OrdinalIgnoreCase)
                        || !CanRace(next, rivalNext, false)
                        || !progress.TryGetValue(rival.Id, out var rivalStart)
                        || !nextProgress.TryGetValue(rivalNext.Id, out var rivalEnd)
                        || !histories!.TryGetValue(key, out var history))
                    {
                        state.Runs.Remove(key);
                        continue;
                    }
                    var lapStart = SameRacingLap(player, rival, startProgress, rivalStart, frame.TrackLength);
                    var lapEnd = SameRacingLap(nextPlayer!, rivalNext, endProgress, rivalEnd, next.TrackLength);
                    if (lapStart != RacingLapStatus.Same || lapEnd != RacingLapStatus.Same)
                    {
                        state.Runs.Remove(key);
                        continue;
                    }
                    // The rival must remain ahead at both ends of the player interval and must not
                    // reverse (a car that was ahead and drops behind cannot be credited following).
                    if (!(rivalStart > endProgress) || !(rivalEnd > endProgress)
                        || rivalEnd < rivalStart - Tolerance)
                    {
                        state.Runs.Remove(key);
                        continue;
                    }
                    var upper = UpperBound(history, time);
                    if (upper < 0)
                    {
                        state.Runs.Remove(key);
                        continue;
                    }
                    var passage = Passage(history, upper, time, startProgress, maximumGap);
                    if (passage < 0 || nextTime - history[passage].Time > maximumGap + Tolerance
                        || !ContinuousPassage(history, passage, upper))
                    {
                        state.Runs.Remove(key);
                        continue;
                    }
                    if (state.Runs.TryGetValue(key, out var run) && Math.Abs(run.LastEnd - time) <= Tolerance)
                    {
                        run.Duration += interval;
                        run.LastEnd = nextTime;
                    }
                    else
                    {
                        state.Runs[key] = new() { Duration = interval, LastEnd = nextTime };
                    }
                    if (state.Runs[key].Duration > state.Longest) state.Longest = state.Runs[key].Duration;
                }
            }
            return true;
        }
    }

    private sealed class OvertakeAccumulator
    {
        internal int Count;
        internal bool Uncertain;
        private readonly Dictionary<int, SlotIdentity> slots = new();
        private const int MaximumSlots = MaximumOvertakeSlots;

        internal void AcceptFrame(TelemetryFrame frame)
        {
            if (!IsGreenRace(frame)) return;
            var player = PlayerVehicle(frame);
            if (player is null || player.Control != 0) Uncertain = true;
            var frameIdentities = new HashSet<string>(StringComparer.Ordinal);
            foreach (var vehicle in frame.Vehicles!)
            {
                if (vehicle.IsPlayer) continue;
                var identity = Identify(vehicle);
                if (string.IsNullOrWhiteSpace(identity.Driver) || string.IsNullOrWhiteSpace(identity.VehicleFile)
                    || string.IsNullOrWhiteSpace(identity.Class))
                {
                    Uncertain = true;
                    continue;
                }
                if (slots.TryGetValue(identity.Id, out var previous))
                {
                    if (previous != identity) Uncertain = true;
                }
                else if (slots.Count < MaximumSlots)
                {
                    slots[identity.Id] = identity;
                }
                else
                {
                    Uncertain = true;
                }
                if (!frameIdentities.Add(DriverKey(identity))) Uncertain = true;
            }
        }

        internal void Evaluate(TelemetryFrame previousFrame,
            IReadOnlyDictionary<int, double> previousProgress, TelemetryFrame middleFrame,
            IReadOnlyDictionary<int, double> middleProgress, TelemetryFrame? nextFrame,
            IReadOnlyDictionary<int, double>? nextProgress, int playerId)
        {
            if (!IsGreenRace(previousFrame) || !IsGreenRace(middleFrame)) return;
            var previousPlayer = PlayerVehicle(previousFrame);
            var middlePlayer = PlayerVehicle(middleFrame);
            if (previousPlayer is null || middlePlayer is null
                || previousPlayer.Id != playerId || middlePlayer.Id != playerId
                || !previousProgress.TryGetValue(previousPlayer.Id, out var playerBefore)
                || !middleProgress.TryGetValue(middlePlayer.Id, out var playerAfter))
                return;
            if (!CanRace(previousFrame, previousPlayer, true)
                || !CanRace(middleFrame, middlePlayer, true))
                return;
            if (!(playerAfter > playerBefore)) return;
            var timeAdvanced = middleFrame.SessionSeconds > previousFrame.SessionSeconds;

            foreach (var rivalAfter in middleFrame.Vehicles!)
            {
                if (rivalAfter.IsPlayer || rivalAfter.Id == playerId) continue;
                var rivalIdentity = Identify(rivalAfter);
                if (string.IsNullOrWhiteSpace(rivalIdentity.Class))
                {
                    Uncertain = true;
                    continue;
                }
                if (!string.Equals(rivalAfter.Class, middlePlayer.Class, StringComparison.OrdinalIgnoreCase))
                    continue; // A different class is not a same-class overtake.
                var rivalBefore = FindVehicle(previousFrame, rivalAfter.Id);
                if (rivalBefore is null) continue;
                if (Identify(rivalBefore) != rivalIdentity) { Uncertain = true; continue; }
                if (!string.Equals(rivalBefore.Class, previousPlayer.Class, StringComparison.OrdinalIgnoreCase)
                    || !CanRace(previousFrame, rivalBefore, false))
                    continue;
                if (!CanRace(middleFrame, rivalAfter, false)
                    || !previousProgress.TryGetValue(rivalBefore.Id, out var rivalProgressBefore)
                    || !middleProgress.TryGetValue(rivalAfter.Id, out var rivalProgressAfter))
                    continue;
                if (!(playerBefore < rivalProgressBefore && playerAfter > rivalProgressAfter))
                    continue; // No on-track progress crossing; a Place change alone is not an overtake.

                // A crossing exists. Decide whether it is countable or merely unresolved.
                if (!timeAdvanced) { Uncertain = true; continue; }
                if (!(rivalProgressAfter > rivalProgressBefore)) { Uncertain = true; continue; }
                var beforeLap = SameRacingLap(previousPlayer, rivalBefore, playerBefore,
                    rivalProgressBefore, previousFrame.TrackLength);
                if (beforeLap == RacingLapStatus.Different) continue;
                if (beforeLap == RacingLapStatus.Ambiguous) { Uncertain = true; continue; }
                var afterLap = SameRacingLap(middlePlayer, rivalAfter, playerAfter,
                    rivalProgressAfter, middleFrame.TrackLength);
                if (afterLap == RacingLapStatus.Different) continue;
                if (afterLap == RacingLapStatus.Ambiguous) { Uncertain = true; continue; }
                if (Distance(rivalBefore, previousPlayer) > OvertakeProximityMetres
                    || Distance(rivalAfter, middlePlayer) > OvertakeProximityMetres)
                {
                    Uncertain = true;
                    continue;
                }
                if (nextFrame is null || nextProgress is null) { Uncertain = true; continue; }
                var nextPlayer = PlayerVehicle(nextFrame);
                var rivalNext = FindVehicle(nextFrame, rivalAfter.Id);
                if (nextPlayer is null || rivalNext is null || !IsGreenRace(nextFrame)
                    || !CanRace(nextFrame, nextPlayer, true) || !CanRace(nextFrame, rivalNext, false)
                    || Identify(rivalNext) != rivalIdentity
                    || !nextProgress.TryGetValue(nextPlayer.Id, out var nextPlayerProgress)
                    || !nextProgress.TryGetValue(rivalNext.Id, out var rivalNextProgress))
                {
                    Uncertain = true;
                    continue;
                }
                if (!(nextPlayerProgress > rivalNextProgress))
                {
                    Uncertain = true;
                    continue;
                }
                Count++;
            }
        }
    }

    private static SlotIdentity Identify(VehicleTelemetry vehicle) =>
        new(vehicle.Id, vehicle.Driver ?? string.Empty, vehicle.VehicleFile ?? string.Empty,
            vehicle.Class ?? string.Empty, vehicle.DriverSteamId ?? string.Empty);

    private static bool FrozenIdentityMatches(SlotIdentity observed, TelemetryGoalIdentity expected) =>
        string.Equals(observed.Driver, expected.PlayerName, StringComparison.Ordinal)
        && string.Equals(Stem(observed.VehicleFile), Stem(expected.VehicleFile), StringComparison.OrdinalIgnoreCase)
        && string.Equals(Stem(observed.VehicleFile), Stem(expected.CarAssetId), StringComparison.OrdinalIgnoreCase)
        && string.Equals(observed.Class, ScoringClass(expected.CarClass), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The frozen setup names the native class (LMU lists the GT3 car as <c>LMGT3</c>), while
    /// shared-memory scoring and result XML use <c>GT3</c>. This is the same single reviewed pair
    /// already used by verified settlement; it never normalizes any other class.
    /// </summary>
    private static string ScoringClass(string value)
    {
        var trimmed = value.Trim();
        return string.Equals(trimmed, "LMGT3", StringComparison.OrdinalIgnoreCase) ? "GT3" : trimmed;
    }

    private static bool ExpectedTrack(string? track, TelemetryGoalIdentity identity) =>
        !string.IsNullOrWhiteSpace(track)
        && identity.TrackNames.Any(name => string.Equals(name, track, StringComparison.OrdinalIgnoreCase));

    private static string Stem(string value)
    {
        var trimmed = value.Trim();
        var name = Path.GetFileNameWithoutExtension(trimmed);
        return string.IsNullOrEmpty(name) ? trimmed : name;
    }

    private static bool IsGreenRace(TelemetryFrame frame) =>
        frame.Phase == 5 && frame.InRealtime && !frame.SessionEnded && !frame.Unloaded;

    private static bool OnTrack(VehicleTelemetry vehicle) =>
        !vehicle.InPits && !vehicle.InGarage && vehicle.PitState == 0;

    // SDK ScoringInfoV01 mFinishStatus: 0=none/racing, 1=finished, 2=dnf, 3=dq.
    // Only 0 is still racing; a finished/coasting car (even while the global phase is green)
    // cannot be part of an overtake or following proof.
    private static bool IsRacing(sbyte finishStatus) => finishStatus == 0;

    private static bool UnderCaution(TelemetryFrame frame, VehicleTelemetry vehicle) =>
        vehicle.UnderYellow || vehicle.IndividualPhase == 10 || frame.YellowFlag != 0;

    private static bool CanRace(TelemetryFrame frame, VehicleTelemetry vehicle, bool player) =>
        IsGreenRace(frame) && OnTrack(vehicle) && !UnderCaution(frame, vehicle)
        && IsRacing(vehicle.FinishStatus) && (!player || vehicle.Control == 0)
        && (player || vehicle.Control != 3);

    private static VehicleTelemetry? PlayerVehicle(TelemetryFrame frame) =>
        frame.Vehicles?.SingleOrDefault(vehicle => vehicle.IsPlayer);

    private static VehicleTelemetry? FindVehicle(TelemetryFrame frame, int id) =>
        frame.Vehicles?.FirstOrDefault(vehicle => vehicle.Id == id && !vehicle.IsPlayer);

    private static double Distance(VehicleTelemetry left, VehicleTelemetry right)
    {
        var dx = left.Position.X - right.Position.X;
        var dy = left.Position.Y - right.Position.Y;
        var dz = left.Position.Z - right.Position.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    private static string DriverKey(SlotIdentity identity) =>
        identity.SteamId.Length > 0 && identity.SteamId != "0"
            ? "steam:" + identity.SteamId
            : identity.Driver + "\u001f" + identity.VehicleFile;

    private static int UpperBound(History history, double time)
    {
        var low = 0;
        var high = history.Count - 1;
        var result = -1;
        while (low <= high)
        {
            var middle = low + ((high - low) >> 1);
            if (history[middle].Time <= time) { result = middle; low = middle + 1; }
            else high = middle - 1;
        }
        return result;
    }

    private static int Passage(History history, int upper, double time,
        double playerStartProgress, double maximumGapSeconds)
    {
        for (var i = upper; i >= 0; i--)
        {
            var sample = history[i];
            if (time - sample.Time > maximumGapSeconds) return -1;
            if (sample.Progress <= playerStartProgress + ProgressTolerance) return i;
        }
        return -1;
    }

    private static bool ContinuousPassage(History history, int passage, int upper)
    {
        var progress = history[passage].Progress;
        for (var i = passage; i <= upper; i++)
        {
            var sample = history[i];
            if (!sample.Green || !sample.OnTrack || sample.Yellow || !sample.Active || sample.Control == 3
                || sample.Progress < progress - Tolerance)
                return false;
            progress = sample.Progress;
        }
        return true;
    }

    private enum RacingLapStatus { Same, Different, Ambiguous }

    /// <summary>
    /// Classifies two cars by continuous unwrapped progress, not by their transient CompletedLaps
    /// counters. A close same-lap pair straddling the start/finish line may temporarily have
    /// different counters while their unwrapped positions remain less than half a lap apart. A
    /// genuine lapped/lapping car is near a full lap apart in unwrapped progress; if only one
    /// counter differs and the raw lap distances are not the opposite-sides-of-the-line signature,
    /// the relationship is not assumed to be same-lap.
    /// </summary>
    private static RacingLapStatus SameRacingLap(VehicleTelemetry player, VehicleTelemetry rival,
        double playerProgress, double rivalProgress, double trackLength)
    {
        var difference = Math.Abs(rivalProgress - playerProgress);
        if (difference >= 1.0) return RacingLapStatus.Different;
        if (difference >= 0.5) return RacingLapStatus.Ambiguous;
        var lapDelta = rival.CompletedLaps - player.CompletedLaps;
        if (lapDelta == 0) return RacingLapStatus.Same;
        if (Math.Abs(lapDelta) != 1) return RacingLapStatus.Ambiguous;
        // One counter difference is a normal SF straddle only when the raw distances put the two
        // cars on opposite sides of the line in the expected direction (approximately a full track
        // length apart). A real lap difference leaves both cars close together physically.
        var distanceDelta = rival.LapDistance - player.LapDistance;
        var oppositeSides = Math.Abs(distanceDelta) >= trackLength * 0.9;
        var direction = lapDelta == 1 ? distanceDelta < 0 : distanceDelta > 0;
        return oppositeSides && direction ? RacingLapStatus.Same : RacingLapStatus.Different;
    }
}
