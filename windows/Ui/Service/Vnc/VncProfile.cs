// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;

namespace _1RM.Service.Vnc;

public sealed record VncProfile
{
    public string Id { get; init; } = Guid.NewGuid().ToString("D");
    public string Name { get; init; } = "";
    public string ConnectionMode { get; init; } = "direct";
    public string Host { get; init; } = "";
    public int Port { get; init; } = 5900;
    public string? SshProfileId { get; init; }
    public string Username { get; init; } = "";
    public string TargetOs { get; init; } = "generic";
    public bool ViewOnly { get; init; }
    public string ScaleMode { get; init; } = "fit";
    public string QualityPreset { get; init; } = "auto";
    public bool ClipboardSync { get; init; }
    public string InputMode { get; init; } = "touch";
    public string Group { get; init; } = "";
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public int SortOrder { get; init; }
    public bool Tunneled => ConnectionMode == "ssh_tunnel";
    public string Address => Host.Contains(':') ? $"[{Host}]:{Port}" : $"{Host}:{Port}";
    public string OsLabel => TargetOs switch { "ios" => "iPhone", "macos" => "macOS", "linux" => "Linux", _ => "通用" };
    internal string Binding => string.Join("\0", ConnectionMode, Host, Port.ToString(System.Globalization.CultureInfo.InvariantCulture), SshProfileId ?? "", Username);
    internal static bool Uuid(string? v) => Guid.TryParseExact(v, "D", out var id) && id.ToString("D") == v;
    internal static IReadOnlyList<VncProfile> Sort(IEnumerable<VncProfile> rows) =>
        rows.OrderBy(p => p.SortOrder).ThenBy(p => p.Id, StringComparer.Ordinal).ToArray();

    private static bool ValidHost(string? host)
    {
        if (host is not { Length: >= 1 and <= 253 }) return false;
        if (host.Contains(':')) return Regex.IsMatch(host, @"\A[A-Fa-f0-9:.]+\z") && IPAddress.TryParse(host, out _);
        var name = host.EndsWith('.') ? host[..^1] : host;
        return name.Split('.').All(label => Regex.IsMatch(label, @"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\z"));
    }

    public void Validate()
    {
        static bool Text(string value, int max) => value != null && value.Length <= max && !value.Any(char.IsControl);
        if (!Uuid(Id) || string.IsNullOrWhiteSpace(Name) || !Text(Name, 128)
            || ConnectionMode is not ("direct" or "ssh_tunnel") || (Tunneled ? !Uuid(SshProfileId) : SshProfileId != null)
            || !ValidHost(Host) || Port is < 1 or > 65535 || !Text(Username, 128)
            || TargetOs is not ("generic" or "ios" or "macos" or "linux")
            || ScaleMode is not ("fit" or "fill" or "original")
            || QualityPreset is not ("auto" or "balanced" or "high" or "low")
            || InputMode is not ("touch" or "trackpad") || SortOrder is < 0 or > 1_000_000
            || !Text(Group, 128) || Tags.Count > 32 || Tags.Any(t => string.IsNullOrWhiteSpace(t) || !Text(t, 64)))
            throw new FormatException("VNC 设备配置无效，请检查地址、端口、名称与 SSH 主机。");
    }
}
