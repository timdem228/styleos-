using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace StyleOS
{
    /// <summary>
    /// Shared buffer, undo history and screen handling for the full screen editors (nano and
    /// the bug reporter). All cursor moves go through ConsoleHost, so a small window can no
    /// longer throw in the middle of typing.
    /// </summary>
    public class EditorCore
    {
        public List<string> Lines = new List<string> { "" };
        public int Cx, Cy, Offset, ColOffset;
        public string Message = "";
        public bool Modified;
        public string Clipboard = "";

        /// <summary>Which language to colour. Highlighting is skipped for very large files.</summary>
        public Language Language = Language.None;
        private const int HighlightLineLimit = 20000;

        public int ViewHeight => Math.Max(1, ConsoleHost.Height - 4);
        public int ViewWidth => Math.Max(10, ConsoleHost.Width - 1);
        public int CurrentIndex => Math.Min(Offset + Cy, Math.Max(0, Lines.Count - 1));
        public string CurrentLine => Lines[CurrentIndex];

        public void Load(IEnumerable<string> lines)
        {
            Lines = new List<string>(lines);
            if (Lines.Count == 0) Lines.Add("");
            _undo.Clear();
            _redo.Clear();
            _lastKind = null;
            _dirtyFrom = 0;
        }

        public string Text => string.Join("\n", Lines);

        // ==================================================================================
        // Undo / redo
        // ==================================================================================

        private class Snapshot
        {
            public List<string> Lines;
            public int Cx, Cy, Offset, ColOffset;
        }

        private readonly List<Snapshot> _undo = new List<Snapshot>();
        private readonly List<Snapshot> _redo = new List<Snapshot>();
        private string _lastKind;
        private int _lastEditLine = -1;
        private bool _lastWasSpace;
        private bool _inGroup;

        private int UndoLimit => Lines.Count > 5000 ? 30 : 300;

        private Snapshot Capture() => new Snapshot
        {
            Lines = new List<string>(Lines),
            Cx = Cx, Cy = Cy, Offset = Offset, ColOffset = ColOffset
        };

        /// <summary>
        /// Call BEFORE changing the text. Typing a word is one undo step, not one per letter:
        /// consecutive typing (or consecutive backspaces) on the same line joins up until a
        /// space, a line change or a different kind of edit starts a new step.
        /// </summary>
        private void Remember(string kind, char typed = '\0')
        {
            if (_inGroup) return;

            bool joins = (kind == "type" || kind == "back")
                         && _lastKind == kind
                         && _lastEditLine == CurrentIndex
                         && !(kind == "type" && (_lastWasSpace || char.IsWhiteSpace(typed)));

            _lastKind = kind;
            _lastEditLine = CurrentIndex;
            _lastWasSpace = kind == "type" && char.IsWhiteSpace(typed);

            if (joins) return;

            _undo.Add(Capture());
            if (_undo.Count > UndoLimit) _undo.RemoveAt(0);
            _redo.Clear();
        }

        /// <summary>Several edits (a whole find-and-replace) that undo as one.</summary>
        public void BeginGroup(string kind)
        {
            Remember(kind);
            _inGroup = true;
            _lastKind = null;
        }

        public void EndGroup() => _inGroup = false;

        private void Restore(Snapshot s)
        {
            Lines = new List<string>(s.Lines);
            Cx = s.Cx; Cy = s.Cy; Offset = s.Offset; ColOffset = s.ColOffset;
            if (Offset > Lines.Count - 1) Offset = Math.Max(0, Lines.Count - 1);
            if (Offset + Cy > Lines.Count - 1) Cy = Math.Max(0, Lines.Count - 1 - Offset);
            Cx = Math.Min(Cx, CurrentLine.Length);
            SyncColumnOffset();
            _lastKind = null;
            _dirtyFrom = 0;
            // After an undo the text may or may not match the file on disk; claiming "saved"
            // would risk losing work, so it always counts as modified.
            Modified = true;
        }

        public void Undo()
        {
            if (_undo.Count == 0) { Message = "  [ Nothing to undo ]"; return; }
            _redo.Add(Capture());
            Restore(_undo[_undo.Count - 1]);
            _undo.RemoveAt(_undo.Count - 1);
            Message = $"  [ Undone - {_undo.Count} more step(s) back ]";
        }

        public void Redo()
        {
            if (_redo.Count == 0) { Message = "  [ Nothing to redo ]"; return; }
            _undo.Add(Capture());
            Restore(_redo[_redo.Count - 1]);
            _redo.RemoveAt(_redo.Count - 1);
            Message = $"  [ Redone - {_redo.Count} more step(s) forward ]";
        }

        // ==================================================================================
        // Highlight state cache
        // ==================================================================================

        // _states[i] = what line i starts inside of (block comment, triple quote ...).
        private readonly List<LineState> _states = new List<LineState> { LineState.Normal };
        private int _dirtyFrom = int.MaxValue;

        private void Touch(int line)
        {
            Modified = true;
            if (line < _dirtyFrom) _dirtyFrom = Math.Max(0, line);
        }

        private LineState StartState(int line)
        {
            if (_dirtyFrom != int.MaxValue)
            {
                int keep = Math.Min(_dirtyFrom + 1, _states.Count);
                if (_states.Count > keep) _states.RemoveRange(keep, _states.Count - keep);
                _dirtyFrom = int.MaxValue;
            }

            while (_states.Count <= line && _states.Count <= Lines.Count)
            {
                var state = _states[_states.Count - 1];
                SyntaxHighlighter.Scan(Language, Lines[_states.Count - 1], ref state);
                _states.Add(state);
            }
            return line < _states.Count ? _states[line] : LineState.Normal;
        }

        private static bool LightBackground()
        {
            var bg = Kernel.Config.DefaultBgColor;
            return bg == ConsoleColor.White || bg == ConsoleColor.Gray || bg == ConsoleColor.Yellow
                || bg == ConsoleColor.Cyan || bg == ConsoleColor.Green;
        }

        private static ConsoleColor ColorFor(TokenKind kind)
        {
            bool light = LightBackground();
            ConsoleColor color;
            switch (kind)
            {
                case TokenKind.Keyword: color = light ? ConsoleColor.DarkBlue : ConsoleColor.Cyan; break;
                case TokenKind.String: color = light ? ConsoleColor.DarkRed : ConsoleColor.Yellow; break;
                case TokenKind.Comment: color = ConsoleColor.DarkGreen; break;
                case TokenKind.Number: color = light ? ConsoleColor.DarkMagenta : ConsoleColor.Magenta; break;
                case TokenKind.Key: color = light ? ConsoleColor.DarkCyan : ConsoleColor.Green; break;
                default: return Kernel.Config.DefaultTextColor;
            }
            // never draw text in the background colour
            return color == Kernel.Config.DefaultBgColor ? Kernel.Config.DefaultTextColor : color;
        }

        // ==================================================================================
        // Drawing
        // ==================================================================================

        public void Draw(string leftTitle, string rightTitle, ConsoleColor barBg, ConsoleColor barFg, string[] help)
        {
            ConsoleHost.SetCursorVisible(false);

            Console.BackgroundColor = barBg;
            Console.ForegroundColor = barFg;
            string header = "  " + leftTitle;
            header = header.PadRight(Math.Max(0, ConsoleHost.Width / 2 - header.Length / 2)) + rightTitle;
            ConsoleHost.WriteAt(0, 0, ConsoleHost.FullLine(header));
            Console.ResetColor();
            ConfigureTextColors();

            bool highlight = Language != Language.None && Lines.Count <= HighlightLineLimit;
            LineState state = highlight ? StartState(Offset) : LineState.Normal;

            for (int i = 0; i < ViewHeight; i++)
            {
                int index = Offset + i;
                string raw = index < Lines.Count ? Lines[index] : "";
                List<Span> spans = null;
                if (highlight && index < Lines.Count) spans = SyntaxHighlighter.Scan(Language, raw, ref state);
                RenderRow(i + 1, raw, spans);
            }

            Console.BackgroundColor = barBg;
            Console.ForegroundColor = barFg;
            ConsoleHost.WriteAt(0, ConsoleHost.Height - 3, ConsoleHost.FullLine(
                string.IsNullOrEmpty(Message)
                    ? $"  line {CurrentIndex + 1}/{Lines.Count}  col {Cx + 1}{(Modified ? "   [ Modified ]" : "")}"
                    : Message));
            Message = "";

            for (int i = 0; i < help.Length && i < 2; i++)
                ConsoleHost.WriteAt(0, ConsoleHost.Height - 2 + i, ConsoleHost.FullLine(help[i]));

            Console.ResetColor();
            ConfigureTextColors();

            ConsoleHost.SetCursor(Math.Max(0, Cx - ColOffset), Math.Min(Cy + 1, ConsoleHost.Height - 4));
            ConsoleHost.SetCursorVisible(true);
        }

        /// <summary>One screen row: the visible slice of the line, coloured by its spans, padded
        /// with spaces to the right edge (stopping a column short so the row never wraps).</summary>
        private void RenderRow(int row, string raw, List<Span> spans)
        {
            int width = ViewWidth;
            raw = raw.Replace('\t', ' ');   // a tab is one column here, so the cursor stays aligned
            int from = Math.Min(ColOffset, raw.Length);
            int visible = Math.Min(width, raw.Length - from);

            ConsoleHost.SetCursor(0, row);
            ConfigureTextColors();

            if (visible > 0)
            {
                if (spans == null || spans.Count == 0)
                {
                    Console.Write(raw.Substring(from, visible));
                }
                else
                {
                    int pos = from;
                    int end = from + visible;
                    foreach (var span in spans)
                    {
                        if (span.End <= pos) continue;
                        if (span.Start >= end) break;

                        if (span.Start > pos)
                        {
                            Console.Write(raw.Substring(pos, span.Start - pos));
                            pos = span.Start;
                        }

                        int segmentEnd = Math.Min(span.End, end);
                        Console.ForegroundColor = ColorFor(span.Kind);
                        Console.Write(raw.Substring(pos, segmentEnd - pos));
                        Console.ForegroundColor = Kernel.Config.DefaultTextColor;
                        pos = segmentEnd;
                    }
                    if (pos < end) Console.Write(raw.Substring(pos, end - pos));
                }
            }

            int padding = width - Math.Max(visible, 0);
            if (padding > 0) Console.Write(new string(' ', padding));
        }

        private static void ConfigureTextColors()
        {
            try
            {
                Console.ForegroundColor = Kernel.Config.DefaultTextColor;
                Console.BackgroundColor = Kernel.Config.DefaultBgColor;
            }
            catch { }
        }

        // ==================================================================================
        // Keys
        // ==================================================================================

        private static string LeadingWhitespace(string text)
        {
            int i = 0;
            while (i < text.Length && (text[i] == ' ' || text[i] == '\t')) i++;
            return text.Substring(0, i);
        }

        public void ProcessKey(ConsoleKeyInfo key)
        {
            switch (key.Key)
            {
                case ConsoleKey.UpArrow:
                    if (Cy > 0) Cy--;
                    else if (Offset > 0) Offset--;
                    ClampColumn();
                    break;

                case ConsoleKey.DownArrow:
                    if (Offset + Cy < Lines.Count - 1)
                    {
                        if (Cy < ViewHeight - 1) Cy++;
                        else Offset++;
                    }
                    ClampColumn();
                    break;

                case ConsoleKey.LeftArrow:
                    if (Cx > 0) Cx--;
                    else if (CurrentIndex > 0)
                    {
                        MoveUpOneLine();
                        Cx = CurrentLine.Length;
                    }
                    SyncColumnOffset();
                    break;

                case ConsoleKey.RightArrow:
                    if (Cx < CurrentLine.Length) Cx++;
                    else if (CurrentIndex < Lines.Count - 1)
                    {
                        MoveDownOneLine();
                        Cx = 0;
                    }
                    SyncColumnOffset();
                    break;

                case ConsoleKey.Home:
                    Cx = 0; ColOffset = 0; break;

                case ConsoleKey.End:
                    Cx = CurrentLine.Length; SyncColumnOffset(); break;

                case ConsoleKey.PageUp:
                    Offset = Math.Max(0, Offset - ViewHeight);
                    ClampColumn();
                    break;

                case ConsoleKey.PageDown:
                    Offset = Math.Min(Math.Max(0, Lines.Count - 1), Offset + ViewHeight);
                    if (Offset + Cy >= Lines.Count) Cy = Math.Max(0, Lines.Count - Offset - 1);
                    ClampColumn();
                    break;

                case ConsoleKey.Enter:
                    {
                        Remember("enter");
                        int index = CurrentIndex;
                        string line = Lines[index];
                        Cx = Math.Min(Cx, line.Length);

                        string before = line.Substring(0, Cx);
                        string rest = line.Substring(Cx);

                        // Auto-indent: keep the indentation of the line you were on, and go one
                        // level deeper after a line that opens a block.
                        string indent = LeadingWhitespace(before);
                        string trimmed = before.TrimEnd();
                        bool opensBlock =
                            (Language == Language.Python && trimmed.EndsWith(":")) ||
                            ((Language == Language.CSharp || Language == Language.Json) && (trimmed.EndsWith("{") || trimmed.EndsWith("[")));
                        if (opensBlock) indent += "    ";

                        Lines[index] = before;
                        Lines.Insert(index + 1, indent + rest);

                        Cx = indent.Length;
                        ColOffset = 0;
                        SyncColumnOffset();
                        if (Cy < ViewHeight - 1) Cy++; else Offset++;
                        Touch(index);
                        break;
                    }

                case ConsoleKey.Backspace:
                    {
                        int index = CurrentIndex;
                        if (Cx == 0 && index == 0) break;
                        Remember("back");

                        if (Cx > 0)
                        {
                            Lines[index] = Lines[index].Remove(Cx - 1, 1);
                            Cx--;
                            Touch(index);
                        }
                        else
                        {
                            int previousLength = Lines[index - 1].Length;
                            Lines[index - 1] += Lines[index];
                            Lines.RemoveAt(index);
                            MoveUpOneLine();
                            Cx = previousLength;
                            Touch(index - 1);
                        }
                        SyncColumnOffset();
                        break;
                    }

                case ConsoleKey.Delete:
                    {
                        int index = CurrentIndex;
                        if (Cx < Lines[index].Length)
                        {
                            Remember("delete");
                            Lines[index] = Lines[index].Remove(Cx, 1);
                            Touch(index);
                        }
                        else if (index < Lines.Count - 1)
                        {
                            Remember("delete");
                            Lines[index] += Lines[index + 1];
                            Lines.RemoveAt(index + 1);
                            Touch(index);
                        }
                        break;
                    }

                case ConsoleKey.Tab:
                    Remember("tab");
                    InsertText("    ");
                    break;

                default:
                    if (!char.IsControl(key.KeyChar))
                    {
                        Remember("type", key.KeyChar);
                        InsertText(key.KeyChar.ToString());
                    }
                    break;
            }
        }

        private void InsertText(string text)
        {
            int index = CurrentIndex;
            Cx = Math.Min(Cx, Lines[index].Length);
            Lines[index] = Lines[index].Insert(Cx, text);
            Cx += text.Length;
            Touch(index);
            SyncColumnOffset();
        }

        private void MoveUpOneLine()
        {
            if (Cy > 0) Cy--;
            else if (Offset > 0) Offset--;
        }

        private void MoveDownOneLine()
        {
            if (Cy < ViewHeight - 1) Cy++;
            else Offset++;
        }

        private void ClampColumn()
        {
            Cx = Math.Min(Cx, CurrentLine.Length);
            SyncColumnOffset();
        }

        private void SyncColumnOffset()
        {
            if (Cx < ColOffset) ColOffset = Cx;
            else if (Cx >= ColOffset + ViewWidth) ColOffset = Cx - ViewWidth + 1;
            if (ColOffset < 0) ColOffset = 0;
        }

        public void CutLine()
        {
            Remember("cut");
            int index = CurrentIndex;
            Clipboard = Lines[index];
            Lines.RemoveAt(index);
            if (Lines.Count == 0) Lines.Add("");
            if (Offset + Cy >= Lines.Count)
            {
                if (Cy > 0) Cy--;
                else if (Offset > 0) Offset--;
            }
            Cx = 0;
            ColOffset = 0;
            Touch(Math.Min(index, Lines.Count - 1));
        }

        public void PasteLine()
        {
            Remember("paste");
            int index = CurrentIndex;
            Lines.Insert(index, Clipboard ?? "");
            MoveDownOneLine();
            Touch(index);
        }

        public string Prompt(string label, ConsoleColor barBg, ConsoleColor barFg)
        {
            Console.BackgroundColor = barBg;
            Console.ForegroundColor = barFg;
            ConsoleHost.WriteAt(0, ConsoleHost.Height - 3, ConsoleHost.FullLine(label));

            var input = new StringBuilder();
            while (true)
            {
                ConsoleHost.SetCursor(Math.Min(label.Length + input.Length, ConsoleHost.Width - 2), ConsoleHost.Height - 3);
                ConsoleHost.SetCursorVisible(true);

                var key = Console.ReadKey(true);

                if (key.Key == ConsoleKey.Enter) break;
                if (key.Key == ConsoleKey.Escape) { Console.ResetColor(); return null; }

                if (key.Key == ConsoleKey.Backspace)
                {
                    if (input.Length > 0)
                    {
                        input.Remove(input.Length - 1, 1);
                        ConsoleHost.WriteAt(0, ConsoleHost.Height - 3, ConsoleHost.FullLine(label + input));
                    }
                    continue;
                }

                if (char.IsControl(key.KeyChar)) continue;

                input.Append(key.KeyChar);
                ConsoleHost.WriteAt(0, ConsoleHost.Height - 3, ConsoleHost.FullLine(label + input));
            }

            Console.ResetColor();
            return input.ToString();
        }

        // ==================================================================================
        // Searching and replacing
        // ==================================================================================

        /// <summary>
        /// Finds the next match (ignoring case) that starts at or after (startLine, startCol)
        /// and before (endLine, endCol) - the end column only limits the last line.
        /// </summary>
        public bool FindFrom(string term, int startLine, int startCol, int endLine, int endCol, out int foundLine, out int foundCol)
        {
            foundLine = foundCol = -1;
            if (string.IsNullOrEmpty(term)) return false;

            for (int line = Math.Max(0, startLine); line <= endLine && line < Lines.Count; line++)
            {
                int from = line == startLine ? Math.Min(startCol, Lines[line].Length) : 0;
                int at = Lines[line].IndexOf(term, from, StringComparison.OrdinalIgnoreCase);
                if (at < 0) continue;
                if (line == endLine && at >= endCol) continue;

                foundLine = line;
                foundCol = at;
                return true;
            }
            return false;
        }

        /// <summary>Puts the cursor on a position and scrolls it into view.</summary>
        public void MoveTo(int line, int col)
        {
            GoTo(line);
            Cx = Math.Max(0, Math.Min(col, CurrentLine.Length));
            SyncColumnOffset();
        }

        /// <summary>Search forward from the cursor, wrapping round to the top once.</summary>
        public void Search(string term)
        {
            if (string.IsNullOrEmpty(term)) { Message = "  [ Empty search ]"; return; }

            int line = CurrentIndex;
            int col = Math.Min(Cx + 1, Lines[line].Length);

            if (FindFrom(term, line, col, Lines.Count - 1, int.MaxValue, out int fl, out int fc))
            {
                MoveTo(fl, fc);
                Message = $"  [ Found on line {fl + 1} ]";
            }
            else if (FindFrom(term, 0, 0, line, Cx, out fl, out fc))
            {
                MoveTo(fl, fc);
                Message = $"  [ Found on line {fl + 1} - searched from the top ]";
            }
            else if (CurrentLine.IndexOf(term, Cx, StringComparison.OrdinalIgnoreCase) == Cx)
            {
                Message = "  [ That is the only match ]";
            }
            else
            {
                Message = $"  [ '{term}' not found ]";
            }
        }

        /// <summary>Replaces one match in place. The caller groups many of these into one undo
        /// step with BeginGroup / EndGroup.</summary>
        public void ReplaceAt(int line, int col, int length, string replacement)
        {
            string text = Lines[line];
            Lines[line] = text.Substring(0, col) + replacement + text.Substring(col + length);
            Touch(line);
        }

        public void GoTo(int lineIndex)
        {
            lineIndex = Math.Max(0, Math.Min(lineIndex, Lines.Count - 1));

            if (lineIndex < Offset || lineIndex >= Offset + ViewHeight)
            {
                Offset = Math.Max(0, lineIndex - ViewHeight / 2);
                Cy = lineIndex - Offset;
            }
            else Cy = lineIndex - Offset;

            Cx = 0;
            ColOffset = 0;
        }
    }
}
