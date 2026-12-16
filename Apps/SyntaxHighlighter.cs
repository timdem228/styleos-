using System;
using System.Collections.Generic;
using System.IO;

namespace StyleOS
{
    public enum Language { None, CSharp, Python, Json }

    public enum TokenKind { Plain, Keyword, String, Comment, Number, Key }

    public struct Span
    {
        public int Start;
        public int Length;
        public TokenKind Kind;
        public int End => Start + Length;
    }

    /// <summary>What a line starts inside of: ordinary code, or the middle of something that
    /// spans lines.</summary>
    public enum LineState { Normal, BlockComment, VerbatimString, TripleSingle, TripleDouble }

    /// <summary>
    /// A small hand-written highlighter - not a parser. It colours keywords, strings,
    /// comments, numbers and JSON keys, and carries "am I inside a block comment / triple-
    /// quoted string" from one line to the next. Good enough to read code by; it will not
    /// catch every odd corner of C# or Python (raw string literals, nested interpolation).
    /// </summary>
    public static class SyntaxHighlighter
    {
        private static readonly HashSet<string> CSharpKeywords = new HashSet<string>
        {
            "abstract","as","base","bool","break","byte","case","catch","char","checked","class","const","continue",
            "decimal","default","delegate","do","double","else","enum","event","explicit","extern","false","finally",
            "fixed","float","for","foreach","goto","if","implicit","in","int","interface","internal","is","lock","long",
            "namespace","new","null","object","operator","out","override","params","private","protected","public",
            "readonly","ref","return","sbyte","sealed","short","sizeof","stackalloc","static","string","struct",
            "switch","this","throw","true","try","typeof","uint","ulong","unchecked","unsafe","ushort","using",
            "virtual","void","volatile","while","var","async","await","yield","record","init","get","set","when",
            "where","partial","nameof","dynamic","global","with","required","scoped"
        };

        private static readonly HashSet<string> PythonKeywords = new HashSet<string>
        {
            "False","None","True","and","as","assert","async","await","break","class","continue","def","del","elif",
            "else","except","finally","for","from","global","if","import","in","is","lambda","nonlocal","not","or",
            "pass","raise","return","try","while","with","yield","match","case","self","print"
        };

        private static readonly HashSet<string> JsonKeywords = new HashSet<string> { "true", "false", "null" };

        private static readonly HashSet<string> PythonStringPrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "r", "b", "f", "u", "rb", "br", "fr", "rf"
        };

        public static Language FromFileName(string path)
        {
            switch ((Path.GetExtension(path ?? "") ?? "").ToLowerInvariant())
            {
                case ".cs": return Language.CSharp;
                case ".py": case ".pyw": return Language.Python;
                case ".json": case ".jsonc": case ".module": return Language.Json;
                default: return Language.None;
            }
        }

        public static string Name(Language language)
        {
            switch (language)
            {
                case Language.CSharp: return "C#";
                case Language.Python: return "Python";
                case Language.Json: return "JSON";
                default: return "";
            }
        }

        /// <summary>
        /// Splits one line into coloured spans. <paramref name="state"/> is what the line starts
        /// inside of, and is updated to what the NEXT line starts inside of.
        /// </summary>
        public static List<Span> Scan(Language language, string line, ref LineState state)
        {
            var spans = new List<Span>();
            if (language == Language.None || string.IsNullOrEmpty(line))
            {
                // an empty line inside a block comment / string stays inside it
                return spans;
            }

            int i = 0;
            if (state != LineState.Normal) i = Resume(line, ref state, spans);

            switch (language)
            {
                case Language.CSharp: ScanCSharp(line, i, ref state, spans); break;
                case Language.Python: ScanPython(line, i, ref state, spans); break;
                case Language.Json: ScanJson(line, i, spans); break;
            }
            return spans;
        }

        private static void Add(List<Span> spans, int start, int end, TokenKind kind)
        {
            if (end > start) spans.Add(new Span { Start = start, Length = end - start, Kind = kind });
        }

        /// <summary>Continues a multi-line construct from the previous line. Returns where
        /// ordinary scanning resumes.</summary>
        private static int Resume(string line, ref LineState state, List<Span> spans)
        {
            int n = line.Length;
            switch (state)
            {
                case LineState.BlockComment:
                    {
                        int end = line.IndexOf("*/", StringComparison.Ordinal);
                        if (end < 0) { Add(spans, 0, n, TokenKind.Comment); return n; }
                        Add(spans, 0, end + 2, TokenKind.Comment);
                        state = LineState.Normal;
                        return end + 2;
                    }
                case LineState.VerbatimString:
                    {
                        int i = 0;
                        while (i < n)
                        {
                            if (line[i] == '"')
                            {
                                if (i + 1 < n && line[i + 1] == '"') { i += 2; continue; }
                                Add(spans, 0, i + 1, TokenKind.String);
                                state = LineState.Normal;
                                return i + 1;
                            }
                            i++;
                        }
                        Add(spans, 0, n, TokenKind.String);
                        return n;
                    }
                case LineState.TripleSingle:
                case LineState.TripleDouble:
                    {
                        string delimiter = state == LineState.TripleSingle ? "'''" : "\"\"\"";
                        int end = line.IndexOf(delimiter, StringComparison.Ordinal);
                        if (end < 0) { Add(spans, 0, n, TokenKind.String); return n; }
                        Add(spans, 0, end + 3, TokenKind.String);
                        state = LineState.Normal;
                        return end + 3;
                    }
            }
            return 0;
        }

