using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using LMUPowerPack.Domain;

namespace LMUPowerPack.Settlement.SaveRefresh;

/// <summary>
/// Pure, bounded LMU save-envelope reader. It validates the observed outer shape, zlib payload,
/// UTF-8 JSON and duplicate/deep JSON rules, then extracts nullable fields. It never writes or
/// restores a save and never verifies the signature cryptographically.
/// </summary>
internal static class LmuSaveReader
{
    internal const int MaxInputBytes = 8 * 1024 * 1024;
    internal const int MaxDecompressedBytes = 8 * 1024 * 1024;
    internal const int MaxJsonDepth = 64;
    internal const int SignatureBytes = 32;
    internal const int MaxBase64Chars = ((MaxInputBytes + 2) / 3) * 4;

    private const string SignaturePrefix = "sig:";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 1024
    };

    internal static LmuSaveReadResult Read(byte[]? fileBytes)
    {
        var issues = new List<LmuSaveIssue>();
        if (fileBytes is null)
        {
            Add(issues, LmuSaveIssueKind.InvalidEnvelope, "file", "bytes are required");
            return Fail(issues);
        }
        if (fileBytes.LongLength > MaxInputBytes)
        {
            Add(issues, LmuSaveIssueKind.InputTooLarge, "file", $"input is {fileBytes.LongLength} bytes");
            return Fail(issues);
        }

        string text;
        try
        {
            text = StrictUtf8.GetString(fileBytes);
        }
        catch (DecoderFallbackException)
        {
            Add(issues, LmuSaveIssueKind.InvalidUtf8, "file", "outer envelope is not valid UTF-8");
            return Fail(issues);
        }
        if (text.Length > 0 && text[0] == '\uFEFF')
            text = text[1..];

        var jsonEnd = FindJsonObjectEnd(text);
        if (jsonEnd < 0)
        {
            Add(issues, LmuSaveIssueKind.InvalidEnvelope, "envelope", "no JSON object");
            return Fail(issues);
        }

        var jsonText = text[..jsonEnd];
        var suffix = text[jsonEnd..].Trim();
        if (!suffix.StartsWith(SignaturePrefix, StringComparison.Ordinal))
        {
            Add(issues, LmuSaveIssueKind.MissingSignature, "sig", "missing sig: suffix");
            return Fail(issues);
        }

        var signatureText = suffix[SignaturePrefix.Length..].Trim();
        if (signatureText.Length == 0)
        {
            Add(issues, LmuSaveIssueKind.MissingSignature, "sig", "empty signature");
            return Fail(issues);
        }
        try
        {
            var signature = Convert.FromBase64String(signatureText);
            if (signature.Length != SignatureBytes)
            {
                Add(issues, LmuSaveIssueKind.InvalidSignature, "sig", $"decoded {signature.Length} bytes");
                return Fail(issues);
            }
        }
        catch (FormatException)
        {
            Add(issues, LmuSaveIssueKind.InvalidSignature, "sig", "signature is not base64");
            return Fail(issues);
        }

        if (!ValidateJson(jsonText, issues))
            return Fail(issues);

        JsonDocument outer;
        try
        {
            outer = JsonDocument.Parse(jsonText, JsonOptions);
        }
        catch (JsonException)
        {
            Add(issues, LmuSaveIssueKind.InvalidEnvelope, "envelope", "invalid JSON");
            return Fail(issues);
        }

        using (outer)
        {
            var root = outer.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                Add(issues, LmuSaveIssueKind.InvalidEnvelope, "envelope", "root is not an object");
                return Fail(issues);
            }

            var allowed = new HashSet<string>(StringComparer.Ordinal)
            {
                "compressedData", "unCompressedDataSize", "unEncodedDataSize"
            };
            foreach (var property in root.EnumerateObject())
            {
                if (!allowed.Contains(property.Name))
                    Add(issues, LmuSaveIssueKind.UnknownEnvelopeField, "envelope", property.Name);
            }
            if (issues.Any(issue => issue.IsCorrupt))
                return Fail(issues);

            if (!root.TryGetProperty("compressedData", out var compressedElement)
                || compressedElement.ValueKind != JsonValueKind.String
                || string.IsNullOrEmpty(compressedElement.GetString()))
            {
                Add(issues, LmuSaveIssueKind.InvalidEnvelope, "$.compressedData", "missing or empty string");
                return Fail(issues);
            }
            var compressedText = compressedElement.GetString()!;
            if (compressedText.Length > MaxBase64Chars)
            {
                Add(issues, LmuSaveIssueKind.InputTooLarge, "$.compressedData", "base64 payload too large");
                return Fail(issues);
            }
            if (!TryReadNonNegativeInt64(root, "unCompressedDataSize", out var declaredUncompressed))
            {
                Add(issues, LmuSaveIssueKind.InvalidEnvelope, "$.unCompressedDataSize", "missing or invalid integer");
                return Fail(issues);
            }
            if (!TryReadNonNegativeInt64(root, "unEncodedDataSize", out var declaredEncoded))
            {
                Add(issues, LmuSaveIssueKind.InvalidEnvelope, "$.unEncodedDataSize", "missing or invalid integer");
                return Fail(issues);
            }
            if (declaredUncompressed > MaxDecompressedBytes)
            {
                Add(issues, LmuSaveIssueKind.DecompressedTooLarge, "$.unCompressedDataSize",
                    $"declared {declaredUncompressed} bytes");
                return Fail(issues);
            }
            if (declaredEncoded > MaxInputBytes)
            {
                Add(issues, LmuSaveIssueKind.InputTooLarge, "$.unEncodedDataSize",
                    $"declared {declaredEncoded} bytes");
                return Fail(issues);
            }

            byte[] compressed;
            try
            {
                compressed = Convert.FromBase64String(compressedText);
            }
            catch (FormatException)
            {
                Add(issues, LmuSaveIssueKind.Base64Invalid, "$.compressedData", "not base64");
                return Fail(issues);
            }
            if (compressed.LongLength != declaredEncoded)
            {
                Add(issues, LmuSaveIssueKind.CompressedSizeMismatch, "$.compressedData",
                    $"decoded {compressed.LongLength}, declared {declaredEncoded}");
                return Fail(issues);
            }
            if (compressed.LongLength > MaxInputBytes)
            {
                Add(issues, LmuSaveIssueKind.InputTooLarge, "$.compressedData",
                    $"decoded {compressed.LongLength} bytes");
                return Fail(issues);
            }

            var decompressed = Decompress(compressed, issues);
            if (decompressed is null)
                return Fail(issues);
            if (decompressed.LongLength != declaredUncompressed)
            {
                Add(issues, LmuSaveIssueKind.UncompressedSizeMismatch, "$.unCompressedDataSize",
                    $"decompressed {decompressed.LongLength}, declared {declaredUncompressed}");
                return Fail(issues);
            }
            if (decompressed.LongLength > MaxDecompressedBytes)
            {
                Add(issues, LmuSaveIssueKind.DecompressedTooLarge, "$.unCompressedDataSize",
                    $"decompressed {decompressed.LongLength} bytes");
                return Fail(issues);
            }

            string innerJson;
            try
            {
                innerJson = StrictUtf8.GetString(decompressed);
            }
            catch (DecoderFallbackException)
            {
                Add(issues, LmuSaveIssueKind.InvalidUtf8, "payload", "decompressed JSON is not valid UTF-8");
                return Fail(issues);
            }
            if (innerJson.Length > 0 && innerJson[0] == '\uFEFF')
                innerJson = innerJson[1..];

            if (!ValidateJson(innerJson, issues))
                return Fail(issues);

            JsonDocument inner;
            try
            {
                inner = JsonDocument.Parse(innerJson, JsonOptions);
            }
            catch (JsonException)
            {
                Add(issues, LmuSaveIssueKind.JsonInvalid, "payload", "invalid JSON");
                return Fail(issues);
            }

            using (inner)
            {
                var payloadRoot = inner.RootElement;
                if (payloadRoot.ValueKind != JsonValueKind.Object)
                {
                    Add(issues, LmuSaveIssueKind.JsonInvalid, "payload", "root is not an object");
                    return Fail(issues);
                }

                var saveVersion = ReadRequiredInt32(payloadRoot, "saveVersion", "$.saveVersion", issues);
                if (saveVersion is null || saveVersion != LmuSaveVersions.SupportedSaveVersion)
                {
                    Add(issues, LmuSaveIssueKind.UnsupportedSaveVersion, "$.saveVersion",
                        saveVersion is null
                            ? "missing or invalid"
                            : $"unsupported version {saveVersion}");
                    return Fail(issues);
                }

                var observation = ExtractObservation(payloadRoot, saveVersion.Value, issues);
                return new LmuSaveReadResult(observation, issues.ToImmutableArray()) { InnerJson = innerJson };
            }
        }
    }

    private static LmuSaveObservation ExtractObservation(
        JsonElement root, int saveVersion, List<LmuSaveIssue> issues)
    {
        var uniqueSessionId = ReadOptionalInt64(root, "uniqueSessionID", "$.uniqueSessionID", issues);
        var currentSession = ReadOptionalInt32(root, "currentSession", "$.currentSession", issues);
        var sessionState = ReadOptionalInt32(root, "sessionState", "$.sessionState", issues);
        var sessionFinished = ReadRequiredBool(root, "sessionFinished", "$.sessionFinished", issues);
        var sessionET = ReadRequiredDouble(root, "sessionET", "$.sessionET", issues, minimum: 0);

        string? scene = null;
        string? vehicle = null;
        var grid = ImmutableArray<string>.Empty;
        double? raceTime = null;
        double? qualifyingLength = null;
        double? practiceLength = null;
        double? raceLength = null;
        double? raceFinishCriteria = null;
        int? opponents = null;
        double? raceTimer = null;
        int? numQualSessions = null;
        int? numRaceSessions = null;
        int? driversPerVehicleAi = null;
        int? driversPerVehiclePlayer = null;
        int? aiVehicleCount = null;

        if (TryRequiredObject(root, "SessionPreset", "$.SessionPreset", issues, out var preset))
        {
            if (TryRequiredObject(preset, "Player", "$.SessionPreset.Player", issues, out var player))
            {
                if (TryRequiredObject(player, "SCENE", "$.SessionPreset.Player.SCENE", issues, out var sceneElement))
                    scene = ReadRequiredString(sceneElement, "Scene Description",
                        "$.SessionPreset.Player.SCENE.Scene Description", issues);

                if (TryRequiredObject(player, "DRIVER", "$.SessionPreset.Player.DRIVER", issues, out var driver))
                    vehicle = ReadRequiredString(driver, "Vehicle",
                        "$.SessionPreset.Player.DRIVER.Vehicle", issues);

                if (TryRequiredObject(player, "Game Options", "$.SessionPreset.Player.Game Options", issues, out var options))
                {
                    raceTime = ReadRequiredDouble(options, "Race Time",
                        "$.SessionPreset.Player.Game Options.Race Time", issues, minimum: 0);
                    qualifyingLength = ReadRequiredDouble(options, "qualifying length",
                        "$.SessionPreset.Player.Game Options.qualifying length", issues, minimum: 0);
                    practiceLength = ReadRequiredDouble(options, "practice length",
                        "$.SessionPreset.Player.Game Options.practice length", issues, minimum: 0);
                    raceLength = ReadOptionalDouble(options, "Race Length",
                        "$.SessionPreset.Player.Game Options.Race Length", issues, minimum: 0);
                    raceFinishCriteria = ReadOptionalDouble(options, "Race Finish Criteria",
                        "$.SessionPreset.Player.Game Options.Race Finish Criteria", issues, minimum: 0);
                    opponents = ReadOptionalInt32(options, "Opponents",
                        "$.SessionPreset.Player.Game Options.Opponents", issues, minimum: 0);
                    driversPerVehicleAi = ReadOptionalInt32(options, "Drivers Per Vehicle AI",
                        "$.SessionPreset.Player.Game Options.Drivers Per Vehicle AI", issues, minimum: 0);
                    driversPerVehiclePlayer = ReadOptionalInt32(options, "Drivers Per Vehicle Player",
                        "$.SessionPreset.Player.Game Options.Drivers Per Vehicle Player", issues, minimum: 0);
                }

                if (TryOptionalObject(player, "Race Conditions",
                        "$.SessionPreset.Player.Race Conditions", issues, out var raceConditions))
                {
                    numQualSessions = ReadOptionalInt32(raceConditions, "Num Qual Sessions",
                        "$.SessionPreset.Player.Race Conditions.Num Qual Sessions", issues, minimum: 0);
                    numRaceSessions = ReadOptionalInt32(raceConditions, "Num Race Sessions",
                        "$.SessionPreset.Player.Race Conditions.Num Race Sessions", issues, minimum: 0);
                    raceTimer = ReadOptionalDouble(raceConditions, "Race Timer",
                        "$.SessionPreset.Player.Race Conditions.Race Timer", issues, minimum: 0);
                }
            }

            grid = ReadStringArray(preset, "Grid", "$.SessionPreset.Grid", issues);
            aiVehicleCount = ReadArrayCount(preset, "aiVehicles", "$.SessionPreset.aiVehicles", issues);
        }

        // These fields describe the checkpoint for display only. An absent or malformed
        // optional field must not affect whether the save matches the attempt.
        root.TryGetProperty("playerVehicle", out var playerVehicle);
        var endTime = ReadDisplayTime(root, "endET");
        var remainingTime = sessionET is { } elapsed && endTime is { } end
            && (LmuSaveMatcher.KindForNativeStage(currentSession) != SessionKind.Race || raceFinishCriteria == 2)
                ? TimeSpan.FromSeconds(Math.Max(0, end.TotalSeconds - elapsed)) : (TimeSpan?)null;
        return new LmuSaveObservation(
            saveVersion,
            uniqueSessionId,
            currentSession,
            sessionState,
            sessionFinished,
            sessionET,
            scene,
            vehicle,
            grid,
            raceTime,
            qualifyingLength,
            practiceLength,
            raceLength,
            raceFinishCriteria,
            opponents,
            raceTimer,
            numQualSessions,
            numRaceSessions,
            driversPerVehicleAi,
            driversPerVehiclePlayer,
            aiVehicleCount)
        {
            RemainingTime = remainingTime,
            OverallPosition = ReadDisplayInt(playerVehicle, "place", 1),
            ClassPosition = ReadDisplayInt(playerVehicle, "placeInClass", 1),
            CompletedLaps = ReadDisplayInt(playerVehicle, "totalLaps", 0),
            BestLap = ReadDisplayTime(playerVehicle, "bestLapTime")
        };
    }

    private static int? ReadDisplayInt(JsonElement obj, string name, int minimum) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number >= minimum
            ? number : null;

    private static TimeSpan? ReadDisplayTime(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var seconds)
        && seconds > 0 && seconds < TimeSpan.MaxValue.TotalSeconds ? TimeSpan.FromSeconds(seconds) : null;

    private static bool ValidateJson(string jsonText, List<LmuSaveIssue> issues)
    {
        byte[] bytes;
        try
        {
            bytes = Encoding.UTF8.GetBytes(jsonText);
        }
        catch (ArgumentException)
        {
            Add(issues, LmuSaveIssueKind.JsonInvalid, "$", "JSON text is not valid UTF-16");
            return false;
        }

        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = 1024
        });
        var objects = new Stack<HashSet<string>>();
        var depth = 0;

        try
        {
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        depth++;
                        if (depth > MaxJsonDepth)
                        {
                            Add(issues, LmuSaveIssueKind.JsonTooDeep, "$", $"depth exceeds {MaxJsonDepth}");
                            return false;
                        }
                        objects.Push(new HashSet<string>(StringComparer.Ordinal));
                        break;
                    case JsonTokenType.EndObject:
                        if (objects.Count == 0)
                        {
                            Add(issues, LmuSaveIssueKind.JsonInvalid, "$", "unbalanced object");
                            return false;
                        }
                        objects.Pop();
                        depth--;
                        break;
                    case JsonTokenType.StartArray:
                        depth++;
                        if (depth > MaxJsonDepth)
                        {
                            Add(issues, LmuSaveIssueKind.JsonTooDeep, "$", $"depth exceeds {MaxJsonDepth}");
                            return false;
                        }
                        break;
                    case JsonTokenType.EndArray:
                        depth--;
                        break;
                    case JsonTokenType.PropertyName:
                        if (objects.Count == 0)
                        {
                            Add(issues, LmuSaveIssueKind.JsonInvalid, "$", "property outside object");
                            return false;
                        }
                        string name;
                        try
                        {
                            name = reader.GetString() ?? string.Empty;
                        }
                        catch (InvalidOperationException exception)
                        {
                            Add(issues, LmuSaveIssueKind.JsonInvalid, "property",
                                $"invalid UTF-16 string escape: {exception.Message}");
                            return false;
                        }
                        if (!objects.Peek().Add(name))
                        {
                            Add(issues, LmuSaveIssueKind.DuplicateJsonProperty, name, "duplicate JSON property");
                            return false;
                        }
                        break;
                    case JsonTokenType.String:
                        try
                        {
                            _ = reader.GetString();
                        }
                        catch (InvalidOperationException exception)
                        {
                            Add(issues, LmuSaveIssueKind.JsonInvalid, "string",
                                $"invalid UTF-16 string escape: {exception.Message}");
                            return false;
                        }
                        break;
                }
            }
        }
        catch (JsonException)
        {
            Add(issues, LmuSaveIssueKind.JsonInvalid, "$", "invalid JSON");
            return false;
        }

        if (objects.Count != 0 || depth != 0)
        {
            Add(issues, LmuSaveIssueKind.JsonInvalid, "$", "unbalanced JSON");
            return false;
        }
        return true;
    }

    private static byte[]? Decompress(byte[] compressed, List<LmuSaveIssue> issues)
    {
        try
        {
            using var input = new CompressedInput(compressed);
            using (var zlib = new ZLibStream(input, CompressionMode.Decompress))
            {
                using var output = new MemoryStream();
                var buffer = new byte[81920];
                int read;
                while ((read = zlib.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (output.Length + read > MaxDecompressedBytes)
                    {
                        Add(issues, LmuSaveIssueKind.DecompressedTooLarge, "payload",
                            $"decompressed exceeds {MaxDecompressedBytes} bytes");
                        return null;
                    }
                    output.Write(buffer, 0, read);
                }

                if (input.Position != input.Length)
                {
                    Add(issues, LmuSaveIssueKind.ZlibInvalid, "payload",
                        "compressed payload has trailing data or was not fully consumed");
                    return null;
                }
                return output.ToArray();
            }
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException)
        {
            Add(issues, LmuSaveIssueKind.ZlibInvalid, "payload", exception.Message);
            return null;
        }
    }

    /// <summary>
    /// Bounded compressed-input wrapper. A native inflater that needs bytes after EOF gets an
    /// InvalidDataException instead of a silent zero; the final byte is held back for one more
    /// request so a completed stream can be distinguished from trailing data. This keeps native
    /// zlib header/trailer/Adler validation without reflection or a new dependency.
    /// </summary>
    private sealed class CompressedInput : Stream
    {
        private readonly byte[] _data;
        private int _position;

        internal CompressedInput(byte[] data) => _data = data;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            if (offset < 0 || count < 0 || offset + count > buffer.Length)
                throw new ArgumentOutOfRangeException(nameof(offset));
            return ReadCore(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer) => ReadCore(buffer);

        private int ReadCore(Span<byte> buffer)
        {
            if (buffer.Length == 0)
                return 0;
            if (_position >= _data.Length)
                throw new InvalidDataException(
                    "Compressed save payload ended before the zlib stream completed.");

            var remaining = _data.Length - _position;
            var count = Math.Min(buffer.Length, remaining);
            if (count == remaining && remaining > 1)
                count--; // leave one byte for a subsequent request
            _data.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static int FindJsonObjectEnd(string text)
    {
        var start = 0;
        while (start < text.Length && char.IsWhiteSpace(text[start]))
            start++;
        if (start >= text.Length || text[start] != '{')
            return -1;

        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var i = start; i < text.Length; i++)
        {
            var ch = text[i];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (ch == '\\')
                {
                    escaped = true;
                }
                else if (ch == '"')
                {
                    inString = false;
                }
                continue;
            }

            if (ch == '"')
            {
                inString = true;
            }
            else if (ch == '{')
            {
                depth++;
            }
            else if (ch == '}')
            {
                depth--;
                if (depth == 0)
                    return i + 1;
            }
        }
        return -1;
    }

    private static bool TryReadNonNegativeInt64(JsonElement parent, string name, out long value)
    {
        value = 0;
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var element))
            return false;
        if (element.ValueKind != JsonValueKind.Number)
            return false;
        if (element.TryGetInt64(out value))
            return value >= 0;
        if (element.TryGetDouble(out var number)
            && double.IsFinite(number)
            && number >= 0
            && number == Math.Truncate(number)
            && number <= long.MaxValue)
        {
            value = (long)number;
            return true;
        }
        return false;
    }

    private static bool TryRequiredObject(
        JsonElement parent, string name, string path, List<LmuSaveIssue> issues, out JsonElement value)
    {
        value = default;
        if (parent.ValueKind != JsonValueKind.Object)
        {
            Add(issues, LmuSaveIssueKind.InvalidField, path, "parent is not an object");
            return false;
        }
        if (!parent.TryGetProperty(name, out value) || value.ValueKind == JsonValueKind.Null)
        {
            Add(issues, LmuSaveIssueKind.MissingField, path, "missing");
            return false;
        }
        if (value.ValueKind != JsonValueKind.Object)
        {
            Add(issues, LmuSaveIssueKind.InvalidField, path, "expected object");
            return false;
        }
        return true;
    }

    private static bool TryOptionalObject(
        JsonElement parent, string name, string path, List<LmuSaveIssue> issues, out JsonElement value)
    {
        value = default;
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var element)
            || element.ValueKind == JsonValueKind.Null)
            return false;
        if (element.ValueKind != JsonValueKind.Object)
        {
            Add(issues, LmuSaveIssueKind.InvalidField, path, "expected object");
            return false;
        }
        value = element;
        return true;
    }

    private static string? ReadRequiredString(
        JsonElement parent, string name, string path, List<LmuSaveIssue> issues)
    {
        if (parent.ValueKind != JsonValueKind.Object
            || !parent.TryGetProperty(name, out var element)
            || element.ValueKind == JsonValueKind.Null)
        {
            Add(issues, LmuSaveIssueKind.MissingField, path, "missing");
            return null;
        }
        if (element.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(element.GetString()))
        {
            Add(issues, LmuSaveIssueKind.InvalidField, path, "expected non-empty string");
            return null;
        }
        return element.GetString()!.Trim();
    }

    private static bool? ReadRequiredBool(
        JsonElement parent, string name, string path, List<LmuSaveIssue> issues)
    {
        if (parent.ValueKind != JsonValueKind.Object
            || !parent.TryGetProperty(name, out var element)
            || element.ValueKind == JsonValueKind.Null)
        {
            Add(issues, LmuSaveIssueKind.MissingField, path, "missing");
            return null;
        }
        if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            Add(issues, LmuSaveIssueKind.InvalidField, path, "expected boolean");
            return null;
        }
        return element.GetBoolean();
    }

    private static int? ReadRequiredInt32(
        JsonElement parent, string name, string path, List<LmuSaveIssue> issues)
    {
        if (parent.ValueKind != JsonValueKind.Object
            || !parent.TryGetProperty(name, out var element)
            || element.ValueKind == JsonValueKind.Null)
        {
            Add(issues, LmuSaveIssueKind.MissingField, path, "missing");
            return null;
        }
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var value))
        {
            Add(issues, LmuSaveIssueKind.InvalidField, path, "expected 32-bit integer");
            return null;
        }
        return value;
    }

    private static int? ReadOptionalInt32(
        JsonElement parent, string name, string path, List<LmuSaveIssue> issues, int minimum = int.MinValue)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var element)
            || element.ValueKind == JsonValueKind.Null)
            return null;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var value) || value < minimum)
        {
            Add(issues, LmuSaveIssueKind.InvalidField, path, "expected integer");
            return null;
        }
        return value;
    }

    private static long? ReadOptionalInt64(
        JsonElement parent, string name, string path, List<LmuSaveIssue> issues)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var element)
            || element.ValueKind == JsonValueKind.Null)
            return null;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt64(out var value))
        {
            Add(issues, LmuSaveIssueKind.InvalidField, path, "expected 64-bit integer");
            return null;
        }
        return value;
    }

    private static double? ReadRequiredDouble(
        JsonElement parent, string name, string path, List<LmuSaveIssue> issues, double minimum)
    {
        if (parent.ValueKind != JsonValueKind.Object
            || !parent.TryGetProperty(name, out var element)
            || element.ValueKind == JsonValueKind.Null)
        {
            Add(issues, LmuSaveIssueKind.MissingField, path, "missing");
            return null;
        }
        return ReadDoubleElement(element, path, issues, minimum);
    }

    private static double? ReadOptionalDouble(
        JsonElement parent, string name, string path, List<LmuSaveIssue> issues, double minimum)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var element)
            || element.ValueKind == JsonValueKind.Null)
            return null;
        return ReadDoubleElement(element, path, issues, minimum);
    }

    private static double? ReadDoubleElement(
        JsonElement element, string path, List<LmuSaveIssue> issues, double minimum)
    {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out var value))
        {
            Add(issues, LmuSaveIssueKind.InvalidField, path, "expected number");
            return null;
        }
        if (!double.IsFinite(value) || value < minimum)
        {
            Add(issues, LmuSaveIssueKind.InvalidField, path, "expected finite non-negative number");
            return null;
        }
        return value;
    }

    private static ImmutableArray<string> ReadStringArray(
        JsonElement parent, string name, string path, List<LmuSaveIssue> issues)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var element)
            || element.ValueKind == JsonValueKind.Null)
            return ImmutableArray<string>.Empty;
        if (element.ValueKind != JsonValueKind.Array)
        {
            Add(issues, LmuSaveIssueKind.InvalidField, path, "expected array");
            return ImmutableArray<string>.Empty;
        }

        var values = ImmutableArray.CreateBuilder<string>();
        var invalid = false;
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
                values.Add(item.GetString()!);
            else
                invalid = true;
        }
        if (invalid)
            Add(issues, LmuSaveIssueKind.InvalidField, path, "array contains non-string values");
        return values.ToImmutable();
    }

    private static int? ReadArrayCount(
        JsonElement parent, string name, string path, List<LmuSaveIssue> issues)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var element)
            || element.ValueKind == JsonValueKind.Null)
            return null;
        if (element.ValueKind != JsonValueKind.Array)
        {
            Add(issues, LmuSaveIssueKind.InvalidField, path, "expected array");
            return null;
        }
        return element.GetArrayLength();
    }

    private static LmuSaveReadResult Fail(List<LmuSaveIssue> issues) =>
        new(null, issues.ToImmutableArray());

    private static void Add(List<LmuSaveIssue> issues, LmuSaveIssueKind kind, string path, string detail) =>
        issues.Add(new LmuSaveIssue(kind, path, detail));
}
