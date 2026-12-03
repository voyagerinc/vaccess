using System.Reflection;

namespace Voyager.Shared;

/// <summary>Version of this Voyager build (VoyagerClientVersion in Directory.Build.props) and version comparison.</summary>
public static class VoyagerVersion
{
    /// <summary>"Major.Minor.Patch" of the running build. Every project built from the same commit reports the same value.</summary>
    public static string Current { get; } = Format(typeof(VoyagerVersion).Assembly.GetName().Version);

    public static string Format(Version? v) => v is null ? "0.0.0" : $"{v.Major}.{Math.Max(0, v.Minor)}.{Math.Max(0, v.Build)}";

    /// <summary>Parses "1.2", "1.2.3", "v1.2.3" or "1.2.3+build"; null when it is not a version.</summary>
    public static Version? Parse(string? text)
    {
        var t = (text ?? string.Empty).Trim().TrimStart('v', 'V');
        var plus = t.IndexOfAny(['+', '-', ' ']);
        if (plus >= 0) t = t[..plus];
        if (!Version.TryParse(t, out var v)) return null;
        return new Version(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build));
    }

    public static bool IsValid(string? text) => Parse(text) is not null;

    /// <summary>True when <paramref name="candidate"/> is a higher version than <paramref name="installed"/>.
    /// An unreadable installed version counts as older; an unreadable candidate is never newer.</summary>
    public static bool IsNewer(string? candidate, string? installed)
    {
        var c = Parse(candidate);
        if (c is null) return false;
        var i = Parse(installed);
        return i is null || c > i;
    }

    public static string Normalize(string? text) => Format(Parse(text));
}
