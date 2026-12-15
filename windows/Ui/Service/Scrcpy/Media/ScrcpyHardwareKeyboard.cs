// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using _1RM.Service.Scrcpy.Protocol;

namespace _1RM.Service.Scrcpy.Media;

// Optional hardware mode only. Text composition still belongs to the local WPF editor.
// scrcpy releases the device when its control connection closes.
internal sealed class ScrcpyHardwareKeyboard(Func<byte[], bool> send)
{
    private const int Id = 1;
    private static readonly byte[] Descriptor = Convert.FromHexString(
        "05010906A101050719E029E71500250175019508810295017508810195067508" +
        "150025650507190029658100C0");
    private readonly List<byte> _held = new(6);
    private bool _registered;

    internal bool Send(int action, int code, int meta)
    {
        byte usage = code switch
        {
            66 => 0x28, 111 => 0x29, 67 => 0x2A, 61 => 0x2B,
            122 => 0x4A, 92 => 0x4B, 112 => 0x4C, 123 => 0x4D, 93 => 0x4E,
            22 => 0x4F, 21 => 0x50, 20 => 0x51, 19 => 0x52,
            _ => 0
        };
        if (usage == 0 || action is not (0 or 1)) return false;
        if (action == 0)
        {
            if (_held.Contains(usage)) return true; // hardware repeat is handled by Android
            if (_held.Count == 6) return false;
            if (!_registered)
            {
                _registered = send(ScrcpyControlWriter.EncodeUhidCreate(Id, 0x18d1, 0x4ee7,
                    "RdpSync UHID Keyboard", Descriptor));
                if (!_registered) return false;
            }
            _held.Add(usage);
        }
        else if (!_held.Remove(usage)) return false;

        var report = new byte[8];
        if (_held.Count > 0)
            report[0] = (byte)(((meta & 4096) != 0 ? 1 : 0) | ((meta & 1) != 0 ? 2 : 0) |
                ((meta & 2) != 0 ? 4 : 0));
        _held.CopyTo(report, 2);
        send(ScrcpyControlWriter.EncodeUhidInput(Id, report));
        return true;
    }
}
