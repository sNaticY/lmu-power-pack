using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using LMUPowerPack.App.Diagnostics;
using LMUPowerPack.App.Updates;
using LMUPowerPack.Domain;
using LMUPowerPack.Persistence;
using LMUPowerPack.Lmu;
using LMUPowerPack.Lmu.Availability;
using LMUPowerPack.Lmu.Practice;
using LMUPowerPack.Lmu.OfficialUi;
using LMUPowerPack.Lmu.NativeContext;
using LMUPowerPack.App.Ui;
using LMUPowerPack.App.Ui.Career;
using LMUPowerPack.App.Ui.Official;
using LMUPowerPack.App.Ui.Practice;
using LMUPowerPack.Settlement;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;
using Photino.Blazor;
using LMUPowerPack.Telemetry;
using LMUPowerPack.Ui;

namespace LMUPowerPack.App
{
    internal class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--collect-grid-previews")
            {
                Environment.ExitCode = LmuGridPreviewCollector.RunAsync(args).GetAwaiter().GetResult();
                return;
            }
#if !DEBUG
            // Inno Setup waits for the player to close PowerPack before replacing its files.
            using var installerGuard = new Mutex(false, "LMUPowerPack.App.Running");
#endif
            PhotinoBlazorApp? app = null;
            ILogger? startupLogger = null;
            ErrorReportingService? errorReporting = null;
            var shutdownGate = new object();
            Task? shutdownTask = null;

            Task ShutdownOnce()
            {
                lock (shutdownGate)
                {
                    return shutdownTask ??= app is null
                        ? Task.CompletedTask
                        : ShutdownApplicationAsync(app.Services, startupLogger);
                }
            }

            try
            {
            if (!IsolatedSmokeRuntime.TryCreate(args, out var smoke, out var smokeError))
            {
                Console.Error.WriteLine(smokeError);
                Environment.ExitCode = 2;
                return;
            }
            smoke?.Prepare();
            var reportingTest = args.Contains("--error-reporting-test");
            if (reportingTest && smoke is null)
                throw new ArgumentException("--error-reporting-test requires --offline-smoke-root.");

            var appBuilder = PhotinoBlazorAppBuilder.CreateDefault(
                IsolatedSmokeRuntime.WithoutSmokeArguments(args).Where(a => a != "--error-reporting-test").ToArray());

            // Development/integration sandbox: an explicit environment switch keeps every fixture
            // file under official-dev and never touches the production official store, real saves
            // or a real game process. Production reads authored careers.json; exact machine mapping
            // and real evidence remain required.
            OfficialFixtureRuntime? fixture = null;
            if (OfficialFixtureRuntime.IsEnabled)
            {
                var fixtureDirectory = smoke?.FixtureDirectory ?? System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "LMUPowerPack", "official-dev");
                fixture = new OfficialFixtureRuntime(fixtureDirectory);
                fixture.EnsureScaffolding();
            }

            var settingsStore = new LmuSettingsStore(smoke?.SettingsDirectory ?? fixture?.RuntimeDirectory);
            var logDirectory = Path.Combine(settingsStore.DirectoryPath, "logs");
            var localLogs = new LocalLogFileProvider(logDirectory);
            var preferences = new UiPreferencesStore(smoke?.SettingsDirectory ?? fixture?.RuntimeDirectory);
#if DEBUG
            const string defaultReportingEnvironment = "development";
#else
            const string defaultReportingEnvironment = "production";
#endif
            errorReporting = new ErrorReportingService(preferences, localLogs.CreateLogger("ErrorReporting"),
                smoke is not null || fixture is not null ? "test" : defaultReportingEnvironment,
                allowNetwork: smoke is null || reportingTest);
            appBuilder.Services.AddSingleton(errorReporting);
            if (fixture is not null)
            {
                // The fixture install directory is the frozen results root source for the coordinator.
                settingsStore.SaveAsync(LmuSettings.Default(LmuSettingsStore.CurrentSchemaVersion) with
                {
                    InstallDirectory = fixture.InstallDirectory
                }).GetAwaiter().GetResult();
            }

