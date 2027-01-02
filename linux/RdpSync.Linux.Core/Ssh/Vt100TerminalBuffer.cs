// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Text;

namespace RdpSync.Linux.Core.Ssh;

[Flags]
public enum VtCellFlags : byte
{
    None = 0,
    Bold = 1 << 0,
    Dim = 1 << 1,
    Italic = 1 << 2,
    Underline = 1 << 3,
    Inverse = 1 << 4,
    WideLead = 1 << 5,
    WideContinuation = 1 << 6,
}

public record struct VtCell
{
    public int Codepoint;
    public uint ForegroundArgb;
    public uint BackgroundArgb;
    public VtCellFlags Flags;

    public static VtCell Blank(uint fg = Vt100TerminalBuffer.DefaultForegroundArgb, uint bg = Vt100TerminalBuffer.DefaultBackgroundArgb) =>
        new()
        {
            Codepoint = ' ',
            ForegroundArgb = fg,
            BackgroundArgb = bg,
            Flags = VtCellFlags.None,
        };
}

/// <summary>
/// Thread-safe VT100 / xterm-256color / 24-bit TrueColor terminal emulator buffer
/// supporting Main + Alternate Screen (vim/htop/tmux), scrollback history, SGR 16/256/RGB colors,
/// DECSTBM scroll regions, CJK East-Asian double-width alignment, and text selection extraction.
/// </summary>
public sealed class Vt100TerminalBuffer
{
    public const uint DefaultForegroundArgb = 0xFFE1E9EC;
    public const uint DefaultBackgroundArgb = 0xFF0B1114;

    private static readonly uint[] Ansi16Palette =
    [
        0xFF1A2429, // 0 Black
        0xFFF87171, // 1 Red
        0xFF34D399, // 2 Green
        0xFFFBBF24, // 3 Yellow
        0xFF60A5FA, // 4 Blue
        0xFFC084FC, // 5 Magenta
        0xFF22D3EE, // 6 Cyan
        0xFFE1E9EC, // 7 White
        0xFF64748B, // 8 Bright Black
        0xFFFCA5A5, // 9 Bright Red
        0xFF6EE7B7, // 10 Bright Green
        0xFFFDE68A, // 11 Bright Yellow
        0xFF93C5FD, // 12 Bright Blue
        0xFFD8B4FE, // 13 Bright Magenta
        0xFF67E8F9, // 14 Bright Cyan
        0xFFFFFFFF, // 15 Bright White
    ];

    private enum ParseState
    {
        Ground,
        Escape,
        EscapeIntermediate,
        CsiEntry,
        OscString,
        OscEscape,
    }

    private sealed record SavedCursorState(
        int Row,
        int Col,
        uint Fg,
        uint Bg,
        VtCellFlags Attrs,
        bool AutoWrap);

    private readonly object _sync = new();
    private readonly Decoder _utf8Decoder = Encoding.UTF8.GetDecoder();
    private readonly List<VtCell[]> _scrollback = new();
    private readonly int _maxScrollback;

    private VtCell[][] _mainGrid;
    private VtCell[][] _altGrid;
    private bool _usingAltScreen;

    private int _cols;
    private int _rows;
    private int _cursorRow;
    private int _cursorCol;
    private bool _wrapPending;
    private int _scrollTop;
    private int _scrollBottom;

    private uint _currentFg = DefaultForegroundArgb;
    private uint _currentBg = DefaultBackgroundArgb;
    private VtCellFlags _currentFlags = VtCellFlags.None;

    private SavedCursorState? _savedMainCursor;
    private SavedCursorState? _savedAltCursor;

    private ParseState _state = ParseState.Ground;
    private readonly StringBuilder _csiBuilder = new(64);
    private readonly StringBuilder _oscBuilder = new(128);

    private int _viewScrollOffset; // 0 = live bottom, > 0 = lines scrolled up into scrollback

    public int Cols { get { lock (_sync) return _cols; } }
    public int Rows { get { lock (_sync) return _rows; } }
    public int CursorRow { get { lock (_sync) return _cursorRow; } }
    public int CursorCol { get { lock (_sync) return _cursorCol; } }
    public bool IsAlternateScreen { get { lock (_sync) return _usingAltScreen; } }
    public bool CursorVisible { get; private set; } = true;
    public bool ApplicationCursorKeys { get; private set; }
    public bool AutoWrapMode { get; private set; } = true;
    public bool BracketedPasteMode { get; private set; }
    public string WindowTitle { get; private set; } = string.Empty;
    public int ScrollbackCount { get { lock (_sync) return _scrollback.Count; } }
    public int ViewScrollOffset { get { lock (_sync) return _viewScrollOffset; } }

