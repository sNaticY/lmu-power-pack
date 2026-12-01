using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using LMUPowerPack.Domain;
using LMUPowerPack.Telemetry;
using Xunit;

namespace LMUPowerPack.Tests.Telemetry;

public sealed class TelemetryGoalProofTests : IDisposable
{
    private const string Player = "Frozen Driver";
    private const string Car = "59_25_UNITEB30E8CF";
    private const string Track = "Autodromo Nazionale Monza";
    private const string TrackAsset = "3bc64b0a74e68af07f03c41be6b30166cd699e21";
    private static readonly TelemetryBinding Binding = new("career", "event", "attempt", "stage", "session",
        SessionKind.Race, "run", 12345, "content-hash");
    private static readonly TelemetryGoalIdentity Identity = new(Player, Car + ".VEH", Car, "GT3", TrackAsset,
        [Track]);

    private readonly string root = Path.Combine(Path.GetTempPath(), "opencode", "goal-proof-tests",
        Guid.NewGuid().ToString("N"));

    private static TelemetryGoalProofRequest Request(params TelemetryFollowingGoal[] goals) =>
        new(Binding, "execution-fingerprint", Identity, goals.ToImmutableArray());

    private static TelemetryFollowingGoal Goal(string id, double maximumGap, double minimumDuration) =>
        new(id, maximumGap, minimumDuration);

    private static TelemetryFrame LapFrame(double seconds, byte phase, double playerProgress,
        double rivalProgress, bool ended = false)
    {
        const double trackLength = 100;
        var playerLap = (int)Math.Floor(playerProgress + 1e-6);
        var rivalLap = (int)Math.Floor(rivalProgress + 1e-6);
        var playerDistance = Math.Max(0, (playerProgress - playerLap) * trackLength);
        var rivalDistance = Math.Max(0, (rivalProgress - rivalLap) * trackLength);
        return Frame(seconds, phase, playerLap, playerDistance,
            [new Rival(1, "Rival 1", rivalLap, rivalDistance)], ended: ended, trackLength: trackLength);
    }

    private static TelemetryGoalProof ValidProof() =>
        new(TelemetryGoalProof.CurrentVersion, Binding, "execution-fingerprint", "recording-id",
            new string('A', 64), 100, new string('B', 64), 200, true, 0, true, []);

    private sealed record Rival(int Id, string Driver, int Lap, double Distance, string Class = "GT3",
        bool Pit = false, bool Yellow = false, sbyte Finish = 0, sbyte Control = 1)
    {
        internal static Rival At(int id, double distance) => new(id, "Rival " + id, 1, distance);
    }

    private static TelemetryFrame Frame(double seconds, byte phase, int playerLap, double playerDistance,
        IReadOnlyList<Rival>? rivals = null, bool playerPit = false, bool playerYellow = false,
        sbyte playerControl = 0, sbyte playerFinish = 0, sbyte yellowFlag = 0, int playerPlace = 10,
        bool inRealtime = true, bool ended = false, double trackLength = 5780)
    {
        var playerVehicle = Vehicle(0, Player, playerLap, playerDistance, true, playerControl, playerPlace,
            playerPit, playerYellow, playerFinish, "0", playerLap * trackLength + playerDistance);
        var vehicles = new List<VehicleTelemetry> { playerVehicle };
        foreach (var rival in rivals ?? [])
            vehicles.Add(Vehicle(rival.Id, rival.Driver, rival.Lap, rival.Distance, false, rival.Control,
                10 + rival.Id, rival.Pit, rival.Yellow, rival.Finish, "0",
                rival.Lap * trackLength + rival.Distance));
        var player = new DriverTelemetry(0, seconds, playerLap, 3, 4000, .8, .2, -.1, 0, 40,
            new(0, 0, playerLap * trackLength + playerDistance), new(0, 0, 30), 0, 0, false, 0);
        return new(DateTime.UnixEpoch.AddMilliseconds(seconds * 1000), 14200, 10, Track, seconds,
            trackLength, phase, yellowFlag, inRealtime, 3600, player, vehicles.ToArray(), false, ended, false, 0);
    }

