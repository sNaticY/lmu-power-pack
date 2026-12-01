using System.IO;
using System.Security.Cryptography;
using System.Text;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;
using Xunit;

namespace LMUPowerPack.Tests.LmuAutomation;

public sealed class LmuEvidenceStoreTests : IDisposable
{
    private readonly string _dir;

    public LmuEvidenceStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "lmu-evidence-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private const string ValidXml = """
        <rFactorXML version="1.0">
        <RaceResults>
        <TimeString>2026/01/01 12:00:00</TimeString>
        <TrackVenue>Venue</TrackVenue>
        <TrackEvent>Event</TrackEvent>
        <GameVersion>1.4000</GameVersion>
        <Race>
        <Minutes>10</Minutes>
        <Driver>
        <Name>Sample Driver</Name>
        <isPlayer>1</isPlayer>
        <VehFile>63_25_IRON3E8BB8AD.VEH</VehFile>
        <VehName>Iron Lynx #63</VehName>
        <CarClass>GT3</CarClass>
        <CarType>Mercedes-AMG LMGT3</CarType>
        <Position>1</Position>
        <ClassPosition>1</ClassPosition>
        <FinishStatus>Finished Normally</FinishStatus>
        <Laps>1</Laps>
        <Pitstops>0</Pitstops>
        </Driver>
        </Race>
        </RaceResults>
        </rFactorXML>
        """;

    private static LmuEvidenceFile EvidenceFor(string path, byte[] bytes) => new(
        Path: path,
        Length: bytes.LongLength,
        LastWriteTimeUtc: File.GetLastWriteTimeUtc(path),
        Sha256: Convert.ToHexString(SHA256.HashData(bytes)),
        GameVersion: "1.4000",
        SessionTag: "Race",
        HeaderTimestamp: new DateTime(2026, 1, 1, 12, 0, 0));

    private string WriteValidXml(string fileName)
    {
        var path = Path.Combine(_dir, fileName);
        File.WriteAllText(path, ValidXml, Encoding.UTF8);
        return path;
    }

    [Fact]
    public async Task ArchivesExactBytesAndReturnsProvenance()
    {
        var store = new LmuEvidenceStore(_dir);
        var source = WriteValidXml("race.xml");
        var bytes = File.ReadAllBytes(source);
        var evidence = EvidenceFor(source, bytes);

        var archived = await store.ArchiveAsync("run-1", evidence);

        Assert.Equal(bytes.LongLength, archived.Length);
        Assert.Equal(evidence.Sha256, archived.Sha256);
        Assert.True(File.Exists(archived.ArchivedPath));
        Assert.Equal(bytes, File.ReadAllBytes(archived.ArchivedPath));
    }

    [Fact]
    public async Task ThrowsWhenTheHashDoesNotMatch()
    {
        var store = new LmuEvidenceStore(_dir);
        var source = WriteValidXml("race.xml");
        var bytes = File.ReadAllBytes(source);
        var evidence = EvidenceFor(source, bytes) with { Sha256 = "DEADBEEFDEADBEEFDEADBEEFDEADBEEFDEADBEEFDEADBEEFDEADBEEFDEADBEEF" };

        var ex = await Assert.ThrowsAsync<LmuPersistenceException>(() => store.ArchiveAsync("run-1", evidence));
        Assert.Equal(LmuPersistenceError.EvidenceMismatch, ex.Error);
    }

    [Fact]
    public async Task ThrowsWhenTheSourceIsGone()
    {
        var store = new LmuEvidenceStore(_dir);
        var source = WriteValidXml("race.xml");
        var bytes = File.ReadAllBytes(source);
        File.Delete(source);
        var evidence = EvidenceFor(source, bytes);

        var ex = await Assert.ThrowsAsync<LmuPersistenceException>(() => store.ArchiveAsync("run-1", evidence));
        Assert.Equal(LmuPersistenceError.EvidenceMismatch, ex.Error);
    }

    [Fact]
    public async Task ThrowsWhenTheSourceNoLongerReparses()
    {
        var store = new LmuEvidenceStore(_dir);
        var path = Path.Combine(_dir, "not-xml.xml");
        var bytes = Encoding.UTF8.GetBytes("<not-xml>");
        File.WriteAllBytes(path, bytes);
        var evidence = EvidenceFor(path, bytes);

        var ex = await Assert.ThrowsAsync<LmuPersistenceException>(() => store.ArchiveAsync("run-1", evidence));
        Assert.Equal(LmuPersistenceError.EvidenceMismatch, ex.Error);
    }

    [Fact]
    public async Task DedupsIdenticalContent()
    {
        var store = new LmuEvidenceStore(_dir);
        var source = WriteValidXml("race.xml");
        var bytes = File.ReadAllBytes(source);
        var evidence = EvidenceFor(source, bytes);

        var first = await store.ArchiveAsync("run-1", evidence);
        var second = await store.ArchiveAsync("run-1", evidence);

        Assert.Equal(first.ArchivedPath, second.ArchivedPath);
    }

    [Fact]
    public async Task ThrowsWhenAnExistingArchiveNoLongerMatchesTheHash()
    {
        var store = new LmuEvidenceStore(_dir);
        var source = WriteValidXml("race.xml");
        var bytes = File.ReadAllBytes(source);
        var evidence = EvidenceFor(source, bytes);

        var archived = await store.ArchiveAsync("run-1", evidence);

        // Tamper with the already-archived bytes: a re-archive of identical content must VERIFY the
        // existing archive, not skip it on presence alone.
        File.WriteAllBytes(archived.ArchivedPath, Encoding.UTF8.GetBytes("<tampered/>"));

        var ex = await Assert.ThrowsAsync<LmuPersistenceException>(() => store.ArchiveAsync("run-1", evidence));
        Assert.Equal(LmuPersistenceError.EvidenceMismatch, ex.Error);
    }
}