    public Vt100TerminalBuffer(int cols = 100, int rows = 30, int maxScrollback = 3000)
    {
        _cols = Math.Clamp(cols, 10, 500);
        _rows = Math.Clamp(rows, 4, 300);
        _maxScrollback = Math.Max(100, maxScrollback);
        _scrollTop = 0;
        _scrollBottom = _rows - 1;
        _mainGrid = AllocateGrid(_cols, _rows);
        _altGrid = AllocateGrid(_cols, _rows);
    }

    private VtCell[][] ActiveGrid => _usingAltScreen ? _altGrid : _mainGrid;

    private static VtCell[][] AllocateGrid(int cols, int rows)
    {
        var g = new VtCell[rows][];
        for (int r = 0; r < rows; r++)
            g[r] = AllocateBlankRow(cols);
        return g;
    }

    private static VtCell[] AllocateBlankRow(int cols, uint bg = DefaultBackgroundArgb)
    {
        var row = new VtCell[cols];
        for (int c = 0; c < cols; c++)
            row[c] = VtCell.Blank(DefaultForegroundArgb, bg);
        return row;
    }

    public void ScrollViewport(int deltaLinesUp)
    {
        lock (_sync)
        {
            if (_usingAltScreen)
            {
                _viewScrollOffset = 0;
                return;
            }
            _viewScrollOffset = Math.Clamp(_viewScrollOffset + deltaLinesUp, 0, _scrollback.Count);
        }
    }

    public void ResetScrollViewport()
    {
        lock (_sync) _viewScrollOffset = 0;
    }

    public void Resize(int newCols, int newRows)
    {
        newCols = Math.Clamp(newCols, 10, 500);
        newRows = Math.Clamp(newRows, 4, 300);
        lock (_sync)
        {
            if (newCols == _cols && newRows == _rows) return;
            _mainGrid = ResizeGrid(_mainGrid, _cols, _rows, newCols, newRows);
            _altGrid = ResizeGrid(_altGrid, _cols, _rows, newCols, newRows);
            _cols = newCols;
            _rows = newRows;
            _scrollTop = 0;
            _scrollBottom = _rows - 1;
            _cursorRow = Math.Clamp(_cursorRow, 0, _rows - 1);
            _cursorCol = Math.Clamp(_cursorCol, 0, _cols - 1);
            _wrapPending = false;
        }
    }

    private static VtCell[][] ResizeGrid(VtCell[][] oldGrid, int oldCols, int oldRows, int newCols, int newRows)
    {
        var next = AllocateGrid(newCols, newRows);
        int copyRows = Math.Min(oldRows, newRows);
        int copyCols = Math.Min(oldCols, newCols);
        for (int r = 0; r < copyRows; r++)
        {
            Array.Copy(oldGrid[r], 0, next[r], 0, copyCols);
            if (copyCols < oldCols && (next[r][copyCols - 1].Flags & VtCellFlags.WideLead) != 0)
                next[r][copyCols - 1] = VtCell.Blank();
        }
        return next;
    }

    public void Feed(ReadOnlySpan<byte> utf8Bytes)
    {
        if (utf8Bytes.IsEmpty) return;
        int maxChars = utf8Bytes.Length * 2 + 4;
        char[] charBuf = new char[maxChars];
        int charCount = _utf8Decoder.GetChars(utf8Bytes, charBuf, flush: false);
        FeedChars(charBuf.AsSpan(0, charCount));
    }

    public void FeedText(string text)
    {
        if (!string.IsNullOrEmpty(text))
            FeedChars(text.AsSpan());
    }

    private void FeedChars(ReadOnlySpan<char> chars)
    {
        lock (_sync)
        {
            int i = 0;
            while (i < chars.Length)
            {
                char ch = chars[i];
                int codepoint = ch;
                int step = 1;
                if (char.IsHighSurrogate(ch) && i + 1 < chars.Length && char.IsLowSurrogate(chars[i + 1]))
                {
                    codepoint = char.ConvertToUtf32(ch, chars[i + 1]);
                    step = 2;
                }
                ProcessCodepointLocked(codepoint);
                i += step;
            }
        }
    }

