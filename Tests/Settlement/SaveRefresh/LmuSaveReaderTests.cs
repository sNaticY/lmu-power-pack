using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using LMUPowerPack.Settlement.SaveRefresh;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.SaveRefresh;

public sealed class LmuSaveReaderTests
{
    [Fact]
    public void ValidEnvelopeExtractsNullableFieldsAndPlayerFields()
    {
        var json = LmuSaveTestData.InnerJson(
            grid: ["88_25_PROTEFF5EDCF", "OTHER"],
            aiVehicleCount: 17);
        var result = LmuSaveReader.Read(LmuSaveTestData.Envelope(json));

        Assert.False(result.IsCorrupt);
        Assert.Empty(result.Issues);
        var save = Assert.IsType<LmuSaveObservation>(result.Save);
        Assert.Equal(18, save.SaveVersion);
        Assert.Equal(2426641870L, save.UniqueSessionId);
        Assert.Equal(10, save.CurrentSession);
        Assert.Equal(0, save.SessionState);
        Assert.False(save.SessionFinished);
        Assert.Equal(235.872497558594, save.SessionET!.Value, 6);
        Assert.Equal("MONZAWEC", save.SceneDescription);
        Assert.Equal("Proton Competition 2025 #88:LM", save.PlayerVehicleDisplay);
        Assert.Equal(2, save.Grid.Length);
        Assert.Equal("88_25_PROTEFF5EDCF", save.Grid[0]);
        Assert.Equal(20, save.RaceTimeMinutes);
        Assert.Equal(10, save.QualifyingLengthMinutes);
        Assert.Equal(30, save.PracticeLengthMinutes);
        Assert.Equal(0.013888888992369175, save.RaceLength!.Value, 12);
        Assert.Equal(2, save.RaceFinishCriteria);
        Assert.Equal(0, save.Opponents);
        Assert.Equal(3600, save.RaceTimerSeconds);
        Assert.Equal(0, save.NumQualSessions);
        Assert.Equal(1, save.NumRaceSessions);
        Assert.Equal(1, save.DriversPerVehicleAi);
        Assert.Equal(1, save.DriversPerVehiclePlayer);
        Assert.Equal(17, save.AiVehicleCount);
        Assert.True(save.IsMidSessionCandidate);
    }

    [Fact]
    public void Saved_progress_uses_the_native_clock_and_ignores_unavailable_display_fields()
    {
        var json = JsonNode.Parse(LmuSaveTestData.InnerJson(sessionET: 390.565))!.AsObject();
        json["endET"] = 1568.922;
        json["playerVehicle"] = JsonNode.Parse("""{"place":17,"placeInClass":"unknown","totalLaps":1,"bestLapTime":162.968}""");
        var result = LmuSaveReader.Read(LmuSaveTestData.Envelope(json.ToJsonString()));

        Assert.Empty(result.Issues);
        var save = Assert.IsType<LmuSaveObservation>(result.Save);
        Assert.Equal(1178.357, save.RemainingTime!.Value.TotalSeconds, 5);
        Assert.Equal(17, save.OverallPosition);
        Assert.Null(save.ClassPosition);
        Assert.Equal(1, save.CompletedLaps);
        Assert.Equal(TimeSpan.FromSeconds(162.968), save.BestLap);
    }

    [Fact]
    public void SessionEtZeroBackupIsNotMidSession()
    {
        var result = LmuSaveReader.Read(LmuSaveTestData.Envelope(
            LmuSaveTestData.InnerJson(sessionET: 0)));

        var save = Assert.IsType<LmuSaveObservation>(result.Save);
        Assert.False(save.IsMidSessionCandidate);
        Assert.Empty(result.Issues);
    }

    [Theory]
    [InlineData(true, 100)]
    [InlineData(false, 0)]
    public void FinishedOrZeroEtIsNotMidSession(bool finished, double et)
    {
        var result = LmuSaveReader.Read(LmuSaveTestData.Envelope(
            LmuSaveTestData.InnerJson(sessionFinished: finished, sessionET: et)));

        var save = Assert.IsType<LmuSaveObservation>(result.Save);
        Assert.False(save.IsMidSessionCandidate);
    }

