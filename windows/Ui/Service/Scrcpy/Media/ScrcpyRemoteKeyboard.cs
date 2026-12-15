// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Threading.Tasks;
using _1RM.Service.Scrcpy.Protocol;

namespace _1RM.Service.Scrcpy.Media;

/// <summary>Serialize device leases off the UI thread. Only an InputReader
/// acknowledgement counts as an attached external keyboard.</summary>
internal sealed class ScrcpyRemoteKeyboard(Func<string, Task<string>> shell, Action notifyFailure,
    Func<bool, Task<ScrcpyImeLease>> acquireLease)
{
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
    private bool _retired;
    private int _generation;
    private ScrcpyImeLease? _lease;
    private Func<byte[], bool>? _boundStream;
    public bool Transitioning { get { lock (_gate) return !_work.IsCompleted; } }

    public Task Update(bool local, Func<byte[], bool>? stream, bool reveal = false)
    {
        lock (_gate)
        {
            if (_retired) return _work;
            if (local && stream != null && _send != stream &&
                !stream(ScrcpyControlWriter.EncodeUhidCreate(KeyboardId, 0x18d1, 0x4ee7,
                    "RdpSync UHID Keyboard", Descriptor)))
                stream = null;
            if (!local && _send != null && _send == stream)
                stream(ScrcpyControlWriter.EncodeUhidDestroy(KeyboardId));
            _send = local ? stream : null;
            return Schedule(local, _send, !local && reveal);
        }
    }

    public Task Retire()
    {
        lock (_gate)
        {
            if (_retired) return _work;
            _retired = true;
            _send = null;
            return Schedule(false, null, false);
        }
    }

    private void Release()
    {
        var previous = _lease;
        _lease = null;
        _boundStream = null;
        previous?.Dispose();
    }

    private Task Schedule(bool local, Func<byte[], bool>? stream, bool reveal)
    {
        var generation = ++_generation;
        var prior = _work;
        bool Current() { lock (_gate) return generation == _generation; }
        return _work = Task.Run(async () =>
        {
            await prior.ConfigureAwait(false);
            if (!Current()) return;
            try
            {
                if (!local)
                {
                    Release();
                    if (reveal && Current())
                    {
                        var result = await shell(ScrcpyImeLease.Script("show")).ConfigureAwait(false);
                        if (result.Trim() != "OK") throw new IOException("Keyboard request failed.");
                    }
                    return;
                }

                var hardware = stream != null;
                if (_lease != null && (!_lease.Active || (_boundStream != null) != hardware)) Release();
                if (_lease != null && hardware && _boundStream != stream)
                {
                    try { _lease.Verify(); }
                    catch (IOException)
                    {
                        try { Release(); } catch (IOException) { /* The device already ended this lease. */ }
                    }
                }
                if (!Current()) return;
                _lease ??= await acquireLease(hardware).ConfigureAwait(false);
                _boundStream = stream;
            }
            catch (Exception)
            {
                if (Current() && !_retired) notifyFailure();
            }
        });
    }
}
