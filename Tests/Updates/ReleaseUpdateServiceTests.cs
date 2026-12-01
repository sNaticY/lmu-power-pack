using System.Net;
using LMUPowerPack.App.Updates;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LMUPowerPack.Tests.Updates;

public sealed class ReleaseUpdateServiceTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "powerpack-updates-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Stable_and_preview_checks_use_official_pages_and_keep_cached_release_after_outage()
    {
        using var handler = new ReleasesHandler();
        using var service = Create(handler);
        Assert.False(service.View.Automatic);

        await service.CheckAsync(manual: true);
        var stable = Assert.IsType<AvailableRelease>(service.View.Release);
        Assert.Equal("v1.3.0", stable.Tag);
        Assert.Equal("https://github.com/sNaticY/lmu-power-pack/releases/tag/v1.3.0", stable.ReleasePage);
        Assert.EndsWith("/latest", handler.LastRequest);

        service.SetPreviews(true);
        service.SetAutomatic(true);
        await service.CheckAsync(manual: true);
        var preview = Assert.IsType<AvailableRelease>(service.View.Release);
        Assert.Equal("v1.4.0-rc.10", preview.Tag);
        Assert.True(service.View.ShowReminder);
        service.Snooze(preview);
        Assert.False(service.View.ShowReminder);
        service.Skip(preview);

        var successfulRequests = handler.Requests;
        await service.CheckAsync(manual: false);
        Assert.Equal(successfulRequests, handler.Requests);
        handler.Offline = true;
        using var reopened = Create(handler);
        await reopened.CheckAsync(manual: true);
        Assert.Equal(UpdateCheckStatus.Unavailable, reopened.View.Status);
        Assert.Equal(preview.Tag, reopened.View.Release?.Tag);
        Assert.False(reopened.View.ShowReminder);
    }

    private ReleaseUpdateService Create(ReleasesHandler handler) => new(root, true,
        NullLogger<ReleaseUpdateService>.Instance, new HttpClient(handler, disposeHandler: false),
        "1.2.0+build", TimeProvider.System);

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    private sealed class ReleasesHandler : HttpMessageHandler
    {
        private const string Stable =
            """{"tag_name":"v1.3.0","draft":false,"prerelease":false,"published_at":"2026-11-30T12:00:00Z","html_url":"https://example.com","body":"Stable notes"}""";
        private const string Previews = """
            [
              {"tag_name":"v1.4.0-rc.2","draft":false,"prerelease":true,"published_at":"2026-11-30T12:00:00Z"},
              {"tag_name":"v1.4.0-rc.10","draft":false,"prerelease":true,"published_at":"2026-11-30T12:00:00Z"},
              {"tag_name":"v9.0.0","draft":true,"prerelease":false,"published_at":"2026-11-30T12:00:00Z"},
              {"tag_name":"v9.0.0/unsafe","draft":false,"prerelease":false,"published_at":"2026-11-30T12:00:00Z"}
            ]
            """;

        internal int Requests { get; private set; }
        internal bool Offline { get; set; }
        internal string LastRequest { get; private set; } = "";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            LastRequest = request.RequestUri!.AbsoluteUri;
            if (Offline) throw new HttpRequestException("offline");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(LastRequest.EndsWith("/latest", StringComparison.Ordinal) ? Stable : Previews)
            });
        }
    }
}
