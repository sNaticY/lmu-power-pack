using LMUPowerPack.Domain;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.Tests.Support;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.Content;

public sealed class EventContentTests
{
    private static EventContent Content => TestEventContent.Content;

    [Fact]
    public void Single_test_event_is_R_zero_stars_no_prerequisites_with_three_GT3_goals()
    {
        var definition = Content.Definition;

        Assert.Equal(TestEventContent.EventId, definition.Id);
        Assert.Equal(EventType.Single, definition.Type);
        Assert.Equal(LicenseGrade.R, definition.RequiredGrade);
        Assert.Equal(0, definition.StarsRequired);
        Assert.Empty(definition.Prerequisites);
        Assert.Empty(definition.OverallGoals);
        var stage = Assert.Single(definition.Stages);
        Assert.Equal("Autodromo Nazionale Monza", stage.RaceInfo!.Venue);
        Assert.Equal("Qualifying + Race", stage.RaceInfo.Format);
        Assert.Equal(3, stage.RaceInfo.DurationMinutes);

        var goals = definition.AllGoals.ToArray();
        Assert.Equal(3, goals.Length);
        Assert.Equal(
            [TestEventContent.FinishGoal, TestEventContent.PodiumGoal,
                TestEventContent.WinGoal],
            goals.Select(goal => goal.Id).ToArray());
        Assert.All(goals, goal => Assert.Equal(1, goal.Stars));
        Assert.Equal(GoalPredicate.Finished(), goals[0].Predicate);
        Assert.Equal(GoalPredicate.ClassPositionAtMost(3), goals[1].Predicate);
        Assert.Equal(GoalPredicate.ClassPositionAtMost(1), goals[2].Predicate);
        Assert.Equal(3, goals.Select(goal => goal.Id).Distinct().Count());
        Assert.Equal(3, goals.Sum(goal => goal.Stars));

        Assert.DoesNotContain(definition.Id, new[] { SyntheticFixture.Advanced });
        Assert.All(goals, goal => Assert.DoesNotContain(goal.Id,
            new[] { SyntheticFixture.AdvancedPodium, SyntheticFixture.AdvancedWin }));
    }

    [Fact]
    public void Ownership_requirement_is_exact_assets_and_season_without_dlc_or_licence_claims()
    {
        var ownership = Content.Definition.Ownership;

        Assert.Empty(ownership.Cars);
        Assert.Equal([TestEventContent.TrackAssetId], ownership.Tracks.ToArray());
        Assert.Equal([TestEventContent.SeasonId], ownership.Seasons.ToArray());
        Assert.Empty(ownership.Dlc);
        Assert.Empty(ownership.ContentLicenses);
    }

    [Fact]
    public void Attempt_freezes_selected_car_and_preserves_legacy_mustang_content_identity()
    {
        var legacyDefinition = Content.Definition with
        {
            Ownership = Content.Definition.Ownership with
            { Cars = System.Collections.Immutable.ImmutableHashSet.Create(TestEventContent.CarAssetId) }
        };
        var legacy = FrozenOfficialEvent.Capture(legacyDefinition, Content.RulesVersion);
        Assert.Equal(OfficialCareerStore.ContentFingerprint(legacy),
            OfficialCareerStore.ContentFingerprint(Content.ForCar(TestEventContent.CarAssetId).Frozen));
        var selected = Content.ForCar("60_25_IRON3680959B");
        Assert.Equal(["60_25_IRON3680959B"], selected.Frozen.Ownership.Cars.ToArray());
        Assert.Equal("60_25_IRON3680959B", selected.Execution.ToWeekendSetupRequest().CarAssetId);
        Assert.Equal(Content.Definition.AllGoals.Select(goal => goal.Id), selected.Definition.AllGoals.Select(goal => goal.Id));
        Assert.Empty(Content.Definition.Ownership.Cars);
    }