    [Fact]
    public void MissingRequiredFieldsStayNullAndAreIssues()
    {
        var json = LmuSaveTestData.InnerJson(
            sessionFinished: null,
            sessionET: null,
            scene: null,
            vehicle: null,
            raceTime: null,
            qualifyingLength: null,
            practiceLength: null);
        var result = LmuSaveReader.Read(LmuSaveTestData.Envelope(json));

        Assert.False(result.IsCorrupt);
        var save = Assert.IsType<LmuSaveObservation>(result.Save);
        Assert.Null(save.SessionFinished);
        Assert.Null(save.SessionET);
        Assert.Null(save.SceneDescription);
        Assert.Null(save.PlayerVehicleDisplay);
        Assert.Null(save.RaceTimeMinutes);
        Assert.Null(save.QualifyingLengthMinutes);
        Assert.Null(save.PracticeLengthMinutes);
        Assert.False(save.IsMidSessionCandidate);
        Assert.Contains(result.Issues, issue => issue.Kind == LmuSaveIssueKind.MissingField);
    }

    [Fact]
    public void MissingSessionPresetAddsIssueWithoutInventingFields()
    {
        var result = LmuSaveReader.Read(LmuSaveTestData.Envelope(
            LmuSaveTestData.InnerJson(includeSessionPreset: false)));

        var save = Assert.IsType<LmuSaveObservation>(result.Save);
        Assert.Null(save.SceneDescription);
        Assert.Null(save.PlayerVehicleDisplay);
        Assert.Contains(result.Issues,
            issue => issue.Kind == LmuSaveIssueKind.MissingField && issue.Path == "$.SessionPreset");
    }

    [Theory]
    [InlineData(17)]
    [InlineData(19)]
    public void UnknownSaveVersionIsRejected(int version)
    {
        AssertCorrupt(
            LmuSaveTestData.Envelope(LmuSaveTestData.InnerJson(saveVersion: version)),
            LmuSaveIssueKind.UnsupportedSaveVersion);
    }

    [Fact]
    public void MissingSaveVersionIsRejected()
    {
        AssertCorrupt(
            LmuSaveTestData.Envelope(LmuSaveTestData.InnerJson(saveVersion: null)),
            LmuSaveIssueKind.UnsupportedSaveVersion);
    }

    [Fact]
    public void MissingSignatureAndInvalidSignatureAreRejected()
    {
        var json = LmuSaveTestData.InnerJson();
        AssertCorrupt(LmuSaveTestData.Envelope(json, appendSignature: false),
            LmuSaveIssueKind.MissingSignature);
        AssertCorrupt(LmuSaveTestData.Envelope(json, signatureBytes: 31),
            LmuSaveIssueKind.InvalidSignature);

        var outer = Encoding.UTF8.GetString(LmuSaveTestData.Envelope(json, appendSignature: false));
        AssertCorrupt(Encoding.UTF8.GetBytes(outer + "sig:!!!"),
            LmuSaveIssueKind.InvalidSignature);
    }

    [Fact]
    public void InvalidBase64OrZlibOrMalformedJsonIsRejected()
    {
        var json = LmuSaveTestData.InnerJson();
        AssertCorrupt(LmuSaveTestData.Envelope(json, compressedDataOverride: "!!!"),
            LmuSaveIssueKind.Base64Invalid);

        var notZlib = Convert.ToBase64String(Encoding.UTF8.GetBytes("not-zlib"));
        AssertCorrupt(LmuSaveTestData.Envelope(json,
            compressedDataOverride: notZlib,
            encodedSize: Encoding.UTF8.GetByteCount("not-zlib")),
            LmuSaveIssueKind.ZlibInvalid);

        AssertCorrupt(LmuSaveTestData.RawEnvelope("{"), LmuSaveIssueKind.InvalidEnvelope);
        AssertCorrupt(LmuSaveTestData.Envelope(json)[..10], LmuSaveIssueKind.InvalidEnvelope);
        AssertCorrupt([0xFF, 0xFE, 0xFD], LmuSaveIssueKind.InvalidUtf8);
    }

    [Fact]
    public void DuplicateOuterAndInnerPropertiesAreRejected()
    {
        var json = LmuSaveTestData.InnerJson();
        var compressed = LmuSaveTestData.Compress(json);
        var encoded = Convert.ToBase64String(compressed);
        var uncompressedSize = Encoding.UTF8.GetByteCount(json);
        var duplicateOuter =
            $"{{\"compressedData\":\"{encoded}\",\"compressedData\":\"{encoded}\","
            + $"\"unCompressedDataSize\":{uncompressedSize},\"unEncodedDataSize\":{compressed.LongLength}}}";
        AssertCorrupt(LmuSaveTestData.RawEnvelope(duplicateOuter),
            LmuSaveIssueKind.DuplicateJsonProperty);

        var duplicateInner = "{\"saveVersion\":18,\"saveVersion\":18}";
        AssertCorrupt(LmuSaveTestData.Envelope(duplicateInner),
            LmuSaveIssueKind.DuplicateJsonProperty);
    }

