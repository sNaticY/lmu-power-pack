using System.Runtime.CompilerServices;
using System.Text.Json;
using LMUPowerPack.Domain;
using LMUPowerPack.Settlement.Content;
using Xunit;

namespace LMUPowerPack.Tests.Settlement.Content;

public sealed class AuthoredCareerMapTests
{
    private static string ContentFile(string name, [CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "../../../App/Content", name));

    private static CareerContentPack ReadPack() => CareerContentStore.Parse(File.ReadAllText(ContentFile("careers.json")));

    [Fact]
    public void Shipped_career_loads_with_independent_stars_and_described_rounds()
    {
        var store = new CareerContentStore(ContentFile("careers.json"), enforceShippedVersion: true);
        Assert.Empty(store.Error);
        var pack = store.Pack;
        Assert.Single(pack.Events, node => node.Prerequisites.Length == 0);
        Assert.All(pack.Events, node =>
        {
            Assert.False(string.IsNullOrWhiteSpace(node.Description));
            Assert.False(string.IsNullOrWhiteSpace(node.DescriptionZh));
            Assert.Equal(5, node.Goals.Length);
            Assert.All(node.Goals, goal => Assert.Equal(1, goal.Stars));
            if (node.Rounds is not { } rounds) return;
            Assert.All(rounds, round =>
            {
                Assert.Equal(3, round.Goals.Length);
                Assert.All(round.Goals, goal => Assert.Equal(1, goal.Stars));
                Assert.False(string.IsNullOrWhiteSpace(round.Description));
                Assert.False(string.IsNullOrWhiteSpace(round.DescriptionZh));
            });
        });
    }

    [Fact]
    public void Shipped_races_use_supported_single_player_start_procedures()
    {
        foreach (var node in ReadPack().Events)
        {
            AssertSupportedStart(node.Id, node.Execution);
            foreach (var round in node.Rounds ?? [])
                AssertSupportedStart($"{node.Id}/{round.Id}", round.Execution ?? node.Execution);
        }

        static void AssertSupportedStart(string id, ExecutionProfile execution)
        {
            if (execution.Rules is { } rules)
                Assert.True(rules.FormationLap is 2 or 4,
                    $"{id} has formationLap={rules.FormationLap}. Expected 2 (rolling) or 4 (fast rolling).");
        }
    }

    [Fact]
    public void Any_track_DLC_combination_can_reach_every_owned_node_without_perfect_stars()
    {
        var pack = ReadPack();
        using var dlc = JsonDocument.Parse(File.ReadAllText(ContentFile("track-dlc.json")));
        var trackPacks = dlc.RootElement.EnumerateObject().ToDictionary(
            entry => entry.Name, entry => entry.Value.GetProperty("dlcAppId").GetInt32());
        var packs = trackPacks.Values.Distinct().Order().ToArray();
        // This is a conservative reachability budget, not player results or awarded stars:
        // three of five single-event goals, two of three round goals and three series goals.
        var events = pack.Events.Select(node =>
        {
            var definition = node.Build(pack.ContentVersion, pack.RulesVersion).Definition;
            return definition with
            {
                Stages = definition.Stages.Select(stage => stage with
                {
                    Goals = stage.Goals.Take(node.Type == EventType.Single ? 3 : 2).ToArray()
                }).ToArray(),
                OverallGoals = definition.OverallGoals.Take(3).ToArray()
            };
        }).ToArray();
        var tracks = events.SelectMany(node => node.Ownership.Tracks).Distinct().ToArray();
        var seasons = events.SelectMany(node => node.Ownership.Seasons).Distinct().ToArray();
        for (var mask = 0; mask < 1 << packs.Length; mask++)
        {
            var ownedPacks = packs.Where((_, bit) => (mask & 1 << bit) != 0).ToHashSet();
            var owned = Ownership.Of(
                tracks: tracks.Where(track => !trackPacks.TryGetValue(track, out var required) || ownedPacks.Contains(required)),
                seasons: seasons);
            var reachable = Reachability.ComputeClosure(events, LicenseGrade.A, owned);
            var blocked = events.Where(node => owned.Satisfies(node.Ownership) && !reachable.Contains(node.Id)).ToArray();
            Assert.True(blocked.Length == 0,
                $"DLC combination {mask}: owned nodes blocked: {string.Join(", ", blocked.Select(node => node.Id.Value))}");
        }
    }