    private void ProcessCodepointLocked(int cp)
    {
        switch (_state)
        {
            case ParseState.Ground:
                ProcessGroundLocked(cp);
                break;

            case ParseState.Escape:
                ProcessEscapeLocked(cp);
                break;

            case ParseState.EscapeIntermediate:
                if (cp is >= 0x30 and <= 0x7E)
                    _state = ParseState.Ground;
                break;

            case ParseState.CsiEntry:
                if (cp == 0x1B)
                {
                    _csiBuilder.Clear();
                    _state = ParseState.Escape;
                }
                else if (cp is >= 0x00 and <= 0x1F)
                {
                    ProcessControlLocked(cp);
                }
                else if (cp is >= 0x40 and <= 0x7E)
                {
                    ExecuteCsiLocked(_csiBuilder.ToString(), (char)cp);
                    _csiBuilder.Clear();
                    _state = ParseState.Ground;
                }
                else if (_csiBuilder.Length < 128)
                {
                    _csiBuilder.Append((char)cp);
                }
                else
                {
                    _csiBuilder.Clear();
                    _state = ParseState.Ground;
                }
                break;

            case ParseState.OscString:
                if (cp == 0x07) // BEL
                {
                    ExecuteOscLocked(_oscBuilder.ToString());
                    _oscBuilder.Clear();
                    _state = ParseState.Ground;
                }
                else if (cp == 0x1B)
                {
                    _state = ParseState.OscEscape;
                }
                else if (_oscBuilder.Length < 512)
                {
                    _oscBuilder.Append(char.ConvertFromUtf32(cp));
                }
                break;

            case ParseState.OscEscape:
                if (cp == '\\')
                {
                    ExecuteOscLocked(_oscBuilder.ToString());
                }
                _oscBuilder.Clear();
                _state = ParseState.Ground;
                if (cp != '\\')
                    ProcessEscapeLocked(cp);
                break;
        }
    }

    private void ProcessGroundLocked(int cp)
    {
        if (cp == 0x1B)
        {
            _state = ParseState.Escape;
            return;
        }
        if (cp < 0x20 || cp == 0x7F)
        {
            ProcessControlLocked(cp);
            return;
        }
        PutGraphicCodepointLocked(cp);
    }

    private void ProcessControlLocked(int cp)
    {
        switch (cp)
        {
            case '\r':
                _cursorCol = 0;
                _wrapPending = false;
                break;
            case '\n':
            case '\v':
            case '\f':
                LineFeedLocked();
                _wrapPending = false;
                break;
            case '\b':
                if (_cursorCol > 0) _cursorCol--;
                _wrapPending = false;
                break;
            case '\t':
                _cursorCol = Math.Min(_cols - 1, ((_cursorCol / 8) + 1) * 8);
                _wrapPending = false;
                break;
        }
    }

    private void ProcessEscapeLocked(int cp)
    {
        switch (cp)
        {
            case '[':
                _csiBuilder.Clear();
                _state = ParseState.CsiEntry;
                break;
            case ']':
                _oscBuilder.Clear();
                _state = ParseState.OscString;
                break;
            case '(':
            case ')':
            case '*':
            case '+':
            case '#':
                _state = ParseState.EscapeIntermediate;
                break;
            case '7':
                SaveCursorLocked();
                _state = ParseState.Ground;
                break;
            case '8':
                RestoreCursorLocked();
                _state = ParseState.Ground;
                break;
            case 'D':
                LineFeedLocked();
                _state = ParseState.Ground;
                break;
            case 'E':
                _cursorCol = 0;
                LineFeedLocked();
                _state = ParseState.Ground;
                break;
            case 'M':
                ReverseIndexLocked();
                _state = ParseState.Ground;
                break;
            case 'c':
                FullResetLocked();
                _state = ParseState.Ground;
                break;
            default:
                _state = ParseState.Ground;
                break;
        }
    }