    [Fact]
    public void Frozen_content_freezes_predicates_and_has_a_deterministic_digest()
    {
        var frozen = Content.Frozen;

        Assert.Equal(1, frozen.PredicateVersion);
        Assert.All(frozen.Stages.SelectMany(stage => stage.Goals),
            goal => Assert.NotNull(goal.Predicate));
        var recaptured = FrozenOfficialEvent.Capture(Content.Definition, Content.RulesVersion);
        Assert.Equal(frozen.PredicateVersion, recaptured.PredicateVersion);
        Assert.Equal(OfficialCareerStore.ContentFingerprint(frozen),
            OfficialCareerStore.ContentFingerprint(recaptured));
    }

    [Fact]
    public void Execution_profile_is_the_fixed_Q5_R3_dry_day_manual_AI_profile()
    {
        var profile = Content.Execution;

        Assert.Equal("wec2025", profile.Season);
        Assert.Equal("6c01c2bba8c97798950b12756de021f34bcf7ba9", profile.TrackAssetId);
        Assert.Equal("77_25_PROT3E1A7C40", profile.CarAssetId);
        Assert.Equal("LMGT3", profile.CarClass);
        Assert.Equal(["GT3"], profile.GridClasses.ToArray());
        Assert.Equal(0, profile.ParticipantCountExpectation);
        Assert.Equal(LmuGridMode.SeasonPreset, profile.GridMode);
        Assert.Equal(1, profile.WearMultiplier);

        Assert.Equal(AiSource.Manual, profile.Ai.Source);
        Assert.Equal(95, profile.Ai.InitialValue);
        Assert.Equal(0, profile.Ai.EventDelta);
        Assert.Equal(95, profile.Ai.EffectiveValue);
        Assert.Equal(75, profile.Ai.Minimum);
        Assert.Equal(97, profile.Ai.Maximum);
        Assert.True(profile.Ai.IsConsistent);

        Assert.Equal(2, profile.Sessions.Length);
        Assert.Collection(profile.Sessions,
            qualifying =>
            {
                Assert.Equal(SessionKind.Qualifying, qualifying.Kind);
                Assert.Equal(TimeSpan.FromMinutes(5), qualifying.Length);
            },
            race =>
            {
                Assert.Equal(SessionKind.Race, race.Kind);
                Assert.Equal(TimeSpan.FromMinutes(3), race.Length);
            });
        Assert.DoesNotContain(profile.Sessions, session => session.Kind == SessionKind.Practice);
        Assert.All(profile.Sessions, session =>
        {
            Assert.Equal(5, session.Weather.Length);
            Assert.All(session.Weather, node =>
            {
                Assert.Equal(LmuSkyCover.Clear, node.Sky);
                Assert.Equal(0, node.RainChance);
            });
            Assert.Equal(LmuTrackRubber.Natural, session.Road.Rubber);
            Assert.Equal(LmuStandingWater.Dry, session.Road.Water);
            Assert.Equal(LmuRaceStartTime.Afternoon, session.StartTime);
        });

        Assert.Equal("monza-gp", profile.Layout.LayoutKey);
        Assert.Equal(11, profile.Layout.TurnCount);
        Assert.Equal("manual-review:monza-gp-11-turns", profile.Layout.Source);
        Assert.Equal("monza-gp-layout-v1", profile.Layout.RulesVersion);
        Assert.Null(profile.Layout.RequiredTrackData);
    }

