using System;
using System.Collections.Generic;
using System.IO;

namespace StyleOS
{
    public static class NanoEditor
    {
        private static readonly string[] Help =
        {
            "^S Save   ^X Exit   ^W Find   ^R Replace   ^G Go To Line",
            "^K Cut    ^U Paste  ^Z/Alt+U Undo   ^Y/Alt+E Redo   Tab Indent"
        };

        public static void Run(List<string> args)
        {
            var operands = Io.Operands(args);
            if (operands.Count == 0) { Io.Error("nano", "missing filename"); return; }

            string filePath = PathUtil.Resolve(operands[0]);
            var editor = new EditorCore();

            if (File.Exists(filePath))
            {
                try { editor.Load(File.ReadAllLines(filePath)); }
                catch (Exception ex) { Io.Error("nano", ex.Message); return; }
            }
            else if (Directory.Exists(filePath))
            {
                Io.Error("nano", $"\"{operands[0]}\" is a directory");
                return;
            }

            editor.Language = SyntaxHighlighter.FromFileName(filePath);
            string languageName = SyntaxHighlighter.Name(editor.Language);

            Console.Clear();

            while (true)
            {
                editor.Draw("GNU nano 9.0",
                    $"File: {Path.GetFileName(filePath)}{(languageName.Length > 0 ? "  [" + languageName + "]" : "")}",
                    ConsoleColor.Gray, ConsoleColor.Black, Help);

                ConsoleKeyInfo key;
                try { key = Console.ReadKey(true); }
                catch { break; }

                // Alt+U / Alt+E are real nano's undo and redo - and they still work in terminals
                // that grab Ctrl+Z for themselves (job control over SSH / WSL).
                if (key.Modifiers.HasFlag(ConsoleModifiers.Alt) && !key.Modifiers.HasFlag(ConsoleModifiers.Control))
                {
                    if (key.Key == ConsoleKey.U) { editor.Undo(); continue; }
                    if (key.Key == ConsoleKey.E) { editor.Redo(); continue; }
                }

                if (key.Modifiers.HasFlag(ConsoleModifiers.Control))
                {
                    switch (key.Key)
                    {
                        case ConsoleKey.X:
                            if (!editor.Modified) return;
                            switch (ConfirmExit(editor, filePath))
                            {
                                case ExitChoice.Cancel: continue;
                                case ExitChoice.SaveAndExit: SaveFile(editor, filePath); return;
                                case ExitChoice.DiscardAndExit: return;
                            }
                            continue;

                        case ConsoleKey.S:
                            SaveFile(editor, filePath);
                            continue;

                        case ConsoleKey.K:
                            editor.CutLine();
                            continue;

                        case ConsoleKey.Z:
                            editor.Undo();
                            continue;

                        case ConsoleKey.Y:
                            editor.Redo();
                            continue;

                        case ConsoleKey.R:
                            ReplaceFlow(editor, languageName, filePath);
                            continue;

                        case ConsoleKey.U:
                            editor.PasteLine();
                            continue;

                        case ConsoleKey.W:
                            {
                                string term = editor.Prompt("Search: ", ConsoleColor.Gray, ConsoleColor.Black);
                                if (term != null) editor.Search(term);
                                continue;
                            }

                        case ConsoleKey.G:
                            {
                                string raw = editor.Prompt("Go to line: ", ConsoleColor.Gray, ConsoleColor.Black);
                                if (raw != null && int.TryParse(raw.Trim(), out int line))
                                    editor.GoTo(line - 1);
                                else if (raw != null)
                                    editor.Message = "  [ Invalid line number ]";
                                continue;
                            }
                    }
                    continue;
                }

                if (key.Key == ConsoleKey.Escape)
                {
                    if (!editor.Modified) return;
                    switch (ConfirmExit(editor, filePath))
                    {
                        case ExitChoice.Cancel: continue;
                        case ExitChoice.SaveAndExit: SaveFile(editor, filePath); return;
                        case ExitChoice.DiscardAndExit: return;
                    }
                    continue;
                }

                editor.ProcessKey(key);
            }

            Console.Clear();
        }

