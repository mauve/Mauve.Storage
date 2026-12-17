using System;
using System.Text.RegularExpressions;

namespace DocsTool;

/// <summary>Validates and orders documentation version folder names.</summary>
internal static partial class SiteVersion
{
    internal const string Main = "main";
    internal const string Latest = "latest";

    /// <summary>Returns whether a name is a publishable version folder: <c>main</c> or a SemVer 2.0 version without build metadata.</summary>
    internal static bool IsValid(string name) => name == Main || SemVerPattern().IsMatch(name);

    /// <summary>Returns whether a SemVer version has no prerelease suffix.</summary>
    internal static bool IsStable(string name) => name != Main && !name.Contains('-', StringComparison.Ordinal);

    /// <summary>Compares two SemVer versions by precedence.</summary>
    internal static int Compare(string left, string right)
    {
        (string leftCore, string? leftPre) = Split(left);
        (string rightCore, string? rightPre) = Split(right);
        string[] leftParts = leftCore.Split('.');
        string[] rightParts = rightCore.Split('.');
        for (int index = 0; index < 3; index++)
        {
            int compared = CompareNumber(leftParts[index], rightParts[index]);
            if (compared != 0)
            {
                return compared;
            }
        }

        if (leftPre is null || rightPre is null)
        {
            return leftPre is null ? (rightPre is null ? 0 : 1) : -1;
        }

        string[] leftIds = leftPre.Split('.');
        string[] rightIds = rightPre.Split('.');
        for (int index = 0; index < Math.Min(leftIds.Length, rightIds.Length); index++)
        {
            int compared = CompareIdentifier(leftIds[index], rightIds[index]);
            if (compared != 0)
            {
                return compared;
            }
        }

        return leftIds.Length.CompareTo(rightIds.Length);
    }

    private static (string Core, string? Prerelease) Split(string version)
    {
        int dash = version.IndexOf('-', StringComparison.Ordinal);
        return dash < 0 ? (version, null) : (version[..dash], version[(dash + 1)..]);
    }

    private static int CompareIdentifier(string left, string right)
    {
        bool leftNumeric = IsNumeric(left);
        bool rightNumeric = IsNumeric(right);
        return leftNumeric && rightNumeric
            ? CompareNumber(left, right)
            : leftNumeric != rightNumeric ? (leftNumeric ? -1 : 1) : string.CompareOrdinal(left, right);
    }

    private static bool IsNumeric(string value) => value.Length > 0 && value.AsSpan().IndexOfAnyExceptInRange('0', '9') < 0;

    // Numeric identifiers have no leading zeros, so a longer digit string is a larger number of any size.
    private static int CompareNumber(string left, string right)
    {
        int compared = left.Length.CompareTo(right.Length);
        return compared != 0 ? compared : string.CompareOrdinal(left, right);
    }

    [GeneratedRegex(@"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(-(0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*)(\.(0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*))*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex SemVerPattern();
}
