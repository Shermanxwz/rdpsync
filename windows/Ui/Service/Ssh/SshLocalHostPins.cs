// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
namespace _1RM.Service.Ssh;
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
    internal void Forget(SshEndpoint endpoint, string confirmed)
    {
        var (file, _) = GetRecord(endpoint);
        if (!string.Equals(Read(endpoint), confirmed, StringComparison.Ordinal))
            throw new SshHostTrustException("The host key changed during review.");
        // Removing trust never authorizes a replacement key. The next session requires a new review.
        File.Delete(file);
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
