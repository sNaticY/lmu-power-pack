using System.Reflection;
using LMUPowerPack.Lmu.Availability;
using Xunit;

namespace LMUPowerPack.Tests.Lmu.Availability;

public sealed class LmuAvailabilityServiceTests
{
    [Theory]
    [InlineData("GT3", true)]
    [InlineData("LMGT3", true)]
    [InlineData("Hypercar", false)]
    public async Task Season_vehicle_admission_requires_the_event_class_and_retains_native_file(string carClass, bool accepted)
    {
        var responses = LmuAvailabilityTestData.ValidResponses();
        responses[LmuAvailabilityEndpoints.AvailableVehicles] = new(200,
            $$"""[{"id":"60_25_IRON3680959B","desc":"Iron Lynx 2025 #60:LM","fullPathTree":"WEC 2025, {{carClass}}, Mercedes-AMG LMGT3","isOwned":true,"vehFile":"60_25_IRON3680959B.VEH"}]""");
        var service = Service(out _, responses);
        var request = LmuAvailabilityTestData.Request(car: "60_25_IRON3680959B") with { ExpectedCarClass = "GT3" };

        var proof = await service.VerifyEnrollmentAsync(request);

        Assert.Equal(accepted, proof.IsVerified);
        if (accepted)
        {
            Assert.Equal(request.CarAssetId, proof.Vehicle!.Id);
            Assert.Equal("60_25_IRON3680959B.VEH", proof.Vehicle.VehicleFile);
        }
        else Assert.Contains(proof.Issues, issue => issue.Code == "CarClassMismatch");
    }

    private static LmuAvailabilityService Service(
        out ScriptedAvailabilityHttp http, Dictionary<string, LmuReadOnlyResponse>? responses = null)
    {
        http = new ScriptedAvailabilityHttp(responses ?? LmuAvailabilityTestData.ValidResponses());
        return new LmuAvailabilityService(http, () => LmuAvailabilityTestData.Now);
    }

    [Fact]
    public async Task Exact_season_track_car_with_explicit_true_is_verified()
    {
        var service = Service(out var http);

        var snapshot = await service.VerifyEnrollmentAsync(LmuAvailabilityTestData.Request());

        Assert.Equal(LmuAvailabilityStatus.Verified, snapshot.Status);
        Assert.True(snapshot.IsVerified);
        Assert.True(snapshot.IsUsableAt(LmuAvailabilityTestData.Now.AddMinutes(1), TimeSpan.FromMinutes(5)));
        Assert.Equal(LmuAvailabilityPurpose.Enrollment, snapshot.Purpose);
        Assert.Equal(LmuAvailabilityTestData.Now, snapshot.CapturedAtUtc);
        Assert.Equal(LmuAvailabilityTestData.RequestId, snapshot.Request.RequestId);
        Assert.Equal(LmuAvailabilitySnapshot.SourceId, snapshot.Source);
        Assert.Equal(LmuAvailabilitySnapshot.ReportLabel, snapshot.Label);
        Assert.Equal(LmuAvailabilitySnapshot.ReportDescription, snapshot.Description);
        Assert.Equal(LmuAvailabilitySnapshot.ProtocolVersion, snapshot.ProviderVersion);
        Assert.Equal(64, snapshot.RawResponseDigest.Length);

        Assert.Equal(
            [LmuAvailabilityComponent.Season, LmuAvailabilityComponent.Track, LmuAvailabilityComponent.Car],
            snapshot.Components.Select(component => component.Component));
        Assert.All(snapshot.Components, component =>
        {
            Assert.Equal(LmuAvailabilityState.Verified, component.State);
            Assert.Equal(64, component.RawResponseDigest!.Length);
        });
        Assert.True(snapshot.Components[1].ReportedOwned);
        Assert.True(snapshot.Components[2].ReportedOwned);
        Assert.Empty(snapshot.Issues);

        Assert.Equal(5, http.Calls.Count);
        Assert.Equal(("POST", LmuAvailabilityEndpoints.CurrentSeason), http.Calls[0].MethodAndPath());
        Assert.Null(http.Calls[0].Body);
        Assert.Equal(("GET", LmuAvailabilityEndpoints.TracksInSeries), http.Calls[1].MethodAndPath());
        Assert.Equal(("POST", LmuAvailabilityEndpoints.CurrentSeason), http.Calls[2].MethodAndPath());
        Assert.Null(http.Calls[2].Body);
        Assert.Equal(("POST", LmuAvailabilityEndpoints.AvailableVehicles), http.Calls[3].MethodAndPath());
        Assert.Equal(LmuAvailabilityEndpoints.ActiveSeasonSelectorJson, http.Calls[3].Body);
        Assert.Equal(("POST", LmuAvailabilityEndpoints.CurrentSeason), http.Calls[4].MethodAndPath());
        Assert.Equal(LmuAvailabilityReadRoles.RequiredBracket, snapshot.Reads.Select(read => read.Role));
        Assert.Equal([0, 1, 2, 3, 4], snapshot.Reads.Select(read => read.Sequence));
        Assert.Equal(5, snapshot.Reads.Length);
        Assert.All(snapshot.Reads, read =>
        {
            Assert.True(read.Reached);
            Assert.Equal(64, read.RawResponseDigest!.Length);
        });
    }

