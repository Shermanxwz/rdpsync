// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Sync;

namespace _1RM.Service.Vnc;

internal enum VncSyncMode { Merge, Upload, Download }
internal sealed record VncAncestor(string Metadata, Dictionary<string, string> Hashes);

internal sealed class VncState
{
    internal IReadOnlyList<VncProfile> Profiles { get; private init; } = Array.Empty<VncProfile>();
    internal Dictionary<string, string> Passwords { get; private init; } = new();
    internal Dictionary<string, string> Bindings { get; init; } = new();
    internal Dictionary<string, VncAncestor> Ancestors { get; init; } = new();

    internal static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal static WebDavSyncException Conflict() => new("VNC 存在并发修改或设备标识与端点不一致，请核对后重试。", 412);

    internal VncState Update(IReadOnlyList<VncProfile> rows,
        IReadOnlyDictionary<string, string>? passwords = null, Dictionary<string, VncAncestor>? history = null,
        IEnumerable<VncProfile>? observed = null)
    {
        var ids = rows.Select(p => p.Id).ToHashSet();
        var retained = (passwords ?? Passwords).Where(p => ids.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value);
        _ = new VncDeviceDocument(rows, retained).Encode();
        var bindings = new Dictionary<string, string>(Bindings);
        foreach (var p in Profiles.Concat(observed ?? []).Concat(rows))
        {
            var hash = Digest(p.Binding);
            if (!bindings.TryAdd(p.Id, hash) && bindings[p.Id] != hash) throw Conflict();
        }
        if (bindings.Count > 4096 || (history ?? Ancestors).Count > 8) throw new FormatException("本地 VNC 记录已达上限。");
        return new VncState { Profiles = VncProfile.Sort(rows), Passwords = retained, Bindings = bindings, Ancestors = history ?? Ancestors };
    }

    internal VncState Upsert(VncProfile row, string? password)
    {
        var old = Profiles.FirstOrDefault(p => p.Id == row.Id);
        var order = old?.SortOrder ?? (Profiles.Select(p => p.SortOrder).DefaultIfEmpty(-1).Max() + 1);
        var rows = Profiles.Where(p => p.Id != row.Id).Append(row with { SortOrder = order });
        if (order > 1_000_000) rows = rows.Select((p, i) => p with { SortOrder = i });
        var secrets = new Dictionary<string, string>(Passwords);
        if (password == "") secrets.Remove(row.Id);
        else if (password != null) secrets[row.Id] = password;
        return Update(rows.ToArray(), secrets);
    }
}

internal static class VncSyncCoordinator
{
    private static string? Hash(string? value) => value == null ? null : VncState.Digest(value);
    private static string? Key(VncProfile? p) => p == null ? null : VncProfileCodec.Row(p);
    private static bool KeepLocal(string? before, string? local, string? remote)
    {
        if (local == remote || remote == before) return true;
        if (local == before) return false;
        throw VncState.Conflict();
    }

    internal static async Task<VncState> ReconcileAsync(VncState state, VncProfileDav dav,
        VncSyncMode mode, bool devices, Func<VncState, Action> prepareCommit, CancellationToken ct = default)
    {
        var replaceDamaged = mode == VncSyncMode.Upload && state.Profiles.Count > 0;
        var snapshot = await (devices ? dav.DownloadDevicesAsync(ct, replaceDamaged) : dav.DownloadAsync(ct, replaceDamaged)).ConfigureAwait(false);
        var scope = dav.PersistentScopeId(devices);
        var ancestor = state.Ancestors.GetValueOrDefault(scope);
        if (!snapshot.Exists && (ancestor != null || mode == VncSyncMode.Download)) throw VncState.Conflict();
        var before = (ancestor == null ? Array.Empty<VncProfile>() : VncProfileCodec.Decode(ancestor.Metadata)).ToDictionary(p => p.Id);
        var local = state.Profiles.ToDictionary(p => p.Id);
        var remote = snapshot.Profiles.ToDictionary(p => p.Id);
        var next = new List<VncProfile>();
        var secrets = new Dictionary<string, string>(state.Passwords);
        foreach (var id in before.Keys.Union(local.Keys).Union(remote.Keys))
        {
            var ours = local.GetValueOrDefault(id);
            var theirs = remote.GetValueOrDefault(id);
            var row = mode switch
            {
                VncSyncMode.Upload => ours,
                VncSyncMode.Download => theirs ?? ours,
                _ => KeepLocal(Key(before.GetValueOrDefault(id)), Key(ours), Key(theirs)) ? ours : theirs
            };
            if (devices && mode != VncSyncMode.Upload)
            {
                var l = secrets.GetValueOrDefault(id);
                var r = snapshot.Passwords.GetValueOrDefault(id);
                var value = mode == VncSyncMode.Download ? r ?? l :
                    KeepLocal(ancestor?.Hashes.GetValueOrDefault(id), Hash(l), Hash(r)) ? l : r;
                if (value != null && row == null) throw VncState.Conflict();
                if (value == null) secrets.Remove(id);
                else secrets[id] = value;
            }
            if (row != null) next.Add(row);
        }
        var merged = state.Update(next, secrets, observed: snapshot.Profiles);
        var changed = VncProfileCodec.Encode(merged.Profiles) != VncProfileCodec.Encode(snapshot.Profiles)
            || devices && (merged.Passwords.Count != snapshot.Passwords.Count ||
                merged.Passwords.Any(p => snapshot.Passwords.GetValueOrDefault(p.Key) != p.Value));
        var push = mode != VncSyncMode.Download && (snapshot.NeedsRepair || changed || !snapshot.Exists && mode == VncSyncMode.Upload);
        var history = new Dictionary<string, VncAncestor>(state.Ancestors);
        if (snapshot.Exists || push)
            history[scope] = new VncAncestor(VncProfileCodec.Encode(push ? merged.Profiles : snapshot.Profiles),
                devices ? (push ? merged.Passwords : snapshot.Passwords).ToDictionary(p => p.Key, p => VncState.Digest(p.Value)) : new());
        var updated = merged.Update(merged.Profiles, history: history);
        var commit = prepareCommit(updated);
        if (push)
        {
            if (devices) await dav.UploadDevicesAsync(snapshot, new VncDeviceDocument(updated.Profiles, updated.Passwords), ct).ConfigureAwait(false);
            else await dav.UploadAsync(snapshot, updated.Profiles, ct).ConfigureAwait(false);
        }
        commit();
        return updated;
    }
}
