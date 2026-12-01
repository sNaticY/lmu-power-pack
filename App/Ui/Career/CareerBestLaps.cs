using System.Globalization;
using LMUPowerPack.Settlement.Career;

namespace LMUPowerPack.App.Ui.Career;

public sealed record CareerTrackRecord(string TrackAssetId, string LayoutKey,
    CareerBestLapView Fastest, IReadOnlyList<CareerBestLapView> Cars);

public static class CareerBestLaps
{
    public static IReadOnlyList<CareerTrackRecord> Build(CareerDetail? detail) =>
        detail is null || detail.BestLaps.IsDefaultOrEmpty ? [] : Group(detail.BestLaps);

    public static IReadOnlyList<CareerTrackRecord> Group(IEnumerable<CareerBestLapView> laps) => laps
        .Where(lap => lap.LapTime > TimeSpan.Zero)
        .GroupBy(lap => (lap.TrackAssetId, lap.LayoutKey))
        .Select(track =>
        {
            var cars = track.GroupBy(lap => lap.CarAssetId)
                .Select(car => car.OrderBy(lap => lap.LapTime).ThenBy(lap => lap.SettledAtUtc).First())
                .OrderBy(lap => lap.LapTime).ThenBy(lap => lap.CarName, StringComparer.Ordinal).ToArray();
            return new CareerTrackRecord(track.Key.TrackAssetId, track.Key.LayoutKey, cars[0], cars);
        })
        .OrderBy(track => track.Fastest.TrackName, StringComparer.Ordinal)
        .ThenBy(track => track.LayoutKey, StringComparer.Ordinal).ToArray();

    public static string Format(TimeSpan time) =>
        $"{(long)time.TotalMinutes}:{time.ToString(@"ss\.fff", CultureInfo.InvariantCulture)}";
}
