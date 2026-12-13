// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace _1RM.View.Host.ProtocolHosts;

internal enum SshTerminalMessageKind
{
    Ready,
    Input,
    Resize,
    OutputAcknowledged,
    Copy,
    PasteRequest,
    ContextMenu,
    FontSize
}

internal readonly record struct SshTerminalMessage(
    SshTerminalMessageKind Kind,
    ReadOnlyMemory<byte> Bytes = default,
    uint Columns = 0,
    uint Rows = 0,
    bool HasSelection = false,
    uint FontSize = 0);

/// <summary>
/// Dependency-free protocol for one future WebView2 terminal page. The embedder must serve only
/// signed-off local resources, reject all other browser requests, and invoke Receive only for its main frame.
/// </summary>
internal sealed class SshTerminalWebBridge : IDisposable
{
    internal const string Page = "https://rdpsync-terminal.invalid/v1/index.html";
    internal const string Host = "rdpsync-terminal.invalid";
    internal const int MaxFrameBytes = 16 * 1024;
    internal const int MaxMessageCharacters = ((MaxFrameBytes + 2) / 3 * 4) + 256;
    private static readonly TimeSpan AckDeadline = TimeSpan.FromSeconds(10);
    private readonly object _gate = new();
    private readonly string _nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    private bool _begun;
    private bool _ready;
    private bool _closed;
    private int _sequence;
    private Pending? _pending;
    private sealed record Pending(int Sequence, TaskCompletionSource<bool> Ack);

    internal static bool IsMainPage(string? exactUri) => string.Equals(exactUri, Page, StringComparison.Ordinal);

    // No query, fragment, frame source, redirects, external fetch or CDN. The browser adapter
    // must intercept every resource source kind and serve the corresponding pinned bytes, not the network.
    internal static bool IsPackagedResource(string? exactUri, string method) =>
        string.Equals(method, "GET", StringComparison.Ordinal) && exactUri is
            Page or "https://rdpsync-terminal.invalid/v1/terminal.js" or
            "https://rdpsync-terminal.invalid/v1/xterm.js" or "https://rdpsync-terminal.invalid/v1/xterm.css";