    private static VehicleTelemetry Vehicle(int id, string driver, int lap, double distance, bool isPlayer,
        sbyte control, int place, bool inPits, bool yellow, sbyte finish, string steam,
        double? positionZ = null) =>
        new(id, driver, "Car", Car, "GT3", steam, isPlayer, control, place, lap, distance, inPits, false,
            0, finish, 0, yellow, 0, 2, 0, 0, new(0, 0, positionZ ?? distance), new(0, 0, 30));

    private async Task<TelemetryRecordingStore> RecordAsync(params TelemetryFrame[] frames)
    {
        var store = new TelemetryRecordingStore(Path.Combine(root, Guid.NewGuid().ToString("N")));
        using var recording = store.Begin(Binding, frames[0]);
        foreach (var frame in frames) recording.Append(frame);
        recording.Close(true, "Native session ended.");
        return store;
    }

    private static string RecordingDirectory(TelemetryRecordingStore store) =>
        Assert.Single(Directory.GetDirectories(store.DirectoryPath));

    [Fact]
    public void Sdk_snapshot_decodes_compound_names_and_all_four_wear_values()
    {
        var bytes = new byte[LmuTelemetryReader.LayoutSize];
        var s = LmuTelemetryReader.ScoringOffset;
        var t = LmuTelemetryReader.TelemetryOffset;
        void Int(int offset, int value) => BitConverter.GetBytes(value).CopyTo(bytes, offset);
        void Double(int offset, double value) => BitConverter.GetBytes(value).CopyTo(bytes, offset);
        Int(s + 104, 1);
        Int(s + 64, 10);
        Double(s + 88, 5000);
        bytes[s + 560 + 196] = 1;
        bytes[t] = 1;
        bytes[t + 2] = 1;
        System.Text.Encoding.UTF8.GetBytes("Medium").CopyTo(bytes, t + 4 + 620);
        System.Text.Encoding.UTF8.GetBytes("Wet").CopyTo(bytes, t + 4 + 638);
        for (var w = 0; w < 4; w++) Double(t + 4 + 848 + w * 260 + 152, .7 + w * .1);
        var frame = LmuTelemetryReader.Decode(bytes, DateTime.UtcNow);
        Assert.NotNull(frame!.Player!.Tyres);
        Assert.Equal("Medium", frame.Player.Tyres.FrontCompound);
        Assert.Equal("Wet", frame.Player.Tyres.RearCompound);
        for (var w = 0; w < 4; w++) Assert.Equal(.7 + w * .1, frame.Player.Tyres.Wear[w]);
    }

    [Fact]
    public async Task Complete_bound_recording_proves_stationary_refuel_and_wet_tyre_service_once()
    {
        TelemetryFrame Sample(double time, byte phase, bool pit, byte state, double fuel, string compound, double wear, bool end = false)
        {
            var f = Frame(time, phase, 1, 100 + time, playerPit: pit, ended: end);
            return f with { Player = f.Player! with { FuelLitres = fuel, LocalVelocity = new(0, 0, 0),
                Tyres = new(compound, compound, [wear, wear, wear, wear]) },
                Vehicles = [f.Vehicles[0] with { PitState = state }] };
        }
        var frames = new[]
        {
            Sample(0, 0, false, 0, 30, "Medium", .8),
            Sample(.2, 5, false, 0, 30, "Medium", .8),
            Sample(.4, 5, true, 2, 29, "Medium", .8),
            Sample(.6, 5, true, 3, 29, "Medium", .8),
            Sample(.8, 5, true, 3, 40, "Wet", 1),
            Sample(1, 5, true, 4, 40, "Wet", 1),
            Sample(1.2, 5, false, 0, 39, "Wet", 1),
            Sample(1.4, 8, false, 0, 39, "Wet", 1, true)
        };
        var proof = await new TelemetryGoalProofReader(await RecordAsync(frames)).ReadAsync(Request());
        Assert.NotNull(proof);
        Assert.Equal(new TelemetryServiceProof(1, 1, 1, 0, false), proof.Services);

        // The same isolated tyre/fuel change in a garage is not a service.
        frames[4] = frames[4] with { Vehicles = [frames[4].Vehicles[0] with { InGarage = true }] };
        var garage = await new TelemetryGoalProofReader(await RecordAsync(frames)).ReadAsync(Request());
        Assert.NotNull(garage);
        Assert.Equal(0, garage.Services!.RefuellingStops);
        Assert.Equal(0, garage.Services.TyreChanges);
    }

