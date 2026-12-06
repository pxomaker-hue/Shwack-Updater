using System.Text.RegularExpressions;

namespace Shwack.Core.Apps;

/// <summary>
/// Compare des versions de homebrews, dont les formats sont libres ("2.4.0", "v1.4", "16.10", "4.09"…).
/// On extrait la première suite de nombres séparés par des points et on compare composant par composant.
/// </summary>
public static partial class AppVersions
{
    [GeneratedRegex(@"\d+(?:\.\d+)*")]
    private static partial Regex NumbersPattern();

    public static int[]? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = NumbersPattern().Match(text);
        if (!m.Success) return null;

        var parts = new List<int>();
        foreach (var piece in m.Value.Split('.'))
        {
            if (!int.TryParse(piece, out var n)) return null; // nombre trop grand ou invalide
            parts.Add(n);
        }
        return parts.Count == 0 ? null : [.. parts];
    }

    /// <summary>-1 si installée &lt; dernière, 0 si identiques, 1 si installée &gt; dernière ; null si incomparable.</summary>
    public static int? Compare(string? installed, string? latest)
    {
        var a = Parse(installed);
        var b = Parse(latest);
        if (a is null || b is null) return null;

        var n = Math.Max(a.Length, b.Length);
        for (var i = 0; i < n; i++)
        {
            var x = i < a.Length ? a[i] : 0;
            var y = i < b.Length ? b[i] : 0;
            if (x != y) return x < y ? -1 : 1;
        }
        return 0;
    }
}
