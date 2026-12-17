using System.Net;
using System.Net.Sockets;

namespace DnsCore.Services;

/// <summary>
/// 严格 IP 地址与上游服务器列表校验器。
/// 供 UpstreamSettingsStore 与 ForwardRuleStore 共用，保证校验口径一致。
/// </summary>
public static class IpAddressValidator
{
    public const int MaxUpstreamServers = 16;

    /// <summary>
    /// 严格解析 IP 地址，拒绝 inet_aton 简写（如 "223.5.5" 会被 IPAddress.TryParse 静默解析为 223.5.0.5）。
    /// </summary>
    public static bool TryParseStrict(string value, out IPAddress address)
    {
        address = IPAddress.None;

        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim();
        if (!IPAddress.TryParse(trimmed, out var parsed))
            return false;

        if (parsed.AddressFamily == AddressFamily.InterNetwork)
        {
            var parts = trimmed.Split('.');
            if (parts.Length != 4)
                return false;

            foreach (var part in parts)
            {
                if (part.Length == 0 || part.Length > 3)
                    return false;

                // 拒绝前导零：IPAddress.TryParse 会将 "010" 按八进制解析为 8，导致静默指错上游
                if (part.Length > 1 && part[0] == '0')
                    return false;

                if (!byte.TryParse(part, out _))
                    return false;
            }
        }

        address = parsed;
        return true;
    }

    /// <summary>
    /// 校验上游 DNS 服务器 IP 列表（允许空列表）。
    /// </summary>
    public static SettingsValidation ValidateUpstreamServers(
        IReadOnlyList<string>? servers,
        out IPAddress[] parsed,
        out List<string> normalized,
        bool allowLoopback = false)
    {
        parsed = [];
        normalized = [];

        if (servers is null || servers.Count == 0)
            return SettingsValidation.Ok;

        if (servers.Count > MaxUpstreamServers)
            return SettingsValidation.Fail($"At most {MaxUpstreamServers} upstream servers are allowed");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parsedList = new List<IPAddress>(servers.Count);
        var normalizedList = new List<string>(servers.Count);

        foreach (var raw in servers)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return SettingsValidation.Fail("Upstream server address cannot be empty");

            var trimmed = raw.Trim();

            if (!TryParseStrict(trimmed, out var ip))
                return SettingsValidation.Fail($"Invalid IP address: {trimmed} (a complete IP is required; host names are not supported)");

            var canonical = ip.ToString();
            if (!seen.Add(canonical))
                return SettingsValidation.Fail($"Duplicate upstream server address: {trimmed}");

            var effectiveIp = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
            if ((!allowLoopback && IPAddress.IsLoopback(effectiveIp))
                || effectiveIp.Equals(IPAddress.Any)
                || effectiveIp.Equals(IPAddress.IPv6Any))
            {
                return SettingsValidation.Fail($"Upstream server cannot point to local address {trimmed} because it would create a query loop");
            }

            parsedList.Add(ip);
            normalizedList.Add(canonical);
        }

        parsed = [.. parsedList];
        normalized = normalizedList;
        return SettingsValidation.Ok;
    }
}