    private void PutGraphicCodepointLocked(int cp)
    {
        int width = IsEastAsianWide(cp) ? 2 : 1;
        if (width == 2 && _cols < 2) width = 1;

        if (_wrapPending && AutoWrapMode)
        {
            _cursorCol = 0;
            LineFeedLocked();
            _wrapPending = false;
        }
        else if (width == 2 && _cursorCol == _cols - 1)
        {
            ClearDamagedWideCellLocked(_cursorRow, _cursorCol);
            ActiveGrid[_cursorRow][_cursorCol] = VtCell.Blank(_currentFg, _currentBg);
            if (AutoWrapMode)
            {
                _cursorCol = 0;
                LineFeedLocked();
            }
            else
            {
                _cursorCol = Math.Max(0, _cols - 2);
            }
        }

        ClearDamagedWideCellLocked(_cursorRow, _cursorCol);
        if (width == 2 && _cursorCol + 1 < _cols)
            ClearDamagedWideCellLocked(_cursorRow, _cursorCol + 1);

        var flags = _currentFlags | (width == 2 ? VtCellFlags.WideLead : VtCellFlags.None);
        ActiveGrid[_cursorRow][_cursorCol] = new VtCell
        {
            Codepoint = cp,
            ForegroundArgb = _currentFg,
            BackgroundArgb = _currentBg,
            Flags = flags,
        };

        if (width == 2 && _cursorCol + 1 < _cols)
        {
            ActiveGrid[_cursorRow][_cursorCol + 1] = new VtCell
            {
                Codepoint = 0,
                ForegroundArgb = _currentFg,
                BackgroundArgb = _currentBg,
                Flags = _currentFlags | VtCellFlags.WideContinuation,
            };
        }

        if (_cursorCol + width >= _cols)
        {
            _cursorCol = _cols - 1;
            _wrapPending = AutoWrapMode;
        }
        else
        {
            _cursorCol += width;
            _wrapPending = false;
        }
    }

    private void ClearDamagedWideCellLocked(int row, int col)
    {
        var rowArr = ActiveGrid[row];
        var cell = rowArr[col];
        if ((cell.Flags & VtCellFlags.WideContinuation) != 0 && col > 0)
        {
            rowArr[col - 1] = VtCell.Blank(_currentFg, _currentBg);
            rowArr[col] = VtCell.Blank(_currentFg, _currentBg);
        }
        else if ((cell.Flags & VtCellFlags.WideLead) != 0 && col + 1 < _cols)
        {
            rowArr[col] = VtCell.Blank(_currentFg, _currentBg);
            rowArr[col + 1] = VtCell.Blank(_currentFg, _currentBg);
        }
    }

    private void LineFeedLocked()
    {
        if (_cursorRow == _scrollBottom)
        {
            ScrollRegionUpLocked(_scrollTop, _scrollBottom, 1, recordScrollback: !_usingAltScreen && _scrollTop == 0);
        }
        else if (_cursorRow < _rows - 1)
        {
            _cursorRow++;
        }
    }

    private void ReverseIndexLocked()
    {
        if (_cursorRow == _scrollTop)
            ScrollRegionDownLocked(_scrollTop, _scrollBottom, 1);
        else if (_cursorRow > 0)
            _cursorRow--;
    }

    private void ScrollRegionUpLocked(int top, int bottom, int count, bool recordScrollback)
    {
        var grid = ActiveGrid;
        count = Math.Clamp(count, 1, bottom - top + 1);
        for (int n = 0; n < count; n++)
        {
            if (recordScrollback)
            {
                var copy = new VtCell[_cols];
                Array.Copy(grid[top], copy, _cols);
                _scrollback.Add(copy);
                if (_scrollback.Count > _maxScrollback)
                    _scrollback.RemoveAt(0);
            }
            for (int r = top; r < bottom; r++)
                grid[r] = grid[r + 1];
            grid[bottom] = AllocateBlankRow(_cols, _currentBg);
        }
    }

    private void ScrollRegionDownLocked(int top, int bottom, int count)
    {
        var grid = ActiveGrid;
        count = Math.Clamp(count, 1, bottom - top + 1);
        for (int n = 0; n < count; n++)
        {
            for (int r = bottom; r > top; r--)
                grid[r] = grid[r - 1];
            grid[top] = AllocateBlankRow(_cols, _currentBg);
        }
    }

