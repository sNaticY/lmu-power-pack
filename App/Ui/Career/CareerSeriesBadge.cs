namespace LMUPowerPack.App.Ui.Career;

internal sealed record CareerSeriesBadge(string Key, string Name)
{
    public static IReadOnlyList<CareerSeriesBadge> All { get; } =
    [
        new("series-wet-weather", "Rain over the track"),
        new("series-twilight", "Light phases"),
        new("series-tyre-temperature", "Tyre and thermometer"),
        new("series-crossover", "Crossing lanes"),
        new("series-grand-touring", "Touring car podium"),
        new("series-intercontinental", "Globe"),
        new("series-four-horizons", "Four-point compass"),
        new("series-european-circuit", "Circuit cup"),
        new("series-american-road", "Banked road course"),
        new("series-floodlights", "Floodlight gantry"),
        new("series-grip", "Contact patch"),
        new("series-sunset", "Setting sun"),
        new("series-rain-front", "Weather front"),
        new("series-fuel-window", "Fuel level window"),
        new("series-apex", "Apex markers"),
        new("series-blue-hour", "Aperture"),
        new("series-drying-line", "Drying bend"),
        new("series-pit-lane", "Pit boxes"),
        new("series-day-into-night", "Daylight timeline")
    ];

    public static CareerSeriesBadge? Find(string? key) => All.FirstOrDefault(badge => badge.Key == key);
}