        private static bool IsIdentStart(char c) => char.IsLetter(c) || c == '_';
        private static bool IsIdentPart(char c) => char.IsLetterOrDigit(c) || c == '_';

        private static int ScanNumber(string line, int i)
        {
            int n = line.Length;
            int j = i;
            if (line[j] == '0' && j + 1 < n && (line[j + 1] == 'x' || line[j + 1] == 'X'))
            {
                j += 2;
                while (j < n && Uri.IsHexDigit(line[j])) j++;
            }
            else
            {
                while (j < n && (char.IsDigit(line[j]) || line[j] == '_')) j++;
                if (j + 1 < n && line[j] == '.' && char.IsDigit(line[j + 1]))
                {
                    j++;
                    while (j < n && (char.IsDigit(line[j]) || line[j] == '_')) j++;
                }
                if (j < n && (line[j] == 'e' || line[j] == 'E'))
                {
                    int k = j + 1;
                    if (k < n && (line[k] == '+' || line[k] == '-')) k++;
                    if (k < n && char.IsDigit(line[k])) { j = k; while (j < n && char.IsDigit(line[j])) j++; }
                }
            }
            // type suffixes (f, m, L, u ...)
            while (j < n && "fFdDmMlLuU".IndexOf(line[j]) >= 0) j++;
            return j;
        }

        /// <summary>A quoted string on one line, honouring backslash escapes. Returns the index
        /// after the closing quote, or the end of the line if it never closes.</summary>
        private static int ScanQuoted(string line, int start, char quote)
        {
            int n = line.Length;
            int i = start + 1;
            while (i < n)
            {
                if (line[i] == '\\') { i += 2; continue; }
                if (line[i] == quote) return i + 1;
                i++;
            }
            return n;
        }

        // ---- C# -----------------------------------------------------------------------

        private static void ScanCSharp(string line, int i, ref LineState state, List<Span> spans)
        {
            int n = line.Length;
            while (i < n)
            {
                char c = line[i];

                if (c == '/' && i + 1 < n && line[i + 1] == '/') { Add(spans, i, n, TokenKind.Comment); return; }

                if (c == '/' && i + 1 < n && line[i + 1] == '*')
                {
                    int end = line.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    if (end < 0) { Add(spans, i, n, TokenKind.Comment); state = LineState.BlockComment; return; }
                    Add(spans, i, end + 2, TokenKind.Comment);
                    i = end + 2;
                    continue;
                }

                // @"..." , $@"..." , @$"..."  (verbatim: may continue on the next line)
                bool verbatim = (c == '@' && i + 1 < n && line[i + 1] == '"')
                    || (c == '$' && i + 2 < n && line[i + 1] == '@' && line[i + 2] == '"')
                    || (c == '@' && i + 2 < n && line[i + 1] == '$' && line[i + 2] == '"');
                if (verbatim)
                {
                    int quote = line.IndexOf('"', i);
                    int j = quote + 1;
                    bool closed = false;
                    while (j < n)
                    {
                        if (line[j] == '"')
                        {
                            if (j + 1 < n && line[j + 1] == '"') { j += 2; continue; }
                            closed = true;
                            j++;
                            break;
                        }
                        j++;
                    }
                    Add(spans, i, j, TokenKind.String);
                    if (!closed) { state = LineState.VerbatimString; return; }
                    i = j;
                    continue;
                }

                if (c == '"' || (c == '$' && i + 1 < n && line[i + 1] == '"'))
                {
                    int quoteAt = c == '$' ? i + 1 : i;
                    int end = ScanQuoted(line, quoteAt, '"');
                    Add(spans, i, end, TokenKind.String);
                    i = end;
                    continue;
                }

                if (c == '\'')
                {
                    int end = ScanQuoted(line, i, '\'');
                    Add(spans, i, end, TokenKind.String);
                    i = end;
                    continue;
                }

                if (char.IsDigit(c))
                {
                    int end = ScanNumber(line, i);
                    Add(spans, i, end, TokenKind.Number);
                    i = end;
                    continue;
                }

                if (IsIdentStart(c))
                {
                    int j = i;
                    while (j < n && IsIdentPart(line[j])) j++;
                    string word = line.Substring(i, j - i);
                    if (CSharpKeywords.Contains(word)) Add(spans, i, j, TokenKind.Keyword);
                    i = j;
                    continue;
                }

                if (c == '#' && line.Substring(0, i).Trim().Length == 0)
                {
                    // preprocessor directive (#region, #if ...)
                    int j = i + 1;
                    while (j < n && IsIdentPart(line[j])) j++;
                    Add(spans, i, j, TokenKind.Keyword);
                    i = j;
                    continue;
                }

                i++;
            }
        }

