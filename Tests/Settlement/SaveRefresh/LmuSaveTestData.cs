using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using LMUPowerPack.Domain;
using LMUPowerPack.Settlement.SaveRefresh;

namespace LMUPowerPack.Tests.Settlement.SaveRefresh;

internal static class LmuSaveTestData
{
    internal static readonly DateTimeOffset DefaultAttemptStart =
        new(2026, 10, 22, 12, 0, 0, TimeSpan.Zero);

    internal static readonly DateTimeOffset DefaultScanTime =
        DefaultAttemptStart.AddHours(1);

    internal static readonly string FakeRoot =
        Path.Combine(Path.GetTempPath(), "opencode", "save-refresh-fixture");

    internal static string TempRoot() =>
        Path.Combine(Path.GetTempPath(), "opencode", "save-refresh-" + Guid.NewGuid().ToString("N"));

    internal static string InnerJson(
        int? saveVersion = 18,
        long? uniqueSessionId = 2426641870,
        int? currentSession = 10,
        int? sessionState = 0,
        bool? sessionFinished = false,
        double? sessionET = 235.872497558594,
        string? scene = "MONZAWEC",
        string? vehicle = "Proton Competition 2025 #88:LM",
        string[]? grid = null,
        double? raceTime = 20,
        double? qualifyingLength = 10,
        double? practiceLength = 30,
        double? raceLength = 0.013888888992369175,
        double? raceFinishCriteria = 2,
        int? opponents = 0,
        double? raceTimer = 3600,
        int? numQualSessions = 0,
        int? numRaceSessions = 1,
        int? driversPerVehicleAi = 1,
        int? driversPerVehiclePlayer = 1,
        int? aiVehicleCount = 0,
        bool includeSessionPreset = true,
        bool includePlayer = true,
        bool includeScene = true,
        bool includeDriver = true,
        bool includeGameOptions = true)
    {
        var root = new JsonObject();
        if (saveVersion is not null) root["saveVersion"] = JsonValue.Create(saveVersion.Value);
        if (uniqueSessionId is not null) root["uniqueSessionID"] = JsonValue.Create(uniqueSessionId.Value);
        if (currentSession is not null) root["currentSession"] = JsonValue.Create(currentSession.Value);
        if (sessionState is not null) root["sessionState"] = JsonValue.Create(sessionState.Value);
        if (sessionFinished is not null) root["sessionFinished"] = JsonValue.Create(sessionFinished.Value);
        if (sessionET is not null) root["sessionET"] = JsonValue.Create(sessionET.Value);

        if (includeSessionPreset)
        {
            var preset = new JsonObject();
            if (includePlayer)
            {
                var player = new JsonObject();
                if (includeScene)
                {
                    var sceneObject = new JsonObject();
                    if (scene is not null) sceneObject["Scene Description"] = JsonValue.Create(scene);
                    player["SCENE"] = sceneObject;
                }
                if (includeDriver)
                {
                    var driverObject = new JsonObject();
                    if (vehicle is not null) driverObject["Vehicle"] = JsonValue.Create(vehicle);
                    player["DRIVER"] = driverObject;
                }
                if (includeGameOptions)
                {
                    var options = new JsonObject();
                    if (raceTime is not null) options["Race Time"] = JsonValue.Create(raceTime.Value);
                    if (qualifyingLength is not null)
                        options["qualifying length"] = JsonValue.Create(qualifyingLength.Value);
                    if (practiceLength is not null)
                        options["practice length"] = JsonValue.Create(practiceLength.Value);
                    if (raceLength is not null) options["Race Length"] = JsonValue.Create(raceLength.Value);
                    if (raceFinishCriteria is not null)
                        options["Race Finish Criteria"] = JsonValue.Create(raceFinishCriteria.Value);
                    if (opponents is not null) options["Opponents"] = JsonValue.Create(opponents.Value);
                    if (driversPerVehicleAi is not null)
                        options["Drivers Per Vehicle AI"] = JsonValue.Create(driversPerVehicleAi.Value);
                    if (driversPerVehiclePlayer is not null)
                        options["Drivers Per Vehicle Player"] = JsonValue.Create(driversPerVehiclePlayer.Value);
                    player["Game Options"] = options;
                }

                if (numQualSessions is not null || numRaceSessions is not null || raceTimer is not null)
                {
                    var raceConditions = new JsonObject();
                    if (numQualSessions is not null)
                        raceConditions["Num Qual Sessions"] = JsonValue.Create(numQualSessions.Value);
                    if (numRaceSessions is not null)
                        raceConditions["Num Race Sessions"] = JsonValue.Create(numRaceSessions.Value);
                    if (raceTimer is not null)
                        raceConditions["Race Timer"] = JsonValue.Create(raceTimer.Value);
                    player["Race Conditions"] = raceConditions;
                }
                preset["Player"] = player;
            }

            if (grid is not null)
            {
                var gridArray = new JsonArray();
                foreach (var item in grid)
                    gridArray.Add(item);
                preset["Grid"] = gridArray;
            }

            if (aiVehicleCount is > 0)
            {
                var ai = new JsonArray();
                for (var i = 0; i < aiVehicleCount.Value; i++)
                    ai.Add($"AI{i}");
                preset["aiVehicles"] = ai;
            }
            root["SessionPreset"] = preset;
        }

        return root.ToJsonString();
    }

