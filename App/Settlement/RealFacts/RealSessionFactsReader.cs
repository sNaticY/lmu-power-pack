using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Xml.Linq;
using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;

namespace LMUPowerPack.Settlement.RealFacts;

/// <summary>
/// Reads an LMU result XML into presence-aware observations. Structural, attribution and time
/// problems become issues; the reader never substitutes 0 for a missing value and never decides
/// settlement finality.
/// </summary>
internal static class RealSessionFactsReader
{
    /// <summary>Parse exact evidence bytes through the same safe XML loader used by the review path.</summary>
    internal static RealSessionObservation Read(byte[] evidenceBytes)
    {
        ArgumentNullException.ThrowIfNull(evidenceBytes);
        var xml = LmuResultParser.ReadXml(evidenceBytes);
        return Read(xml, Convert.ToHexString(SHA256.HashData(evidenceBytes)), evidenceBytes.LongLength);
    }

    /// <summary>
    /// Read an already safely-loaded document. The caller supplies the verified archive hash and
    /// length; this reader does not invent provenance.
    /// </summary>
    internal static RealSessionObservation Read(XDocument xml, string evidenceSha256, long evidenceLength)
    {
        ArgumentNullException.ThrowIfNull(xml);
        if (string.IsNullOrWhiteSpace(evidenceSha256))
            throw new ArgumentException("Evidence hash is required.", nameof(evidenceSha256));
        if (evidenceLength < 0)
            throw new ArgumentOutOfRangeException(nameof(evidenceLength), "Evidence length must not be negative.");

        var issues = new List<RealFactsIssue>();
        var root = xml.Root;
        if (root is null || root.Name != "rFactorXML")
        {
            Add(issues, RealFactsIssue.MissingRoot);
            return Empty(evidenceSha256, evidenceLength, issues);
        }

        var resultsElements = root.Elements("RaceResults").Take(2).ToArray();
        if (resultsElements.Length == 0)
        {
            Add(issues, RealFactsIssue.MissingResults);
            return Empty(evidenceSha256, evidenceLength, issues);
        }
        if (resultsElements.Length > 1)
            Add(issues, RealFactsIssue.DuplicateStructure);

        var results = resultsElements[0];
        var trackVenue = ReadText(results, "TrackVenue", issues);
        var trackEvent = ReadText(results, "TrackEvent", issues);
        var trackData = ReadText(results, "TrackData", issues);

        var sessions = results.Elements().Where(e => e.Elements("Driver").Any()).Take(2).ToArray();
        if (sessions.Length != 1)
        {
            Add(issues, RealFactsIssue.AmbiguousSession);
            return Empty(evidenceSha256, evidenceLength, issues, trackVenue, trackEvent, trackData);
        }

        var session = sessions[0];
        var sessionTag = session.Name.LocalName;
        var kind = LmuResultParser.MapSessionKind(sessionTag);
        if (kind is null)
            Add(issues, RealFactsIssue.UnknownSessionKind);

        var streamElements = session.Elements()
            .Where(e => e.Name.LocalName == "Stream")
            .Take(2)
            .ToArray();
        XElement? stream = null;
        if (streamElements.Length == 0)
        {
            Add(issues, RealFactsIssue.MissingStream);
            FlagSafetyTagsOutsideStream(session, issues);
        }
        else if (streamElements.Length > 1)
        {
            Add(issues, RealFactsIssue.DuplicateStructure);
        }
        else
        {
            stream = streamElements[0];
            if (stream.Name.Namespace != XNamespace.None)
                Add(issues, RealFactsIssue.UnsupportedEventStructure);
            ValidateStreamContents(session, stream, issues);
        }

        var driverInfos = session.Elements("Driver")
            .Select(d => new DriverInfo(d, ReadText(d, "Name", issues), ReadText(d, "isPlayer", issues)))
            .ToArray();
        var driverNames = driverInfos
            .Select(d => d.Name)
            .Where(n => !string.IsNullOrEmpty(n))
            .Select(n => n!)
            .ToArray();
        if (driverNames.GroupBy(n => n, StringComparer.Ordinal).Any(g => g.Count() > 1))
            Add(issues, RealFactsIssue.DuplicateDriverName);

        var players = driverInfos.Where(d => d.IsPlayer == "1").ToArray();
        DriverInfo? player = players.Length switch
        {
            0 => null,
            1 => players[0],
            _ => null
        };
        if (players.Length == 0)
            Add(issues, RealFactsIssue.MissingPlayer);
        else if (players.Length > 1)
            Add(issues, RealFactsIssue.AmbiguousPlayer);

        var playerName = player?.Name;
        if (players.Length == 1 && string.IsNullOrEmpty(playerName))
        {
            Add(issues, RealFactsIssue.MissingPlayer);
            playerName = null;
        }

        if (player is null || string.IsNullOrEmpty(playerName))
        {
            return new RealSessionObservation(RealFactsVersions.ReaderVersion, evidenceSha256, evidenceLength,
                kind, sessionTag, null, trackVenue, trackEvent, trackData, null,
                ImmutableArray<RealLapFacts>.Empty, ImmutableArray<RealXEvent>.Empty,
                issues.ToImmutableArray(), driverNames.ToImmutableArray());
        }

        var lapsCompleted = ReadLapCount(player.Element, issues);
        var laps = ReadLaps(player.Element, lapsCompleted, issues);
        var events = stream is not null && stream.Name.Namespace == XNamespace.None
            ? ReadEvents(stream, playerName, new HashSet<string>(driverNames, StringComparer.Ordinal), issues)
            : ImmutableArray<RealXEvent>.Empty;

        return new RealSessionObservation(RealFactsVersions.ReaderVersion, evidenceSha256, evidenceLength,
            kind, sessionTag, playerName, trackVenue, trackEvent, trackData, lapsCompleted,
            laps, events, issues.ToImmutableArray(), driverNames.ToImmutableArray());
    }

