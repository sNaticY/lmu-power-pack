#nullable enable
using Microsoft.Extensions.DependencyInjection;
using LMUPowerPack.Lmu;
using LMUPowerPack.Lmu.Availability;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.Settlement.Finality;
using LMUPowerPack.Lmu.Lifecycle;
using LMUPowerPack.Telemetry;
using LMUPowerPack.App.Ui.Career;

namespace LMUPowerPack.App.Ui.Official;

/// <summary>
/// One registration point for the official slice so the production host and the composition test
/// resolve exactly the same services. No official service is registered implicitly elsewhere.
/// </summary>
public static class OfficialServiceRegistration
{
    public static IServiceCollection AddOfficialSettlementServices(this IServiceCollection services,
        OfficialCareerStore store, IOfficialContentSource content, IOfficialFixtureActions fixture,
        string? dispatchProfilePath = null, CareerCapabilities? capabilities = null)
    {
        services.AddSingleton(store);
        services.AddSingleton(content);
        services.AddSingleton(fixture);
        services.AddSingleton(content.Resolve().Catalog);
        services.AddSingleton<OfficialEntryService>();
        services.AddSingleton<OfficialRunService>();
        services.AddSingleton<OfficialReviewService>();
        services.AddSingleton<OfficialFinalityService>();
        services.AddSingleton<OfficialQualifyingEndService>();
        // Explicit factory: the optional telemetry reader must be resolved here, not left null by
        // convention. When absent (isolated tests) the service still settles with Unknown telemetry.
        services.AddSingleton(sp => new OfficialSettlementService(
            sp.GetRequiredService<OfficialCareerStore>(),
            sp.GetRequiredService<LmuEvidenceStore>(),
            telemetryProof: sp.GetService<ITelemetryGoalProofReader>()));
        services.AddSingleton<IDispatchProfileSource>(_ => new FileDispatchProfileSource(dispatchProfilePath));
        services.AddSingleton<ILmuSessionLifecycleObserver>(sp =>
            sp.GetRequiredService<IDispatchProfileSource>().Current is { LifecycleTokens.Count: 2 } profile
                ? new NavigationStateSessionLifecycleObserver(sp.GetRequiredService<LmuRestClient>(), profile.LifecycleTokens)
                : new UnsupportedSessionLifecycleObserver());
        services.AddSingleton<ILmuReadOnlyHttp>(sp =>
            new LmuReadOnlyRest(sp.GetRequiredService<LmuRestClient>()));
        services.AddSingleton<ILmuAttemptActivity, LmuAttemptActivityObserver>();
        services.AddSingleton<ILmuAvailabilityVerifier>(sp =>
            new LmuAvailabilityService(sp.GetRequiredService<ILmuReadOnlyHttp>()));
        services.AddSingleton(sp => new OfficialCareerCoordinator(
            sp.GetRequiredService<OfficialCareerStore>(),
            sp.GetRequiredService<IOfficialContentSource>(),
            sp.GetRequiredService<ILmuAvailabilityVerifier>(),
            sp.GetRequiredService<OfficialRunService>(),
            sp.GetRequiredService<OfficialQualifyingEndService>(),
            capabilities ?? CareerCapabilities.Current,
            profile: sp.GetRequiredService<IDispatchProfileSource>(),
            lifecycleObserver: sp.GetRequiredService<ILmuSessionLifecycleObserver>(),
            finality: sp.GetRequiredService<OfficialFinalityService>(),
            settlement: sp.GetRequiredService<OfficialSettlementService>(),
            activity: sp.GetRequiredService<ILmuAttemptActivity>()));
        services.AddSingleton<CareerWeekendOperations>();
        services.AddSingleton<CareerSessionController>();
        services.AddSingleton<IOfficialUiOperations, OfficialUiOperations>();
        services.AddSingleton<OfficialSessionController>();
        services.AddSingleton(sp => new OfficialSaveLoadService(
            sp.GetRequiredService<OfficialCareerStore>(), sp.GetRequiredService<OfficialRunService>(),
            sp.GetRequiredService<LmuAutomationCoordinator>(), sp.GetRequiredService<LmuRestClient>(),
            sp.GetRequiredService<ILmuAvailabilityVerifier>(),
            capabilities ?? CareerCapabilities.Current,
            sp.GetService<LMUPowerPack.Lmu.OfficialUi.ILmuOfficialUiHandoff>()));
        return services;
    }
}