            var runStore = new LmuRunStore(smoke?.RunDirectory ?? fixture?.RuntimeDirectory);
            var evidenceStore = new LmuEvidenceStore(smoke?.EvidenceDirectory ?? fixture?.RuntimeDirectory);
            var officialStore = new OfficialCareerStore(smoke?.OfficialDirectory ?? fixture?.CareerDirectory);
            // Only a live-operation lease is shared; Practice has no persistent domain.
            var operationLockPath = Path.Combine(runStore.DirectoryPath, "lmu-operation.lock");
            var contentRoot = smoke?.OfficialDirectory ?? fixture?.RuntimeDirectory;
            var dispatchProfile = new FileDispatchProfileSource().Current;
            var trackInstalls = TrackInstallCatalog.Load();
            var careerContent = new CareerContentStore(
                contentRoot is null ? null : Path.Combine(contentRoot, "content", "careers.json"),
                contentRoot is null, dispatchProfile, trackInstalls);
            var placementContent = PlacementContent.Load();
            appBuilder.Services.AddSingleton(careerContent);
            appBuilder.Services.AddSingleton(placementContent);
            IOfficialContentSource officialContent = fixture is null || smoke is not null
                ? careerContent
                : new IntegrationFixtureContentSource(SyntheticFixture.BuildCatalog());
            IOfficialFixtureActions officialFixture = fixture is null || smoke is not null
                ? new UnavailableOfficialFixtureActions()
                : fixture;

            // Bare AddLogging() only registered the pipeline without a sink. Keep the local file
            // log next to the settings root so background failures are observable; the isolated
            // smoke runtime substitutes its own settings directory, so smoke logs stay isolated.
            appBuilder.Services
                .AddLogging(logging =>
                {
                    logging.SetMinimumLevel(LogLevel.Information);
                    logging.AddProvider(localLogs);
                });
            appBuilder.Services.AddSingleton(new DraftCareerStore(smoke?.DraftDirectory));
            appBuilder.Services.AddSingleton<IGt3OwnershipProvider, SyntheticOfflineGt3OwnershipProvider>();
            appBuilder.Services.AddSingleton<Gt3SelectionService>();
            appBuilder.Services.AddSingleton(new Gt3SelectionStore(smoke?.Gt3SelectionDirectory));
            appBuilder.Services.AddSingleton<ITrackOwnershipProvider, UnverifiedOfflineTrackOwnershipProvider>();
            appBuilder.Services.AddSingleton(settingsStore);
            appBuilder.Services.AddSingleton<SupportService>();
            appBuilder.Services.AddSingleton<SentryFeedbackSender>();
            appBuilder.Services.AddSingleton(runStore);
            appBuilder.Services.AddSingleton(evidenceStore);
            appBuilder.Services.AddSingleton(new PracticeResultStore(smoke?.SettingsDirectory ?? fixture?.RuntimeDirectory));
            appBuilder.Services.AddSingleton(smoke is null
                ? LmuRestClient.CreateDefault()
                : smoke.CreateBlockingRestClient());
            appBuilder.Services.AddSingleton<LmuCatalogService>();
            if (smoke is null && fixture is null)
            {
                appBuilder.Services.AddSingleton(sp => new LmuGameContextBridge(
                    () => sp.GetRequiredService<LmuSettingsStore>().CurrentInstallDirectory));
                appBuilder.Services.AddSingleton(sp => new LmuRestLoadingHandoff(
                    sp.GetRequiredService<LmuRestClient>(), sp.GetRequiredService<LmuGameContextBridge>(),
                    () => sp.GetRequiredService<LmuSettingsStore>().CurrentInstallDirectory));
                appBuilder.Services.AddSingleton<ILmuOfficialUiHandoff>(sp => sp.GetRequiredService<LmuRestLoadingHandoff>());
            }
            appBuilder.Services.AddSingleton(_ => new LmuGridPreviewCatalog());
            appBuilder.Services.AddSingleton<LMUPowerPack.Artwork.LmuArtworkService>();
            if (smoke is not null)
            {
                appBuilder.Services.AddSingleton<ILmuGameLauncher>(smoke.CreateBlockingLauncher());
                appBuilder.Services.AddSingleton<ILmuBridge>(smoke.CreateBlockingBridge());
            }
            else
            {
                appBuilder.Services.AddSingleton<ILmuGameLauncher>(fixture is null
                    ? new LmuGameLauncher()
                    : new OfficialFixtureRuntime.Launcher());
                appBuilder.Services.AddSingleton<ILmuBridge>(sp => (ILmuBridge?)fixture ?? new LmuSimulatorBridge(
                    sp.GetRequiredService<LmuRestClient>(),
                    () => sp.GetRequiredService<LmuSettingsStore>().CurrentInstallDirectory,
                    sp.GetService<LmuRestLoadingHandoff>()));
            }
            appBuilder.Services.AddSingleton(sp => new LmuAutomationCoordinator(
                sp.GetRequiredService<ILmuBridge>(),
                sp.GetRequiredService<ILmuGameLauncher>(),
                sp.GetRequiredService<LmuSettingsStore>(),
                sp.GetRequiredService<LmuRunStore>(),
                sp.GetRequiredService<LmuEvidenceStore>(),
                startupTimeout: null,
                operationLockPath: operationLockPath,
                operationGuard: null,
                operationLeaseTimeout: null,
                manualResultChecks: smoke is null && fixture is null));
            appBuilder.Services.AddSingleton<ILmuUiOperations, CoordinatorLmuUiOperations>();
            appBuilder.Services.AddSingleton<LmuUiOperationController>();
            appBuilder.Services.AddSingleton<LmuCatalogSessionState>();
            appBuilder.Services.AddSingleton<LmuConnectionGate>();
            var careerCapabilities = smoke is null && fixture is null
                ? CareerCapabilities.Production
                : CareerCapabilities.Current;
            appBuilder.Services.AddOfficialSettlementServices(officialStore, officialContent, officialFixture,
                smoke is null ? null : Path.Combine(smoke.OfficialDirectory, "dispatch-profile.json"),
                careerCapabilities);
            appBuilder.Services.AddSingleton(new TelemetryRecordingStore(smoke?.SettingsDirectory ?? fixture?.RuntimeDirectory));
            appBuilder.Services.AddSingleton<ITelemetryGoalProofReader, TelemetryGoalProofReader>();
            appBuilder.Services.AddSingleton<TelemetryCaptureService>();
            appBuilder.Services.AddSingleton(new HudPreferencesStore(smoke?.SettingsDirectory ?? fixture?.RuntimeDirectory));
            appBuilder.Services.AddSingleton(preferences);
            appBuilder.Services.AddSingleton(sp => new ReleaseUpdateService(settingsStore.DirectoryPath,
                networkAllowed: smoke is null && fixture is null, sp.GetRequiredService<ILogger<ReleaseUpdateService>>()));
            appBuilder.Services.AddSingleton<UiText>();
            appBuilder.Services.AddSingleton<TelemetryHud>();

