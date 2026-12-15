// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Threading.Tasks;
using _1RM.Service.Scrcpy.Protocol;

namespace _1RM.Service.Scrcpy.Media;

/// <summary>
/// One lease per ADB link. The UHID device belongs to a control stream, but the
/// preference belongs to the link and survives replacement of the video server.
/// UI callers only enqueue work. Reads and restoration are serialized.
/// </summary>
internal sealed class ScrcpyRemoteKeyboard(Func<string, Task<string>> shell, Action notifyFailure,
    Func<Task<IDisposable>>? acquireLease = null)
{
    private const string Key = "secure show_ime_with_hard_keyboard";
    private const int KeyboardId = 1;
    // HID boot keyboard. Keep in sync with Android ScrcpyUhidHelper.
    private static readonly byte[] Descriptor =
    {
        0x05, 0x01, 0x09, 0x06, 0xa1, 0x01, 0x05, 0x07,
        0x19, 0xe0, 0x29, 0xe7, 0x15, 0x00, 0x25, 0x01,
        0x75, 0x01, 0x95, 0x08, 0x81, 0x02, 0x95, 0x01,
        0x75, 0x08, 0x81, 0x01, 0x95, 0x06, 0x75, 0x08,
        0x15, 0x00, 0x25, 0x65, 0x05, 0x07, 0x19, 0x00,
        0x29, 0x65, 0x81, 0x00, 0xc0,
    };

    private readonly object _gate = new();
    private Task _work = Task.CompletedTask;
    private Func<byte[], bool>? _send;
    private volatile bool _local;
    private volatile bool _retired;
    private bool _suppressed;
    private string? _original;
    private IDisposable? _lease;
    private volatile bool _software;
    private volatile bool _reveal;

    public Task Update(bool local, Func<byte[], bool>? stream, bool reveal = false)
    {
        lock (_gate)
        {
            if (_retired) return _work;
            _software = stream == null;
            _reveal = !local && reveal;
            _local = local;
            if (local && stream != null && _send != stream)
                stream(ScrcpyControlWriter.EncodeUhidCreate(KeyboardId, 0x18d1, 0x4ee7,
                    "RdpSync UHID Keyboard", Descriptor));
            if (!local && _send != null && _send == stream)
                stream(ScrcpyControlWriter.EncodeUhidDestroy(KeyboardId));
            _send = local ? stream : null;
            return Schedule();
        }
    }

    public Task Retire()
    {
        lock (_gate)
        {
            if (_retired) return _work;
            _retired = true;
            _send = null; // Closing the control socket releases this server's UHID device.
            return Schedule();
        }
    }

    private Task Schedule()
    {
        var prior = _work;
        return _work = Task.Run(async () =>
        {
            await prior.ConfigureAwait(false);
            try
            {
                if (_retired || !_local || !_software)
                {
                    var priorLease = _lease;
                    _lease = null;
                    priorLease?.Dispose();
                }
                if (_retired || !_local || _software)
                {
                    if (_original == "1") await Write($"settings put {Key} 1").ConfigureAwait(false);
                    if (_original == "null") await Write($"settings delete {Key}").ConfigureAwait(false);
                    _original = null;
                    _suppressed = false;
                    if (_retired) return;
                    if (_local && _software && _lease == null)
                    {
                        if (acquireLease == null) throw new IOException("No keyboard control stream.");
                        _lease = await acquireLease().ConfigureAwait(false);
                    }
                    else if (!_local && _reveal)
                    {
                        _reveal = false;
                        var result = await shell(ScrcpyImeLease.Script("show")).ConfigureAwait(false);
                        if (result.Trim() != "OK") throw new IOException("Keyboard request failed.");
                    }
                }
                else if (!_suppressed)
                {
                    var before = (await shell($"settings get {Key}").ConfigureAwait(false)).Trim();
                    if (_retired || !_local) return;
                    if (before is "1" or "null")
                    {
                        // Preserve the undo operation even if the write receipt times out.
                        _original ??= before;
                        await Write($"settings put {Key} 0").ConfigureAwait(false);
                    }
                    else if (before != "0") throw new IOException("Unknown remote keyboard preference.");
                    _suppressed = true;
                }
            }
            catch (Exception)
            {
                if (!_retired) notifyFailure();
            }
        });
    }

    private async Task Write(string command)
    {
        var reply = (await shell(command).ConfigureAwait(false)).Trim();
        if (reply.Length != 0 && !reply.StartsWith("Deleted ", StringComparison.Ordinal))
            throw new IOException("Cannot change remote keyboard preference.");
    }
}