    [Fact]
    public void Rain_start_and_same_compound_new_tyres_require_observed_race_and_service()
    {
        var analyzer = new TelemetryServiceAnalyzer();
        void Feed(double time, byte phase, bool pit, byte state, double wear, string compound)
        {
            var f = Frame(time, phase, 1, time, playerPit: pit);
            f = f with { Player = f.Player! with { LocalVelocity = new(0, 0, 0),
                Tyres = new(compound, compound, [wear, wear, wear, wear]) } };
            analyzer.Accept(f, f.Vehicles[0] with { PitState = state });
        }
        Feed(0, 3, false, 0, 1, "Medium"); // Formation compounds are not the race-start compounds.
        Feed(.2, 5, false, 0, .9, "Wet");
        Feed(.4, 5, true, 2, .8, "Wet");
        Feed(.6, 5, true, 3, .8, "Wet");
        Feed(.8, 5, true, 3, 1, "Wet");
        Feed(1, 5, false, 0, 1, "Wet");
        Assert.Equal(new TelemetryServiceProof(0, 1, 1, 0, true), analyzer.Proof);
        Assert.Null(TelemetryServiceAnalyzer.IsWet(new("Unknown", "Unknown", [1, 1, 1, 1])));
    }

    private static TelemetryFrame[] OvertakeFrames(Action<List<TelemetryFrame>>? edit = null)
    {
        var frames = new List<TelemetryFrame>
        {
            Frame(0, 0, 1, 100, [Rival.At(1, 103)]),
            Frame(.2, 5, 1, 101, [Rival.At(1, 103)], playerPlace: 5),
            Frame(.4, 5, 1, 105, [Rival.At(1, 104)], playerPlace: 4),
            Frame(.6, 5, 1, 110, [Rival.At(1, 106)], playerPlace: 4),
            Frame(.8, 8, 1, 115, [Rival.At(1, 108)], ended: true)
        };
        edit?.Invoke(frames);
        return frames.ToArray();
    }

    [Fact]
    public void Structural_validation_rejects_malicious_persisted_nulls_and_bad_hashes_without_throwing()
    {
        var proof = ValidProof();
        Assert.True(proof.IsStructurallyValid());
        Assert.False((proof with { SummarySha256 = null! }).IsStructurallyValid());
        Assert.False((proof with { FramesSha256 = null! }).IsStructurallyValid());
        Assert.False((proof with { SummarySha256 = new string('G', 64) }).IsStructurallyValid());
        Assert.False((proof with { FramesSha256 = new string('0', 63) }).IsStructurallyValid());
        Assert.False((proof with { ExecutionFingerprint = null! }).IsStructurallyValid());
        Assert.False((proof with { Binding = null! }).IsStructurallyValid());
        Assert.False((proof with { Binding = proof.Binding with { CareerId = null! } }).IsStructurallyValid());
        Assert.False((proof with { Binding = proof.Binding with { RunId = "" } }).IsStructurallyValid());
        Assert.False((proof with { Binding = proof.Binding with { Kind = SessionKind.Qualifying } })
            .IsStructurallyValid());
        Assert.False((proof with { Following = ImmutableArray<TelemetryGoalFollowing>.Empty.Add(null!) })
            .IsStructurallyValid());
        Assert.False((proof with { Following = [new(null!, 1.0, 2.0, true)] }).IsStructurallyValid());
    }

