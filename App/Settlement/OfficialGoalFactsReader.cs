using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;
using LMUPowerPack.Persistence;

namespace LMUPowerPack.Settlement;

/// <summary>
/// Independent, presence-aware star-goal fact reader over a verified Race result archive. It never
/// derives a fact from a parser default: missing/duplicate/unattributable data stays null, and the
/// sector completeness flag records whether the GT3 class minimum is provable. Safety x semantics
/// are not touched here; <see cref="RealFacts.RealSessionFactsReader"/> remains the safety reader.
/// </summary>
internal static class OfficialGoalFactsReader
{
    private const string Race = "Race";
    private const string Gt3 = "GT3";
    private const string Warning = "Warning";
    private const string InvalidLapCutTrack = "Invalid Lap Cut Track";
    private const string InvalidLapTime = "--.----";

    internal static OfficialVerifiedGoalFacts Read(XDocument document, bool fullHistory = true)
    {
        ArgumentNullException.ThrowIfNull(document);

        var results = document.Root?.Name == "rFactorXML"
            ? Single(document.Root, "RaceResults")
            : null;
        if (results is null)
            return Empty();

        var sessions = results.Elements().Where(element => element.Elements("Driver").Any()).Take(2).ToArray();
        if (sessions.Length != 1 || sessions[0].Name.LocalName != Race)
            return Empty();
        var session = sessions[0];

        var drivers = session.Elements("Driver").ToArray();
        var players = drivers.Where(driver => Text(driver, "isPlayer") == "1").ToArray();
        if (players.Length != 1)
            return Empty();
        var player = players[0];
        var playerName = Text(player, "Name");
        if (string.IsNullOrEmpty(playerName))
            return Empty();

        var driverNames = drivers.Select(driver => Text(driver, "Name"))
            .Where(name => !string.IsNullOrEmpty(name)).Select(name => name!).Distinct(StringComparer.Ordinal).ToArray();
        var ambiguousNames = drivers.Select(driver => Text(driver, "Name"))
            .Where(name => name is not null)
            .GroupBy(name => name!, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);
        var duplicateNames = ambiguousNames.Count > 0;

        var streamState = ReadStream(session, out var streamElements);

        var classGridPosition = PositiveInteger(player, "ClassGridPos");
        var pitStops = NonNegativeInteger(player, "Pitstops");

        var (finishFuel, finishVirtualEnergy) = FinalLapFractions(player);

        var incidents = fullHistory && streamState == StreamState.Complete
            ? CountPlayerIncidents(streamElements, playerName, driverNames, ambiguousNames)
            : null;
        var penalties = fullHistory && streamState == StreamState.Complete
            ? CountPlayerReceivedPenalties(streamElements, playerName, driverNames, ambiguousNames)
            : null;

        var sectors = fullHistory
            ? ReadSectors(drivers, playerName, duplicateNames, streamElements,
                streamState == StreamState.Complete)
            : IncompleteSectors();

        return new OfficialVerifiedGoalFacts(
            OfficialVerifiedGoalFacts.GoalFactsVersion,
            classGridPosition,
            sectors,
            incidents,
            penalties,
            pitStops,
            finishFuel,
            finishVirtualEnergy, ProvenRefuellingStops: fullHistory ? ReadRefuellingLowerBound(player, pitStops) : null);
    }

    // A lap-level negative fuelUsed alone can include pre-start changes. Require a later, explicitly
    // pit-marked completed lap in a contiguous full history plus an authoritative positive pit count.
    // XML lacking this optional service evidence falls back to telemetry, never to an invented zero.
    private static int? ReadRefuellingLowerBound(XElement player, int? pitStops)
    {
        if (pitStops is not > 0 || !TryInteger(Text(player, "Laps"), 1, out var laps)) return null;
        var rows = player.Elements("Lap").ToArray();
        if (rows.Length < laps) return null;
        var count = 0;
        for (var n = 1; n <= laps; n++)
        {
            var matches = rows.Where(r => (string?)r.Attribute("num") == n.ToString(CultureInfo.InvariantCulture)).ToArray();
            if (matches.Length != 1) return null;
            var row = matches[0];
            if (n > 1 && (string?)row.Attribute("pit") == "1" && Fraction(row, "fuel") is > 0
                && TryDouble((string?)row.Attribute("fuelUsed"), out var used) && used < -0.005)
                count++;
        }
        return count > 0 ? Math.Min(count, pitStops.Value) : null;
    }

