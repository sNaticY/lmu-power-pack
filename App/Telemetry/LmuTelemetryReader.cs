using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace LMUPowerPack.Telemetry;

/// <summary>Official LMU x64 SDK layout. Offsets are derived by tools/lmu-telemetry-layout.py.
/// No vendor pointers are dereferenced. Only the vendor synchronization word is writable;
/// the game-data mapping is opened read-only. SDK fingerprints fail closed after an update.</summary>
public sealed class LmuTelemetryReader : IDisposable
{
    public const int LayoutSize = 324824;
    public const int ScoringOffset = 1632;
    public const int TelemetryOffset = 128464;
    private MemoryMappedFile? data, gate;
    private MemoryMappedViewAccessor? view, gateView;
    private EventWaitHandle? hold, ready, wake;
    private readonly byte[] buffer = new byte[LayoutSize];

    public static bool SupportedSdk(string? install)
    {
        if (string.IsNullOrWhiteSpace(install)) return false;
        var root = Path.Combine(install, "Support", "SharedMemoryInterface");
        return Matches("InternalsPlugin.hpp", "9B6EE8CF610FA5049B18DF580A9A9BC9EBB91346FC466584D576A6442ABCF68F")
            && Matches("SharedMemoryInterface.hpp", "A82833D5E9E277A7C3AF8802518E35EA62F4EC7C7C7C9083650282E4EDF1F8BF");
        bool Matches(string name, string expected)
        {
            try { using var stream = File.OpenRead(Path.Combine(root, name)); return Convert.ToHexString(SHA256.HashData(stream)) == expected; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }

    public bool Connect()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) return false;
        try
        {
            data = MemoryMappedFile.OpenExisting("LMU_Data", MemoryMappedFileRights.Read);
            view = data.CreateViewAccessor(0, LayoutSize, MemoryMappedFileAccess.Read);
            gate = MemoryMappedFile.OpenExisting("LMU_SharedMemoryLockData", MemoryMappedFileRights.ReadWrite);
            gateView = gate.CreateViewAccessor(0, 8, MemoryMappedFileAccess.ReadWrite);
            hold = EventWaitHandle.OpenExisting("LMU_Data_HoldEvent");
            ready = EventWaitHandle.OpenExisting("LMU_Data_DataEvent");
            wake = EventWaitHandle.OpenExisting("LMU_SharedMemoryLockEvent");
            return true;
        }
        catch (Exception ex) when (ex is IOException or WaitHandleCannotBeOpenedException or UnauthorizedAccessException)
        { Dispose(); return false; }
    }

    public unsafe TelemetryFrame? Read()
    {
        // Preserve the SDK's Hold -> Data order. Never wait for the game while owning its lock.
        if (hold is null) return null;
        // Gates can stop signalling at the post-session monitor while scoring advances to Over.
        // Prefer notification, then fall back to a fully locked snapshot, never an unlocked read.
        if (hold.WaitOne(20)) ready!.WaitOne(20);
        byte* pointer = null;
        gateView!.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        var locked = false;
        try
        {
            ref int busy = ref *(int*)(pointer + gateView.PointerOffset + 4);
            for (var spin = 0; spin < 128; spin++)
            {
                if (Interlocked.CompareExchange(ref busy, 1, 0) == 0) { locked = true; break; }
                Thread.SpinWait(4);
            }
            if (!locked) return null;
            view!.ReadArray(0, buffer, 0, buffer.Length);
        }
        finally
        {
            if (locked)
            {
                Interlocked.Exchange(ref *(int*)(pointer + gateView.PointerOffset + 4), 0);
                if (Volatile.Read(ref *(int*)(pointer + gateView.PointerOffset)) > 0) wake!.Set();
            }
            gateView.SafeMemoryMappedViewHandle.ReleasePointer();
        }
        var frame = Decode(buffer, DateTime.UtcNow);
        if (frame is not null && frame.GameWindow != 0 && !IsWindow(frame.GameWindow))
        { Dispose(); return null; }
        return frame;
    }

    [DllImport("user32.dll")] private static extern bool IsWindow(nint window);

    internal static TelemetryFrame? Decode(byte[] b, DateTime at)
    {
        if (b.Length != LayoutSize) throw new InvalidDataException("Unsupported LMU mapping size.");
        int I(int o) => BitConverter.ToInt32(b, o);
        double D(int o) => BitConverter.ToDouble(b, o);
        string S(int o, int n) => Encoding.UTF8.GetString(b, o, Array.IndexOf(b, (byte)0, o, n) is var end && end >= 0 ? end - o : n);
        TelemetryVector V(int o) => new(D(o), D(o + 8), D(o + 16));
        var s = ScoringOffset;
        var count = I(s + 104);
        if (count is < 0 or > 104 || I(s + 64) is < 0 or > 13 || b[s + 108] > 9
            || !double.IsFinite(D(s + 68)) || !double.IsFinite(D(s + 88)))
            throw new InvalidDataException("LMU shared-memory layout validation failed.");
        var vehicles = new VehicleTelemetry[count];
        for (var i = 0; i < count; i++)
        {
            var v = s + 560 + i * 584;
            vehicles[i] = new(I(v), S(v + 4, 32), S(v + 36, 64), S(v + 544, 32), S(v + 200, 32),
                BitConverter.ToUInt64(b, v + 536).ToString(System.Globalization.CultureInfo.InvariantCulture),
                b[v + 196] != 0, (sbyte)b[v + 197], b[v + 199], BitConverter.ToInt16(b, v + 100), D(v + 104),
                b[v + 198] != 0, b[v + 507] != 0, b[v + 457], (sbyte)b[v + 103], b[v + 459],
                b[v + 505] != 0, b[v + 504], b[v + 506], BitConverter.ToInt16(b, v + 192),
                BitConverter.ToInt16(b, v + 194), V(v + 264), V(v + 288));
        }
        var t = TelemetryOffset;
        DriverTelemetry? player = null;
        if (b[t] > 104 || b[t + 1] >= 104) throw new InvalidDataException("Invalid LMU telemetry vehicle count.");
        if (b[t + 2] != 0 && b[t + 1] < b[t])
        {
            var v = t + 4 + b[t + 1] * 1888;
            // Slot identity, not array position, joins telemetry to scoring.
            if (vehicles.Count(x => x.IsPlayer && x.Id == I(v)) == 1)
                player = new(I(v), D(v + 12), I(v + 20), I(v + 352), D(v + 356),
                    D(v + 388), D(v + 396), D(v + 404), D(v + 412), D(v + 524), V(v + 160), V(v + 184),
                    D(v + 552), D(v + 560), b[v + 745] != 0, b[v + 767],
                    new(S(v + 620, 18), S(v + 638, 18),
                        Enumerable.Range(0, 4).Select(w => D(v + 848 + w * 260 + 152)).ToArray()));
        }
        bool Event(int id) => Enumerable.Range(0, 16).Any(i => I(i * 4) == id);
        return new(at, I(64), I(s + 64), S(s, 64), D(s + 68), D(s + 88), b[s + 108],
            (sbyte)b[s + 109], b[s + 115] != 0, BitConverter.ToSingle(b, s + 328), player, vehicles,
            Event(6), Event(7), Event(1) || Event(3) || Event(5), (nint)BitConverter.ToInt64(b, 72));
    }

    public void Dispose()
    {
        hold?.Dispose(); ready?.Dispose(); wake?.Dispose(); view?.Dispose(); data?.Dispose();
        gateView?.Dispose(); gate?.Dispose(); hold = ready = wake = null; view = gateView = null; data = gate = null;
    }
}
