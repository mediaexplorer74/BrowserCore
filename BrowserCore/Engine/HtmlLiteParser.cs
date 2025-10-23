using System;
using System.Text;
using System.Collections.Generic;
using System.Globalization;

namespace BrowserCore.Engine
{
    /// <summary>
    /// Extremely small, fault-tolerant HTML-ish parser that produces a LiteElement tree.
    /// It is intentionally permissive and single-pass to keep allocations low for UWP.
    /// </summary>
    public class HtmlLiteParser
    {
        private readonly string _html;
        private int _i;
        private readonly int _n;

        public HtmlLiteParser(string html)
        {
            _html = html ?? "";
            _n = _html.Length;
            _i = 0;
        }

        public LiteElement Parse()
        {
            var doc = new LiteElement("#document");
            var stack = new Stack<LiteElement>();
            stack.Push(doc);

            while (!Eof())
            {
                if (Peek() == '<')
                {
                    // Comments <!-- ... -->
                    if (TryMatch("<!--")) { SkipHtmlOrConditionalComment(); continue; }

                    // CDATA (rare in HTML, common in SVG/XML islands)
                    if (TryMatch("<![CDATA[")) { AppendText(stack.Peek(), ReadUntil("]]>")); continue; }

                    // DOCTYPE or declarations <! ... >
                    if (TryMatch("<!")) { SkipDeclaration(); continue; }

                    // Processing instructions <?xml ...?> or custom <? ... ?>
                    if (TryMatch("<?")) { SkipUntil("?>"); continue; }

                    // End tag </tag>
                    if (TryMatch("</"))
                    {
                        var endTag = ReadTagNameLower();
                        SkipWs();
                        // optional '>'
                        if (!Eof() && Peek() == '>') _i++;

                        // Unwind to matching start tag (tolerant)
                        while (stack.Count > 1)
                        {
                            var top = stack.Pop();
                            if (string.Equals(top.Tag, endTag, StringComparison.OrdinalIgnoreCase))
                                break;
                        }
                        continue;
                    }

                    // Start tag <tag ...>
                    if (TryMatch("<"))
                    {
                        var tag = ReadTagNameLower();
                        if (tag.Length == 0)
                        {
                            // malformed "<"; treat as text
                            AppendText(stack.Peek(), "<");
                            continue;
                        }

                        var elem = new LiteElement(tag);

                        // Attributes
                        while (!Eof())
                        {
                            SkipWs();
                            var p = Peek();
                            if (p == '>' || p == '/' || p == '\0') break;

                            string name, value;
                            ReadAttribute(out name, out value);
                            if (!string.IsNullOrEmpty(name))
                                elem.Attr[name] = value ?? "";
                            else
                                break; // stop on malformed noise to avoid infinite loop
                        }

                        // Self-closing syntax or void tag
                        bool selfClosing = false;
                        SkipWs();
                        if (Peek() == '/')
                        {
                            // consume optional "/>"
                            selfClosing = true;
                            _i++;
                            if (Peek() == '>') _i++;
                        }
                        else if (Peek() == '>')
                        {
                            _i++;
                        }
                        else
                        {
                            // Missing '>' – best effort recovery
                            // Consume until next '>' or '<' to avoid deadlock
                            while (!Eof() && Peek() != '>' && Peek() != '<') _i++;
                            if (!Eof() && Peek() == '>') _i++;
                        }

                        // Attach to tree
                        stack.Peek().Append(elem);

                        // Raw text elements
                        if (IsRawText(tag))
                        {
                            var raw = ReadRawElementBody(tag);
                            if (!string.IsNullOrEmpty(raw))
                                elem.Append(new LiteElement("#text") { Text = raw });
                            continue;
                        }

                        // Void or self-closing => do not push
                        if (selfClosing || LiteDomUtil.IsVoid(tag))
                            continue;

                        // Non-void normal element => push
                        stack.Push(elem);
                        continue;
                    }
                }

                // Plain text node
                var text = ReadText();
                if (!string.IsNullOrEmpty(text))
                    stack.Peek().Append(new LiteElement("#text") { Text = DecodeEntities(text) });
            }

            return doc;
        }

        // -------------------- Core helpers --------------------

        private static bool IsRawText(string tag)
        {
            // Treat <script>, <style>, and <textarea> as raw containers.
            // (HTML spec: script/style = RAWTEXT; textarea = RCDATA – good enough for our renderer)
            return tag.Equals("script", StringComparison.OrdinalIgnoreCase)
                || tag.Equals("style", StringComparison.OrdinalIgnoreCase)
                || tag.Equals("textarea", StringComparison.OrdinalIgnoreCase);
        }

        private void SkipHtmlOrConditionalComment()
        {
            // Handle <!-- ... --> and IE conditional comments <!--[if ...]> ... <![endif]-->
            // We search for "-->" first; if not found, eat to EOF.
            var end = _html.IndexOf("-->", _i, StringComparison.Ordinal);
            if (end >= 0)
            {
                _i = end + 3;
                return;
            }
            _i = _n; // malformed, bail out
        }

        private void SkipDeclaration()
        {
            // We already consumed "<!".
            // Skip until the next '>' (handles <!DOCTYPE …>, <!---->, and other decls).
            while (!Eof() && Peek() != '>') _i++;
            if (!Eof()) _i++; // consume '>'
        }

        private void SkipUntil(string terminal)
        {
            var idx = _html.IndexOf(terminal, _i, StringComparison.Ordinal);
            _i = idx >= 0 ? idx + terminal.Length : _n;
        }