    [Fact]
    public async Task Pre_dispatch_recheck_uses_the_same_typed_snapshot_with_its_own_purpose()
    {
        var service = Service(out _);

        var snapshot = await service.VerifyPreDispatchAsync(LmuAvailabilityTestData.Request());

        Assert.True(snapshot.IsVerified);
        Assert.Equal(LmuAvailabilityPurpose.PreDispatchRecheck, snapshot.Purpose);
    }

    [Fact]
    public async Task Enrollment_and_pre_dispatch_each_read_live_without_a_cached_proof()
    {
        var service = Service(out var http);

        var enrollment = await service.VerifyEnrollmentAsync(LmuAvailabilityTestData.Request());
        var preDispatch = await service.VerifyPreDispatchAsync(LmuAvailabilityTestData.Request());

        Assert.True(enrollment.IsVerified);
        Assert.True(preDispatch.IsVerified);
        Assert.Equal(10, http.Calls.Count);
        Assert.Equal(LmuAvailabilityTestData.RequestId, enrollment.Request.RequestId);
        Assert.Equal(LmuAvailabilityTestData.RequestId, preDispatch.Request.RequestId);
    }

    [Fact]
    public async Task Missing_ownership_field_is_not_verified()
    {
        var responses = LmuAvailabilityTestData.ValidResponses();
        responses[LmuAvailabilityEndpoints.TracksInSeries] = new(200,
            $$"""[{"id":"{{LmuAvailabilityTestData.TrackId}}","eventName":"6 Hours of Monza"}]""");
        var service = Service(out _, responses);

        var snapshot = await service.VerifyEnrollmentAsync(LmuAvailabilityTestData.Request());

        Assert.False(snapshot.IsVerified);
        Assert.Equal(LmuAvailabilityState.Malformed, snapshot.Components[1].State);
        Assert.Null(snapshot.Components[1].ReportedOwned);
        Assert.Contains(snapshot.Components[1].Issues, issue => issue.Code == "MissingOwnedFlag");
        Assert.Equal(LmuAvailabilityState.Verified, snapshot.Components[2].State);
    }

    [Fact]
    public async Task Explicit_false_is_not_owned_and_does_not_erase_the_other_categories()
    {
        var responses = LmuAvailabilityTestData.ValidResponses();
        responses[LmuAvailabilityEndpoints.TracksInSeries] = new(200,
            $$"""[{"id":"{{LmuAvailabilityTestData.TrackId}}","eventName":"6 Hours of Monza","isOwned":false}]""");
        var service = Service(out _, responses);

        var snapshot = await service.VerifyEnrollmentAsync(LmuAvailabilityTestData.Request());

        Assert.False(snapshot.IsVerified);
        Assert.Equal(LmuAvailabilityState.NotOwned, snapshot.Components[1].State);
        Assert.False(snapshot.Components[1].ReportedOwned);
        Assert.Contains(snapshot.Components[1].Issues, issue => issue.Code == "AssetNotOwned");
        Assert.Equal(LmuAvailabilityState.Verified, snapshot.Components[2].State);
    }

