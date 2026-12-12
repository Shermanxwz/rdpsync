// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
namespace _1RM.Service.Ssh;
internal sealed record SshEndpoint
{
    internal string Host { get; }
    internal int Port { get; }
    private SshEndpoint(string host, int port) => (Host, Port) = (host, port);
    internal static SshEndpoint Parse(string host, int port)
    {
        if (port is < 1 or > 65535 || string.IsNullOrEmpty(host) || host.Length > 254)
            throw new ArgumentException("Invalid SSH endpoint.");
        if (host[0] == '[' && host[^1] == ']')
        {
            host = host[1..^1];
            if (!host.Contains(':')) throw new ArgumentException("Invalid SSH endpoint.");
        }
        if (host.Contains(':'))
        {
            if (host.Contains('%') || !IPAddress.TryParse(host, out var ip) || ip.AddressFamily != AddressFamily.InterNetworkV6)
                throw new ArgumentException("Invalid SSH endpoint.");
            return new SshEndpoint(ip.ToString(), port);
        }
        // Preserve the trailing dot: an absolute DNS name must not gain a DNS search suffix.
        var dns = host.EndsWith(".", StringComparison.Ordinal) ? host[..^1] : host;
        foreach (var label in dns.Split('.'))
        {
            if (label.Length is < 1 or > 63 || label[0] == '-' || label[^1] == '-')
                throw new ArgumentException("Invalid SSH endpoint.");
            foreach (var c in label)
                if (!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-'))
                    throw new ArgumentException("Invalid SSH endpoint.");
        }
        if (IPAddress.TryParse(host, out var v4) && v4.AddressFamily == AddressFamily.InterNetwork &&
            !string.Equals(v4.ToString(), host, StringComparison.Ordinal))
            throw new ArgumentException("Invalid SSH endpoint.");
        return new SshEndpoint(host.ToLowerInvariant(), port);
    }
    internal string Label => Host.Contains(':')
        ? $"[{Host}]:{Port.ToString(CultureInfo.InvariantCulture)}"
        : $"{Host}:{Port.ToString(CultureInfo.InvariantCulture)}";
}
internal interface ISshHostPins
{
    string? Read(SshEndpoint endpoint);
    void SaveFirst(SshEndpoint endpoint, string fingerprint);
}
internal sealed class SshHostTrustException(string message) : InvalidOperationException(message) { }
