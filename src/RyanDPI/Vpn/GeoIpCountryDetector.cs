using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RyanDPI.Models;

namespace RyanDPI.Vpn
{
    public sealed class GeoIpInfo
    {
        public string Ip { get; set; } = string.Empty;
        public string CountryCode { get; set; } = "XX";
        public string CountryName { get; set; } = "Unknown";
        public string City { get; set; } = string.Empty;
        public string Isp { get; set; } = string.Empty;
        public DateTime CachedAtUtc { get; set; } = DateTime.UtcNow;
    }

    public static class GeoIpCountryDetector
    {
        private static readonly Dictionary<string, string> CountryNames = new(StringComparer.OrdinalIgnoreCase)
        {
            ["NL"] = "Netherlands",
            ["US"] = "United States",
            ["PL"] = "Poland",
            ["CH"] = "Switzerland",
            ["DE"] = "Germany",
            ["GB"] = "United Kingdom",
            ["UK"] = "United Kingdom",
            ["JP"] = "Japan",
            ["FR"] = "France",
            ["TR"] = "Türkiye",
            ["BR"] = "Brazil",
            ["RU"] = "Russia",
            ["CA"] = "Canada",
            ["SE"] = "Sweden",
            ["NO"] = "Norway",
            ["FI"] = "Finland",
            ["RO"] = "Romania",
            ["SG"] = "Singapore",
            ["AU"] = "Australia",
            ["ES"] = "Spain",
            ["IT"] = "Italy",
            ["AT"] = "Austria",
            ["BE"] = "Belgium",
            ["CZ"] = "Czechia",
            ["DK"] = "Denmark",
            ["IE"] = "Ireland",
            ["KR"] = "South Korea",
            ["HK"] = "Hong Kong",
            ["TW"] = "Taiwan",
            ["MX"] = "Mexico",
            ["AR"] = "Argentina",
            ["UA"] = "Ukraine",
            ["IS"] = "Iceland",
            ["LU"] = "Luxembourg",
            ["BG"] = "Bulgaria",
            ["MD"] = "Moldova",
            ["XX"] = "Custom / Unknown"
        };

        private static readonly object CacheLock = new();
        private static Dictionary<string, GeoIpInfo>? _cache;

        private static string CacheFilePath =>
            Path.Combine(RyanDpiSettings.RyanPrivacyDataDirectory, "geoip-cache.json");

        public static string GetFlagEmoji(string? countryCode)
        {
            if (string.IsNullOrWhiteSpace(countryCode) || countryCode.Length != 2) return "🌐";
            var cc = countryCode.ToUpperInvariant();
            if (cc == "UK") cc = "GB";
            if (cc[0] < 'A' || cc[0] > 'Z' || cc[1] < 'A' || cc[1] > 'Z') return "🌐";
            // Regional Indicator Symbols U+1F1E6..U+1F1FF
            int first = 0x1F1E6 + (cc[0] - 'A');
            int second = 0x1F1E6 + (cc[1] - 'A');
            return char.ConvertFromUtf32(first) + char.ConvertFromUtf32(second);
        }

        public static string GetCountryName(string? countryCode)
        {
            if (string.IsNullOrWhiteSpace(countryCode)) return "Unknown";
            var cc = countryCode.Trim().ToUpperInvariant();
            if (cc == "UK") cc = "GB";
            return CountryNames.TryGetValue(cc, out var name) ? name : cc;
        }

