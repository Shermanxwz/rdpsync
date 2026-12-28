// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Sync;

namespace _1RM.Service.Ssh;

internal sealed class SshLogin(string password, byte[]? key = null, SshDeviceCredentials? rememberOnSuccess = null,
    Action<string, string>? rememberCardPassword = null, Action<SshLogin, string, bool>? bindStoredLogin = null) : IDisposable
{
    internal string Password { get; } = password;
    internal byte[]? Key { get; } = key;
    internal string? Passphrase => Password.Length == 0 ? null : Password;
    // A failed, cancelled or unverified attempt must not replace a working local login.
    internal async Task<T> AuthenticateAsync<T>(string pin, Func<Task<T>> open, CancellationToken ct, bool changedKey = false)
    {
        ct.ThrowIfCancellationRequested();
        var result = await open().ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (Key == null && rememberCardPassword != null) rememberCardPassword(Password, pin);
            else if (rememberOnSuccess != null) rememberOnSuccess.Save(this, pin);
            else bindStoredLogin?.Invoke(this, pin, changedKey);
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

/// <summary>Current-user DPAPI records. A credential saved before first use is pinned on verified login.</summary>
internal sealed class SshDeviceCredentials
{
    internal const int MaxKeyBytes = 256 * 1024;
    internal static readonly object WriteLock = new();
    private static ReadOnlySpan<byte> Pending => "RSP1"u8;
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
        try { lock (WriteLock) File.Delete(_file); }
        catch (DirectoryNotFoundException) { /* No local records yet. */ }
    }

    internal void Save(SshLogin value, string pin)
    {
        var bytes = Protect(value, Entropy(pin));
        lock (WriteLock) Replace(bytes);
    }

    // A fresh device has no trusted key yet. Keep its credential bound to this exact row and account.
    // A pending record cannot be used as a fallback for a mismatched or corrupt pin-bound record.
    internal byte[] ProtectPassword(string password, string? pin)
    {
        if (Strict.GetByteCount(password) is < 1 or > 4096) throw new InvalidDataException();
        using var login = new SshLogin(password);
        return pin == null ? [.. Pending, .. Protect(login, _binding)] : Protect(login, Entropy(pin));
    }

    internal byte[] ProtectPrivateKey(string key, string? passphrase, string? pin)
    {
        if (string.IsNullOrEmpty(key)) throw new InvalidDataException();
        if (passphrase != null && Strict.GetByteCount(passphrase) is < 1 or > 4096) throw new InvalidDataException();
        var keyBytes = Strict.GetBytes(key);
        try
        {
            if (!SshDeviceDocument.IsValidPrivateKeyBytes(keyBytes)) throw new InvalidDataException();
            using var login = new SshLogin(passphrase ?? string.Empty, keyBytes);
            return pin == null ? [.. Pending, .. Protect(login, _binding)] : Protect(login, Entropy(pin));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }

    private static byte[] Protect(SshLogin value, byte[] entropy)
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
            encrypted = ProtectedData.Protect(plain, entropy, DataProtectionScope.CurrentUser);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(password);
            CryptographicOperations.ZeroMemory(plain);
        }
        if (encrypted.Length > MaxRecord) throw new InvalidDataException();
        return encrypted;
    }

    internal void Replace(byte[]? encrypted)
    {
        if (encrypted == null) { Forget(); return; }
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

    internal byte[]? Capture()
    {
        try { return ReadRecord(); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private byte[] ReadRecord()
    {
        using var input = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is <= 0 or > MaxRecord) throw new InvalidDataException();
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        return bytes;
    }

    internal SshLogin Load(string pin)
    {
        var entropy = Entropy(pin); // Validate the verified host fingerprint even for a pending record.
        return Open(ReadRecord(), entropy);
    }

    internal SshLogin ReadForTransfer(byte[] bytes, string? pin) =>
        Open(bytes, pin == null ? null : Entropy(pin));

    private SshLogin Open(byte[] bytes, byte[]? entropy)
    {
        var pending = bytes.AsSpan().StartsWith(Pending);
        if (!pending && entropy == null) throw new SshHostTrustException("The saved login requires the original host key.");
        var plain = ProtectedData.Unprotect(pending ? bytes[Pending.Length..] : bytes,
            pending ? _binding : entropy, DataProtectionScope.CurrentUser);
        try
        {
            if (plain.Length < 5) throw new InvalidDataException();
            int size = BitConverter.ToInt32(plain, 0);
            if (size < 0 || size > plain.Length - 4 || plain.Length - size - 4 > MaxKeyBytes)
                throw new InvalidDataException();
            var password = Strict.GetString(plain, 4, size);
            if (password.Length > 4096) throw new InvalidDataException();
            if (pending && size == 0 && size + 4 == plain.Length) throw new InvalidDataException();
            return new SshLogin(password, size + 4 == plain.Length ? null : plain[(4 + size)..],
                bindStoredLogin: (value, newPin, changedKey) =>
                {
                    if (!pending && !changedKey) return;
                    lock (WriteLock)
                    {
                        // Saving from the editor, WebDAV and clearing credentials can race with either
                        // first-use approval or a key change. Bind only the login that actually succeeded.
                        if (Capture() is { } current && current.AsSpan().SequenceEqual(bytes)) Save(value, newPin);
                    }
                });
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
