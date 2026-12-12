// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Sync;

namespace _1RM.Service.Ssh;

internal sealed class SshLogin(string password, byte[]? key = null, SshDeviceCredentials? rememberOnSuccess = null) : IDisposable
{
    internal string Password { get; } = password;
    internal byte[]? Key { get; } = key;
    internal string? Passphrase => Password.Length == 0 ? null : Password;
    // A failed, cancelled or unverified attempt must not replace a working local login.
    internal async Task<T> AuthenticateAsync<T>(string pin, Func<Task<T>> open, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = await open().ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            rememberOnSuccess?.Save(this, pin);
            return result;
        }
        catch
        {
            if (result is IDisposable session) session.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (Key != null) CryptographicOperations.ZeroMemory(Key);
    }
}

/// <summary>Device-only DPAPI records. Bind to account scope, immutable endpoint, username, row and verified host key.</summary>
internal sealed class SshDeviceCredentials
{
    internal const int MaxKeyBytes = 256 * 1024;
    private const int MaxRecord = MaxKeyBytes + 32768;
    private readonly string _file;
    private readonly byte[] _binding;
    private static readonly Encoding Strict = new UTF8Encoding(false, true);

    internal SshDeviceCredentials(string directory, string scope, SshProfileWire profile)
    {
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("Expected an absolute directory.");
        var endpoint = SshEndpoint.Parse(profile.Host, profile.Port);
        if (profile.Username.Contains('\0') || profile.Id.Contains('\0') || string.IsNullOrEmpty(scope))
            throw new ArgumentException("Invalid SSH credential scope.");
        _binding = SHA256.HashData(Strict.GetBytes(string.Join("\0", "RdpSync login v1", scope,
            profile.Id, endpoint.Label, profile.Username)));
        _file = Path.Combine(directory, Convert.ToHexString(_binding) + ".dpapi");
    }

    private byte[] Entropy(string pin)
    {
        Span<byte> hash = stackalloc byte[32];
        if (!SshHostFingerprint.TryDecode(pin, hash)) throw new SshHostTrustException("Unverified SSH identity.");
        Span<byte> input = stackalloc byte[64];
        _binding.AsSpan().CopyTo(input);
        hash.CopyTo(input[32..]);
        return SHA256.HashData(input);
    }

    internal bool Exists => File.Exists(_file);
    internal void Forget()
    {
        try { File.Delete(_file); }
        catch (DirectoryNotFoundException) { /* No local records yet. */ }
    }

    internal void Save(SshLogin value, string pin)
    {
        if (value.Key is { Length: 0 or > MaxKeyBytes } || value.Password.Length > 4096 ||
            value.Key == null && value.Password.Length == 0) throw new InvalidDataException();
        var password = Strict.GetBytes(value.Password);
        var plain = new byte[4 + password.Length + (value.Key?.Length ?? 0)];
        byte[] encrypted;
        try
        {
            BitConverter.TryWriteBytes(plain.AsSpan(), password.Length);
            password.CopyTo(plain, 4);
            value.Key?.CopyTo(plain, 4 + password.Length);
            encrypted = ProtectedData.Protect(plain, Entropy(pin), DataProtectionScope.CurrentUser);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(password);
            CryptographicOperations.ZeroMemory(plain);
        }
        if (encrypted.Length > MaxRecord) throw new InvalidDataException();
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        var temp = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(encrypted);
                output.Flush(true);
            }
            File.Move(temp, _file, true);
        }
        finally { File.Delete(temp); }
    }

    internal SshLogin Load(string pin)
    {
        using var input = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is <= 0 or > MaxRecord) throw new InvalidDataException();
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        var plain = ProtectedData.Unprotect(bytes, Entropy(pin), DataProtectionScope.CurrentUser);
        try
        {
            if (plain.Length < 5) throw new InvalidDataException();
            int size = BitConverter.ToInt32(plain, 0);
            if (size < 0 || size > plain.Length - 4 || plain.Length - size - 4 > MaxKeyBytes)
                throw new InvalidDataException();
            var password = Strict.GetString(plain, 4, size);
            if (password.Length > 4096) throw new InvalidDataException();
            return new SshLogin(password, size + 4 == plain.Length ? null : plain[(4 + size)..]);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal static byte[] ReadSelectedKey(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.AsSpan(2).Contains(':') || new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network)
            throw new IOException("Select a local private key.");
        for (FileSystemInfo? item = new FileInfo(path); item != null;
             item = item is FileInfo file ? file.Directory : ((DirectoryInfo)item).Parent)
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Select a local file.");
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is <= 0 or > MaxKeyBytes) throw new InvalidDataException();
        var key = new byte[(int)input.Length];
        try { input.ReadExactly(key); return key; }
        catch { CryptographicOperations.ZeroMemory(key); throw; }
    }
}
