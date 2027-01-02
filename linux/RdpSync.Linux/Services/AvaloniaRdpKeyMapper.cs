// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Generic;
using Avalonia.Input;

namespace RdpSync.Linux.Services;

/// <summary>
/// Maps Avalonia <see cref="Key"/> values to RDP PS/2 Set 1 scancodes + Extended bank (0=base, 1=0xE0, 2=0xE1).
/// </summary>
public static class AvaloniaRdpKeyMapper
{
    private static readonly Dictionary<Key, (ushort Scancode, int ExtendedBank)> Map = new()
    {
        [Key.Escape] = (0x01, 0),
        [Key.D1] = (0x02, 0),
        [Key.D2] = (0x03, 0),
        [Key.D3] = (0x04, 0),
        [Key.D4] = (0x05, 0),
        [Key.D5] = (0x06, 0),
        [Key.D6] = (0x07, 0),
        [Key.D7] = (0x08, 0),
        [Key.D8] = (0x09, 0),
        [Key.D9] = (0x0A, 0),
        [Key.D0] = (0x0B, 0),
        [Key.OemMinus] = (0x0C, 0),
        [Key.OemPlus] = (0x0D, 0),
        [Key.Back] = (0x0E, 0),
        [Key.Tab] = (0x0F, 0),

        [Key.Q] = (0x10, 0),
        [Key.W] = (0x11, 0),
        [Key.E] = (0x12, 0),
        [Key.R] = (0x13, 0),
        [Key.T] = (0x14, 0),
        [Key.Y] = (0x15, 0),
        [Key.U] = (0x16, 0),
        [Key.I] = (0x17, 0),
        [Key.O] = (0x18, 0),
        [Key.P] = (0x19, 0),
        [Key.OemOpenBrackets] = (0x1A, 0),
        [Key.OemCloseBrackets] = (0x1B, 0),
        [Key.Enter] = (0x1C, 0),
        [Key.LeftCtrl] = (0x1D, 0),
        [Key.RightCtrl] = (0x1D, 1),

        [Key.A] = (0x1E, 0),
        [Key.S] = (0x1F, 0),
        [Key.D] = (0x20, 0),
        [Key.F] = (0x21, 0),
        [Key.G] = (0x22, 0),
        [Key.H] = (0x23, 0),
        [Key.J] = (0x24, 0),
        [Key.K] = (0x25, 0),
        [Key.L] = (0x26, 0),
        [Key.OemSemicolon] = (0x27, 0),
        [Key.OemQuotes] = (0x28, 0),
        [Key.OemTilde] = (0x29, 0),
        [Key.LeftShift] = (0x2A, 0),
        [Key.OemPipe] = (0x2B, 0),
        [Key.OemBackslash] = (0x2B, 0),

        [Key.Z] = (0x2C, 0),
        [Key.X] = (0x2D, 0),
        [Key.C] = (0x2E, 0),
        [Key.V] = (0x2F, 0),
        [Key.B] = (0x30, 0),
        [Key.N] = (0x31, 0),
        [Key.M] = (0x32, 0),
        [Key.OemComma] = (0x33, 0),
        [Key.OemPeriod] = (0x34, 0),
        [Key.OemQuestion] = (0x35, 0),
        [Key.RightShift] = (0x36, 0),
        [Key.Multiply] = (0x37, 0),
        [Key.LeftAlt] = (0x38, 0),
        [Key.RightAlt] = (0x38, 1),
        [Key.Space] = (0x39, 0),
        [Key.CapsLock] = (0x3A, 0),

        [Key.F1] = (0x3B, 0),
        [Key.F2] = (0x3C, 0),
        [Key.F3] = (0x3D, 0),
        [Key.F4] = (0x3E, 0),
        [Key.F5] = (0x3F, 0),
        [Key.F6] = (0x40, 0),
        [Key.F7] = (0x41, 0),
        [Key.F8] = (0x42, 0),
        [Key.F9] = (0x43, 0),
        [Key.F10] = (0x44, 0),
        [Key.NumLock] = (0x45, 0),
        [Key.Scroll] = (0x46, 0),

        [Key.NumPad7] = (0x47, 0),
        [Key.NumPad8] = (0x48, 0),
        [Key.NumPad9] = (0x49, 0),
        [Key.Subtract] = (0x4A, 0),
        [Key.NumPad4] = (0x4B, 0),
        [Key.NumPad5] = (0x4C, 0),
        [Key.NumPad6] = (0x4D, 0),
        [Key.Add] = (0x4E, 0),
        [Key.NumPad1] = (0x4F, 0),
        [Key.NumPad2] = (0x50, 0),
        [Key.NumPad3] = (0x51, 0),
        [Key.NumPad0] = (0x52, 0),
        [Key.Decimal] = (0x53, 0),
        [Key.Divide] = (0x35, 1),

        [Key.F11] = (0x57, 0),
        [Key.F12] = (0x58, 0),

        [Key.PrintScreen] = (0x37, 1),
        [Key.Pause] = (0x1D, 2),
        [Key.Home] = (0x47, 1),
        [Key.Up] = (0x48, 1),
        [Key.PageUp] = (0x49, 1),
        [Key.Left] = (0x4B, 1),
        [Key.Right] = (0x4D, 1),
        [Key.End] = (0x4F, 1),
        [Key.Down] = (0x50, 1),
        [Key.PageDown] = (0x51, 1),
        [Key.Insert] = (0x52, 1),
        [Key.Delete] = (0x53, 1),
        [Key.LWin] = (0x5B, 1),
        [Key.RWin] = (0x5C, 1),
        [Key.Apps] = (0x5D, 1),
    };

    public static bool TryMapKey(Key key, out ushort scancode, out int extendedBank)
    {
        if (Map.TryGetValue(key, out var entry))
        {
            scancode = entry.Scancode;
            extendedBank = entry.ExtendedBank;
            return true;
        }
        scancode = 0;
        extendedBank = 0;
        return false;
    }
}