    internal static byte[] Envelope(
        string innerJson,
        long? uncompressedSize = null,
        long? encodedSize = null,
        string? compressedDataOverride = null,
        bool appendSignature = true,
        int signatureBytes = 32)
    {
        var compressed = Compress(innerJson);
        var compressedText = compressedDataOverride ?? Convert.ToBase64String(compressed);
        var encoded = encodedSize ?? compressed.LongLength;
        var uncompressed = uncompressedSize ?? Encoding.UTF8.GetByteCount(innerJson);
        var outer = $"{{\"compressedData\":\"{compressedText}\",\"unCompressedDataSize\":{uncompressed},\"unEncodedDataSize\":{encoded}}}";
        var signature = appendSignature
            ? "sig:" + Convert.ToBase64String(new byte[signatureBytes])
            : string.Empty;
        return Encoding.UTF8.GetBytes(outer + signature);
    }

    internal static byte[] RawEnvelope(string outerJson, int signatureBytes = 32) =>
        Encoding.UTF8.GetBytes(outerJson + "sig:" + Convert.ToBase64String(new byte[signatureBytes]));

    internal static byte[] Compress(string text)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            zlib.Write(bytes, 0, bytes.Length);
        }
        return output.ToArray();
    }

    internal static LmuSaveObservation Observation(
        bool? sessionFinished = false,
        double? sessionET = 100,
        string? scene = "MONZAWEC",
        string? vehicle = "Proton Competition 2025 #88:LM",
        double? raceTime = 20,
        double? qualifyingLength = 10,
        double? practiceLength = 30,
        string[]? grid = null,
        long? uniqueSessionId = 1,
        int? currentSession = 10,
        int? sessionState = 0,
        int saveVersion = 18) =>
        new(
            saveVersion,
            uniqueSessionId,
            currentSession,
            sessionState,
            sessionFinished,
            sessionET,
            scene,
            vehicle,
            grid is null ? ImmutableArray<string>.Empty : ImmutableArray.CreateRange(grid),
            raceTime,
            qualifyingLength,
            practiceLength,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null);

    internal static LmuSaveEntry Entry(
        string name,
        LmuSaveObservation? save,
        LmuSaveCategory category = LmuSaveCategory.RaceWeekend,
        string? sha = null,
        long? length = null,
        DateTimeOffset? lastWrite = null,
        ImmutableArray<LmuSaveIssue>? issues = null)
    {
        var categoryPath = Path.Combine(FakeRoot, category == LmuSaveCategory.RaceWeekend
            ? LmuSaveScanner.RaceWeekendDirectory
            : LmuSaveScanner.BackupDirectory);
        return new LmuSaveEntry(
            name,
            category,
            Path.Combine(categoryPath, name),
            sha ?? $"HASH-{name}",
            length ?? 100,
            lastWrite ?? DefaultScanTime.AddMinutes(-10),
            save,
            issues ?? ImmutableArray<LmuSaveIssue>.Empty);
    }

    internal static LmuSaveScanResult Scan(
        IEnumerable<LmuSaveEntry> entries,
        LmuSaveScanStatus status = LmuSaveScanStatus.Complete,
        DateTimeOffset? scannedAt = null,
        DateTimeOffset? completedAt = null,
        string? root = null,
        ImmutableArray<LmuSaveIssue>? issues = null)
    {
        var array = entries.ToImmutableArray();
        var start = scannedAt ?? DefaultScanTime;
        var end = completedAt ?? start;
        return new LmuSaveScanResult(
            root ?? FakeRoot,
            status,
            start,
            end,
            array,
            issues ?? ImmutableArray<LmuSaveIssue>.Empty,
            LmuSaveFingerprints.Set(array));
    }

    internal static LmuSaveBaseline Baseline(
        IEnumerable<LmuSaveEntry> entries,
        DateTimeOffset? capturedAt = null,
        string? root = null)
    {
        var array = entries.ToImmutableArray();
        var baselineEntries = array
            .Select(entry => new LmuSaveBaselineEntry(
                entry.Name, entry.Category, entry.AbsolutePath, entry.Sha256, entry.Length,
                entry.LastWriteTimeUtc))
            .ToImmutableArray();
        return new LmuSaveBaseline(
            root ?? FakeRoot,
            capturedAt ?? DefaultAttemptStart - TimeSpan.FromMinutes(5),
            baselineEntries,
            LmuSaveFingerprints.Set(array),
            LmuSaveVersions.RulesVersion);
    }

    internal static LmuSaveMatchInput Input(
        LmuSaveScanResult? snapshot,
        LmuSaveBaseline? baseline,
        DateTimeOffset? attemptStart = null,
        SessionKind kind = SessionKind.Race,
        string expectedScene = "MONZAWEC",
        string expectedVehicle = "Proton Competition 2025 #88:LM",
        double expectedDuration = 20,
        string? expectedCar = null,
        string mappingProfile = "test-mapping-v1",
        string frozenConfig = "freeze-v1",
        string attemptId = "attempt-1",
        string sessionId = "session-1") =>
        new(
            attemptId,
            sessionId,
            kind,
            attemptStart ?? DefaultAttemptStart,
            baseline,
            snapshot,
            expectedScene,
            expectedVehicle,
            expectedDuration,
            mappingProfile,
            frozenConfig,
            expectedCar);
}

