using System.Net;

namespace DnsCore.Models;

/// <summary>
/// 域名转发规则（条件转发 / 泛域名放行）。
/// 命中后跳过本地泛域名与本地 NODATA，直接转发至指定上游或全局上游。
/// </summary>
public sealed class DomainForwardRule
{
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// 匹配的域名，支持精确域名（sub.example.com）或前导泛域名（*.cloud.example.com）。
    /// </summary>
    public string Domain { get; set; } = string.Empty;

    /// <summary>
    /// 规则专属上游 DNS 服务器 IP 列表；为空表示复用全局上游 DNS。
    /// </summary>
    public List<string> UpstreamDnsServers { get; set; } = [];

    /// <summary>
    /// 是否启用该规则；停用后保留配置但不参与查询匹配。
    /// </summary>
    public bool Enabled { get; set; } = true;

    public string? Remark { get; set; }

    public DomainForwardRule Clone() => new()
    {
        Id = Id,
        Domain = Domain,
        UpstreamDnsServers = [.. UpstreamDnsServers],
        Enabled = Enabled,
        Remark = Remark
    };
}

/// <summary>
/// 查询命中某条启用转发规则后的结果快照。
/// </summary>
public sealed record ForwardRuleMatch(
    DomainForwardRule Rule,
    int Specificity,
    IPAddress[] ParsedServers);
