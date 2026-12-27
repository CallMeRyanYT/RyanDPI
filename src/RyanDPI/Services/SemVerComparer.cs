using System.Text.RegularExpressions;

namespace RyanDPI.Services
{
    /// <summary>
    /// Strict Semantic Versioning (SemVer 2.0.0) + letter hotfix parser and comparator
    /// (supports both feature releases like 4.4.5 / 4.4.6 and fix releases like 4.4.5a / 4.4.5b,
    /// where 4.4.5-beta.1 &lt; 4.4.5 &lt; 4.4.5a &lt; 4.4.5b &lt; ... &lt; 4.4.5z &lt; 4.4.6).
    /// Also maps cleanly to/from 4-part Windows PE System.Version (4.4.5.0 = 4.4.5, 4.4.5.1 = 4.4.5a, etc.).
    /// </summary>
    public readonly record struct SemVer(int Major, int Minor, int Patch, string? PreRelease = null, char? HotfixLetter = null) : IComparable<SemVer>
    {
        private static readonly Regex AssetVersionRegex = new(
            @"(?:^|[-_vV])(\d+\.\d+\.\d+[a-zA-Z]?(?:-[0-9A-Za-z.-]+)?)(?=\.(?:exe|zip|apk|ipa|msi)$|[-_.])",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public int HotfixRank
        {
            get
            {
                if (!HotfixLetter.HasValue) return 0;
                char lower = char.ToLowerInvariant(HotfixLetter.Value);
                return (lower >= 'a' && lower <= 'z') ? (lower - 'a') + 1 : 0;
            }
        }

        public static char? RevisionToHotfixLetter(int revision) =>
            revision >= 1 && revision <= 26 ? (char)('a' + (revision - 1)) : null;

        public static SemVer FromSystemVersion(Version v)
        {
            int maj = Math.Max(0, v.Major);
            int min = Math.Max(0, v.Minor);
            int pat = Math.Max(0, v.Build);
            int rev = Math.Max(0, v.Revision);
            return new SemVer(maj, min, pat, PreRelease: null, HotfixLetter: RevisionToHotfixLetter(rev));
        }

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
            char? hotfixLetter = null;

            if (parts.Length >= 2 && (!int.TryParse(parts[1], out minor) || minor < 0)) return false;

            if (parts.Length >= 3)
            {
                var p3 = parts[2];
                if (p3.Length >= 2 && char.IsAsciiLetter(p3[^1]))
                {
                    hotfixLetter = char.ToLowerInvariant(p3[^1]);
                    p3 = p3[..^1];
                }
                if (!int.TryParse(p3, out patch) || patch < 0) return false;
            }

            if (parts.Length == 4)
            {
                if (!int.TryParse(parts[3], out int rev) || rev < 0) return false;
                if (!hotfixLetter.HasValue && rev >= 1 && rev <= 26)
                {
                    hotfixLetter = RevisionToHotfixLetter(rev);
                }
            }

            version = new SemVer(major, minor, patch, preRelease, hotfixLetter);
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
            c = HotfixRank.CompareTo(other.HotfixRank);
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

        public Version ToSystemVersion() =>
            HotfixRank > 0 ? new Version(Major, Minor, Patch, HotfixRank) : new Version(Major, Minor, Patch);

        public override string ToString()
        {
            var suffix = HotfixLetter.HasValue ? char.ToLowerInvariant(HotfixLetter.Value).ToString() : string.Empty;
            var baseStr = $"{Major}.{Minor}.{Patch}{suffix}";
            return string.IsNullOrEmpty(PreRelease) ? baseStr : $"{baseStr}-{PreRelease}";
        }

        public static bool operator >(SemVer a, SemVer b) => a.CompareTo(b) > 0;
        public static bool operator <(SemVer a, SemVer b) => a.CompareTo(b) < 0;
        public static bool operator >=(SemVer a, SemVer b) => a.CompareTo(b) >= 0;
        public static bool operator <=(SemVer a, SemVer b) => a.CompareTo(b) <= 0;
    }
}