        // ---- Python ----------------------------------------------------------------------

        private static void ScanPython(string line, int i, ref LineState state, List<Span> spans)
        {
            int n = line.Length;
            while (i < n)
            {
                char c = line[i];

                if (c == '#') { Add(spans, i, n, TokenKind.Comment); return; }

                if (c == '"' || c == '\'')
                {
                    i = ScanPythonString(line, i, i, ref state, spans);
                    if (state != LineState.Normal) return;
                    continue;
                }

                if (char.IsDigit(c))
                {
                    int end = ScanNumber(line, i);
                    Add(spans, i, end, TokenKind.Number);
                    i = end;
                    continue;
                }

                if (c == '@' && line.Substring(0, i).Trim().Length == 0 && i + 1 < n && IsIdentStart(line[i + 1]))
                {
                    int j = i + 1;
                    while (j < n && (IsIdentPart(line[j]) || line[j] == '.')) j++;
                    Add(spans, i, j, TokenKind.Keyword);
                    i = j;
                    continue;
                }

                if (IsIdentStart(c))
                {
                    int j = i;
                    while (j < n && IsIdentPart(line[j])) j++;
                    string word = line.Substring(i, j - i);

                    // r"..." b'...' f"""...""" - the prefix belongs to the string
                    if (j < n && (line[j] == '"' || line[j] == '\'') && PythonStringPrefixes.Contains(word))
                    {
                        i = ScanPythonString(line, i, j, ref state, spans);
                        if (state != LineState.Normal) return;
                        continue;
                    }

                    if (PythonKeywords.Contains(word)) Add(spans, i, j, TokenKind.Keyword);
                    i = j;
                    continue;
                }

                i++;
            }
        }

        /// <summary>Scans a Python string whose opening quote is at <paramref name="quoteAt"/>
        /// and which began at <paramref name="start"/> (so a prefix is included). Returns the
        /// index to continue from; sets <paramref name="state"/> when a triple-quoted string
        /// is still open at the end of the line.</summary>
        private static int ScanPythonString(string line, int start, int quoteAt, ref LineState state, List<Span> spans)
        {
            int n = line.Length;
            char quote = line[quoteAt];
            bool triple = quoteAt + 2 < n && line[quoteAt + 1] == quote && line[quoteAt + 2] == quote;

            if (triple)
            {
                string delimiter = new string(quote, 3);
                int end = line.IndexOf(delimiter, quoteAt + 3, StringComparison.Ordinal);
                if (end < 0)
                {
                    Add(spans, start, n, TokenKind.String);
                    state = quote == '\'' ? LineState.TripleSingle : LineState.TripleDouble;
                    return n;
                }
                Add(spans, start, end + 3, TokenKind.String);
                return end + 3;
            }

            int close = ScanQuoted(line, quoteAt, quote);
            Add(spans, start, close, TokenKind.String);
            return close;
        }

        // ---- JSON (with // comments, as setup.module allows) -------------------------------------

        private static void ScanJson(string line, int i, List<Span> spans)
        {
            int n = line.Length;
            while (i < n)
            {
                char c = line[i];

                if (c == '/' && i + 1 < n && line[i + 1] == '/') { Add(spans, i, n, TokenKind.Comment); return; }

                if (c == '"')
                {
                    int end = ScanQuoted(line, i, '"');
                    int k = end;
                    while (k < n && line[k] == ' ') k++;
                    Add(spans, i, end, k < n && line[k] == ':' ? TokenKind.Key : TokenKind.String);
                    i = end;
                    continue;
                }

                if (char.IsDigit(c) || (c == '-' && i + 1 < n && char.IsDigit(line[i + 1])))
                {
                    int end = ScanNumber(line, c == '-' ? i + 1 : i);
                    Add(spans, i, end, TokenKind.Number);
                    i = end;
                    continue;
                }

                if (IsIdentStart(c))
                {
                    int j = i;
                    while (j < n && IsIdentPart(line[j])) j++;
                    if (JsonKeywords.Contains(line.Substring(i, j - i))) Add(spans, i, j, TokenKind.Keyword);
                    i = j;
                    continue;
                }

                i++;
            }
        }
    }
}
