using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace LMUPowerPack.Lmu.NativeContext;

public enum LmuContextCommand : ushort { Inspect = 1, Prepare = 2, Restore = 3, Commit = 4, GoHome = 5 }
public sealed class LmuGameContextNotReadyException(string message) : InvalidOperationException(message);
public sealed record LmuGameContextReceipt(int ProcessId, DateTime ProcessStartedUtc,
    uint UiThread, string BridgeSha256, JsonObject Context);
public interface ILmuGameContextBridge
{
    Task<LmuGameContextReceipt> ExecuteAsync(LmuContextCommand command, Guid owner,
        JsonObject? details = null, CancellationToken ct = default);
}

/// <summary>Fixed, build-pinned in-process context commands. Never loads a race or drives.
/// The remote DLL is retained until game exit; all arguments are copied before queuing UI work.</summary>
public sealed class LmuGameContextBridge(Func<string> installDirectory, string? manifestPath = null) : ILmuGameContextBridge
{
    private const string GameSha = "66942337813b301b87d12edfa330f33354a2a4b8cd9b048885cbf77eb6f940cf";
    private const string CohtmlSha = "da80864570b8f945b059c0ec2eb166ec8efde802a307f42cee74854af5e32491";
    private const string UiSha = "a97952c20341b2c7e1399540bb51ff9ca3abbdbfcec701b8217957d1520bf1b8";
    private readonly SemaphoreSlim _serial = new(1, 1);
    private static readonly LmuRestClient Native = LmuRestClient.CreateDefault();