        /// <summary>
        /// Instant offline country & server detection from WireGuard comments (e.g. "# NL-FREE#16")
        /// or filenames (e.g. "vm_nl.conf", "pl-free-01.conf", "de_home.conf").
        /// </summary>
        public static (string CountryCode, string CountryName, string ServerLabel) DetectOffline(
            ParsedWireGuardConfig parsed,
            string? fallbackFileName = null)
        {
            string serverLabel = parsed.DetectedServerTag;
            string code = "XX";

            // 1. Check detected server tag (e.g. NL-FREE#16 -> NL)
            if (!string.IsNullOrEmpty(serverLabel) && serverLabel.Length >= 2)
            {
                var prefix = serverLabel[..2].ToUpperInvariant();
                if (CountryNames.ContainsKey(prefix))
                {
                    code = prefix == "UK" ? "GB" : prefix;
                }
            }

            // 2. Scan comments for known country codes or full country names
            if (code == "XX")
            {
                foreach (var c in parsed.Comments)
                {
                    code = ExtractCodeFromText(c);
                    if (code != "XX") break;
                }
            }

            // 3. Scan filename tokens (e.g. vm_nl.conf, nl-free-16.conf, us_west.conf)
            var fname = Path.GetFileNameWithoutExtension(fallbackFileName ?? parsed.SourceFileName);
            if (code == "XX" && !string.IsNullOrWhiteSpace(fname))
            {
                code = ExtractCodeFromText(fname);
            }

            if (string.IsNullOrEmpty(serverLabel))
            {
                serverLabel = !string.IsNullOrWhiteSpace(parsed.DetectedKeyComment)
                    ? parsed.DetectedKeyComment
                    : (!string.IsNullOrWhiteSpace(fname) ? fname : parsed.EndpointHost);
            }

            return (code, GetCountryName(code), serverLabel);
        }

        private static string ExtractCodeFromText(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "XX";

            // Match explicit full country names first (e.g. "NetherlandsRyanVPN")
            foreach (var kv in CountryNames)
            {
                if (kv.Key == "XX" || kv.Key == "UK") continue;
                if (text.Contains(kv.Value, StringComparison.OrdinalIgnoreCase))
                {
                    return kv.Key;
                }
            }

            // Match 2-letter token separated by start/end/_/-/space (e.g. "vm_nl_bak", "PL-FREE#1", "ch_zurich")
            var matches = Regex.Matches(text.ToUpperInvariant(), @"(?:^|[_\-\s\.])([A-Z]{2})(?:$|[_\-\s\.#0-9])");
            foreach (Match m in matches)
            {
                var token = m.Groups[1].Value;
                if (token is "VM" or "FF" or "WG" or "IP" or "V4" or "V6" or "ON") continue;
                if (CountryNames.ContainsKey(token))
                {
                    return token == "UK" ? "GB" : token;
                }
            }

            return "XX";
        }

        public static async Task<GeoIpInfo?> LookupEndpointCachedAsync(string endpointHost, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(endpointHost)) return null;

            string ipStr = endpointHost.Trim().Trim('[', ']');
            if (!IPAddress.TryParse(ipStr, out _))
            {
                try
                {
                    var addrs = await System.Net.Dns.GetHostAddressesAsync(ipStr, ct);
                    ipStr = addrs.FirstOrDefault()?.ToString() ?? ipStr;
                }
                catch
                {
                    return null;
                }
            }

            lock (CacheLock)
            {
                var cache = LoadCacheLocked();
                if (cache.TryGetValue(ipStr, out var existing) &&
                    (DateTime.UtcNow - existing.CachedAtUtc).TotalDays < 30)
                {
                    return existing;
                }
            }

            var fetched = await FetchPublicGeoIpAsync(ipStr, proxyEndpoint: null, ct: ct);
            if (fetched != null)
            {
                lock (CacheLock)
                {
                    var cache = LoadCacheLocked();
                    cache[ipStr] = fetched;
                    SaveCacheLocked(cache);
                }
            }
            return fetched;
        }

