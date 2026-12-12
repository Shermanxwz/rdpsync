// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Sync;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace _1RM.Service.Ssh;

internal sealed class SshProfileEndpointChanged : InvalidOperationException
{
    internal SshProfileEndpointChanged() : base(
        "An SSH profile ID cannot change host, port, or username. No sync write was made. Use a new profile.") { }
}

internal sealed class SshProfileSyncWriteUncertain : IOException
{
    internal SshProfileSyncWriteUncertain() : base(
        "SSH profile sync did not finish locally. The remote write may have succeeded. Reconcile explicitly; no automatic retry was performed.") { }
}

/// <summary>
/// Dedicated metadata-only store. Not wired to the normal device/credential store.
/// A scope's local list, last common ancestor, and immutable-ID ledger are one atomic local record.
/// </summary>
internal sealed class SshProfileSyncCoordinator
{
    private const int MaxRecordBytes = 4 * 1024 * 1024;
    private const int MaxHistoricalIds = 2000;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private readonly SshProfileDav? _dav;
    private readonly string _scope;
    private readonly string _directory;
    private readonly string _file;
    private readonly string _lock;

    internal static SshProfileSyncCoordinator LocalOnly(string directory) => new(null, directory, "local");

    internal string Scope => _scope;
    internal string? Destination => _dav?.Destination;

    internal SshProfileSyncCoordinator(SshProfileDav dav, string localDirectory)
        : this(dav, localDirectory, dav.PersistentScopeId()) { }

    private SshProfileSyncCoordinator(SshProfileDav? dav, string localDirectory, string scope)
    {
        if (!Path.IsPathFullyQualified(localDirectory)) throw new ArgumentException("An absolute SSH metadata path is required.");
        _dav = dav;
        _scope = scope;
        _directory = localDirectory;
        _file = Path.Combine(localDirectory, _scope + ".json");
        _lock = Path.Combine(localDirectory, _scope + ".lock");
    }

    private sealed record Identity(string Id, SshEndpoint Target, string Username);
    private sealed record Catalog(IReadOnlyList<SshProfileWire> Local, IReadOnlyList<SshProfileWire> Ancestor,
        IReadOnlyList<Identity> History, bool RemoteKnown);
    private static Catalog Empty => new(Array.Empty<SshProfileWire>(), Array.Empty<SshProfileWire>(),
        Array.Empty<Identity>(), false);

    internal IReadOnlyList<SshProfileWire> ReadLocalMetadata()
    {
        using var lease = Lock();
        return Read().Local;
    }

    // Explicit local edit only. An identity change uses a new UUID and cannot inherit the old ID.
    internal void ReplaceLocalMetadata(IReadOnlyList<SshProfileWire> profiles,
        IReadOnlyList<SshProfileWire>? expected = null)
    {
        using var lease = Lock();
        var before = Read();
        if (expected is not null && SshProfileCodec.Encode(expected) != SshProfileCodec.Encode(before.Local))
            throw new SshProfileMergeConflict(1);
        var local = Canonical(profiles);
        var history = Extend(before.History, local);
        Persist(before with { Local = local, History = history });
    }

    internal async Task<IReadOnlyList<SshProfileWire>> ReconcileAsync(CancellationToken ct = default,
        IReadOnlyList<SshProfileWire>? expected = null)
    {
        ct.ThrowIfCancellationRequested();
        if (_dav is null) throw WebDavSyncException.ConfigurationRequired();
        using var lease = Lock();
        var before = Read();
        // Confirm exactly the local snapshot that was shown in the UI, under the same lock as the GET and PUT.
        if (expected is not null && SshProfileCodec.Encode(expected) != SshProfileCodec.Encode(before.Local))
            throw new SshProfileMergeConflict(1);
        var remote = await _dav.DownloadAsync(ct).ConfigureAwait(false);
        if (!remote.Exists && before.RemoteKnown) throw new SshProfileMergeConflict(1);

        // Validate *before* any PUT, including IDs that were deleted from both current lists.
        var history = Extend(before.History, remote.Profiles);
        var merged = SshProfileMerge.Merge(before.Ancestor, before.Local, remote.Profiles);
        history = Extend(history, merged);
        var mustUpload = !StringComparer.Ordinal.Equals(SshProfileCodec.Encode(merged),
            SshProfileCodec.Encode(SshProfileMerge.Ordered(remote.Profiles)));
        if (mustUpload && !remote.CanUpdate)
            throw new WebDavSyncException("SSH WebDAV did not provide a strong ETag. No sync write was made.");

        var after = new Catalog(merged, merged, history, remote.Exists || mustUpload);
        var prepared = Encode(after);
        ct.ThrowIfCancellationRequested();
        if (mustUpload)
        {
            try { await _dav.UploadAsync(remote, merged, ct).ConfigureAwait(false); }
            catch (WebDavSyncException e) when (e.StatusCode is 409 or 412 or 428) { throw; }
            catch (Exception e) when (e is IOException or System.Net.Http.HttpRequestException
                                       or WebDavSyncException or OperationCanceledException)
            { throw new SshProfileSyncWriteUncertain(); }
        }

        // Once the server acknowledges a write, finish the atomic local commit even if caller canceled.
        try { PersistBytes(prepared); }
        catch (Exception e) when (mustUpload && (e is IOException or UnauthorizedAccessException))
        { throw new SshProfileSyncWriteUncertain(); }
        return merged;
    }