    internal string BeginAfterNavigation(string exactMainPage)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_begun || !IsMainPage(exactMainPage))
                throw new InvalidOperationException("The SSH renderer navigation is not authorized.");
            _begun = true;
            return JsonSerializer.Serialize(new { v = 1, kind = "hello", nonce = _nonce });
        }
    }

    internal string BuildControlCommand(string kind)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (!_ready) throw new InvalidOperationException("The SSH renderer is not ready.");
            return JsonSerializer.Serialize(new { v = 1, kind, nonce = _nonce });
        }
    }

    internal string BuildSetFontSizeCommand(int size)
    {
        var clamped = Math.Clamp(size, 10, 24);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (!_ready) throw new InvalidOperationException("The SSH renderer is not ready.");
            return JsonSerializer.Serialize(new { v = 1, kind = "set_font_size", nonce = _nonce, size = clamped });
        }
    }

    internal string BuildPasteCommand(string text)
    {
        if (string.IsNullOrEmpty(text)) throw new ArgumentException("Paste text cannot be empty.", nameof(text));
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > MaxFrameBytes)
            bytes = bytes.AsSpan(0, MaxFrameBytes).ToArray();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (!_ready) throw new InvalidOperationException("The SSH renderer is not ready.");
            return JsonSerializer.Serialize(new
            {
                v = 1,
                kind = "paste",
                nonce = _nonce,
                data = Convert.ToBase64String(bytes)
            });
        }
    }

    internal bool Receive(string source, string payload, out SshTerminalMessage message)
    {
        message = default;
        if (!IsMainPage(source) || payload is null || payload.Length == 0 ||
            payload.Length > MaxMessageCharacters) return false;
        try
        {
            using var doc = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 3 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            var fields = new Dictionary<string, JsonElement>(6, StringComparer.Ordinal);
            foreach (var item in root.EnumerateObject())
                if (fields.Count >= 6 || !fields.TryAdd(item.Name, item.Value)) return false;
            if (!ReadString("kind", fields, out var kind) ||
                !ReadString("nonce", fields, out var nonce) || !string.Equals(nonce, _nonce, StringComparison.Ordinal) ||
                !ReadUint("v", fields, out var version) || version != 1) return false;

            lock (_gate)
            {
                if (_closed || !_begun) return false;
                if (kind == "ready" && fields.Count == 3 && !_ready)
                {
                    _ready = true;
                    message = new(SshTerminalMessageKind.Ready);
                    return true;
                }
                if (!_ready) return false;
                if (kind == "input" && fields.Count == 4 && ReadString("data", fields, out var data) &&
                    TryBase64(data, out var bytes))
                {
                    message = new(SshTerminalMessageKind.Input, bytes);
                    return true;
                }
                if (kind == "copy" && fields.Count == 4 && ReadString("data", fields, out var copyData) &&
                    TryBase64(copyData, out var copyBytes))
                {
                    message = new(SshTerminalMessageKind.Copy, copyBytes);
                    return true;
                }
                if (kind == "paste_request" && fields.Count == 3)
                {
                    message = new(SshTerminalMessageKind.PasteRequest);
                    return true;
                }
                if (kind == "context_menu" && fields.Count == 4 && ReadBool("hasSelection", fields, out var hasSel))
                {
                    message = new(SshTerminalMessageKind.ContextMenu, HasSelection: hasSel);
                    return true;
                }
                if (kind == "font_size" && fields.Count == 4 && ReadUint("size", fields, out var sz) && sz is >= 10 and <= 24)
                {
                    message = new(SshTerminalMessageKind.FontSize, FontSize: sz);
                    return true;
                }
                if (kind == "resize" && fields.Count == 5 &&
                    ReadUint("cols", fields, out var cols) && ReadUint("rows", fields, out var rows) &&
                    cols is >= 1 and <= 500 && rows is >= 1 and <= 300)
                {
                    message = new(SshTerminalMessageKind.Resize, Columns: cols, Rows: rows);
                    return true;
                }
                if (kind == "ack" && fields.Count == 4 && ReadUint("seq", fields, out var seq) &&
                    _pending is Pending ready && seq == (uint)ready.Sequence && ready.Ack.TrySetResult(true))
                {
                    message = new(SshTerminalMessageKind.OutputAcknowledged);
                    return true;
                }
                return false;
            }
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        { return false; }
    }

    // Send with PostWebMessageAsJson, never ExecuteScript. A renderer ACK only after xterm.write's callback
    // keeps at most one output frame in flight, including during background stalls.
    internal async Task SendOutputAsync(ReadOnlyMemory<byte> bytes,
        Func<string, CancellationToken, Task> postJson, CancellationToken ct)
    {
        if (bytes.IsEmpty || bytes.Length > MaxFrameBytes) throw new ArgumentOutOfRangeException(nameof(bytes));
        ct.ThrowIfCancellationRequested();
        Pending next;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (!_ready || _pending is not null || _sequence == int.MaxValue)
                throw new InvalidOperationException("The SSH renderer cannot accept output.");
            next = new Pending(++_sequence, new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
            _pending = next;
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(AckDeadline);
            var frame = JsonSerializer.Serialize(new {
                v = 1, kind = "output", nonce = _nonce, seq = next.Sequence,
                data = Convert.ToBase64String(bytes.Span),
            });
            await postJson(frame, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            await next.Ack.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch
        {
            // A stalled/replaced page must not receive more output or issue more input.
            Dispose();
            throw;
        }
        finally
        {
            lock (_gate) { if (_pending == next) _pending = null; }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _pending?.Ack.TrySetCanceled();
            _pending = null;
        }
    }

    private static bool ReadString(string key, Dictionary<string, JsonElement> fields, out string value)
    {
        value = "";
        if (!fields.TryGetValue(key, out var field) || field.ValueKind != JsonValueKind.String) return false;
        value = field.GetString()!;
        return true;
    }

    private static bool ReadUint(string key, Dictionary<string, JsonElement> fields, out uint value)
    {
        value = 0;
        return fields.TryGetValue(key, out var field) && field.ValueKind == JsonValueKind.Number &&
            field.TryGetUInt32(out value);
    }

    private static bool ReadBool(string key, Dictionary<string, JsonElement> fields, out bool value)
    {
        value = false;
        if (!fields.TryGetValue(key, out var field)) return false;
        if (field.ValueKind == JsonValueKind.True) { value = true; return true; }
        if (field.ValueKind == JsonValueKind.False) { value = false; return true; }
        return false;
    }

    private static bool TryBase64(string text, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (text.Length == 0 || text.Length % 4 != 0 || text.Length > ((MaxFrameBytes + 2) / 3 * 4))
            return false;
        // Bound the allocation, reject whitespace, noncanonical tail bits and extra padding.
        var buffer = new byte[Math.Min(MaxFrameBytes, text.Length / 4 * 3)];
        if (!Convert.TryFromBase64String(text, buffer, out var written) || written == 0 ||
            !string.Equals(text, Convert.ToBase64String(buffer, 0, written), StringComparison.Ordinal))
            return false;
        bytes = buffer.AsSpan(0, written).ToArray();
        return true;
    }
}
