using System.Text.RegularExpressions;

namespace LMUPowerPack.App.Updates;

internal sealed partial record ReleaseVersion(Version Core, string[] Prerelease) : IComparable<ReleaseVersion>
{
    [GeneratedRegex(@"^(?:v)?((?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*))(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z")]
    private static partial Regex TagPattern();

    internal static ReleaseVersion? Parse(string? value)
    {
        if (value is not { Length: > 0 and <= 128 }) return null;
        var match = TagPattern().Match(value);
        if (!match.Success || !Version.TryParse(match.Groups[1].Value, out var core)) return null;
        var prerelease = match.Groups[2].Success ? match.Groups[2].Value.Split('.') : [];
        return prerelease.Any(part => part.Length > 1 && part[0] == '0' && part.All(char.IsAsciiDigit))
            ? null : new ReleaseVersion(core, prerelease);
    }

    public int CompareTo(ReleaseVersion? other)
    {
        if (other is null) return 1;
        var core = Core.CompareTo(other.Core);
        if (core != 0) return core;
        if (Prerelease.Length == 0 || other.Prerelease.Length == 0)
            return (Prerelease.Length == 0).CompareTo(other.Prerelease.Length == 0);

        for (var i = 0; i < Math.Min(Prerelease.Length, other.Prerelease.Length); i++)
        {
            var left = Prerelease[i];
            var right = other.Prerelease[i];
            var leftNumeric = left.All(char.IsAsciiDigit);
            var rightNumeric = right.All(char.IsAsciiDigit);
            if (leftNumeric != rightNumeric) return leftNumeric ? -1 : 1;
            if (leftNumeric && left.Length != right.Length) return left.Length.CompareTo(right.Length);
            var result = string.CompareOrdinal(left, right);
            if (result != 0) return result;
        }
        return Prerelease.Length.CompareTo(other.Prerelease.Length);
    }
}
