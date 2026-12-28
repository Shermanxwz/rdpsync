// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using _1RM.Service.Sync;

namespace _1RM.Service.Ssh;

// A short-lived batch for one catalog operation. Rollback copies and staged files are DPAPI ciphertext.
internal sealed class SshPasswordBatch(string directory, string scope, ISshHostPins pins)
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    private sealed class Entry(SshDeviceCredentials store, byte[]? original, string? pin)
    {
        internal readonly SshDeviceCredentials Store = store;
        internal readonly byte[]? Original = original;
        internal readonly string? Pin = pin;
        internal byte[]? Replacement;
        internal bool HasChange;
        internal string? Password;
        internal SshPrivateKeyPayload? PrivateKey;
        internal bool IsKey;
    }

    private readonly Dictionary<string, Entry> _entries = new();

    private Entry Inspect(SshProfileWire row)
    {
        if (_entries.TryGetValue(row.Id, out var existing)) return existing;
        var store = new SshDeviceCredentials(directory, scope, row);
        var raw = store.Capture();
        var pin = pins.Read(SshEndpoint.Parse(row.Host, row.Port));
        var entry = new Entry(store, raw, pin);
        if (raw != null)
        {
            using var login = store.ReadForTransfer(raw, pin);
            entry.IsKey = login.Key != null;
            if (!entry.IsKey)
            {
                entry.Password = login.Password;
            }
            else if (login.Key != null && SshDeviceDocument.IsValidPrivateKeyBytes(login.Key))
            {
                try
                {
                    var keyText = StrictUtf8.GetString(login.Key);
                    var payload = new SshPrivateKeyPayload(keyText, login.Passphrase);
                    if (SshDeviceDocument.IsValidPrivateKeyPayload(payload)) entry.PrivateKey = payload;
                }
                catch (DecoderFallbackException)
                {
                    // Non-UTF8 local key remains local-only and is not exported.
                }
            }
        }
        _entries.Add(row.Id, entry);
        return entry;
    }

    internal Dictionary<string, string> ReadPasswords(IReadOnlyList<SshProfileWire> rows)
    {
        var result = new Dictionary<string, string>();
        foreach (var row in rows)
            if (Inspect(row).Password is { } password) result.Add(row.Id, password);
        return result;
    }

    internal (Dictionary<string, string> Passwords, Dictionary<string, SshPrivateKeyPayload> PrivateKeys)
        ReadCredentials(IReadOnlyList<SshProfileWire> rows)
    {
        var passwords = new Dictionary<string, string>(StringComparer.Ordinal);
        var privateKeys = new Dictionary<string, SshPrivateKeyPayload>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var entry = Inspect(row);
            if (entry.Password is { } password) passwords.Add(row.Id, password);
            else if (entry.PrivateKey is { } privateKey) privateKeys.Add(row.Id, privateKey);
        }
        return (passwords, privateKeys);
    }

    internal int Changed { get; private set; }
    internal int SkippedKeys { get; private set; }

    internal void Stage(SshProfileWire row, string password, bool replacePassword,
        string? verifiedPin = null, bool allowReplaceKey = false)
    {
        var entry = Inspect(row);
        if (verifiedPin != null && entry.Pin != verifiedPin)
            throw new SshHostTrustException("The host key changed during login.");
        if (entry.IsKey && !allowReplaceKey) { SkippedKeys++; return; }
        if (!entry.IsKey && (entry.Password == password || !replacePassword && entry.Password != null)) return;
        entry.Replacement = entry.Store.ProtectPassword(password, entry.Pin);
        entry.HasChange = true;
        Changed++;
    }

    internal void StagePrivateKey(SshProfileWire row, SshPrivateKeyPayload payload, bool replaceCredential)
    {
        var entry = Inspect(row);
        if (entry.IsKey && entry.PrivateKey is { } existingKey && existingKey.Equals(payload)) return;
        if ((entry.IsKey || entry.Password != null) && !replaceCredential) return;
        entry.Replacement = entry.Store.ProtectPrivateKey(payload.Key, payload.Passphrase, entry.Pin);
        entry.HasChange = true;
        Changed++;
    }

    internal void StageClear(SshProfileWire row)
    {
        var entry = Inspect(row);
        if (entry.Original == null) return;
        entry.Replacement = null;
        entry.HasChange = true;
        Changed++;
    }

    internal void Commit(Action persistMetadata)
    {
        lock (SshDeviceCredentials.WriteLock)
        {
            // A successful login in another window may have saved a new credential during the request.
            foreach (var entry in _entries.Values)
                if (!entry.Original.AsSpan().SequenceEqual(entry.Store.Capture()))
                    throw new SshProfileMergeConflict(1);
            var written = new Stack<Entry>();
            try
            {
                foreach (var entry in _entries.Values)
                {
                    if (!entry.HasChange) continue;
                    entry.Store.Replace(entry.Replacement);
                    written.Push(entry);
                }
                persistMetadata();
            }
            catch
            {
                bool failed = false;
                while (written.TryPop(out var entry))
                {
                    try { entry.Store.Replace(entry.Original); }
                    catch (Exception) { failed = true; }
                }
                if (failed) throw new IOException("Could not restore all local SSH credentials.");
                throw;
            }
        }
    }
}
