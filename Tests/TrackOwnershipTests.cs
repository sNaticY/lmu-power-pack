#nullable enable

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LMUPowerPack.Domain;
using Xunit;

namespace LMUPowerPack.Domain.Tests;

public class TrackOwnershipTests
{
    private readonly ITrackOwnershipProvider _provider = new UnverifiedOfflineTrackOwnershipProvider();

    [Fact]
    public async Task Offline_default_reports_unknown_for_every_track()
    {
        var snapshot = await _provider.ResolveAsync();

        Assert.Equal(TrackOwnershipSource.UnverifiedOffline, snapshot.Source);
        Assert.False(snapshot.IsVerified);

        // No guessed list: the snapshot is empty, so every id resolves to Unknown.
        Assert.Empty(snapshot.Tracks);

        Assert.Equal(TrackOwnershipStatus.Unknown, snapshot.StatusOf("sebring"));
        Assert.Equal(TrackOwnershipStatus.Unknown, snapshot.StatusOf("monza"));
        Assert.Equal(TrackOwnershipStatus.Unknown, snapshot.StatusOf("spa"));
        Assert.Equal(TrackOwnershipStatus.Unknown, snapshot.StatusOf("any-arbitrary-track"));
    }

    [Fact]
    public async Task Offline_unknown_is_not_unowned()
    {
        var snapshot = await _provider.ResolveAsync();

        // The key tri-state property: unverified is Unknown, never Unowned (false) or Owned.
        Assert.NotEqual(TrackOwnershipStatus.Unowned, snapshot.StatusOf("sebring"));
        Assert.NotEqual(TrackOwnershipStatus.Owned, snapshot.StatusOf("sebring"));
    }

    [Fact]
    public async Task Offline_provider_is_pure_and_makes_no_game_calls()
    {
        // The default provider has no dependencies and returns immediately without touching LMU,
        // files, or config. It only honors cancellation.
        var snapshot = await _provider.ResolveAsync();
        Assert.False(snapshot.IsVerified);
        Assert.Empty(snapshot.Tracks);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _provider.ResolveAsync(cts.Token));
    }

    [Fact]
    public void Unverified_factory_is_unknown_and_not_verified()
    {
        var snapshot = TrackOwnershipSnapshot.Unknown();

        Assert.False(snapshot.IsVerified);
        Assert.Equal(TrackOwnershipStatus.Unknown, snapshot.StatusOf("anything"));
    }

    [Fact]
    public void Verified_snapshot_distinguishes_owned_unowned_and_unknown()
    {
        var snapshot = TrackOwnershipSnapshot.Verified(new Dictionary<string, TrackOwnershipStatus>
        {
            ["sebring"] = TrackOwnershipStatus.Owned,
            ["monza"] = TrackOwnershipStatus.Unowned,
        });

        Assert.True(snapshot.IsVerified);
        Assert.Equal(TrackOwnershipSource.VerifiedLmu, snapshot.Source);
        Assert.Equal(TrackOwnershipStatus.Owned, snapshot.StatusOf("sebring"));
        Assert.Equal(TrackOwnershipStatus.Unowned, snapshot.StatusOf("monza"));
        // Absent from the verified snapshot => Unknown, not guessed.
        Assert.Equal(TrackOwnershipStatus.Unknown, snapshot.StatusOf("spa"));
    }

    [Fact]
    public void StatusOf_blank_id_is_unknown()
    {
        var snapshot = TrackOwnershipSnapshot.Verified(new Dictionary<string, TrackOwnershipStatus>
        {
            ["sebring"] = TrackOwnershipStatus.Owned,
        });

        Assert.Equal(TrackOwnershipStatus.Unknown, snapshot.StatusOf(""));
        Assert.Equal(TrackOwnershipStatus.Unknown, snapshot.StatusOf(null!));
    }

    private sealed class InMemoryTrackOwnershipProvider : ITrackOwnershipProvider
    {
        private readonly TrackOwnershipSnapshot _snapshot;
        public InMemoryTrackOwnershipProvider(TrackOwnershipSnapshot snapshot) => _snapshot = snapshot;

        public Task<TrackOwnershipSnapshot> ResolveAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(_snapshot);
        }
    }

    [Fact]
    public async Task Contract_is_replaceable_with_a_verified_provider()
    {
        var verified = TrackOwnershipSnapshot.Verified(new Dictionary<string, TrackOwnershipStatus>
        {
            ["sebring"] = TrackOwnershipStatus.Owned,
            ["monza"] = TrackOwnershipStatus.Unowned,
        });
        ITrackOwnershipProvider provider = new InMemoryTrackOwnershipProvider(verified);

        var resolved = await provider.ResolveAsync();

        Assert.True(resolved.IsVerified);
        Assert.Equal(TrackOwnershipStatus.Owned, resolved.StatusOf("sebring"));
        Assert.Equal(TrackOwnershipStatus.Unowned, resolved.StatusOf("monza"));
        Assert.Equal(TrackOwnershipStatus.Unknown, resolved.StatusOf("spa"));
    }
}