    private void ExecuteCsiLocked(string rawParams, char finalChar)
    {
        bool isPrivate = rawParams.StartsWith('?');
        string clean = isPrivate ? rawParams[1..] : rawParams;
        int[] args = ParseCsiParams(clean);
        int P(int idx, int defVal) => idx < args.Length && args[idx] > 0 ? args[idx] : defVal;

        if (isPrivate)
        {
            if (finalChar is 'h' or 'l')
            {
                bool enable = finalChar == 'h';
                foreach (var mode in args)
                {
                    switch (mode)
                    {
                        case 1:
                            ApplicationCursorKeys = enable;
                            break;
                        case 7:
                            AutoWrapMode = enable;
                            break;
                        case 25:
                            CursorVisible = enable;
                            break;
                        case 47:
                        case 1047:
                            SwitchAlternateScreenLocked(enable, saveRestoreCursor: false);
                            break;
                        case 1049:
                            SwitchAlternateScreenLocked(enable, saveRestoreCursor: true);
                            break;
                        case 2004:
                            BracketedPasteMode = enable;
                            break;
                    }
                }
            }
            return;
        }

        switch (finalChar)
        {
            case 'A': // CUU
                _cursorRow = Math.Max(0, _cursorRow - P(0, 1));
                _wrapPending = false;
                break;
            case 'B': // CUD
                _cursorRow = Math.Min(_rows - 1, _cursorRow + P(0, 1));
                _wrapPending = false;
                break;
            case 'C': // CUF
                _cursorCol = Math.Min(_cols - 1, _cursorCol + P(0, 1));
                _wrapPending = false;
                break;
            case 'D': // CUB
                _cursorCol = Math.Max(0, _cursorCol - P(0, 1));
                _wrapPending = false;
                break;
            case 'E': // CNL
                _cursorRow = Math.Min(_rows - 1, _cursorRow + P(0, 1));
                _cursorCol = 0;
                _wrapPending = false;
                break;
            case 'F': // CPL
                _cursorRow = Math.Max(0, _cursorRow - P(0, 1));
                _cursorCol = 0;
                _wrapPending = false;
                break;
            case 'G': // CHA
            case '`':
                _cursorCol = Math.Clamp(P(0, 1) - 1, 0, _cols - 1);
                _wrapPending = false;
                break;
            case 'H': // CUP
            case 'f': // HVP
                _cursorRow = Math.Clamp(P(0, 1) - 1, 0, _rows - 1);
                _cursorCol = Math.Clamp(P(1, 1) - 1, 0, _cols - 1);
                _wrapPending = false;
                break;
            case 'd': // VPA
                _cursorRow = Math.Clamp(P(0, 1) - 1, 0, _rows - 1);
                _wrapPending = false;
                break;
            case 'J': // ED
                EraseInDisplayLocked(args.Length > 0 ? args[0] : 0);
                break;
            case 'K': // EL
                EraseInLineLocked(args.Length > 0 ? args[0] : 0);
                break;
            case 'L': // IL
                if (_cursorRow >= _scrollTop && _cursorRow <= _scrollBottom)
                    ScrollRegionDownLocked(_cursorRow, _scrollBottom, P(0, 1));
                break;
            case 'M': // DL
                if (_cursorRow >= _scrollTop && _cursorRow <= _scrollBottom)
                    ScrollRegionUpLocked(_cursorRow, _scrollBottom, P(0, 1), recordScrollback: false);
                break;
            case '@': // ICH
            {
                int n = Math.Min(P(0, 1), _cols - _cursorCol);
                var row = ActiveGrid[_cursorRow];
                for (int c = _cols - 1; c >= _cursorCol + n; c--)
                    row[c] = row[c - n];
                for (int c = _cursorCol; c < _cursorCol + n; c++)
                    row[c] = VtCell.Blank(_currentFg, _currentBg);
                break;
            }
            case 'P': // DCH
            {
                int n = Math.Min(P(0, 1), _cols - _cursorCol);
                var row = ActiveGrid[_cursorRow];
                for (int c = _cursorCol; c < _cols - n; c++)
                    row[c] = row[c + n];
                for (int c = _cols - n; c < _cols; c++)
                    row[c] = VtCell.Blank(_currentFg, _currentBg);
                break;
            }
            case 'X': // ECH
            {
                int end = Math.Min(_cols, _cursorCol + P(0, 1));
                var row = ActiveGrid[_cursorRow];
                for (int c = _cursorCol; c < end; c++)
                    row[c] = VtCell.Blank(_currentFg, _currentBg);
                break;
            }
            case 'S': // SU
                ScrollRegionUpLocked(_scrollTop, _scrollBottom, P(0, 1), recordScrollback: false);
                break;
            case 'T': // SD
                ScrollRegionDownLocked(_scrollTop, _scrollBottom, P(0, 1));
                break;
            case 'r': // DECSTBM
            {
                int top = Math.Clamp(P(0, 1) - 1, 0, _rows - 1);
                int bottom = Math.Clamp(P(1, _rows) - 1, 0, _rows - 1);
                if (top < bottom)
                {
                    _scrollTop = top;
                    _scrollBottom = bottom;
                }
                else
                {
                    _scrollTop = 0;
                    _scrollBottom = _rows - 1;
                }
                _cursorRow = 0;
                _cursorCol = 0;
                _wrapPending = false;
                break;
            }
            case 's':
                SaveCursorLocked();
                break;
            case 'u':
                RestoreCursorLocked();
                break;
            case 'm':
                ApplySgrLocked(args);
                break;
        }
    }

