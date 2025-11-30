using System;
using System.Collections.Generic;

namespace BrowserCore.Engine
{
    // ---------------- CSS OM (tiny) ----------------
    public sealed class CssStylesheet
    {
        public readonly List<CssRule> Rules = new List<CssRule>();
        public int SourceIndex; // later sheets win
    }

    public sealed class CssRule
    {
        public readonly List<CssSelector> Selectors = new List<CssSelector>();
        public readonly List<CssDecl> Decls = new List<CssDecl>();
        public int SourceOrder; // order within the sheet
    }

    public sealed class CssSelector
    {
        // raw selector text (for complex selectors we don't fully parse)
        public string Raw;
        // parsed parts left-to-right. Each part may have a combinator linking it to the previous part.
        public sealed class Part
        {
            public string Tag; // null = any
            public string Id;  // null = none
            public readonly List<string> Classes = new List<string>();
            public readonly List<AttrSelector> Attrs = new List<AttrSelector>();
            // combinator to the previous part: ' ' (descendant), '>' (child), '+' (adjacent), '~' (sibling)
            public char? CombinatorToPrev;
            public readonly List<Pseudo> Pseudos = new List<Pseudo>();
        }

        public sealed class AttrSelector
        {
            public string Name;
            public string Op; // =, ~=, ^=, $=, *= or null for existence
            public string Value; // unquoted
        }

        public sealed class Pseudo
        {
            public string Name;   // e.g. first-child, last-child, nth-child, not
            public string Arg;    // raw argument string
            public Part NotInner; // parsed simple selector for :not(...)
        }

        public readonly List<Part> Parts = new List<Part>();

        public int Specificity
        {
            get
            {
                int a = 0, b = 0, c = 0;
                foreach (var p in Parts)
                {
                    if (!string.IsNullOrEmpty(p.Id)) a += 1;
                    b += p.Classes.Count + p.Attrs.Count; // classes and attributes count like classes
                    if (p.Pseudos != null)
                    {
                        for (int i = 0; i < p.Pseudos.Count; i++)
                        {
                            var ps = p.Pseudos[i]; if (ps == null) continue;
                            if (string.Equals(ps.Name, "not", StringComparison.OrdinalIgnoreCase))
                            {
                                var q = ps.NotInner;
                                if (q != null)
                                {
                                    if (!string.IsNullOrEmpty(q.Id)) a += 1;
                                    b += q.Classes.Count + q.Attrs.Count;
                                    if (!string.IsNullOrEmpty(q.Tag)) c += 1;
                                }
                                else b += 1;
                            }
                            else b += 1;
                        }
                    }
                    if (!string.IsNullOrEmpty(p.Tag)) c += 1;
                }
                return a * 100 + b * 10 + c;
            }
        }

        public string DebugText()
        {
            if (!string.IsNullOrEmpty(Raw)) return Raw;
            try
            {
                var parts = new List<string>();
                foreach (var p in Parts)
                {
                    var sb = new System.Text.StringBuilder();
                    if (!string.IsNullOrEmpty(p.Tag)) sb.Append(p.Tag);
                    if (!string.IsNullOrEmpty(p.Id)) sb.Append('#').Append(p.Id);
                    foreach (var c in p.Classes) sb.Append('.').Append(c);
                    foreach (var a in p.Attrs)
                    {
                        sb.Append('[').Append(a.Name);
                        if (!string.IsNullOrEmpty(a.Op)) sb.Append(a.Op).Append('"').Append(a.Value).Append('"');
                        sb.Append(']');
                    }
                    if (p.Pseudos != null)
                    {
                        for (int __i = 0; __i < p.Pseudos.Count; __i++)
                        {
                            var __ps = p.Pseudos[__i]; if (__ps == null) continue;
                            sb.Append(':').Append(__ps.Name ?? "");
                            if (!string.IsNullOrEmpty(__ps.Arg)) sb.Append('(').Append(__ps.Arg).Append(')');
                        }
                    }
                    if (p.CombinatorToPrev.HasValue) sb.Append('(').Append(p.CombinatorToPrev.Value).Append(')');
                    parts.Add(sb.ToString());
                }
                return string.Join(" ", parts);
            }
            catch { return Raw ?? "(unknown)"; }
        }

