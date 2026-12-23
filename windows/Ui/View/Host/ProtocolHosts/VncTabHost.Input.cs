// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using _1RM.Service.Vnc;

namespace _1RM.View.Host.ProtocolHosts;

public sealed partial class VncTabHost
{
    private readonly TextBox _imeEditor = new()
    {
        Width = 8, Height = 22, Opacity = 0, BorderThickness = new Thickness(0), IsTabStop = false,
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
        IsHitTestVisible = false, IsUndoEnabled = false, ContextMenu = null, FocusVisualStyle = null
    };

    private readonly Dictionary<Key, int> _held = new();
    private bool _composing, _panning;
    private double _zoom = 1, _panX, _panY;
    private Point? _drag;
    private int _x, _y, _buttons, _wheelX, _wheelY;
    private uint _sequence;
    private HwndSource? _source;
    private Window? _window;
    private bool Active => IsVisible && _window?.IsActive == true && Status == ProtocolHostStatus.Connected;
    private bool Writable => Active && !_viewOnly;

    [DllImport("user32.dll", EntryPoint = "GetClipboardSequenceNumber")]
    private static extern uint ClipboardSequence();

    private void ConnectInput(Grid root)
    {
        InputMethod.SetIsInputMethodEnabled(this, false);
        InputMethod.SetIsInputMethodEnabled(_imeEditor, true);
        root.Children.Add(_imeEditor);
        _imeEditor.PreviewKeyDown += OnKeyDown;
        _imeEditor.PreviewKeyUp += OnKeyUp;
        _imeEditor.LostKeyboardFocus += (_, _) => ReleaseInput();
        TextCompositionManager.AddPreviewTextInputStartHandler(_imeEditor, (_, _) => _composing = true);
        TextCompositionManager.AddPreviewTextInputUpdateHandler(_imeEditor, (_, _) => _composing = true);
        TextCompositionManager.AddPreviewTextInputHandler(_imeEditor, (_, e) =>
        {
            _composing = false;
            if (!_imeEditor.IsKeyboardFocused || e.Text.Length == 0) return;
            var text = e.Text;
            e.Handled = true;
            if (Writable && !(text.Length == 1 && char.IsControl(text[0]))) Enqueue(c => c.Text(text));
            Dispatcher.InvokeAsync(() => { if (!_composing) _imeEditor.Clear(); });
        });
        _canvas.MouseDown += PointerButton;
        _canvas.MouseUp += PointerButton;
        _canvas.LostMouseCapture += (_, _) => ReleasePointer();
        _canvas.MouseMove += (_, e) =>
        {
            var pos = e.GetPosition(_canvas);
            UpdateCursor(pos);
            if (_drag is Point last)
            {
                _panX += pos.X - last.X;
                _panY += pos.Y - last.Y;
                _drag = pos;
                UpdateGeometry();
                return;
            }
            if (!Writable || _panning) return;
            var before = (_x, _y);
            if (Locate(pos) && before != (_x, _y)) SendPointer(_buttons);
        };
        _canvas.MouseWheel += (_, e) =>
        {
            var pos = e.GetPosition(_canvas);
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) Zoom(pos, e.Delta);
            else Scroll(pos, e.Delta, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
            e.Handled = true;
        };
        Loaded += (_, _) =>
        {
            DetachWindow();
            _window = Window.GetWindow(this);
            if (_window != null)
            {
                _window.Deactivated += WindowDeactivated;
                _window.Activated += WindowActivated;
            }
            ScheduleViewport();
            _source = PresentationSource.FromVisual(this) as HwndSource;
            _source?.AddHook(HorizontalWheel);
            if (Status == ProtocolHostStatus.Connected) { RefreshToolbar(); FocusOnMe(); }
        };
        Unloaded += (_, _) => { ReleaseInput(); DetachWindow(); };
    }

    private void WindowDeactivated(object? sender, EventArgs e) { ReleaseInput(); HideCursor(); }
    private void WindowActivated(object? sender, EventArgs e) => UpdateCursor();

    private void DetachWindow()
    {
        if (_window != null)
        {
            _window.Deactivated -= WindowDeactivated;
            _window.Activated -= WindowActivated;
        }
        HideCursor();
        if (_source is { IsDisposed: false }) _source.RemoveHook(HorizontalWheel);
        _source = null;
        _window = null;
    }