        /// <summary>
        /// Ctrl+R: ask what to find and what to put instead, then walk the matches from the
        /// cursor - Yes / No / All / Cancel on each, like real nano. The whole replace is one
        /// undo step, however many matches it touched.
        /// </summary>
        private static void ReplaceFlow(EditorCore editor, string languageName, string filePath)
        {
            string find = editor.Prompt("Search (to replace): ", ConsoleColor.Gray, ConsoleColor.Black);
            if (string.IsNullOrEmpty(find)) return;
            string replacement = editor.Prompt("Replace with: ", ConsoleColor.Gray, ConsoleColor.Black);
            if (replacement == null) return;

            void Redraw() => editor.Draw("GNU nano 9.0",
                $"File: {Path.GetFileName(filePath)}{(languageName.Length > 0 ? "  [" + languageName + "]" : "")}",
                ConsoleColor.Gray, ConsoleColor.Black, Help);

            int startLine = editor.CurrentIndex;
            int startCol = editor.Cx;
            int replaced = 0;
            bool all = false;
            bool cancelled = false;

            editor.BeginGroup("replace");
            try
            {
                // First from the cursor to the end, then from the top up to where we started.
                for (int pass = 0; pass < 2 && !cancelled; pass++)
                {
                    int line = pass == 0 ? startLine : 0;
                    int col = pass == 0 ? startCol : 0;
                    int endLine = pass == 0 ? editor.Lines.Count - 1 : startLine;
                    int endCol = pass == 0 ? int.MaxValue : startCol;

                    while (editor.FindFrom(find, line, col, endLine, endCol, out int foundLine, out int foundCol))
                    {
                        editor.MoveTo(foundLine, foundCol);

                        bool doIt = all;
                        if (!all)
                        {
                            editor.Message = $"  Replace this one?  (Y)es  (N)o  (A)ll  (C)ancel      [{replaced} replaced so far]";
                            Redraw();

                            var key = Console.ReadKey(true).Key;
                            if (key == ConsoleKey.Y) doIt = true;
                            else if (key == ConsoleKey.A) { doIt = true; all = true; }
                            else if (key == ConsoleKey.C || key == ConsoleKey.Escape) { cancelled = true; break; }
                        }

                        if (doIt)
                        {
                            editor.ReplaceAt(foundLine, foundCol, find.Length, replacement);
                            replaced++;
                            col = foundCol + replacement.Length;     // don't match inside the new text

                            // an edit earlier on the line where pass 2 stops shifts that stop
                            if (pass == 1 && foundLine == endLine) endCol += replacement.Length - find.Length;
                        }
                        else
                        {
                            col = foundCol + 1;
                        }
                        line = foundLine;
                    }
                }
            }
            finally
            {
                editor.EndGroup();
            }

            editor.Message = cancelled
                ? $"  [ Cancelled - {replaced} replaced ]"
                : (replaced == 0 ? $"  [ '{find}' not found ]" : $"  [ Replaced {replaced} occurrence(s) ]");
        }

        private enum ExitChoice { Cancel, SaveAndExit, DiscardAndExit }

        private static ExitChoice ConfirmExit(EditorCore editor, string path)
        {
            Console.BackgroundColor = ConsoleColor.Gray;
            Console.ForegroundColor = ConsoleColor.Black;
            ConsoleHost.WriteAt(0, ConsoleHost.Height - 3,
                ConsoleHost.FullLine($"Save modified buffer to {Path.GetFileName(path)}? (Y)es / (N)o / (C)ancel"));
            Console.ResetColor();

            while (true)
            {
                var key = Console.ReadKey(true).Key;
                if (key == ConsoleKey.Y) return ExitChoice.SaveAndExit;
                if (key == ConsoleKey.N) return ExitChoice.DiscardAndExit;
                if (key == ConsoleKey.C || key == ConsoleKey.Escape) return ExitChoice.Cancel;
            }
        }

        private static void SaveFile(EditorCore editor, string path)
        {
            try
            {
                File.WriteAllLines(path, editor.Lines);
                editor.Modified = false;
                editor.Message = $"  [ Wrote {editor.Lines.Count} lines ]";
            }
            catch (Exception ex)
            {
                editor.Message = $"  [ Error writing file: {ex.Message} ]";
            }
        }
    }
}
