// Ported from ace-career (commit 2bb5209):
//   src\AceCareer.Adapters\Racing\Lmu\LmuResultWatcher.cs
// Migration fixes: the settle retry is cancellable (Task.Delay instead of Thread.Sleep), the read
// helper is async (nonblocking caller), a FileSystemWatcher.Error handler is added, and the match
// now carries the raw bytes + last-write time so the bridge can build evidence provenance without
// re-reading the file. No licence file in source; reuse authorised.

using System.Xml.Linq;

namespace LMUPowerPack.Lmu;

/// <summary>
/// Waits for LMU to publish the result file for a session, under
/// <c>&lt;install&gt;\UserData\Log\Results\</c>.
/// <para>
/// There is deliberately no timeout: a player may take any amount of real time to drive a
/// session, or step away mid-weekend. Ending the wait is the caller's job, via the cancellation
/// token behind its "enter manually" and "abandon weekend" buttons.
/// </para>
/// </summary>
public sealed class LmuResultWatcher
{
    /// <summary>
    /// The game writes the file incrementally, so the first read after a change notification
    /// routinely lands on a half-written document. Re-reading a few times is simpler and more
    /// reliable than trying to detect write completion.
    /// </summary>
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(250);
    private const int SettleAttempts = 12;

    private readonly string _resultsDirectory;

    public LmuResultWatcher(string resultsDirectory) => _resultsDirectory = resultsDirectory;

    /// <summary>Standard results path for an LMU install directory.</summary>
    public static string ResultsDirectoryFor(string installDirectory) =>
        Path.Combine(installDirectory, "UserData", "Log", "Results");

    /// <summary>
    /// <paramref name="RawContent"/> is the exact byte content that was parsed, so the bridge can
    /// hash it for evidence provenance without a second, racy read of the file on disk.
    /// <paramref name="LastWriteTimeUtc"/> is captured at scan time for the same reason.
    /// </summary>
    public sealed record Match(LmuResultDocument Document, string FilePath, byte[] RawContent, DateTime LastWriteTimeUtc);

    public async Task<Match> WaitForResultAsync(LmuResultCriteria criteria, CancellationToken cancellationToken,
        Func<CancellationToken, Task<string?>>? sessionEnded = null)
    {
        if (!Directory.Exists(_resultsDirectory))
        {
            throw new DirectoryNotFoundException(
                $"LMU results directory not found: {_resultsDirectory}. Check the configured install directory.");
        }

        // Signalled rather than awaited directly: several events fire per file, and the scan
        // below is the thing that decides, so the event only needs to say "look again".
        using var changed = new SemaphoreSlim(0);
        using var watcher = new FileSystemWatcher(_resultsDirectory, "*.xml")
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };

        void OnChanged(object _, FileSystemEventArgs __)
        {
            // Release can throw if the semaphore is already at max; a pending signal is
            // equivalent to another one, so dropping it loses nothing.
            try { changed.Release(); } catch (SemaphoreFullException) { }
        }

        // On an internal buffer overflow the watcher goes quiet and only the 5 s poll recovers.
        // Releasing here makes the next loop pass scan immediately instead of waiting the full poll.
        void OnError(object _, ErrorEventArgs __) => OnChanged(null!, null!);

        watcher.Created += OnChanged;
        watcher.Changed += OnChanged;
        watcher.Renamed += OnChanged;
        watcher.Error += OnError;
        watcher.EnableRaisingEvents = true;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Scanning before the first wait covers the race where the session ended between
            // the caller deciding to collect and this watcher starting.
            if (await ScanForMatchAsync(criteria, cancellationToken).ConfigureAwait(false) is { } match) return match;
            if (sessionEnded is not null && await sessionEnded(cancellationToken).ConfigureAwait(false) is { } reason)
                throw new LmuAutomationException(reason);

            // The poll interval is a backstop: FileSystemWatcher misses events on some
            // filesystems, and a missed one here would hang the weekend forever.
            await changed.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Newest first, so a re-run of the same session settles on the latest attempt.</summary>
    internal async Task<Match?> ScanForMatchAsync(LmuResultCriteria criteria, CancellationToken cancellationToken)
    {
        var candidates = new DirectoryInfo(_resultsDirectory)
            .GetFiles("*.xml")
            .Where(file => file.LastWriteTime >= criteria.NotBefore)
            .OrderByDescending(file => file.LastWriteTime);

        foreach (var file in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (await TryReadDocumentAsync(file.FullName, cancellationToken).ConfigureAwait(false) is not { } read)
                continue;

            if (LmuResultMatcher.Matches(read.Document, file.LastWriteTime, criteria))
                return new Match(read.Document, file.FullName, read.RawContent, file.LastWriteTimeUtc);
        }

        return null;
    }

    private readonly record struct ReadResult(LmuResultDocument Document, byte[] RawContent);

    /// <summary>
    /// Returns null instead of throwing for anything unreadable: the directory also accumulates
    /// results from other sessions and older game versions, and one unparseable file must not
    /// abort a weekend.
    /// </summary>
    private static async Task<ReadResult?> TryReadDocumentAsync(string path, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < SettleAttempts; attempt++)
        {
            try
            {
                // Retain the exact bytes for provenance and decode them the way the source did:
                // a BOM-aware StreamReader over those bytes, never a forced UTF-8 decode (which
                // chokes on UTF-8/UTF-16 BOM documents). The FileStream uses the original async
                // sharing flags so a file the game is still writing/renaming can be read.
                byte[] raw;
                await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    using var buffer = new MemoryStream();
                    await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
                    raw = buffer.ToArray();
                }

                var document = LmuResultParser.Parse(raw);
                return new ReadResult(document, raw);
            }
            catch (Exception exception) when (exception is IOException or System.Xml.XmlException)
            {
                // Still being written — wait and retry.
                await Task.Delay(SettleDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is FormatException or UnauthorizedAccessException)
            {
                // Complete, but not a result file we understand. Retrying will not help.
                return null;
            }
        }

        return null;
    }
}