    [Fact]
    public async Task Same_class_same_lap_on_track_progress_crossing_is_a_proven_overtake()
    {
        var store = await RecordAsync(OvertakeFrames());
        var proof = await new TelemetryGoalProofReader(store).ReadAsync(Request());

        var proofValue = Assert.IsType<TelemetryGoalProof>(proof);
        Assert.Equal(TelemetryGoalProof.CurrentVersion, proofValue.Version);
        Assert.Equal(Binding, proofValue.Binding);
        Assert.Equal("execution-fingerprint", proofValue.ExecutionFingerprint);
        Assert.Equal(1, proofValue.ProvenOvertakes);
        Assert.True(proofValue.OvertakesDecisive);
        Assert.True(proofValue.Complete);
        Assert.True(proofValue.Matches(Request()));
        Assert.Equal(64, proofValue.SummarySha256.Length);
        Assert.Equal(64, proofValue.FramesSha256.Length);
        var directory = Path.Combine(store.DirectoryPath, proofValue.RecordingId);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(
            await File.ReadAllBytesAsync(Path.Combine(directory, "summary.json")))), proofValue.SummarySha256);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(
            await File.ReadAllBytesAsync(Path.Combine(directory, "frames.jsonl")))), proofValue.FramesSha256);
        Assert.True(proofValue.IsStructurallyValid());
    }

    [Fact]
    public async Task Frozen_native_lmgt3_class_is_accepted_without_weakening_same_scoring_class_overtakes()
    {
        var store = await RecordAsync(OvertakeFrames());
        var request = new TelemetryGoalProofRequest(Binding, "execution-fingerprint",
            Identity with { CarClass = "LMGT3" }, []);
        var proof = await new TelemetryGoalProofReader(store).ReadAsync(request);

        Assert.NotNull(proof);
        Assert.Equal(1, proof!.ProvenOvertakes);
        Assert.True(proof.Matches(request));
    }

    [Fact]
    public async Task One_complete_recording_is_unambiguous_even_when_an_extra_partial_segment_exists()
    {
        var store = await RecordAsync(OvertakeFrames());
        var sharedRoot = Path.GetDirectoryName(store.DirectoryPath)!;
        var extraStore = new TelemetryRecordingStore(sharedRoot);
        using (var partial = extraStore.Begin(Binding, Frame(0, 0, 1, 100, [Rival.At(1, 103)])))
        {
            partial.Append(Frame(.2, 5, 1, 101, [Rival.At(1, 103)]));
            partial.MarkGap("Additional segment after a recording interruption.");
            partial.Close(false, "Telemetry connection interrupted.");
        }

        var proof = await new TelemetryGoalProofReader(store).ReadAsync(Request());

        Assert.NotNull(proof);
        Assert.Equal(1, proof!.ProvenOvertakes);
    }

    [Fact]
    public async Task Open_recording_is_not_used_but_a_concurrently_finalized_segment_is_polled()
    {
        var store = new TelemetryRecordingStore(Path.Combine(root, Guid.NewGuid().ToString("N")));
        var frames = OvertakeFrames();
        using var recording = store.Begin(Binding, frames[0]);
        recording.Append(frames[0]);
        recording.Append(frames[1]);
        recording.Append(frames[2]);
        recording.Append(frames[3]);
        var read = new TelemetryGoalProofReader(store).ReadAsync(Request());

        await Task.Delay(100);
        recording.Append(frames[4]);
        recording.Close(true, "Native session ended.");
        var proof = await read;

        Assert.NotNull(proof);
        Assert.Equal(1, proof!.ProvenOvertakes);
    }

    [Fact]
    public async Task Position_or_place_change_without_progress_crossing_is_not_an_overtake()
    {
        var store = await RecordAsync(OvertakeFrames(frames =>
        {
            frames[1] = Frame(.2, 5, 1, 100, [Rival.At(1, 120)], playerPlace: 10);
            frames[2] = Frame(.4, 5, 1, 104, [Rival.At(1, 122)], playerPlace: 9);
            frames[3] = Frame(.6, 5, 1, 108, [Rival.At(1, 124)], playerPlace: 9);
        }));
        var proof = await new TelemetryGoalProofReader(store).ReadAsync(Request());

        Assert.Equal(0, proof!.ProvenOvertakes);
        Assert.True(proof.OvertakesDecisive);
    }

    [Fact]
    public async Task Finished_vehicles_never_contribute_even_while_the_global_phase_is_green()
    {
        foreach (var scenario in new[]
                 {
                     "rival-crossing-finished", "player-crossing-finished",
                     "rival-confirmation-finished", "player-confirmation-finished"
                 })
        {
            var store = await RecordAsync(OvertakeFrames(frames =>
            {
                switch (scenario)
                {
                    case "rival-crossing-finished":
                        frames[2] = Frame(.4, 5, 1, 105,
                            [new Rival(1, "Rival 1", 1, 104, Finish: 1)], playerPlace: 4);
                        break;
                    case "player-crossing-finished":
                        frames[2] = Frame(.4, 5, 1, 105, [Rival.At(1, 104)], playerPlace: 4,
                            playerFinish: 1);
                        break;
                    case "rival-confirmation-finished":
                        frames[3] = Frame(.6, 5, 1, 110,
                            [new Rival(1, "Rival 1", 1, 106, Finish: 1)], playerPlace: 4);
                        break;
                    case "player-confirmation-finished":
                        frames[3] = Frame(.6, 5, 1, 110, [Rival.At(1, 106)], playerPlace: 4,
                            playerFinish: 1);
                        break;
                }
            }));
            var proof = await new TelemetryGoalProofReader(store).ReadAsync(Request());
            Assert.Equal(0, proof!.ProvenOvertakes);
            // A non-racing middle frame is a clean exclusion; a non-racing confirmation frame
            // cannot confirm the pass, so the count is still zero but the absence is Unknown.
            if (scenario.EndsWith("crossing-finished")) Assert.True(proof.OvertakesDecisive);
            else Assert.False(proof.OvertakesDecisive);
        }
    }

    [Fact]
    public async Task Finished_rival_in_following_passage_history_adds_no_duration()
    {
        var frames = new List<TelemetryFrame>
        {
            Frame(0, 0, 1, 100, [Rival.At(1, 140)]),
            Frame(.2, 5, 1, 100, [Rival.At(1, 140)]),
            Frame(.4, 5, 1, 110, [Rival.At(1, 150)]),
            Frame(.6, 5, 1, 120, [Rival.At(1, 160)]),
            Frame(.8, 5, 1, 140, [new Rival(1, "Rival 1", 1, 160, Finish: 1)]),
            Frame(1.0, 5, 1, 150, [Rival.At(1, 160)]),
            Frame(1.2, 8, 1, 160, [Rival.At(1, 160)], ended: true)
        };
        var store = await RecordAsync(frames.ToArray());

        var proof = await new TelemetryGoalProofReader(store)
            .ReadAsync(Request(Goal("follow", 1.0, .2)));
        var following = Assert.Single(proof!.Following);
        Assert.Equal(0, following.ProvenDurationSeconds);
        Assert.False(following.Decisive);
    }

    [Fact]
    public async Task A_rival_reversing_behind_during_the_interval_adds_no_following_time()
    {
        var frames = new List<TelemetryFrame>
        {
            Frame(0, 0, 1, 100, [Rival.At(1, 140)]),
            Frame(.2, 5, 1, 100, [Rival.At(1, 140)]),
            Frame(.4, 5, 1, 110, [Rival.At(1, 150)]),
            Frame(.6, 5, 1, 120, [Rival.At(1, 160)]),
            Frame(.8, 5, 1, 140, [Rival.At(1, 160)]),
            Frame(1.0, 5, 1, 150, [Rival.At(1, 145)]),
            Frame(1.2, 8, 1, 160, [Rival.At(1, 150)], ended: true)
        };
        var store = await RecordAsync(frames.ToArray());

        var proof = await new TelemetryGoalProofReader(store)
            .ReadAsync(Request(Goal("follow", 1.0, .2)));
        var following = Assert.Single(proof!.Following);
        Assert.Equal(0, following.ProvenDurationSeconds);
        Assert.False(following.Decisive);
    }

    [Fact]
    public async Task Pit_garage_yellow_and_lapping_crossings_are_not_counted()
    {
        foreach (var scenario in new[] { "pit", "yellow", "lapping" })
        {
            var store = await RecordAsync(OvertakeFrames(frames =>
            {
                switch (scenario)
                {
                    case "pit":
                        frames[2] = Frame(.4, 5, 1, 105, [Rival.At(1, 104) with { Pit = true }], playerPlace: 4);
                        break;
                    case "yellow":
                        frames[2] = Frame(.4, 5, 1, 105, [Rival.At(1, 104)], playerPlace: 4, yellowFlag: 4);
                        break;
                    case "lapping":
                        frames[1] = Frame(.2, 5, 2, 101, [Rival.At(1, 103)], playerPlace: 5);
                        frames[2] = Frame(.4, 5, 2, 105, [Rival.At(1, 104)], playerPlace: 4);
                        frames[3] = Frame(.6, 5, 2, 110, [Rival.At(1, 106)], playerPlace: 4);
                        break;
                }
            }));
            var proof = await new TelemetryGoalProofReader(store).ReadAsync(Request());
            Assert.Equal(0, proof!.ProvenOvertakes);
            Assert.True(proof.OvertakesDecisive);
        }
    }

    [Fact]
    public async Task Ai_player_or_unconfirmed_crossing_keeps_missing_overtakes_unknown()
    {
        var aiStore = await RecordAsync(OvertakeFrames(frames =>
        {
            frames[2] = Frame(.4, 5, 1, 105, [Rival.At(1, 104)], playerControl: 1, playerPlace: 4);
        }));
        var aiProof = await new TelemetryGoalProofReader(aiStore).ReadAsync(Request());
        Assert.Equal(0, aiProof!.ProvenOvertakes);
        Assert.False(aiProof.OvertakesDecisive);

        var unconfirmedStore = await RecordAsync(OvertakeFrames(frames =>
        {
            frames[3] = Frame(.6, 5, 1, 104, [Rival.At(1, 107)], playerPlace: 5);
        }));
        var unconfirmed = await new TelemetryGoalProofReader(unconfirmedStore).ReadAsync(Request());
        Assert.Equal(0, unconfirmed!.ProvenOvertakes);
        Assert.False(unconfirmed.OvertakesDecisive);
    }

    private static TelemetryFrame[] FollowingFrames(Action<List<TelemetryFrame>>? edit = null)
    {
        var frames = new List<TelemetryFrame>
        {
            Frame(0, 0, 1, 100, [Rival.At(1, 140)])
        };
        for (var i = 0; i < 14; i++)
            frames.Add(Frame(.2 + .2 * i, 5, 1, 100 + 10 * i, [Rival.At(1, 140 + 10 * i)]));
        frames.Add(Frame(3.0, 8, 1, 240, [Rival.At(1, 280)], ended: true));
        edit?.Invoke(frames);
        return frames.ToArray();
    }

    [Fact]
    public async Task Passage_time_following_proves_a_conservative_window_without_native_gap_estimate()
    {
        var store = await RecordAsync(FollowingFrames());
        var request = Request(Goal("follow", 1.0, 1.5));
        var proof = await new TelemetryGoalProofReader(store).ReadAsync(request);

        var following = Assert.Single(proof!.Following);
        Assert.Equal("follow", following.GoalId);
        Assert.Equal(1.0, following.MaximumGapSeconds);
        Assert.Equal(1.8, following.ProvenDurationSeconds, 6);
        Assert.True(following.Decisive);
        Assert.True(proof.Matches(request));
    }

    [Fact]
    public async Task Continuous_following_crosses_start_finish_and_proves_more_than_one_lap()
    {
        var frames = new List<TelemetryFrame>
        {
            LapFrame(0, 0, .40, .50)
        };
        for (var i = 0; i < 20; i++)
            frames.Add(LapFrame(.2 + .2 * i, 5, .45 + .05 * i, .55 + .05 * i));
        frames.Add(LapFrame(4.4, 8, 1.50, 1.60, ended: true));
        var store = await RecordAsync(frames.ToArray());

        var request = Request(Goal("follow", 1.0, 3.0));
        var proof = await new TelemetryGoalProofReader(store).ReadAsync(request);
        var following = Assert.Single(proof!.Following);

        Assert.True(following.ProvenDurationSeconds > 2.0, // longer than the synthetic 2 s lap
            $"proven={following.ProvenDurationSeconds}");
        Assert.True(following.Decisive);
        Assert.True(proof.Matches(request));
    }

    [Fact]
    public async Task A_genuinely_lapped_rival_is_not_accepted_as_a_same_lap_following_target()
    {
        var frames = new List<TelemetryFrame>
        {
            LapFrame(0, 0, .85, 1.90)
        };
        for (var i = 0; i < 22; i++)
            frames.Add(LapFrame(.2 + .2 * i, 5, .95 + .05 * i, 2.00 + .05 * i));
        frames.Add(LapFrame(4.8, 8, 2.10, 3.15, ended: true));
        var store = await RecordAsync(frames.ToArray());

        // Without a racing-lap guard, the rival's earliest history sample is within the requested
        // five-second passage window and the player interval is short, so this would otherwise
        // prove. The rival is a full lap plus five metres ahead, hence Different, not Same.
        var proof = await new TelemetryGoalProofReader(store)
            .ReadAsync(Request(Goal("follow", 5.0, 0.1)));
        var following = Assert.Single(proof!.Following);
        Assert.Equal(0, following.ProvenDurationSeconds);
        Assert.False(following.Decisive);
    }

    [Fact]
    public async Task Same_lap_overtake_across_start_finish_is_counted_when_provable()
    {
        var frames = new[]
        {
            LapFrame(0, 0, .90, .95),
            LapFrame(.2, 5, .99, 1.01),
            LapFrame(.4, 5, 1.03, 1.02),
            LapFrame(.6, 5, 1.06, 1.05),
            LapFrame(.8, 8, 1.09, 1.08, ended: true)
        };
        var store = await RecordAsync(frames);

        var proof = await new TelemetryGoalProofReader(store).ReadAsync(Request());

        Assert.Equal(1, proof!.ProvenOvertakes);
        Assert.True(proof.OvertakesDecisive);
    }

    [Fact]
    public async Task Following_threshold_and_interruption_never_turn_unproven_time_into_failure()
    {
        var store = await RecordAsync(FollowingFrames());
        var tooTight = await new TelemetryGoalProofReader(store)
            .ReadAsync(Request(Goal("follow", 0.9, 0.2)));
        var tightWindow = Assert.Single(tooTight!.Following);
        Assert.Equal(0, tightWindow.ProvenDurationSeconds);
        Assert.False(tightWindow.Decisive);

        var interruptedStore = await RecordAsync(FollowingFrames(frames =>
        {
            frames[10] = Frame(frames[10].SessionSeconds, 5, 1,
                frames[10].Vehicles.Single(vehicle => vehicle.IsPlayer).LapDistance,
                [Rival.At(1, 240)], playerPit: true);
        }));
        var interrupted = await new TelemetryGoalProofReader(interruptedStore)
            .ReadAsync(Request(Goal("follow", 1.0, 1.2)));
        var interruptedWindow = Assert.Single(interrupted!.Following);
        Assert.True(interruptedWindow.ProvenDurationSeconds < 1.2);
        Assert.False(interruptedWindow.Decisive);
    }

    [Fact]
    public async Task Sim_sampling_gap_invalidates_the_whole_proof()
    {
        var frames = FollowingFrames().ToList();
        frames.RemoveAt(6);
        frames.RemoveAt(6);
        var store = await RecordAsync(frames.ToArray());

        Assert.Null(await new TelemetryGoalProofReader(store).ReadAsync(Request()));
    }

    [Fact]
    public async Task Wrong_binding_identity_and_late_start_are_unknown()
    {
        var store = await RecordAsync(OvertakeFrames());
        var reader = new TelemetryGoalProofReader(store);
        Assert.Null(await reader.ReadAsync(new(new("career", "event", "other", "stage", "session",
            SessionKind.Race, "run", 12345, "content-hash"), "execution-fingerprint", Identity, [])));
        Assert.Null(await reader.ReadAsync(new(Binding, "execution-fingerprint",
            Identity with { PlayerName = "Someone Else" }, [])));
        Assert.Null(await reader.ReadAsync(new(Binding, "execution-fingerprint",
            Identity with { TrackNames = ["Spa"] }, [])));
        Assert.Null(await reader.ReadAsync(new(Binding, "execution-fingerprint",
            Identity with { CarAssetId = "different.VEH" }, [])));

        var lateFrames = new List<TelemetryFrame>
        {
            Frame(0, 5, 1, 100, [Rival.At(1, 103)]),
            Frame(.2, 5, 1, 101, [Rival.At(1, 103)]),
            Frame(.4, 8, 1, 105, [Rival.At(1, 104)], ended: true)
        };
        var lateStore = await RecordAsync(lateFrames.ToArray());
        var summaryPath = Path.Combine(RecordingDirectory(lateStore), "summary.json");
        var summary = JsonNode.Parse(await File.ReadAllTextAsync(summaryPath))!.AsObject();
        summary["sawStart"] = true;
        await File.WriteAllTextAsync(summaryPath, summary.ToJsonString(TelemetryRecordingStore.Json));

        Assert.Null(await new TelemetryGoalProofReader(lateStore).ReadAsync(Request()));
    }

    [Fact]
    public async Task Tampered_frame_stream_is_rejected_by_summary_count_and_raw_bytes()
    {
        var store = await RecordAsync(OvertakeFrames());
        var framesPath = Path.Combine(RecordingDirectory(store), "frames.jsonl");
        await File.AppendAllTextAsync(framesPath,
            JsonSerializer.Serialize(Frame(1.0, 5, 1, 120, [Rival.At(1, 110)]),
                TelemetryRecordingStore.Json) + Environment.NewLine);

        Assert.Null(await new TelemetryGoalProofReader(store).ReadAsync(Request()));

        var cleanStore = await RecordAsync(OvertakeFrames());
        var cleanPath = Path.Combine(RecordingDirectory(cleanStore), "frames.jsonl");
        var lines = await File.ReadAllLinesAsync(cleanPath);
        lines[2] = lines[2].Replace("\"driver\":\"" + Player + "\"", "\"driver\":\"Intruder\"");
        await File.WriteAllLinesAsync(cleanPath, lines);
        Assert.Null(await new TelemetryGoalProofReader(cleanStore).ReadAsync(Request()));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); }
        catch (IOException) { }
    }
}
