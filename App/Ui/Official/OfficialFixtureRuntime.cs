#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;

namespace LMUPowerPack.App.Ui.Official;

/// <summary>
/// Isolated, explicitly enabled development fixture. It simulates the LMU weekend so the official
/// UI slice can be exercised without a game, writes only under its own sandbox root, and never
/// touches the production official store, real saves, real results or any reward path.
/// </summary>
internal sealed class OfficialFixtureRuntime : ILmuBridge, IOfficialFixtureActions
{
    internal const string EnvironmentVariable = "LMUPOWERPACK_OFFICIAL_FIXTURE";
    internal const string Banner = "INTEGRATION FIXTURE · NOT OFFICIAL CONTENT · D DISABLED";
    internal const string SaveMappingProfileVersion = "official-fixture-save-map-v1";
    internal const string ExpectedPlayerName = "Fixture Driver";
    internal const string ExpectedVehicleFile = "fixture.veh";
    internal const string ExpectedScene = "MONZAWEC";
    internal const string ExpectedVehicleDisplay = "Proton Competition 2025 #88:LM";
    internal const string TrackData = "fixture://monza-gp";
    internal const double RaceMinutes = 20;
    internal const double SaveSessionElapsedSeconds = 60;
    internal const string InstallFolderName = "install";

    private int _resultSequence;

    internal OfficialFixtureRuntime(string root)
    {
        Root = Path.GetFullPath(root);
        CareerDirectory = Path.Combine(Root, "official");
        RuntimeDirectory = Path.Combine(Root, "runtime");
        SaveRoot = Path.Combine(Root, "saves");
        InstallDirectory = Path.Combine(Root, InstallFolderName);
        ResultsRoot = LmuResultWatcher.ResultsDirectoryFor(InstallDirectory);
    }

    internal static bool IsEnabled =>
        string.Equals(Environment.GetEnvironmentVariable(EnvironmentVariable), "1", StringComparison.Ordinal);

    internal string Root { get; }
    internal string CareerDirectory { get; }
    internal string RuntimeDirectory { get; }
    internal string SaveRoot { get; }
    internal string InstallDirectory { get; }
    internal string ResultsRoot { get; }
    internal long? NativeSessionId { get; init; }

    public bool IsAvailable => true;
    public string SimulatorId => "LMU";

    /// <summary>Creates only the fixture sandbox. Never writes to the production directories.</summary>
    internal void EnsureScaffolding()
    {
        Directory.CreateDirectory(CareerDirectory);
        Directory.CreateDirectory(RuntimeDirectory);
        Directory.CreateDirectory(InstallDirectory);
        Directory.CreateDirectory(ResultsRoot);
        Directory.CreateDirectory(Path.Combine(SaveRoot, "Race Weekend Saves"));
        Directory.CreateDirectory(Path.Combine(SaveRoot, "Backup Saves"));
        var executable = Path.Combine(InstallDirectory, "LeMansUltimate.exe");
        if (!File.Exists(executable))
            File.WriteAllText(executable, "fixture placeholder; never executed");
    }