    private void SwitchAlternateScreenLocked(bool enable, bool saveRestoreCursor)
    {
        if (enable == _usingAltScreen) return;
        if (enable)
        {
            if (saveRestoreCursor) SaveCursorLocked();
            _altGrid = AllocateGrid(_cols, _rows);
            _usingAltScreen = true;
            _cursorRow = 0;
            _cursorCol = 0;
            _scrollTop = 0;
            _scrollBottom = _rows - 1;
            _wrapPending = false;
            _viewScrollOffset = 0;
        }
        else
        {
            _usingAltScreen = false;
            _scrollTop = 0;
            _scrollBottom = _rows - 1;
            _wrapPending = false;
            if (saveRestoreCursor) RestoreCursorLocked();
        }
    }

    private void SaveCursorLocked()
    {
        var saved = new SavedCursorState(_cursorRow, _cursorCol, _currentFg, _currentBg, _currentFlags, AutoWrapMode);
        if (_usingAltScreen) _savedAltCursor = saved;
        else _savedMainCursor = saved;
    }

    private void RestoreCursorLocked()
    {
        var saved = _usingAltScreen ? _savedAltCursor : _savedMainCursor;
        if (saved == null) return;
        _cursorRow = Math.Clamp(saved.Row, 0, _rows - 1);
        _cursorCol = Math.Clamp(saved.Col, 0, _cols - 1);
        _currentFg = saved.Fg;
        _currentBg = saved.Bg;
        _currentFlags = saved.Attrs;
        AutoWrapMode = saved.AutoWrap;
        _wrapPending = false;
    }

    private void FullResetLocked()
    {
        _usingAltScreen = false;
        _mainGrid = AllocateGrid(_cols, _rows);
        _altGrid = AllocateGrid(_cols, _rows);
        _scrollback.Clear();
        _cursorRow = 0;
        _cursorCol = 0;
        _scrollTop = 0;
        _scrollBottom = _rows - 1;
        _currentFg = DefaultForegroundArgb;
        _currentBg = DefaultBackgroundArgb;
        _currentFlags = VtCellFlags.None;
        _wrapPending = false;
        _viewScrollOffset = 0;
        CursorVisible = true;
        ApplicationCursorKeys = false;
        AutoWrapMode = true;
        BracketedPasteMode = false;
    }

    private void EraseInDisplayLocked(int mode)
    {
        var grid = ActiveGrid;
        switch (mode)
        {
            case 0: // Cursor to end
                EraseInLineLocked(0);
                for (int r = _cursorRow + 1; r < _rows; r++)
                    grid[r] = AllocateBlankRow(_cols, _currentBg);
                break;
            case 1: // Start to cursor
                for (int r = 0; r < _cursorRow; r++)
                    grid[r] = AllocateBlankRow(_cols, _currentBg);
                EraseInLineLocked(1);
                break;
            case 2: // Entire display
                for (int r = 0; r < _rows; r++)
                    grid[r] = AllocateBlankRow(_cols, _currentBg);
                break;
            case 3: // Display + scrollback
                for (int r = 0; r < _rows; r++)
                    grid[r] = AllocateBlankRow(_cols, _currentBg);
                _scrollback.Clear();
                _viewScrollOffset = 0;
                break;
        }
    }

    private void EraseInLineLocked(int mode)
    {
        var row = ActiveGrid[_cursorRow];
        int start = mode == 0 ? _cursorCol : 0;
        int end = mode == 1 ? _cursorCol + 1 : _cols;
        for (int c = Math.Max(0, start); c < Math.Min(_cols, end); c++)
            row[c] = VtCell.Blank(_currentFg, _currentBg);
    }