    [Fact]
    public async Task Explicit_owned_alias_is_accepted_for_a_season_scoped_track()
    {
        var responses = LmuAvailabilityTestData.ValidResponses();
        responses[LmuAvailabilityEndpoints.TracksInSeries] = new(200,
            $$"""[{"id":"{{LmuAvailabilityTestData.TrackId}}","eventName":"6 Hours of Monza","owned":true}]""");
        var service = Service(out _, responses);

        var snapshot = await service.VerifyEnrollmentAsync(LmuAvailabilityTestData.Request());

        Assert.True(snapshot.IsVerified);
        Assert.True(snapshot.Components[1].ReportedOwned);
    }

    [Fact]
    public async Task Conflicting_owned_and_is_owned_flags_are_malformed()
    {
        var responses = LmuAvailabilityTestData.ValidResponses();
        responses[LmuAvailabilityEndpoints.TracksInSeries] = new(200,
            $$"""[{"id":"{{LmuAvailabilityTestData.TrackId}}","owned":true,"isOwned":false}]""");
        var service = Service(out _, responses);

        var snapshot = await service.VerifyEnrollmentAsync(LmuAvailabilityTestData.Request());

        Assert.False(snapshot.IsVerified);
        Assert.Equal(LmuAvailabilityState.Malformed, snapshot.Components[1].State);
        Assert.Null(snapshot.Components[1].ReportedOwned);
        Assert.Contains(snapshot.Components[1].Issues, issue => issue.Code == "ConflictingOwnedFlags");
    }

    [Fact]
    public async Task Duplicate_exact_ids_are_ambiguous()
    {
        var responses = LmuAvailabilityTestData.ValidResponses();
        responses[LmuAvailabilityEndpoints.TracksInSeries] = new(200,
            $$"""
            [{"id":"{{LmuAvailabilityTestData.TrackId}}","isOwned":true},
             {"id":"{{LmuAvailabilityTestData.TrackId}}","isOwned":true}]
            """);
        var service = Service(out _, responses);

        var snapshot = await service.VerifyEnrollmentAsync(LmuAvailabilityTestData.Request());

        Assert.False(snapshot.IsVerified);
        Assert.Equal(LmuAvailabilityState.Ambiguous, snapshot.Components[1].State);
        Assert.Null(snapshot.Components[1].ReportedOwned);
        Assert.Contains(snapshot.Components[1].Issues, issue => issue.Code == "DuplicateAssetId");
    }

    [Fact]
    public async Task Malformed_array_elements_and_duplicate_properties_are_rejected()
    {
        var responses = LmuAvailabilityTestData.ValidResponses();
        responses[LmuAvailabilityEndpoints.TracksInSeries] = new(200,
            $$"""[{"id":"{{LmuAvailabilityTestData.TrackId}}","isOwned":true}, "not-an-object"]""");
        var elementService = Service(out _, responses);

        var elementSnapshot = await elementService.VerifyEnrollmentAsync(LmuAvailabilityTestData.Request());
        Assert.False(elementSnapshot.IsVerified);
        Assert.Equal(LmuAvailabilityState.Malformed, elementSnapshot.Components[1].State);
        Assert.Contains(elementSnapshot.Components[1].Issues,
            issue => issue.Code == "MalformedArrayElement");

        var duplicateResponses = LmuAvailabilityTestData.ValidResponses();
        duplicateResponses[LmuAvailabilityEndpoints.TracksInSeries] = new(200,
            $$"""[{"id":"{{LmuAvailabilityTestData.TrackId}}","isOwned":true,"isOwned":true}]""");
        var duplicateService = Service(out _, duplicateResponses);

        var duplicateSnapshot = await duplicateService.VerifyEnrollmentAsync(LmuAvailabilityTestData.Request());
        Assert.False(duplicateSnapshot.IsVerified);
        Assert.Equal(LmuAvailabilityState.Malformed, duplicateSnapshot.Components[1].State);
        Assert.Contains(duplicateSnapshot.Components[1].Issues,
            issue => issue.Code == "DuplicateProperty");
    }