    [Fact]
    public void Weekend_request_uses_only_the_frozen_profile_fields()
    {
        var profile = Content.Execution;
        var request = profile.ToWeekendSetupRequest();

        Assert.Equal(profile.Season, request.Season);
        Assert.Equal(profile.TrackAssetId, request.TrackAssetId);
        Assert.Equal(profile.CarAssetId, request.CarAssetId);
        Assert.Equal(profile.CarClass, request.CarClass);
        Assert.Equal(["GT3"], request.GridClasses.ToArray());
        Assert.Equal(0, request.ParticipantCount);
        Assert.Equal(LmuGridMode.SeasonPreset, request.GridMode);
        Assert.Equal(95, request.AiDifficulty);
        Assert.Equal(1, request.WearMultiplier);
        Assert.Equal(2, request.Sessions.Count);
        Assert.Equal(SessionKind.Qualifying, request.Sessions[0].Kind);
        Assert.Equal(TimeSpan.FromMinutes(5), request.Sessions[0].Length);
        Assert.Equal(SessionKind.Race, request.Sessions[1].Kind);
        Assert.Equal(TimeSpan.FromMinutes(3), request.Sessions[1].Length);
        Assert.DoesNotContain(request.Sessions, session => session.Kind == SessionKind.Practice);
        Assert.All(request.Sessions, session =>
        {
            Assert.Equal(5, session.Weather.Count);
            Assert.All(session.Weather, node =>
            {
                Assert.Equal(LmuSkyCover.Clear, node.Sky);
                Assert.Equal(0, node.RainChance);
            });
            Assert.Equal(LmuTrackRubber.Natural, session.Road.Rubber);
            Assert.Equal(LmuStandingWater.Dry, session.Road.Water);
            Assert.Equal(LmuRaceStartTime.Afternoon, session.StartTime);
        });
    }

