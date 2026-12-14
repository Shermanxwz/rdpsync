// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace _1RM.Service.Scrcpy.Adb;

public sealed record AdbStatResult(int Mode, long Size, long MtimeSeconds)
{
    public bool Exists => Mode != 0 || Size != 0L || MtimeSeconds != 0L;
    public bool IsDirectory => (Mode & 0xF000) == 0x4000;
}

public sealed record AdbDirEntry(string Name, int Mode, long Size, long MtimeSeconds)
{
    public bool IsDirectory => (Mode & 0xF000) == 0x4000;
}

public sealed record ApkInstallResult(bool Success, string Output);

/// <summary>
/// Pure C# ADB <c>sync:</c> protocol client supporting <c>Stat</c>, <c>List</c>, <c>Push</c> (64 KiB chunks),
/// <c>Pull</c>, <c>Mkdir</c>, <c>Delete</c>, <c>Rename</c>, and remote <c>InstallApk</c>.
/// </summary>
public sealed class AdbSyncClient
{
    public const int SyncDataMax = 64 * 1024;
    public const int IdStat = 0x54415453; // "STAT"
    public const int IdList = 0x5453494c; // "LIST"
    public const int IdDent = 0x544e4544; // "DENT"
    public const int IdSend = 0x444e4553; // "SEND"
    public const int IdRecv = 0x56434552; // "RECV"
    public const int IdData = 0x41544144; // "DATA"
    public const int IdDone = 0x454e4f44; // "DONE"
    public const int IdOkay = 0x59414b4f; // "OKAY"
    public const int IdFail = 0x4c494146; // "FAIL"
    public const int IdQuit = 0x54495551; // "QUIT"

    private readonly AdbClient _client;

