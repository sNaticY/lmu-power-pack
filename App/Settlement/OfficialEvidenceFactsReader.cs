using System.Globalization;
using System.Xml.Linq;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;

namespace LMUPowerPack.Settlement;

/// <summary>Presence-aware review projection; legacy candidate parser defaults are not facts.</summary>
internal static class OfficialEvidenceFactsReader
{
    internal static OfficialObservedFacts Read(XDocument document)
    {
        if (document.Root?.Name != "rFactorXML") throw new FormatException("Unexpected result root.");
        var results = Single(document.Root, "RaceResults") ?? throw new FormatException("Missing RaceResults.");
        var sessions = results.Elements().Where(e => e.Elements("Driver").Any()).ToArray();
        if (sessions.Length != 1) throw new FormatException("Ambiguous session blocks.");
        var session = sessions[0];
        var players = session.Elements("Driver").Where(d => Text(d, "isPlayer") == "1").ToArray();
        if (players.Length > 1) throw new FormatException("Ambiguous player drivers.");
        var player = players.SingleOrDefault();
        // Header and session timestamps are independent observations. A missing/invalid session
        // value is never replaced with the header value.
        var headerTimestamp = ParseTimestamp(Text(results, "TimeString"));
        var sessionTimestamp = ParseTimestamp(Text(session, "TimeString"));
        return new(LmuResultParser.MapSessionKind(session.Name.LocalName), headerTimestamp,
            PositiveDouble(Text(session, "Minutes")), Text(results, "TrackVenue"), Text(results, "TrackEvent"),
            Text(results, "GameVersion"), Text(player, "Name"), Text(player, "VehFile"), Text(player, "CarClass"),
            Integer(Text(player, "Position"), 1), Integer(Text(player, "ClassPosition"), 1),
            Integer(Text(player, "GridPos"), 1), Integer(Text(player, "ClassGridPos"), 1),
            Text(player, "FinishStatus"), Integer(Text(player, "Laps"), 0), sessionTimestamp);
    }

    private static DateTime? ParseTimestamp(string? text) =>
        DateTime.TryParseExact(text, "yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var value) ? value : null;

    private static XElement? Single(XElement parent, string name)
    {
        var values = parent.Elements(name).Take(2).ToArray();
        if (values.Length > 1) throw new FormatException($"Duplicate result field {name}.");
        return values.SingleOrDefault();
    }

    private static string? Text(XElement? parent, string name)
    {
        var value = parent is null ? null : Single(parent, name)?.Value.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static int? Integer(string? text, int minimum) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= minimum ? value : null;

    private static double? PositiveDouble(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) && value > 0 ? value : null;
}
