// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using RdpSync.Linux.Core.Ssh;
using RdpSync.Linux.Services;

namespace RdpSync.Linux.Views.Hosts;

public sealed class TerminalCanvasControl : Control
{
    private static readonly FontFamily MonoFontFamily =
        new("JetBrains Mono, DejaVu Sans Mono, Liberation Mono, Noto Sans Mono CJK SC, Noto Sans CJK SC, Monospace");

    private readonly Vt100TerminalBuffer _buffer;
    private double _fontSizePt = 13.5;
    private double _cellWidth = 8.4;
    private double _cellHeight = 19.0;

    private bool _selecting;
    private (int Row, int Col)? _selStart;
    private (int Row, int Col)? _selEnd;

    public event Action<byte[]>? UserInputBytes;
    public event Action<int, int>? GridDimensionsChanged;
    public event Action? CopyRequested;
    public event Action? PasteRequested;

    public Vt100TerminalBuffer Buffer => _buffer;

    public double FontSizePt
    {
        get => _fontSizePt;
        set
        {
            var clamped = Math.Clamp(value, 10.0, 26.0);
            if (Math.Abs(_fontSizePt - clamped) > 0.01)
            {
                _fontSizePt = clamped;
                MeasureCellMetrics();
                RecalculateGridFromBounds();
                InvalidateVisual();
            }
        }
    }