    private sealed record DriverInfo(XElement Element, string? Name, string? IsPlayer);

    private static int? ReadLapCount(XElement driver, List<RealFactsIssue> issues)
    {
        var elements = driver.Elements("Laps").Take(2).ToArray();
        if (elements.Length == 0)
        {
            Add(issues, RealFactsIssue.MissingLapCount);
            return null;
        }
        if (elements.Length > 1)
        {
            Add(issues, RealFactsIssue.DuplicateStructure);
            return null;
        }

        var text = elements[0].Value.Trim();
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 0)
            return value;

        Add(issues, RealFactsIssue.InvalidLapCount);
        return null;
    }

    private static ImmutableArray<RealLapFacts> ReadLaps(
        XElement driver, int? lapsCompleted, List<RealFactsIssue> issues)
    {
        var elements = driver.Elements("Lap").ToArray();
        var laps = ImmutableArray.CreateBuilder<RealLapFacts>(elements.Length);
        var numbers = new List<int>();
        var starts = new List<double?>();

        foreach (var element in elements)
        {
            int? number = null;
            var numberText = (string?)element.Attribute("num");
            if (int.TryParse(numberText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedNumber)
                && parsedNumber > 0)
            {
                number = parsedNumber;
                numbers.Add(parsedNumber);
            }
            else
            {
                Add(issues, RealFactsIssue.InvalidLapNumber);
            }

            double? start = null;
            var startText = (string?)element.Attribute("et");
            if (startText is null)
                Add(issues, RealFactsIssue.MissingLapStart);
            else if (TryParseTime(startText, out var parsedStart))
                start = parsedStart;
            else if (startText.Trim() != "--.---")
                Add(issues, RealFactsIssue.InvalidLapStart);

            starts.Add(start);
            var rawLapTime = element.Value.Trim();
            laps.Add(new RealLapFacts(number, start, startText, ParseLapTime(rawLapTime), rawLapTime));
        }

        var duplicateNumber = numbers.Distinct().Count() != numbers.Count;
        if (duplicateNumber)
            Add(issues, RealFactsIssue.DuplicateLapNumber);
        else if (numbers.Count == elements.Length
                 && !numbers.SequenceEqual(Enumerable.Range(1, numbers.Count)))
            Add(issues, RealFactsIssue.NonContiguousLapNumbers);

        double? lastValidStart = null;
        foreach (var start in starts)
        {
            if (start is null)
                continue;
            if (lastValidStart is { } previous && start.Value <= previous)
            {
                Add(issues, RealFactsIssue.NonMonotonicLapStart);
                break;
            }
            lastValidStart = start;
        }

        if (lapsCompleted is { } reported && reported != elements.Length)
            Add(issues, RealFactsIssue.LapCountMismatch);

        return laps.ToImmutable();
    }

    private static void FlagSafetyTagsOutsideStream(XElement session, List<RealFactsIssue> issues)
    {
        foreach (var tag in session.Descendants().Where(e => e.Name.LocalName is "Incident" or "TrackLimits"))
            Add(issues, RealFactsIssue.UnsupportedEventStructure);
    }

    /// <summary>
    /// Only direct, no-namespace, element-free Stream children are supported. Known Score/Sector/
    /// Penalty metadata is inert; any unknown child, nested safety tag, or foreign namespace blocks
    /// ready. Penalty is read by the goal-facts layer, never by the safety x formula.
    /// </summary>
    private static void ValidateStreamContents(
        XElement session, XElement stream, List<RealFactsIssue> issues)
    {
        // A non-whitespace text/CDATA payload is not an event container. Never parse its
        // contents as events; bail out structurally instead.
        if (stream.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value)))
            Add(issues, RealFactsIssue.UnsupportedEventStructure);

        foreach (var tag in session.Descendants().Where(e => e.Name.LocalName is "Incident" or "TrackLimits"))
        {
            if (tag.Parent != stream || tag.Name.Namespace != XNamespace.None)
                Add(issues, RealFactsIssue.UnsupportedEventStructure);
        }

        foreach (var child in stream.Elements())
        {
            if (child.Name.Namespace != XNamespace.None
                || child.Name.LocalName is not ("Incident" or "TrackLimits" or "Penalty" or "Score" or "Sector")
                || child.Elements().Any())
                Add(issues, RealFactsIssue.UnsupportedEventStructure);
        }
    }

    private static ImmutableArray<RealXEvent> ReadEvents(
        XElement stream, string playerName, HashSet<string> driverNames, List<RealFactsIssue> issues)
    {
        var events = ImmutableArray.CreateBuilder<RealXEvent>();
        var children = stream.Elements().ToArray();

        for (var ordinal = 0; ordinal < children.Length; ordinal++)
        {
            var element = children[ordinal];
            if (element.Name.Namespace != XNamespace.None)
                continue;
            if (element.Name.LocalName is not ("Incident" or "TrackLimits"))
                continue;
            if (element.Elements().Any())
                continue;

            var rawText = element.Value.Trim();
            var attributes = element.Attributes()
                .Select(a => new RealXmlAttribute(a.Name.LocalName, a.Value))
                .ToImmutableArray();
            var rawXml = element.ToString(SaveOptions.DisableFormatting);

            if (element.Name == "Incident")
            {
                var (attribution, actionStart) = AttributeIncident(rawText, playerName, driverNames);
                if (attribution == Attribution.Other && IsContactAction(rawText, actionStart))
                    continue;

                var (elapsed, elapsedText) = ReadEventTime(element, issues);
                if (attribution is Attribution.Other or Attribution.Unattributed)
                {
                    Add(issues, RealFactsIssue.UnattributedEvent);
                    events.Add(new RealXEvent(RealXKind.Unattributed, null, elapsed, elapsedText, ordinal,
                        "Incident", rawText, rawXml, attributes, null, null, RealXDisposition.Unresolved));
                }
                else if (IsContactAction(rawText, actionStart))
                {
                    events.Add(new RealXEvent(RealXKind.Contact, 2, elapsed, elapsedText, ordinal,
                        "Incident", rawText, rawXml, attributes, playerName, null, RealXDisposition.Unresolved)
                    {
                        ContactVehicle = ReadContactVehicle(rawText.AsSpan(actionStart))
                    });
                }
                else
                {
                    Add(issues, RealFactsIssue.UnknownIncidentKind);
                    events.Add(new RealXEvent(RealXKind.UnknownIncident, null, elapsed, elapsedText, ordinal,
                        "Incident", rawText, rawXml, attributes, playerName, null, RealXDisposition.Unresolved));
                }
                continue;
            }

            var driver = ((string?)element.Attribute("Driver"))?.Trim();
            if (!string.IsNullOrEmpty(driver)
                && !string.Equals(driver, playerName, StringComparison.Ordinal)
                && driverNames.Contains(driver))
                continue;

            var (trackLimitElapsed, trackLimitElapsedText) = ReadEventTime(element, issues);
            if (!string.Equals(driver, playerName, StringComparison.Ordinal))
            {
                Add(issues, RealFactsIssue.UnattributedEvent);
                events.Add(new RealXEvent(RealXKind.Unattributed, null, trackLimitElapsed, trackLimitElapsedText,
                    ordinal, "TrackLimits", rawText, rawXml, attributes, null, null, RealXDisposition.Unresolved));
                continue;
            }

            var (kind, x) = ClassifyTrackLimit(rawText);
            if (x is null)
                Add(issues, RealFactsIssue.UnknownTrackLimitResolution);
            events.Add(new RealXEvent(kind, x, trackLimitElapsed, trackLimitElapsedText, ordinal,
                "TrackLimits", rawText, rawXml, attributes, playerName, null, RealXDisposition.Unresolved));
        }

        return events.ToImmutable();
    }

    private static (double? Elapsed, string? Raw) ReadEventTime(
        XElement element, List<RealFactsIssue> issues)
    {
        var raw = (string?)element.Attribute("et");
        if (TryParseTime(raw, out var elapsed))
            return (elapsed, raw);
        Add(issues, RealFactsIssue.InvalidEventTime);
        return (null, raw);
    }

    private enum Attribution { Player, Other, Unattributed }

    /// <summary>
    /// Incident text is the whole grid's. Match a complete known driver name immediately followed
    /// by its '(' car id; do not truncate at the first parenthesis. Zero or multiple matching
    /// identities are unknown, not silently attributed to the player.
    /// </summary>
    private static (Attribution Attribution, int ActionStart) AttributeIncident(
        string text, string playerName, HashSet<string> driverNames)
    {
        var matches = new List<(string Name, int Open)>();
        foreach (var name in driverNames)
        {
            if (text.Length > name.Length
                && text.StartsWith(name, StringComparison.Ordinal)
                && text[name.Length] == '(')
                matches.Add((name, name.Length));
        }
        if (matches.Count != 1)
            return (Attribution.Unattributed, -1);

        var match = matches[0];
        var close = text.IndexOf(')', match.Open + 1);
        if (close <= match.Open + 1)
            return (Attribution.Unattributed, -1);

        // The observed LMU car-id slot is numeric. Rejecting other content prevents a known
        // shorter name from swallowing a longer, unknown driver name's parenthesis.
        for (var i = match.Open + 1; i < close; i++)
        {
            if (!char.IsAsciiDigit(text[i]))
                return (Attribution.Unattributed, -1);
        }

        var actionStart = close + 1;
        while (actionStart < text.Length && char.IsWhiteSpace(text[actionStart]))
            actionStart++;

        return (string.Equals(match.Name, playerName, StringComparison.Ordinal)
            ? Attribution.Player
            : Attribution.Other, actionStart);
    }

    /// <summary>
    /// The action must start immediately after the identity's car-id bracket. A mere substring
    /// match would misread an unknown action or an object name that contains "reported contact".
    /// </summary>
    private static bool IsContactAction(string text, int actionStart)
    {
        const string contact = "reported contact";
        if (actionStart < 0 || actionStart + contact.Length > text.Length)
            return false;
        if (string.Compare(text, actionStart, contact, 0, contact.Length,
                StringComparison.OrdinalIgnoreCase) != 0)
            return false;

        var after = actionStart + contact.Length;
        return after == text.Length || char.IsWhiteSpace(text[after]) || text[after] == '(';
    }

    private static string? ReadContactVehicle(ReadOnlySpan<char> action)
    {
        const string contact = "reported contact (";
        const string vehicle = "with another vehicle ";
        if (!action.StartsWith(contact, StringComparison.OrdinalIgnoreCase)) return null;
        var endOfContactValue = action.IndexOf(')');
        if (endOfContactValue < contact.Length) return null;
        var target = action[(endOfContactValue + 1)..].TrimStart();
        if (!target.StartsWith(vehicle, StringComparison.OrdinalIgnoreCase)) return null;

        var identity = target[vehicle.Length..].Trim();
        var idStart = identity.LastIndexOf('(');
        if (idStart <= 0 || idStart + 2 >= identity.Length || identity[^1] != ')') return null;
        foreach (var digit in identity[(idStart + 1)..^1])
            if (!char.IsAsciiDigit(digit)) return null;

        return identity.ToString();
    }

    /// <summary>Only the observed adjudication text carries an x; numeric attributes are never rules.</summary>
    private static (RealXKind Kind, int? X) ClassifyTrackLimit(string text) => text switch
    {
        "Warning" => (RealXKind.TrackLimitWarning, 1),
        "Invalid Lap Cut Track" => (RealXKind.TrackLimitInvalidLapCut, 1),
        "No Further Action" or "NFA" => (RealXKind.TrackLimitNoFurtherAction, 0),
        _ => (RealXKind.UnknownTrackLimit, null)
    };

    private static string? ReadText(XElement parent, string name, List<RealFactsIssue> issues)
    {
        var elements = parent.Elements(name).Take(2).ToArray();
        if (elements.Length > 1)
        {
            Add(issues, RealFactsIssue.DuplicateStructure);
            return null;
        }
        if (elements.Length == 0)
            return null;

        var value = elements[0].Value.Trim();
        return value.Length == 0 ? null : value;
    }

    private static bool TryParseTime(string? text, out double value)
    {
        value = 0;
        return double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
               && double.IsFinite(value)
               && value >= 0;
    }

    private static TimeSpan? ParseLapTime(string text)
    {
        if (text == "--.----"
            || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            || !double.IsFinite(seconds)
            || seconds < 0
            || seconds > TimeSpan.MaxValue.TotalSeconds)
            return null;
        return TimeSpan.FromSeconds(seconds);
    }

    private static void Add(List<RealFactsIssue> issues, RealFactsIssue issue)
    {
        if (!issues.Contains(issue))
            issues.Add(issue);
    }

    private static RealSessionObservation Empty(
        string evidenceSha256, long evidenceLength, List<RealFactsIssue> issues,
        string? trackVenue = null, string? trackEvent = null, string? trackData = null)
        => new(RealFactsVersions.ReaderVersion, evidenceSha256, evidenceLength,
            null, null, null, trackVenue, trackEvent, trackData, null,
            ImmutableArray<RealLapFacts>.Empty, ImmutableArray<RealXEvent>.Empty,
            issues.ToImmutableArray(), ImmutableArray<string>.Empty);
}