internal sealed class FakeSaveFileSystem : ILmuSaveFileSystem
{
    internal sealed class FakeFile
    {
        internal FakeFile(byte[] bytes, DateTimeOffset lastWrite)
        {
            Bytes = bytes;
            LastWrite = lastWrite;
        }

        internal byte[] Bytes { get; set; }
        internal DateTimeOffset LastWrite { get; set; }
        internal long? LengthOverride { get; set; }
    }

    private int _readCount;
    private int _getFilesCount;

    internal FakeSaveFileSystem(string root)
    {
        Root = root;
        Directories.Add(root);
    }

    internal string Root { get; }
    internal Dictionary<string, FakeFile> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal HashSet<string> Directories { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal HashSet<string> ReparseFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal HashSet<string> ReparseDirectories { get; } = new(StringComparer.OrdinalIgnoreCase);

    internal Func<string, Exception?>? GetFilesError { get; set; }
    internal Func<string, Exception?>? GetDirectoriesError { get; set; }
    internal Func<string, Exception?>? ReadError { get; set; }
    internal Func<string, Exception?>? AttributesError { get; set; }
    internal Func<string, Exception?>? LengthError { get; set; }
    internal Func<string, Exception?>? WriteTimeError { get; set; }
    internal Action<string, int>? OnReadCompleted { get; set; }
    internal Action<string, int>? OnGetFilesCompleted { get; set; }

    internal void AddDirectory(string path) => Directories.Add(path);

    internal void AddFile(string path, byte[] bytes, DateTimeOffset? lastWrite = null)
    {
        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent))
            Directories.Add(parent);
        Files[path] = new FakeFile(bytes, lastWrite ?? LmuSaveTestData.DefaultScanTime.AddMinutes(-10));
    }

    public bool DirectoryExists(string path) => Directories.Contains(path);
    public bool FileExists(string path) => Files.ContainsKey(path);

    public FileAttributes GetAttributes(string path)
    {
        var error = AttributesError?.Invoke(path);
        if (error is not null) throw error;
        if (Directories.Contains(path))
            return FileAttributes.Directory
                   | (ReparseDirectories.Contains(path) ? FileAttributes.ReparsePoint : 0);
        if (Files.ContainsKey(path))
            return FileAttributes.Normal
                   | (ReparseFiles.Contains(path) ? FileAttributes.ReparsePoint : 0);
        throw new FileNotFoundException(path);
    }

    public DateTime GetLastWriteTimeUtc(string path)
    {
        var error = WriteTimeError?.Invoke(path);
        if (error is not null) throw error;
        if (!Files.TryGetValue(path, out var file)) throw new FileNotFoundException(path);
        return file.LastWrite.UtcDateTime;
    }

    public long GetFileLength(string path)
    {
        var error = LengthError?.Invoke(path);
        if (error is not null) throw error;
        if (!Files.TryGetValue(path, out var file)) throw new FileNotFoundException(path);
        return file.LengthOverride ?? file.Bytes.LongLength;
    }

    public string[] GetFiles(string path)
    {
        var error = GetFilesError?.Invoke(path);
        if (error is not null) throw error;
        if (!Directories.Contains(path)) throw new DirectoryNotFoundException(path);
        var files = Files.Keys
            .Where(file => string.Equals(Path.GetDirectoryName(file), path, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        _getFilesCount++;
        OnGetFilesCompleted?.Invoke(path, _getFilesCount);
        return files;
    }

    public string[] GetDirectories(string path)
    {
        var error = GetDirectoriesError?.Invoke(path);
        if (error is not null) throw error;
        if (!Directories.Contains(path)) throw new DirectoryNotFoundException(path);
        return Directories
            .Where(directory => !string.Equals(directory, path, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetDirectoryName(directory), path, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    public byte[] ReadAllBytes(string path, int maxBytes)
    {
        var error = ReadError?.Invoke(path);
        if (error is not null) throw error;
        if (!Files.TryGetValue(path, out var file)) throw new FileNotFoundException(path);
        if (file.Bytes.LongLength > maxBytes) throw new LmuSaveFileReadLimitException(path, maxBytes);
        _readCount++;
        var bytes = file.Bytes.ToArray();
        OnReadCompleted?.Invoke(path, _readCount);
        return bytes;
    }
}