        private string ReadUntil(string terminal)
        {
            var idx = _html.IndexOf(terminal, _i, StringComparison.Ordinal);
            if (idx < 0)
            {
                var s = _html.Substring(_i);
                _i = _n;
                return s;
            }
            var result = _html.Substring(_i, idx - _i);
            _i = idx + terminal.Length;
            return result;
        }

        private string ReadRawElementBody(string tag)
        {
            // For raw containers we copy everything until the exact closing tag.
            // Case-insensitive; allows attributes on closing tag as browsers do.
            var close = "</" + tag;
            var start = _i;
            while (true)
            {
                var idx = _html.IndexOf(close, start, StringComparison.OrdinalIgnoreCase);
                if (idx < 0)
                {
                    // no close tag – return remainder
                    var s = _html.Substring(_i);
                    _i = _n;
                    return s;
                }

                var result = _html.Substring(_i, idx - _i);
                _i = idx;

                // consume "</tag" ... up to '>'
                _i += 2 + tag.Length;
                while (!Eof() && Peek() != '>') _i++;
                if (!Eof()) _i++;
                return result;
            }
        }

        private string ReadText()
        {
            var st = _i;
            while (!Eof() && Peek() != '<') _i++;
            return _i > st ? _html.Substring(st, _i - st) : null;
        }

        private void ReadAttribute(out string name, out string value)
        {
            name = ReadAttrName();
            value = null;
            if (string.IsNullOrEmpty(name)) return;

            SkipWs();
            if (Peek() == '=')
            {
                _i++;
                SkipWs();
                value = ReadAttrValue();
                return;
            }

            // Boolean attribute → presence implies attribute name as value
            value = name;
        }

        private string ReadAttrName()
        {
            var sb = new StringBuilder();
            while (!Eof())
            {
                var c = Peek();
                if (char.IsWhiteSpace(c) || c == '=' || c == '>' || c == '/' || c == '\0') break;
                sb.Append(c);
                _i++;
            }
            return sb.Length == 0 ? "" : sb.ToString().ToLowerInvariant();
        }

        private string ReadAttrValue()
        {
            if (Eof()) return "";

            var c = Peek();
            if (c == '"' || c == '\'')
            {
                var q = c; _i++;
                var st = _i;
                while (!Eof() && Peek() != q) _i++;
                var s = _html.Substring(st, Math.Max(0, _i - st));
                if (!Eof()) _i++; // consume closing quote
                return DecodeEntities(s);
            }

            // Unquoted
            var start = _i;
            while (!Eof())
            {
                var ch = Peek();
                if (char.IsWhiteSpace(ch) || ch == '>' || ch == '/' || ch == '\0') break;
                _i++;
            }
            var raw = _html.Substring(start, _i - start);
            return DecodeEntities(raw);
        }

        private string ReadTagNameLower()
        {
            SkipWs();
            var st = _i;
            while (!Eof())
            {
                var c = Peek();
                if (char.IsWhiteSpace(c) || c == '>' || c == '/' || c == '\0') break;
                _i++;
            }
            return _i == st ? "" : _html.Substring(st, _i - st).ToLowerInvariant();
        }

        private void SkipWs()
        {
            while (!Eof() && char.IsWhiteSpace(Peek())) _i++;
        }

        private bool TryMatch(string s)
        {
            if (_i + s.Length > _n) return false;
            for (int k = 0; k < s.Length; k++)
                if (_html[_i + k] != s[k]) return false;
            _i += s.Length;
            return true;
        }

        private char Peek() => _i < _n ? _html[_i] : '\0';
        private bool Eof() => _i >= _n;

        // -------------------- Entities --------------------

        private static string DecodeEntities(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;

            // tiny named set (fast path)
            s = s.Replace("&lt;", "<")
                 .Replace("&gt;", ">")
                 .Replace("&amp;", "&")
                 .Replace("&quot;", "\"")
                 .Replace("&apos;", "'")
                 .Replace("&nbsp;", " ");

            // numeric &#...; and &#x...;
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '&' && i + 3 < s.Length && s[i + 1] == '#')
                {
                    int j = i + 2;
                    bool hex = false;
                    if (j < s.Length && (s[j] == 'x' || s[j] == 'X')) { hex = true; j++; }
                    int start = j;
                    while (j < s.Length && s[j] != ';') j++;
                    if (j < s.Length && j > start)
                    {
                        var num = s.Substring(start, j - start);
                        int code;
                        if ((!hex && int.TryParse(num, NumberStyles.Integer, CultureInfo.InvariantCulture, out code)) ||
                            (hex && int.TryParse(num, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code)))
                        {
                            try
                            {
                                // Clamp to BMP; this is a lightweight renderer.
                                if (code >= 0 && code <= 0x10FFFF)
                                {
                                    if (code <= 0xFFFF)
                                        sb.Append((char)code);
                                    else
                                    {
                                        // surrogate pair
                                        code -= 0x10000;
                                        sb.Append((char)(0xD800 + (code >> 10)));
                                        sb.Append((char)(0xDC00 + (code & 0x3FF)));
                                    }
                                }
                            }
                            catch { /* ignore ill-formed codepoints */ }
                            i = j; // jump past ';'
                            continue;
                        }
                    }
                }
                sb.Append(c);
            }
            return sb.ToString();
        }

        // -------------------- Utility --------------------

        private static void AppendText(LiteElement parent, string raw)
        {
            if (string.IsNullOrEmpty(raw)) return;
            parent.Append(new LiteElement("#text") { Text = raw });
        }
    }
}
