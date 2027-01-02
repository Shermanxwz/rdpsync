// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using RdpSync.Linux.Core.Platform;

namespace RdpSync.Linux.Core.Security;

public enum SecretBackendKind
{
    LibSecretKeyring,
    UserKeyFileAes256Gcm
}

/// <summary>
/// Linux credential protector replacing Windows DPAPI.
/// Tries Freedesktop Secret Service (libsecret-1.so.0) when an active desktop D-Bus session keyring is available,
/// and seamlessly degrades to a chmod 0600 per-user master key file with HKDF-SHA256 + AES-256-GCM in headless/Xvfb
/// or isolated --data-dir environments. Sensitive buffers are always scrubbed via CryptographicOperations.ZeroMemory.
/// </summary>
public sealed class LinuxSecretProtector
{
    public const string EnvelopePrefix = "LSEC:v1:";
    private const int MasterKeyBytes = 32;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private static readonly byte[] DefaultWebDavEntropy = StrictUtf8.GetBytes("RdpSync.Linux.WebDav.Credential.v1");
    private static readonly byte[] HkdfInfo = StrictUtf8.GetBytes("RdpSync.Linux.Aes256Gcm.Subkey.v1");

    private readonly RdpSyncPaths _paths;
    private readonly bool _allowLibSecret;
    private readonly object _gate = new();
    private bool _libSecretProbed;
    private bool _libSecretUsable;

    public SecretBackendKind ActiveBackend { get; private set; } = SecretBackendKind.UserKeyFileAes256Gcm;

    public LinuxSecretProtector(RdpSyncPaths paths, bool? allowLibSecret = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
        var envBackend = Environment.GetEnvironmentVariable("RDPSYNC_SECRET_BACKEND");
        if (allowLibSecret.HasValue)
        {
            _allowLibSecret = allowLibSecret.Value;
        }
        else if (string.Equals(envBackend, "file", StringComparison.OrdinalIgnoreCase))
        {
            _allowLibSecret = false;
        }
        else if (string.Equals(envBackend, "libsecret", StringComparison.OrdinalIgnoreCase))
        {
            _allowLibSecret = true;
        }
        else
        {
            // Isolated --data-dir runs (portable / Xvfb self-test / unit tests) stay self-contained
            // and never block on headless D-Bus activation timeouts.
            _allowLibSecret = !paths.IsOverridden;
        }
    }

