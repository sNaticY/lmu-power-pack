using System.Xml.Linq;
using LMUPowerPack.Domain;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using LMUPowerPack.Settlement.Facts;
using Xunit;

namespace LMUPowerPack.Tests.Settlement;

public sealed class OfficialGoalFactsReaderTests
{
    private static XDocument Document(string drivers, string stream = "<Stream></Stream>",
        string session = "Race") => XDocument.Parse($"""
        <rFactorXML><RaceResults><TrackVenue>Venue</TrackVenue><TrackEvent>Event</TrackEvent>
        <{session}><Minutes>10</Minutes>{drivers}{stream}</{session}>
        </RaceResults></rFactorXML>
        """);

    private static string Driver(string name, bool player, string carClass = "GT3",
        string? grid = "4", string? pitStops = "0", int? lapsField = null, string laps = "",
        string extra = "")
    {
        var gridXml = grid is null ? "" : $"<ClassGridPos>{grid}</ClassGridPos>";
        var pitXml = pitStops is null ? "" : $"<Pitstops>{pitStops}</Pitstops>";
        var lapsXml = lapsField is null ? "" : $"<Laps>{lapsField}</Laps>";
        return $"<Driver><Name>{name}</Name><isPlayer>{(player ? "1" : "0")}</isPlayer>"
            + $"<CarClass>{carClass}</CarClass>{gridXml}{pitXml}{lapsXml}{extra}{laps}</Driver>";
    }

    private static string Lap(int number, string s1, string s2, string s3,
        string? fuel = null, string? ve = null, string time = "60.0000")
    {
        var fuelXml = fuel is null ? "" : $" fuel=\"{fuel}\"";
        var veXml = ve is null ? "" : $" ve=\"{ve}\"";
        return $"<Lap num=\"{number}\" et=\"{number * 60}.0\" s1=\"{s1}\" s2=\"{s2}\" s3=\"{s3}\"{fuelXml}{veXml}>{time}</Lap>";
    }

    private static OfficialVerifiedGoalFacts Read(string drivers, string stream = "<Stream></Stream>",
        bool fullHistory = true) => OfficialGoalFactsReader.Read(Document(drivers, stream), fullHistory);

    [Fact]
    public void Reads_grid_pit_final_lap_and_sorted_complete_sector_minima()
    {
        var facts = Read(
            Driver("Player", true, lapsField: 2,
                laps: Lap(1, "10.5", "20.1", "30.2", fuel: "0.5", ve: "0.6")
                    + Lap(2, "10.1", "20.0", "30.0", fuel: "0.12", ve: "0.21"))
            + Driver("Rival", false, lapsField: 1,
                laps: Lap(1, "10.0", "20.0", "29.0", fuel: "0.4", ve: "0.5")));

        Assert.Equal(4, facts.ClassGridPosition);
        Assert.Equal(0, facts.PitStops);
        Assert.Equal(0.12, facts.FinishFuelFraction);
        Assert.Equal(0.21, facts.FinishVirtualEnergyFraction);
        Assert.Equal(3, facts.Sectors.Length);
        Assert.Equal([1, 2, 3], facts.Sectors.Select(s => s.Sector).ToArray());
        Assert.Equal(10.1, facts.Sectors[0].PlayerBestSeconds);
        Assert.Equal(10.0, facts.Sectors[0].ClassBestSeconds);
        Assert.True(facts.Sectors[0].Complete);
        // s2 is the individual sector value, not a cumulative S1+S2.
        Assert.Equal(20.0, facts.Sectors[1].PlayerBestSeconds);
        Assert.Equal(20.0, facts.Sectors[1].ClassBestSeconds);
        Assert.True(facts.Sectors[1].Complete);
        Assert.Equal(29.0, facts.Sectors[2].ClassBestSeconds);
        Assert.True(facts.Sectors[2].Complete);
    }

    [Fact]
    public void Sector_minima_include_dnf_competitors_and_exclude_warning_and_invalid_laps()
    {
        var facts = Read(
            Driver("Player", true, lapsField: 1, laps: Lap(1, "9.0", "20.0", "30.0"))
            + Driver("WarningRival", false, lapsField: 1, laps: Lap(1, "5.0", "5.0", "5.0"))
            + Driver("InvalidRival", false, lapsField: 2, extra: "<FinishStatus>DNF</FinishStatus>",
                laps: Lap(1, "9.0", "25.0", "35.0") + Lap(2, "6.0", "6.0", "6.0"))
            + Driver("DnfRival", false, lapsField: 1, extra: "<FinishStatus>DNF</FinishStatus>",
                laps: Lap(1, "8.5", "19.0", "31.0")),
            stream: """
                <Stream>
                <TrackLimits Driver="WarningRival" Lap="0" et="10">Warning</TrackLimits>
                <TrackLimits Driver="InvalidRival" Lap="1" et="70">Invalid Lap Cut Track</TrackLimits>
                </Stream>
                """);

        Assert.Equal(8.5, facts.Sectors[0].ClassBestSeconds);
        Assert.Equal(19.0, facts.Sectors[1].ClassBestSeconds);
        Assert.Equal(30.0, facts.Sectors[2].ClassBestSeconds);
        Assert.All(facts.Sectors, sector => Assert.True(sector.Complete));
    }