    private void ApplySgrLocked(int[] args)
    {
        if (args.Length == 0)
        {
            ResetSgrLocked();
            return;
        }

        int i = 0;
        while (i < args.Length)
        {
            int code = args[i];
            switch (code)
            {
                case 0:
                    ResetSgrLocked();
                    break;
                case 1:
                    _currentFlags |= VtCellFlags.Bold;
                    break;
                case 2:
                    _currentFlags |= VtCellFlags.Dim;
                    break;
                case 3:
                    _currentFlags |= VtCellFlags.Italic;
                    break;
                case 4:
                    _currentFlags |= VtCellFlags.Underline;
                    break;
                case 7:
                    _currentFlags |= VtCellFlags.Inverse;
                    break;
                case 22:
                    _currentFlags &= ~(VtCellFlags.Bold | VtCellFlags.Dim);
                    break;
                case 23:
                    _currentFlags &= ~VtCellFlags.Italic;
                    break;
                case 24:
                    _currentFlags &= ~VtCellFlags.Underline;
                    break;
                case 27:
                    _currentFlags &= ~VtCellFlags.Inverse;
                    break;
                case >= 30 and <= 37:
                    _currentFg = Ansi16Palette[code - 30];
                    break;
                case 39:
                    _currentFg = DefaultForegroundArgb;
                    break;
                case >= 40 and <= 47:
                    _currentBg = Ansi16Palette[code - 40];
                    break;
                case 49:
                    _currentBg = DefaultBackgroundArgb;
                    break;
                case >= 90 and <= 97:
                    _currentFg = Ansi16Palette[8 + (code - 90)];
                    break;
                case >= 100 and <= 107:
                    _currentBg = Ansi16Palette[8 + (code - 100)];
                    break;
                case 38:
                case 48:
                {
                    bool isFg = code == 38;
                    if (i + 2 < args.Length && args[i + 1] == 5)
                    {
                        uint col = Color256ToArgb(args[i + 2]);
                        if (isFg) _currentFg = col; else _currentBg = col;
                        i += 2;
                    }
                    else if (i + 4 < args.Length && args[i + 1] == 2)
                    {
                        int r = Math.Clamp(args[i + 2], 0, 255);
                        int g = Math.Clamp(args[i + 3], 0, 255);
                        int b = Math.Clamp(args[i + 4], 0, 255);
                        uint col = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
                        if (isFg) _currentFg = col; else _currentBg = col;
                        i += 4;
                    }
                    break;
                }
            }
            i++;
        }
    }

    private void ResetSgrLocked()
    {
        _currentFg = DefaultForegroundArgb;
        _currentBg = DefaultBackgroundArgb;
        _currentFlags = VtCellFlags.None;
    }

    public static uint Color256ToArgb(int index)
    {
        index = Math.Clamp(index, 0, 255);
        if (index < 16) return Ansi16Palette[index];
        if (index < 232)
        {
            int idx = index - 16;
            int r = idx / 36;
            int g = (idx % 36) / 6;
            int b = idx % 6;
            static uint Level(int v) => v == 0 ? 0u : (uint)(55 + v * 40);
            return 0xFF000000u | (Level(r) << 16) | (Level(g) << 8) | Level(b);
        }
        uint gray = (uint)(8 + (index - 232) * 10);
        return 0xFF000000u | (gray << 16) | (gray << 8) | gray;
    }

    private void ExecuteOscLocked(string osc)
    {
        int semi = osc.IndexOf(';');
        if (semi <= 0) return;
        string code = osc[..semi];
        if (code is "0" or "2")
        {
            WindowTitle = osc[(semi + 1)..].Trim();
        }
    }