    public string ProtectString(string? plainText, ReadOnlySpan<byte> entropy = default)
    {
        if (string.IsNullOrEmpty(plainText))
            return string.Empty;

        var effectiveEntropy = entropy.IsEmpty ? DefaultWebDavEntropy : entropy;
        var plainBytes = StrictUtf8.GetBytes(plainText);
        try
        {
            var cipher = ProtectBytes(plainBytes, effectiveEntropy);
            return EnvelopePrefix + Convert.ToBase64String(cipher);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public string UnprotectString(string? storedValue, out bool credentialUnavailable, ReadOnlySpan<byte> entropy = default)
    {
        credentialUnavailable = false;
        if (string.IsNullOrEmpty(storedValue))
            return string.Empty;

        if (!storedValue.StartsWith(EnvelopePrefix, StringComparison.Ordinal))
        {
            credentialUnavailable = true;
            return string.Empty;
        }

        var effectiveEntropy = entropy.IsEmpty ? DefaultWebDavEntropy : entropy;
        try
        {
            var cipher = Convert.FromBase64String(storedValue.Substring(EnvelopePrefix.Length));
            var plainBytes = UnprotectBytes(cipher, effectiveEntropy);
            try
            {
                return StrictUtf8.GetString(plainBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }
        catch
        {
            credentialUnavailable = true;
            return string.Empty;
        }
    }

    public byte[] ProtectBytes(ReadOnlySpan<byte> plainBytes, ReadOnlySpan<byte> entropy)
    {
        var masterKey = AcquireMasterKey();
        var subKey = new byte[MasterKeyBytes];
        var nonce = new byte[NonceBytes];
        var output = new byte[NonceBytes + TagBytes + plainBytes.Length];
        try
        {
            DeriveSubKey(masterKey, entropy, subKey);
            RandomNumberGenerator.Fill(nonce);
            nonce.CopyTo(output.AsSpan(0, NonceBytes));

            using var aes = new AesGcm(subKey, TagBytes);
            aes.Encrypt(
                nonce: nonce,
                plaintext: plainBytes,
                ciphertext: output.AsSpan(NonceBytes + TagBytes, plainBytes.Length),
                tag: output.AsSpan(NonceBytes, TagBytes),
                associatedData: entropy);
            return output;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(masterKey);
            CryptographicOperations.ZeroMemory(subKey);
            CryptographicOperations.ZeroMemory(nonce);
        }
    }

    public byte[] UnprotectBytes(ReadOnlySpan<byte> encryptedBytes, ReadOnlySpan<byte> entropy)
    {
        if (encryptedBytes.Length < NonceBytes + TagBytes)
            throw new CryptographicException("Encrypted payload is truncated.");

        var masterKey = AcquireMasterKey();
        var subKey = new byte[MasterKeyBytes];
        var cipherLen = encryptedBytes.Length - NonceBytes - TagBytes;
        var plain = new byte[cipherLen];
        try
        {
            DeriveSubKey(masterKey, entropy, subKey);
            using var aes = new AesGcm(subKey, TagBytes);
            aes.Decrypt(
                nonce: encryptedBytes.Slice(0, NonceBytes),
                ciphertext: encryptedBytes.Slice(NonceBytes + TagBytes, cipherLen),
                tag: encryptedBytes.Slice(NonceBytes, TagBytes),
                plaintext: plain,
                associatedData: entropy);
            return plain;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(plain);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(masterKey);
            CryptographicOperations.ZeroMemory(subKey);
        }
    }

    private static void DeriveSubKey(byte[] masterKey, ReadOnlySpan<byte> entropy, Span<byte> destination)
    {
        var salt = entropy.IsEmpty ? DefaultWebDavEntropy : entropy.ToArray();
        try
        {
            HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, destination, salt, HkdfInfo);
        }
        finally
        {
            if (!ReferenceEquals(salt, DefaultWebDavEntropy))
                CryptographicOperations.ZeroMemory(salt);
        }
    }

    private byte[] AcquireMasterKey()
    {
        lock (_gate)
        {
            if (_allowLibSecret && TryAcquireViaLibSecret(out var keyringMaster))
            {
                ActiveBackend = SecretBackendKind.LibSecretKeyring;
                return keyringMaster;
            }

            ActiveBackend = SecretBackendKind.UserKeyFileAes256Gcm;
            return AcquireViaKeyFile();
        }
    }

    private bool TryAcquireViaLibSecret(out byte[] masterKey)
    {
        masterKey = Array.Empty<byte>();
        if (_libSecretProbed && !_libSecretUsable)
            return false;

        if (!OperatingSystem.IsLinux())
        {
            _libSecretProbed = true;
            _libSecretUsable = false;
            return false;
        }

        var dbusAddr = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
        if (string.IsNullOrWhiteSpace(dbusAddr))
        {
            _libSecretProbed = true;
            _libSecretUsable = false;
            return false;
        }

        var accountScope = Convert.ToHexString(SHA256.HashData(StrictUtf8.GetBytes(_paths.DataDir))).Substring(0, 24);
        if (LibSecretNative.TryGetOrStoreMasterKey(accountScope, out masterKey))
        {
            _libSecretProbed = true;
            _libSecretUsable = true;
            return true;
        }

        _libSecretProbed = true;
        _libSecretUsable = false;
        return false;
    }

    private byte[] AcquireViaKeyFile()
    {
        _paths.EnsureDirectories();
        var keyPath = _paths.MasterKeyFile;
        if (File.Exists(keyPath))
        {
            EnforceOwnerOnlyFileMode(keyPath);
            var raw = File.ReadAllBytes(keyPath);
            if (raw.Length == MasterKeyBytes)
            {
                return raw;
            }
            CryptographicOperations.ZeroMemory(raw);
            throw new CryptographicException("Local master key file has invalid length.");
        }

        var fresh = new byte[MasterKeyBytes];
        RandomNumberGenerator.Fill(fresh);
        var temp = Path.Combine(_paths.DataDir, $".masterkey.{Guid.NewGuid():N}.tmp");
        try
        {
            var opts = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var fs = new FileStream(temp, opts))
            {
                fs.Write(fresh);
                fs.Flush(flushToDisk: true);
            }
            EnforceOwnerOnlyFileMode(temp);
            File.Move(temp, keyPath, overwrite: false);
            EnforceOwnerOnlyFileMode(keyPath);
            return fresh;
        }
        catch (IOException) when (File.Exists(keyPath))
        {
            CryptographicOperations.ZeroMemory(fresh);
            EnforceOwnerOnlyFileMode(keyPath);
            var existing = File.ReadAllBytes(keyPath);
            if (existing.Length != MasterKeyBytes)
                throw new CryptographicException("Concurrent local master key file is invalid.");
            return existing;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(fresh);
            throw;
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    public static void EnforceOwnerOnlyFileMode(string filePath)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return;

        var mode = File.GetUnixFileMode(filePath);
        const UnixFileMode forbidden =
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        if ((mode & forbidden) != 0)
        {
            File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    internal static class LibSecretNative
    {
        private const string LibSecret = "libsecret-1.so.0";
        private const string LibGlib = "libglib-2.0.so.0";
        private static readonly object LoadGate = new();
        private static bool _checkedLibraries;
        private static bool _librariesLoaded;

        [DllImport(LibGlib, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr g_hash_table_new(IntPtr hashFunc, IntPtr keyEqualFunc);

        [DllImport(LibGlib, CallingConvention = CallingConvention.Cdecl)]
        private static extern bool g_hash_table_insert(IntPtr hashTable, IntPtr key, IntPtr value);

        [DllImport(LibGlib, CallingConvention = CallingConvention.Cdecl)]
        private static extern void g_hash_table_destroy(IntPtr hashTable);

        [DllImport(LibGlib, CallingConvention = CallingConvention.Cdecl)]
        private static extern void g_error_free(IntPtr error);

        [DllImport(LibGlib, CallingConvention = CallingConvention.Cdecl)]
        private static extern uint g_str_hash(IntPtr v);

        [DllImport(LibGlib, CallingConvention = CallingConvention.Cdecl)]
        private static extern int g_str_equal(IntPtr v1, IntPtr v2);

        [DllImport(LibSecret, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr secret_schema_newv(IntPtr name, int flags, IntPtr attributeNamesAndTypes);

        [DllImport(LibSecret, CallingConvention = CallingConvention.Cdecl)]
        private static extern void secret_schema_unref(IntPtr schema);

        [DllImport(LibSecret, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr secret_password_lookupv_sync(
            IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);

        [DllImport(LibSecret, CallingConvention = CallingConvention.Cdecl)]
        private static extern bool secret_password_storev_sync(
            IntPtr schema, IntPtr attributes, IntPtr collection, IntPtr label,
            IntPtr password, IntPtr cancellable, out IntPtr error);

        [DllImport(LibSecret, CallingConvention = CallingConvention.Cdecl)]
        private static extern void secret_password_free(IntPtr password);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint GHashFunc(IntPtr key);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int GEqualFunc(IntPtr a, IntPtr b);

        private static readonly GHashFunc StrHashDelegate = g_str_hash;
        private static readonly GEqualFunc StrEqualDelegate = g_str_equal;

        public static bool IsLibraryPresent()
        {
            lock (LoadGate)
            {
                if (_checkedLibraries) return _librariesLoaded;
                _checkedLibraries = true;
                _librariesLoaded =
                    NativeLibrary.TryLoad(LibGlib, out _) &&
                    NativeLibrary.TryLoad(LibSecret, out _);
                return _librariesLoaded;
            }
        }

        public static bool TryGetOrStoreMasterKey(string scopeId, out byte[] masterKey)
        {
            masterKey = Array.Empty<byte>();
            if (!IsLibraryPresent())
                return false;

            IntPtr schemaNamePtr = IntPtr.Zero;
            IntPtr attrKeyPtr = IntPtr.Zero;
            IntPtr scopeValPtr = IntPtr.Zero;
            IntPtr labelPtr = IntPtr.Zero;
            IntPtr schemaTable = IntPtr.Zero;
            IntPtr lookupTable = IntPtr.Zero;
            IntPtr schema = IntPtr.Zero;

            try
            {
                schemaNamePtr = Marshal.StringToCoTaskMemUTF8("org.rdpsync.linux.MasterKey");
                attrKeyPtr = Marshal.StringToCoTaskMemUTF8("scope");
                scopeValPtr = Marshal.StringToCoTaskMemUTF8(scopeId);
                labelPtr = Marshal.StringToCoTaskMemUTF8("RdpSync Linux Master Encryption Key");

                var hashFn = Marshal.GetFunctionPointerForDelegate(StrHashDelegate);
                var eqFn = Marshal.GetFunctionPointerForDelegate(StrEqualDelegate);

                schemaTable = g_hash_table_new(hashFn, eqFn);
                if (schemaTable == IntPtr.Zero) return false;
                // SECRET_SCHEMA_ATTRIBUTE_STRING = 0 -> GINT_TO_POINTER(0) = IntPtr.Zero
                g_hash_table_insert(schemaTable, attrKeyPtr, IntPtr.Zero);

                schema = secret_schema_newv(schemaNamePtr, 0, schemaTable);
                if (schema == IntPtr.Zero) return false;

                lookupTable = g_hash_table_new(hashFn, eqFn);
                if (lookupTable == IntPtr.Zero) return false;
                g_hash_table_insert(lookupTable, attrKeyPtr, scopeValPtr);

                var foundPtr = secret_password_lookupv_sync(schema, lookupTable, IntPtr.Zero, out var lookupErr);
                if (lookupErr != IntPtr.Zero)
                {
                    g_error_free(lookupErr);
                    return false;
                }

                if (foundPtr != IntPtr.Zero)
                {
                    try
                    {
                        var hex = Marshal.PtrToStringUTF8(foundPtr);
                        if (!string.IsNullOrEmpty(hex) && hex.Length == MasterKeyBytes * 2)
                        {
                            masterKey = Convert.FromHexString(hex);
                            return true;
                        }
                    }
                    finally
                    {
                        secret_password_free(foundPtr);
                    }
                }

                var fresh = new byte[MasterKeyBytes];
                RandomNumberGenerator.Fill(fresh);
                var freshHexBytes = Encoding.ASCII.GetBytes(Convert.ToHexString(fresh) + "\0");
                var pinnedHex = GCHandle.Alloc(freshHexBytes, GCHandleType.Pinned);
                try
                {
                    var ok = secret_password_storev_sync(
                        schema, lookupTable, IntPtr.Zero, labelPtr,
                        pinnedHex.AddrOfPinnedObject(), IntPtr.Zero, out var storeErr);
                    if (storeErr != IntPtr.Zero)
                    {
                        g_error_free(storeErr);
                        CryptographicOperations.ZeroMemory(fresh);
                        return false;
                    }
                    if (!ok)
                    {
                        CryptographicOperations.ZeroMemory(fresh);
                        return false;
                    }
                    masterKey = fresh;
                    return true;
                }
                finally
                {
                    pinnedHex.Free();
                    CryptographicOperations.ZeroMemory(freshHexBytes);
                }
            }
            catch
            {
                return false;
            }
            finally
            {
                if (lookupTable != IntPtr.Zero) g_hash_table_destroy(lookupTable);
                if (schema != IntPtr.Zero) secret_schema_unref(schema);
                if (schemaTable != IntPtr.Zero) g_hash_table_destroy(schemaTable);
                if (labelPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(labelPtr);
                if (scopeValPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(scopeValPtr);
                if (attrKeyPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(attrKeyPtr);
                if (schemaNamePtr != IntPtr.Zero) Marshal.FreeCoTaskMem(schemaNamePtr);
            }
        }
    }
}