        private static bool MatchSimplePart(Part p, LiteElement el)
        {
            if (el == null || el.IsText) return false;
            if (!string.IsNullOrEmpty(p.Tag) && !string.Equals(p.Tag, el.Tag, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrEmpty(p.Id))
            {
                string v;
                if (el.Attr == null || !el.Attr.TryGetValue("id", out v) || !string.Equals(v ?? "", p.Id, StringComparison.Ordinal)) return false;
            }
            if (p.Classes.Count > 0)
            {
                string cls;
                if (el.Attr == null || !el.Attr.TryGetValue("class", out cls) || string.IsNullOrWhiteSpace(cls)) return false;
                var set = new HashSet<string>(cls.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
                for (int i = 0; i < p.Classes.Count; i++) if (!set.Contains(p.Classes[i])) return false;
            }
            if (p.Attrs.Count > 0)
            {
                foreach (var a in p.Attrs)
                {
                    string val = null;
                    bool has = el.Attr != null && el.Attr.TryGetValue(a.Name, out val) && val != null;
                    if (string.IsNullOrEmpty(a.Op))
                    {
                        if (!has) return false; // [attr]
                    }
                    else
                    {
                        string actual = has ? val : "";
                        switch (a.Op)
                        {
                            case "=":
                                if (!string.Equals(actual, a.Value, StringComparison.Ordinal)) return false;
                                break;
                            case "~=":
                                // one of whitespace-separated values
                                var set = new HashSet<string>((actual ?? "").Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
                                if (!set.Contains(a.Value)) return false;
                                break;
                            case "^=":
                                if (!(actual ?? "").StartsWith(a.Value, StringComparison.Ordinal)) return false;
                                break;
                            case "$=":
                                if (!(actual ?? "").EndsWith(a.Value, StringComparison.Ordinal)) return false;
                                break;
                            case "*=":
                                if (!(actual ?? "").Contains(a.Value)) return false;
                                break;
                            default:
                                return false;
                        }
                    }
                }
            }
            if (p.Pseudos != null && p.Pseudos.Count > 0)
            {
                for (int __pi = 0; __pi < p.Pseudos.Count; __pi++)
                {
                    var __ps = p.Pseudos[__pi]; if (__ps == null) continue;
                    var __name = (__ps.Name ?? "").ToLowerInvariant();
                    if (__name == "first-child")
                    {
                        var par = el.Parent; if (par == null) return false;
                        LiteElement first = null; for (int k = 0; k < par.Children.Count; k++) { var ch = par.Children[k]; if (!ch.IsText) { first = ch; break; } }
                        if (!object.ReferenceEquals(first, el)) return false;
                    }
                    else if (__name == "last-child")
                    {
                        var par = el.Parent; if (par == null) return false;
                        LiteElement last = null; for (int k = par.Children.Count - 1; k >= 0; k--) { var ch = par.Children[k]; if (!ch.IsText) { last = ch; break; } }
                        if (!object.ReferenceEquals(last, el)) return false;
                    }
                    else if (__name == "nth-child")
                    {
                        int a, b; if (!ParseNthArgument((__ps.Arg ?? "").Trim(), out a, out b)) return false;
                        var par = el.Parent; if (par == null) return false;
                        int ord = 0; for (int k = 0; k < par.Children.Count; k++) { var ch = par.Children[k]; if (ch.IsText) continue; ord++; if (object.ReferenceEquals(ch, el)) break; }
                        if (!MatchesAnPlusB(ord, a, b)) return false;
                    }
                    else if (__name == "nth-last-child")
                    {
                        int a, b; if (!ParseNthArgument((__ps.Arg ?? "").Trim(), out a, out b)) return false;
                        var par = el.Parent; if (par == null) return false;
                        int count = 0; for (int k = 0; k < par.Children.Count; k++) { if (!par.Children[k].IsText) count++; }
                        int ord = 0; for (int k = par.Children.Count - 1; k >= 0; k--) { var ch = par.Children[k]; if (ch.IsText) continue; ord++; if (object.ReferenceEquals(ch, el)) break; }
                        int fromStart = count - ord + 1; if (!MatchesAnPlusB(fromStart, a, b)) return false;
                    }
                    else if (__name == "nth-of-type")
                    {
                        int a, b; if (!ParseNthArgument((__ps.Arg ?? "").Trim(), out a, out b)) return false;
                        var par = el.Parent; if (par == null) return false;
                        int ord = 0; for (int k = 0; k < par.Children.Count; k++) { var ch = par.Children[k]; if (ch.IsText) continue; if (!string.Equals(ch.Tag, el.Tag, StringComparison.OrdinalIgnoreCase)) continue; ord++; if (object.ReferenceEquals(ch, el)) break; }
                        if (!MatchesAnPlusB(ord, a, b)) return false;
                    }
                    else if (__name == "not")
                    {
                        var inner = __ps.NotInner; if (inner == null) return false;
                        if (MatchSimplePart(inner, el)) return false;
                    }
                }
            }
            return true;
        }

        // Helpers for :nth-*
        private static bool ParseNthArgument(string arg, out int a, out int b)
        {
            a = 0; b = 0;
            if (string.IsNullOrWhiteSpace(arg)) return false;
            var s = arg.Replace(" ", "").ToLowerInvariant();
            if (s == "odd") { a = 2; b = 1; return true; }
            if (s == "even") { a = 2; b = 0; return true; }
            if (s == "n") { a = 1; b = 0; return true; }
            int posN = s.IndexOf('n');
            if (posN >= 0)
            {
                var aPart = s.Substring(0, posN);
                var bPart = s.Substring(posN + 1);
                if (aPart == "+" || aPart == "") a = 1;
                else if (aPart == "-") a = -1;
                else if (!int.TryParse(aPart, out a)) return false;
                if (string.IsNullOrEmpty(bPart)) { b = 0; return true; }
                if (!int.TryParse(bPart, out b)) return false;
                return true;
            }
            return int.TryParse(s, out b) ? (a = 0) == 0 : false;
        }
        private static bool MatchesAnPlusB(int index1Based, int a, int b)
        {
            if (a == 0) return index1Based == b;
            var diff = index1Based - b;
            if (a > 0) return diff >= 0 && diff % a == 0;
            return diff <= 0 && diff % a == 0;
        }

        public bool Matches(LiteElement el)
        {
            if (el == null || el.IsText) return false;
            // If we failed to parse and only have Raw, fall back to previous conservative heuristic
            if ((Parts == null || Parts.Count == 0) && !string.IsNullOrEmpty(Raw))
            {
                try
                {
                    // special-case :root to match the document root (html)
                    if (string.Equals(Raw.Trim(), ":root", StringComparison.OrdinalIgnoreCase))
                    {
                        return string.Equals(el.Tag, "html", StringComparison.OrdinalIgnoreCase);
                    }
                    // try id
                    var m = System.Text.RegularExpressions.Regex.Match(Raw, "#([A-Za-z0-9_-]+)");
                    if (m.Success)
                    {
                        string vid;
                        if (el.Attr != null && el.Attr.TryGetValue("id", out vid) && string.Equals(vid ?? "", m.Groups[1].Value, StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }

                    // try class presence (any one of many classes)
                    var clsMatches = System.Text.RegularExpressions.Regex.Matches(Raw, "\\.([A-Za-z0-9_-]+)");
                    if (clsMatches.Count > 0 && el.Attr != null)
                    {
                        string cls;
                        if (el.Attr.TryGetValue("class", out cls) && !string.IsNullOrWhiteSpace(cls))
                        {
                            var set = new HashSet<string>(cls.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
                            for (int i = 0; i < clsMatches.Count; i++)
                            {
                                var name = clsMatches[i].Groups[1].Value;
                                if (set.Contains(name)) { return true; }
                            }
                        }
                    }

                    // try tag token at start
                    var mt = System.Text.RegularExpressions.Regex.Match(Raw.TrimStart(), "^([a-zA-Z0-9_-]+)");
                    if (mt.Success)
                    {
                        if (string.Equals(mt.Groups[1].Value, el.Tag, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                }
                catch { }
                return false;
            }

            // Matching algorithm: start from the right-most part and walk the DOM according to combinators
            int idx = Parts.Count - 1;
            LiteElement current = el;
            if (!MatchSimplePart(Parts[idx], current)) return false;

            for (int p = idx; p > 0; p--)
            {
                var comb = Parts[p].CombinatorToPrev ?? ' ';
                var prevPart = Parts[p - 1];

                if (comb == ' ')
                {
                    // descendant: find an ancestor that matches
                    var anc = current.Parent;
                    bool found = false;
                    while (anc != null)
                    {
                        if (MatchSimplePart(prevPart, anc)) { found = true; current = anc; break; }
                        anc = anc.Parent;
                    }
                    if (!found) return false;
                }
                else if (comb == '>')
                {
                    var par = current.Parent;
                    if (par == null || !MatchSimplePart(prevPart, par)) return false;
                    current = par;
                }
                else if (comb == '+')
                {
                    var par = current.Parent;
                    if (par == null) return false;
                    int idxChild = par.Children.IndexOf(current);
                    if (idxChild <= 0) return false;
                    var sibling = par.Children[idxChild - 1];
                    if (!MatchSimplePart(prevPart, sibling)) return false;
                    current = sibling;
                }
                else if (comb == '~')
                {
                    var par = current.Parent;
                    if (par == null) return false;
                    int idxChild = par.Children.IndexOf(current);
                    bool found = false;
                    for (int s = idxChild - 1; s >= 0; s--)
                    {
                        var sib = par.Children[s];
                        if (MatchSimplePart(prevPart, sib)) { found = true; current = sib; break; }
                    }
                    if (!found) return false;
                }
                else
                {
                    // unknown combinator
                    return false;
                }
            }

            return true;
        }
    }

    public sealed class CssDecl
    {
        public string Name;
        public string Value;
        public bool Important;
    }

    // ---------------- Parser (basic) ----------------
    public static class CssParser
    {
        // Optional viewport width used for simple @media (min/max-width) evaluation.
        public static double? MediaViewportWidth { get; set; }
        public static double? MediaViewportHeight { get; set; }
        public static double? MediaDppx { get; set; }
        public static CssStylesheet Parse(string css, int sourceIndex)
        {
            var sheet = new CssStylesheet { SourceIndex = sourceIndex };
            if (string.IsNullOrWhiteSpace(css)) return sheet;
            // Preprocess: strip comments and process @media wrappers (min/max-width only)
            try
            {
                // remove /* comments */
                css = System.Text.RegularExpressions.Regex.Replace(css, @"/\*.*?\*/", "", System.Text.RegularExpressions.RegexOptions.Singleline);
                // remove @charset and @namespace rules
                css = System.Text.RegularExpressions.Regex.Replace(css, "@charset[^;]*;", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                css = System.Text.RegularExpressions.Regex.Replace(css, "@namespace[^;]*;", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                // (Very) basic @media handling
                css = FlattenSimpleMedia(css, MediaViewportWidth);
                // Keep @supports/@layer by simply flattening their wrappers (ignore conditions)
                css = System.Text.RegularExpressions.Regex.Replace(css, "@(supports|layer)[^{]*\\{", "{", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            }
            catch { }

            int order = 0;
            int i = 0;
            while (i < css.Length)
            {
                int brace = css.IndexOf('{', i);
                if (brace < 0) break;

                string selectorPart = css.Substring(i, brace - i).Trim();
                int close = FindMatchingBrace(css, brace);
                if (close < 0) break;

                string body = css.Substring(brace + 1, close - brace - 1);
                var rule = new CssRule { SourceOrder = order++ };

                // selectors (comma-separated)
                var sels = selectorPart.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                for (int s = 0; s < sels.Length; s++)
                {
                    var sel = ParseSelector(sels[s].Trim());
                    if (sel != null) rule.Selectors.Add(sel);
                }

                // declarations
                var decls = body.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                for (int d = 0; d < decls.Length; d++)
                {
                    var part = decls[d].Trim();
                    if (part.Length == 0) continue;
                    int colon = part.IndexOf(':');
                    if (colon <= 0) continue;

                    var name = part.Substring(0, colon).Trim().ToLowerInvariant();
                    var value = part.Substring(colon + 1).Trim();
                    bool important = false;

                    int bang = value.LastIndexOf("!important", StringComparison.OrdinalIgnoreCase);
                    if (bang >= 0) { important = true; value = value.Remove(bang).Trim(); }

                    var cd = new CssDecl { Name = name, Value = value, Important = important };
                    rule.Decls.Add(cd);
                }

                if (rule.Selectors.Count > 0 && rule.Decls.Count > 0)
                    sheet.Rules.Add(rule);

                i = close + 1;
            }

            return sheet;
        }

        private static int FindMatchingBrace(string s, int open)
        {
            int depth = 0;
            for (int i = open; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '{') depth++;
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }
            return -1;
        }

        // Parse an+b arguments for :nth-*, supports 'odd', 'even', 'n', 'an+b', and integer.
        private static bool ParseNthArgument(string arg, out int a, out int b)
        {
            a = 0; b = 0;
            if (string.IsNullOrWhiteSpace(arg)) return false;
            var s = arg.Replace(" ", "").ToLowerInvariant();
            if (s == "odd") { a = 2; b = 1; return true; }
            if (s == "even") { a = 2; b = 0; return true; }
            if (s == "n") { a = 1; b = 0; return true; }
            int posN = s.IndexOf('n');
            if (posN >= 0)
            {
                var aPart = s.Substring(0, posN);
                var bPart = s.Substring(posN + 1);
                if (aPart == "+" || aPart == "" ) a = 1;
                else if (aPart == "-") a = -1;
                else if (!int.TryParse(aPart, out a)) return false;
                if (string.IsNullOrEmpty(bPart)) { b = 0; return true; }
                if (!int.TryParse(bPart, out b)) return false;
                return true;
            }
            // plain integer
            return int.TryParse(s, out b) ? (a = 0) == 0 : false;
        }

        private static bool MatchesAnPlusB(int index1Based, int a, int b)
        {
            if (a == 0) return index1Based == b;
            // index satisfies k = a*n + b
            var diff = index1Based - b;
            if (a > 0) return diff >= 0 && diff % a == 0;
            // negative a: treat similarly (not fully spec-accurate, but sufficient)
            return diff <= 0 && diff % a == 0;
        }

        // Minimal media flattener: inline contents of @media blocks that match
        // Supports (max-width:Npx) and (min-width:Npx), optionally with 'screen' via 'and'.
        private static string FlattenSimpleMedia(string text, double? viewportWidth)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            var s = text;
            var sb = new System.Text.StringBuilder(s.Length);
            int i = 0;
            while (i < s.Length)
            {
                int at = s.IndexOf("@media", i, StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                {
                    sb.Append(s.Substring(i));
                    break;
                }

                // copy prefix
                sb.Append(s.Substring(i, at - i));

                // read condition up to the next '{'
                int condStart = at + 6; // after '@media'
                while (condStart < s.Length && char.IsWhiteSpace(s[condStart])) condStart++;
                int brace = s.IndexOf('{', condStart);
                if (brace < 0)
                {
                    sb.Append(s.Substring(at));
                    break;
                }

                string cond = s.Substring(condStart, brace - condStart).Trim();
                int close = FindMatchingBrace(s, brace);
                if (close < 0)
                {
                    i = brace + 1;
                    continue;
                }

                string body = s.Substring(brace + 1, close - brace - 1);

                bool include = EvaluateMedia(cond, viewportWidth);
                if (include) sb.Append(body);

                i = close + 1;
            }
            return sb.ToString();
        }

        private static bool EvaluateMedia(string cond, double? viewportWidth)
        {
            try
            {
                var c = (cond ?? string.Empty).Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(c)) return false;
                var parts = c.Split(new[] { "and" }, StringSplitOptions.RemoveEmptyEntries);
                bool ok = true;
                for (int i = 0; i < parts.Length; i++)
                {
                    var p = parts[i].Trim();
                    if (p == "screen" || p == "all") continue;
                    if (p.StartsWith("(") && p.EndsWith(")"))
                    {
                        var inner = p.Substring(1, p.Length - 2).Trim();
                        int colon = inner.IndexOf(':');
                        string name, val;
                        if (colon >= 0) { name = inner.Substring(0, colon).Trim(); val = inner.Substring(colon + 1).Trim(); }
                        else { name = inner.Trim(); val = string.Empty; }

                        if (name == "max-width" || name == "min-width")
                        {
                            double px = 0; var t = val;
                            if (t.EndsWith("px", StringComparison.OrdinalIgnoreCase)) t = t.Substring(0, t.Length - 2);
                            double.TryParse(t, out px);
                            var vw = viewportWidth ?? 0;
                            if (vw <= 0) { ok = false; break; }
                            if (name == "max-width") ok &= (vw <= px + 0.1); else ok &= (vw >= px - 0.1);
                            continue;
                        }
                        if (name == "orientation")
                        {
                            var vh = MediaViewportHeight ?? 0; var vw = MediaViewportWidth ?? 0;
                            if (vw <= 0 || vh <= 0) { ok = false; break; }
                            var v = (val ?? "").Trim();
                            bool isLandscape = vw >= vh;
                            if (string.Equals(v, "landscape", StringComparison.OrdinalIgnoreCase)) ok &= isLandscape;
                            else if (string.Equals(v, "portrait", StringComparison.OrdinalIgnoreCase)) ok &= !isLandscape;
                            else ok = false;
                            continue;
                        }
                        if (name == "min-resolution" || name == "max-resolution")
                        {
                            double want = 0; var s = (val ?? "").Trim().ToLowerInvariant();
                            if (s.EndsWith("dppx")) double.TryParse(s.Substring(0, s.Length - 4), out want);
                            else if (s.EndsWith("dpi")) { double t; if (double.TryParse(s.Substring(0, s.Length - 3), out t)) want = t / 96.0; }
                            var have = MediaDppx ?? 1.0; if (have <= 0) have = 1.0;
                            if (name == "min-resolution") ok &= (have >= want - 1e-3); else ok &= (have <= want + 1e-3);
                            continue;
                        }
                        ok = false; break;
                    }
                    ok = false; break;
                }
                return ok;
            }
            catch { return false; }
        }

        private static CssSelector ParseSelector(string sel)
        {
            if (string.IsNullOrWhiteSpace(sel)) return null;
            var s = new CssSelector();

            // Conservative fallback: extract simple tokens from raw selector
            Func<string, CssSelector> makeFallback = delegate (string raw)
            {
                var fx = new CssSelector { Raw = raw.Trim() };
                try
                {
                    var p = new CssSelector.Part();
                    var mt = System.Text.RegularExpressions.Regex.Match(raw.TrimStart(), @"^([a-zA-Z0-9_-]+|\*)");
                    if (mt.Success && mt.Groups[1].Value != "*") p.Tag = mt.Groups[1].Value.ToLowerInvariant();
                    var mid = System.Text.RegularExpressions.Regex.Match(raw, @"#([A-Za-z0-9_-]+)");
                    if (mid.Success) p.Id = mid.Groups[1].Value;
                    var clsMatches = System.Text.RegularExpressions.Regex.Matches(raw, @"\.([A-Za-z0-9_-]+)");
                    foreach (System.Text.RegularExpressions.Match m in clsMatches) p.Classes.Add(m.Groups[1].Value);
                    var attrMatches = System.Text.RegularExpressions.Regex.Matches(raw, @"\[\s*([A-Za-z0-9_-]+)");
                    if (attrMatches.Count > 0)
                    {
                        var m = attrMatches[0];
                        var an = m.Groups[1].Value;
                        var part = new CssSelector.Part { Tag = p.Tag, Id = p.Id };
                        if (p.Classes.Count > 0) part.Classes.AddRange(p.Classes);
                        if (!string.IsNullOrEmpty(an)) part.Attrs.Add(new CssSelector.AttrSelector { Name = an, Op = null, Value = null });
                        fx.Parts.Add(part);
                    }
                    else if (p.Tag != null || p.Id != null || p.Classes.Count > 0)
                    {
                        fx.Parts.Add(p);
                    }
                }
                catch { }
                return fx;
            };

            Func<CssSelector.Part, bool> partHasTokens = (part) =>
                (part.Tag != null) || (part.Id != null) || (part.Classes.Count > 0) || (part.Attrs.Count > 0) || (part.Pseudos.Count > 0);

            try
            {
                int i = 0;
                CssSelector.Part current = null;

                Action startNewPart = () =>
                {
                    current = new CssSelector.Part();
                    s.Parts.Add(current);
                };

                startNewPart();
                while (i < sel.Length)
                {
                    // treat whitespace as descendant combinator only if current part already has something
                    bool sawSpace = false;
                    int wsStart = i;
                    while (i < sel.Length && char.IsWhiteSpace(sel[i])) { i++; sawSpace = true; }
                    if (sawSpace && partHasTokens(current))
                    {
                        startNewPart(); // descendant combinator: CombinatorToPrev stays null (means ' ')
                        continue;
                    }
                    if (i >= sel.Length) break;

                    char c = sel[i];
                    if (c == '>' || c == '+' || c == '~')
                    {
                        // explicit combinator
                        i++;
                        // consume whitespace after combinator
                        while (i < sel.Length && char.IsWhiteSpace(sel[i])) i++;
                        startNewPart();
                        s.Parts[s.Parts.Count - 1].CombinatorToPrev = c;
                        continue;
                    }
                    else if (c == ',')
                    {
                        // handled by caller (we split selectors by comma before calling)
                        break;
                    }
                    else if (c == '[')
                    {
                        // attribute selector
                        i++;
                        while (i < sel.Length && char.IsWhiteSpace(sel[i])) i++;
                        int nameStart = i;
                        while (i < sel.Length && (char.IsLetterOrDigit(sel[i]) || sel[i] == '-' || sel[i] == '_')) i++;
                        if (i <= nameStart) return makeFallback(sel);
                        var name = sel.Substring(nameStart, i - nameStart);

                        while (i < sel.Length && char.IsWhiteSpace(sel[i])) i++;
                        string op = null;
                        string val = null;
                        if (i < sel.Length && (sel[i] == '=' || sel[i] == '~' || sel[i] == '^' || sel[i] == '$' || sel[i] == '*'))
                        {
                            if (sel[i] == '=') { op = "="; i++; }
                            else if (i + 1 < sel.Length && sel[i + 1] == '=') { op = sel.Substring(i, 2); i += 2; }
                            else { return makeFallback(sel); }

                            while (i < sel.Length && char.IsWhiteSpace(sel[i])) i++;
                            if (i < sel.Length && (sel[i] == '\'' || sel[i] == '"'))
                            {
                                char q = sel[i++]; int vstart = i;
                                while (i < sel.Length && sel[i] != q) i++;
                                val = sel.Substring(vstart, i - vstart);
                                if (i < sel.Length && sel[i] == q) i++;
                            }
                            else
                            {
                                int vstart = i;
                                while (i < sel.Length && sel[i] != ']') i++;
                                val = sel.Substring(vstart, i - vstart).Trim();
                            }
                        }
                        while (i < sel.Length && sel[i] != ']') i++;
                        if (i < sel.Length && sel[i] == ']') i++;

                        current.Attrs.Add(new CssSelector.AttrSelector { Name = name, Op = op, Value = val });
                        continue;
                    }
                    else
                    {
                        // simple tokens: *, tag, :pseudo, .class, #id
                        if (c == '*')
                        {
                            i++; // wildcard — keep Tag == null to mean "any"
                            continue;
                        }
                        if (char.IsLetterOrDigit(c) || c == '-')
                        {
                            int start = i;
                            while (i < sel.Length && (char.IsLetterOrDigit(sel[i]) || sel[i] == '-')) i++;
                            if (current.Tag == null) current.Tag = sel.Substring(start, i - start).ToLowerInvariant();
                            continue;
                        }
                        if (c == ':')
                        {
                            i++; if (i < sel.Length && sel[i] == ':') i++; // ignore pseudo-elements
                            int nstart = i;
                            while (i < sel.Length && (char.IsLetterOrDigit(sel[i]) || sel[i] == '-')) i++;
                            var pname = sel.Substring(nstart, Math.Max(0, i - nstart));
                            string arg = null;
                            CssSelector.Part notInner = null;
                            if (i < sel.Length && sel[i] == '(')
                            {
                                int depth = 1; i++;
                                int astart = i;
                                while (i < sel.Length && depth > 0)
                                { if (sel[i] == '(') depth++; else if (sel[i] == ')') depth--; i++; }
                                int aend = i - 1; if (aend >= astart) arg = sel.Substring(astart, aend - astart).Trim();
                                if (string.Equals(pname, "not", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(arg))
                                {
                                    try
                                    {
                                        var innerSel = ParseSelector(arg);
                                        if (innerSel != null && innerSel.Parts.Count == 1) notInner = innerSel.Parts[0];
                                    }
                                    catch { }
                                }
                            }
                            current.Pseudos.Add(new CssSelector.Pseudo { Name = pname, Arg = arg, NotInner = notInner });
                            continue;
                        }
                        if (c == '.')
                        {
                            i++; int start = i;
                            while (i < sel.Length && (char.IsLetterOrDigit(sel[i]) || sel[i] == '-' || sel[i] == '_')) i++;
                            if (i > start) current.Classes.Add(sel.Substring(start, i - start));
                            continue;
                        }
                        if (c == '#')
                        {
                            i++; int start = i;
                            while (i < sel.Length && (char.IsLetterOrDigit(sel[i]) || sel[i] == '-' || sel[i] == '_')) i++;
                            if (i > start) current.Id = sel.Substring(start, i - start);
                            continue;
                        }

                        // anything else — fallback
                        return makeFallback(sel);
                    }
                }

                return s;
            }
            catch
            {
                return makeFallback(sel);
            }
        }
    }

    // ---------------- Computed styles (subset) ----------------
    // PUBLIC so DomBasicRenderer.ComputedStyles is not "more visible" than its type
    public sealed class CssComputed
    {
        public readonly Dictionary<string, string> Map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public Windows.UI.Xaml.Thickness Margin, Padding, BorderThickness;
        public Windows.UI.Xaml.Media.Brush Background, BorderBrush, Foreground;
        public double? FontSize;
        public Windows.UI.Text.FontWeight? FontWeight;
        public Windows.UI.Text.FontStyle? FontStyle;
        public Windows.UI.Xaml.Media.FontFamily FontFamily;
        public Windows.UI.Xaml.TextAlignment? TextAlign;
        public string Display; // "block" (default), "inline", "none"
        public Windows.UI.Xaml.CornerRadius BorderRadius; // 0 = none
        public string Overflow; // e.g., hidden, visible
        public string Position; // e.g., static, absolute, relative
        public double? Left; // px
        public double? Top;  // px
        public double? Right; // px
        public double? Bottom; // px
        public int? ZIndex;
        public double? Width; // px
        public double? Height; // px
        public double? MinWidth; // px
        public double? MaxWidth; // px
        public double? MinHeight; // px
        public double? MaxHeight; // px
    }

    public static class StyleComputer
    {
        // Replace C# tuple usage with a simple class to keep WP8.1 compiler happy
        private sealed class CatalogItem
        {
            public CssSelector Selector;
            public CssDecl Decl;
            public int SourceIndex;
            public int SourceOrder;
        }

        private sealed class Applier
        {
            public CssDecl Decl;
            public int Specificity;
            public bool Important;
            public int SourceIndex;
            public int SourceOrder;
        }

        public static Dictionary<LiteElement, CssComputed> Build(LiteElement root, IEnumerable<CssStylesheet> sheets)
        {
            var map = new Dictionary<LiteElement, CssComputed>();
            if (root == null || sheets == null) return map;

            // Flatten all rules into a catalog
            var catalog = new List<CatalogItem>();
            foreach (var sh in sheets)
            {
                for (int ri = 0; ri < sh.Rules.Count; ri++)
                {
                    var r = sh.Rules[ri];
                    for (int si = 0; si < r.Selectors.Count; si++)
                    {
                        var sel = r.Selectors[si];
                        for (int di = 0; di < r.Decls.Count; di++)
                        {
                            var d = r.Decls[di];
                            catalog.Add(new CatalogItem
                            {
                                Selector = sel,
                                Decl = d,
                                SourceIndex = sh.SourceIndex,
                                SourceOrder = r.SourceOrder
                            });
                        }
                    }
                }
            }

            // Walk DOM in document order
            foreach (var el in root.Descendants())
            {
                if (el.IsText) continue;

                var winners = new Dictionary<string, Applier>(StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < catalog.Count; i++)
                {
                    var item = catalog[i];
                    if (!item.Selector.Matches(el)) continue;

                    int spec = item.Selector.Specificity;
                    string key = item.Decl.Name;

                    Applier current;
                    if (!winners.TryGetValue(key, out current))
                    {
                        winners[key] = new Applier
                        {
                            Decl = item.Decl,
                            Specificity = spec,
                            Important = item.Decl.Important,
                            SourceIndex = item.SourceIndex,
                            SourceOrder = item.SourceOrder
                        };
                        continue;
                    }

                    if (Compare(current, spec, item.Decl.Important, item.SourceIndex, item.SourceOrder) < 0)
                    {
                        winners[key] = new Applier
                        {
                            Decl = item.Decl,
                            Specificity = spec,
                            Important = item.Decl.Important,
                            SourceIndex = item.SourceIndex,
                            SourceOrder = item.SourceOrder
                        };
                    }
                }

                // Inline style overrides (highest specificity, but !important still wins)
                if (el.Attr != null)
                {
                    string style;
                    if (el.Attr.TryGetValue("style", out style) && !string.IsNullOrWhiteSpace(style))
                    {
                        var dict = DomBasicRenderer_ParseInline(style);
                        foreach (var kv in dict)
                        {
                            Applier cur;
                            if (!winners.TryGetValue(kv.Key, out cur))
                            {
                                winners[kv.Key] = new Applier
                                {
                                    Decl = new CssDecl { Name = kv.Key, Value = kv.Value, Important = false },
                                    Specificity = 1000,
                                    Important = false,
                                    SourceIndex = int.MaxValue,
                                    SourceOrder = int.MaxValue
                                };
                            }
                            else
                            {
                                if (Compare(cur, 1000, false, int.MaxValue, int.MaxValue) < 0)
                                {
                                    winners[kv.Key] = new Applier
                                    {
                                        Decl = new CssDecl { Name = kv.Key, Value = kv.Value, Important = false },
                                        Specificity = 1000,
                                        Important = false,
                                        SourceIndex = int.MaxValue,
                                        SourceOrder = int.MaxValue
                                    };
                                }
                            }
                        }
                    }
                }

                var comp = new CssComputed();
                foreach (var w in winners.Values)
                    comp.Map[w.Decl.Name] = w.Decl.Value;
                // Resolve custom properties (var()) before normalization so normalized values see resolved results
                ResolveCustomProperties(comp, el, map);
                Normalize(comp);
                map[el] = comp;
            }

            return map;
        }

        private static void ResolveCustomProperties(CssComputed comp, LiteElement el, Dictionary<LiteElement, CssComputed> map)
        {
            if (comp == null || comp.Map == null) return;

            // Helper to lookup a custom property (--name) walking up the DOM if needed
            Func<string, string> lookup = delegate (string name)
            {
                // current element first
                string v;
                if (comp.Map.TryGetValue(name, out v) && v != null) return v;
                // then ancestors
                var p = el.Parent;
                while (p != null)
                {
                    CssComputed pc;
                    if (map.TryGetValue(p, out pc) && pc != null)
                    {
                        if (pc.Map.TryGetValue(name, out v) && v != null) return v;
                    }
                    p = p.Parent;
                }
                return null;
            };

            // Resolve var() occurrences in all values in comp.Map
            var keys = new List<string>(comp.Map.Keys);
            foreach (var k in keys)
            {
                var val = comp.Map[k];
                if (string.IsNullOrEmpty(val)) continue;
                string resolved = ResolveVarsInValue(val, lookup, 10);
                if (resolved != val) comp.Map[k] = resolved;
            }
        }

        private static string ResolveVarsInValue(string value, Func<string, string> lookup, int depth)
        {
            if (depth <= 0 || string.IsNullOrEmpty(value)) return value;
            var s = value;
            int idx = s.IndexOf("var(", StringComparison.Ordinal);
            if (idx < 0) return s;
            var sb = new System.Text.StringBuilder();
            int pos = 0;
            while (pos < s.Length)
            {
                int vi = s.IndexOf("var(", pos, StringComparison.Ordinal);
                if (vi < 0) { sb.Append(s.Substring(pos)); break; }
                sb.Append(s.Substring(pos, vi - pos));
                int open = vi + 4;
                int depthPar = 1;
                int j = open;
                while (j < s.Length && depthPar > 0)
                {
                    if (s[j] == '(') depthPar++; else if (s[j] == ')') depthPar--;
                    j++;
                }
                if (depthPar != 0) { sb.Append(s.Substring(vi)); break; }
                var inner = s.Substring(open, j - open - 1).Trim();
                // inner is like --name or --name, fallback
                string varName = inner;
                string fallback = null;
                int comma = inner.IndexOf(',');
                if (comma >= 0)
                {
                    varName = inner.Substring(0, comma).Trim();
                    fallback = inner.Substring(comma + 1).Trim();
                }
                string looked = null;
                if (!string.IsNullOrEmpty(varName)) looked = lookup(varName);
                if (looked == null)
                {
                    if (!string.IsNullOrEmpty(fallback)) looked = ResolveVarsInValue(fallback, lookup, depth - 1);
                }
                if (looked == null) looked = string.Empty; // unset -> empty per CSS spec
                sb.Append(looked);
                pos = j;
            }
            var outv = sb.ToString();
            // If more var() present, recurse with reduced depth
            if (outv.IndexOf("var(", StringComparison.Ordinal) >= 0) return ResolveVarsInValue(outv, lookup, depth - 1);
            return outv;
        }

        private static int Compare(Applier cur, int spec, bool important, int srcIdx, int srcOrd)
        {
            // Return <0 if the "new" should win over current
            if (important != cur.Important) return important ? 1 : -1;
            if (spec != cur.Specificity) return spec > cur.Specificity ? 1 : -1;
            if (srcIdx != cur.SourceIndex) return srcIdx > cur.SourceIndex ? 1 : -1;
            if (srcOrd != cur.SourceOrder) return srcOrd > cur.SourceOrder ? 1 : -1;
            return -1;
        }

        // ------- Normalization (re-uses DomBasicRenderer conventions) -------
        private static void Normalize(CssComputed c)
        {
            string v;

            if (c.Map.TryGetValue("display", out v)) c.Display = v.Trim().ToLowerInvariant();

            if (c.Map.TryGetValue("font-size", out v))
            {
                double px;
                if (DomBasicRenderer_TryPx(v, out px)) c.FontSize = px;
            }
            if (c.Map.TryGetValue("font-weight", out v))
            {
                if (string.Equals(v.Trim(), "bold", StringComparison.OrdinalIgnoreCase))
                    c.FontWeight = Windows.UI.Text.FontWeights.Bold;
            }
            if (c.Map.TryGetValue("font-style", out v))
            {
                if (string.Equals(v.Trim(), "italic", StringComparison.OrdinalIgnoreCase))
                    c.FontStyle = Windows.UI.Text.FontStyle.Italic;
            }
            if (c.Map.TryGetValue("font-family", out v))
            {
                try
                {
                    var ff = FirstFontFamilyToken(v);
                    if (!string.IsNullOrWhiteSpace(ff)) c.FontFamily = new Windows.UI.Xaml.Media.FontFamily(ff);
                }
                catch { }
            }
            if (c.Map.TryGetValue("text-align", out v))
            {
                var t = v.Trim().ToLowerInvariant();
                if (t == "center") c.TextAlign = Windows.UI.Xaml.TextAlignment.Center;
                else if (t == "right") c.TextAlign = Windows.UI.Xaml.TextAlignment.Right;
                else if (t == "justify") c.TextAlign = Windows.UI.Xaml.TextAlignment.Justify;
                else c.TextAlign = Windows.UI.Xaml.TextAlignment.Left;
            }
            if (c.Map.TryGetValue("color", out v))
                c.Foreground = DomBasicRenderer_TryBrush(v);

            if (c.Map.TryGetValue("background", out v) || c.Map.TryGetValue("background-color", out v))
                c.Background = DomBasicRenderer_TryBrush(v);

            // margins / padding
            if (c.Map.TryGetValue("margin", out v))
                DomBasicRenderer_TryThickness(v, out c.Margin);
            ApplyEdge(ref c.Margin, c.Map, "margin-top", "margin-right", "margin-bottom", "margin-left");

            if (c.Map.TryGetValue("padding", out v))
                DomBasicRenderer_TryThickness(v, out c.Padding);
            ApplyEdge(ref c.Padding, c.Map, "padding-top", "padding-right", "padding-bottom", "padding-left");

            // --- border shorthand (very small subset: width + color in any order) ---
            if (c.Map.TryGetValue("border", out v))
            {
                var parts = v.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                for (int k = 0; k < parts.Length; k++)
                {
                    double wpx;
                    if (DomBasicRenderer_TryPx(parts[k], out wpx))
                        c.BorderThickness = new Windows.UI.Xaml.Thickness(wpx);
                    else
                    {
                        var b = DomBasicRenderer_TryBrush(parts[k]);
                        if (b != null) c.BorderBrush = b;
                    }
                }
            }

            // borders (longhands; override shorthand if present)
            if (c.Map.TryGetValue("border-width", out v))
            {
                double px;
                if (DomBasicRenderer_TryPx(v, out px)) c.BorderThickness = new Windows.UI.Xaml.Thickness(px);
            }
            if (c.Map.TryGetValue("border-color", out v))
                c.BorderBrush = DomBasicRenderer_TryBrush(v);
            // border-radius (subset: up to 4 values, px only; ignores slash syntax)
            if (c.Map.TryGetValue("border-radius", out v))
            {
                c.BorderRadius = ParseCornerRadius(v);
            }
            else
            {
                // longhands
                double tl = 0, tr = 0, br = 0, bl = 0; bool any = false; double pxTmp;
                if (c.Map.TryGetValue("border-top-left-radius", out v) && DomBasicRenderer_TryPx(v, out pxTmp)) { tl = pxTmp; any = true; }
                if (c.Map.TryGetValue("border-top-right-radius", out v) && DomBasicRenderer_TryPx(v, out pxTmp)) { tr = pxTmp; any = true; }
                if (c.Map.TryGetValue("border-bottom-right-radius", out v) && DomBasicRenderer_TryPx(v, out pxTmp)) { br = pxTmp; any = true; }
                if (c.Map.TryGetValue("border-bottom-left-radius", out v) && DomBasicRenderer_TryPx(v, out pxTmp)) { bl = pxTmp; any = true; }
                if (any) c.BorderRadius = new Windows.UI.Xaml.CornerRadius(tl, tr, br, bl);
            }

            // overflow & positioning
            if (c.Map.TryGetValue("overflow", out v)) c.Overflow = (v ?? "").Trim().ToLowerInvariant();
            if (c.Map.TryGetValue("position", out v)) c.Position = (v ?? "").Trim().ToLowerInvariant();
            double off;
            if (c.Map.TryGetValue("left", out v) && DomBasicRenderer_TryPx(v, out off)) c.Left = off;
            if (c.Map.TryGetValue("top", out v) && DomBasicRenderer_TryPx(v, out off)) c.Top = off;
            if (c.Map.TryGetValue("right", out v) && DomBasicRenderer_TryPx(v, out off)) c.Right = off;
            if (c.Map.TryGetValue("bottom", out v) && DomBasicRenderer_TryPx(v, out off)) c.Bottom = off;
            int zi;
            if (c.Map.TryGetValue("z-index", out v) && int.TryParse((v ?? "").Trim(), out zi)) c.ZIndex = zi;

            // width/height (px-only normalization)
            double dv;
            if (c.Map.TryGetValue("width", out v) && DomBasicRenderer_TryPx(v, out dv)) c.Width = dv;
            if (c.Map.TryGetValue("height", out v) && DomBasicRenderer_TryPx(v, out dv)) c.Height = dv;
            if (c.Map.TryGetValue("min-width", out v) && DomBasicRenderer_TryPx(v, out dv)) c.MinWidth = dv;
            if (c.Map.TryGetValue("max-width", out v) && DomBasicRenderer_TryPx(v, out dv)) c.MaxWidth = dv;
            if (c.Map.TryGetValue("min-height", out v) && DomBasicRenderer_TryPx(v, out dv)) c.MinHeight = dv;
            if (c.Map.TryGetValue("max-height", out v) && DomBasicRenderer_TryPx(v, out dv)) c.MaxHeight = dv;
        }

        // (moved to CssParser for visibility)


        private static void ApplyEdge(ref Windows.UI.Xaml.Thickness th,
                                      Dictionary<string, string> map,
                                      string top, string right, string bottom, string left)
        {
            string v; double px;
            if (map.TryGetValue(top, out v) && DomBasicRenderer_TryPx(v, out px)) th.Top = px;
            if (map.TryGetValue(right, out v) && DomBasicRenderer_TryPx(v, out px)) th.Right = px;
            if (map.TryGetValue(bottom, out v) && DomBasicRenderer_TryPx(v, out px)) th.Bottom = px;
            if (map.TryGetValue(left, out v) && DomBasicRenderer_TryPx(v, out px)) th.Left = px;
        }

        private static Windows.UI.Xaml.CornerRadius ParseCornerRadius(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return new Windows.UI.Xaml.CornerRadius(0);
            // ignore elliptical syntax after '/'
            var part = s.Split('/')[0];
            var tokens = part.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            Func<string, double> px = (t) =>
            {
                double v; if (DomBasicRenderer_TryPx(t, out v)) return v; return 0;
            };
            if (tokens.Length == 1)
            {
                var a = px(tokens[0]);
                return new Windows.UI.Xaml.CornerRadius(a);
            }
            if (tokens.Length == 2)
            {
                var a = px(tokens[0]); var b = px(tokens[1]);
                // CSS: 2 values => tl=br=a, tr=bl=b
                return new Windows.UI.Xaml.CornerRadius(a, b, a, b);
            }
            if (tokens.Length == 3)
            {
                var a = px(tokens[0]); var b = px(tokens[1]); var c = px(tokens[2]);
                // tl=a, tr=bl=b, br=c
                return new Windows.UI.Xaml.CornerRadius(a, b, c, b);
            }
            // 4 or more
            var tl = px(tokens[0]);
            var tr = px(tokens[1]);
            var br = px(tokens[2]);
            var bl = px(tokens[3]);
            return new Windows.UI.Xaml.CornerRadius(tl, tr, br, bl);
        }

        private static string FirstFontFamilyToken(string value)
        {
            // font-family: Takes first usable family, trimming quotes and whitespace
            if (string.IsNullOrWhiteSpace(value)) return null;
            var parts = value.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                var p = parts[i].Trim().Trim('\'','\"');
                if (!string.IsNullOrWhiteSpace(p)) return p;
            }
            return null;
        }

        // ---- Helper shims (copied to avoid making DomBasicRenderer methods public)
        private static bool DomBasicRenderer_TryPx(string s, out double px)
        {
            px = 0;
            if (string.IsNullOrWhiteSpace(s)) return false;
            s = s.Trim().ToLowerInvariant();
            // px
            if (s.EndsWith("px")) { double v; if (double.TryParse(s.Substring(0, s.Length - 2), out v)) { px = v; return true; } }
            // rem/em (approximate at 16px base due to context limits)
            if (s.EndsWith("rem")) { double v; if (double.TryParse(s.Substring(0, s.Length - 3), out v)) { px = v * 16.0; return true; } }
            if (s.EndsWith("em")) { double v; if (double.TryParse(s.Substring(0, s.Length - 2), out v)) { px = v * 16.0; return true; } }
            // unitless -> px
            double vv; if (double.TryParse(s, out vv)) { px = vv; return true; }
            return false;
        }

        private static bool DomBasicRenderer_TryThickness(string s, out Windows.UI.Xaml.Thickness th)
        {
            th = new Windows.UI.Xaml.Thickness(0);
            if (string.IsNullOrWhiteSpace(s)) return false;
            var parts = s.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);

            Func<string, double> px = delegate (string p)
            {
                double v = 0;
                if (string.IsNullOrWhiteSpace(p)) return 0;
                p = p.Trim().ToLowerInvariant();
                if (p.EndsWith("px")) p = p.Substring(0, p.Length - 2);
                else if (p.EndsWith("rem")) { var tmp = p.Substring(0, p.Length - 3); double dv; if (double.TryParse(tmp, out dv)) return dv * 16.0; }
                else if (p.EndsWith("em")) { var tmp = p.Substring(0, p.Length - 2); double dv; if (double.TryParse(tmp, out dv)) return dv * 16.0; }
                double.TryParse(p, out v);
                return v;
            };

            if (parts.Length == 1) { var a = px(parts[0]); th = new Windows.UI.Xaml.Thickness(a); return true; }
            if (parts.Length == 2) { var a = px(parts[0]); var b = px(parts[1]); th = new Windows.UI.Xaml.Thickness(b, a, b, a); return true; }
            if (parts.Length == 3) { var t = px(parts[0]); var x = px(parts[1]); var b = px(parts[2]); th = new Windows.UI.Xaml.Thickness(x, t, x, b); return true; }
            if (parts.Length >= 4) { var top = px(parts[0]); var right = px(parts[1]); var bottom = px(parts[2]); var left = px(parts[3]); th = new Windows.UI.Xaml.Thickness(left, top, right, bottom); return true; }
            return false;
        }

        private static Windows.UI.Xaml.Media.Brush DomBasicRenderer_TryBrush(string css)
        {
            if (string.IsNullOrWhiteSpace(css)) return null;
            css = css.Trim();
            try
            {
                if (css.StartsWith("#"))
                {
                    css = css.TrimStart('#');
                    byte a = 0xFF, r = 0, g = 0, b = 0;
                    if (css.Length == 6)
                    {
                        r = Convert.ToByte(css.Substring(0, 2), 16);
                        g = Convert.ToByte(css.Substring(2, 2), 16);
                        b = Convert.ToByte(css.Substring(4, 2), 16);
                    }
                    else if (css.Length == 8)
                    {
                        a = Convert.ToByte(css.Substring(0, 2), 16);
                        r = Convert.ToByte(css.Substring(2, 2), 16);
                        g = Convert.ToByte(css.Substring(4, 2), 16);
                        b = Convert.ToByte(css.Substring(6, 2), 16);
                    }
                    return new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(a, r, g, b));
                }

                string name = css.ToLowerInvariant();

                // rgb/rgba
                if (name.StartsWith("rgb(") || name.StartsWith("rgba("))
                {
                    var inside = name.Substring(name.IndexOf('(') + 1).TrimEnd(')');
                    var parts = inside.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 1) parts = inside.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);

                    try
                    {
                        if (parts.Length >= 3)
                        {
                            Func<string, double> parseChannel = (str) =>
                            {
                                var s = str.Trim();
                                if (s.EndsWith("%"))
                                {
                                    double p; if (double.TryParse(s.TrimEnd('%'), out p)) return Math.Max(0, Math.Min(255, p / 100.0 * 255.0));
                                }
                                double v; if (double.TryParse(s, out v))
                                {
                                    if (v >= 0 && v <= 1) return v * 255.0;
                                    return Math.Max(0, Math.Min(255, v));
                                }
                                return 0.0;
                            };

                            double rd = parseChannel(parts[0]);
                            double gd = parseChannel(parts[1]);
                            double bd = parseChannel(parts[2]);
                            double ad = 1.0;
                            if (parts.Length >= 4)
                            {
                                var aStr = parts[3].Trim();
                                if (aStr.EndsWith("%")) { double ap; if (double.TryParse(aStr.TrimEnd('%'), out ap)) ad = Math.Max(0, Math.Min(1, ap / 100.0)); }
                                else { double ap; if (double.TryParse(aStr, out ap)) ad = Math.Max(0, Math.Min(1, ap)); }
                            }

                            byte ab = (byte)Math.Max(0, Math.Min(255, (int)(ad * 255)));
                            return new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(ab, (byte)rd, (byte)gd, (byte)bd));
                        }
                    }
                    catch { }
                }

                // hsl/hsla
                if (name.StartsWith("hsl(") || name.StartsWith("hsla("))
                {
                    var inside = name.Substring(name.IndexOf('(') + 1).TrimEnd(')');
                    inside = inside.Replace("/", " ").Replace(",", " ");
                    var parts = inside.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    try
                    {
                        if (parts.Length >= 3)
                        {
                            double h = 0, s = 0, l = 0, a = 1.0;
                            var hs = parts[0].Trim();
                            if (hs.EndsWith("deg")) hs = hs.Substring(0, hs.Length - 3);
                            double.TryParse(hs, out h);
                            var sp = parts[1].Trim(); var lp = parts[2].Trim();
                            if (sp.EndsWith("%")) double.TryParse(sp.TrimEnd('%'), out s); else double.TryParse(sp, out s);
                            if (lp.EndsWith("%")) double.TryParse(lp.TrimEnd('%'), out l); else double.TryParse(lp, out l);
                            s = Math.Max(0, Math.Min(100, s)) / 100.0; l = Math.Max(0, Math.Min(100, l)) / 100.0;

                            if (parts.Length >= 4)
                            {
                                var ap = parts[3].Trim();
                                if (ap.EndsWith("%")) { double apv; if (double.TryParse(ap.TrimEnd('%'), out apv)) a = Math.Max(0, Math.Min(1, apv / 100.0)); }
                                else { double apv; if (double.TryParse(ap, out apv)) a = Math.Max(0, Math.Min(1, apv)); }
                            }

                            double c = (1.0 - Math.Abs(2.0 * l - 1.0)) * s;
                            double hh = (h % 360 + 360) % 360;
                            double x = c * (1.0 - Math.Abs((hh / 60.0) % 2 - 1.0));
                            double m = l - c / 2.0;
                            double r1 = 0, g1 = 0, b1 = 0;
                            if (hh < 60) { r1 = c; g1 = x; b1 = 0; }
                            else if (hh < 120) { r1 = x; g1 = c; b1 = 0; }
                            else if (hh < 180) { r1 = 0; g1 = c; b1 = x; }
                            else if (hh < 240) { r1 = 0; g1 = x; b1 = c; }
                            else if (hh < 300) { r1 = x; g1 = 0; b1 = c; }
                            else { r1 = c; g1 = 0; b1 = x; }

                            byte rr = (byte)Math.Max(0, Math.Min(255, (int)((r1 + m) * 255.0)));
                            byte gg = (byte)Math.Max(0, Math.Min(255, (int)((g1 + m) * 255.0)));
                            byte bb = (byte)Math.Max(0, Math.Min(255, (int)((b1 + m) * 255.0)));
                            byte aa = (byte)Math.Max(0, Math.Min(255, (int)(a * 255)));
                            return new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(aa, rr, gg, bb));
                        }
                    }
                    catch { }
                }

                // common named colors
                if (name == "transparent") return new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Colors.Transparent);
                if (name == "currentcolor") return null;
                if (name == "black") return new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Colors.Black);
                if (name == "white") return new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Colors.White);
                if (name == "gray") return new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Colors.Gray);
                if (name == "grey") return new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Colors.Gray);
                if (name == "lightgray" || name == "lightgrey") return new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Colors.LightGray);
                if (name == "red") return new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Colors.Red);
                if (name == "green") return new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Colors.Green);
                if (name == "blue") return new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Colors.Blue);
                if (name == "dodgerblue") return new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Colors.DodgerBlue);
            }
            catch { }
            return null;
        }


        private static Dictionary<string, string> DomBasicRenderer_ParseInline(string style)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var parts = style.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                var part = parts[i];
                var kv = part.Split(new[] { ':' }, 2);
                if (kv.Length == 2)
                {
                    var k = kv[0].Trim().ToLowerInvariant();
                    var v = kv[1].Trim();
                    if (!dict.ContainsKey(k)) dict[k] = v;
                }
            }
            return dict;
        }
    }
}


