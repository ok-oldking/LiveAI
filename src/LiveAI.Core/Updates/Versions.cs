namespace LiveAI.Core.Updates;

/// <summary>Comparing release versions: "1.2.3", "v1.2.3" and "1.2.3-beta.1" all parse.</summary>
public static class Versions
{
    /// <summary>"v1.2.3" and "V1.2.3" become "1.2.3"; null becomes "".</summary>
    public static string Normalize(string? raw) => string.IsNullOrWhiteSpace(raw) ? "" : raw.Trim().TrimStart('v', 'V');

    /// <summary>Negative when <paramref name="a"/> is older. A prerelease sorts before its release.</summary>
    public static int Compare(string? a, string? b)
    {
        var parsedA = TryParse(a, out var versionA, out var preA);
        var parsedB = TryParse(b, out var versionB, out var preB);
        // An unparseable version is treated as the oldest, so a bad tag never triggers an update.
        if (!parsedA || !parsedB) return parsedA.CompareTo(parsedB);

        var compared = versionA.CompareTo(versionB);
        if (compared != 0) return compared;
        if (preA.Length == 0 || preB.Length == 0) return preB.Length.CompareTo(preA.Length);
        return string.Compare(preA, preB, StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryParse(string? raw, out Version version, out string prerelease)
    {
        version = new Version(0, 0, 0);
        prerelease = "";
        var text = Normalize(raw);

        var plus = text.IndexOf('+'); // the SDK appends "+<commit>" to the informational version
        if (plus >= 0) text = text[..plus];
        var dash = text.IndexOf('-');
        if (dash >= 0)
        {
            prerelease = text[(dash + 1)..];
            text = text[..dash];
        }

        if (!Version.TryParse(text.Contains('.') ? text : text + ".0", out var parsed)) return false;
        version = new Version(parsed.Major, parsed.Minor, Math.Max(parsed.Build, 0), Math.Max(parsed.Revision, 0));
        return true;
    }
}