    [Fact]
    public async Task Duplicate_unrelated_ids_are_ambiguous_not_silently_ignored()
    {
        var responses = LmuAvailabilityTestData.ValidResponses();
        responses[LmuAvailabilityEndpoints.TracksInSeries] = new(200,
            $$"""
            [{"id":"{{LmuAvailabilityTestData.TrackId}}","isOwned":true},
             {"id":"other-track","isOwned":true},
             {"id":"other-track","isOwned":true}]
            """);
        var service = Service(out _, responses);

        var snapshot = await service.VerifyEnrollmentAsync(LmuAvailabilityTestData.Request());

        Assert.False(snapshot.IsVerified);
        Assert.Equal(LmuAvailabilityState.Ambiguous, snapshot.Components[1].State);
        Assert.Contains(snapshot.Components[1].Issues, issue => issue.Code == "DuplicateAssetId");
    }

    [Fact]
    public async Task Malformed_season_is_not_verified_and_stops_before_assets()
    {
        var responses = LmuAvailabilityTestData.ValidResponses();
        responses[LmuAvailabilityEndpoints.CurrentSeason] = new(200, "\"wec2025");
        var service = Service(out var http, responses);

        var snapshot = await service.VerifyEnrollmentAsync(LmuAvailabilityTestData.Request());

        Assert.False(snapshot.IsVerified);
        Assert.Equal(LmuAvailabilityState.Malformed, snapshot.Components[0].State);
        Assert.Equal(LmuAvailabilityState.NotEvaluated, snapshot.Components[1].State);
        Assert.Equal(LmuAvailabilityState.NotEvaluated, snapshot.Components[2].State);
        Assert.Single(http.Calls);
    }

    [Fact]
    public async Task Season_drift_after_tracks_rejects_before_vehicles()
    {
        var responses = LmuAvailabilityTestData.ValidResponses();
        var http = new ScriptedAvailabilityHttp(responses);
        var seasonReads = 0;
        http.Dynamic = (path, _) => path == LmuAvailabilityEndpoints.CurrentSeason && ++seasonReads == 2
            ? new LmuReadOnlyResponse(200, "\"wec2024\"")
            : responses[path];
        var service = new LmuAvailabilityService(http, () => LmuAvailabilityTestData.Now);

        var snapshot = await service.VerifyEnrollmentAsync(LmuAvailabilityTestData.Request());

        Assert.False(snapshot.IsVerified);
        Assert.Equal(
            [LmuAvailabilityReadRoles.SeasonBeforeTracks, LmuAvailabilityReadRoles.Tracks,
                LmuAvailabilityReadRoles.SeasonBeforeVehicles],
            snapshot.Reads.Select(read => read.Role));
        Assert.Equal(3, http.Calls.Count);
        Assert.Equal(LmuAvailabilityState.Mismatch, snapshot.Components[0].State);
        Assert.Equal(LmuAvailabilityState.Verified, snapshot.Components[1].State);
        Assert.Equal(LmuAvailabilityState.NotEvaluated, snapshot.Components[2].State);
    }

    [Fact]
    public async Task Season_read_failure_after_tracks_rejects_before_vehicles()
    {
        var responses = LmuAvailabilityTestData.ValidResponses();
        var http = new ScriptedAvailabilityHttp(responses);
        var seasonReads = 0;
        http.Dynamic = (path, _) => path == LmuAvailabilityEndpoints.CurrentSeason && ++seasonReads == 2
            ? new LmuReadOnlyResponse(500, "{}")
            : responses[path];
        var service = new LmuAvailabilityService(http, () => LmuAvailabilityTestData.Now);

        var snapshot = await service.VerifyEnrollmentAsync(LmuAvailabilityTestData.Request());

        Assert.False(snapshot.IsVerified);
        Assert.Equal(3, snapshot.Reads.Length);
        Assert.Equal(LmuAvailabilityState.RequestFailed, snapshot.Components[0].State);
        Assert.Equal(LmuAvailabilityState.Verified, snapshot.Components[1].State);
        Assert.Equal(LmuAvailabilityState.NotEvaluated, snapshot.Components[2].State);
    }