    private enum StreamState { Missing, Complete, Ambiguous }

    private static StreamState ReadStream(XElement session, out ImmutableArray<XElement> children)
    {
        children = ImmutableArray<XElement>.Empty;
        var streams = session.Elements().Where(element => element.Name.LocalName == "Stream").Take(2).ToArray();
        if (streams.Length != 1 || streams[0].Name.Namespace != XNamespace.None)
            return StreamState.Missing;
        var stream = streams[0];
        children = stream.Elements().ToImmutableArray();
        if (stream.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value))
            || children.Any(child => child.Name.Namespace != XNamespace.None
                || child.Name.LocalName is not ("Incident" or "TrackLimits" or "Penalty" or "Score" or "Sector")
                || child.Elements().Any()))
            return StreamState.Ambiguous;
        return StreamState.Complete;
    }

    /// <summary>
    /// Any player Incident counts (not only contact). Unknown ownership means the count is unknown;
    /// an incident owned by another known driver is not the player's.
    /// </summary>
    private static int? CountPlayerIncidents(ImmutableArray<XElement> stream,
        string playerName, IReadOnlyCollection<string> driverNames,
        IReadOnlySet<string> ambiguousNames)
    {
        var count = 0;
        foreach (var incident in stream.Where(child => child.Name.LocalName == "Incident"))
        {
            var ownership = IncidentOwnership(incident.Value.Trim(), playerName, driverNames, ambiguousNames);
            if (ownership == Ownership.Unknown)
                return null;
            if (ownership == Ownership.Player)
                count++;
        }
        return count;
    }

    private static Ownership IncidentOwnership(string text, string playerName,
        IReadOnlyCollection<string> driverNames, IReadOnlySet<string> ambiguousNames)
    {
        var matches = driverNames
            .Where(name => text.Length > name.Length
                && text.StartsWith(name, StringComparison.Ordinal)
                && text[name.Length] == '(')
            .ToArray();
        if (matches.Length != 1)
            return Ownership.Unknown;
        var name = matches[0];
        var close = text.IndexOf(')', name.Length + 1);
        if (close <= name.Length + 1)
            return Ownership.Unknown;
        for (var index = name.Length + 1; index < close; index++)
            if (!char.IsAsciiDigit(text[index]))
                return Ownership.Unknown;
        // A duplicated player name cannot be attributed from text. A duplicated other name is still
        // definitely not the uniquely named player, so it remains a different driver.
        if (ambiguousNames.Contains(name))
            return string.Equals(name, playerName, StringComparison.Ordinal)
                ? Ownership.Unknown : Ownership.Other;
        return string.Equals(name, playerName, StringComparison.Ordinal)
            ? Ownership.Player : Ownership.Other;
    }

    /// <summary>
    /// Counts received penalties only. A served record never decrements the count; unknown ownership
    /// or an unrecognized action makes the count unknown rather than zero.
    /// </summary>
    private static int? CountPlayerReceivedPenalties(ImmutableArray<XElement> stream,
        string playerName, IReadOnlyCollection<string> driverNames,
        IReadOnlySet<string> ambiguousNames)
    {
        var count = 0;
        var sawServed = false;
        foreach (var penalty in stream.Where(child => child.Name.LocalName == "Penalty"))
        {
            var text = penalty.Value.Trim();
            var attribution = PenaltyOwnership(penalty, text, playerName, driverNames, ambiguousNames);
            if (attribution == Ownership.Unknown)
                return null;
            if (attribution == Ownership.Other)
                continue;
            var action = PenaltyAction(text, playerName);
            if (action == PenaltyActionKind.Unknown)
                return null;
            if (action == PenaltyActionKind.Received)
                count++;
            else
                sawServed = true;
        }
        // A served-only player record cannot prove that no earlier received record existed.
        return count == 0 && sawServed ? null : count;
    }

    /// <summary>
    /// A non-empty Driver attribute is the precise identity. The text fallback requires a complete
    /// known name followed by whitespace; a contradiction between the two is unknown.
    /// </summary>
    private static Ownership PenaltyOwnership(XElement penalty, string text, string playerName,
        IReadOnlyCollection<string> driverNames, IReadOnlySet<string> ambiguousNames)
    {
        var attribute = ((string?)penalty.Attribute("Driver"))?.Trim();
        var textOwner = TextPrefixOwner(text, playerName, driverNames, ambiguousNames);
        if (string.IsNullOrEmpty(attribute))
            return textOwner;
        // The attribute is the precise identity, unless two drivers share the player's exact name
        // or the value is not any known driver (unknown ownership must not establish zero).
        if (ambiguousNames.Contains(attribute)
            && string.Equals(attribute, playerName, StringComparison.Ordinal))
            return Ownership.Unknown;
        var attributeOwner = string.Equals(attribute, playerName, StringComparison.Ordinal)
            ? Ownership.Player
            : driverNames.Contains(attribute, StringComparer.Ordinal)
                ? Ownership.Other
                : Ownership.Unknown;
        if (attributeOwner == Ownership.Unknown)
            return Ownership.Unknown;
        return textOwner == Ownership.Unknown || textOwner == attributeOwner
            ? attributeOwner : Ownership.Unknown;
    }

    private static Ownership TextPrefixOwner(string text, string playerName,
        IReadOnlyCollection<string> driverNames, IReadOnlySet<string> ambiguousNames)
    {
        var matches = driverNames
            .Where(name => text.Length > name.Length
                && text.StartsWith(name, StringComparison.Ordinal)
                && char.IsWhiteSpace(text[name.Length]))
            .ToArray();
        if (matches.Length != 1)
            return Ownership.Unknown;
        var name = matches[0];
        if (ambiguousNames.Contains(name))
            return string.Equals(name, playerName, StringComparison.Ordinal)
                ? Ownership.Unknown : Ownership.Other;
        return string.Equals(name, playerName, StringComparison.Ordinal)
            ? Ownership.Player : Ownership.Other;
    }

    private enum Ownership { Unknown, Player, Other }

    private enum PenaltyActionKind { Unknown, Received, Served }

    private static PenaltyActionKind PenaltyAction(string text, string playerName)
    {
        var start = 0;
        if (text.StartsWith(playerName, StringComparison.Ordinal)
            && text.Length > playerName.Length
            && char.IsWhiteSpace(text[playerName.Length]))
            start = playerName.Length;
        else
        {
            var received = text.IndexOf(" received ", StringComparison.OrdinalIgnoreCase);
            var served = text.IndexOf(" served ", StringComparison.OrdinalIgnoreCase);
            var finished = text.IndexOf("finished before serving", StringComparison.OrdinalIgnoreCase);
            if (received >= 0 && served < 0 && finished < 0)
                return PenaltyActionKind.Received;
            if (finished >= 0 || served >= 0 && received < 0)
                return PenaltyActionKind.Served;
            return PenaltyActionKind.Unknown;
        }

        var action = text[start..].TrimStart();
        if (StartsWithWord(action, "received"))
            return PenaltyActionKind.Received;
        if (StartsWithWord(action, "served") || action.StartsWith("finished before serving", StringComparison.OrdinalIgnoreCase))
            return PenaltyActionKind.Served;
        return PenaltyActionKind.Unknown;
    }

    private static bool StartsWithWord(string text, string word) =>
        text.StartsWith(word, StringComparison.OrdinalIgnoreCase)
        && (text.Length == word.Length || char.IsWhiteSpace(text[word.Length]));

    private static ImmutableArray<OfficialVerifiedGoalSector> ReadSectors(XElement[] drivers,
        string playerName, bool duplicateNames, ImmutableArray<XElement> stream, bool streamComplete)
    {
        if (duplicateNames || !streamComplete)
            return IncompleteSectors();

        var classKnown = true;
        var invalidLaps = new HashSet<(string Driver, int Lap)>();
        var lapMappingAmbiguous = false;
        foreach (var child in stream.Where(child => child.Name.LocalName == "TrackLimits"))
        {
            var text = child.Value.Trim();
            if (text is not (Warning or InvalidLapCutTrack))
                continue;
            var driver = ((string?)child.Attribute("Driver"))?.Trim();
            if (string.IsNullOrEmpty(driver) || !drivers.Any(candidate =>
                    string.Equals(Text(candidate, "Name"), driver, StringComparison.Ordinal)))
            {
                lapMappingAmbiguous = true;
                continue;
            }
            if (!TryInteger((string?)child.Attribute("Lap"), 0, out var lap))
            {
                lapMappingAmbiguous = true;
                continue;
            }
            invalidLaps.Add((driver, lap!.Value));
        }

        var observed = new[]
        {
            new SectorBuilder(1), new SectorBuilder(2), new SectorBuilder(3)
        };
        var classDrivers = 0;
        foreach (var driver in drivers)
        {
            var name = Text(driver, "Name");
            var carClass = Text(driver, "CarClass");
            if (name is null || string.IsNullOrEmpty(carClass))
            {
                classKnown = false;
                continue;
            }
            var isGt3 = string.Equals(carClass, Gt3, StringComparison.OrdinalIgnoreCase);
            if (!isGt3)
                continue;
            classDrivers++;
            var isPlayer = string.Equals(name, playerName, StringComparison.Ordinal);

            // The authoritative completed-lap count decides whether this competitor's lap rows
            // can contribute to class minima. Missing/ambiguous/truncated coverage makes the
            // class minimum unprovable; a truly zero-lap competitor contributes nothing.
            if (!TryInteger(Text(driver, "Laps"), 0, out var declaredLaps) || declaredLaps is not { } completedLaps)
            {
                lapMappingAmbiguous = true;
                continue;
            }
            if (completedLaps == 0)
            {
                // A numeric completed lap under a declared zero count is contradictory evidence;
                // an invalid/partial row is harmless because the authoritative count is zero.
                if (driver.Elements("Lap").Any(lap => TryPositiveDouble(lap.Value, out _)))
                    lapMappingAmbiguous = true;
                continue;
            }

            var rows = new Dictionary<int, XElement>();
            foreach (var lap in driver.Elements("Lap"))
            {
                if (lap.Elements().Any() || !TryInteger((string?)lap.Attribute("num"), 1, out var number)
                    || !rows.TryAdd(number!.Value, lap))
                {
                    lapMappingAmbiguous = true;
                    continue;
                }
            }
            if (completedLaps > rows.Count)
            {
                // Declared completed laps exceed the present numbered rows: truncated data.
                lapMappingAmbiguous = true;
                continue;
            }

            for (var lapNumber = 1; lapNumber <= completedLaps; lapNumber++)
            {
                if (!rows.TryGetValue(lapNumber, out var lap))
                {
                    lapMappingAmbiguous = true;
                    continue;
                }
                var rawTime = lap.Value.Trim();
                if (rawTime == InvalidLapTime)
                    continue; // A legitimately invalidated completed lap contributes no minima.
                if (!TryPositiveDouble(rawTime, out _))
                {
                    lapMappingAmbiguous = true; // Missing/malformed numeric lap time.
                    continue;
                }
                if (invalidLaps.Contains((name, lapNumber - 1)))
                    continue;
                for (var sector = 1; sector <= 3; sector++)
                {
                    if (!TryPositiveDouble((string?)lap.Attribute("s" + sector), out var value))
                    {
                        observed[sector - 1].Incomplete = true;
                        continue;
                    }
                    observed[sector - 1].Add(isPlayer, value);
                }
            }
        }

        if (classDrivers == 0)
            classKnown = false;

        var sectors = ImmutableArray.CreateBuilder<OfficialVerifiedGoalSector>(3);
        foreach (var builder in observed)
        {
            var complete = classKnown && !lapMappingAmbiguous && !builder.Incomplete
                && builder.PlayerBest is not null && builder.ClassBest is not null;
            sectors.Add(new OfficialVerifiedGoalSector(builder.Sector, builder.PlayerBest,
                builder.ClassBest, complete));
        }
        return sectors.MoveToImmutable();
    }

    private sealed class SectorBuilder(int sector)
    {
        internal int Sector { get; } = sector;
        internal double? PlayerBest { get; private set; }
        internal double? ClassBest { get; private set; }
        internal bool Incomplete { get; set; }

        internal void Add(bool isPlayer, double value)
        {
            if (ClassBest is not { } classBest || value < classBest)
                ClassBest = value;
            if (isPlayer && (PlayerBest is not { } playerBest || value < playerBest))
                PlayerBest = value;
        }
    }

    /// <summary>
    /// Uses the authoritative completed-lap count to identify the final completed lap, independent
    /// of whether that lap has a valid numeric time. An invalidated final lap (`--.----`) still owns
    /// the final fuel/ve fractions; a missing fraction stays Unknown and never falls back to an
    /// earlier lap.
    /// </summary>
    private static (double? Fuel, double? VirtualEnergy) FinalLapFractions(XElement player)
    {
        if (!TryInteger(Text(player, "Laps"), 1, out var completedLaps))
            return (null, null);
        var finalLaps = player.Elements("Lap").Where(lap =>
            TryInteger((string?)lap.Attribute("num"), 1, out var number)
            && number == completedLaps).ToArray();
        if (finalLaps.Length != 1)
            return (null, null);
        return (Fraction(finalLaps[0], "fuel"), Fraction(finalLaps[0], "ve"));
    }

    private static double? Fraction(XElement lap, string attribute) =>
        TryDouble((string?)lap.Attribute(attribute), out var value) && value is >= 0 and <= 1
            ? value : null;

    private static OfficialVerifiedGoalFacts Empty() => new(
        OfficialVerifiedGoalFacts.GoalFactsVersion,
        null,
        IncompleteSectors(),
        null,
        null,
        null,
        null,
        null);

    private static ImmutableArray<OfficialVerifiedGoalSector> IncompleteSectors() =>
        ImmutableArray.Create(
            new OfficialVerifiedGoalSector(1),
            new OfficialVerifiedGoalSector(2),
            new OfficialVerifiedGoalSector(3));

    private static int? PositiveInteger(XElement parent, string name) =>
        TryInteger(Text(parent, name), 1, out var value) ? value : null;

    private static int? NonNegativeInteger(XElement parent, string name) =>
        TryInteger(Text(parent, name), 0, out var value) ? value : null;

    private static bool TryInteger(string? text, int minimum, out int? value)
    {
        value = null;
        if (!int.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            || parsed < minimum)
            return false;
        value = parsed;
        return true;
    }

    private static bool TryPositiveDouble(string? text, out double value) =>
        TryDouble(text, out value) && value > 0;

    private static bool TryDouble(string? text, out double value) =>
        double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
        && double.IsFinite(value);

    private static string? Text(XElement? parent, string name)
    {
        var elements = parent?.Elements(name).Take(2).ToArray() ?? [];
        if (elements.Length != 1)
            return null;
        var value = elements[0].Value.Trim();
        return value.Length == 0 ? null : value;
    }

    private static XElement? Single(XElement parent, string name)
    {
        var elements = parent.Elements(name).Take(2).ToArray();
        return elements.Length == 1 ? elements[0] : null;
    }
}
