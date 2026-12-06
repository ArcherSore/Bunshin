namespace Gui.Infrastructure;

// Aligned with UpdateEngine's SemVer rules: below 1.0.0, a prerelease other than beta/rc, or a non-SemVer placeholder
// such as DEBUG_VERSION is a debug version. Updates and telemetry share this one rule.
internal static class ReleaseVersion
{
    internal static bool IsDebug(string? version, bool emptyIsDevelopment = false)
    {
        if (string.IsNullOrWhiteSpace(version)) {
            return emptyIsDevelopment;
        }
        var text = version.Trim();
        if (text[0] is 'v' or 'V') {
            text = text[1..];
        }
        var plus = text.IndexOf('+');
        if (plus >= 0) {
            var metadata = text[(plus + 1)..];
            if (metadata.Contains('+') || !IsValidVersionIdentifiers(metadata, disallowLeadingZeroNumber: false)) {
                return true;
            }
            text = text[..plus];
        }
        string[]? prerelease = null;
        var dash = text.IndexOf('-');
        if (dash >= 0) {
            var pre = text[(dash + 1)..];
            if (!IsValidVersionIdentifiers(pre, disallowLeadingZeroNumber: true)) {
                return true;
            }
            prerelease = pre.Split('.');
            text = text[..dash];
        }
        var core = text.Split('.');
        if (core.Length != 3 || !core.All(part => IsAsciiDigits(part) && (part.Length == 1 || part[0] != '0'))) {
            return true;
        }
        if (core[0] == "0") {
            return true;
        }
        return prerelease is not null && !IsBetaOrRcPrerelease(prerelease);
    }

    private static bool IsAsciiDigits(string value) => value.Length > 0 && value.All(char.IsAsciiDigit);

    private static bool IsValidVersionIdentifiers(string value, bool disallowLeadingZeroNumber) =>
        value.Split('.').All(part => part.Length > 0
            && part.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            && !(disallowLeadingZeroNumber && IsAsciiDigits(part) && part.Length > 1 && part[0] == '0'));

    private static bool IsBetaOrRcPrerelease(string[] prerelease)
    {
        var head = prerelease[0];
        var prefixLength = head.StartsWith("beta", StringComparison.OrdinalIgnoreCase) ? 4
            : head.StartsWith("rc", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
        if (prefixLength == 0 || (head.Length > prefixLength && !IsAsciiDigits(head[prefixLength..]))) {
            return false;
        }
        return prerelease.Skip(1).All(IsAsciiDigits);
    }
}