    [Fact]
    public async Task Season_drift_after_vehicles_rejects_the_complete_resource()
    {
        var responses = LmuAvailabilityTestData.ValidResponses();
        var http = new ScriptedAvailabilityHttp(responses);
        var seasonReads = 0;
        http.Dynamic = (path, _) => path == LmuAvailabilityEndpoints.CurrentSeason && ++seasonReads == 3
            ? new LmuReadOnlyResponse(200, "\"wec2024\"")
            : responses[path];
        var service = new LmuAvailabilityService(http, () => LmuAvailabilityTestData.Now);

        var snapshot = await service.VerifyEnrollmentAsync(LmuAvailabilityTestData.Request());

        Assert.False(snapshot.IsVerified);
        Assert.Equal(LmuAvailabilityReadRoles.RequiredBracket,
            snapshot.Reads.Select(read => read.Role));
        Assert.Equal(5, snapshot.Reads.Length);
        Assert.Equal(LmuAvailabilityState.Mismatch, snapshot.Components[0].State);
        Assert.Equal(LmuAvailabilityState.Verified, snapshot.Components[1].State);
        Assert.Equal(LmuAvailabilityState.Verified, snapshot.Components[2].State);
    }

    [Fact]
    public async Task Wrong_season_stops_before_asset_reads_and_preserves_unread_categories()
    {
        var responses = LmuAvailabilityTestData.ValidResponses();
        responses[LmuAvailabilityEndpoints.CurrentSeason] = new(200, "\"wec2024\"");
        var service = Service(out var http, responses);

        var snapshot = await service.VerifyEnrollmentAsync(LmuAvailabilityTestData.Request());

        Assert.False(snapshot.IsVerified);
        Assert.Equal(LmuAvailabilityState.Mismatch, snapshot.Components[0].State);
        Assert.Equal("wec2024", snapshot.Components[0].MatchedId);
        Assert.Equal(LmuAvailabilityState.NotEvaluated, snapshot.Components[1].State);
        Assert.Equal(LmuAvailabilityState.NotEvaluated, snapshot.Components[2].State);
        Assert.Equal(LmuAvailabilityTestData.TrackId, snapshot.Components[1].RequestedId);
        Assert.Equal(LmuAvailabilityTestData.CarId, snapshot.Components[2].RequestedId);
        Assert.Single(http.Calls);
    }

    [Fact]
    public async Task Display_name_matches_do_not_resolve_a_different_native_id()
    {
        var responses = LmuAvailabilityTestData.ValidResponses();
        responses[LmuAvailabilityEndpoints.TracksInSeries] = new(200,
            $$"""
            [{"id":"{{LmuAvailabilityTestData.OtherTrackId}}",
              "eventName":"6 Hours of Monza","properTrackName":"Autodromo Nazionale Monza",
              "isOwned":true}]
            """);
        var service = Service(out _, responses);

        var snapshot = await service.VerifyEnrollmentAsync(LmuAvailabilityTestData.Request());

        Assert.False(snapshot.IsVerified);
        Assert.Equal(LmuAvailabilityState.Missing, snapshot.Components[1].State);
        Assert.Contains(snapshot.Components[1].Issues, issue => issue.Code == "AssetMissing");
        Assert.Equal(LmuAvailabilityState.Verified, snapshot.Components[2].State);
    }

    [Fact]
    public async Task Http_status_or_timeout_failures_are_request_failed()
    {
        var responses = LmuAvailabilityTestData.ValidResponses();
        responses[LmuAvailabilityEndpoints.TracksInSeries] = new(500, "{}");
        var service = Service(out _, responses);

        var statusFailure = await service.VerifyEnrollmentAsync(LmuAvailabilityTestData.Request());
        Assert.False(statusFailure.IsVerified);
        Assert.Equal(LmuAvailabilityState.RequestFailed, statusFailure.Components[1].State);
        Assert.Equal(LmuAvailabilityState.Verified, statusFailure.Components[2].State);

        var timeoutResponses = LmuAvailabilityTestData.ValidResponses();
        timeoutResponses[LmuAvailabilityEndpoints.AvailableVehicles] =
            new(0, string.Empty, "The operation timed out.");
        var timeoutService = Service(out _, timeoutResponses);
        var timeoutFailure = await timeoutService.VerifyEnrollmentAsync(LmuAvailabilityTestData.Request());
        Assert.False(timeoutFailure.IsVerified);
        Assert.Equal(LmuAvailabilityState.Verified, timeoutFailure.Components[1].State);
        Assert.Equal(LmuAvailabilityState.RequestFailed, timeoutFailure.Components[2].State);
    }