    private FileStream Lock()
    {
        Directory.CreateDirectory(_directory);
        // The persistent lock filename must not be deleted/recreated as a separate lock object.
        return new FileStream(_lock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private Catalog Read()
    {
        FileStream file;
        try { file = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (FileNotFoundException) { return Empty; }
        using (file)
        {
            try
            {
                if (file.Length is <= 0 or > MaxRecordBytes) throw Bad();
                var bytes = new byte[(int)file.Length];
                file.ReadExactly(bytes);
                if (file.ReadByte() != -1) throw Bad();
                using var stringInput = new StringReader(Utf8.GetString(bytes));
                using var reader = new JsonTextReader(stringInput) { DateParseHandling = DateParseHandling.None, MaxDepth = 10 };
                var root = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                if (reader.Read() || !Exact(root, "schema", "scope", "local", "ancestor", "history", "remoteKnown") ||
                    root["schema"]?.Type != JTokenType.Integer || (int)root["schema"]! != 1 || Field(root, "scope") != _scope ||
                    root["remoteKnown"]?.Type != JTokenType.Boolean ||
                    root["history"] is not JArray entries || entries.Count > MaxHistoricalIds)
                    throw Bad();
                var local = ReadRows(root, "local");
                var ancestor = ReadRows(root, "ancestor");
                var known = (bool)root["remoteKnown"]!;
                if (!known && ancestor.Count != 0) throw Bad();
                var history = new List<Identity>();
                foreach (var token in entries)
                {
                    if (token is not JObject row || !Exact(row, "id", "host", "port", "user") ||
                        row["port"]?.Type != JTokenType.Integer) throw Bad();
                    var id = Field(row, "id");
                    var user = Field(row, "user");
                    if (!Guid.TryParseExact(id, "D", out var uuid) || uuid.ToString("D") != id ||
                        string.IsNullOrWhiteSpace(user) || user.Length > 128 || user.Any(char.IsControl)) throw Bad();
                    history.Add(new Identity(id, SshEndpoint.Parse(Field(row, "host"), (int)row["port"]!), user));
                }
                if (history.Select(row => row.Id).Distinct(StringComparer.Ordinal).Count() != history.Count) throw Bad();
                var validated = Extend(Extend(history, local), ancestor);
                if (validated.Count != history.Count) throw Bad();
                return new Catalog(local, ancestor, validated, known);
            }
            catch (Exception e) when (e is JsonException or FormatException or ArgumentException or OverflowException
                                       or InvalidCastException or SshProfileEndpointChanged)
            { throw Bad(); }
        }
    }

    private static IReadOnlyList<SshProfileWire> ReadRows(JObject root, string key) => root[key] is JObject metadata
        ? SshProfileCodec.Decode(metadata.ToString(Formatting.None)) : throw Bad();

    private static IReadOnlyList<SshProfileWire> Canonical(IReadOnlyList<SshProfileWire> profiles) =>
        SshProfileCodec.Decode(SshProfileCodec.Encode(SshProfileMerge.Ordered(profiles)));

    private static IReadOnlyList<Identity> Extend(IReadOnlyList<Identity> history, IReadOnlyList<SshProfileWire> rows)
    {
        var known = history.ToDictionary(row => row.Id, StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var identity = new Identity(row.Id, SshEndpoint.Parse(row.Host, row.Port), row.Username);
            if (known.TryGetValue(identity.Id, out var saved) && saved != identity) throw new SshProfileEndpointChanged();
            known.TryAdd(identity.Id, identity);
        }
        if (known.Count > MaxHistoricalIds)
            throw new InvalidOperationException("The SSH profile identity history is full. Sync stopped without writing.");
        return known.Values.OrderBy(row => row.Id, StringComparer.Ordinal).ToArray();
    }

    private static bool Exact(JObject obj, params string[] fields) =>
        new HashSet<string>(fields, StringComparer.Ordinal).SetEquals(obj.Properties().Select(p => p.Name));

    private static string Field(JObject obj, string key) =>
        obj[key]?.Type == JTokenType.String ? (string)obj[key]! : throw Bad();

    private static FormatException Bad() => new("Invalid SSH metadata state. No sync write was made.");

    private byte[] Encode(Catalog catalog)
    {
        var history = new JArray(catalog.History.Select(x => new JObject
        {
            ["id"] = x.Id, ["host"] = x.Target.Host, ["port"] = x.Target.Port, ["user"] = x.Username
        }));
        var root = new JObject
        {
            ["schema"] = 1, ["scope"] = _scope,
            ["local"] = JObject.Parse(SshProfileCodec.Encode(catalog.Local)),
            ["ancestor"] = JObject.Parse(SshProfileCodec.Encode(catalog.Ancestor)),
            ["history"] = history, ["remoteKnown"] = catalog.RemoteKnown,
        };
        var payload = Utf8.GetBytes(root.ToString(Formatting.None));
        return payload.Length <= MaxRecordBytes ? payload : throw Bad();
    }

    private void Persist(Catalog catalog) => PersistBytes(Encode(catalog));

    private void PersistBytes(byte[] bytes)
    {
        var temporary = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".tmp");
        bool ownsTemp = false;
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemp = true;
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            if (File.Exists(_file)) File.Replace(temporary, _file, null);
            else File.Move(temporary, _file, overwrite: false);
            ownsTemp = false;
        }
        finally
        {
            if (ownsTemp)
            {
                try { File.Delete(temporary); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
