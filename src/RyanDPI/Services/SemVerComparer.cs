using System.Text.RegularExpressions;

namespace RyanDPI.Services
{
    /// <summary>
    /// Strict Semantic Versioning (SemVer 2.0.0) parser and comparator used by the Desktop auto-updater
    /// to prevent infinite update loops caused by leading 'v' prefixes, build metadata (+...),
    /// pre-release tags (-beta.1), or mismatched asset versions.
    /// </summary>
    public readonly record struct SemVer(int Major, int Minor, int Patch, string? PreRelease = null) : IComparable<SemVer>
    {
        private static readonly Regex AssetVersionRegex = new(
            @"(?:^|[-_vV])(\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?)(?=\.(?:exe|zip|apk|ipa|msi)$|[-_.])",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static bool TryParse(string? raw, out SemVer version)
        {
            version = default;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            var s = raw.Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            {
                s = s[1..].Trim();
            }

            // Strip build metadata (+...) per SemVer 2.0.0 (build metadata does not affect precedence)
            int plusIdx = s.IndexOf('+');
            if (plusIdx >= 0)
            {
                s = s[..plusIdx];
            }

            string? preRelease = null;
            int dashIdx = s.IndexOf('-');
            if (dashIdx >= 0)
            {
                preRelease = s[(dashIdx + 1)..].Trim();
                if (string.IsNullOrEmpty(preRelease)) return false;
                s = s[..dashIdx];
            }

            var parts = s.Split('.');
            if (parts.Length < 1 || parts.Length > 4) return false;

            if (!int.TryParse(parts[0], out int major) || major < 0) return false;
            int minor = 0;
            int patch = 0;
            if (parts.Length >= 2 && (!int.TryParse(parts[1], out minor) || minor < 0)) return false;
            if (parts.Length >= 3 && (!int.TryParse(parts[2], out patch) || patch < 0)) return false;
            if (parts.Length == 4 && (!int.TryParse(parts[3], out int rev) || rev < 0)) return false;

            version = new SemVer(major, minor, patch, preRelease);
            return true;
        }

        public static SemVer? ExtractVersionFromAssetName(string? assetName)
        {
            if (string.IsNullOrWhiteSpace(assetName)) return null;
            var m = AssetVersionRegex.Match(assetName.Trim());
            if (!m.Success) return null;
            return TryParse(m.Groups[1].Value, out var parsed) ? parsed : null;
        }

        public static bool IsRemoteNewer(string? remoteRaw, string? installedRaw)
        {
            if (!TryParse(remoteRaw, out var remote)) return false;
            if (!TryParse(installedRaw, out var installed)) return false;
            return remote.CompareTo(installed) > 0;
        }

        public int CompareTo(SemVer other)
        {
            int c = Major.CompareTo(other.Major);
            if (c != 0) return c;
            c = Minor.CompareTo(other.Minor);
            if (c != 0) return c;
            c = Patch.CompareTo(other.Patch);
            if (c != 0) return c;

            // Per SemVer 2.0.0: a normal version has higher precedence than a pre-release version (1.2.0 > 1.2.0-rc.1)
            bool thisPre = !string.IsNullOrEmpty(PreRelease);
            bool otherPre = !string.IsNullOrEmpty(other.PreRelease);
            if (!thisPre && !otherPre) return 0;
            if (!thisPre && otherPre) return 1;
            if (thisPre && !otherPre) return -1;

            var aIds = PreRelease!.Split('.');
            var bIds = other.PreRelease!.Split('.');
            int len = Math.Min(aIds.Length, bIds.Length);
            for (int i = 0; i < len; i++)
            {
                bool aNum = int.TryParse(aIds[i], out int ai);
                bool bNum = int.TryParse(bIds[i], out int bi);
                if (aNum && bNum)
                {
                    int nc = ai.CompareTo(bi);
                    if (nc != 0) return nc;
                }
                else if (aNum != bNum)
                {
                    // Numeric identifiers always have lower precedence than non-numeric identifiers
                    return aNum ? -1 : 1;
                }
                else
                {
                    int sc = string.CompareOrdinal(aIds[i], bIds[i]);
                    if (sc != 0) return sc;
                }
            }
            return aIds.Length.CompareTo(bIds.Length);
        }

        public Version ToSystemVersion() => new(Major, Minor, Patch);

        public override string ToString() =>
            string.IsNullOrEmpty(PreRelease) ? $"{Major}.{Minor}.{Patch}" : $"{Major}.{Minor}.{Patch}-{PreRelease}";

        public static bool operator >(SemVer a, SemVer b) => a.CompareTo(b) > 0;
        public static bool operator <(SemVer a, SemVer b) => a.CompareTo(b) < 0;
        public static bool operator >=(SemVer a, SemVer b) => a.CompareTo(b) >= 0;
        public static bool operator <=(SemVer a, SemVer b) => a.CompareTo(b) <= 0;
    }
}