    [Fact]
    public async Task Malformed_json_preserves_other_category_results()
    {
        var responses = LmuAvailabilityTestData.ValidResponses();
        responses[LmuAvailabilityEndpoints.TracksInSeries] = new(200, "not-json");
        var service = Service(out _, responses);

        var snapshot = await service.VerifyEnrollmentAsync(LmuAvailabilityTestData.Request());

        Assert.False(snapshot.IsVerified);
        Assert.Equal(LmuAvailabilityState.Malformed, snapshot.Components[1].State);
        Assert.Contains(snapshot.Components[1].Issues, issue => issue.Code == "MalformedJson");
        Assert.Equal(LmuAvailabilityState.Verified, snapshot.Components[2].State);
    }

    [Fact]
    public async Task Cancellation_returns_a_not_verified_snapshot_without_a_read()
    {
        var service = Service(out var http);
        using var source = new CancellationTokenSource();
        source.Cancel();

        var snapshot = await service.VerifyEnrollmentAsync(LmuAvailabilityTestData.Request(), source.Token);

        Assert.False(snapshot.IsVerified);
        Assert.Empty(http.Calls);
        Assert.All(snapshot.Components, component => Assert.Equal(LmuAvailabilityState.Cancelled, component.State));
        Assert.Contains(snapshot.Issues, issue => issue.Code == "Cancelled");
    }

    [Fact]
    public async Task Invalid_request_is_not_verified_without_http()
    {
        var service = Service(out var http);
        var request = LmuAvailabilityTestData.Request(track: " ");

        var snapshot = await service.VerifyEnrollmentAsync(request);

        Assert.False(snapshot.IsVerified);
        Assert.Empty(http.Calls);
        Assert.All(snapshot.Components, component => Assert.Equal(LmuAvailabilityState.Missing, component.State));
        Assert.Contains(snapshot.Issues, issue => issue.Code == "InvalidRequest");
    }

    [Fact]
    public async Task A_snapshot_becomes_stale_for_later_enrollment_or_predispatch_use()
    {
        var service = Service(out _);
        var snapshot = await service.VerifyEnrollmentAsync(LmuAvailabilityTestData.Request());

        Assert.True(snapshot.IsFreshAt(LmuAvailabilityTestData.Now.AddMinutes(5), TimeSpan.FromMinutes(5)));
        Assert.False(snapshot.IsFreshAt(LmuAvailabilityTestData.Now.AddMinutes(6), TimeSpan.FromMinutes(5)));
        Assert.False(snapshot.IsUsableAt(LmuAvailabilityTestData.Now.AddMinutes(6), TimeSpan.FromMinutes(5)));
        Assert.False(snapshot.IsFreshAt(LmuAvailabilityTestData.Now.AddSeconds(-1), TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task Snapshot_exposes_no_steam_or_dlc_entitlement_claim()
    {
        var service = Service(out _);

        var snapshot = await service.VerifyEnrollmentAsync(LmuAvailabilityTestData.Request());

        Assert.DoesNotContain("steam", snapshot.Label, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("dlc", snapshot.Label, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3, snapshot.Components.Length);
        Assert.All(snapshot.Components, component =>
            Assert.Contains(component.Component,
                new[] { LmuAvailabilityComponent.Season, LmuAvailabilityComponent.Track, LmuAvailabilityComponent.Car }));
    }

    [Fact]
    public void Snapshot_has_no_public_constructor_or_owned_activation_property()
    {
        var constructors = typeof(LmuAvailabilitySnapshot).GetConstructors(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

        Assert.NotEmpty(constructors);
        Assert.All(constructors, constructor => Assert.True(constructor.IsPrivate));
        Assert.Null(typeof(LmuAvailabilitySnapshot).GetProperty("IsOwned"));
        Assert.Null(typeof(LmuAvailabilityRequest).GetProperty("IsOwned"));
    }
}

internal static class AvailabilityCallExtensions
{
    internal static (string Method, string Path) MethodAndPath(
        this (string Method, string Path, string? Body) call) => (call.Method, call.Path);
}
