// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;

namespace _1RM.View.Host.ProtocolHosts;

/// <summary>Loads only exact pinned embedded bytes. No filesystem fallback, network download, or installer.</summary>
internal sealed class SshTerminalEmbeddedAssets
{
    internal const string ArchiveIntegrity =
        "sha512-hqJHYaQb5OptNunnyAnkHyM8aCjZ1MEIDTQu1iIbbTD/xops91NB5yq1ZK/dC2JDbVWtF23zUtl9JE2NqwT87A==";
    internal const string UpstreamVersion = "@xterm/xterm@5.5.0";
    internal const string ResponseHeaders =
        "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\n" +
        "Cross-Origin-Resource-Policy: same-origin\r\n" +
        "Permissions-Policy: clipboard-read=(), clipboard-write=(), camera=(), microphone=(), geolocation=()\r\n" +
        "Content-Security-Policy: default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
        "connect-src 'none'; img-src 'none'; font-src 'none'; frame-src 'none'; worker-src 'none'; " +
        "object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'\r\n";

    private sealed record Rule(string Name, string? Url, string Mime, int Length, string Sha256);
    private static readonly Rule[] Rules =
    {
        new("index.html", SshTerminalWebBridge.Page, "text/html; charset=utf-8", 997,
            "19425d97880f2cce6fbdf0dda996011f7e7e3968c4f1a95ba0b44062761592bc"),
        new("terminal.js", "https://rdpsync-terminal.invalid/v1/terminal.js", "text/javascript; charset=utf-8", 4878,
            "7146728911a1eae8d7bbc9f9c346112df8539a7a14c266c333e5939dc6f2e7cc"),
        new("xterm.js", "https://rdpsync-terminal.invalid/v1/xterm.js", "text/javascript; charset=utf-8", 289441,
            "1f991ac3b4b283ebf96e60ae23a00a52765dd3a2e46fa6fdda9f1aab032f7495"),
        new("xterm.css", "https://rdpsync-terminal.invalid/v1/xterm.css", "text/css; charset=utf-8", 5559,
            "ba8e6985669488981ccf40c0cefe3aba80722cb6c92de7ad628b0bd717faf2b6"),
        new("xterm.LICENSE", null, "text/plain; charset=utf-8", 1261,
            "b569f629d00f2626a8100df2a1798210535621e42164dfd426a6fe5aac7b0ccd"),
    };
    private readonly Dictionary<string, (string Mime, byte[] Bytes)> _resources = new(StringComparer.Ordinal);
    private SshTerminalEmbeddedAssets() { }

    internal static SshTerminalEmbeddedAssets LoadPackaged(Assembly trustedAppAssembly) =>
        Load(trustedAppAssembly.GetManifestResourceStream);

    internal static SshTerminalEmbeddedAssets Load(Func<string, Stream?> resourceStream)
    {
        var loaded = new SshTerminalEmbeddedAssets();
        foreach (var rule in Rules)
        {
            using var stream = resourceStream("RdpSync.SshTerminal." + rule.Name);
            var bytes = ReadVerified(stream, rule.Length, rule.Sha256);
            // The license is verified, but never exposed as a resource to browser content.
            if (rule.Url is not null) loaded._resources.Add(rule.Url, (rule.Mime, bytes));
        }
        return loaded;
    }

    internal bool TryOpen(string uri, string method, out Stream? body, out string? responseHeaders)
    {
        body = null;
        responseHeaders = null;
        if (!SshTerminalWebBridge.IsPackagedResource(uri, method) || !_resources.TryGetValue(uri, out var item)) return false;
        body = new MemoryStream(item.Bytes, writable: false);
        responseHeaders = "Content-Type: " + item.Mime + "\r\n" + ResponseHeaders;
        return true;
    }

    internal static byte[] ReadVerified(Stream? source, int exactLength, string sha256)
    {
        if (source is null || exactLength is <= 0 or > 512 * 1024)
            throw new IOException("A required local SSH terminal asset is missing or invalid.");
        var bytes = new byte[exactLength];
        try { source.ReadExactly(bytes); }
        catch (EndOfStreamException) { throw new IOException("A local SSH terminal asset is truncated."); }
        if (source.ReadByte() != -1 || !CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(bytes), Convert.FromHexString(sha256)))
            throw new IOException("A local SSH terminal asset failed its pinned integrity check.");
        return bytes;
    }
}
