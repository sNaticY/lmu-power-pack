namespace LMUPowerPack.App.Ui.Career;

internal sealed record CareerRaceBadge(string Key, string Name)
{
    public static IReadOnlyList<CareerRaceBadge> All { get; } =
    [
        new("race-sprint", "Sprint"),
        new("race-standard", "Middle Distance"),
        new("race-endurance", "Endurance"),
        new("race-night", "Nocturne"),
        new("race-day-night", "Twilight"),
        new("race-wet", "Rain Masters"),
        new("race-tyre-crossover", "Crossover"),
        new("race-refuel", "Pit Strategy"),
        new("race-night-endurance", "Midnight Classic"),
        new("race-wet-night", "Tempest Trophy")
    ];

    public static CareerRaceBadge? Find(string? key) => All.FirstOrDefault(badge => badge.Key == key);
}