            // Practice uses only the one-shot method of its own coordinator instance. It is not
            // registered as LmuAutomationCoordinator (official services must keep the formal one).
            // The coordinator has no IDisposable contract; PracticeSessionService owns the operation
            // lifetime and Program disposes this shared Practice service at shutdown.
            LmuAutomationCoordinator? practiceCoordinator = null;
            appBuilder.Services.AddSingleton(sp =>
            {
                practiceCoordinator ??= new LmuAutomationCoordinator(
                    sp.GetRequiredService<ILmuBridge>(),
                    sp.GetRequiredService<ILmuGameLauncher>(),
                    sp.GetRequiredService<LmuSettingsStore>(),
                    runStore,
                    evidenceStore,
                    startupTimeout: null,
                    operationLockPath: operationLockPath,
                    operationGuard: ct => PracticeSessionGuards.CheckFormalActiveAsync(
                        runStore, officialStore, ct, sp.GetRequiredService<ILmuReadOnlyHttp>()),
                    operationLeaseTimeout: null,
                    manualResultChecks: smoke is null && fixture is null);
                return new PracticeSessionService(
                    sp.GetRequiredService<IDispatchProfileSource>(),
                    sp.GetRequiredService<ILmuAvailabilityVerifier>(),
                    practiceCoordinator,
                    careerCapabilities,
                    formalActivityGuard: ct => PracticeSessionGuards.CheckFormalActiveAsync(
                        runStore, officialStore, ct, sp.GetRequiredService<ILmuReadOnlyHttp>()));
            });
            appBuilder.Services.AddSingleton<CareerResumeGateway>();
            appBuilder.Services.AddSingleton<LMUPowerPack.App.Ui.Career.CareerProfileDeletionService>();
            appBuilder.Services.AddSingleton(sp =>
            {
                var coordinator = new LmuAutomationCoordinator(
                    sp.GetRequiredService<ILmuBridge>(), sp.GetRequiredService<ILmuGameLauncher>(),
                    sp.GetRequiredService<LmuSettingsStore>(), runStore, evidenceStore,
                    startupTimeout: null, operationLockPath: operationLockPath,
                    operationGuard: ct => PracticeSessionGuards.CheckFormalActiveAsync(
                        runStore, officialStore, ct, sp.GetRequiredService<ILmuReadOnlyHttp>()),
                    operationLeaseTimeout: null,
                    manualResultChecks: smoke is null && fixture is null);
                var session = new PracticeSessionService(sp.GetRequiredService<IDispatchProfileSource>(),
                    sp.GetRequiredService<ILmuAvailabilityVerifier>(),
                    coordinator, careerCapabilities,
                    formalActivityGuard: ct => PracticeSessionGuards.CheckFormalActiveAsync(
                        runStore, officialStore, ct, sp.GetRequiredService<ILmuReadOnlyHttp>()),
                    sessionKind: LMUPowerPack.Domain.SessionKind.Qualifying);
                // This Practice instance belongs only to Placement. Placement disposes it itself;
                // it must never release the shared Practice service used by the map entry.
                return new LMUPowerPack.App.Ui.Career.PlacementSessionService(session,
                    sp.GetRequiredService<OfficialCareerCoordinator>(), sp.GetRequiredService<PlacementContent>(),
                    sp.GetRequiredService<IDispatchProfileSource>(),
                    Path.Combine(officialStore.DirectoryPath, "placement-baselines.json"));
            });