    [Fact]
    public void Authored_straight_routes_clear_all_series_squares_and_never_cross()
    {
        var pack = ReadPack();
        var nodes = pack.Events.ToDictionary(node => node.Id);
        var edges = pack.Events.SelectMany(node => node.Prerequisites.Select(parent =>
            (From: nodes[parent], To: node))).ToArray();
        foreach (var node in pack.Events)
        {
            Assert.InRange(node.Prerequisites.Length, 0, 2);
            Assert.InRange(edges.Count(edge => edge.From.Id == node.Id), 0, 2);
            Assert.True(node.ConnectionRoutes is null || node.ConnectionRoutes.Count == 0);
            if (node.Execution.Sessions.Any(session => session.Length >= TimeSpan.FromHours(4)))
                Assert.DoesNotContain(edges, edge => edge.From.Id == node.Id);
        }
        var bounds = pack.Events.ToDictionary(node => node.Id,
            node => new Box(node.X, node.Y, node.X + 112 * (1 + (node.Rounds?.Length ?? 0)), node.Y + 112));
        var boxes = bounds.ToArray();
        for (var i = 0; i < boxes.Length; i++)
            foreach (var other in boxes.Skip(i + 1))
                Assert.False(boxes[i].Value.Overlaps(other.Value), $"{boxes[i].Key}/{other.Key}: overlapping squares");
        var segments = edges.Select(edge =>
        {
            var a = edge.From;
            var b = edge.To;
            Assert.True(a.X == b.X || a.Y == b.Y,
                $"{a.Id}->{b.Id}: non-straight edge");
            var segment = a.Y == b.Y
                ? new Segment(Math.Min(a.X, b.X) + 112, a.Y + 56, Math.Max(a.X, b.X), b.Y + 56)
                : new Segment(a.X + 56, Math.Min(a.Y, b.Y) + 112, b.X + 56, Math.Max(a.Y, b.Y));
            foreach (var box in bounds.Where(box => box.Key != a.Id && box.Key != b.Id))
                Assert.False(segment.Crosses(box.Value), $"{a.Id}->{b.Id} crosses {box.Key}");
            return (From: a.Id, To: b.Id, Line: segment);
        }).ToArray();
        for (var i = 0; i < segments.Length; i++)
            foreach (var other in segments.Skip(i + 1))
            {
                var current = segments[i];
                if (current.From == other.From || current.To == other.To
                    || current.From == other.To || current.To == other.From) continue;
                Assert.False(current.Line.Crosses(other.Line),
                    $"{current.From}->{current.To} crosses {other.From}->{other.To}");
            }
    }

    private readonly record struct Box(double Left, double Top, double Right, double Bottom)
    {
        public bool Overlaps(Box other) => Math.Max(Left, other.Left) < Math.Min(Right, other.Right)
            && Math.Max(Top, other.Top) < Math.Min(Bottom, other.Bottom);
    }

    private readonly record struct Segment(double X1, double Y1, double X2, double Y2)
    {
        private bool Horizontal => Y1 == Y2;
        public bool Crosses(Box box) => Horizontal
            ? box.Top < Y1 && Y1 < box.Bottom && Math.Max(X1, box.Left) < Math.Min(X2, box.Right)
            : box.Left < X1 && X1 < box.Right && Math.Max(Y1, box.Top) < Math.Min(Y2, box.Bottom);
        public bool Crosses(Segment other)
        {
            if (Horizontal == other.Horizontal)
                return Horizontal
                    ? Y1 == other.Y1 && Math.Max(X1, other.X1) < Math.Min(X2, other.X2)
                    : X1 == other.X1 && Math.Max(Y1, other.Y1) < Math.Min(Y2, other.Y2);
            var h = Horizontal ? this : other;
            var v = Horizontal ? other : this;
            return h.X1 < v.X1 && v.X1 < h.X2 && v.Y1 < h.Y1 && h.Y1 < v.Y2;
        }
    }
}
