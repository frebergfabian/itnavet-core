using System.Globalization;
using System.Text.RegularExpressions;

namespace ITNavet.Core.Extensions;

/// <summary>Semantisk version major.minor.patch med valfri förhandsversion (-rc.1). Byggmetadata stöds inte.</summary>
public sealed partial record SemVersion(int Major, int Minor, int Patch, string? PreRelease) : IComparable<SemVersion>
{
    public static SemVersion Parse(string value) =>
        TryParse(value, out var v) ? v : throw new FormatException($"Ogiltig version '{value}'.");

    public static bool TryParse(string? value, out SemVersion version)
    {
        version = new SemVersion(0, 0, 0, null);
        var m = Pattern().Match(value ?? "");
        if (!m.Success)
        {
            return false;
        }

        version = new SemVersion(
            int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
            int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
            int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture),
            m.Groups[4].Success ? m.Groups[4].Value : null);
        return true;
    }

    public int CompareTo(SemVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        var c = Major.CompareTo(other.Major);
        if (c == 0)
        {
            c = Minor.CompareTo(other.Minor);
        }

        if (c == 0)
        {
            c = Patch.CompareTo(other.Patch);
        }

        if (c != 0)
        {
            return c;
        }

        // En förhandsversion är lägre än motsvarande släppta version.
        return (PreRelease, other.PreRelease) switch
        {
            (null, null) => 0,
            (null, _) => 1,
            (_, null) => -1,
            _ => string.CompareOrdinal(PreRelease, other.PreRelease),
        };
    }

    public static bool operator <(SemVersion a, SemVersion b) => a.CompareTo(b) < 0;

    public static bool operator >(SemVersion a, SemVersion b) => a.CompareTo(b) > 0;

    public static bool operator <=(SemVersion a, SemVersion b) => a.CompareTo(b) <= 0;

    public static bool operator >=(SemVersion a, SemVersion b) => a.CompareTo(b) >= 0;

    public override string ToString() => PreRelease is null ? $"{Major}.{Minor}.{Patch}" : $"{Major}.{Minor}.{Patch}-{PreRelease}";

    [GeneratedRegex(@"^(0|[1-9]\d{0,5})\.(0|[1-9]\d{0,5})\.(0|[1-9]\d{0,5})(?:-([0-9A-Za-z.-]{1,40}))?$")]
    private static partial Regex Pattern();
}

/// <summary>Versionsintervall som ">=1.0.0 &lt;2.0.0". Alla villkor måste vara uppfyllda.</summary>
public sealed partial record VersionRange(IReadOnlyList<(string Op, SemVersion Version)> Conditions, string Text)
{
    public static VersionRange Parse(string value)
    {
        var parts = (value ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is 0 or > 4)
        {
            throw new FormatException($"Ogiltigt versionsintervall '{value}'.");
        }

        var conditions = parts.Select(p =>
        {
            var m = Condition().Match(p);
            if (!m.Success)
            {
                throw new FormatException($"Ogiltigt versionsvillkor '{p}'.");
            }

            return (m.Groups[1].Value.Length == 0 ? "=" : m.Groups[1].Value, SemVersion.Parse(m.Groups[2].Value));
        }).ToList();
        return new VersionRange(conditions, value!);
    }

    public bool Satisfies(SemVersion v) => Conditions.All(c => c.Op switch
    {
        ">=" => v >= c.Version,
        ">" => v > c.Version,
        "<=" => v <= c.Version,
        "<" => v < c.Version,
        _ => v.CompareTo(c.Version) == 0,
    });

    public override string ToString() => Text;

    [GeneratedRegex(@"^(>=|<=|>|<|=)?(.+)$")]
    private static partial Regex Condition();
}
