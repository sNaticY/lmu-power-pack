using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using LMUPowerPack.Lmu;
using LMUPowerPack.Lmu.NativeContext;
using LMUPowerPack.Persistence;

// Real production adapters, not fakes. No career mutation, result observer or driving action.
// "weekend" is an explicit diagnostic load, not an official attempt or a settled result.
if (args.Length < 3 || args[0] is not ("inspect" or "weekend"))
    throw new ArgumentException("inspect|weekend <install-directory> <absolute-result-file> [absolute-native-manifest]");
var install = Path.GetFullPath(args[1]);
var output = Path.GetFullPath(args[2]);
var context = new LmuGameContextBridge(() => install, args.Length > 3 ? args[3] : null);
var result = new JsonObject { ["startedUtc"] = DateTime.UtcNow, ["mode"] = args[0],
    ["scope"] = "diagnostic only; no official attempt mutation/settlement or driving" };
Directory.CreateDirectory(Path.GetDirectoryName(output)!);
void Persist()
{
    using var file = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.Read);
    JsonSerializer.Serialize(file, result, new JsonSerializerOptions { WriteIndented = true });
    file.Flush(true);
}
try
{
    if (args[0] == "inspect")
    {
        var receipt = await context.ExecuteAsync(LmuContextCommand.Inspect, Guid.Empty);
        result["receipt"] = JsonSerializer.SerializeToNode(receipt);
    }
    else
    {
        // Reuse the same cross-process operation lease as the real App. Do not touch its run.
        var store = new LmuRunStore();
        using var lease = new FileStream(Path.Combine(store.DirectoryPath, "lmu-operation.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var run = await store.LoadAsync() ?? throw new InvalidOperationException("No real previously reviewed configuration is available.");
        if (run.IsActive) throw new InvalidOperationException("A formal App run is active; diagnostic loading must not replace it.");
        var originalRunHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(store.FilePath)));
        var protectedSaves = Directory.EnumerateFiles(Path.Combine(install, "UserData", "Saves"), "*.json", SearchOption.AllDirectories)
            .ToDictionary(path => path, path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
        result["protectedSaves"] = JsonSerializer.SerializeToNode(protectedSaves);
        result["sourceRunId"] = run.RunId;
        var source = run.Request;
        var request = new LmuWeekendSetupRequest(source.Season, source.TrackAssetId, source.CarAssetId,
            source.CarClass, source.GridClasses, source.ParticipantCount, source.AiDifficulty,
            source.Sessions.Select(s => new LmuWeekendSession(s.Kind, [new(LmuSkyCover.Clear, 0)],
                new(LmuTrackRubber.Natural, LmuStandingWater.Dry), s.Length)).ToArray(), source.WearMultiplier, source.GridMode);
        result["request"] = JsonSerializer.SerializeToNode(request);
        result["diagnosticConditions"] = "clear/dry, natural rubber, default track time; source asset IDs/AI/session lengths retained";
        var rest = LmuRestClient.CreateDefault();
        var handoff = new LmuRestLoadingHandoff(rest, context, () => install);
        var bridge = new LmuSimulatorBridge(rest, () => install, handoff);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var report = await bridge.SetUpWeekendAsync(request, timeout.Token, (id, _) =>
        {
            result["generatedNativeId"] = id;
            result["identityPersistedBeforeLoadUtc"] = DateTime.UtcNow;
            Persist(); // Real disk flush happens before the production adapter can loadGame.
            return Task.CompletedTask;
        });
        result["report"] = JsonSerializer.SerializeToNode(report);
        result["sourceRunUnchanged"] = originalRunHash == Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(store.FilePath)));
        result["existingSavesUnchanged"] = protectedSaves.All(pair => File.Exists(pair.Key)
            && pair.Value == Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(pair.Key))));
        if (result["sourceRunUnchanged"]?.GetValue<bool>() != true || result["existingSavesUnchanged"]?.GetValue<bool>() != true)
            throw new InvalidOperationException("A protected source changed during the diagnostic run. No automatic restoration/overwrite was attempted.");
        if (!report.Ok) throw new InvalidOperationException("Production setup/load did not prove the monitor; inspect the recorded steps.");
    }
    result["passed"] = true;
}
catch (Exception error)
{
    result["error"] = error.ToString();
    Environment.ExitCode = 1;
}
finally
{
    result["completedUtc"] = DateTime.UtcNow;
    Persist();
    Console.WriteLine(new JsonObject { ["passed"] = result["passed"]?.DeepClone() ?? false,
        ["nativeId"] = result["generatedNativeId"]?.DeepClone(), ["result"] = output }.ToJsonString());
}