    [Fact]
    public void UnknownEnvelopeFieldIsRejected()
    {
        var json = LmuSaveTestData.InnerJson();
        var compressed = LmuSaveTestData.Compress(json);
        var encoded = Convert.ToBase64String(compressed);
        var outer =
            $"{{\"compressedData\":\"{encoded}\",\"unCompressedDataSize\":{Encoding.UTF8.GetByteCount(json)},"
            + $"\"unEncodedDataSize\":{compressed.LongLength},\"future\":1}}";
        AssertCorrupt(LmuSaveTestData.RawEnvelope(outer), LmuSaveIssueKind.UnknownEnvelopeField);
    }

    [Fact]
    public void LengthMismatchesAndOversizedDeclarationsAreRejected()
    {
        var json = LmuSaveTestData.InnerJson();
        AssertCorrupt(LmuSaveTestData.Envelope(json, encodedSize: 1),
            LmuSaveIssueKind.CompressedSizeMismatch);
        AssertCorrupt(LmuSaveTestData.Envelope(json, uncompressedSize: 1),
            LmuSaveIssueKind.UncompressedSizeMismatch);
        AssertCorrupt(
            LmuSaveTestData.Envelope(json, uncompressedSize: LmuSaveReader.MaxDecompressedBytes + 1),
            LmuSaveIssueKind.DecompressedTooLarge);
        AssertCorrupt(new byte[LmuSaveReader.MaxInputBytes + 1], LmuSaveIssueKind.InputTooLarge);
    }

    [Fact]
    public void ZlibBombIsBounded()
    {
        var bomb = new string('x', LmuSaveReader.MaxDecompressedBytes + 1024 * 1024);
        AssertCorrupt(
            LmuSaveTestData.Envelope(bomb, uncompressedSize: LmuSaveReader.MaxDecompressedBytes),
            LmuSaveIssueKind.DecompressedTooLarge);
    }

    [Fact]
    public void TruncatedOrCorruptZlibStreamIsRejectedWithConsistentLengths()
    {
        var inner = LmuSaveTestData.InnerJson(sessionET: 0);
        var full = LmuSaveTestData.Compress(inner);
        var uncompressedSize = Encoding.UTF8.GetByteCount(inner);

        for (var missing = 1; missing <= 4; missing++)
        {
            var truncated = full[..^missing];
            var bytes = LmuSaveTestData.Envelope(inner,
                uncompressedSize: uncompressedSize,
                encodedSize: truncated.LongLength,
                compressedDataOverride: Convert.ToBase64String(truncated));
            AssertCorrupt(bytes, LmuSaveIssueKind.ZlibInvalid);
        }

        var internalCut = full[..(full.Length / 2)];
        AssertCorrupt(LmuSaveTestData.Envelope(inner,
                uncompressedSize: uncompressedSize,
                encodedSize: internalCut.LongLength,
                compressedDataOverride: Convert.ToBase64String(internalCut)),
            LmuSaveIssueKind.ZlibInvalid);

        var corruptChecksum = full.ToArray();
        corruptChecksum[^1] ^= 0xFF;
        AssertCorrupt(LmuSaveTestData.Envelope(inner,
                uncompressedSize: uncompressedSize,
                encodedSize: corruptChecksum.LongLength,
                compressedDataOverride: Convert.ToBase64String(corruptChecksum)),
            LmuSaveIssueKind.ZlibInvalid);

        var trailing = full.Concat(new byte[] { 0 }).ToArray();
        AssertCorrupt(LmuSaveTestData.Envelope(inner,
                uncompressedSize: uncompressedSize,
                encodedSize: trailing.LongLength,
                compressedDataOverride: Convert.ToBase64String(trailing)),
            LmuSaveIssueKind.ZlibInvalid);

        var trailingMember = full.Concat(LmuSaveTestData.Compress("other-member")).ToArray();
        AssertCorrupt(LmuSaveTestData.Envelope(inner,
                uncompressedSize: uncompressedSize,
                encodedSize: trailingMember.LongLength,
                compressedDataOverride: Convert.ToBase64String(trailingMember)),
            LmuSaveIssueKind.ZlibInvalid);
    }

