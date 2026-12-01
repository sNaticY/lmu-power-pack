using System.Text;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using Xunit;

namespace LMUPowerPack.Tests.LmuAdapter;

/// <summary>
/// Characterizes current result selection when a newer finish XML exists beside an older DNF XML
/// for the same car, track, and session. The newer file is returned as-is; the watcher does not
/// merge the older event stream or claim a final result.
/// </summary>
public sealed class LmuResultWatcherResumeCharacterizationTests : IDisposable
{
    private readonly string _tempRoot;

    public LmuResultWatcherResumeCharacterizationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "opencode", "lmu-watcher-resume-characterization", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); }
        catch (IOException) { /* best effort */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }

    [Fact]
    public async Task SelectsNewerFinishXmlAndReturnsOnlyItsExactBytesWithoutMergingOlderDnfEvents()
    {
        var notBefore = new DateTime(2026, 10, 19, 22, 40, 0);
        var oldXml = BuildResultXml("DNF", lapsCompleted: 1, lapCount: 1, incidentCount: 14, warningCount: 0, nfaCount: 2);
        var newXml = BuildResultXml("Finished Normally", lapsCompleted: 10, lapCount: 10, incidentCount: 1, warningCount: 3, nfaCount: 5);
        var oldPath = WriteResultFile("2026_10_19_22_47_14-28R1.xml", oldXml, new DateTime(2026, 10, 19, 22, 47, 14));
        var newPath = WriteResultFile("2026_10_19_22_59_43-08R1.xml", newXml, new DateTime(2026, 10, 19, 22, 59, 43));
        var oldBytes = File.ReadAllBytes(oldPath);
        var newBytes = File.ReadAllBytes(newPath);
        var criteria = new LmuResultCriteria(SessionKind.Race, ["8 Hours of Bahrain"], "63_25_IRON3E8BB8AD", notBefore);

        // Both files are valid candidates; the newer one must win.
        Assert.True(LmuResultMatcher.Matches(LmuResultParser.Parse(oldBytes), File.GetLastWriteTime(oldPath), criteria));
        Assert.True(LmuResultMatcher.Matches(LmuResultParser.Parse(newBytes), File.GetLastWriteTime(newPath), criteria));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var match = await new LmuResultWatcher(_tempRoot).WaitForResultAsync(criteria, cts.Token);

        Assert.Equal(newPath, match.FilePath);
        Assert.Equal(newBytes, match.RawContent);
        Assert.Equal(newBytes, File.ReadAllBytes(newPath));
        Assert.True(File.Exists(oldPath));
        Assert.Equal(oldBytes, File.ReadAllBytes(oldPath));

        var player = match.Document.Player;
        Assert.NotNull(player);
        Assert.Equal("Finished Normally", player!.FinishStatus);
        Assert.Equal(10, player.LapsCompleted);
        Assert.Equal(10, player.Laps.Count);
        Assert.Single(player.Incidents);
        Assert.Equal(8, player.TrackLimits.Count);
        Assert.Equal(3, player.TrackLimits.Count(limit => limit.Resolution == "Warning"));
        Assert.Equal(5, player.TrackLimits.Count(limit => limit.Resolution == "No Further Action"));
    }

    private string WriteResultFile(string fileName, string xml, DateTime lastWriteTime)
    {
        var path = Path.Combine(_tempRoot, fileName);
        File.WriteAllText(path, xml, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.SetLastWriteTime(path, lastWriteTime);
        return path;
    }

    private static string BuildResultXml(
        string finishStatus,
        int lapsCompleted,
        int lapCount,
        int incidentCount,
        int warningCount,
        int nfaCount)
    {
        var warningPoints = new[] { ".25", ".5", ".25" };
        var sb = new StringBuilder();
        sb.AppendLine("<rFactorXML version=\"1.0\">");
        sb.AppendLine("<RaceResults>");
        sb.AppendLine("<TimeString>2026/10/19 22:47:14</TimeString>");
        sb.AppendLine("<TrackVenue>Bahrain International Circuit</TrackVenue>");
        sb.AppendLine("<TrackEvent>8 Hours of Bahrain</TrackEvent>");
        sb.AppendLine("<GameVersion>1.4200</GameVersion>");
        sb.AppendLine("<Race>");
        sb.AppendLine("<Minutes>20</Minutes>");
        sb.AppendLine("<Driver>");
        sb.AppendLine("<Name>Alex Racer</Name>");
        sb.AppendLine("<isPlayer>1</isPlayer>");
        sb.AppendLine("<VehFile>63_25_IRON3E8BB8AD.VEH</VehFile>");
        sb.AppendLine("<VehName>Iron Lynx #63</VehName>");
        sb.AppendLine("<CarClass>GT3</CarClass>");
        sb.AppendLine("<CarType>Mercedes-AMG LMGT3</CarType>");
        sb.AppendLine("<Position>1</Position>");
        sb.AppendLine("<ClassPosition>1</ClassPosition>");
        sb.AppendLine($"<FinishStatus>{finishStatus}</FinishStatus>");
        sb.AppendLine($"<Laps>{lapsCompleted}</Laps>");
        sb.AppendLine("<Pitstops>2</Pitstops>");
        for (var lap = 1; lap <= lapCount; lap++)
            sb.AppendLine($"<Lap num=\"{lap}\" et=\"{100 + lap}\">{90 + lap}</Lap>");
        sb.AppendLine("</Driver>");
        sb.AppendLine("<Stream>");
        for (var incident = 0; incident < incidentCount; incident++)
            sb.AppendLine($"<Incident et=\"{200 + incident}\">Alex Racer(0) reported contact (123.45) with Immovable</Incident>");
        for (var warning = 0; warning < warningCount; warning++)
            sb.AppendLine($"<TrackLimits Driver=\"Alex Racer\" ID=\"0\" Lap=\"{warning}\" WarningPoints=\"{warningPoints[warning % warningPoints.Length]}\" CurrentPoints=\"0\" Resolution=\"Warning\" et=\"{300 + warning}\">Warning</TrackLimits>");
        for (var nfa = 0; nfa < nfaCount; nfa++)
            sb.AppendLine($"<TrackLimits Driver=\"Alex Racer\" ID=\"0\" Lap=\"{nfa}\" WarningPoints=\"0\" CurrentPoints=\"0\" Resolution=\"No Further Action\" et=\"{400 + nfa}\">No Further Action</TrackLimits>");
        sb.AppendLine("</Stream>");
        sb.AppendLine("</Race>");
        sb.AppendLine("</RaceResults>");
        sb.AppendLine("</rFactorXML>");
        return sb.ToString();
    }
}
