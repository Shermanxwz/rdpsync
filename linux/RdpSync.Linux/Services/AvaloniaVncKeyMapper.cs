// SPDX-License-Identifier: GPL-3.0-only
using Avalonia.Input;
using RdpSync.Linux.Core.Vnc;

namespace RdpSync.Linux.Services;

/// <summary>
/// Maps Avalonia Key & KeyModifiers to X11 / RFB KeySyms (RFC 6143 §7.5.4).
/// </summary>
public static class AvaloniaVncKeyMapper
{
    public static int ToKeySym(Key key, KeyModifiers modifiers, bool macTarget = false)
    {
        if (key >= Key.F1 && key <= Key.F12)
            return 0xffbe + ((int)key - (int)Key.F1);
        if (key >= Key.F13 && key <= Key.F24)
            return 0xffca + ((int)key - (int)Key.F13);

        bool shift = (modifiers & KeyModifiers.Shift) != 0;

        if (key >= Key.A && key <= Key.Z)
            return (shift ? 'A' : 'a') + ((int)key - (int)Key.A);

        if (key >= Key.D0 && key <= Key.D9)
        {
            int digit = (int)key - (int)Key.D0;
            if (!shift) return '0' + digit;
            return digit switch
            {
                1 => '!', 2 => '@', 3 => '#', 4 => '$', 5 => '%',
                6 => '^', 7 => '&', 8 => '*', 9 => '(', 0 => ')',
                _ => '0' + digit,
            };
        }

        if (key >= Key.NumPad0 && key <= Key.NumPad9)
            return 0xffb0 + ((int)key - (int)Key.NumPad0);

        return key switch
        {
            Key.LeftCtrl => VncKeys.Ctrl,
            Key.RightCtrl => VncKeys.Ctrl + 1,
            Key.LeftAlt => VncKeys.Alt,
            Key.RightAlt => VncKeys.Alt + 1,
            Key.LeftShift => VncKeys.Shift,
            Key.RightShift => VncKeys.Shift + 1,
            Key.LWin => macTarget ? VncKeys.Meta : VncKeys.Super,
            Key.RWin => macTarget ? VncKeys.Meta + 1 : VncKeys.Super + 1,
            Key.Tab => VncKeys.Tab,
            Key.Escape => VncKeys.Esc,
            Key.Back => VncKeys.Backspace,
            Key.Return or Key.Enter => VncKeys.Return,
            Key.Delete => VncKeys.Delete,
            Key.Insert => 0xff63,
            Key.Home => 0xff50,
            Key.Left => 0xff51,
            Key.Up => 0xff52,
            Key.Right => 0xff53,
            Key.Down => 0xff54,
            Key.PageUp => 0xff55,
            Key.PageDown => 0xff56,
            Key.End => 0xff57,
            Key.PrintScreen => 0xff61,
            Key.Pause => 0xff13,
            Key.CapsLock => 0xffe5,
            Key.NumLock => 0xff7f,
            Key.Scroll => 0xff14,
            Key.Apps => 0xff67,
            Key.Space => ' ',
            Key.OemMinus or Key.Subtract => shift ? '_' : '-',
            Key.OemPlus => shift ? '+' : '=',
            Key.Add => '+',
            Key.Multiply => '*',
            Key.Divide => '/',
            Key.Decimal => '.',
            Key.OemComma => shift ? '<' : ',',
            Key.OemPeriod => shift ? '>' : '.',
            Key.OemQuestion => shift ? '?' : '/',
            Key.OemOpenBrackets => shift ? '{' : '[',
            Key.OemCloseBrackets => shift ? '}' : ']',
            Key.OemQuotes => shift ? '"' : '\'',
            Key.OemPipe => shift ? '|' : '\\',
            Key.OemTilde => shift ? '~' : '`',
            Key.OemSemicolon => shift ? ':' : ';',
            _ => 0,
        };
    }
}
