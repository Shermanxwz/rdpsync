// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Scrcpy;
using _1RM.Service.Sync;

namespace _1RM.Service.Vnc;

/// <summary>One current-user DPAPI envelope for profiles, secrets and endpoint history. Never write plaintext staging files.</summary>
internal sealed class LocalVncProfiles(string directory)
{
    private const int MaxBytes = 64 * 1024 * 1024;
    private const string Prefix = "RdpSync.VNC.v1\n";
    private static readonly SemaphoreSlim Gate = new(1);
    internal string FilePath { get; } = Path.Combine(directory, "vnc-catalog.bin");
    private sealed record Catalog(string Documents, Dictionary<string, string> Bindings, Dictionary<string, VncAncestor> Ancestors);

    internal VncState Read()
    {
        var file = new FileInfo(FilePath);
        if (!file.Exists) return new VncState();
        if (file.Length > MaxBytes) throw new InvalidDataException();
        var text = DpapiSecretProtector.Unprotect(File.ReadAllText(FilePath), out var unavailable);
        if (unavailable || !text.StartsWith(Prefix, StringComparison.Ordinal)) throw new InvalidDataException("无法解密 VNC 设备列表。");
        var local = JsonSerializer.Deserialize<Catalog>(text[Prefix.Length..]) ?? throw new InvalidDataException();
        var doc = VncDeviceDocument.Decode(local.Documents);
        return new VncState { Bindings = local.Bindings, Ancestors = local.Ancestors }
            .Update(doc.Profiles, doc.Passwords, observed: local.Ancestors.Values.SelectMany(a => VncProfileCodec.Decode(a.Metadata)));
    }

    private Action Prepare(VncState state)
    {
        var catalog = new Catalog(new VncDeviceDocument(state.Profiles, state.Passwords).Encode(), state.Bindings, state.Ancestors);
        var envelope = DpapiSecretProtector.Protect(Prefix + JsonSerializer.Serialize(catalog));
        if (envelope.Length > MaxBytes) throw new InvalidDataException();
        return () => LocalScrcpyProfiles.AtomicWrite(FilePath, envelope);
    }

    internal void Edit(Func<VncState, VncState> change)
    {
        if (!Gate.Wait(0)) throw new InvalidOperationException("正在同步 VNC，请稍后重试。");
        try { Prepare(change(Read()))(); }
        finally { Gate.Release(); }
    }

    internal async Task SyncAsync(VncProfileDav dav, VncSyncMode mode, bool passwords, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try { await VncSyncCoordinator.ReconcileAsync(Read(), dav, mode, passwords, Prepare, ct).ConfigureAwait(false); }
        finally { Gate.Release(); }
    }
}