        /// <summary>
        /// Queries public IP, Country, City, and ISP directly or through a local SOCKS5 proxy (e.g. 127.0.0.1:25344)
        /// for live Diagnostics & Leak Checker.
        /// </summary>
        public static async Task<GeoIpInfo?> FetchPublicGeoIpAsync(
            string? targetIp = null,
            string? proxyEndpoint = null,
            CancellationToken ct = default)
        {
            try
            {
                var handler = new SocketsHttpHandler
                {
                    AllowAutoRedirect = true,
                    ConnectTimeout = TimeSpan.FromSeconds(5)
                };
                if (!string.IsNullOrWhiteSpace(proxyEndpoint))
                {
                    handler.UseProxy = true;
                    handler.Proxy = new WebProxy($"socks5://{proxyEndpoint}");
                }
                else
                {
                    handler.UseProxy = false;
                }

                using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(7) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd($"RyanPrivacy/{Services.AutoUpdateService.GetCurrentVersionString()}");

                var pathPart = string.IsNullOrWhiteSpace(targetIp) ? "" : Uri.EscapeDataString(targetIp);

                // Primary: ipwho.is (HTTPS, free, no API key)
                try
                {
                    var json = await http.GetStringAsync($"https://ipwho.is/{pathPart}", ct);
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("success", out var succ) && succ.GetBoolean())
                    {
                        var cc = root.TryGetProperty("country_code", out var cEl) ? cEl.GetString() ?? "XX" : "XX";
                        var cn = root.TryGetProperty("country", out var cnEl) ? cnEl.GetString() ?? GetCountryName(cc) : GetCountryName(cc);
                        var city = root.TryGetProperty("city", out var ciEl) ? ciEl.GetString() ?? "" : "";
                        var ip = root.TryGetProperty("ip", out var ipEl) ? ipEl.GetString() ?? (targetIp ?? "") : (targetIp ?? "");
                        var isp = "";
                        if (root.TryGetProperty("connection", out var conn) && conn.TryGetProperty("isp", out var ispEl))
                        {
                            isp = ispEl.GetString() ?? "";
                        }
                        return new GeoIpInfo
                        {
                            Ip = ip,
                            CountryCode = cc.ToUpperInvariant(),
                            CountryName = cn,
                            City = city,
                            Isp = isp,
                            CachedAtUtc = DateTime.UtcNow
                        };
                    }
                }
                catch { }

                // Fallback: Cloudflare trace (only for own public IP check when targetIp is null)
                if (string.IsNullOrWhiteSpace(targetIp))
                {
                    var trace = await http.GetStringAsync("https://1.1.1.1/cdn-cgi/trace", ct);
                    string ip = "", loc = "XX";
                    foreach (var line in trace.Split('\n'))
                    {
                        if (line.StartsWith("ip=")) ip = line[3..].Trim();
                        else if (line.StartsWith("loc=")) loc = line[4..].Trim().ToUpperInvariant();
                    }
                    if (!string.IsNullOrEmpty(ip))
                    {
                        return new GeoIpInfo
                        {
                            Ip = ip,
                            CountryCode = loc,
                            CountryName = GetCountryName(loc),
                            CachedAtUtc = DateTime.UtcNow
                        };
                    }
                }
            }
            catch { }

            return null;
        }

        private static Dictionary<string, GeoIpInfo> LoadCacheLocked()
        {
            if (_cache != null) return _cache;
            _cache = new Dictionary<string, GeoIpInfo>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(CacheFilePath))
                {
                    var json = File.ReadAllText(CacheFilePath);
                    var loaded = JsonSerializer.Deserialize<Dictionary<string, GeoIpInfo>>(json);
                    if (loaded != null)
                    {
                        _cache = new Dictionary<string, GeoIpInfo>(loaded, StringComparer.OrdinalIgnoreCase);
                    }
                }
            }
            catch { }
            return _cache;
        }

        private static void SaveCacheLocked(Dictionary<string, GeoIpInfo> cache)
        {
            try
            {
                Directory.CreateDirectory(RyanDpiSettings.RyanPrivacyDataDirectory);
                var json = JsonSerializer.Serialize(cache, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(CacheFilePath, json, new UTF8Encoding(false));
            }
            catch { }
        }
    }
}