    private IntPtr HorizontalWheel(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x020E && Writable && _canvas.IsMouseOver)
        {
            Scroll(Mouse.GetPosition(_canvas), -unchecked((short)(wParam.ToInt64() >> 16)), true);
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void ResetZoom()
    {
        _panX = _panY = 0;
        _zoom = 1;
        UpdateGeometry();
    }

    private void UpdateGeometry()
    {
        if (Frame is not { } frame || _canvas.ActualWidth <= 0 || _canvas.ActualHeight <= 0)
        {
            HideCursor();
            return;
        }
        double width = _canvas.ActualWidth, height = _canvas.ActualHeight;
        double x = width / frame.PixelWidth, y = height / frame.PixelHeight;
        double scale = _zoom * (_scale switch
        {
            "original" => 1 / VisualTreeHelper.GetDpi(this).DpiScaleX,
            "fill" => Math.Max(x, y),
            _ => Math.Min(x, y)
        });
        _screen.Width = frame.PixelWidth * scale;
        _screen.Height = frame.PixelHeight * scale;
        double dx = Math.Max(0, (_screen.Width - width) / 2), dy = Math.Max(0, (_screen.Height - height) / 2);
        _panX = Math.Clamp(_panX, -dx, dx);
        _panY = Math.Clamp(_panY, -dy, dy);
        Canvas.SetLeft(_screen, (width - _screen.Width) / 2 + _panX);
        Canvas.SetTop(_screen, (height - _screen.Height) / 2 + _panY);
        UpdateCursor();
    }

    private void Zoom(Point pos, int delta)
    {
        if (Frame == null) return;
        var before = _zoom;
        _zoom = Math.Clamp(_zoom * Math.Pow(1.15, delta / 120d), 0.2, 8);
        var ratio = _zoom / before;
        _panX = _panX * ratio + (pos.X - _canvas.ActualWidth / 2) * (1 - ratio);
        _panY = _panY * ratio + (pos.Y - _canvas.ActualHeight / 2) * (1 - ratio);
        UpdateGeometry();
    }

    private bool Locate(Point pos)
    {
        if (Frame is not { } frame || !(_screen.Width > 0 && _screen.Height > 0)) return false;
        var x = (pos.X - Canvas.GetLeft(_screen)) / _screen.Width;
        var y = (pos.Y - Canvas.GetTop(_screen)) / _screen.Height;
        if (_buttons == 0 && (x < 0 || y < 0 || x >= 1 || y >= 1)) return false;
        _x = Math.Clamp((int)(x * frame.PixelWidth), 0, frame.PixelWidth - 1);
        _y = Math.Clamp((int)(y * frame.PixelHeight), 0, frame.PixelHeight - 1);
        return true;
    }

    private void PointerButton(object sender, MouseButtonEventArgs e)
    {
        int mask = e.ChangedButton switch { MouseButton.Left => 1, MouseButton.Middle => 2, MouseButton.Right => 4, _ => 0 };
        if (mask == 0) return;
        e.Handled = true;
        FocusOnMe();
        var pos = e.GetPosition(_canvas);
        var pressed = e.ButtonState == MouseButtonState.Pressed;
        if (_panning)
        {
            if (pressed) { _drag = pos; _canvas.CaptureMouse(); }
            else { _drag = null; _canvas.ReleaseMouseCapture(); }
            return;
        }
        if (!Writable || !Locate(pos)) return;
        if (pressed)
        {
            _imeEditor.RenderTransform = new TranslateTransform(pos.X, Math.Max(0, pos.Y - 22));
            _buttons |= mask;
            _canvas.CaptureMouse();
        }
        else _buttons &= ~mask;
        SendPointer(_buttons);
        if (_buttons == 0) _canvas.ReleaseMouseCapture();
    }

    private void Scroll(Point pos, int delta, bool horizontal)
    {
        if (!Writable || !Locate(pos)) return;
        ref var units = ref (horizontal ? ref _wheelX : ref _wheelY);
        units += delta;
        while (Math.Abs(units) >= 120)
        {
            Click(horizontal ? (units > 0 ? 32 : 64) : (units > 0 ? 8 : 16));
            units -= Math.Sign(units) * 120;
        }
    }

    private void SendPointer(int buttons)
    {
        int x = _x, y = _y;
        Enqueue(c => c.Pointer(x, y, buttons));
    }

    private void Click(int mask)
    {
        int x = _x, y = _y, held = _buttons;
        Enqueue(c => { c.Pointer(x, y, mask | held); c.Pointer(x, y, held); });
    }

    private void ReleasePointer()
    {
        _drag = null;
        if (_buttons != 0) { _buttons = 0; SendPointer(0); }
        if (_canvas.IsMouseCaptured) _canvas.ReleaseMouseCapture();
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (!Writable) { e.Handled = true; return; }
        if (_composing || e.Key is Key.ImeProcessed or Key.DeadCharProcessed) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var symbol = KeySymbol(key, Keyboard.Modifiers, Profile.TargetOs == "macos");
        if (symbol == 0) return; // Printable text and IME commits go through TSF.
        if (_held.TryAdd(key, symbol) || e.IsRepeat) Enqueue(c => c.Key(symbol, true));
        e.Handled = true;
    }

    private void OnKeyUp(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (!_held.Remove(key, out var symbol)) return;
        Enqueue(c => c.Key(symbol, false));
        e.Handled = true;
    }

    internal static int KeySymbol(Key key, ModifierKeys modifiers, bool mac)
    {
        if (key >= Key.F1 && key <= Key.F12) return 0xffbe + (int)key - (int)Key.F1;
        bool shortcut = (modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != 0;
        if (shortcut && key >= Key.A && key <= Key.Z) return 'a' + (int)key - (int)Key.A;
        if (shortcut && key >= Key.D0 && key <= Key.D9) return '0' + (int)key - (int)Key.D0;
        if (shortcut && key >= Key.NumPad0 && key <= Key.NumPad9) return 0xffb0 + (int)key - (int)Key.NumPad0;
        return key switch
        {
            Key.LeftCtrl => VncKeys.Ctrl, Key.RightCtrl => VncKeys.Ctrl + 1,
            Key.LeftAlt => VncKeys.Alt, Key.RightAlt => VncKeys.Alt + 1,
            Key.LeftShift => VncKeys.Shift, Key.RightShift => VncKeys.Shift + 1,
            Key.LWin => mac ? VncKeys.Meta : VncKeys.Super, Key.RWin => mac ? VncKeys.Meta + 1 : VncKeys.Super + 1,
            Key.Tab => VncKeys.Tab, Key.Escape => VncKeys.Esc, Key.Back => VncKeys.Backspace,
            Key.Return => VncKeys.Return, Key.Delete => VncKeys.Delete, Key.Insert => 0xff63, Key.Home => 0xff50,
            Key.Left => 0xff51, Key.Up => 0xff52, Key.Right => 0xff53, Key.Down => 0xff54, Key.PageUp => 0xff55,
            Key.PageDown => 0xff56, Key.End => 0xff57, Key.PrintScreen => 0xff61, Key.Pause => 0xff13,
            Key.CapsLock => 0xffe5, Key.NumLock => 0xff7f, Key.Scroll => 0xff14, Key.Apps => 0xff67,
            Key.Space when shortcut => ' ', Key.OemMinus when shortcut => '-', Key.OemPlus when shortcut => '=',
            Key.OemComma when shortcut => ',', Key.OemPeriod when shortcut => '.', Key.OemQuestion when shortcut => '/',
            Key.OemOpenBrackets when shortcut => '[', Key.OemCloseBrackets when shortcut => ']',
            Key.OemQuotes when shortcut => 39, Key.OemPipe when shortcut => 92, Key.OemTilde when shortcut => 96,
            Key.OemSemicolon when shortcut => 59,
            _ => 0
        };
    }

    private void ReleaseInput()
    {
        var keys = new List<int>(_held.Values);
        _held.Clear();
        foreach (var symbol in keys) Enqueue(c => c.Key(symbol, false));
        _composing = false;
        _imeEditor.Clear();
        _wheelX = _wheelY = 0;
        ReleasePointer();
    }

    private void WatchClipboard()
    {
        var sequence = ClipboardSequence();
        if (sequence == _sequence) return;
        _sequence = sequence;
        if (Writable && _sync) SendClipboard(false);
    }

    private void ReceiveClipboard(string text)
    {
        try
        {
            Clipboard.SetText(text.ReplaceLineEndings(Environment.NewLine));
            _sequence = ClipboardSequence();
        }
        catch (ExternalException) { /* Another application owns the clipboard. */ }
    }

    private void SendClipboard(bool pasteOnIos)
    {
        if (!Writable) return;
        try
        {
            if (!Clipboard.ContainsText()) return;
            var value = Clipboard.GetText();
            if (value.Length is 0 or > RfbClipboard.Limit) return;
            _sequence = ClipboardSequence();
            if (pasteOnIos) Enqueue(c => c.PasteOnIos(value));
            else Enqueue(c => c.SendClipboard(value));
        }
        catch (ExternalException) { /* Busy or access denied. */ }
    }
}