    private static int[] ParseCsiParams(string text)
    {
        if (string.IsNullOrEmpty(text)) return Array.Empty<int>();
        var parts = text.Split([';', ':']);
        var res = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            var s = parts[i];
            if (int.TryParse(s, out var val) && val >= 0)
                res[i] = val;
            else
                res[i] = 0;
        }
        return res;
    }

    public static bool IsEastAsianWide(int cp) =>
        cp is (>= 0x1100 and <= 0x115F)
            or (>= 0x2E80 and <= 0x303E)
            or (>= 0x3041 and <= 0x33FF)
            or (>= 0x3400 and <= 0x4DBF)
            or (>= 0x4E00 and <= 0x9FFF)
            or (>= 0xA960 and <= 0xA97C)
            or (>= 0xAC00 and <= 0xD7A3)
            or (>= 0xF900 and <= 0xFAFF)
            or (>= 0xFE10 and <= 0xFE19)
            or (>= 0xFE30 and <= 0xFE6B)
            or (>= 0xFF01 and <= 0xFF60)
            or (>= 0xFFE0 and <= 0xFFE6)
            or (>= 0x1F300 and <= 0x1FAFF)
            or (>= 0x20000 and <= 0x3FFFD);

    /// <summary>
    /// Copies the currently visible viewport rows (respecting ViewScrollOffset into scrollback)
    /// into a caller-owned snapshot for lock-free Skia rendering.
    /// </summary>
    public (VtCell[][] Rows, int CursorRow, int CursorCol, bool ShowCursor) SnapshotViewport()
    {
        lock (_sync)
        {
            var outGrid = new VtCell[_rows][];
            var active = ActiveGrid;
            int sbCount = _scrollback.Count;
            int offset = _usingAltScreen ? 0 : Math.Clamp(_viewScrollOffset, 0, sbCount);

            for (int r = 0; r < _rows; r++)
            {
                var destRow = new VtCell[_cols];
                int virtualIndex = (sbCount - offset) + r;
                if (virtualIndex < sbCount)
                {
                    var sbRow = _scrollback[virtualIndex];
                    int copyLen = Math.Min(_cols, sbRow.Length);
                    Array.Copy(sbRow, destRow, copyLen);
                    for (int c = copyLen; c < _cols; c++)
                        destRow[c] = VtCell.Blank();
                }
                else
                {
                    int activeIdx = virtualIndex - sbCount;
                    if (activeIdx >= 0 && activeIdx < _rows)
                        Array.Copy(active[activeIdx], destRow, _cols);
                    else
                        destRow = AllocateBlankRow(_cols);
                }
                outGrid[r] = destRow;
            }

            bool showCursor = CursorVisible && offset == 0;
            return (outGrid, _cursorRow, _cursorCol, showCursor);
        }
    }

    public string GetVisibleText()
    {
        var (grid, _, _, _) = SnapshotViewport();
        var sb = new StringBuilder();
        for (int r = 0; r < grid.Length; r++)
        {
            if (r > 0) sb.Append('\n');
            AppendRowText(sb, grid[r], 0, grid[r].Length - 1, trimTrailingSpaces: true);
        }
        return sb.ToString();
    }

    public string GetAllText()
    {
        lock (_sync)
        {
            var sb = new StringBuilder();
            if (!_usingAltScreen)
            {
                foreach (var row in _scrollback)
                {
                    AppendRowText(sb, row, 0, row.Length - 1, trimTrailingSpaces: true);
                    sb.Append('\n');
                }
            }
            var active = ActiveGrid;
            for (int r = 0; r < _rows; r++)
            {
                if (r > 0) sb.Append('\n');
                AppendRowText(sb, active[r], 0, _cols - 1, trimTrailingSpaces: true);
            }
            return sb.ToString();
        }
    }

    public string GetSelectedText(int startRow, int startCol, int endRow, int endCol)
    {
        var (grid, _, _, _) = SnapshotViewport();
        if (startRow > endRow || (startRow == endRow && startCol > endCol))
            (startRow, startCol, endRow, endCol) = (endRow, endCol, startRow, startCol);

        startRow = Math.Clamp(startRow, 0, grid.Length - 1);
        endRow = Math.Clamp(endRow, 0, grid.Length - 1);

        var sb = new StringBuilder();
        for (int r = startRow; r <= endRow; r++)
        {
            int c0 = r == startRow ? Math.Clamp(startCol, 0, grid[r].Length - 1) : 0;
            int c1 = r == endRow ? Math.Clamp(endCol, 0, grid[r].Length - 1) : grid[r].Length - 1;
            if (r > startRow) sb.Append('\n');
            AppendRowText(sb, grid[r], c0, c1, trimTrailingSpaces: r < endRow);
        }
        return sb.ToString();
    }

    public byte[] EncodePasteBytes(string text)
    {
        if (string.IsNullOrEmpty(text)) return Array.Empty<byte>();
        var clean = text.Replace("\r\n", "\r").Replace('\n', '\r');
        if (BracketedPasteMode)
            clean = "\x1b[200~" + clean + "\x1b[201~";
        return Encoding.UTF8.GetBytes(clean);
    }

    private static void AppendRowText(StringBuilder sb, VtCell[] row, int c0, int c1, bool trimTrailingSpaces)
    {
        int startLen = sb.Length;
        for (int c = c0; c <= c1 && c < row.Length; c++)
        {
            var cell = row[c];
            if ((cell.Flags & VtCellFlags.WideContinuation) != 0) continue;
            int cp = cell.Codepoint == 0 ? ' ' : cell.Codepoint;
            sb.Append(char.ConvertFromUtf32(cp));
        }
        if (trimTrailingSpaces)
        {
            while (sb.Length > startLen && sb[^1] == ' ')
                sb.Length--;
        }
    }
}