    [Fact]
    public void Gt3_competitor_completed_lap_coverage_must_be_present_before_sector_proof_is_complete()
    {
        var missingRows = Read(
            Driver("Player", true, lapsField: 1, laps: Lap(1, "10", "20", "30"))
            + Driver("Rival", false, lapsField: 1));
        Assert.All(missingRows.Sectors, sector => Assert.False(sector.Complete));
        AssertSectorUnknown(missingRows);

        var truncated = Read(
            Driver("Player", true, lapsField: 1, laps: Lap(1, "10", "20", "30"))
            + Driver("Rival", false, lapsField: 2, laps: Lap(1, "11", "21", "31")));
        Assert.All(truncated.Sectors, sector => Assert.False(sector.Complete));
        AssertSectorUnknown(truncated);

        // A truly zero-lap competitor contributes nothing and does not block the class minimum.
        var zeroLaps = Read(
            Driver("Player", true, lapsField: 1, laps: Lap(1, "10", "20", "30"))
            + Driver("Rival", false, lapsField: 0));
        Assert.All(zeroLaps.Sectors, sector => Assert.True(sector.Complete));
        AssertSectorMet(zeroLaps);

        // A declared zero count with a numeric completed lap row is contradictory, not safe.
        var contradictoryZero = Read(
            Driver("Player", true, lapsField: 1, laps: Lap(1, "10", "20", "30"))
            + Driver("Rival", false, lapsField: 0, laps: Lap(1, "9", "19", "29")));
        Assert.All(contradictoryZero.Sectors, sector => Assert.False(sector.Complete));
        AssertSectorUnknown(contradictoryZero);

        // A legitimate invalidated final lap is present and does not contribute; a malformed
        // numeric value means the completed-lap data is not trustworthy.
        var invalidated = Read(
            Driver("Player", true, lapsField: 1, laps: Lap(1, "10", "20", "30"))
            + Driver("Rival", false, lapsField: 2,
                laps: Lap(1, "9", "19", "29") + Lap(2, "1", "1", "1", time: "--.----")));
        Assert.All(invalidated.Sectors, sector => Assert.True(sector.Complete));

        var malformed = Read(
            Driver("Player", true, lapsField: 1, laps: Lap(1, "10", "20", "30"))
            + Driver("Rival", false, lapsField: 2,
                laps: Lap(1, "9", "19", "29") + Lap(2, "1", "1", "1", time: "")));
        Assert.All(malformed.Sectors, sector => Assert.False(sector.Complete));
        AssertSectorUnknown(malformed);
    }

    private static void AssertSectorUnknown(OfficialVerifiedGoalFacts facts)
    {
        var result = GoalEvaluator.Evaluate(
            [new GoalDefinition(new StableGoalId("sector"), "Sector", 1, GoalPredicate.ClassFastestSector(1))],
            new GoalEvaluationFacts(SessionKind.Race, "Finished Normally", 1, true, GoalFacts: facts));
        Assert.Equal(GoalEvaluationStatus.Unknown, Assert.Single(result.Goals).Status);
    }

    private static void AssertSectorMet(OfficialVerifiedGoalFacts facts)
    {
        var result = GoalEvaluator.Evaluate(
            [new GoalDefinition(new StableGoalId("sector"), "Sector", 1, GoalPredicate.ClassFastestSector(1))],
            new GoalEvaluationFacts(SessionKind.Race, "Finished Normally", 1, true, GoalFacts: facts));
        Assert.Equal(GoalEvaluationStatus.Met, Assert.Single(result.Goals).Status);
    }

