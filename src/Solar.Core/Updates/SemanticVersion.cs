using System.Globalization;
using System.Text.RegularExpressions;

namespace Solar.Core.Updates;

/// <summary>
/// 轻量 SemVer 2.0.0 版本号实现，用于对比 GitHub Releases 的 tag（如 <c>v0.2.3-beta</c>）。
/// 支持可选前导 <c>v</c>、三段数字主版本、点分预发布标签，以及自动忽略 <c>+build</c> 构建元数据。
/// </summary>
public sealed partial class SemanticVersion : IComparable<SemanticVersion>, IEquatable<SemanticVersion>
{
    private static readonly Regex Pattern = VersionRegex();

    public SemanticVersion(int major, int minor, int patch, string? prerelease = null)
    {
        if (major < 0 || minor < 0 || patch < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(major), "版本号主/次/修订号不能为负数。");
        }

        Major = major;
        Minor = minor;
        Patch = patch;
        Prerelease = string.IsNullOrWhiteSpace(prerelease) ? null : prerelease.Trim();
    }

    public int Major { get; }
    public int Minor { get; }
    public int Patch { get; }
    public string? Prerelease { get; }

    public bool IsPrerelease => !string.IsNullOrEmpty(Prerelease);

    public static bool TryParse(string? input, out SemanticVersion? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var match = Pattern.Match(input.Trim());
        if (!match.Success)
        {
            return false;
        }

        if (!int.TryParse(match.Groups["major"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            || !int.TryParse(match.Groups["minor"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var minor)
            || !int.TryParse(match.Groups["patch"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var patch))
        {
            return false;
        }

        var preGroup = match.Groups["pre"];
        string? prerelease = null;
        if (preGroup.Success)
        {
            var segments = preGroup.Value.Split('.');
            if (segments.Any(string.IsNullOrWhiteSpace))
            {
                return false;
            }

            prerelease = preGroup.Value;
        }

        version = new SemanticVersion(major, minor, patch, prerelease);
        return true;
    }

    public static SemanticVersion Parse(string input) =>
        TryParse(input, out var version) && version is not null
            ? version
            : throw new FormatException($"无法解析语义化版本号: '{input}'");

    public int CompareTo(SemanticVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        var result = Major.CompareTo(other.Major);
        if (result != 0) return result;

        result = Minor.CompareTo(other.Minor);
        if (result != 0) return result;

        result = Patch.CompareTo(other.Patch);
        if (result != 0) return result;

        // SemVer 2.0.0：无预发布标签的正式版 > 同版本号的预发布版
        if (!IsPrerelease && !other.IsPrerelease) return 0;
        if (!IsPrerelease) return 1;
        if (!other.IsPrerelease) return -1;

        var leftParts = Prerelease!.Split('.');
        var rightParts = other.Prerelease!.Split('.');
        var count = Math.Min(leftParts.Length, rightParts.Length);

        for (var i = 0; i < count; i++)
        {
            var cmp = CompareIdentifier(leftParts[i], rightParts[i]);
            if (cmp != 0)
            {
                return cmp;
            }
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }

    private static int CompareIdentifier(string left, string right)
    {
        var leftIsNum = ulong.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out var leftNum);
        var rightIsNum = ulong.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out var rightNum);

        if (leftIsNum && rightIsNum)
        {
            return leftNum.CompareTo(rightNum);
        }

        // 数字标识符优先级始终低于非数字标识符
        if (leftIsNum) return -1;
        if (rightIsNum) return 1;

        return string.CompareOrdinal(left, right);
    }

    public bool Equals(SemanticVersion? other) =>
        other is not null
        && Major == other.Major
        && Minor == other.Minor
        && Patch == other.Patch
        && string.Equals(Prerelease, other.Prerelease, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is SemanticVersion other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Major, Minor, Patch, Prerelease);

    public override string ToString() =>
        IsPrerelease
            ? $"{Major}.{Minor}.{Patch}-{Prerelease}"
            : $"{Major}.{Minor}.{Patch}";

    public static bool operator ==(SemanticVersion? left, SemanticVersion? right) => Equals(left, right);
    public static bool operator !=(SemanticVersion? left, SemanticVersion? right) => !Equals(left, right);
    public static bool operator <(SemanticVersion? left, SemanticVersion? right) =>
        left is null ? right is not null : left.CompareTo(right) < 0;
    public static bool operator <=(SemanticVersion? left, SemanticVersion? right) =>
        left is null || left.CompareTo(right) <= 0;
    public static bool operator >(SemanticVersion? left, SemanticVersion? right) =>
        left is not null && left.CompareTo(right) > 0;
    public static bool operator >=(SemanticVersion? left, SemanticVersion? right) =>
        left is null ? right is null : left.CompareTo(right) >= 0;

    [GeneratedRegex(
        @"^[vV]?(?<major>0|[1-9]\d*)\.(?<minor>0|[1-9]\d*)\.(?<patch>0|[1-9]\d*)(?:-(?<pre>[0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?$",
        RegexOptions.CultureInvariant)]
    private static partial Regex VersionRegex();
}