    public AdbSyncClient(AdbClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public AdbStatResult Stat(string remotePath)
    {
        using var stream = _client.OpenStream("sync:");
        SendRequest(stream, IdStat, remotePath);
        var resp = new byte[16];
        stream.ReadFully(resp);
        var id = BinaryPrimitives.ReadInt32LittleEndian(resp.AsSpan(0, 4));
        if (id != IdStat)
            throw new IOException($"Unexpected ADB sync STAT response id: 0x{(uint)id:x8}");
        var mode = BinaryPrimitives.ReadInt32LittleEndian(resp.AsSpan(4, 4));
        var size = BinaryPrimitives.ReadUInt32LittleEndian(resp.AsSpan(8, 4));
        var mtime = BinaryPrimitives.ReadUInt32LittleEndian(resp.AsSpan(12, 4));
        SendQuit(stream);
        return new AdbStatResult(mode, size, mtime);
    }

    public IReadOnlyList<AdbDirEntry> List(string remotePath)
    {
        var entries = new List<AdbDirEntry>();
        using var stream = _client.OpenStream("sync:");
        SendRequest(stream, IdList, remotePath);
        var header = new byte[20];
        while (true)
        {
            stream.ReadFully(header, 0, 4);
            var id = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
            switch (id)
            {
                case IdDent:
                {
                    stream.ReadFully(header, 4, 16);
                    var mode = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
                    var size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8, 4));
                    var mtime = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12, 4));
                    var nameLen = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(16, 4));
                    if (nameLen < 0 || nameLen > 64 * 1024)
                        throw new IOException($"Invalid DENT name length: {nameLen}");
                    var nameBytes = new byte[nameLen];
                    stream.ReadFully(nameBytes);
                    entries.Add(new AdbDirEntry(Encoding.UTF8.GetString(nameBytes), mode, size, mtime));
                    break;
                }
                case IdDone:
                    stream.ReadFully(header, 4, 16);
                    SendQuit(stream);
                    return entries;

                case IdFail:
                {
                    stream.ReadFully(header, 4, 4);
                    var msgLen = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
                    var msgBytes = new byte[Math.Clamp(msgLen, 0, 64 * 1024)];
                    stream.ReadFully(msgBytes);
                    throw new IOException($"ADB sync LIST failed: {Encoding.UTF8.GetString(msgBytes)}");
                }
                default:
                    throw new IOException($"Unexpected ADB sync LIST id: 0x{(uint)id:x8}");
            }
        }
    }

    public long Push(
        string remotePath,
        Stream input,
        int mode = 0b110_100_100, // 0644
        long totalBytes = -1L,
        long? mtimeSeconds = null,
        Action<long, long>? onProgress = null)
    {
        var mtime = mtimeSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var stream = _client.OpenStream("sync:");
        SendRequest(stream, IdSend, $"{remotePath},{mode}");
        var chunk = new byte[SyncDataMax];
        var hdr = new byte[8];
        long transferred = 0;

        while (true)
        {
            var n = input.Read(chunk, 0, chunk.Length);
            if (n <= 0) break;
            BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0, 4), IdData);
            BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(4, 4), n);
            stream.OutputStream.Write(hdr, 0, 8);
            stream.OutputStream.Write(chunk, 0, n);
            transferred += n;
            onProgress?.Invoke(transferred, totalBytes);
        }

        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0, 4), IdDone);
        unchecked { BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(4, 4), (int)mtime); }
        stream.OutputStream.Write(hdr, 0, 8);

        var resp = new byte[8];
        stream.ReadFully(resp);
        var respId = BinaryPrimitives.ReadInt32LittleEndian(resp.AsSpan(0, 4));
        var respLen = BinaryPrimitives.ReadInt32LittleEndian(resp.AsSpan(4, 4));
        switch (respId)
        {
            case IdOkay:
                SendQuit(stream);
                return transferred;

            case IdFail:
            {
                var msgBytes = new byte[Math.Clamp(respLen, 0, 64 * 1024)];
                stream.ReadFully(msgBytes);
                throw new IOException($"ADB sync PUSH failed: {Encoding.UTF8.GetString(msgBytes)}");
            }
            default:
                throw new IOException($"Unexpected ADB sync PUSH response: 0x{(uint)respId:x8}");
        }
    }

    public long Pull(
        string remotePath,
        Stream output,
        Action<long>? onProgress = null)
    {
        long total = 0;
        using var stream = _client.OpenStream("sync:");
        SendRequest(stream, IdRecv, remotePath);
        var hdr = new byte[8];
        while (true)
        {
            stream.ReadFully(hdr);
            var id = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(0, 4));
            var len = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(4, 4));
            switch (id)
            {
                case IdData:
                {
                    if (len < 0 || len > 4 * 1024 * 1024)
                        throw new IOException($"Invalid ADB sync DATA length: {len}");
                    var data = new byte[len];
                    stream.ReadFully(data);
                    output.Write(data, 0, len);
                    total += len;
                    onProgress?.Invoke(total);
                    break;
                }
                case IdDone:
                    SendQuit(stream);
                    return total;

                case IdFail:
                {
                    var msgBytes = new byte[Math.Clamp(len, 0, 64 * 1024)];
                    stream.ReadFully(msgBytes);
                    throw new IOException($"ADB sync PULL failed: {Encoding.UTF8.GetString(msgBytes)}");
                }
                default:
                    throw new IOException($"Unexpected ADB sync PULL id: 0x{(uint)id:x8}");
            }
        }
    }

    public string Mkdir(string remotePath) => _client.ExecShell($"mkdir -p {ShellQuote(remotePath)}");
    public string Delete(string remotePath) => _client.ExecShell($"rm -rf {ShellQuote(remotePath)}");
    public string Rename(string fromPath, string toPath) =>
        _client.ExecShell($"mv {ShellQuote(fromPath)} {ShellQuote(toPath)}");

    public ApkInstallResult InstallApk(
        Stream apkInput,
        long apkSize = -1L,
        Action<long, long>? onProgress = null)
    {
        var remoteTmp = $"/data/local/tmp/rdpsync_install_{Guid.NewGuid():D}.apk";
        try
        {
            Push(remoteTmp, apkInput, mode: 0b110_100_100, totalBytes: apkSize, onProgress: onProgress);
            var output = _client.ExecShell($"pm install -r {ShellQuote(remoteTmp)}").Trim();
            return new ApkInstallResult(output.Contains("Success", StringComparison.Ordinal), output);
        }
        finally
        {
            try { _client.ExecShell($"rm -f {ShellQuote(remoteTmp)}"); } catch { }
        }
    }

    private static void SendRequest(AdbStream stream, int id, string path)
    {
        var pathBytes = Encoding.UTF8.GetBytes(path);
        var buf = new byte[8 + pathBytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), id);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), pathBytes.Length);
        Buffer.BlockCopy(pathBytes, 0, buf, 8, pathBytes.Length);
        stream.OutputStream.Write(buf, 0, buf.Length);
    }

    private static void SendQuit(AdbStream stream)
    {
        try
        {
            var quit = new byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(quit.AsSpan(0, 4), IdQuit);
            BinaryPrimitives.WriteInt32LittleEndian(quit.AsSpan(4, 4), 0);
            stream.OutputStream.Write(quit, 0, 8);
        }
        catch { }
    }

    internal static string ShellQuote(string arg) => "'" + arg.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
}