    [Fact]
    public void Missing_sector_or_class_data_makes_only_the_affected_sector_incomplete()
    {
        var missingSector = Read(
            Driver("Player", true, lapsField: 1, laps: Lap(1, "9", "20", "30"))
            + Driver("Rival", false, lapsField: 1,
                laps: "<Lap num=\"1\" et=\"0\" s1=\"8\" s2=\"19\">58.0</Lap>"));

        Assert.False(missingSector.Sectors[2].Complete);
        Assert.True(missingSector.Sectors[0].Complete);
        Assert.True(missingSector.Sectors[1].Complete);

        var missingClass = Read(
            Driver("Player", true, lapsField: 1, laps: Lap(1, "9", "20", "30"))
            + Driver("Rival", false, carClass: "", lapsField: 1, laps: Lap(1, "8", "19", "29")));

        Assert.All(missingClass.Sectors, sector => Assert.False(sector.Complete));
    }

    [Fact]
    public void Missing_stream_leaves_stream_measurements_unknown()
    {
        var facts = Read(Driver("Player", true, lapsField: 1,
            laps: Lap(1, "9", "20", "30", fuel: "0.2", ve: "0.3")), stream: "");

        Assert.Null(facts.IncidentCount);
        Assert.Null(facts.ReceivedPenaltyCount);
        Assert.All(facts.Sectors, sector => Assert.False(sector.Complete));
        Assert.Equal(0.2, facts.FinishFuelFraction);
        Assert.Equal(0.3, facts.FinishVirtualEnergyFraction);
    }

    [Fact]
    public void Incident_count_is_player_only_and_unknown_attribution_is_unknown()
    {
        var otherOnly = Read(
            Driver("Player", true, lapsField: 1, laps: Lap(1, "9", "20", "30"))
            + Driver("Rival", false, lapsField: 0),
            stream: "<Stream><Incident et=\"10\">Rival(1) reported contact (1) with Immovable</Incident></Stream>");
        Assert.Equal(0, otherOnly.IncidentCount);

        var playerAndOther = Read(
            Driver("Player", true, lapsField: 1, laps: Lap(1, "9", "20", "30"))
            + Driver("Rival", false, lapsField: 0),
            stream: """
                <Stream>
                <Incident et="10">Rival(1) reported contact (1) with Immovable</Incident>
                <Incident et="20">Player(0) reported contact (2) with Immovable</Incident>
                <Incident et="30">Player(0) reported contact (3) with another vehicle Rival(1)</Incident>
                </Stream>
                """);
        Assert.Equal(2, playerAndOther.IncidentCount);

        var unknown = Read(
            Driver("Player", true, lapsField: 1, laps: Lap(1, "9", "20", "30")),
            stream: "<Stream><Incident et=\"10\">Unknown driver(9) reported contact (1) with Immovable</Incident></Stream>");
        Assert.Null(unknown.IncidentCount);
    }

    [Fact]
    public void Duplicate_driver_names_make_same_name_incident_and_penalty_attribution_unknown()
    {
        var facts = Read(
            Driver("Player", true, lapsField: 1, laps: Lap(1, "9", "20", "30"))
            + Driver("Player", false, lapsField: 0, pitStops: null),
            stream: """
                <Stream>
                <Incident et="10">Player(1) reported contact (1) with Immovable</Incident>
                <Penalty Driver="Player" et="20">Player received Drive Thru penalty</Penalty>
                </Stream>
                """);

        Assert.Null(facts.IncidentCount);
        Assert.Null(facts.ReceivedPenaltyCount);
        Assert.All(facts.Sectors, sector => Assert.False(sector.Complete));

        // A duplicate other-driver name is still definitely not the uniquely named player.
        var unrelatedDuplicate = Read(
            Driver("Player", true, lapsField: 1, laps: Lap(1, "9", "20", "30"))
            + Driver("Rival", false, lapsField: 0) + Driver("Rival", false, lapsField: 0),
            stream: "<Stream><Incident et=\"10\">Rival(1) reported contact (1) with Immovable</Incident></Stream>");
        Assert.Equal(0, unrelatedDuplicate.IncidentCount);
        Assert.Equal(0, unrelatedDuplicate.ReceivedPenaltyCount);
    }

