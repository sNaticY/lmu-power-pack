// Ported from ace-career (commit 2bb5209):
//   src\AceCareer.Adapters\Racing\Lmu\LmuResultParser.cs
// SessionKind is now LMUPowerPack.Domain.SessionKind; GameVersion is parsed for provenance.
// No licence file in source; reuse authorised.

using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using LMUPowerPack.Domain;

namespace LMUPowerPack.Lmu;

/// <summary>
/// Reads an LMU result XML (<c>rFactorXML</c> → <c>RaceResults</c> → one session block)
/// into an <see cref="LmuResultDocument"/>. Pure: file IO lives in the watcher, so this
/// is directly testable against the sample files checked in under <c>TestData/Lmu/</c>.
/// </summary>
public static class LmuResultParser
{
    /// <summary>Marks a lap the game did not time (out-lap, in-lap, flag-truncated lap).</summary>
    private const string NoLapTime = "--.----";

    public static LmuResultDocument Parse(string xml) => Parse(XDocument.Parse(xml));

    /// <summary>Parse exact evidence bytes, honoring encoding/BOM. LMU's internal DTD is allowed
    /// with bounded expansion; external resources are never resolved.</summary>
    public static LmuResultDocument Parse(byte[] bytes) => Parse(ReadXml(bytes));

    public static XDocument ReadXml(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Parse, XmlResolver = null, MaxCharactersFromEntities = 1024 * 1024
        });
        return XDocument.Load(reader);
    }

    public static LmuResultDocument Parse(XDocument document)
    {
        var results = document.Root?.Element("RaceResults")
            ?? throw new FormatException("Not an LMU result file: no rFactorXML/RaceResults element.");

        // The session block is identified structurally rather than by name: the tag varies
        // (Race / Practice1 / Qualify1 / …) and the qualifying spelling is still unconfirmed,
        // so "the child that contains Driver elements" is the only durable locator.
        var session = results.Elements().FirstOrDefault(e => e.Elements("Driver").Any())
            ?? throw new FormatException("Not an LMU result file: no session block containing Driver elements.");

        var player = session.Elements("Driver")
            .FirstOrDefault(d => (string?)d.Element("isPlayer") == "1");

        return new LmuResultDocument(
            Timestamp: ParseTimestamp((string?)results.Element("TimeString")),
            TrackVenue: (string?)results.Element("TrackVenue") ?? string.Empty,
            TrackEvent: (string?)results.Element("TrackEvent") ?? string.Empty,
            GameVersion: (string?)results.Element("GameVersion") ?? string.Empty,
            SessionTag: session.Name.LocalName,
            SessionKind: MapSessionKind(session.Name.LocalName),
            Minutes: ParseNullableDouble((string?)session.Element("Minutes")),
            Player: player is null ? null : ParseDriver(player, session));
    }

    /// <summary>
    /// Maps a session block tag to the Domain vocabulary. LMU numbers repeated sessions
    /// (<c>Practice1</c>, <c>Practice2</c>), and the app does not care which one it was.
    /// Returns null for tags we have never seen so the caller can surface the raw tag
    /// instead of silently mis-settling it as a practice session.
    /// </summary>
    public static SessionKind? MapSessionKind(string sessionTag)
    {
        var name = sessionTag.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
        return name switch
        {
            "Race" => SessionKind.Race,
            "Practice" or "Warmup" or "TestDay" => SessionKind.Practice,
            // "Qualify" is the spelling a real qualifying file uses; "Qualifying" is accepted too
            // because a wrong guess here mis-settles a session rather than failing loudly.
            "Qualify" or "Qualifying" => SessionKind.Qualifying,
            _ => null,
        };
    }

    private static LmuDriver ParseDriver(XElement driver, XElement session)
    {
        var name = (string?)driver.Element("Name") ?? string.Empty;

        var laps = driver.Elements("Lap")
            .Select(lap => new LmuLap(
                Number: ParseInt((string?)lap.Attribute("num")),
                ElapsedTime: ParseDouble((string?)lap.Attribute("et")),
                LapTime: ParseLapTime(lap.Value)))
            .OrderBy(lap => lap.Number)
            .ToList();

        // Incidents / TrackLimits sit inside a <Stream> sub-block, not directly under the
        // session — Descendants keeps this independent of that nesting.
        var incidents = session.Descendants("Incident")
            .Select(i => new LmuIncident(ParseDouble((string?)i.Attribute("et")), i.Value.Trim()))
            .Where(i => IsAttributedTo(i.Text, name))
            .ToList();

        var trackLimits = session.Descendants("TrackLimits")
            .Select(t => new LmuTrackLimit(
                ElapsedTime: ParseDouble((string?)t.Attribute("et")),
                Driver: (string?)t.Attribute("Driver") ?? string.Empty,
                Resolution: t.Value.Trim()))
            .Where(t => string.Equals(t.Driver, name, StringComparison.Ordinal))
            .ToList();

        return new LmuDriver(
            Name: name,
            VehName: (string?)driver.Element("VehName") ?? string.Empty,
            VehFile: (string?)driver.Element("VehFile") ?? string.Empty,
            CarClass: (string?)driver.Element("CarClass") ?? string.Empty,
            CarType: (string?)driver.Element("CarType") ?? string.Empty,
            Position: ParseInt((string?)driver.Element("Position")),
            ClassPosition: ParseInt((string?)driver.Element("ClassPosition")),
            GridPos: ParseInt((string?)driver.Element("GridPos")),
            ClassGridPos: ParseInt((string?)driver.Element("ClassGridPos")),
            FinishStatus: ((string?)driver.Element("FinishStatus") ?? string.Empty).Trim(),
            LapsCompleted: ParseInt((string?)driver.Element("Laps")),
            Pitstops: ParseInt((string?)driver.Element("Pitstops")),
            BestLapTime: ParseLapTime((string?)driver.Element("BestLapTime")),
            Laps: laps,
            Incidents: incidents,
            TrackLimits: trackLimits)
        {
            ReportedLapsCompleted = int.TryParse((string?)driver.Element("Laps"), out var completed) && completed >= 0
                ? completed : null
        };
    }

    /// <summary>
    /// The incident stream is the whole grid's — one sampled race carried 66 incidents of
    /// which 8 were the player's. Incident text reads <c>Driver Name(id) reported contact …</c>,
    /// so the name followed by '(' is the only available attribution. Missing this filter
    /// charges every car's contact to the player.
    /// </summary>
    private static bool IsAttributedTo(string incidentText, string driverName) =>
        driverName.Length > 0
        && incidentText.StartsWith(driverName, StringComparison.Ordinal)
        && incidentText.Length > driverName.Length
        && incidentText[driverName.Length] == '(';

    /// <summary>Header format is <c>yyyy/MM/dd HH:mm:ss</c>; falls back to default on garbage.</summary>
    private static DateTime ParseTimestamp(string? value) =>
        DateTime.TryParseExact(value?.Trim(), "yyyy/MM/dd HH:mm:ss",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : default;

    private static TimeSpan? ParseLapTime(string? value)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text) || text == NoLapTime) return null;
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            ? TimeSpan.FromSeconds(seconds)
            : null;
    }

    private static int ParseInt(string? value) =>
        int.TryParse(value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;

    private static double ParseDouble(string? value) =>
        double.TryParse(value?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;

    private static double? ParseNullableDouble(string? value) =>
        double.TryParse(value?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
}