    public TerminalCanvasControl(Vt100TerminalBuffer buffer)
    {
        _buffer = buffer ?? throw new ArgumentNullException(nameof(buffer));
        Focusable = true;
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Ibeam);
        MeasureCellMetrics();
    }

    private void MeasureCellMetrics()
    {
        var probe = new FormattedText(
            "MMMMMMMMMM",
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface(MonoFontFamily),
            _fontSizePt,
            Brushes.White);
        _cellWidth = Math.Max(6.0, probe.Width / 10.0);
        _cellHeight = Math.Max(13.0, Math.Ceiling(probe.Height * 1.22));
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        RecalculateGridFromBounds();
    }

    private void RecalculateGridFromBounds()
    {
        if (Bounds.Width < 80 || Bounds.Height < 40) return;
        int cols = Math.Clamp((int)Math.Floor((Bounds.Width - 16) / _cellWidth), 20, 400);
        int rows = Math.Clamp((int)Math.Floor((Bounds.Height - 12) / _cellHeight), 5, 250);
        if (cols != _buffer.Cols || rows != _buffer.Rows)
        {
            _buffer.Resize(cols, rows);
            GridDimensionsChanged?.Invoke(cols, rows);
            InvalidateVisual();
        }
    }

    public string GetSelectedText()
    {
        if (_selStart is not { } s || _selEnd is not { } e)
            return string.Empty;
        return _buffer.GetSelectedText(s.Row, s.Col, e.Row, e.Col);
    }

    public void SelectAllVisible()
    {
        _selStart = (0, 0);
        _selEnd = (Math.Max(0, _buffer.Rows - 1), Math.Max(0, _buffer.Cols - 1));
        InvalidateVisual();
    }

    public void ClearSelection()
    {
        if (_selStart != null || _selEnd != null)
        {
            _selStart = null;
            _selEnd = null;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        var bgDefault = new SolidColorBrush(Color.FromUInt32(Vt100TerminalBuffer.DefaultBackgroundArgb));
        context.FillRectangle(bgDefault, new Rect(0, 0, Bounds.Width, Bounds.Height));

        const double padX = 8.0;
        const double padY = 6.0;

        var (rows, cursorRow, cursorCol, showCursor) = _buffer.SnapshotViewport();
        var selectionBrush = new SolidColorBrush(Color.Parse("#557DDBC9"));
        var cursorBrush = new SolidColorBrush(Color.Parse("#CC7DDBC9"));

        (int sRow, int sCol, int eRow, int eCol)? normSel = NormalizeSelection();

        var regularTypeface = new Typeface(MonoFontFamily, FontStyle.Normal, FontWeight.Normal);
        var boldTypeface = new Typeface(MonoFontFamily, FontStyle.Normal, FontWeight.Bold);
        var italicTypeface = new Typeface(MonoFontFamily, FontStyle.Italic, FontWeight.Normal);

        for (int r = 0; r < rows.Length; r++)
        {
            var row = rows[r];
            double y = padY + r * _cellHeight;
            if (y > Bounds.Height) break;

            for (int c = 0; c < row.Length; c++)
            {
                var cell = row[c];
                if ((cell.Flags & VtCellFlags.WideContinuation) != 0)
                    continue;

                bool isWide = (cell.Flags & VtCellFlags.WideLead) != 0;
                int spanCols = isWide ? 2 : 1;
                double x = padX + c * _cellWidth;
                double w = spanCols * _cellWidth;

                uint fg = cell.ForegroundArgb;
                uint bg = cell.BackgroundArgb;
                if ((cell.Flags & VtCellFlags.Inverse) != 0)
                    (fg, bg) = (bg, fg);

                if (bg != Vt100TerminalBuffer.DefaultBackgroundArgb)
                {
                    context.FillRectangle(new SolidColorBrush(Color.FromUInt32(bg)), new Rect(x, y, w + 0.5, _cellHeight + 0.5));
                }

                if (normSel is { } sel && IsCellSelected(r, c, sel.sRow, sel.sCol, sel.eRow, sel.eCol))
                {
                    context.FillRectangle(selectionBrush, new Rect(x, y, w + 0.5, _cellHeight));
                }

                int cp = cell.Codepoint;
                if (cp > ' ')
                {
                    var tf = (cell.Flags & VtCellFlags.Bold) != 0
                        ? boldTypeface
                        : ((cell.Flags & VtCellFlags.Italic) != 0 ? italicTypeface : regularTypeface);

                    var brush = new SolidColorBrush(Color.FromUInt32(fg));
                    if ((cell.Flags & VtCellFlags.Dim) != 0)
                        brush.Opacity = 0.68;

                    var ft = new FormattedText(
                        char.ConvertFromUtf32(cp),
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        tf,
                        _fontSizePt,
                        brush);
                    context.DrawText(ft, new Point(x, y + 1));
                }

                if ((cell.Flags & VtCellFlags.Underline) != 0)
                {
                    var pen = new Pen(new SolidColorBrush(Color.FromUInt32(fg)), 1.0);
                    context.DrawLine(pen, new Point(x, y + _cellHeight - 2), new Point(x + w, y + _cellHeight - 2));
                }
            }
        }

        if (showCursor && cursorRow >= 0 && cursorRow < rows.Length && cursorCol >= 0 && cursorCol < _buffer.Cols)
        {
            double cx = padX + cursorCol * _cellWidth;
            double cy = padY + cursorRow * _cellHeight;
            if (IsFocused)
                context.FillRectangle(cursorBrush, new Rect(cx, cy, _cellWidth, _cellHeight));
            else
                context.DrawRectangle(new Pen(cursorBrush, 1.4), new Rect(cx + 0.5, cy + 0.5, _cellWidth - 1, _cellHeight - 1));
        }
    }

    private (int sRow, int sCol, int eRow, int eCol)? NormalizeSelection()
    {
        if (_selStart is not { } s || _selEnd is not { } e) return null;
        if (s.Row > e.Row || (s.Row == e.Row && s.Col > e.Col))
            return (e.Row, e.Col, s.Row, s.Col);
        return (s.Row, s.Col, e.Row, e.Col);
    }

    private static bool IsCellSelected(int r, int c, int sr, int sc, int er, int ec)
    {
        if (r < sr || r > er) return false;
        if (r == sr && r == er) return c >= sc && c <= ec;
        if (r == sr) return c >= sc;
        if (r == er) return c <= ec;
        return true;
    }

    private (int Row, int Col) HitTestCell(Point pt)
    {
        int col = Math.Clamp((int)Math.Floor((pt.X - 8.0) / _cellWidth), 0, Math.Max(0, _buffer.Cols - 1));
        int row = Math.Clamp((int)Math.Floor((pt.Y - 6.0) / _cellHeight), 0, Math.Max(0, _buffer.Rows - 1));
        return (row, col);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var props = e.GetCurrentPoint(this).Properties;
        if (props.IsLeftButtonPressed)
        {
            var cell = HitTestCell(e.GetPosition(this));
            _selecting = true;
            _selStart = cell;
            _selEnd = cell;
            e.Pointer.Capture(this);
            InvalidateVisual();
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_selecting)
        {
            _selEnd = HitTestCell(e.GetPosition(this));
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_selecting)
        {
            _selecting = false;
            _selEnd = HitTestCell(e.GetPosition(this));
            if (_selStart == _selEnd)
                ClearSelection();
            e.Pointer.Capture(null);
            InvalidateVisual();
            e.Handled = true;
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        int lines = e.Delta.Y > 0 ? 3 : -3;
        _buffer.ScrollViewport(lines);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        bool ctrl = (e.KeyModifiers & KeyModifiers.Control) != 0;
        bool shift = (e.KeyModifiers & KeyModifiers.Shift) != 0;

        if (ctrl && shift && e.Key == Key.C)
        {
            CopyRequested?.Invoke();
            e.Handled = true;
            return;
        }
        if (ctrl && shift && e.Key == Key.V)
        {
            PasteRequested?.Invoke();
            e.Handled = true;
            return;
        }

        var encoded = SshTerminalInputEncoder.EncodeKeyDown(e.Key, e.KeyModifiers, _buffer.ApplicationCursorKeys);
        if (encoded != null)
        {
            _buffer.ResetScrollViewport();
            ClearSelection();
            UserInputBytes?.Invoke(encoded);
            InvalidateVisual();
            e.Handled = true;
        }
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (string.IsNullOrEmpty(e.Text)) return;
        if (e.Text.Length == 1 && e.Text[0] < 0x20) return;

        _buffer.ResetScrollViewport();
        ClearSelection();
        UserInputBytes?.Invoke(Encoding.UTF8.GetBytes(e.Text));
        InvalidateVisual();
        e.Handled = true;
    }
}
