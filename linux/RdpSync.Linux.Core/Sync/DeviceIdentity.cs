// SPDX-License-Identifier: GPL-3.0-only
using System.Globalization;
using System.Text;

namespace RdpSync.Linux.Core.Sync;

/// <summary>
/// Exact bit-for-bit port of com.rdp.sync.security.DeviceIdentity from rdpsync-android & Windows.
/// Length-delimited identity prevents ':' collisions and deliberately excludes display names.
/// </summary>
public static class DeviceIdentity
{
    public static string BuildStableIdentity(
        string? host,
        int port,
        string? username,
        string? domain = "",
        string? rdpServerName = "")
    {
        string[] parts =
        {
            (host ?? string.Empty).Trim().ToLowerInvariant(),
            port.ToString(CultureInfo.InvariantCulture),
            (username ?? string.Empty).Trim(),
            (domain ?? string.Empty).Trim(),
            (rdpServerName ?? string.Empty).Trim().ToLowerInvariant()
        };

        var sb = new StringBuilder(64);
        foreach (var part in parts)
        {
            sb.Append(part.Length.ToString(CultureInfo.InvariantCulture))
              .Append(':')
              .Append(part);
        }
        return sb.ToString();
    }

    public static string BuildCredentialContext(
        string? host,
        int port,
        string? username,
        string? domain = "",
        string? rdpServerName = "")
    {
        return "rdpsync/device/v1/" + BuildStableIdentity(host, port, username, domain, rdpServerName);
    }
}