    [Fact]
    public void Received_penalties_count_and_served_records_never_erase_them()
    {
        var facts = Read(
            Driver("Player", true, lapsField: 1, laps: Lap(1, "9", "20", "30")) + Driver("Rival", false, lapsField: 0),
            stream: """
                <Stream>
                <Penalty Driver="Player" ID="0" et="10">Player received Drive Thru penalty, 0s, 0laps for Speeding.</Penalty>
                <Penalty Driver="Player" ID="0" et="20">Player served 1st Drive Thru penalty, result: penalties=0</Penalty>
                <Penalty Driver="Rival" ID="0" et="30">Rival received Stop/Go penalty, 10s</Penalty>
                </Stream>
                """);
        Assert.Equal(1, facts.ReceivedPenaltyCount);

        var unknownOwner = Read(
            Driver("Player", true, lapsField: 1, laps: Lap(1, "9", "20", "30")),
            stream: "<Stream><Penalty Driver=\"Ghost\" et=\"10\">Ghost received Drive Thru penalty</Penalty></Stream>");
        Assert.Null(unknownOwner.ReceivedPenaltyCount);

        var servedOnly = Read(
            Driver("Player", true, lapsField: 1, laps: Lap(1, "9", "20", "30")),
            stream: "<Stream><Penalty Driver=\"Player\" et=\"20\">Player served 1st Drive Thru penalty</Penalty></Stream>");
        Assert.Null(servedOnly.ReceivedPenaltyCount);

        var unknownAction = Read(
            Driver("Player", true, lapsField: 1, laps: Lap(1, "9", "20", "30")),
            stream: "<Stream><Penalty Driver=\"Player\" et=\"20\">Player had a penalty applied</Penalty></Stream>");
        Assert.Null(unknownAction.ReceivedPenaltyCount);
    }

    [Fact]
    public void Final_lap_fractions_use_authoritative_lap_count_without_previous_lap_fallback()
    {
        // The final completed lap is invalidated for timing, but its fuel/ve are still the final
        // fractions. Do not use the previous valid lap's different values.
        var invalidFinalLap = Read(Driver("Player", true, lapsField: 2,
            laps: Lap(1, "9", "20", "30", fuel: "0.2", ve: "0.3")
                + Lap(2, "9", "20", "30", fuel: "0.4", ve: "0.5", time: "--.----")));
        Assert.Equal(0.4, invalidFinalLap.FinishFuelFraction);
        Assert.Equal(0.5, invalidFinalLap.FinishVirtualEnergyFraction);

        // The final lap has no fraction at all: stay Unknown, never fall back to lap 1.
        var missingFinalFraction = Read(Driver("Player", true, lapsField: 2,
            laps: Lap(1, "9", "20", "30", fuel: "0.2", ve: "0.3")
                + Lap(2, "9", "20", "30", time: "--.----")));
        Assert.Null(missingFinalFraction.FinishFuelFraction);
        Assert.Null(missingFinalFraction.FinishVirtualEnergyFraction);

        // Completion is unknown without the authoritative Laps count, even when a numeric lap
        // carries a fraction.
        var missingLapCount = Read(Driver("Player", true,
            laps: Lap(1, "9", "20", "30", fuel: "0.2", ve: "0.3")));
        Assert.Null(missingLapCount.FinishFuelFraction);
        Assert.Null(missingLapCount.FinishVirtualEnergyFraction);

        var invalidFraction = Read(Driver("Player", true, lapsField: 1,
            laps: Lap(1, "9", "20", "30", fuel: "1.2", ve: "-0.1")));
        Assert.Null(invalidFraction.FinishFuelFraction);
        Assert.Null(invalidFraction.FinishVirtualEnergyFraction);
    }

    [Fact]
    public void Resume_leaf_keeps_terminal_fields_but_marks_full_history_measurements_unknown()
    {
        var facts = Read(
            Driver("Player", true, lapsField: 1,
                laps: Lap(1, "9", "20", "30", fuel: "0.2", ve: "0.3")),
            stream: """
                <Stream>
                <Incident et="10">Player(0) reported contact (1) with Immovable</Incident>
                <Penalty Driver="Player" et="20">Player received Drive Thru penalty</Penalty>
                </Stream>
                """,
            fullHistory: false);

        Assert.Equal(4, facts.ClassGridPosition);
        Assert.Equal(0, facts.PitStops);
        Assert.Equal(0.2, facts.FinishFuelFraction);
        Assert.Null(facts.IncidentCount);
        Assert.Null(facts.ReceivedPenaltyCount);
        Assert.All(facts.Sectors, sector => Assert.False(sector.Complete));
    }

    [Fact]
    public void Non_race_or_ambiguous_structure_returns_empty_presence_aware_facts()
    {
        var qualifying = OfficialGoalFactsReader.Read(Document(
            Driver("Player", true, lapsField: 1, laps: Lap(1, "9", "20", "30")), session: "Qualifying"));
        Assert.Null(qualifying.ClassGridPosition);
        Assert.Null(qualifying.PitStops);
        Assert.All(qualifying.Sectors, sector => Assert.False(sector.Complete));

        var duplicatePlayers = Read(
            Driver("Player", true, lapsField: 1, laps: Lap(1, "9", "20", "30"))
            + Driver("PlayerTwo", true, lapsField: 1, laps: Lap(1, "8", "19", "29")));
        Assert.Null(duplicatePlayers.ClassGridPosition);
    }
}
