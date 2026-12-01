using LMUPowerPack.App.Diagnostics;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LMUPowerPack.Tests.Diagnostics;

public sealed class LocalLogFileProviderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "opencode", "log-tests",
        Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void WritesCategoryMessageAndFullExceptionChain()
    {
        using (var provider = new LocalLogFileProvider(_root))
        {
            var logger = provider.CreateLogger("Test.Category");
            var failure = new InvalidOperationException("outer failure", new IOException("inner failure"));
            logger.LogError(failure,
                "Official operation {Operation} failed (request {RequestId}).", "settle", Guid.Empty);
        }

        var file = Assert.Single(Directory.GetFiles(_root));
        var text = File.ReadAllText(file);
        Assert.Contains("Test.Category", text, StringComparison.Ordinal);
        Assert.Contains("Official operation settle failed", text, StringComparison.Ordinal);
        Assert.Contains(nameof(InvalidOperationException), text, StringComparison.Ordinal);
        Assert.Contains(nameof(IOException), text, StringComparison.Ordinal);
        Assert.Contains("inner failure", text, StringComparison.Ordinal);
    }

    [Fact]
    public void RotationRetainsOnlyTheConfiguredNumberOfFiles()
    {
        using (var provider = new LocalLogFileProvider(_root, maxFileSizeBytes: 1024, maxFileCount: 3))
        {
            var logger = provider.CreateLogger("Rotation");
            for (var index = 0; index < 200; index++)
                logger.LogInformation("entry {Index} {Padding}", index, new string('x', 64));
        }

        var files = Directory.GetFiles(_root);
        Assert.Equal(3, files.Length);
        Assert.Contains(files, file =>
            Path.GetFileName(file) == LocalLogFileProvider.FileName + ".2");
        Assert.All(files, file => Assert.InRange(new FileInfo(file).Length, 1L, 1024L));
    }
}
