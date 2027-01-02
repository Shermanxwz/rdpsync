// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Text;
using Avalonia.Input;

namespace RdpSync.Linux.Services;

/// <summary>
/// Encodes Avalonia keyboard events into xterm-256color byte sequences.
/// </summary>
public static class SshTerminalInputEncoder
{
    public static byte[]? EncodeKeyDown(Key key, KeyModifiers modifiers, bool applicationCursorKeys)
    {
        bool ctrl = (modifiers & KeyModifiers.Control) != 0;
        bool alt = (modifiers & KeyModifiers.Alt) != 0;
        bool shift = (modifiers & KeyModifiers.Shift) != 0;

        // Reserve Ctrl+Shift+C / Ctrl+Shift+V for terminal Copy / Paste shortcuts
        if (ctrl && shift && key is Key.C or Key.V)
            return null;

        if (ctrl && !alt)
        {
            if (key >= Key.A && key <= Key.Z)
                return [(byte)(1 + ((int)key - (int)Key.A))];
            if (key == Key.OemOpenBrackets) return [0x1B];
            if (key == Key.OemPipe) return [0x1C];
            if (key == Key.OemCloseBrackets) return [0x1D];
            if (key == Key.Space) return [0x00];
        }

        string? seq = key switch
        {
            Key.Enter or Key.Return => "\r",
            Key.Back => "\x7f",
            Key.Tab => shift ? "\x1b[Z" : "\t",
            Key.Escape => "\x1b",
            Key.Up => applicationCursorKeys ? "\x1bOA" : "\x1b[A",
            Key.Down => applicationCursorKeys ? "\x1bOB" : "\x1b[B",
            Key.Right => applicationCursorKeys ? "\x1bOC" : "\x1b[C",
            Key.Left => applicationCursorKeys ? "\x1bOD" : "\x1b[D",
            Key.Home => applicationCursorKeys ? "\x1bOH" : "\x1b[H",
            Key.End => applicationCursorKeys ? "\x1bOF" : "\x1b[F",
            Key.Insert => "\x1b[2~",
            Key.Delete => "\x1b[3~",
            Key.PageUp => "\x1b[5~",
            Key.PageDown => "\x1b[6~",
            Key.F1 => "\x1bOP",
            Key.F2 => "\x1bOQ",
            Key.F3 => "\x1bOR",
            Key.F4 => "\x1bOS",
            Key.F5 => "\x1b[15~",
            Key.F6 => "\x1b[17~",
            Key.F7 => "\x1b[18~",
            Key.F8 => "\x1b[19~",
            Key.F9 => "\x1b[20~",
            Key.F10 => "\x1b[21~",
            Key.F11 => "\x1b[23~",
            Key.F12 => "\x1b[24~",
            _ => null,
        };

        if (seq != null)
        {
            if (alt && !seq.StartsWith('\x1b'))
                seq = "\x1b" + seq;
            return Encoding.UTF8.GetBytes(seq);
        }

        if (alt && !ctrl && key >= Key.A && key <= Key.Z)
        {
            char c = (char)((shift ? 'A' : 'a') + ((int)key - (int)Key.A));
            return [0x1B, (byte)c];
        }

        return null;
    }
}