    [Fact]
    public void EscapedLoneSurrogateInPropertyNameOrValueIsCorrupt()
    {
        var propertyName = "{\"saveVersion\":18,\"bad\\uD800Name\":1}";
        AssertCorrupt(LmuSaveTestData.Envelope(propertyName), LmuSaveIssueKind.JsonInvalid);

        var stringValue = "{\"saveVersion\":18,\"value\":\"\\uD800\"}";
        AssertCorrupt(LmuSaveTestData.Envelope(stringValue), LmuSaveIssueKind.JsonInvalid);

        var sceneValue = "{\"saveVersion\":18,\"SessionPreset\":{\"Player\":{\"SCENE\":"
            + "{\"Scene Description\":\"\\uD800\"}}}}";
        AssertCorrupt(LmuSaveTestData.Envelope(sceneValue), LmuSaveIssueKind.JsonInvalid);
    }

    [Fact]
    public void DeepJsonIsRejected()
    {
        var deep = new StringBuilder();
        for (var i = 0; i < LmuSaveReader.MaxJsonDepth + 2; i++) deep.Append('[');
        deep.Append('0');
        for (var i = 0; i < LmuSaveReader.MaxJsonDepth + 2; i++) deep.Append(']');
        var inner = $"{{\"saveVersion\":18,\"deep\":{deep}}}";
        AssertCorrupt(LmuSaveTestData.Envelope(inner), LmuSaveIssueKind.JsonTooDeep);
    }

    [Fact]
    public void InvalidGridAndKnownExtraFieldShapesAreIssues()
    {
        var node = JsonNode.Parse(LmuSaveTestData.InnerJson())!;
        node["SessionPreset"]!["Grid"] = JsonValue.Create("not-array");
        node["SessionPreset"]!["Player"]!["Game Options"]!["Opponents"] = JsonValue.Create("not-number");
        var result = LmuSaveReader.Read(LmuSaveTestData.Envelope(node.ToJsonString()));

        Assert.False(result.IsCorrupt);
        var save = Assert.IsType<LmuSaveObservation>(result.Save);
        Assert.True(save.Grid.IsDefaultOrEmpty);
        Assert.Null(save.Opponents);
        Assert.Contains(result.Issues, issue => issue.Kind == LmuSaveIssueKind.InvalidField);
    }

    [Fact]
    public void NumericFieldsAreCultureInvariantAndRejectOverflow()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            CultureInfo.CurrentUICulture = new CultureInfo("de-DE");
            var valid = LmuSaveReader.Read(LmuSaveTestData.Envelope(LmuSaveTestData.InnerJson()));
            var save = Assert.IsType<LmuSaveObservation>(valid.Save);
            Assert.Equal(235.872497558594, save.SessionET!.Value, 6);
            Assert.Equal(20, save.RaceTimeMinutes);

            var overflow = JsonNode.Parse(LmuSaveTestData.InnerJson())!;
            overflow["sessionET"] = JsonValue.Create("NaN");
            var invalid = LmuSaveReader.Read(LmuSaveTestData.Envelope(overflow.ToJsonString()));
            Assert.False(invalid.IsCorrupt);
            Assert.Null(invalid.Save!.SessionET);
            Assert.Contains(invalid.Issues,
                issue => issue.Kind == LmuSaveIssueKind.InvalidField && issue.Path == "$.sessionET");

            var negative = JsonNode.Parse(LmuSaveTestData.InnerJson())!;
            negative["sessionET"] = JsonValue.Create(-1);
            var negativeResult = LmuSaveReader.Read(LmuSaveTestData.Envelope(negative.ToJsonString()));
            Assert.False(negativeResult.IsCorrupt);
            Assert.Null(negativeResult.Save!.SessionET);
            Assert.Contains(negativeResult.Issues,
                issue => issue.Kind == LmuSaveIssueKind.InvalidField && issue.Path == "$.sessionET");
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Fact]
    public void UnknownInnerFieldsAreAllowed()
    {
        var json = LmuSaveTestData.InnerJson();
        var withExtra = json[..^1] + ",\"futureField\":123}";
        var result = LmuSaveReader.Read(LmuSaveTestData.Envelope(withExtra));

        Assert.False(result.IsCorrupt);
        Assert.NotNull(result.Save);
        Assert.DoesNotContain(result.Issues, issue => issue.Kind == LmuSaveIssueKind.InvalidField);
    }

    private static void AssertCorrupt(byte[] bytes, LmuSaveIssueKind kind)
    {
        var result = LmuSaveReader.Read(bytes);
        Assert.Null(result.Save);
        Assert.True(result.IsCorrupt);
        Assert.Contains(result.Issues, issue => issue.Kind == kind);
    }
}