            // Register the root component and its DOM selector.
            appBuilder.RootComponents.Add<AppHost>("app");

            var currentApp = appBuilder.Build();
            app = currentApp;
            startupLogger = currentApp.Services.GetRequiredService<ILoggerFactory>().CreateLogger("LMUPowerPack.App");
            startupLogger.LogInformation("Application started. Local logs: {LogDirectory}", logDirectory);

            // Customize the main window.
            currentApp.MainWindow
                .SetLogVerbosity(0)
                .SetTitle(reportingTest ? "LMU Power Pack · Error reporting test" : "LMU Power Pack")
                .SetIconFile(Path.Combine(AppContext.BaseDirectory, "wwwroot", "assets", "app-icon", "app.ico"))
                .SetSize(1440, 900)
                .SetMinSize(1280, 720);

            AppDomain.CurrentDomain.UnhandledException += (sender, error) =>
            {
                startupLogger.LogCritical(error.ExceptionObject as Exception,
                    "Unhandled application exception: {ExceptionObject}", error.ExceptionObject);
                currentApp.MainWindow.ShowMessage("Fatal exception", error.ExceptionObject.ToString());
            };

            // Last-resort exit safety net: a terminated process may skip the normal finally path.
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try
                {
                    if (!ShutdownOnce().Wait(TimeSpan.FromSeconds(10)))
                        startupLogger.LogWarning("Application shutdown did not finish within the exit safety window.");
                }
                catch (Exception exception)
                {
                    startupLogger.LogError(exception, "Emergency application shutdown failed.");
                }
            };

            // Photino's NetClosingDelegate returns true to cancel the native close and false to
            // allow it. Returning true keeps the UI message pump alive while managed background
            // work stops; ShutdownThenCloseAsync calls Close() again after shutdown completes.
            var windowShutdownRequested = 0;
            var windowCloseAllowed = 0;
            Task? windowCloseTask = null;

            async Task ShutdownThenCloseAsync()
            {
                try
                {
                    await ShutdownOnce().ConfigureAwait(false);
                    startupLogger.LogInformation("Application shutdown finished; closing the main window.");
                }
                catch (Exception exception)
                {
                    startupLogger.LogError(exception, "Application shutdown failed; closing the main window anyway.");
                }
                finally
                {
                    Volatile.Write(ref windowCloseAllowed, 1);
                    try
                    {
                        // Close() marshals to the still-running native message pump. Run it off the
                        // closing callback thread so the WindowClosing handler has already returned.
                        await Task.Run(() => currentApp.MainWindow.Close()).ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        Environment.ExitCode = 1;
                        startupLogger.LogError(exception, "The main window could not be closed after shutdown.");
                    }
                }
            }

            currentApp.MainWindow.WindowClosing += (_, _) =>
            {
                if (!ShouldCancelNativeClose(Volatile.Read(ref windowCloseAllowed))) return false;
                if (Interlocked.Exchange(ref windowShutdownRequested, 1) == 0)
                {
                    startupLogger.LogInformation(
                        "Main window close requested; waiting for managed shutdown before closing.");
                    // The callback returns bool, so it cannot await. ShutdownThenCloseAsync observes
                    // and logs its own failures; the window stays open until shutdown finishes.
                    windowCloseTask = ShutdownThenCloseAsync();
                }
                return true;
            };

            // Isolated fixture/smoke hosts must never connect to real shared memory.
            var telemetry = currentApp.Services.GetRequiredService<TelemetryCaptureService>();
            var hud = currentApp.Services.GetRequiredService<TelemetryHud>();
            if (smoke is null && fixture is null) { telemetry.Start(); hud.Start(); }
            currentApp.Run();
            }
            catch (Exception exception)
            {
                Environment.ExitCode = 1;
                errorReporting?.Capture(ErrorReportCode.HostStartupFailed, exception);
                try { startupLogger?.LogCritical(exception, "Application startup or run failed."); }
                catch { }
                Console.Error.WriteLine(exception);
            }
            finally
            {
                try { ShutdownOnce().GetAwaiter().GetResult(); }
                catch (Exception exception)
                {
                    try { startupLogger?.LogError(exception, "Application shutdown failed."); }
                    catch { }
                    Console.Error.WriteLine("Application shutdown failed: " + exception);
                }
                errorReporting?.Dispose();
            }
        }

        /// <summary>
        /// Stops the app-level services owned by DI in a deliberate order. Each step is isolated so a
        /// failed stop cannot skip later releases; the window/renderer itself remains owned by Photino.
        /// </summary>
        private static async Task ShutdownApplicationAsync(IServiceProvider services, ILogger? logger)
        {
            logger?.LogInformation("Application shutdown begin.");
            var failures = 0;
            try
            {
                if (!await StopStepAsync("LMU UI operation controller",
                        () => services.GetRequiredService<LmuUiOperationController>().ShutdownAsync(), logger))
                    failures++;
                if (!await StopStepAsync("Official session controller",
                        () => services.GetRequiredService<OfficialSessionController>().ShutdownAsync(), logger))
                    failures++;
                if (!await StopStepAsync("Career session controller",
                        async () => await services.GetRequiredService<CareerSessionController>().DisposeAsync().ConfigureAwait(false),
                        logger))
                    failures++;
                if (!await StopStepAsync("Practice session",
                        async () => await services.GetRequiredService<PracticeSessionService>().DisposeAsync().ConfigureAwait(false),
                        logger))
                    failures++;
                if (!await StopStepAsync("Placement session",
                        async () => await services.GetRequiredService<PlacementSessionService>().DisposeAsync().ConfigureAwait(false),
                        logger))
                    failures++;
                if (!await StopStepAsync("Telemetry HUD", () =>
                    {
                        var hud = services.GetRequiredService<TelemetryHud>();
                        hud.Dispose();
                        // Dispose records a failed handshake without throwing; do not report success.
                        if (hud.Error is { Length: > 0 } hudError)
                            throw new InvalidOperationException("Telemetry HUD did not stop cleanly: " + hudError);
                        return Task.CompletedTask;
                    }, logger))
                    failures++;
                if (!await StopStepAsync("Telemetry capture",
                        async () => await services.GetRequiredService<TelemetryCaptureService>().DisposeAsync().ConfigureAwait(false),
                        logger))
                    failures++;
            }
            catch (Exception exception)
            {
                failures++;
                logger?.LogError(exception, "Application shutdown ended unexpectedly.");
            }
            finally
            {
                if (failures == 0)
                    logger?.LogInformation("Application shutdown end: succeeded.");
                else
                    logger?.LogWarning("Application shutdown end: completed with {FailedStepCount} failed step(s).",
                        failures);
            }
        }

        private static async Task<bool> StopStepAsync(string step, Func<Task> stop, ILogger? logger)
        {
            try
            {
                await stop().ConfigureAwait(false);
                logger?.LogInformation("Application shutdown step {Step} completed.", step);
                return true;
            }
            catch (Exception exception)
            {
                if (logger is not null) logger.LogError(exception, "Application shutdown step {Step} failed; continuing.", step);
                else Console.Error.WriteLine($"Shutdown step '{step}' failed: {exception}");
                return false;
            }
        }

        /// <summary>
        /// Photino's NetClosingDelegate uses true to cancel and false to allow the native close.
        /// </summary>
        internal static bool ShouldCancelNativeClose(int closeAllowed) => closeAllowed == 0;
    }
}