    [Fact]
    public void Availability_request_carries_exact_ids_only_and_no_owned_bool()
    {
        var requestId = new Guid("33333333-3333-3333-3333-333333333333");

        var request = Content.CreateAvailabilityRequest(requestId);

        Assert.Equal(requestId, request.RequestId);
        Assert.Equal(TestEventContent.SeasonId, request.SeasonId);
        Assert.Equal(TestEventContent.TrackAssetId, request.TrackAssetId);
        Assert.Equal(TestEventContent.CarAssetId, request.CarAssetId);
        Assert.DoesNotContain(typeof(LMUPowerPack.Lmu.Availability.LmuAvailabilityRequest)
            .GetProperties(), property => property.Name.Contains("Owned", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Content_is_publication_valid_and_catalog_contains_only_the_test_event()
    {
        var validation = ContentValidator.Validate(
            [Content.Definition],
            LicenseGrade.R,
            Ownership.Of(
                cars: [TestEventContent.CarAssetId],
                tracks: [TestEventContent.TrackAssetId],
                seasons: [TestEventContent.SeasonId]));

        Assert.True(validation.IsValid);
        Assert.Single(Content.Catalog.Events);
        Assert.Same(Content.Definition, Content.Catalog.Events[0]);
    }

    [Fact]
    public void Provenance_records_known_assets_and_explicit_unknowns()
    {
        var provenance = Content.Provenance;

        Assert.Equal(3, provenance.Assets.Length);
        Assert.Contains(provenance.Assets, asset => asset.Kind == ContentAssetKind.Season
            && asset.NativeId == TestEventContent.SeasonId);
        Assert.Contains(provenance.Assets, asset => asset.Kind == ContentAssetKind.Track
            && asset.NativeId == TestEventContent.TrackAssetId);
        Assert.Contains(provenance.Assets, asset => asset.Kind == ContentAssetKind.Car
            && asset.NativeId == TestEventContent.CarAssetId);
        Assert.Empty(provenance.References);
        Assert.Empty(provenance.KnownUnknowns);
    }

    [Fact]
    public void Default_execution_mapping_is_unresolved_and_blocks_launch()
    {
        var mapping = TestEventContent.DefaultExecutionMapping;

        Assert.Equal(ExecutionMappingStatus.Unresolved, mapping.Status);
        Assert.Null(mapping.Layout);
        Assert.False(mapping.IsReady);
        Assert.Contains(mapping.Issues, issue => issue.Code == "ReviewedMappingMissing");
    }

    [Fact]
    public void Explicit_reviewed_mapping_becomes_the_exact_official_layout_control_value()
    {
        var reviewed = ReviewedMapping();
        var mapping = Content.ResolveExecutionMapping(reviewed);

        Assert.True(mapping.IsReady);
        Assert.Equal(ExecutionMappingStatus.Ready, mapping.Status);
        Assert.Equal(Content.Execution.TrackAssetId, mapping.Layout!.TrackAssetId);
        Assert.Equal(Content.Execution.Layout.LayoutKey, mapping.Layout.LayoutKey);
        Assert.Equal(Content.Execution.Layout.TurnCount, mapping.Layout.TurnCount);
        Assert.Equal(Content.Execution.Layout.Source, mapping.Layout.Source);
        Assert.Equal(Content.Execution.Layout.RulesVersion, mapping.Layout.RulesVersion);
        Assert.Equal(reviewed.TrackData, mapping.Layout.RequiredTrackData);
        Assert.Equal(reviewed.SceneDesc, mapping.SceneDesc);
        Assert.Equal(reviewed.VehicleFile, mapping.VehicleFile);
        Assert.Equal(reviewed.Provenance, mapping.Provenance);
        Assert.Empty(mapping.Issues);
    }

    [Fact]
    public void Reviewed_mapping_for_other_content_is_blocked_not_silently_applied()
    {
        var reviewed = ReviewedMapping() with { TrackAssetId = "other-track", CarAssetId = "other-car" };
        var mapping = Content.ResolveExecutionMapping(reviewed);

        Assert.False(mapping.IsReady);
        Assert.Equal(ExecutionMappingStatus.Blocked, mapping.Status);
        Assert.Null(mapping.Layout);
        Assert.Contains(mapping.Issues, issue => issue.Code == "TrackAssetMismatch");
        Assert.Contains(mapping.Issues, issue => issue.Code == "CarAssetMismatch");
    }

    [Fact]
    public void Missing_relative_or_wrong_vehicle_mapping_is_blocked()
    {
        var blank = Content.ResolveExecutionMapping(ReviewedMapping() with
        {
            TrackData = " ",
            SceneDesc = "",
            VehicleFile = "wrong.VEH"
        });
        Assert.Equal(ExecutionMappingStatus.Blocked, blank.Status);
        Assert.Contains(blank.Issues, issue => issue.Code == "TrackDataMissing");
        Assert.Contains(blank.Issues, issue => issue.Code == "SceneDescMissing");
        Assert.Contains(blank.Issues, issue => issue.Code == "VehicleFileMismatch");
        Assert.Null(blank.Layout);

        var relative = Content.ResolveExecutionMapping(ReviewedMapping() with
        {
            TrackData = "layoutMonza.mas"
        });
        Assert.Equal(ExecutionMappingStatus.Blocked, relative.Status);
        Assert.Contains(relative.Issues, issue => issue.Code == "TrackDataNotFullyQualified");
        Assert.Null(relative.Layout);
    }

    private static ReviewedMapping ReviewedMapping() => new(
        TestEventContent.TrackAssetId,
        TestEventContent.CarAssetId,
        @"C:\LMU\Installed\Locations\Monza_2023\1.31\layoutMonza.mas",
        "TEST_REVIEWED_SCENE",
        TestEventContent.CarAssetId + ".VEH",
        "docs/lmu-settlement-facts-audit-2026-10-22.md:40,55; explicit isolated review");

    [Fact]
    public void Manual_AI_factory_clamps_and_preserves_provenance_semantics()
    {
        var over = AiProfile.Manual(101, 0);
        var under = AiProfile.Manual(74, 0);

        Assert.Equal(AiSource.Manual, over.Source);
        Assert.Equal(101, over.InitialValue);
        Assert.Equal(100, over.EffectiveValue);
        Assert.False(over.IsConsistent);
        Assert.Equal(75, under.EffectiveValue);
        Assert.False(under.IsConsistent);
        Assert.True(AiProfile.Manual(100, 0).IsConsistent);
        Assert.True(new AiProfile(AiSource.Manual, 95, 5, 97, 75, 97).IsConsistent);
        Assert.False((over with { Minimum = 102 }).IsConsistent);
    }
}