    public async Task<LmuGameContextReceipt> ExecuteAsync(LmuContextCommand command, Guid owner,
        JsonObject? details = null, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows() || IntPtr.Size != 8) throw new PlatformNotSupportedException("LMU context requires Windows x64.");
        if (!Enum.IsDefined(command)) throw new ArgumentOutOfRangeException(nameof(command));
        ct.ThrowIfCancellationRequested();
        if (command != LmuContextCommand.Inspect)
        {
            var navigation = await Native.GetAsync("/navigation/state", ct).ConfigureAwait(false);
            var state = navigation.Json();
            if (!navigation.IsSuccess || state?["state"]?["navigationState"]?.GetValue<string>() != "NAV_MAIN_MENU"
                || state?["state"]?["gameState"]?.GetValue<string>() != "GSTATE_SETUP"
                || state?["loadingStatus"]?["loading"]?.GetValue<bool>() != false)
                throw new InvalidOperationException("Context mutation requires LMU's confirmed idle main menu.");
        }
        await _serial.WaitAsync(ct).ConfigureAwait(false);
        try { return await ExecuteUnderLockAsync(command, owner, details, ct).ConfigureAwait(false); }
        finally { _serial.Release(); }
    }

    private async Task<LmuGameContextReceipt> ExecuteUnderLockAsync(LmuContextCommand command, Guid owner,
        JsonObject? details, CancellationToken ct)
    {
        var manifestFile = Path.GetFullPath(manifestPath ?? Path.Combine(AppContext.BaseDirectory, "native", "latest.json"));
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(manifestFile, ct).ConfigureAwait(false))!;
        if (manifest["schema"]?.GetValue<string>() != "lmu.context.bridge.v2") throw new InvalidOperationException("Unsupported context bridge protocol.");
        var filename = manifest["filename"]?.GetValue<string>() ?? Path.GetFileName(manifest["path"]!.GetValue<string>());
        if (Path.GetFileName(filename) != filename) throw new InvalidOperationException("Bridge filename must be local to its manifest.");
        var packagedDll = Path.Combine(Path.GetDirectoryName(manifestFile)!, filename);
        var digest = manifest["sha256"]!.GetValue<string>();
        CheckHash(packagedDll, digest);
        if (digest.Length != 64 || !digest.All(Uri.IsHexDigit)) throw new InvalidOperationException("Invalid bridge digest.");
        // The game retains this module. Never lock a build/publish output or overwrite an
        // already-mapped DLL during the next App build. Each content hash has an immutable cache.
        var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LMUPowerPack", "native-context", digest.ToLowerInvariant());
        Directory.CreateDirectory(cache);
        var dll = Path.Combine(cache, filename);
        if (!File.Exists(dll))
        {
            try { File.Copy(packagedDll, dll, false); }
            catch (IOException) when (File.Exists(dll)) { /* Another instance may have published it. */ }
        }
        CheckHash(dll, digest);
        var game = Path.GetFullPath(Path.Combine(installDirectory(), "Le Mans Ultimate.exe"));
        var cohtml = Path.Combine(Path.GetDirectoryName(game)!, "cohtml.WindowsDesktop.dll");
        CheckGameFiles(Path.GetDirectoryName(game)!);
        var candidates = Process.GetProcessesByName("Le Mans Ultimate");
        try
        {
            if (candidates.Length != 1)
                throw new InvalidOperationException("One exact LMU process is required for context initialization.");
            var process = candidates[0];
            if (LmuProcessProtection.BlockReason(process) is { } blocked)
                throw new InvalidOperationException(blocked);
            if (!string.Equals(process.MainModule?.FileName, game, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("One exact LMU process is required for context initialization.");
            var started = process.StartTime.ToUniversalTime();
            using var remote = new Remote(process.Id);
            var modules = remote.Modules();
            var gameBase = modules.Single(m => string.Equals(m.Path, game, StringComparison.OrdinalIgnoreCase)).Base;
            var cohtmlModule = modules.SingleOrDefault(m => string.Equals(m.Path, cohtml, StringComparison.OrdinalIgnoreCase));
            if (cohtmlModule is null) throw new LmuGameContextNotReadyException("Coherent has not loaded yet.");
            var cohtmlBase = cohtmlModule.Base;
            var manager = remote.Word(gameBase + 0x3b7b1f8);
            if (manager == 0) throw new LmuGameContextNotReadyException("Coherent manager is not initialized yet.");
            var view = remote.Word(manager + 0x1b0);
            if (view == 0) throw new LmuGameContextNotReadyException("Main View has not been created yet.");
            var original = remote.Word(view);
            var thread = remote.UInt(manager + 0x28);
            if (original != cohtmlBase + 0x5f56d0) throw new InvalidOperationException("Unknown or busy Coherent View; no hook was installed.");

            // Loading the trusted bridge locally only obtains export RVAs. DllMain is inert.
            // It is never invoked as a game bridge in the App process.
            var local = NativeLibrary.Load(dll);
            try
            {
                long Rva(string name) => NativeLibrary.GetExport(local, name).ToInt64() - local.ToInt64();
                var existing = modules.SingleOrDefault(m => string.Equals(m.Path, dll, StringComparison.OrdinalIgnoreCase));
                var module = existing?.Base ?? 0;
                if (module == 0)
                {
                    var load = GetProcAddress(GetModuleHandleW("kernel32.dll"), "LoadLibraryW");
                    if (load == 0 || !GetModuleHandleExW(0x6, load, out var loaderOwner)) throw new System.ComponentModel.Win32Exception();
                    var ownerPath = new StringBuilder(32768);
                    if (GetModuleFileNameW(loaderOwner, ownerPath, ownerPath.Capacity) == 0) throw new System.ComponentModel.Win32Exception();
                    var remoteOwner = modules.Single(m => string.Equals(m.Path, ownerPath.ToString(), StringComparison.OrdinalIgnoreCase)).Base;
                    ct.ThrowIfCancellationRequested();
                    await Task.Run(() => remote.Call(remoteOwner + load.ToInt64() - loaderOwner.ToInt64(),
                        remote.Allocate(Encoding.Unicode.GetBytes(dll + '\0')))).ConfigureAwait(false);
                    module = remote.Modules().Single(m => string.Equals(m.Path, dll, StringComparison.OrdinalIgnoreCase)).Base;
                }
                var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var reportTask = ReceiveAsync(listener, nonce, command, timeout.Token);
                try
                {
                var config = new byte[1104];
                BitConverter.GetBytes(0x4c4d554342303032UL).CopyTo(config, 0);
                BitConverter.GetBytes((uint)process.Id).CopyTo(config, 8);
                BitConverter.GetBytes((ushort)port).CopyTo(config, 12);
                BitConverter.GetBytes((ushort)command).CopyTo(config, 14);
                Encoding.ASCII.GetBytes(nonce).CopyTo(config, 16);
                Encoding.ASCII.GetBytes(owner.ToString("N")).CopyTo(config, 48);
                if (details is not null)
                {
                    var encoded = Encoding.ASCII.GetBytes(Convert.ToBase64String(Encoding.UTF8.GetBytes(details.ToJsonString())));
                    if (encoded.Length >= 1024) throw new InvalidOperationException("Loading details exceed the fixed bridge bound.");
                    encoded.CopyTo(config, 80);
                }
                ct.ThrowIfCancellationRequested();
                var accepted = await Task.Run(() => remote.Call(module + Rva("LmuContextRequest"), remote.Allocate(config))).ConfigureAwait(false);
                if (accepted != 0) throw new InvalidOperationException($"Context request rejected before UI dispatch: {accepted}.");
                var cancelled = false;
                uint state;
                do
                {
                    state = remote.UInt(module + Rva("LMU_CONTEXT_STATE"));
                    if (ct.IsCancellationRequested && !cancelled)
                    {
                        await Task.Run(() => remote.Call(module + Rva("LmuContextCancel"))).ConfigureAwait(false);
                        cancelled = true;
                    }
                    if (state is not (1 or 2 or 3 or 9) && remote.UInt(module + Rva("LMU_CONTEXT_ACTIVE")) == 0) break;
                    await Task.Delay(10, timeout.Token).ConfigureAwait(false);
                } while (true);
                if (remote.Word(view) != original || remote.UInt(module + Rva("LMU_CONTEXT_THREAD")) != thread)
                    throw new InvalidOperationException("Context command did not confirm its original View/thread; do not retry or unload the bridge.");
                if (state == 8) throw new OperationCanceledException("UI-thread cancellation acknowledged before script execution.", ct);
                if (state == 5) throw new LmuGameContextNotReadyException("Coherent bindings did not become ready before the UI-thread deadline.");
                if (state != 4) throw new InvalidOperationException($"Context command failed on the UI thread: {state}.");
                var report = await reportTask.ConfigureAwait(false);
                if (report["readyState"]?.GetValue<string>() != "complete")
                    throw new LmuGameContextNotReadyException("The main UI document has not finished loading.");
                if (report["error"] is not null || report["inGame"]?.GetValue<bool>() != true)
                    throw new InvalidOperationException("Game UI rejected the fixed context command: " + report["error"]);
                // Late cancellation deliberately returns the actual receipt. The loading service
                // must restore a prepared transaction instead of losing a possibly applied write.
                return new(process.Id, started, thread, digest, report);
                }
                finally
                {
                    timeout.Cancel();
                    try { await reportTask.ConfigureAwait(false); }
                    catch (Exception) { /* The primary native/receipt error is preserved. */ }
                }
            }
            finally { NativeLibrary.Free(local); }
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 5)
        { throw new InvalidOperationException(LmuProcessProtection.AccessDeniedMessage, ex); }
        finally { foreach (var process in candidates) process.Dispose(); }
    }

    // Read-only diagnostics share the production file pins, without executing a context command.
    internal static void CheckGameFiles(string installDirectory)
    {
        CheckHash(Path.Combine(installDirectory, "Le Mans Ultimate.exe"), GameSha);
        CheckHash(Path.Combine(installDirectory, "cohtml.WindowsDesktop.dll"), CohtmlSha);
        CheckHash(Path.Combine(installDirectory, "Bin", "UI.zip"), UiSha);
    }

    private static void CheckHash(string file, string expected)
    {
        using var stream = File.OpenRead(file);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(stream)), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unsupported or changed binary: " + file);
    }

    private static async Task<JsonObject> ReceiveAsync(TcpListener listener, string nonce, LmuContextCommand command, CancellationToken ct)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            requestTimeout.CancelAfter(TimeSpan.FromSeconds(3));
            var stream = client.GetStream();
            var bytes = new List<byte>();
            var one = new byte[1];
            while (bytes.Count < 8192)
            {
                if (await stream.ReadAsync(one, requestTimeout.Token).ConfigureAwait(false) == 0) break;
                bytes.Add(one[0]);
                if (bytes.Count >= 4 && bytes[^4] == 13 && bytes[^3] == 10 && bytes[^2] == 13 && bytes[^1] == 10) break;
            }
            var headers = Encoding.ASCII.GetString(bytes.ToArray()).Split("\r\n");
            if (headers[0] != "POST /lmu-context HTTP/1.1") continue;
            var fields = headers.Skip(1).Where(h => h.Contains(':')).Select(h => h.Split(':', 2))
                .ToDictionary(h => h[0].Trim(), h => h[1].Trim(), StringComparer.OrdinalIgnoreCase);
            if (!fields.TryGetValue("Content-Length", out var size) || !int.TryParse(size, out var length) || length is <= 0 or > 8192
                || fields.TryGetValue("Origin", out var origin) && origin != "http://127.0.0.1:6397") continue;
            var body = new byte[length];
            await stream.ReadExactlyAsync(body, requestTimeout.Token).ConfigureAwait(false);
            JsonObject? json;
            try { json = JsonNode.Parse(body) as JsonObject; }
            catch (System.Text.Json.JsonException) { continue; }
            if (json?["token"]?.GetValue<string>() != nonce || json["schema"]?.GetValue<string>() != "lmu.context.bridge.v2"
                || json["command"]?.GetValue<int>() != (int)command) continue;
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\nAccess-Control-Allow-Origin: http://127.0.0.1:6397\r\nConnection: close\r\n\r\n"), ct).ConfigureAwait(false);
            json.Remove("token");
            return json;
        }
    }

    private sealed class Remote : IDisposable
    {
        private readonly SafeProcessHandle _handle;
        private readonly List<nint> _allocations = [];
        private bool _inFlight;
        internal Remote(int pid)
        {
            _handle = OpenProcess(0x43a, false, pid);
            if (_handle.IsInvalid) throw new System.ComponentModel.Win32Exception();
        }
        internal sealed record Module(string Path, long Base);
        internal Module[] Modules()
        {
            var handles = new nint[2048];
            if (!EnumProcessModulesEx(_handle, handles, handles.Length * IntPtr.Size, out var needed, 3) || needed > handles.Length * IntPtr.Size)
                throw new System.ComponentModel.Win32Exception();
            return handles.Take(needed / IntPtr.Size).Select(h =>
            {
                var path = new StringBuilder(32768);
                if (GetModuleFileNameExW(_handle, h, path, path.Capacity) == 0) throw new System.ComponentModel.Win32Exception();
                return new Module(path.ToString(), h.ToInt64());
            }).ToArray();
        }
        internal long Word(long address) => BitConverter.ToInt64(Read(address, 8));
        internal uint UInt(long address) => BitConverter.ToUInt32(Read(address, 4));
        private byte[] Read(long address, int count)
        {
            var bytes = new byte[count];
            if (address == 0 || !ReadProcessMemory(_handle, (nint)address, bytes, count, out var read) || read != count)
                throw new System.ComponentModel.Win32Exception();
            return bytes;
        }
        internal nint Allocate(byte[] bytes)
        {
            var address = VirtualAllocEx(_handle, 0, (nuint)bytes.Length, 0x3000, 4);
            if (address == 0) throw new System.ComponentModel.Win32Exception();
            _allocations.Add(address);
            if (!WriteProcessMemory(_handle, address, bytes, bytes.Length, out var written) || written != bytes.Length)
                throw new System.ComponentModel.Win32Exception();
            return address;
        }
        internal uint Call(long address, nint argument = 0)
        {
            var thread = CreateRemoteThread(_handle, 0, 0, (nint)address, argument, 0, 0);
            if (thread == 0) throw new System.ComponentModel.Win32Exception();
            _inFlight = true;
            try
            {
                if (WaitForSingleObject(thread, 10000) != 0) throw new InvalidOperationException("Remote thread not drained; argument memory retained, no retry.");
                _inFlight = false;
                if (!GetExitCodeThread(thread, out var code)) throw new System.ComponentModel.Win32Exception();
                return code;
            }
            finally { CloseHandle(thread); }
        }
        public void Dispose()
        {
            if (!_inFlight) foreach (var address in _allocations) VirtualFreeEx(_handle, address, 0, 0x8000);
            _handle.Dispose();
        }
    }

    [DllImport("kernel32", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32", SetLastError = true)] private static extern bool ReadProcessMemory(SafeProcessHandle process, nint address, byte[] buffer, int length, out nint read);
    [DllImport("kernel32", SetLastError = true)] private static extern bool WriteProcessMemory(SafeProcessHandle process, nint address, byte[] buffer, int length, out nint written);
    [DllImport("kernel32", SetLastError = true)] private static extern nint VirtualAllocEx(SafeProcessHandle process, nint address, nuint length, uint allocation, uint protection);
    [DllImport("kernel32")] private static extern bool VirtualFreeEx(SafeProcessHandle process, nint address, nuint length, uint operation);
    [DllImport("kernel32", SetLastError = true)] private static extern nint CreateRemoteThread(SafeProcessHandle process, nint attributes, nuint stack, nint start, nint argument, uint flags, nint id);
    [DllImport("kernel32")] private static extern uint WaitForSingleObject(nint handle, uint timeout);
    [DllImport("kernel32")] private static extern bool GetExitCodeThread(nint handle, out uint code);
    [DllImport("kernel32")] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string name);
    [DllImport("kernel32", CharSet = CharSet.Ansi, ExactSpelling = true)] private static extern nint GetProcAddress(nint module, string name);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern bool GetModuleHandleExW(uint flags, nint address, out nint module);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern int GetModuleFileNameW(nint module, StringBuilder path, int capacity);
    [DllImport("psapi", SetLastError = true)] private static extern bool EnumProcessModulesEx(SafeProcessHandle process, [Out] nint[] modules, int bytes, out int needed, uint filter);
    [DllImport("psapi", CharSet = CharSet.Unicode)] private static extern int GetModuleFileNameExW(SafeProcessHandle process, nint module, StringBuilder path, int capacity);
}