    public Task<LmuSimulatorStatus> ProbeAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new LmuSimulatorStatus(true, "fixture"));

    /// <summary>Never starts a real game process, even if a caller ticks "launch if needed".</summary>
    internal sealed class Launcher : ILmuGameLauncher
    {
        public string SteamLaunchUri => "fixture://never";
        public string? ResolveExecutablePath(string installDirectory) =>
            Path.Combine(installDirectory, "LeMansUltimate.exe");
        public Task LaunchAsync(string installDirectory, CancellationToken ct) =>
            throw new InvalidOperationException("The integration fixture never launches a real game process.");
    }

    public Task<LmuWeekendSetupReport> SetUpWeekendAsync(LmuWeekendSetupRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new LmuWeekendSetupReport(true, [],
            new[] { "Season", "Track", "Car", "Length", "Sessions", "AI difficulty" }
                .Select(name => new LmuSettingCheck(name, "fixture", "fixture", LmuCheckStatus.Verified)).ToArray(),
             ["Fixture Monza"], NativeSessionId));

    public async Task<LmuCollectedSession> AwaitSessionResultAsync(LmuSessionExpectation expectation,
        CancellationToken cancellationToken)
    {
        var path = await WriteResultAsync(RaceXml(dnf: true, laps: 1, lapStarts: [10.0]), cancellationToken)
            .ConfigureAwait(false);
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        return new LmuCollectedSession(new LmuSessionResult(1, true, 0, []), [],
            new LmuEvidenceFile(path, bytes.Length, File.GetLastWriteTimeUtc(path),
                Convert.ToHexString(SHA256.HashData(bytes)), "fixture", expectation.Kind.ToString(),
                 new DateTime(2026, 10, 22, 12, 0, 0, DateTimeKind.Unspecified), expectation.NativeSessionId));
    }

    public OfficialExecutionControl CreateControl(OfficialAttemptBinding binding)
    {
        RequireRaceOnly(binding);
        return new OfficialExecutionControl(
            SaveRoot,
            SaveMappingProfileVersion,
            binding.ContentSha256,
            [new OfficialSaveSessionMapping(SessionKind.Race, ExpectedScene, ExpectedVehicleDisplay, RaceMinutes)],
            ExpectedPlayerName,
            ExpectedVehicleFile,
            new OfficialLayoutMapping("fixture-monza-gp", 11, "integration-fixture",
                "lmu-real-facts-v1", TrackData));
    }

    public LmuWeekendSetupRequest CreateRequest(OfficialAttemptBinding binding)
    {
        RequireRaceOnly(binding);
        return new LmuWeekendSetupRequest("fixture-season", "fixture-track", "fixture-car", "LMGT3",
            ["GT3"], 1, 90,
            [LmuSessionDefaults.Session(SessionKind.Race, TimeSpan.FromMinutes(RaceMinutes))]);
    }

    public Task WriteMidSessionSaveAsync(CancellationToken ct = default)
    {
        var directory = Path.Combine(SaveRoot, "Race Weekend Saves");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"fixture-mid-{Guid.NewGuid():N}.json");
        var bytes = SaveEnvelope(SaveJson(SaveSessionElapsedSeconds));
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        return Task.CompletedTask;
    }

    public async Task WriteResumedResultAsync(CancellationToken ct = default) =>
        _ = await WriteResultAsync(RaceXml(dnf: false, laps: 3, lapStarts: [10.0, 100.0, 190.0]), ct)
            .ConfigureAwait(false);

    private async Task<string> WriteResultAsync(string xml, CancellationToken ct)
    {
        Directory.CreateDirectory(ResultsRoot);
        var path = Path.Combine(ResultsRoot,
            $"fixture-{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Interlocked.Increment(ref _resultSequence)}.xml");
        await File.WriteAllTextAsync(path, xml, ct).ConfigureAwait(false);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        return path;
    }

    private static void RequireRaceOnly(OfficialAttemptBinding binding)
    {
        if (binding.Sessions.Length != 1 || binding.Sessions[0].Kind != SessionKind.Race)
            throw new InvalidOperationException("The integration fixture only supports a Race-only binding.");
    }

    private static string RaceXml(bool dnf, int laps, IReadOnlyList<double> lapStarts)
    {
        var lapXml = string.Concat(Enumerable.Range(0, laps).Select(index =>
            $"<Lap num=\"{index + 1}\" et=\"{lapStarts[index].ToString(System.Globalization.CultureInfo.InvariantCulture)}\">1:30.000</Lap>"));
        var finish = dnf ? "DNF" : "Finished Normally";
        return $"""
            <rFactorXML version="1.0"><RaceResults>
            <TimeString>2026/10/22 12:00:00</TimeString><TrackVenue>Fixture Monza</TrackVenue>
            <TrackEvent>Official integration fixture</TrackEvent><GameVersion>fixture</GameVersion>
            <TrackData>{TrackData}</TrackData>
            <Race><Minutes>{RaceMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture)}</Minutes>
            <TimeString>2026/10/22 12:00:05</TimeString>
            <Stream />
            <Driver><Name>{ExpectedPlayerName}</Name><isPlayer>1</isPlayer><VehFile>{ExpectedVehicleFile}</VehFile>
            <VehName>Fixture Car</VehName><CarClass>GT3</CarClass><CarType>GT3</CarType>
            <Position>1</Position><ClassPosition>1</ClassPosition><GridPos>1</GridPos><ClassGridPos>1</ClassGridPos>
            <FinishStatus>{finish}</FinishStatus><Laps>{laps}</Laps><Pitstops>0</Pitstops>
            {lapXml}</Driver></Race></RaceResults></rFactorXML>
            """;
    }

    private static string SaveJson(double sessionElapsedSeconds) => new JsonObject
    {
        ["saveVersion"] = 18,
        ["uniqueSessionID"] = 2426641870L,
        ["currentSession"] = 10,
        ["sessionState"] = 0,
        ["sessionFinished"] = false,
        ["sessionET"] = sessionElapsedSeconds,
        ["coop"] = null,
        ["coopGameID"] = "",
        ["playerVehicle"] = new JsonObject
        {
            ["drivers"] = new JsonArray(new JsonObject { ["selectedAIStrength"] = 90 })
        },
        ["SessionPreset"] = new JsonObject
        {
            ["Player"] = new JsonObject
            {
                ["SCENE"] = new JsonObject { ["Scene Description"] = ExpectedScene },
                ["DRIVER"] = new JsonObject { ["Vehicle"] = ExpectedVehicleDisplay },
                ["Game Options"] = new JsonObject { ["Race Time"] = RaceMinutes },
                ["Race Conditions"] = new JsonObject
                {
                    ["Num Qual Sessions"] = 0,
                    ["Num Race Sessions"] = 1,
                    ["Race Timer"] = 3600.0
                }
            }
        }
    }.ToJsonString();

    /// <summary>Fixture-only LMU save envelope writer. Never used outside the sandboxed fixture.</summary>
    private static byte[] SaveEnvelope(string innerJson)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            var bytes = Encoding.UTF8.GetBytes(innerJson);
            zlib.Write(bytes, 0, bytes.Length);
        }
        var compressed = output.ToArray();
        var outer = $"{{\"compressedData\":\"{Convert.ToBase64String(compressed)}\","
            + $"\"unCompressedDataSize\":{Encoding.UTF8.GetByteCount(innerJson)},"
            + $"\"unEncodedDataSize\":{compressed.LongLength}}}";
        return Encoding.UTF8.GetBytes(outer + "sig:" + Convert.ToBase64String(new byte[32]));
    }
}
