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

/// <summary>Current-user pins. Never part of sync or export.</summary>
internal sealed class SshLocalHostPins : ISshHostPins
{
    private readonly string _directory;
    internal SshLocalHostPins() : this(Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "RdpSync", "SshHostPins")) { }
    internal SshLocalHostPins(string directory)
    {
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("SSH pin storage requires an absolute path.");
        _directory = directory;
    }
    public string? Read(SshEndpoint endpoint)
    {
        var (file, entropy) = GetRecord(endpoint);
        try
        {
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length is <= 0 or > 4096) throw CannotRead();
            var encrypted = new byte[(int)input.Length];
            input.ReadExactly(encrypted);
            if (input.ReadByte() != -1) throw CannotRead();
            var plain = ProtectedData.Unprotect(encrypted, entropy, DataProtectionScope.CurrentUser);
            try
            {
                var pin = Encoding.UTF8.GetString(plain);
                Span<byte> digest = stackalloc byte[32];
                if (!SshHostFingerprint.TryDecode(pin, digest)) throw CannotRead();
                return pin;
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        { throw CannotRead(); }
    }
    public void SaveFirst(SshEndpoint endpoint, string fingerprint)
    {
        Span<byte> digest = stackalloc byte[32];
        if (!SshHostFingerprint.TryDecode(fingerprint, digest)) throw new SshHostTrustException("Invalid SSH fingerprint.");
        var (file, entropy) = GetRecord(endpoint);
        var temp = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".tmp");
        bool ownsTemp = false;
        try
        {
            Directory.CreateDirectory(_directory);
            var plain = Encoding.UTF8.GetBytes(fingerprint);
            byte[] encrypted;
            try { encrypted = ProtectedData.Protect(plain, entropy, DataProtectionScope.CurrentUser); }
            finally { CryptographicOperations.ZeroMemory(plain); }
            using (var sink = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemp = true;
                sink.Write(encrypted);
                sink.Flush(flushToDisk: true);
            }
            try { File.Move(temp, file, overwrite: false); ownsTemp = false; }
            catch (IOException)
            {
                if (!string.Equals(Read(endpoint), fingerprint, StringComparison.Ordinal))
                    throw new SshHostTrustException("SSH host pin could not be created; an existing pin was not replaced.");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        { throw new SshHostTrustException("SSH host pin could not be saved."); }
        finally
        {
            if (ownsTemp)
            {
                try { File.Delete(temp); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }
    private (string File, byte[] Entropy) GetRecord(SshEndpoint endpoint)
    {
        var entropy = SHA256.HashData(Encoding.UTF8.GetBytes("RdpSync SSH host key v1\0" + endpoint.Label));
        return (Path.Combine(_directory, Convert.ToHexString(entropy) + ".pin"), entropy);
    }
    private static SshHostTrustException CannotRead() => new("Unusable local SSH pin; connection blocked.");
}
