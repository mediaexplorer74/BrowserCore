using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Documents;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Foundation.Metadata;
using Windows.Storage.Streams;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;

namespace BrowserCore.Engine
{
    public class DomBasicRenderer
    {
        // Some event args types on WP8.1 don't expose Handled. Use reflection to set when available.
        private static void TrySetHandled(object e)
        {
            try
            {
                if (e == null) return;
                var t = e.GetType();
                System.Reflection.PropertyInfo p = null;
                try { p = t.GetRuntimeProperty("Handled"); } catch { }
                if (p == null)
                {
                    try { var ti = t.GetTypeInfo(); if (ti != null) p = ti.GetDeclaredProperty("Handled"); } catch { }
                }
                if (p != null && p.CanWrite && p.PropertyType == typeof(bool))
                {
                    try { p.SetValue(e, true); } catch { }
                }
            }
            catch { }
        }
        // ---------- Engine integration ----------
        public event Action<string> StatusMessage;
        public event Action<Uri> LinkLongPressed;
        public event EventHandler<FormSubmitEventArgs> FormSubmit;

        // These are still optional and respected by the renderer
        public Dictionary<LiteElement, CssComputed> ComputedStyles { get; set; }
        public JavaScriptEngine Js { get; set; }
        // Optional loader to fetch HTML for iframes or embedded documents
        public Func<Uri, Task<string>> HtmlLoader { get; set; }
        public Action<Uri, string> OnPost { get; set; }
        public Func<Uri, Task<IRandomAccessStream>> ImageLoader { get; set; }

        private static readonly string[] HiddenTags = { "script", "style", "head", "title", "meta", "link" };
        private Uri _baseUriForResources; // set during BuildAsync
        private readonly System.Collections.Generic.List<System.Tuple<FrameworkElement, CssComputed>> _pendingFixed = new System.Collections.Generic.List<System.Tuple<FrameworkElement, CssComputed>>();
        private Canvas _fixedOverlay;

        private static bool LooksSvg(Uri u) =>
            u != null && (u.AbsolutePath?.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) == true);

        // ---------- SVG reflection cache ----------
        private static readonly Type SvgType =
            Type.GetType("Windows.UI.Xaml.Media.Imaging.SvgImageSource, Windows, ContentType=WindowsRuntime");
        private static readonly MethodInfo SvgSetSourceAsync =
            SvgType?.GetRuntimeMethod("SetSourceAsync", new[] { typeof(IRandomAccessStream) });
        private static readonly PropertyInfo SvgUriSourceProp =
            SvgType?.GetRuntimeProperty("UriSource");

        // Sticky behavior: keep an element stuck to top when scrolled past its original position
        private void AttachStickyBehavior(FrameworkElement fe, CssComputed css)
        {
            if (fe == null) return;
            fe.Loaded += (s, e) =>
            {
                try
                {
                    var scroller = FindAncestorScrollViewer(fe);
                    if (scroller == null) return;
                    double top = css != null && css.Top.HasValue ? css.Top.Value : 0;
                    double bottom = css != null && css.Bottom.HasValue ? css.Bottom.Value : double.NaN;
                    // Compute original Y relative to scroller content
                    double originY = 0;
                    try
                    {
                        var content = scroller.Content as UIElement;
                        if (content != null)
                        {
                            var pt = fe.TransformToVisual(content).TransformPoint(new Windows.Foundation.Point(0, 0));
                            originY = pt.Y;
                        }
                    }
                    catch { }

                    var trans = fe.RenderTransform as TranslateTransform;
                    if (trans == null) { trans = new TranslateTransform(); fe.RenderTransform = trans; }

                    scroller.ViewChanged += (s2, e2) =>
                    {
                        try
                        {
                            var offset = scroller.VerticalOffset;
                            if (!double.IsNaN(bottom))
                            {
                                double vh = 0, eh = 0;
                                try { vh = scroller.ViewportHeight; } catch { }
                                try { eh = fe.ActualHeight; } catch { }
                                var targetBottom = offset + Math.Max(0, vh) - bottom;
                                var defaultBottom = originY + eh;
                                var desired = targetBottom - defaultBottom;
                                if (desired < 0) desired = 0;
                                trans.Y = desired;
                            }
                            else
                            {
                                var desired = offset - (originY - top);
                                if (desired < 0) desired = 0;
                                trans.Y = desired;
                            }
                        }
                        catch { }
                    };
                }
                catch { }
            };
        }

        private static ScrollViewer FindAncestorScrollViewer(FrameworkElement fe)
        {
            try
            {
                DependencyObject cur = fe;
                while (cur != null)
                {
                    var sv = cur as ScrollViewer; if (sv != null) return sv;
                    cur = Windows.UI.Xaml.Media.VisualTreeHelper.GetParent(cur);
                }
            }
            catch { }
            return null;
        }

        // Position element on a Canvas honoring left/top/right/bottom when possible.
        private static void PositionOnCanvas(FrameworkElement fe, CssComputed css, FrameworkElement relative)
        {
            if (fe == null) return;
            Action place = () =>
            {
                try
                {
                    double left = 0, top = 0;
                    double rw = 0, rh = 0, ew = 0, eh = 0;
                    try { if (relative != null) { rw = relative.ActualWidth; rh = relative.ActualHeight; } } catch { }
                    try { ew = fe.ActualWidth; eh = fe.ActualHeight; } catch { }

                    if (css != null)
                    {
                        // Helper to read px or % from raw map
                        Func<string, double?, double?, double> pxOrPercent = (name, container, elem) =>
                        {
                            try
                            {
                                string raw;
                                if (css.Map != null && css.Map.TryGetValue(name, out raw) && !string.IsNullOrWhiteSpace(raw))
                                {
                                    raw = raw.Trim();
                                    if (raw.EndsWith("%"))
                                    {
                                        double p; if (double.TryParse(raw.TrimEnd('%'), out p) && container.HasValue)
                                            return Math.Max(0, (p / 100.0) * container.Value);
                                    }
                                    double px; if (double.TryParse(raw.Replace("px", "").Trim(), out px)) return px;
                                }
                            }
                            catch { }
                            return double.NaN;
                        };

                        double l = double.NaN, r = double.NaN, t = double.NaN, b = double.NaN;
                        if (css.Left.HasValue) l = css.Left.Value; else l = pxOrPercent("left", rw, ew);
                        if (css.Right.HasValue) r = css.Right.Value; else r = pxOrPercent("right", rw, ew);
                        if (css.Top.HasValue) t = css.Top.Value; else t = pxOrPercent("top", rh, eh);
                        if (css.Bottom.HasValue) b = css.Bottom.Value; else b = pxOrPercent("bottom", rh, eh);

                        if (!double.IsNaN(l)) left = l;
                        else if (!double.IsNaN(r) && rw > 0 && ew > 0) left = Math.Max(0, rw - ew - r);

                        if (!double.IsNaN(t)) top = t;
                        else if (!double.IsNaN(b) && rh > 0 && eh > 0) top = Math.Max(0, rh - eh - b);
                    }

                    Canvas.SetLeft(fe, left);
                    Canvas.SetTop(fe, top);
                    if (css != null && css.ZIndex.HasValue) Canvas.SetZIndex(fe, css.ZIndex.Value);
                }
                catch { }
            };

            fe.Loaded += (s, e) => { try { place(); } catch { } };
            fe.SizeChanged += (s, e) => { try { place(); } catch { } };
            if (relative != null) relative.SizeChanged += (s, e) => { try { place(); } catch { } };
            place();
        }

        // ---------- Helpers: URLs, text ----------
        private static Uri ResolveUri(Uri baseUri, string href)
        {
            if (string.IsNullOrWhiteSpace(href)) return null;
            href = href.Trim();

            // protocol-relative //host/path
            if (href.StartsWith("//"))
            {
                try { return new Uri((baseUri?.Scheme ?? "https") + ":" + href); } catch { return null; }
            }

            Uri abs;
            if (Uri.TryCreate(href, UriKind.Absolute, out abs)) return abs;
            if (baseUri != null && Uri.TryCreate(baseUri, href, out abs)) return abs;
            return null;
        }

        private static string GatherText(LiteElement n)
        {
            if (n == null) return "";
            if (n.IsText) return n.Text ?? "";
            var sb = new System.Text.StringBuilder();
            foreach (var ch in n.Children)
            {
                if (!ch.IsText && HiddenTags.Contains(ch.Tag)) continue;
                sb.Append(GatherText(ch));
            }
            return sb.ToString();
        }

        // faster than Regex.Replace("\\s+"," ")
        private static string CollapseWs(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = WebUtility.HtmlDecode(s);

            bool inWs = false;
            var sb = new System.Text.StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                var c = s[i];
                if (char.IsWhiteSpace(c))
                {
                    if (!inWs) { sb.Append(' '); inWs = true; }
                }
                else { sb.Append(c); inWs = false; }
            }
            var res = sb.ToString();
            int start = 0, end = res.Length - 1;
            if (start <= end && res[start] == ' ') start++;
            if (end >= start && res[end] == ' ') end--;
            return (start == 0 && end == res.Length - 1) ? res : res.Substring(start, end - start + 1);
        }

        private static string DictGet(IDictionary<string, string> d, string key)
        {
            if (d == null) return null;
            string v; return d.TryGetValue(key, out v) ? v : null;
        }

        // Compose inline content as RichTextBlock Inlines for better fidelity (links, emphasis, breaks)
        private async void AppendInline(Paragraph para, LiteElement node, Uri baseUri, Action<Uri> onNavigate, string wsMode = null)
        {
            if (para == null || node == null) return;

            if (node.IsText)
            {
                var t = TransformWhitespace(node.Text ?? "", wsMode);
                if (t.Length > 0) para.Inlines.Add(new Run { Text = t });
                return;
            }

            // Inline-recursive builder for known inline tags
            switch (node.Tag)
            {
                case "br":
                    para.Inlines.Add(new LineBreak());
                    return;
                case "em":
                case "i":
                    {
                        var it = new Italic();
                        try { var css = TryGetCss(node); ApplyInlineTextStyle(it, css); } catch { }
                        foreach (var ch in node.Children) AppendInline(it.Inlines, ch, baseUri, onNavigate, wsMode);
                        para.Inlines.Add(it);
                        TryAppendSpacingAfter(para, TryGetCss(node));
                        return;
                    }
                case "strong":
                case "b":
                    {
                        var b = new Bold();
                        try { var css = TryGetCss(node); ApplyInlineTextStyle(b, css); } catch { }
                        foreach (var ch in node.Children) AppendInline(b.Inlines, ch, baseUri, onNavigate, wsMode);
                        para.Inlines.Add(b);
                        TryAppendSpacingAfter(para, TryGetCss(node));
                        return;
                    }
                case "u":
                    {
                        var u = new Underline();
                        try { var css = TryGetCss(node); ApplyInlineTextStyle(u, css); } catch { }
                        foreach (var ch in node.Children) AppendInline(u.Inlines, ch, baseUri, onNavigate, wsMode);
                        para.Inlines.Add(u);
                        TryAppendSpacingAfter(para, TryGetCss(node));
                        return;
                    }
                case "small":
                    {
                        var sp = new Span();
                        try { var css = TryGetCss(node); ApplyInlineTextStyle(sp, css); } catch { }
                        // subtle size drop if no explicit font-size set by CSS
                        try { if (sp.FontSize <= 0) sp.FontSize = 0.875 * 16; } catch { }
                        foreach (var ch in node.Children) AppendInline(sp.Inlines, ch, baseUri, onNavigate, wsMode);
                        para.Inlines.Add(sp);
                        TryAppendSpacingAfter(para, TryGetCss(node));
                        return;
                    }
                case "span":
                    {
                        var sp = new Span();
                        try { var css = TryGetCss(node); ApplyInlineTextStyle(sp, css); } catch { }
                        foreach (var ch in node.Children) AppendInline(sp.Inlines, ch, baseUri, onNavigate, wsMode);
                        para.Inlines.Add(sp);
                        TryAppendSpacingAfter(para, TryGetCss(node));
                        return;
                    }
                case "sup":
                    {
                        var sp = new Span();
                        try { var css = TryGetCss(node); ApplyInlineTextStyle(sp, css); } catch { }
                        try { if (sp.FontSize <= 0) sp.FontSize = 0.75 * 16; } catch { }
                        foreach (var ch in node.Children) AppendInline(sp.Inlines, ch, baseUri, onNavigate, wsMode);
                        para.Inlines.Add(sp);
                        return;
                    }
                case "sub":
                    {
                        var sp = new Span();
                        try { var css = TryGetCss(node); ApplyInlineTextStyle(sp, css); } catch { }
                        try { if (sp.FontSize <= 0) sp.FontSize = 0.75 * 16; } catch { }
                        foreach (var ch in node.Children) AppendInline(sp.Inlines, ch, baseUri, onNavigate, wsMode);
                        para.Inlines.Add(sp);
                        return;
                    }
                case "a":
                    {
                        string href = DictGet(node.Attr, "href");
                        var abs = ResolveUri(baseUri, href);
                        CssComputed css = null; try { css = TryGetCss(node); } catch { }
                        string td = null; try { if (css != null && css.Map != null) css.Map.TryGetValue("text-decoration", out td); } catch { }

                        // If text-decoration: none, emulate a non-underlined link using InlineUIContainer + TextBlock
                        if (!string.IsNullOrWhiteSpace(td) && td.IndexOf("none", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            var tb = new TextBlock { TextWrapping = TextWrapping.Wrap };
                            try { RendererStyles.ApplyTextStyle(tb, css); } catch { }
                            var linkText = TransformWhitespace(GatherText(node) ?? "", wsMode);
                            if (string.IsNullOrWhiteSpace(linkText) && abs != null) linkText = abs.AbsoluteUri;
                            tb.Text = linkText ?? string.Empty;
                            // hover effect: adjust color slightly
                            var orig = tb.Foreground as SolidColorBrush;
                            var hover = TryBuildHoverBrush(orig);
                            if (hover != null)
                            {
                                tb.PointerEntered += (s, e) => { try { tb.Foreground = hover; } catch { } };
                                tb.PointerExited += (s, e) => { try { tb.Foreground = orig; } catch { } };
                            }
                            if (abs != null && onNavigate != null) tb.Tapped += (s, e) =>
                            {
                                bool cancelDom = false;
                                try
                                {
                                    if (Js != null)
                                    {
                                        string id = null; try { if (node.Attr != null) node.Attr.TryGetValue("id", out id); } catch { }
                                        if (!string.IsNullOrWhiteSpace(id)) cancelDom = Js.RaiseElementEventSync(id, "click");
                                    }
                                }
                                catch { }
                                if (cancelDom) { TrySetHandled(e); return; }
                                onNavigate(abs);
                            };
                            // onclick support
                            string onclick = DictGet(node.Attr, "onclick");
                            if (!string.IsNullOrWhiteSpace(onclick) && Js != null)
                            {
                                tb.Tapped += (s, e) =>
                                {
                                    bool cancel = false;
                                    try
                                    {
                                        string id = null; try { if (node.Attr != null) node.Attr.TryGetValue("id", out id); } catch { }
                                        var code = PreprocessInlineHandler(onclick, id);
                                        cancel = Js.RunInline(code, new JsContext { BaseUri = baseUri });
                                    }
                                    catch { }
                                    if (cancel) TrySetHandled(e);
                                };
                            }
                            para.Inlines.Add(new InlineUIContainer { Child = tb });
                            TryAppendSpacingAfter(para, css);
                            return;
                        }

                        // Default: true Hyperlink
                        var link = new Hyperlink();
                        try { ApplyInlineTextStyle(link, css); } catch { }
                        // onclick inline handler support (may cancel default)
                        string onclickH = DictGet(node.Attr, "onclick");
                        link.Click += (s, e) =>
                        {
                            bool cancel = false;
                            try
                            {
                                if (!string.IsNullOrWhiteSpace(onclickH) && Js != null)
                                {
                                    string id = null; try { if (node.Attr != null) node.Attr.TryGetValue("id", out id); } catch { }
                                    var code = PreprocessInlineHandler(onclickH, id);
                                    cancel = Js.RunInline(code, new JsContext { BaseUri = baseUri });
                                }
                            }
                            catch { }
                            bool cancelDom = false; try { if (Js != null) { string id2 = null; try { if (node.Attr != null) node.Attr.TryGetValue("id", out id2); } catch { } if (!string.IsNullOrWhiteSpace(id2)) cancelDom = Js.RaiseElementEventSync(id2, "click"); } } catch { }
                            if (cancel || cancelDom) { TrySetHandled(e); return; }
                            if (abs != null && onNavigate != null) onNavigate(abs);
                        };
                        foreach (var ch in node.Children) AppendInline(link.Inlines, ch, baseUri, onNavigate, wsMode);
                        if (link.Inlines.Count == 0 && abs != null) link.Inlines.Add(new Run { Text = abs.AbsoluteUri });
                        para.Inlines.Add(link);
                        TryAppendSpacingAfter(para, css);
                        return;
                    }
                case "button":
                    {
                        var btnText = CollapseWs(GatherText(node)); if (string.IsNullOrWhiteSpace(btnText)) btnText = "Button";
                        var btn = new Button { Content = btnText, HorizontalAlignment = HorizontalAlignment.Left };
                        // Try to apply inline styles (font/foreground)
                        try { var css = TryGetCss(node); RendererStyles.ApplyTextStyle(btn, css); } catch { }
                        // Add click event handling
                        btn.Click += (s, e) =>
                        {
                            bool cancel = false;
                            try
                            {
                                if (Js != null)
                                {
                                    string id = null; try { if (node.Attr != null) node.Attr.TryGetValue("id", out id); } catch { }
                                    if (!string.IsNullOrWhiteSpace(id))
                                    {
                                        cancel = Js.RaiseElementEventSync(id, "click");
                                    }
                                }
                            }
                            catch { }
                            if (cancel) { TrySetHandled(e); }
                        };
                        para.Inlines.Add(new InlineUIContainer { Child = btn });
                        return;
                    }
                case "input":
                    {
                        var type = (DictGet(node.Attr, "type") ?? "text").Trim().ToLowerInvariant();
                        if (type == "button" || type == "submit")
                        {
                            var label = DictGet(node.Attr, "value") ?? "Submit";
                            var btn = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Left };
                            try { var css = TryGetCss(node); RendererStyles.ApplyTextStyle(btn, css); } catch { }
                            // Add click event handling
                            btn.Click += (s, e) =>
                            {
                                bool cancel = false;
                                try
                                {
                                    if (Js != null)
                                    {
                                        string id = null; try { if (node.Attr != null) node.Attr.TryGetValue("id", out id); } catch { }
                                        if (!string.IsNullOrWhiteSpace(id))
                                        {
                                            cancel = Js.RaiseElementEventSync(id, "click");
                                        }
                                    }
                                }
                                catch { }
                                if (cancel) { TrySetHandled(e); }
                            };
                            para.Inlines.Add(new InlineUIContainer { Child = btn });
                            return;
                        }
                        if (type == "text" || type == "search" || type == "email" || type == "url")
                        {
                            double vw = 0; try { vw = Window.Current.Bounds.Width; } catch { }
                            if (vw <= 0) vw = 360;
                            var tb = new TextBox { Margin = new Thickness(2, 0, 2, 0) };
                            try
                            {
                                string v = DictGet(node.Attr, "value"); if (!string.IsNullOrEmpty(v)) tb.Text = v;
                                string ph = DictGet(node.Attr, "placeholder"); if (!string.IsNullOrEmpty(ph)) tb.PlaceholderText = ph;
                                if (node.Attr != null && node.Attr.ContainsKey("disabled")) tb.IsEnabled = false;
                                if (node.Attr != null && node.Attr.ContainsKey("readonly")) tb.IsReadOnly = true;
                            }
                            catch { }
                            try { var css = TryGetCss(node); RendererStyles.ApplyTextStyle(tb, css); } catch { }
                            // Heuristic sizing for inline search textboxes if width not specified
                            try
                            {
                                if (double.IsNaN(tb.Width) || tb.Width <= 0)
                                {
                                    tb.MinWidth = Math.Min(480, Math.Max(160, vw * 0.5));
                                    tb.MaxWidth = Math.Min(720, Math.Max(tb.MinWidth, vw * 0.9));
                                }
                            }
                            catch { }
                            string id = null; try { if (node.Attr != null) node.Attr.TryGetValue("id", out id); } catch { }
                            if (!string.IsNullOrWhiteSpace(id) && Js != null)
                            {
                                tb.TextChanged += (s, e) => { try { Js.RaiseElementEvent(id, "input", tb.Text ?? ""); } catch { } };
                                tb.LostFocus += (s, e) => { try { Js.RaiseElementEvent(id, "change", tb.Text ?? ""); } catch { } };
                            }
                            para.Inlines.Add(new InlineUIContainer { Child = tb });
                            return;
                        }
                        if (type == "password")
                        {
                            var pb = new PasswordBox { MinWidth = 80, Margin = new Thickness(2, 0, 2, 0) };
                            try
                            {
                                if (node.Attr != null && node.Attr.ContainsKey("disabled")) pb.IsEnabled = false;
                            }
                            catch { }
                            try { var css = TryGetCss(node); RendererStyles.ApplyTextStyle(pb, css); } catch { }
                            string id = null; try { if (node.Attr != null) node.Attr.TryGetValue("id", out id); } catch { }
                            if (!string.IsNullOrWhiteSpace(id) && Js != null)
                            {
                                pb.PasswordChanged += (s, e) => { try { Js.RaiseElementEvent(id, "input", ""); } catch { } };
                                pb.LostFocus += (s, e) => { try { Js.RaiseElementEvent(id, "change", ""); } catch { } };
                            }
                            para.Inlines.Add(new InlineUIContainer { Child = pb });
                            return;
                        }
                        if (type == "checkbox")
                        {
                            var cb = new CheckBox { VerticalAlignment = VerticalAlignment.Center };
                            try { var css = TryGetCss(node); RendererStyles.ApplyTextStyle(cb, css); } catch { }
                            // state
                            try { if (node.Attr != null && node.Attr.ContainsKey("checked")) cb.IsChecked = true; } catch { }
                            try { if (node.Attr != null && node.Attr.ContainsKey("disabled")) cb.IsEnabled = false; } catch { }
                            // JS bridge if element has id
                            string id = null; try { if (node.Attr != null) node.Attr.TryGetValue("id", out id); } catch { }
                            if (!string.IsNullOrWhiteSpace(id) && Js != null)
                            {
                                cb.Click += (s, e) => { try { Js.RaiseElementEvent(id, "change", null, cb.IsChecked == true); } catch { try { Js.RaiseElementEventById(id, "change"); } catch { } } };
                            }
                            para.Inlines.Add(new InlineUIContainer { Child = cb });
                            return;
                        }
                        if (type == "radio")
                        {
                            var rb = new RadioButton { VerticalAlignment = VerticalAlignment.Center };
                            try { var css = TryGetCss(node); RendererStyles.ApplyTextStyle(rb, css); } catch { }
                            string name = DictGet(node.Attr, "name"); if (!string.IsNullOrWhiteSpace(name)) rb.GroupName = name;
                            try { if (node.Attr != null && node.Attr.ContainsKey("checked")) rb.IsChecked = true; } catch { }
                            try { if (node.Attr != null && node.Attr.ContainsKey("disabled")) rb.IsEnabled = false; } catch { }
                            string id = null; try { if (node.Attr != null) node.Attr.TryGetValue("id", out id); } catch { }
                            string value = DictGet(node.Attr, "value");
                            if (!string.IsNullOrWhiteSpace(id) && Js != null)
                            {
                                rb.Click += (s, e) =>
                                {
                                    try { Js.RaiseElementEvent(id, "change", value ?? "", rb.IsChecked == true); }
                                    catch { try { Js.RaiseElementEventById(id, "change"); } catch { } }
                                };
                            }
                            para.Inlines.Add(new InlineUIContainer { Child = rb });
                            return;
                        }
                        // fallback: plain text
                        var t = DictGet(node.Attr, "value") ?? "";
                        if (!string.IsNullOrEmpty(t)) para.Inlines.Add(new Run { Text = t });
                        return;
                    }
                case "select":
                    {
                        var combo = new ComboBox { MinWidth = 100, Margin = new Thickness(2, 0, 2, 0) };
                        try
                        {
                            foreach (var opt in node.Children.Where(c => c.Tag == "option"))
                            {
                                var it = new OptionItem
                                {
                                    Text = CollapseWs(opt.Text ?? DictGet(opt.Attr, "label") ?? DictGet(opt.Attr, "value")),
                                    Value = DictGet(opt.Attr, "value") ?? CollapseWs(opt.Text)
                                };
                                combo.Items.Add(it);
                                // selected attribute
                                try { if (opt.Attr != null && opt.Attr.ContainsKey("selected")) combo.SelectedItem = it; } catch { }
                            }
                        }
                        catch { }
                        try { var css = TryGetCss(node); RendererStyles.ApplyTextStyle(combo, css); } catch { }
                        string id = null; try { if (node.Attr != null) node.Attr.TryGetValue("id", out id); } catch { }
                        if (!string.IsNullOrWhiteSpace(id) && Js != null)
                        {
                            combo.SelectionChanged += (s, e) =>
                            {
                                try
                                {
                                    var it = combo.SelectedItem as OptionItem;
                                    string txt = it != null ? (it.Value ?? it.Text ?? "") : (combo.SelectedItem?.ToString() ?? "");
                                    Js.RaiseElementEvent(id, "change", txt);
                                }
                                catch { try { Js.RaiseElementEventById(id, "change"); } catch { } }
                            };
                        }
                        para.Inlines.Add(new InlineUIContainer { Child = combo });
                        return;
                    }
                case "img":
                    {
                        try
                        {
                            var abs = ResolveBestImgUri(node, baseUri);
                            if (abs != null)
                            {
                                var img = new Image { Stretch = Stretch.Uniform };
                                // width/height hints
                                try
                                {
                                    int w = 0, h = 0; string sw = DictGet(node.Attr, "width"), sh = DictGet(node.Attr, "height");
                                    if (!string.IsNullOrWhiteSpace(sw)) int.TryParse(sw.Replace("px", "").Trim(), out w);
                                    if (!string.IsNullOrWhiteSpace(sh)) int.TryParse(sh.Replace("px", "").Trim(), out h);
                                    if (w > 0) img.Width = w; if (h > 0) img.Height = h;
                                }
                                catch { }
                                try
                                {
                                    // Avoid setting BitmapImage on unsupported SVGs
                                    if (LooksSvg(abs) && SvgType == null)
                                    {
                                        // skip image entirely
                                    }
                                    else
                                    {
                                        var src = await LoadImageSourceAsync(abs);
                                        if (src != null) img.Source = src; else img.Source = new BitmapImage(abs);
                                    }
                                }
                                catch { }
                                var ui = new InlineUIContainer { Child = img };
                                para.Inlines.Add(ui);
                                TryAppendSpacingAfter(para, TryGetCss(node));
                                return;
                            }
                        }
                        catch { }
                        // fallback to alt text
                        var alt = DictGet(node.Attr, "alt");
                        if (!string.IsNullOrWhiteSpace(alt)) para.Inlines.Add(new Run { Text = alt });
                        return;
                    }
                case "code":
                    {
                        var sp = new Span();
                        try { sp.FontFamily = new FontFamily("Consolas, Courier New, monospace"); } catch { }
                        var codeText = TransformWhitespace(GatherText(node) ?? "", wsMode == "pre" ? "pre" : "pre-wrap");
                        if (!string.IsNullOrEmpty(codeText)) sp.Inlines.Add(new Run { Text = codeText });
                        para.Inlines.Add(sp);
                        return;
                    }
            }

            // Fallback for unrecognized inline nodes: append text content
            var fallbackText = TransformWhitespace(GatherText(node) ?? "", wsMode);
            if (!string.IsNullOrWhiteSpace(fallbackText)) para.Inlines.Add(new Run { Text = fallbackText });
        }

        // Overloads to allow building into nested Inline containers (Bold/Italic/Hyperlink/Span)
        private void AppendInline(InlineCollection col, LiteElement node, Uri baseUri, Action<Uri> onNavigate, string wsMode = null)
        {
            var tempPara = new Paragraph();
            AppendInline(tempPara, node, baseUri, onNavigate, wsMode);
            // Move produced inlines into target collection by reparenting (remove before add)
            while (tempPara.Inlines.Count > 0)
            {
                var inline = tempPara.Inlines[0];
                tempPara.Inlines.RemoveAt(0);
                try
                {
                    col.Add(inline);
                }
                catch (Exception)
                {
                    // Some WP8.1 inline types (e.g., certain nested structures) may not be addable here.
                    // Fall back to a plain-text run extracted from the inline tree so we never crash.
                    try
                    {
                        var text = TryInlineToText(inline);
                        if (!string.IsNullOrEmpty(text)) col.Add(new Run { Text = text });
                    }
                    catch { }
                }
            }
        }

        private static string TryInlineToText(Inline inline)
        {
            try
            {
                if (inline == null) return string.Empty;
                var run = inline as Run; if (run != null) return run.Text ?? string.Empty;
                var span = inline as Span;
                if (span != null)
                {
                    var sb = new System.Text.StringBuilder();
                    foreach (var i in span.Inlines)
                    {
                        var t = TryInlineToText(i); if (!string.IsNullOrEmpty(t)) sb.Append(t);
                    }
                    return sb.ToString();
                }
                var link = inline as Hyperlink;
                if (link != null)
                {
                    var sb = new System.Text.StringBuilder();
                    foreach (var i in link.Inlines)
                    {
                        var t = TryInlineToText(i); if (!string.IsNullOrEmpty(t)) sb.Append(t);
                    }
                    return sb.ToString();
                }
                var ui = inline as InlineUIContainer;
                if (ui != null)
                {
                    // Best-effort textual placeholder
                    return string.Empty;
                }
                return inline.ToString();
            }
            catch { return string.Empty; }
        }

        private static string NormalizeWhitespaceMode(string ws)
        {
            if (string.IsNullOrWhiteSpace(ws)) return "normal";
            ws = ws.Trim().ToLowerInvariant();
            if (ws == "nowrap" || ws == "pre" || ws == "pre-wrap") return ws;
            return "normal";
        }

        private static string TransformWhitespace(string text, string wsMode)
        {
            text = text ?? string.Empty;
            wsMode = NormalizeWhitespaceMode(wsMode);
            if (wsMode == "pre")
            {
                return ToPre(text);
            }
            if (wsMode == "pre-wrap")
            {
                return ToPreWrap(text);
            }
            // normal/nowrap: collapse
            return CollapseWs(text);
        }

        private static string ToPre(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            s = s.Replace("\t", "    ");
            return s.Replace(' ', '\u00A0');
        }

        private static string ToPreWrap(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            s = s.Replace("\t", "    ");
            var sb = new System.Text.StringBuilder(s.Length * 2);
            int i = 0;
            while (i < s.Length)
            {
                char c = s[i];
                if (c == ' ')
                {
                    int j = i;
                    while (j < s.Length && s[j] == ' ') j++;
                    int count = j - i;
                    for (int k = 0; k < count; k++) sb.Append((k % 2 == 0) ? ' ' : '\u00A0');
                    i = j;
                    continue;
                }
                sb.Append(c);
                i++;
            }
            return sb.ToString();
        }

        private static SolidColorBrush TryBuildHoverBrush(SolidColorBrush baseBrush)
        {
            try
            {
                var c = (baseBrush != null) ? baseBrush.Color : Windows.UI.Colors.DodgerBlue;
                byte a = c.A;
                // lighten by 10%
                Func<byte, byte> L = v => (byte)Math.Min(255, (int)(v + (255 - v) * 0.10));
                var hc = Windows.UI.Color.FromArgb(a, L(c.R), L(c.G), L(c.B));
                return new SolidColorBrush(hc);
            }
            catch { return baseBrush; }
        }

        private static void TryAppendSpacingAfter(Paragraph para, CssComputed css)
        {
            try
            {
                if (para == null) return;
                bool needsSpace = false;
                if (css != null && css.Map != null)
                {
                    string mr = null; css.Map.TryGetValue("margin-right", out mr);
                    double v; if (TryPx(mr, out v) && v > 0) needsSpace = true;
                    if (!needsSpace)
                    {
                        string m = null; if (css.Map.TryGetValue("margin", out m) && !string.IsNullOrWhiteSpace(m))
                        {
                            var parts = m.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length == 2) { if (TryPx(parts[1], out v) && v > 0) needsSpace = true; }
                            else if (parts.Length >= 4) { if (TryPx(parts[1], out v) && v > 0) needsSpace = true; }
                        }
                    }
                    if (!needsSpace)
                    {
                        var disp = css.Display ?? (css.Map.ContainsKey("display") ? css.Map["display"] : null);
                        if (!string.IsNullOrWhiteSpace(disp) && disp.Trim().Equals("inline-block", StringComparison.OrdinalIgnoreCase)) needsSpace = true;
                    }
                }
                if (needsSpace)
                {
                    // add a single collapsing space
                    para.Inlines.Add(new Run { Text = " " });
                }
            }
            catch { }
        }

        private static void ApplyInlineTextStyle(TextElement te, CssComputed css)
        {
            if (te == null || css == null) return;
            try
            {
                if (css.Foreground != null) te.Foreground = css.Foreground;
            }
            catch { }
            try
            {
                if (css.FontFamily != null) te.FontFamily = css.FontFamily;
            }
            catch { }
            try
            {
                if (css.FontSize.HasValue && css.FontSize.Value > 0) te.FontSize = css.FontSize.Value;
            }
            catch { }
            try
            {
                if (css.FontStyle.HasValue) te.FontStyle = css.FontStyle.Value;
            }
            catch { }
            try
            {
                if (css.FontWeight.HasValue) te.FontWeight = css.FontWeight.Value;
            }
            catch { }
        }

        // ---------- Flexbox (subset, legacy) ----------
        private async Task<FrameworkElement> MakeFlexContainerLegacyAsync(LiteElement n, Uri baseUri, Action<Uri> onNavigate, JavaScriptEngine js, CancellationToken ct)
        {
            var css = TryGetCss(n);
            string fd = null;
            string dir = css != null && css.Map != null && css.Map.TryGetValue("flex-direction", out fd) ? (fd ?? "row").Trim().ToLowerInvariant() : "row";
            bool isRow = !dir.StartsWith("column");
            var wrapFlag = false; try { string fw = null; if (css != null && css.Map != null && css.Map.TryGetValue("flex-wrap", out fw)) wrapFlag = (fw ?? "").IndexOf("wrap", StringComparison.OrdinalIgnoreCase) >= 0; } catch { } var panel = wrapFlag ? (Panel)new SimpleWrapPanel { Orientation = isRow ? Orientation.Horizontal : Orientation.Vertical } : (Panel)new StackPanel { Orientation = isRow ? Orientation.Horizontal : Orientation.Vertical };

            // gap approximation
            double gap = 0, rowGap = 0, colGap = 0;
            try
            {
                if (css != null && css.Map != null)
                {
                    string g = null; if (css.Map.TryGetValue("gap", out g)) double.TryParse((g ?? "").Replace("px", "").Trim(), out gap);
                    string rg = null; if (css.Map.TryGetValue("row-gap", out rg)) double.TryParse((rg ?? "").Replace("px", "").Trim(), out rowGap);
                    string cg = null; if (css.Map.TryGetValue("column-gap", out cg)) double.TryParse((cg ?? "").Replace("px", "").Trim(), out colGap);
                }
            }
            catch { }
            if (rowGap <= 0) rowGap = gap; if (colGap <= 0) colGap = gap;

            // justify-content approximation: center/end by aligning panel; space-* handled at Loaded margins
            string j = null;
            string jc = css != null && css.Map != null && css.Map.TryGetValue("justify-content", out j) ? (j ?? "").Trim().ToLowerInvariant() : null;
            if (!string.IsNullOrEmpty(jc))
            {
                if (isRow)
                {
                    if (jc.Contains("center")) panel.HorizontalAlignment = HorizontalAlignment.Center;
                    else if (jc.Contains("end")) panel.HorizontalAlignment = HorizontalAlignment.Right;
                    else panel.HorizontalAlignment = HorizontalAlignment.Stretch;
                }
                else
                {
                    if (jc.Contains("center")) panel.VerticalAlignment = VerticalAlignment.Center;
                    else if (jc.Contains("end")) panel.VerticalAlignment = VerticalAlignment.Bottom;
                    else panel.VerticalAlignment = VerticalAlignment.Stretch;
                }
            }

            // align-items approximation for cross-axis alignment on children
            string aiv = null;
            string ai = css != null && css.Map != null && css.Map.TryGetValue("align-items", out aiv) ? (aiv ?? "").Trim().ToLowerInvariant() : null;

            // align-content (wrap only) approximation on container
            string acv = null;
            string ac = css != null && css.Map != null && css.Map.TryGetValue("align-content", out acv) ? (acv ?? "").Trim().ToLowerInvariant() : null;
            if (!string.IsNullOrEmpty(ac) && wrapFlag)
            {
                if (isRow)
                {
                    if (ac.Contains("center")) panel.VerticalAlignment = VerticalAlignment.Center;
                    else if (ac.Contains("end")) panel.VerticalAlignment = VerticalAlignment.Bottom;
                    else panel.VerticalAlignment = VerticalAlignment.Stretch;
                }
                else
                {
                    if (ac.Contains("center")) panel.HorizontalAlignment = HorizontalAlignment.Center;
                    else if (ac.Contains("end")) panel.HorizontalAlignment = HorizontalAlignment.Right;
                    else panel.HorizontalAlignment = HorizontalAlignment.Stretch;
                }
            }

            var growInfo = new List<Tuple<FrameworkElement, double>>();
            var shrinkInfo = new List<Tuple<FrameworkElement, double>>();

            // apply flex item order before layout
            var orderedChildren = new System.Collections.Generic.List<LiteElement>(n.Children);
            try
            {
                orderedChildren.Sort((a, b) =>
                {
                    var ca = TryGetCss(a); var cb = TryGetCss(b);
                    int oa = 0, ob = 0;
                    try { string s; if (ca != null && ca.Map != null && ca.Map.TryGetValue("order", out s)) int.TryParse((s ?? "").Trim(), out oa); } catch { }
                    try { string s; if (cb != null && cb.Map != null && cb.Map.TryGetValue("order", out s)) int.TryParse((s ?? "").Trim(), out ob); } catch { }
                    return oa.CompareTo(ob);
                });
            }
            catch { }

            int idx = 0;
            foreach (var ch in orderedChildren)
            {
                ct.ThrowIfCancellationRequested();
                var elt = await RenderNodeAsync(ch, baseUri, onNavigate, js, ct);
                if (elt == null) continue;

                var ccss = TryGetCss(ch);
                // Apply gap via child margin
                if (isRow && colGap > 0) elt.Margin = new Thickness(elt.Margin.Left, elt.Margin.Top, (idx < n.Children.Count - 1 ? colGap : 0), elt.Margin.Bottom);
                if (!isRow && rowGap > 0) elt.Margin = new Thickness(elt.Margin.Left, elt.Margin.Top, elt.Margin.Right, (idx < n.Children.Count - 1 ? rowGap : 0));

                // align-items cross axis
                if (!string.IsNullOrEmpty(ai))
                {
                    if (isRow)
                    {
                        if (ai.Contains("center")) elt.VerticalAlignment = VerticalAlignment.Center;
                        else if (ai.Contains("end")) elt.VerticalAlignment = VerticalAlignment.Bottom;
                        else if (ai.Contains("stretch")) elt.VerticalAlignment = VerticalAlignment.Stretch;
                        else elt.VerticalAlignment = VerticalAlignment.Top;
                    }
                    else
                    {
                        if (ai.Contains("center")) elt.HorizontalAlignment = HorizontalAlignment.Center;
                        else if (ai.Contains("end")) elt.HorizontalAlignment = HorizontalAlignment.Right;
                        else if (ai.Contains("stretch")) elt.HorizontalAlignment = HorizontalAlignment.Stretch;
                        else elt.HorizontalAlignment = HorizontalAlignment.Left;
                    }
                }

                // flex-basis (px/%), flex shorthand (grow; basis)
                try
                {
                    string fb;
                    if (ccss != null && ccss.Map != null && ccss.Map.TryGetValue("flex-basis", out fb) && !string.IsNullOrWhiteSpace(fb))
                    {
                        var val = fb.Trim().ToLowerInvariant();
                        double pxv;
                        if (val.EndsWith("px") && double.TryParse(val.Substring(0, val.Length - 2), out pxv)) { if (isRow) elt.Width = pxv; else elt.Height = pxv; }
                        else if (val.EndsWith("%"))
                        {
                            var raw = val;
                            elt.Loaded += (s2, e2) =>
                            {
                                try
                                {
                                    var parent2 = panel as FrameworkElement; if (parent2 == null) return;
                                    double pct = 0; double.TryParse(raw.TrimEnd('%'), out pct);
                                    var frac = Math.Max(0, pct) / 100.0;
                                    if (isRow) elt.Width = parent2.ActualWidth * frac; else elt.Height = parent2.ActualHeight * frac;
                                }
                                catch { }
                            };
                        }
                    }
                    string flex;
                    if (ccss != null && ccss.Map != null && ccss.Map.TryGetValue("flex", out flex) && !string.IsNullOrWhiteSpace(flex))
                    {
                        var parts = flex.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 1) { double gtmp; if (double.TryParse(parts[0], out gtmp)) growInfo.Add(Tuple.Create(elt, Math.Max(0, gtmp))); }
                        if (parts.Length >= 3)
                        {
                            var b = parts[2].Trim();
                            if (b.EndsWith("px")) { double v; if (double.TryParse(b.Substring(0, b.Length - 2), out v)) { if (isRow) elt.Width = v; else elt.Height = v; } }
                        }
                    }
                }
                catch { }

                // align-self overrides
                try
                {
                    string asv; if (ccss != null && ccss.Map != null && ccss.Map.TryGetValue("align-self", out asv) && !string.IsNullOrWhiteSpace(asv))
                    {
                        var v = asv.Trim().ToLowerInvariant();
                        if (isRow)
                        {
                            if (v.Contains("center")) elt.VerticalAlignment = VerticalAlignment.Center;
                            else if (v.Contains("end")) elt.VerticalAlignment = VerticalAlignment.Bottom;
                            else if (v.Contains("stretch")) elt.VerticalAlignment = VerticalAlignment.Stretch;
                            else if (v.Contains("start")) elt.VerticalAlignment = VerticalAlignment.Top;
                        }
                        else
                        {
                            if (v.Contains("center")) elt.HorizontalAlignment = HorizontalAlignment.Center;
                            else if (v.Contains("end")) elt.HorizontalAlignment = HorizontalAlignment.Right;
                            else if (v.Contains("stretch")) elt.HorizontalAlignment = HorizontalAlignment.Stretch;
                            else if (v.Contains("start")) elt.HorizontalAlignment = HorizontalAlignment.Left;
                        }
                    }
                }
                catch { }

                // collect flex-grow and shrink
                double grow = 0;
                double shrink = 1;
                try
                {
                    string gv;
                    if (ccss != null && ccss.Map != null && ccss.Map.TryGetValue("flex-grow", out gv))
                        double.TryParse((gv ?? "").Trim(), out grow);
                    string sv; if (ccss != null && ccss.Map != null && ccss.Map.TryGetValue("flex-shrink", out sv))
                    {
                        double tmp; if (double.TryParse((sv ?? "").Trim(), out tmp)) shrink = Math.Max(0, tmp);
                    }
                    string flexRaw; if (ccss != null && ccss.Map != null && ccss.Map.TryGetValue("flex", out flexRaw))
                    {
                        var pr = (flexRaw ?? "").Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                        if (pr.Length >= 2) { double sh; if (double.TryParse(pr[1], out sh)) shrink = Math.Max(0, sh); }
                    }
                }
                catch { }
                growInfo.Add(Tuple.Create(elt, Math.Max(0, grow)));
                shrinkInfo.Add(Tuple.Create(elt, Math.Max(0, shrink)));

                panel.Children.Add(elt);
                idx++;
            }

            panel.Loaded += (s, e) =>
            {
                try
                {
                    var parent = panel.Parent as FrameworkElement;
                    double avail = 0;
                    if (parent != null) avail = isRow ? parent.ActualWidth : parent.ActualHeight;
                    if (avail <= 0)
                    {
                        try { var w = Window.Current.Bounds; avail = isRow ? w.Width : w.Height; } catch { }
                    }
                    if (avail <= 0) return;

                    // subtract panel padding/margins roughly
                    double used = 0;
                    foreach (var t in growInfo)
                    {
                        var fe = t.Item1; used += isRow ? fe.ActualWidth : fe.ActualHeight;
                        // include margin on main axis
                        var m = fe.Margin; used += isRow ? (m.Left + m.Right) : (m.Top + m.Bottom);
                    }
                    double leftover = avail - used;
                    if (leftover <= 1)
                    {
                        // If negative leftover, shrink items proportionally
                        if (leftover < -1)
                        {
                            double excess = -leftover;
                            double totalShrink = shrinkInfo.Sum(si => si.Item2);
                            if (totalShrink > 0)
                            {
                                foreach (var t in shrinkInfo)
                                {
                                    var fe = t.Item1; var sh = t.Item2; if (sh <= 0) continue;
                                    var share = excess * (sh / totalShrink);
                                    if (isRow) fe.Width = Math.Max(0, fe.ActualWidth - share);
                                    else fe.Height = Math.Max(0, fe.ActualHeight - share);
                                }
                            }
                        }
                        return;
                    }

                    double totalGrow = growInfo.Sum(g => g.Item2);
                    if (totalGrow <= 0) return;

                    foreach (var t in growInfo)
                    {
                        var fe = t.Item1; var g = t.Item2; if (g <= 0) continue;
                        var share = leftover * (g / totalGrow);
                        if (isRow) fe.Width = Math.Max(0, share);
                        else fe.Height = Math.Max(0, share);
                    }

                    // justify-content: space-between/around/evenly via margins
                    try
                    {
                        if (!string.IsNullOrEmpty(jc) && (jc.Contains("space-between") || jc.Contains("space-around") || jc.Contains("space-evenly")))
                        {
                            int count = panel.Children.Count; if (count > 1)
                            {
                                double gapEach = 0;
                                if (jc.Contains("space-between")) gapEach = leftover / (count - 1);
                                else if (jc.Contains("space-around")) gapEach = leftover / count;
                                else if (jc.Contains("space-evenly")) gapEach = leftover / (count + 1);

                                for (int iChild = 0; iChild < count; iChild++)
                                {
                                    var fe = panel.Children[iChild] as FrameworkElement; if (fe == null) continue;
                                    var m = fe.Margin;
                                    if (isRow)
                                    {
                                        if (jc.Contains("space-between")) m.Right += (iChild < count - 1 ? gapEach : 0);
                                        else if (jc.Contains("space-around")) { m.Left += gapEach / 2; m.Right += gapEach / 2; }
                                        else if (jc.Contains("space-evenly")) { m.Left += gapEach; m.Right += gapEach; }
                                    }
                                    else
                                    {
                                        if (jc.Contains("space-between")) m.Bottom += (iChild < count - 1 ? gapEach : 0);
                                        else if (jc.Contains("space-around")) { m.Top += gapEach / 2; m.Bottom += gapEach / 2; }
                                        else if (jc.Contains("space-evenly")) { m.Top += gapEach; m.Bottom += gapEach; }
                                    }
                                    fe.Margin = m;
                                }
                            }
                        }
                    }
                    catch { }
                }
                catch { }
            };

            return panel;
        }

        // ---------- Image helpers (no WebView) ----------
        private static readonly string[] _supportedImgMime =
        {
            "image/png","image/jpeg","image/jpg","image/gif","image/svg+xml"
        };

        private static bool IsSupportedImageType(string typeOrUrl)
        {
            if (string.IsNullOrWhiteSpace(typeOrUrl)) return false;

            // MIME?
            if (typeOrUrl.IndexOf("/", StringComparison.Ordinal) > 0)
                return _supportedImgMime.Any(m => typeOrUrl.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0);

            // extension?
            var u = typeOrUrl.ToLowerInvariant();
            return u.EndsWith(".png") || u.EndsWith(".jpg") || u.EndsWith(".jpeg") ||
                   u.EndsWith(".gif") || u.EndsWith(".svg");
        }

        private static string RewriteImageUrlIfNeeded(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return url;

            // twitter/x pattern: ...?format=webp -> ?format=jpg
            if (url.IndexOf("format=webp", StringComparison.OrdinalIgnoreCase) >= 0)
                url = Regex.Replace(url, @"format=webp", "format=jpg", RegexOptions.IgnoreCase);

            // also skip "f=webp" style flags
            url = Regex.Replace(url, @"(\?|&)(f|fmt)=webp", "$1$2=jpg", RegexOptions.IgnoreCase);

            // common extension swap: .webp/.avif -> .jpg
            if (Regex.IsMatch(url, @"\.(webp|avif)(\?.*)?$", RegexOptions.IgnoreCase))
                url = Regex.Replace(url, @"\.(webp|avif)(\?.*)?$", ".jpg$2", RegexOptions.IgnoreCase);

            return url;
        }

        // support both width (NNw) and density (Nx) descriptors
        private static string PickSrcFromSrcset(string srcset, double deviceWidth, double deviceScale = 1.0)
        {
            if (string.IsNullOrWhiteSpace(srcset)) return null;

            var widthCands = new List<Tuple<string, int>>();
            var dppxCands = new List<Tuple<string, double>>();

            foreach (var part in srcset.Split(','))
            {
                var p = part.Trim();
                if (p.Length == 0) continue;
                var sp = p.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (sp.Length == 0) continue;

                var url = sp[0];
                if (sp.Length >= 2)
                {
                    var d = sp[1].Trim().ToLowerInvariant();
                    int w;
                    double x;
                    if (d.EndsWith("w") && int.TryParse(d.TrimEnd('w'), out w))
                        widthCands.Add(Tuple.Create(url, w));
                    else if (d.EndsWith("x") && double.TryParse(d.TrimEnd('x'), out x))
                        dppxCands.Add(Tuple.Create(url, x));
                    else
                        widthCands.Add(Tuple.Create(url, 0));
                }
                else
                {
                    widthCands.Add(Tuple.Create(url, 0));
                }
            }

            if (dppxCands.Count > 0)
            {
                var best = dppxCands
                    .OrderBy(c => Math.Abs(c.Item2 - Math.Max(1.0, deviceScale)))
                    .First().Item1;
                return best;
            }

            if (widthCands.Count == 0) return null;

            int dw = (int)Math.Max(320, deviceWidth <= 0 ? 360 : deviceWidth);
            var sorted = widthCands.OrderBy(c => c.Item2 == 0 ? int.MaxValue : c.Item2).ToList();
            var firstGood = sorted.FirstOrDefault(c => c.Item2 >= dw);
            var chosen = (firstGood ?? sorted.Last()).Item1;
            return chosen;
        }
        private Task<FrameworkElement> MakeImageAsync(LiteElement n, Uri baseUri)
            => MakeImageAsync(n, baseUri, System.Threading.CancellationToken.None);
        private async Task<FrameworkElement> MakeImageAsync(LiteElement n, Uri baseUri, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (n == null) return null;

            // Choose the best URL (handles src, data-*, srcset; rewrites webp→jpg when possible)
            var abs = ResolveBestImgUri(n, baseUri);
            if (abs == null) return null;

            // viewport hint
            double viewport = 0;
            try { viewport = Window.Current.Bounds.Width; } catch { viewport = 0; }
            if (viewport <= 0) viewport = 480;

            var img = new Image
            {
                Stretch = Stretch.Uniform,
                MaxWidth = Math.Max(320, viewport - 24),
                MaxHeight = 540,
                HorizontalAlignment = HorizontalAlignment.Left
            };

            // width/height hints from attributes
            int w = 0, h = 0;
            var wStr = DictGet(n.Attr, "width");
            var hStr = DictGet(n.Attr, "height");
            if (!string.IsNullOrWhiteSpace(wStr)) int.TryParse(wStr, out w);
            if (!string.IsNullOrWhiteSpace(hStr)) int.TryParse(hStr, out h);
            if (w > 0) img.Width = w;
            if (h > 0) img.Height = h;

            try
            {
                // Non-blocking: set Uri fallback immediately; swap in cookie-aware source later
                if (!(LooksSvg(abs) && SvgType == null))
                    img.Source = new BitmapImage(abs);
                var uiImg = img; var reqW = (w > 0 ? w : (int)Math.Min(img.MaxWidth, viewport));
                System.Threading.Tasks.Task.Run(async () =>
                {
                    try
                    {
                        var better = await LoadImageSourceAsync(abs, reqW);
                        if (better != null)
                        {
                            await Windows.ApplicationModel.Core.CoreApplication.MainView.CoreWindow.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () =>
                            {
                                try { uiImg.Source = better; } catch { }
                            });
                        }
                    }
                    catch { }
                });
            }
            catch { }

            ApplyComputedStyles(img, n);
            ApplyInlineStyles(img, n);
            return img;
        }

        private async Task<FrameworkElement> MakeVideoAsync(LiteElement n, Uri baseUri, CancellationToken ct)
        {
            Uri src = null;
            string poster = null;
            bool controls = true;
            try
            {
                if (n.Attr != null)
                {
                    string s; if (n.Attr.TryGetValue("src", out s)) src = ResolveUri(baseUri, s);
                    string c; controls = !(n.Attr.TryGetValue("controls", out c) && c == null);
                    string p; if (n.Attr.TryGetValue("poster", out p)) poster = p;
                }
            }
            catch { }

            if (src == null)
            {
                try
                {
                    foreach (var ch in n.Children)
                    {
                        if (string.Equals(ch.Tag, "source", StringComparison.OrdinalIgnoreCase) && ch.Attr != null)
                        {
                            string t = null; ch.Attr.TryGetValue("type", out t);
                            string u = null; ch.Attr.TryGetValue("src", out u);
                            if (string.IsNullOrWhiteSpace(u)) continue;
                            if (string.IsNullOrWhiteSpace(t) || t.IndexOf("mp4", StringComparison.OrdinalIgnoreCase) >= 0)
                            { src = ResolveUri(baseUri, u); break; }
                        }
                    }
                }
                catch { }
            }

            var host = new BrowserCore.Engine.VideoHost();
            host.SetControls(controls);
            if (src != null) host.SetSource(src);

            var wrapped = RendererStyles.WrapWithBoxes(host, TryGetCss(n));
            return wrapped ?? (FrameworkElement)host;
        }

        private async Task<FrameworkElement> RenderPictureAsync(LiteElement picture, Uri baseUri, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (picture == null) return null;

            // Try <source> elements: prefer supported types; pick from srcset with device width
            foreach (var s in picture.Children.Where(c => c.Tag == "source"))
            {
                if (s.Attr == null) continue;

                string type = null; s.Attr.TryGetValue("type", out type);
                string srcset = null; s.Attr.TryGetValue("srcset", out srcset);

                if (!string.IsNullOrWhiteSpace(type) && !IsSupportedImageType(type))
                    continue;

                var candidate = PickSrcFromSrcset(srcset, Window.Current?.Bounds.Width ?? 360.0);
                if (!string.IsNullOrWhiteSpace(candidate))
                {
                    candidate = RewriteImageUrlIfNeeded(candidate);
                    var abs = ResolveUri(baseUri, candidate);
                    if (abs != null)
                    {
                        var img = new Image { Stretch = Stretch.Uniform };
                        var src = await LoadImageSourceAsync(abs);
                        if (src != null) { img.Source = src; return ApplyBoxesAndText(img, picture); }
                    }
                }
            }

            // Fallback to inner <img>
            var innerImg = picture.Children.FirstOrDefault(c => c.Tag == "img");
            if (innerImg != null)
                return await MakeImageAsync(innerImg, baseUri, ct);

            // Nothing usable — keep layout stable
            return ApplyBoxesAndText(new Border { Height = 1, Opacity = 0 }, picture);
        }

        // ---------- Entry point ----------
        // Back-compat: existing signature
        public Task<FrameworkElement> BuildAsync(LiteElement root, Uri baseUri, Action<Uri> onNavigate, JavaScriptEngine js = null)
            => BuildAsync(root, baseUri, onNavigate, js, CancellationToken.None);

        public async Task<FrameworkElement> BuildAsync(LiteElement root, Uri baseUri, Action<Uri> onNavigate, JavaScriptEngine js, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            _renderedOneSearchForm = false;
            _baseUriForResources = baseUri;

            // Honor <base href>
            var baseTag = root.Descendants().FirstOrDefault(n => n.Tag == "base");
            if (baseTag != null && baseTag.Attr != null)
            {
                string b;
                if (baseTag.Attr.TryGetValue("href", out b))
                {
                    Uri bu;
                    if (Uri.TryCreate(b, UriKind.Absolute, out bu)) baseUri = bu;
                    else if (baseUri != null && Uri.TryCreate(baseUri, b, out bu)) baseUri = bu;
                }
            }

            // <meta http-equiv="refresh">
            var refresh = root.Descendants().FirstOrDefault(n =>
                n.Tag == "meta" && n.Attr != null &&
                n.Attr.ContainsKey("http-equiv") &&
                string.Equals(n.Attr["http-equiv"], "refresh", StringComparison.OrdinalIgnoreCase) &&
                n.Attr.ContainsKey("content"));

            if (refresh != null && onNavigate != null)
            {
                var content = refresh.Attr["content"] ?? "";
                // Common forms: "0; URL=/path" or "0;url('/path')"
                string extracted = null;
                try
                {
                    var m = Regex.Match(content, "url\\s*=\\s*([^;]+)", RegexOptions.IgnoreCase);
                    if (m.Success) extracted = m.Groups[1].Value;
                    if (string.IsNullOrWhiteSpace(extracted))
                    {
                        m = Regex.Match(content, "url\\s*\\(\\s*['\\\"]?([^'\\\")]+)['\\\"]?\\s*\\)", RegexOptions.IgnoreCase);
                        if (m.Success) extracted = m.Groups[1].Value;
                    }
                }
                catch { }

                var part = (extracted ?? string.Empty).Trim().Trim('\'', '"', ' ', ';');
                if (!string.IsNullOrWhiteSpace(part))
                {
                    var target = ResolveUri(baseUri, part);
                    // Ignore Google's JS-enabler pages; navigate to basic homepage instead
                    if (target != null)
                    {
                        try
                        {
                            // Only redirect to basic HTML when scripts are disabled; otherwise honor target
                            bool scriptsOff = false;
                            try { scriptsOff = (this.Js == null) || (this.Js != null && this.Js.AllowExternalScripts == false); } catch { }
                            var host = target.Host ?? string.Empty;
                            var path = target.AbsolutePath ?? string.Empty;
                            if (scriptsOff && host.IndexOf("google.", StringComparison.OrdinalIgnoreCase) >= 0 &&
                               (path.IndexOf("/httpservice/retry/enablejs", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                path.IndexOf("/httpsservice/retry/enablejs", StringComparison.OrdinalIgnoreCase) >= 0))
                            {
                                var fallback = new Uri((target.Scheme ?? "https") + "://www.google.com/?gbv=1");
                                onNavigate(fallback);
                            }
                            else
                            {
                                onNavigate(target);
                            }
                        }
                        catch { onNavigate(target); }
                        return new StackPanel { Margin = new Thickness(8) };
                    }
                }
            }

            var body = root.Descendants().FirstOrDefault(n => n.Tag == "body") ?? root;

            var panel = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(8, 8, 8, 24) };
            foreach (var child in body.Children)
            {
                ct.ThrowIfCancellationRequested();
                var elt = await RenderNodeAsync(child, baseUri, onNavigate, js, ct);
                if (elt != null) panel.Children.Add(elt);
            }

            // Apply computed + inline styles to body container
            try
            {
                ApplyComputedStyles(panel, body);
                ApplyInlineStyles(panel, body);
            }
            catch { }

            // Wrap body/html background if present
            FrameworkElement rootVisual = panel;
            try
            {
                Brush bg = null;
                if (ComputedStyles != null)
                {
                    CssComputed cssBody;
                    if (body != null && ComputedStyles.TryGetValue(body, out cssBody) &&
                        cssBody != null && cssBody.Background != null)
                    {
                        bg = cssBody.Background;
                    }
                    else
                    {
                        var bodyKey = ComputedStyles.Keys.FirstOrDefault(k => string.Equals(k.Tag, "body", StringComparison.OrdinalIgnoreCase));
                        if (bodyKey != null && ComputedStyles.TryGetValue(bodyKey, out cssBody) &&
                            cssBody != null && cssBody.Background != null)
                            bg = cssBody.Background;
                        else
                        {
                            var htmlKey = ComputedStyles.Keys.FirstOrDefault(k => string.Equals(k.Tag, "html", StringComparison.OrdinalIgnoreCase));
                            CssComputed cssHtml;
                            if (htmlKey != null && ComputedStyles.TryGetValue(htmlKey, out cssHtml) &&
                                cssHtml != null && cssHtml.Background != null)
                                bg = cssHtml.Background;
                        }
                    }
                }
                if (bg == null)
                {
                    var panelBg = (panel as Panel)?.Background;
                    if (panelBg != null) bg = panelBg;
                }
                if (bg != null)
                {
                    var wrapper = new Border
                    {
                        Background = bg,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        VerticalAlignment = VerticalAlignment.Stretch,
                        Padding = panel.Margin
                    };
                    panel.Margin = new Thickness(0);
                    wrapper.Child = panel;
                    rootVisual = wrapper;
                }
            }
            catch { }

            // Synthetic search bar only if there's no visible form and the host is a search engine
            bool hasUsableForm = body.Descendants().Any(d => d.Tag == "form" && !IsHidden(d));
            if (!hasUsableForm && IsSearchHost(baseUri))
            {
                var synthetic = MakeSyntheticSearch(baseUri, onNavigate);
                if (synthetic != null) panel.Children.Add(synthetic);
            }

            // If nothing rendered, show OpenGraph preview (JS-only pages)
            if (panel.Children.Count == 0)
            {
                var og = CreateOpenGraphPreview(root, baseUri, onNavigate);
                if (og != null) panel.Children.Add(og);
            }

            // Wrap with a grid that hosts fixed-position overlay
            try
            {
                var grid = new Grid();
                grid.Children.Add(rootVisual);
                _fixedOverlay = new Canvas();
                grid.Children.Add(_fixedOverlay);
                // add pending fixed items
                foreach (var kv in _pendingFixed)
                {
                    try
                    {
                        var fe = kv.Item1; var css = kv.Item2;
                        _fixedOverlay.Children.Add(fe);
                        PositionOnCanvas(fe, css, grid);
                    }
                    catch { }
                }
                _pendingFixed.Clear();
                return grid;
            }
            catch { return rootVisual; }
        }

        // ---------- Node renderer ----------
        private async Task<FrameworkElement> RenderNodeAsync(LiteElement n, Uri baseUri, Action<Uri> onNavigate, JavaScriptEngine js, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (n == null) return null;

            // Allow <form> through so we can build a fallback even if the site hides it with CSS
            if (IsHidden(n) && n.Tag != "form") return null;

            // Skip non-visual tags
            if (!n.IsText && HiddenTags.Contains(n.Tag))
                return null;

            if (n.IsText)
            {
                var t = CollapseWs(n.Text ?? "");
                if (t.Length == 0) return null;
                var tb = new TextBlock { Text = t, TextWrapping = TextWrapping.WrapWholeWords, Margin = new Thickness(0, 4, 0, 4) };
                return Finish(tb, n);
            }

            switch (n.Tag)
            {
                case "pre":
                    {
                        // Preserve whitespace and newlines (best-effort)
                        var txt = TransformWhitespace(GatherText(n) ?? string.Empty, "pre");
                        var tb = new TextBlock
                        {
                            Text = txt,
                            TextWrapping = TextWrapping.NoWrap,
                            IsTextSelectionEnabled = true,
                            FontFamily = new FontFamily("Consolas, Courier New, monospace"),
                        };
                        var scroller = new ScrollViewer
                        {
                            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                            Content = tb
                        };
                        return Finish(scroller, n);
                    }
                case "h1": return Finish(MakeHeading(n, 28), n);
                case "h2": return Finish(MakeHeading(n, 24), n);
                case "h3": return Finish(MakeHeading(n, 20), n);
                case "h4": return Finish(MakeHeading(n, 18), n);
                case "h5": return Finish(MakeHeading(n, 16), n);
                case "h6": return Finish(MakeHeading(n, 14), n);

                // Treat common blocks similarly
                case "p":
                case "div":
                case "section":
                case "article":
                case "main":
                case "span":
                case "li":
                case "header":
                case "nav":
                case "footer":
                case "address":
                    {
                        // Flex container shortcut
                        var cssSelf = TryGetCss(n);
                        if (cssSelf != null && string.Equals((cssSelf.Map != null && cssSelf.Map.ContainsKey("display")) ? cssSelf.Map["display"] : cssSelf.Display, "flex", StringComparison.OrdinalIgnoreCase))
                        {
                            var flex = await MakeFlexContainerAsync(n, baseUri, onNavigate, js, ct);
                            return Finish(flex, n);
                        }

                        // Build flow with inline composition (RichTextBlock), inline-block rows and an absolute overlay layer when needed
                        var flowPanel = new StackPanel { Orientation = Orientation.Vertical };
                        var absoluteItems = new List<Tuple<FrameworkElement, CssComputed>>();
                        StackPanel currentInlineRow = null;

                        RichTextBlock inlineRtb = null; // created lazily for consecutive inline content
                        Paragraph currentPara = null;

                        // Determine whitespace mode from CSS (normal, nowrap, pre, pre-wrap)
                        string wsMode = null;
                        try { if (cssSelf != null && cssSelf.Map != null) cssSelf.Map.TryGetValue("white-space", out wsMode); } catch { }
                        wsMode = NormalizeWhitespaceMode(wsMode);

                        Action ensureInline = () =>
                        {
                            if (inlineRtb == null)
                            {
                                inlineRtb = new RichTextBlock { TextWrapping = (wsMode == "nowrap" || wsMode == "pre") ? TextWrapping.NoWrap : TextWrapping.Wrap, IsTextSelectionEnabled = true };
                                currentPara = new Paragraph();
                                inlineRtb.Blocks.Add(currentPara);
                            }
                        };

                        Action flushInline = () =>
                        {
                            if (inlineRtb == null || currentPara == null) return;
                            if (currentPara.Inlines != null && currentPara.Inlines.Count > 0)
                            {
                                var parentCss = cssSelf;
                                if (parentCss != null) RendererStyles.ApplyTextStyle(inlineRtb, parentCss);
                                flowPanel.Children.Add(inlineRtb);
                            }
                            inlineRtb = null; currentPara = null;
                        };

                        foreach (var ch in n.Children)
                        {
                            var cssCh = TryGetCss(ch);
                            bool isAbs = cssCh != null && string.Equals(cssCh.Position, "absolute", StringComparison.OrdinalIgnoreCase);
                            bool isInlineBlock = cssCh != null && string.Equals(cssCh.Display, "inline-block", StringComparison.OrdinalIgnoreCase);
                            bool isInline = (cssCh != null && string.Equals(cssCh.Display, "inline", StringComparison.OrdinalIgnoreCase)) || ch.IsText || ch.Tag == "span" || ch.Tag == "a" || ch.Tag == "em" || ch.Tag == "strong" || ch.Tag == "b" || ch.Tag == "i" || ch.Tag == "u" || ch.Tag == "br" || ch.Tag == "small" || ch.Tag == "sup" || ch.Tag == "sub" || ch.Tag == "img" || ch.Tag == "input" || ch.Tag == "button";
                            bool isFixed = cssCh != null && string.Equals(cssCh.Position, "fixed", StringComparison.OrdinalIgnoreCase);
                            bool isSticky = cssCh != null && string.Equals(cssCh.Position, "sticky", StringComparison.OrdinalIgnoreCase);

                            if (isAbs)
                            {
                                flushInline();
                                var eltAbs = await RenderNodeAsync(ch, baseUri, onNavigate, js, ct); if (eltAbs != null) absoluteItems.Add(Tuple.Create(eltAbs, cssCh));
                                continue;
                            }
                            if (isFixed)
                            {
                                flushInline();
                                var eltFixed = await RenderNodeAsync(ch, baseUri, onNavigate, js, ct);
                                if (eltFixed != null)
                                {
                                    _pendingFixed.Add(System.Tuple.Create(eltFixed, cssCh));
                                }
                                continue;
                            }
                            if (isSticky)
                            {
                                flushInline();
                                var eltSticky = await RenderNodeAsync(ch, baseUri, onNavigate, js, ct);
                                if (eltSticky != null)
                                {
                                    try { AttachStickyBehavior(eltSticky, cssCh); } catch { }
                                }
                                continue;
                            }

                            if (isInline)
                            {
                                ensureInline();
                                AppendInline(currentPara, ch, baseUri, onNavigate, wsMode);
                                continue;
                            }

                            // Non-inline: flush inline text, then handle inline-block vs block
                            flushInline();

                            var elt = await RenderNodeAsync(ch, baseUri, onNavigate, js, ct);
                            if (elt == null) continue;

                            if (isInlineBlock)
                            {
                                if (currentInlineRow == null)
                                {
                                    currentInlineRow = new StackPanel { Orientation = Orientation.Horizontal };
                                    flowPanel.Children.Add(currentInlineRow);
                                }
                                currentInlineRow.Children.Add(elt);
                            }
                            else
                            {
                                currentInlineRow = null;
                                flowPanel.Children.Add(elt);
                            }
                        }

                        // flush trailing inline
                        flushInline();

                        if (absoluteItems.Count > 0)
                        {
                            var grid = new Grid();
                            grid.Children.Add(flowPanel);
                            var overlay = new Canvas();
                            foreach (var it in absoluteItems.OrderBy(t => (t.Item2 != null && t.Item2.ZIndex.HasValue ? t.Item2.ZIndex.Value : 0)))
                            {
                                var fe = it.Item1;
                                var css = it.Item2;
                                overlay.Children.Add(fe);
                                PositionOnCanvas(fe, css, grid);
                            }
                            grid.Children.Add(overlay);
                            return Finish(grid, n);
                        }

                        return Finish(flowPanel, n);
                    }

                case "noscript":
                    {
                        // We are a no-JS renderer; show <noscript> contents
                        var panel = new StackPanel();
                        foreach (var ch in n.Children)
                        {
                            var child = await RenderNodeAsync(ch, baseUri, onNavigate, js, ct);
                            if (child != null) panel.Children.Add(child);
                        }
                        return ApplyBoxesAndText(panel, n);
                    }

                case "picture":
                    {
                        var pic = await RenderPictureAsync(n, baseUri, ct);
                        if (pic != null) return ApplyBoxesAndText(pic, n);
                        return ApplyBoxesAndText(new Border { Height = 1, Opacity = 0 }, n);
                    }

                case "ul":
                case "ol":
                    return await MakeListAsync(n, n.Tag == "ol", baseUri, onNavigate, js, ct);

                case "a":
                    return Finish(MakeLink(n, baseUri, onNavigate, js), n);

                case "img":
                    return await MakeImageAsync(n, baseUri, ct);

                case "iframe":
                    {
                        // Same-origin embed; cross-origin -> preview card fallback
                        Uri src = null;
                        try { if (n.Attr != null && n.Attr.ContainsKey("src")) src = ResolveUri(baseUri, n.Attr["src"]); } catch { }
                        var box = new Border
                        {
                            BorderThickness = new Thickness(1),
                            BorderBrush = new SolidColorBrush(Windows.UI.Colors.LightGray),
                            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(8, 255, 255, 255)),
                            Padding = new Thickness(0),
                            Margin = new Thickness(0, 6, 0, 6)
                        };

                        // Honor width/height attributes as hints
                        try
                        {
                            double w, h;
                            string sw, sh;
                            if (n.Attr != null && n.Attr.TryGetValue("width", out sw) && double.TryParse((sw ?? "").Replace("px", "").Trim(), out w)) box.Width = w;
                            if (n.Attr != null && n.Attr.TryGetValue("height", out sh) && double.TryParse((sh ?? "").Replace("px", "").Trim(), out h)) box.Height = h;
                        }
                        catch { }

                        FrameworkElement child = null;
                        bool sameOrigin = false;
                        try
                        {
                            if (src != null && baseUri != null)
                                sameOrigin = string.Equals(src.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
                                             string.Equals(src.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase) &&
                                             src.Port == baseUri.Port;
                        }
                        catch { }

                        if (src != null && HtmlLoader != null)
                        {
                            try
                            {
                                var html = await HtmlLoader(src);
                                if (!string.IsNullOrWhiteSpace(html))
                                {
                                    var parser = new HtmlLiteParser(html);
                                    var doc2 = parser.Parse();
                                    if (sameOrigin)
                                    {
                                        // Build a nested subtree (no external CSS recompute here)
                                        var inner = await BuildAsync(doc2, src, onNavigate, js, ct);
                                        child = inner ?? new TextBlock { Text = src.AbsoluteUri, Opacity = 0.7 };
                                    }
                                    else
                                    {
                                        // Cross-origin: show preview card
                                        child = CreateOpenGraphPreview(doc2, src, onNavigate) ?? new TextBlock { Text = src.Host, Opacity = 0.7 };
                                    }
                                }
                            }
                            catch { }
                        }

                        if (child == null)
                        {
                            // Fallback simple button to open target
                            var btn = new Button { Content = src != null ? ("Open " + (src.Host ?? "")) : "Open", HorizontalAlignment = HorizontalAlignment.Left };
                            if (src != null && onNavigate != null) btn.Click += (s, e) => onNavigate(src);
                            child = btn;
                        }

                        // Wrap in scroller to emulate iframe scrolling area
                        var scroller = new ScrollViewer
                        {
                            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                            Content = child
                        };
                        box.Child = scroller;
                        return Finish(box, n);
                    }

                case "hr":
                    {
                        var line = new Border { Height = 1, Background = new SolidColorBrush(Windows.UI.Colors.Gray), Opacity = 0.4 };
                        return ApplyBoxesAndText(line, n);
                    }

                case "br":
                    return ApplyBoxesAndText(new Border { Height = 8, Opacity = 0 }, n);

                case "table":
                    return await MakeTableAsync(n, baseUri, onNavigate, js, ct);

                case "video":
                    return await MakeVideoAsync(n, baseUri, ct);

                case "thead":
                case "tbody":
                case "tfoot":
                    {
                        var wrap = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 6, 0, 6) };
                        foreach (var tr in n.Children.Where(c => c.Tag == "tr"))
                        {
                            var rowElt = await RenderNodeAsync(tr, baseUri, onNavigate, js, ct);
                            if (rowElt != null) wrap.Children.Add(rowElt);
                        }
                        return Finish(wrap, n);
                    }

                case "tr":
                    {
                        var orphan = new StackPanel { Orientation = Orientation.Horizontal };
                        foreach (var cell in n.Children.Where(c => c.Tag == "td" || c.Tag == "th"))
                        {
                            var cellContent = await RenderNodeAsync(cell, baseUri, onNavigate, js, ct);
                            if (cellContent == null) cellContent = new TextBlock { Text = CollapseWs(GatherText(cell)) };
                            var border = new Border { BorderThickness = new Thickness(0.5), BorderBrush = new SolidColorBrush(Windows.UI.Colors.DimGray), Padding = new Thickness(6, 4, 6, 4), Child = cellContent };
                            orphan.Children.Add(border);
                        }
                        return Finish(orphan, n);
                    }

                case "th":
                case "td":
                    return Finish(MakeParagraph(n), n);

                case "form":
                    {
                        if (IsSearchHost(baseUri) && IsSearchForm(n))
                        {
                            if (_renderedOneSearchForm)
                                return new Border { Height = 0, Opacity = 0 }; // skip duplicates
                            _renderedOneSearchForm = true;
                        }
                        return await MakeFormAsync(n, baseUri, onNavigate, js, ct);
                    }

                case "input":
                case "button":
                case "label":
                case "select":
                case "textarea":
                    return Finish(RenderLooseInput(n), n);

                // emphasizers
                case "strong":
                case "b": return Finish(MakeHeading(n, 16), n);
                case "em":
                case "i":
                    if (IsMaterialIcon(n)) return MakeMaterialIcon(n);
                    return MakeParagraphStyled(n, isItalic: true);
                case "small": return Finish(MakeParagraphStyled(n, sizeOverride: 13), n);
                case "center":
                    {
                        var fe = MakeParagraph(n);
                        var tb = fe as TextBlock; if (tb != null) tb.TextAlignment = TextAlignment.Center;
                        return Finish(fe, n);
                    }
                case "u": return Finish(MakeParagraphStyled(n, isItalic: false), n);
                case "code": return Finish(MakeCodeInline(n), n);
                case "blockquote": return await MakeBlockquote(n, baseUri, onNavigate, js, ct);

                default:
                    {
                        var panel = new StackPanel { Orientation = Orientation.Vertical };
                        foreach (var ch in n.Children)
                        {
                            var elt = await RenderNodeAsync(ch, baseUri, onNavigate, js, ct);
                            if (elt != null) panel.Children.Add(elt);
                        }
                        return Finish(panel, n);
                    }
            }
        }

        // ---------- Streaming build (attach container immediately; add children incrementally) ----------
        public FrameworkElement BuildStreaming(LiteElement root, Uri baseUri, Action<Uri> onNavigate, JavaScriptEngine js = null, CancellationToken ct = default(CancellationToken), int yieldEvery = 20)
        {
            _renderedOneSearchForm = false;
            _baseUriForResources = baseUri;

            // Resolve <base href>
            try
            {
                var baseTag = root.Descendants().FirstOrDefault(n => n.Tag == "base");
                if (baseTag != null && baseTag.Attr != null)
                {
                    string b; if (baseTag.Attr.TryGetValue("href", out b))
                    {
                        Uri bu; if (Uri.TryCreate(b, UriKind.Absolute, out bu)) baseUri = bu; else if (baseUri != null && Uri.TryCreate(baseUri, b, out bu)) baseUri = bu;
                    }
                }
            }
            catch { }

            var body = root.Descendants().FirstOrDefault(n => n.Tag == "body") ?? root;
            var panel = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(8, 8, 8, 24) };

            // Apply computed/inline styles to body container early (background etc.)
            try { ApplyComputedStyles(panel, body); ApplyInlineStyles(panel, body); } catch { }

            FrameworkElement rootVisual = panel;
            try
            {
                // Wrap body/html background if present (same logic as BuildAsync)
                Brush bg = null;
                if (ComputedStyles != null)
                {
                    try
                    {
                        CssComputed cssBody; var bodyKey = body;
                        if (bodyKey != null && ComputedStyles.TryGetValue(bodyKey, out cssBody) && cssBody != null && cssBody.Background != null) bg = cssBody.Background;
                        if (bg == null)
                        {
                            var htmlKey = ComputedStyles.Keys.FirstOrDefault(k => string.Equals(k.Tag, "html", StringComparison.OrdinalIgnoreCase));
                            CssComputed cssHtml; if (htmlKey != null && ComputedStyles.TryGetValue(htmlKey, out cssHtml) && cssHtml != null && cssHtml.Background != null) bg = cssHtml.Background;
                        }
                    }
                    catch { }
                }
                if (bg != null)
                {
                    var wrapper = new Border { Background = bg, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, Padding = panel.Margin };
                    panel.Margin = new Thickness(0); wrapper.Child = panel; rootVisual = wrapper;
                }
            }
            catch { }

            // Host overlay for fixed elements; ensure it does not intercept input
            var grid = new Grid();
            grid.Children.Add(rootVisual);
            _fixedOverlay = new Canvas { IsHitTestVisible = false, Background = null };
            grid.Children.Add(_fixedOverlay);

            // Stream building of body children
            int added = 0; int lastFixed = 0;
            Func<Task> stream = async () => // capture UI context; yields keep UI responsive
            {
                foreach (var child in body.Children)
                {
                    if (ct.IsCancellationRequested) break;
                    FrameworkElement elt = null;
                    try { elt = await RenderNodeAsync(child, baseUri, onNavigate, js, ct); } catch { }
                    if (elt != null)
                    {
                        try { panel.Children.Add(elt); } catch { }
                    }
                    // Move any newly queued fixed elements into overlay
                    try
                    {
                        while (lastFixed < _pendingFixed.Count)
                        {
                            var kv = _pendingFixed[lastFixed++];
                            try { _fixedOverlay.Children.Add(kv.Item1); PositionOnCanvas(kv.Item1, kv.Item2, grid); } catch { }
                        }
                    }
                    catch { }
                    added++;
                    if (added % Math.Max(1, yieldEvery) == 0)
                    {
                        try { await Task.Yield(); } catch { }
                    }
                }
            };
            try { var _ = stream(); } catch { }
            return grid;
        }

        // ---------- Minimal Flexbox (row/column, grow/shrink, align/justify subset) ----------
        private async Task<FrameworkElement> MakeFlexContainerAsync(LiteElement n, Uri baseUri, Action<Uri> onNavigate, JavaScriptEngine js, CancellationToken ct)
        {
            var cssSelf = TryGetCss(n);
            string dir = "row", justify = "flex-start", align = "stretch", wrap = "nowrap";
            try { string v; if (cssSelf != null && cssSelf.Map != null && cssSelf.Map.TryGetValue("flex-direction", out v)) dir = (v ?? "row").Trim().ToLowerInvariant(); } catch { }
            try { string v; if (cssSelf != null && cssSelf.Map != null && cssSelf.Map.TryGetValue("justify-content", out v)) justify = (v ?? "flex-start").Trim().ToLowerInvariant(); } catch { }
            try { string v; if (cssSelf != null && cssSelf.Map != null && cssSelf.Map.TryGetValue("align-items", out v)) align = (v ?? "stretch").Trim().ToLowerInvariant(); } catch { }
            try { string v; if (cssSelf != null && cssSelf.Map != null && cssSelf.Map.TryGetValue("flex-wrap", out v)) wrap = (v ?? "nowrap").Trim().ToLowerInvariant(); } catch { }

            bool isRow = !string.Equals(dir, "column", StringComparison.OrdinalIgnoreCase);

            // If no grow specified, fall back to StackPanel for simplicity
            var items = new List<Tuple<FrameworkElement, double /*grow*/>>();
            foreach (var ch in n.Children)
            {
                ct.ThrowIfCancellationRequested();
                var elt = await RenderNodeAsync(ch, baseUri, onNavigate, js, ct);
                if (elt == null) continue;
                var css = TryGetCss(ch);
                double grow = 0;
                try
                {
                    string fv;
                    if (css != null && css.Map != null)
                    {
                        if (css.Map.TryGetValue("flex-grow", out fv)) double.TryParse(fv, out grow);
                        else if (css.Map.TryGetValue("flex", out fv))
                        {
                            // parse "grow shrink basis" or single number
                            var parts = (fv ?? "").Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length > 0) double.TryParse(parts[0], out grow);
                        }
                    }
                }
                catch { grow = 0; }
                items.Add(Tuple.Create(elt, grow));
            }

            bool anyGrow = items.Any(t => t.Item2 > 0.0);
            if (!anyGrow)
            {
                // If wrapping is requested, use a wrap panel approximation
                if (!string.Equals(wrap, "nowrap", StringComparison.OrdinalIgnoreCase))
                {
                    var wp = new SimpleWrapPanel { Orientation = isRow ? Orientation.Horizontal : Orientation.Vertical };
                    foreach (var it in items) { ApplyFlexChildAlignment(it.Item1, isRow, align); wp.Children.Add(it.Item1); }
                    // align-content approximation (cross-axis): center/end/stretch -> container alignment
                    if (isRow)
                    {
                        if (align == "center") wp.VerticalAlignment = VerticalAlignment.Center;
                        else if (align == "flex-end" || align == "end") wp.VerticalAlignment = VerticalAlignment.Bottom;
                        else wp.VerticalAlignment = VerticalAlignment.Stretch;
                    }
                    else
                    {
                        if (align == "center") wp.HorizontalAlignment = HorizontalAlignment.Center;
                        else if (align == "flex-end" || align == "end") wp.HorizontalAlignment = HorizontalAlignment.Right;
                        else wp.HorizontalAlignment = HorizontalAlignment.Stretch;
                    }
                    // justify-content space-between/around are hard with wrapping; leave as default
                    return wp;
                }

                // Single line: build using spacers for space-between/around
                if (string.Equals(justify, "space-between", StringComparison.OrdinalIgnoreCase) || string.Equals(justify, "space-around", StringComparison.OrdinalIgnoreCase))
                {
                    return BuildJustifiedLine(items.Select(t => t.Item1).ToList(), isRow, justify, align);
                }

                var sp = new StackPanel { Orientation = isRow ? Orientation.Horizontal : Orientation.Vertical };
                foreach (var it in items) { ApplyFlexChildAlignment(it.Item1, isRow, align); sp.Children.Add(it.Item1); }
                ApplyJustify(sp, isRow, justify);
                return sp;
            }

            // Use Grid with star sizing on the primary axis to emulate flex-grow
            var grid = new Grid();
            if (isRow)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    var grow = items[i].Item2;
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = grow > 0 ? new GridLength(grow, GridUnitType.Star) : GridLength.Auto });
                }
                for (int i = 0; i < items.Count; i++)
                {
                    var fe = items[i].Item1; ApplyFlexChildAlignment(fe, isRow, align);
                    Grid.SetColumn(fe, i); grid.Children.Add(fe);
                }
                // Justify: for star sizing, spacing is handled by stars; for non-grow items, approximate via HorizontalAlignment on grid
                ApplyJustify(grid, true, justify);
            }
            else
            {
                for (int i = 0; i < items.Count; i++)
                {
                    var grow = items[i].Item2;
                    grid.RowDefinitions.Add(new RowDefinition { Height = grow > 0 ? new GridLength(grow, GridUnitType.Star) : GridLength.Auto });
                }
                for (int i = 0; i < items.Count; i++)
                {
                    var fe = items[i].Item1; ApplyFlexChildAlignment(fe, isRow, align);
                    Grid.SetRow(fe, i); grid.Children.Add(fe);
                }
                ApplyJustify(grid, false, justify);
            }
            return grid;
        }

        private static void ApplyFlexChildAlignment(FrameworkElement fe, bool isRow, string align)
        {
            try
            {
                if (isRow)
                {
                    // align-items affects vertical alignment in row direction
                    if (align == "center") fe.VerticalAlignment = VerticalAlignment.Center;
                    else if (align == "flex-start" || align == "start") fe.VerticalAlignment = VerticalAlignment.Top;
                    else if (align == "flex-end" || align == "end") fe.VerticalAlignment = VerticalAlignment.Bottom;
                    else fe.VerticalAlignment = VerticalAlignment.Stretch;
                }
                else
                {
                    if (align == "center") fe.HorizontalAlignment = HorizontalAlignment.Center;
                    else if (align == "flex-start" || align == "start") fe.HorizontalAlignment = HorizontalAlignment.Left;
                    else if (align == "flex-end" || align == "end") fe.HorizontalAlignment = HorizontalAlignment.Right;
                    else fe.HorizontalAlignment = HorizontalAlignment.Stretch;
                }
            }
            catch { }
        }

        private static void ApplyJustify(FrameworkElement cont, bool isRow, string justify)
        {
            try
            {
                // Approximate: map start/center/end to container alignment; space-between/around are not precisely supported
                if (isRow)
                {
                    if (justify == "center") cont.HorizontalAlignment = HorizontalAlignment.Center;
                    else if (justify == "flex-end" || justify == "end") cont.HorizontalAlignment = HorizontalAlignment.Right;
                    else cont.HorizontalAlignment = HorizontalAlignment.Stretch;
                }
                else
                {
                    if (justify == "center") cont.VerticalAlignment = VerticalAlignment.Center;
                    else if (justify == "flex-end" || justify == "end") cont.VerticalAlignment = VerticalAlignment.Bottom;
                    else cont.VerticalAlignment = VerticalAlignment.Stretch;
                }
            }
            catch { }
        }

        private static FrameworkElement BuildJustifiedLine(List<FrameworkElement> elems, bool isRow, string mode, string align)
        {
            try
            {
                var grid = new Grid();
                if (elems == null || elems.Count == 0) return grid;
                if (isRow)
                {
                    bool around = string.Equals(mode, "space-around", StringComparison.OrdinalIgnoreCase);
                    if (around) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    for (int i = 0; i < elems.Count; i++)
                    {
                        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                        if (i < elems.Count - 1) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    }
                    if (around) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    int col = around ? 1 : 0;
                    for (int i = 0; i < elems.Count; i++)
                    {
                        var fe = elems[i]; ApplyFlexChildAlignment(fe, true, align);
                        Grid.SetColumn(fe, col); grid.Children.Add(fe);
                        col += 2; // skip spacer
                    }
                }
                else
                {
                    bool around = string.Equals(mode, "space-around", StringComparison.OrdinalIgnoreCase);
                    if (around) grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                    for (int i = 0; i < elems.Count; i++)
                    {
                        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                        if (i < elems.Count - 1) grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                    }
                    if (around) grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                    int row = around ? 1 : 0;
                    for (int i = 0; i < elems.Count; i++)
                    {
                        var fe = elems[i]; ApplyFlexChildAlignment(fe, false, align);
                        Grid.SetRow(fe, row); grid.Children.Add(fe);
                        row += 2;
                    }
                }
                return grid;
            }
            catch { return new StackPanel { Orientation = isRow ? Orientation.Horizontal : Orientation.Vertical }; }
        }

        // ---------- Simple elements ----------
        private FrameworkElement MakeHeading(LiteElement n, double size)
        {
            var tb = new TextBlock
            {
                TextWrapping = TextWrapping.WrapWholeWords,
                FontWeight = FontWeights.SemiBold,
                FontSize = size,
                Text = CollapseWs(GatherText(n))
            };
            return ApplyBoxesAndText(tb, n);
        }

        private FrameworkElement MakeParagraph(LiteElement n)
        {
            var tb = new TextBlock
            {
                TextWrapping = TextWrapping.WrapWholeWords,
                Text = CollapseWs(GatherText(n))
            };
            return ApplyBoxesAndText(tb, n);
        }

        private FrameworkElement MakeParagraphStyled(LiteElement n, bool isItalic = false, double? sizeOverride = null)
        {
            var tb = new TextBlock { TextWrapping = TextWrapping.WrapWholeWords, Text = CollapseWs(GatherText(n)) };
            if (n.Tag == "u") { var u = new Underline(); u.Inlines.Add(new Run { Text = tb.Text }); tb.Inlines.Clear(); tb.Inlines.Add(u); }
            if (isItalic) tb.FontStyle = FontStyle.Italic;
            if (sizeOverride.HasValue) tb.FontSize = sizeOverride.Value;
            return ApplyBoxesAndText(tb, n);
        }

        private FrameworkElement MakeCodeInline(LiteElement n)
        {
            var tb = new TextBlock
            {
                TextWrapping = TextWrapping.WrapWholeWords,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 14,
                Text = CollapseWs(GatherText(n))
            };
            var chip = new Border
            {
                CornerRadius = new CornerRadius(2),
                Padding = new Thickness(4, 1, 4, 1),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(30, 255, 255, 255)),
                Child = tb
            };
            return ApplyBoxesAndText(chip, n);
        }

        private FrameworkElement MakePre(LiteElement n)
        {
            var raw = n.IsText ? (n.Text ?? "") : GatherText(n);
            raw = WebUtility.HtmlDecode(raw);

            var tb = new TextBlock
            {
                FontFamily = new FontFamily("Consolas"),
                FontSize = 14,
                Text = raw,
                TextWrapping = TextWrapping.NoWrap,
                IsTextSelectionEnabled = true
            };
            var scroller = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = tb
            };
            var box = new Border
            {
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(24, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Windows.UI.Colors.DimGray),
                BorderThickness = new Thickness(0.5),
                Padding = new Thickness(8, 6, 8, 6),
                Child = scroller
            };
            return ApplyBoxesAndText(box, n);
        }

        private async Task<FrameworkElement> MakeListAsync(LiteElement n, bool ordered, Uri baseUri, Action<Uri> onNavigate, JavaScriptEngine js, CancellationToken ct)
        {
            // Decide rendering mode: inline/horizontal with no bullets vs vertical with bullets
            bool listStyleNone = false;
            bool inlineItems = false;
            try
            {
                var cssUl = TryGetCss(n);
                if (cssUl != null && cssUl.Map != null)
                {
                    string ls; if (cssUl.Map.TryGetValue("list-style", out ls) && !string.IsNullOrWhiteSpace(ls) && ls.ToLowerInvariant().Contains("none")) listStyleNone = true;
                    string lst; if (cssUl.Map.TryGetValue("list-style-type", out lst) && !string.IsNullOrWhiteSpace(lst) && lst.ToLowerInvariant().Contains("none")) listStyleNone = true;
                    string disp; if (cssUl.Map.TryGetValue("display", out disp) && !string.IsNullOrWhiteSpace(disp) && disp.ToLowerInvariant().Contains("flex")) inlineItems = true;
                }
            }
            catch { }

            var liNodes = n.Children.Where(c => c.Tag == "li").ToList();
            foreach (var li in liNodes)
            {
                try
                {
                    var cssLi = TryGetCss(li);
                    if (cssLi != null && cssLi.Map != null)
                    {
                        string disp; if (cssLi.Map.TryGetValue("display", out disp) && !string.IsNullOrWhiteSpace(disp))
                        {
                            var d = disp.ToLowerInvariant(); if (d.Contains("inline")) inlineItems = true;
                        }
                        string ls; if (cssLi.Map.TryGetValue("list-style", out ls) && !string.IsNullOrWhiteSpace(ls) && ls.ToLowerInvariant().Contains("none")) listStyleNone = true;
                        string lst; if (cssLi.Map.TryGetValue("list-style-type", out lst) && !string.IsNullOrWhiteSpace(lst) && lst.ToLowerInvariant().Contains("none")) listStyleNone = true;
                    }
                }
                catch { }
            }

            if (inlineItems || listStyleNone)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 6) };
                bool first = true;
                foreach (var li in liNodes)
                {
                    ct.ThrowIfCancellationRequested();
                    var content = await RenderNodeAsync(li, baseUri, onNavigate, js, ct);
                    if (content == null) content = new TextBlock { Text = CollapseWs(GatherText(li)) };
                    if (!first) content.Margin = new Thickness(12, 0, 0, 0);
                    first = false;
                    row.Children.Add(content);
                }
                return Finish(row, n);
            }
            else
            {
                var stack = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 6, 0, 6) };
                int i = 1;
                foreach (var li in liNodes)
                {
                    ct.ThrowIfCancellationRequested();
                    var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
                    var bullet = new TextBlock { Text = ordered ? (i++).ToString() + "." : "•", Width = 18, HorizontalAlignment = HorizontalAlignment.Left };
                    var content = await RenderNodeAsync(li, baseUri, onNavigate, js, ct);
                    if (content == null) content = new TextBlock { Text = CollapseWs(GatherText(li)) };
                    content.Margin = new Thickness(6, 0, 0, 0);
                    row.Children.Add(bullet);
                    row.Children.Add(content);
                    stack.Children.Add(row);
                }
                return Finish(stack, n);
            }
        }

        private static readonly Brush LinkBrush = new SolidColorBrush(Windows.UI.Colors.DodgerBlue);

        private FrameworkElement MakeLink(LiteElement n, Uri baseUri, Action<Uri> onNavigate, JavaScriptEngine js)
        {
            string text = CollapseWs(GatherText(n));
            string href = null; if (n.Attr != null) n.Attr.TryGetValue("href", out href);
            string id = null; try { if (n.Attr != null) n.Attr.TryGetValue("id", out id); } catch { }
            var abs = ResolveUri(baseUri, href);

            // Google redirector normalization: /url?url=<target> or /url?q=<target>
            try
            {
                if (abs == null && !string.IsNullOrWhiteSpace(href) && baseUri != null)
                {
                    var host = baseUri.Host ?? string.Empty;
                    if (host.IndexOf("google.", StringComparison.OrdinalIgnoreCase) >= 0 && href.StartsWith("/url", StringComparison.OrdinalIgnoreCase))
                    {
                        int qidx = href.IndexOf('?');
                        if (qidx >= 0 && qidx < href.Length - 1)
                        {
                            var query = href.Substring(qidx + 1);
                            string target = null;
                            foreach (var part in query.Split('&'))
                            {
                                var kv = part.Split(new[] { '=' }, 2);
                                if (kv.Length == 2)
                                {
                                    var name = kv[0]; var val = Uri.UnescapeDataString(kv[1]);
                                    if (string.Equals(name, "url", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "q", StringComparison.OrdinalIgnoreCase))
                                    {
                                        target = val; break;
                                    }
                                }
                            }
                            if (!string.IsNullOrWhiteSpace(target))
                            {
                                Uri t;
                                if (Uri.TryCreate(target, UriKind.Absolute, out t)) abs = t;
                                else if (Uri.TryCreate(baseUri, target, out t)) abs = t;
                            }
                        }
                    }
                }
            }
            catch { }

            if (string.IsNullOrWhiteSpace(text))
            {
                var imgChild = n.Children.FirstOrDefault(c => c.Tag == "img" && c.Attr != null && c.Attr.ContainsKey("alt"));
                if (imgChild != null) text = CollapseWs(imgChild.Attr["alt"] ?? "");
            }
            if (string.IsNullOrWhiteSpace(text) && n.Attr != null)
            {
                string t;
                if (n.Attr.TryGetValue("title", out t) && !string.IsNullOrWhiteSpace(t)) text = t;
                else if (n.Attr.TryGetValue("aria-label", out t) && !string.IsNullOrWhiteSpace(t)) text = t;
            }
            if (string.IsNullOrWhiteSpace(text)) text = string.IsNullOrEmpty(href) ? "(link)" : href;

            var hb = new HyperlinkButton
            {
                Content = text,
                Foreground = LinkBrush,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 4, 0, 4),
                Padding = new Thickness(0)
            };
            try { Windows.UI.Xaml.Automation.AutomationProperties.SetName(hb, text); } catch { }
            try { hb.IsTabStop = true; } catch { }
            // Key handling falls through to Click via default behaviors
            ToolTipService.SetToolTip(hb, abs != null ? (object)abs.AbsoluteUri : href);

            if (!string.IsNullOrWhiteSpace(href) && href.Trim().StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
            {
                abs = null; // strip unsafe javascript: URLs
            }

            // Additional google redirector forms (e.g., /url=/httpservice/retry/enablejs or /url=<absolute>)
            try
            {
                if (abs == null && !string.IsNullOrWhiteSpace(href) && baseUri != null)
                {
                    var host = baseUri.Host ?? string.Empty;
                    var trimmed = href.Trim();
                    if (host.IndexOf("google.", StringComparison.OrdinalIgnoreCase) >= 0 && trimmed.StartsWith("/url=", StringComparison.OrdinalIgnoreCase))
                    {
                        var after = trimmed.Substring(5); // after '/url='
                        // If it looks like an absolute URL, use it; otherwise, ignore (enablejs etc.)
                        Uri t;
                        if (Uri.TryCreate(after, UriKind.Absolute, out t)) abs = t;
                        else if (after.StartsWith("/httpservice/retry/enablejs", StringComparison.OrdinalIgnoreCase)) abs = null; // ignore JS-enabler stubs
                    }
                }
            }
            catch { }

            // Normalize Google redirectors for absolute links too (https://google.com/url?... or /url=...)
            try
            {
                if (abs != null)
                {
                    var host = abs.Host ?? string.Empty;
                    if (host.IndexOf("google.", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        var path = abs.AbsolutePath ?? string.Empty;
                        Uri resolvedTarget = null;

                        if (string.Equals(path, "/url", StringComparison.OrdinalIgnoreCase))
                        {
                            var q = (abs.Query ?? string.Empty).TrimStart('?');
                            string target = null;
                            var parts = q.Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries);
                            for (int i = 0; i < parts.Length; i++)
                            {
                                var kv = parts[i].Split(new[] { '=' }, 2);
                                if (kv.Length == 2)
                                {
                                    var name = kv[0];
                                    var val = Uri.UnescapeDataString(kv[1] ?? "");
                                    if (string.Equals(name, "url", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "q", StringComparison.OrdinalIgnoreCase))
                                    { target = val; break; }
                                }
                            }
                            if (!string.IsNullOrWhiteSpace(target))
                            {
                                // Ignore JS enabler
                                if (target.StartsWith("/httpservice/retry/enablejs", StringComparison.OrdinalIgnoreCase)) { resolvedTarget = null; }
                                else
                                {
                                    Uri t;
                                    if (Uri.TryCreate(target, UriKind.Absolute, out t)) resolvedTarget = t;
                                    else if (baseUri != null && Uri.TryCreate(baseUri, target, out t)) resolvedTarget = t;
                                }
                            }
                        }
                        else if (path.StartsWith("/url=", StringComparison.OrdinalIgnoreCase))
                        {
                            var target = Uri.UnescapeDataString(path.Substring(5));
                            if (!string.IsNullOrWhiteSpace(target) && !target.StartsWith("/httpservice/retry/enablejs", StringComparison.OrdinalIgnoreCase))
                            {
                                Uri t;
                                if (Uri.TryCreate(target, UriKind.Absolute, out t)) resolvedTarget = t;
                                else if (baseUri != null && Uri.TryCreate(baseUri, target, out t)) resolvedTarget = t;
                            }
                        }

                        if (resolvedTarget != null) abs = resolvedTarget; else if (!string.Equals(path, "/url", StringComparison.OrdinalIgnoreCase) && !path.StartsWith("/url=", StringComparison.OrdinalIgnoreCase)) { /* keep abs */ }
                        else if (resolvedTarget == null) { abs = null; }
                    }
                }
            }
            catch { }

            if (abs != null && onNavigate != null)
                hb.Click += (s, e) =>
                {
                    bool cancel = false;
                    // Inline JS handler may cancel default ("return false;")
                    string onclick;
                    if (n.Attr != null && n.Attr.TryGetValue("onclick", out onclick) && Js != null)
                    {
                        string elId = null; try { if (n.Attr != null) n.Attr.TryGetValue("id", out elId); } catch { }
                        var script = PreprocessInlineHandler(onclick, elId);
                        cancel = Js.RunInline(script, new JsContext { BaseUri = baseUri });
                    }
                    // Fire addEventListener listeners synchronously to honor preventDefault/stopPropagation
                    bool cancelDom = false;
                    try { if (!string.IsNullOrWhiteSpace(id) && Js != null) cancelDom = Js.RaiseElementEventSync(id, "click"); } catch { cancelDom = false; }
                    if (cancel || cancelDom)
                    {
                        TrySetHandled(e);
                        return;
                    }
                    if (abs != null) onNavigate(abs);
                };

            if (abs != null)
            {
                hb.PointerEntered += (s, e) => { StatusMessage?.Invoke(abs.AbsoluteUri); };
                hb.PointerExited += (s, e) => { StatusMessage?.Invoke(string.Empty); };
                hb.Holding += (s, e) =>
                {
                    if (e.HoldingState == Windows.UI.Input.HoldingState.Started) LinkLongPressed?.Invoke(abs);
                };
            }

            return hb;
        }

        private FrameworkElement RenderLooseInput(LiteElement n)
        {
            string type = null; if (n.Attr != null) n.Attr.TryGetValue("type", out type);
            type = (type ?? "text").ToLowerInvariant();

            if (n.Tag == "textarea")
                return new TextBox { AcceptsReturn = true, Height = 80, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 6) };

            if (type == "submit" || n.Tag == "button")
            {
                var btn = new Button { Content = CollapseWs(GatherText(n)).Length > 0 ? CollapseWs(GatherText(n)) : "Submit", Margin = new Thickness(0, 4, 0, 4) };
                // Add click event handling
                btn.Click += (s, e) =>
                {
                    bool cancel = false;
                    try
                    {
                        if (Js != null)
                        {
                            string id = null; try { if (n.Attr != null) n.Attr.TryGetValue("id", out id); } catch { }
                            if (!string.IsNullOrWhiteSpace(id))
                            {
                                cancel = Js.RaiseElementEventSync(id, "click");
                            }
                        }
                    }
                    catch { }
                    if (cancel) { TrySetHandled(e); }
                };
                return btn;
            }

            return new TextBox { Margin = new Thickness(0, 4, 0, 4) };
        }

        private sealed class OptionItem
        {
            public string Text { get; set; }
            public string Value { get; set; }
            public override string ToString() => Text ?? Value ?? "";
        }

        private async Task<FrameworkElement> MakeFormAsync(LiteElement form, Uri baseUri, Action<Uri> onNavigate, JavaScriptEngine js, CancellationToken ct)
        {
            var panel = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 6, 0, 6) };

            var inputsSingle = new Dictionary<string, Control>(StringComparer.OrdinalIgnoreCase);
            var inputsMulti = new Dictionary<string, List<Control>>(StringComparer.OrdinalIgnoreCase);
            var staticInputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            string submitText = "Submit";
            var textBoxes = new List<TextBox>();

            // Flatten descendants
            var all = new List<LiteElement>();
            var stack = new Stack<LiteElement>();
            foreach (var ch in form.Children) stack.Push(ch);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                all.Add(cur);
                for (int i = cur.Children.Count - 1; i >= 0; i--) stack.Push(cur.Children[i]);
            }

            foreach (var child in all)
            {
                ct.ThrowIfCancellationRequested();
                if (child.Attr == null) continue;

                // Skip disabled
                if (child.Attr.ContainsKey("disabled")) continue;

                string name;

                if (child.Tag == "input" && child.Attr.TryGetValue("name", out name))
                {
                    string type; child.Attr.TryGetValue("type", out type);
                    type = (type ?? "text").ToLowerInvariant();

                    if (type == "hidden")
                    {
                        string val; child.Attr.TryGetValue("value", out val);
                        staticInputs[name] = val ?? "";
                        continue;
                    }

                    if (type == "checkbox")
                    {
                        var cb = new CheckBox { Margin = new Thickness(0, 4, 0, 4) };
                        string v; child.Attr.TryGetValue("value", out v);
                        cb.Content = CollapseWs(DictGet(child.Attr, "label") ?? child.Text ?? name);
                        panel.Children.Add(cb);
                        if (!inputsMulti.ContainsKey(name)) inputsMulti[name] = new List<Control>();
                        inputsMulti[name].Add(cb);
                        continue;
                    }

                    if (type == "radio")
                    {
                        var rb = new RadioButton { Margin = new Thickness(0, 4, 0, 4), GroupName = name };
                        string v; child.Attr.TryGetValue("value", out v);
                        rb.Content = CollapseWs(DictGet(child.Attr, "label") ?? child.Text ?? (v ?? name));
                        panel.Children.Add(rb);
                        if (!inputsMulti.ContainsKey(name)) inputsMulti[name] = new List<Control>();
                        inputsMulti[name].Add(rb);
                        continue;
                    }

                    if (type == "text" || type == "search" || type == "email" || type == "url" || type == "password")
                    {
                        var tb = new TextBox { Margin = new Thickness(0, 4, 0, 4) };
                        string val; if (child.Attr.TryGetValue("value", out val)) tb.Text = val;
                        panel.Children.Add(tb);
                        inputsSingle[name] = tb;
                        textBoxes.Add(tb);
                        continue;
                    }

                    if (type == "submit")
                    {
                        string value;
                        if (child.Attr.TryGetValue("value", out value) && !string.IsNullOrWhiteSpace(value))
                            submitText = value;
                        continue;
                    }
                }
                else if (child.Tag == "textarea" && child.Attr.TryGetValue("name", out name))
                {
                    var tb = new TextBox { AcceptsReturn = true, Height = 80, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4) };
                    panel.Children.Add(tb);
                    inputsSingle[name] = tb;
                    textBoxes.Add(tb);
                }
                else if (child.Tag == "select" && child.Attr.TryGetValue("name", out name))
                {
                    bool multiple = child.Attr.ContainsKey("multiple");
                    var options = child.Children.Where(c => c.Tag == "option").ToList();

                    if (multiple)
                    {
                        var lb = new ListBox { SelectionMode = SelectionMode.Multiple, Margin = new Thickness(0, 4, 0, 4) };
                        foreach (var opt in options)
                        {
                            var it = new OptionItem
                            {
                                Text = CollapseWs(opt.Text ?? DictGet(opt.Attr, "label") ?? DictGet(opt.Attr, "value")),
                                Value = DictGet(opt.Attr, "value") ?? CollapseWs(opt.Text)
                            };
                            lb.Items.Add(it);
                        }
                        panel.Children.Add(lb);
                        if (!inputsMulti.ContainsKey(name)) inputsMulti[name] = new List<Control>();
                        inputsMulti[name].Add(lb);
                    }
                    else
                    {
                        var combo = new ComboBox { Margin = new Thickness(0, 4, 0, 4) };
                        foreach (var opt in options)
                        {
                            var it = new OptionItem
                            {
                                Text = CollapseWs(opt.Text ?? DictGet(opt.Attr, "label") ?? DictGet(opt.Attr, "value")),
                                Value = DictGet(opt.Attr, "value") ?? CollapseWs(opt.Text)
                            };
                            combo.Items.Add(it);
                        }
                        panel.Children.Add(combo);
                        inputsSingle[name] = combo;
                    }
                }
            }

            if (inputsSingle.Count == 0 && inputsMulti.Count == 0)
            {
                var tb = new TextBox { Margin = new Thickness(0, 4, 0, 4), PlaceholderText = "Search…" };
                panel.Children.Add(tb);
                inputsSingle["q"] = tb;
                submitText = "Search";
                textBoxes.Add(tb);
            }

            var submitBtn = new Button { Content = submitText, Margin = new Thickness(0, 6, 0, 6) };

            // Heuristic: widen primary text inputs (search box)
            try
            {
                double vw = 0; try { vw = Window.Current.Bounds.Width; } catch { }
                if (vw <= 0) vw = 360;
                double minSearch = Math.Min(720, Math.Max(220, vw * 0.75));
                double maxSearch = Math.Min(800, Math.Max(minSearch, vw * 0.95));

                // If there is exactly one text box, treat it as the main input
                if (textBoxes.Count == 1)
                {
                    var tb0 = textBoxes[0];
                    if (tb0 != null)
                    {
                        if (double.IsNaN(tb0.Width) || tb0.Width <= 0) tb0.MinWidth = minSearch;
                        tb0.MaxWidth = maxSearch;
                        tb0.HorizontalAlignment = HorizontalAlignment.Left;
                    }
                }
                else
                {
                    foreach (var tbx in textBoxes)
                    {
                        if (tbx == null) continue;
                        if (double.IsNaN(tbx.Width) || tbx.Width <= 0) tbx.MinWidth = Math.Min(560, Math.Max(180, vw * 0.55));
                        tbx.MaxWidth = Math.Min(720, Math.Max(tbx.MinWidth, vw * 0.9));
                        tbx.HorizontalAlignment = HorizontalAlignment.Left;
                    }
                }
            }
            catch { }

            // Focus first textbox if any
            TextBox firstTb = null;
            foreach (var ctrl in inputsSingle.Values) { var tb = ctrl as TextBox; if (tb != null) { firstTb = tb; break; } }
            if (firstTb != null) firstTb.Loaded += (s, e) => firstTb.Focus(FocusState.Programmatic);

            // Submit action
            Action submit = () =>
            {
                // onsubmit JS (may cancel via return false)
                string onsubmit;
                if (form.Attr != null && form.Attr.TryGetValue("onsubmit", out onsubmit) && Js != null)
                {
                    bool cancel = Js.RunInline(onsubmit, new JsContext { BaseUri = baseUri });
                    if (cancel) return;
                }
                // Property-based handler (form.onsubmit = function(){...})
                try
                {
                    /* property onsubmit not canceling in JS-0 */
                }
                catch { }

                string action = null; if (form.Attr != null) form.Attr.TryGetValue("action", out action);
                string method = null; if (form.Attr != null) form.Attr.TryGetValue("method", out method);
                method = (method ?? "get").Trim().ToLowerInvariant();

                var qs = new System.Text.StringBuilder();

                Action<string, string> append = (k, v) =>
                {
                    if (qs.Length > 0) qs.Append("&");
                    qs.Append(Uri.EscapeDataString(k)).Append("=").Append(Uri.EscapeDataString(v ?? ""));
                };

                foreach (var kv in staticInputs) append(kv.Key, kv.Value);

                foreach (var kv in inputsSingle)
                {
                    var ctrl = kv.Value;
                    var tbx = ctrl as TextBox;
                    var combo = ctrl as ComboBox;

                    if (tbx != null) append(kv.Key, tbx.Text ?? "");
                    else if (combo != null)
                    {
                        var it = combo.SelectedItem as OptionItem;
                        append(kv.Key, it?.Value ?? it?.Text ?? "");
                    }
                }

                foreach (var kv in inputsMulti)
                {
                    foreach (var ctrl in kv.Value)
                    {
                        var cb = ctrl as CheckBox;
                        var rb = ctrl as RadioButton;
                        var lb = ctrl as ListBox;

                        if (cb != null)
                        {
                            if (cb.IsChecked == true)
                            {
                                // value attribute if provided, else "on"
                                append(kv.Key, "on");
                            }
                        }
                        else if (rb != null)
                        {
                            if (rb.IsChecked == true)
                            {
                                append(kv.Key, (rb.Content as string) ?? "on");
                            }
                        }
                        else if (lb != null)
                        {
                            foreach (var sel in lb.SelectedItems)
                            {
                                var it = sel as OptionItem;
                                append(kv.Key, it?.Value ?? it?.Text ?? "");
                            }
                        }
                    }
                }

                string forcedAction = null;
                if (string.IsNullOrEmpty(action) && baseUri != null)
                {
                    var host = baseUri.Host.ToLowerInvariant();
                    if (host.Contains("google.")) forcedAction = baseUri.Scheme + "://www.google.com/search";
                    else if (host.Contains("bing.")) forcedAction = baseUri.Scheme + "://www.bing.com/search";
                    else if (host.Contains("duckduckgo.")) forcedAction = baseUri.Scheme + "://duckduckgo.com/";
                }

                Uri target = null;
                string actionOrForced = !string.IsNullOrEmpty(action) ? action : forcedAction;
                if (string.IsNullOrEmpty(actionOrForced)) target = baseUri;
                else
                {
                    Uri abs;
                    if (Uri.TryCreate(actionOrForced, UriKind.Absolute, out abs)) target = abs;
                    else if (baseUri != null && Uri.TryCreate(baseUri, actionOrForced, out abs)) target = abs;
                }
                if (target == null) return;

                if (method == "get")
                {
                    if (onNavigate != null)
                    {
                        string sep = (target.Query != null && target.Query.Length > 0) ? "&" : "?";
                        var nav = new Uri(target.AbsoluteUri + sep + qs.ToString());
                        onNavigate(nav);
                    }
                    return;
                }

                if (method == "post")
                {
                    if (OnPost != null)
                    {
                        OnPost(target, qs.ToString());
                        return;
                    }
                    // fallback to GET append
                    if (onNavigate != null)
                    {
                        string sep = (target.Query != null && target.Query.Length > 0) ? "&" : "?";
                        var nav = new Uri(target.AbsoluteUri + sep + qs.ToString());
                        onNavigate(nav);
                    }
                    return;
                }

                // Otherwise, safe GET fallback
                if (onNavigate != null)
                {
                    string sep = (target.Query != null && target.Query.Length > 0) ? "&" : "?";
                    var nav = new Uri(target.AbsoluteUri + sep + qs.ToString());
                    onNavigate(nav);
                }
            };

            foreach (var tb in textBoxes)
            {
                tb.KeyDown += (s, e) =>
                {
                    if (!tb.AcceptsReturn && e.Key == Windows.System.VirtualKey.Enter)
                    {
                        TrySetHandled(e);
                        submit();
                    }
                };
            }

            submitBtn.Click += (s, e) =>
            {
                bool cancel = false;
                try
                {
                    if (Js != null)
                    {
                        string id = null; try { if (form.Attr != null) form.Attr.TryGetValue("id", out id); } catch { }
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            cancel = Js.RaiseElementEventSync(id, "click");
                        }
                    }
                }
                catch { }
                if (cancel) { TrySetHandled(e); return; }
                submit();
            };

            panel.Children.Add(submitBtn);
            return Finish(panel, form);
        }

        // ---------- Tables ----------
        private sealed class CellPlacement
        {
            public LiteElement Cell;
            public int Row;
            public int Col;
            public int RowSpan = 1;
            public int ColSpan = 1;
        }

        private static int GetIntAttr(LiteElement n, string name, int fallback = 1)
        {
            if (n?.Attr == null) return fallback;
            string v; if (!n.Attr.TryGetValue(name, out v)) return fallback;
            int i; return int.TryParse(v, out i) && i > 0 ? i : fallback;
        }

        private async Task<FrameworkElement> MakeTableAsync(LiteElement table, Uri baseUri, Action<Uri> onNavigate, JavaScriptEngine js, CancellationToken ct)
        {
            var rows = new List<LiteElement>();
            foreach (var ch in table.Children)
            {
                if (ch.Tag == "tr") rows.Add(ch);
                else if (ch.Tag == "thead" || ch.Tag == "tbody" || ch.Tag == "tfoot")
                {
                    foreach (var tr in ch.Children) if (tr.Tag == "tr") rows.Add(tr);
                }
            }

            if (rows.Count == 0)
            {
                var emptyPanel = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 6, 0, 6) };
                foreach (var ch in table.Children)
                {
                    var elt = await RenderNodeAsync(ch, baseUri, onNavigate, js, ct);
                    if (elt != null) emptyPanel.Children.Add(elt);
                }
                return Finish(emptyPanel, table);
            }

            // Compute max columns considering colspan
            int maxCols = 1;
            foreach (var r in rows)
            {
                int sum = 0;
                foreach (var c in r.Children)
                    if (c.Tag == "td" || c.Tag == "th")
                        sum += GetIntAttr(c, "colspan", 1);
                if (sum > maxCols) maxCols = sum;
            }

            // Occupancy grid to place cells with row/col spans
            int rowCount = rows.Count;
            var occ = new bool[rowCount, maxCols];
            var placements = new List<CellPlacement>();

            for (int r = 0; r < rowCount; r++)
            {
                int cIndex = 0;

                foreach (var cell in rows[r].Children.Where(c => c.Tag == "td" || c.Tag == "th"))
                {
                    int colspan = GetIntAttr(cell, "colspan", 1);
                    int rowspan = GetIntAttr(cell, "rowspan", 1);

                    // find first free slot
                    while (cIndex < maxCols && occ[r, cIndex]) cIndex++;
                    if (cIndex >= maxCols) cIndex = maxCols - 1;

                    placements.Add(new CellPlacement
                    {
                        Cell = cell,
                        Row = r,
                        Col = cIndex,
                        RowSpan = Math.Max(1, Math.Min(rowspan, rowCount - r)),
                        ColSpan = Math.Max(1, Math.Min(colspan, maxCols - cIndex))
                    });

                    // mark occupied
                    for (int rr = r; rr < r + rowspan && rr < rowCount; rr++)
                        for (int cc = cIndex; cc < cIndex + colspan && cc < maxCols; cc++)
                            occ[rr, cc] = true;

                    cIndex += colspan;
                }
            }

            var grid = new Grid { Margin = new Thickness(0, 6, 0, 12) };
            for (int c = 0; c < maxCols; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });
            for (int r = 0; r < rowCount; r++) grid.RowDefinitions.Add(new RowDefinition());

            foreach (var place in placements)
            {
                ct.ThrowIfCancellationRequested();

                var content = await RenderNodeAsync(place.Cell, baseUri, onNavigate, js, ct);
                if (content == null)
                {
                    content = new TextBlock
                    {
                        Text = CollapseWs(GatherText(place.Cell)),
                        TextWrapping = TextWrapping.WrapWholeWords
                    };
                }

                var tb = content as TextBlock;
                if (place.Cell.Tag == "th" && tb != null) tb.FontWeight = FontWeights.SemiBold;

                var border = new Border
                {
                    BorderBrush = new SolidColorBrush(Windows.UI.Colors.DimGray),
                    BorderThickness = new Thickness(0.5),
                    Padding = new Thickness(6, 4, 6, 4),
                    Child = content
                };

                Grid.SetRow(border, place.Row);
                Grid.SetColumn(border, place.Col);
                if (place.RowSpan > 1) Grid.SetRowSpan(border, place.RowSpan);
                if (place.ColSpan > 1) Grid.SetColumnSpan(border, place.ColSpan);
                grid.Children.Add(border);
            }

            return Finish(grid, table);
        }

        // ---------- Blockquote ----------
        private async Task<FrameworkElement> MakeBlockquote(LiteElement n, Uri baseUri, Action<Uri> onNavigate, JavaScriptEngine js, CancellationToken ct)
        {
            var stack = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 8, 0, 8) };

            foreach (var ch in n.Children)
            {
                ct.ThrowIfCancellationRequested();
                var elt = await RenderNodeAsync(ch, baseUri, onNavigate, js, ct);
                if (elt != null) stack.Children.Add(elt);
            }

            var adorn = new Border
            {
                BorderThickness = new Thickness(0, 0, 0, 0),
                Margin = new Thickness(0),
                Child = stack
            };

            var wrap = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            wrap.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
            wrap.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var bar = new Border { Background = new SolidColorBrush(Windows.UI.Color.FromArgb(80, 180, 180, 180)), Margin = new Thickness(0, 2, 8, 2) };
            Grid.SetColumn(bar, 0);
            Grid.SetColumn(adorn, 1);

            wrap.Children.Add(bar);
            wrap.Children.Add(adorn);

            return Finish(wrap, n);
        }

        // ---------- CSS hookup & wrapping ----------
        private CssComputed TryGetCss(LiteElement n)
        {
            if (ComputedStyles == null || n == null) return null;

            CssComputed css;
            if (ComputedStyles.TryGetValue(n, out css) && css != null) return css;

            try
            {
                var k = ComputedStyles.Keys.FirstOrDefault(k2 => k2 != null &&
                    string.Equals(k2.Tag, n.Tag, StringComparison.OrdinalIgnoreCase));
                if (k != null && ComputedStyles.TryGetValue(k, out css) && css != null) return css;
            }
            catch { }

            return null;
        }

        // Back-compat shim for older call sites that still call ApplyBoxesAndText.
        // It delegates to the newer Finish(...) pipeline so you keep all styling behavior.
        private FrameworkElement ApplyBoxesAndText(FrameworkElement inner, LiteElement n)
        {
            return Finish(inner, n);
        }

        private FrameworkElement Finish(FrameworkElement content, LiteElement n)
        {
            var css = TryGetCss(n);
            if (css != null)
            {
                RendererStyles.ApplyTextStyle(content, css);
                ApplyInlineNonBoxStyles(content, n);
                content = RendererStyles.WrapWithBoxes(content, css);
            }
            else
            {
                // Fallback if no computed CSS available
                ApplyComputedStyles(content, n);
                ApplyInlineStyles(content, n);
            }

            // Minimal event bridge to JS for elements with explicit id
            string id = null;
            if (Js != null && n?.Attr != null && n.Attr.TryGetValue("id", out id) && !string.IsNullOrWhiteSpace(id))
            {
                // Taps -> "click"
                content.Tapped += (s, e) =>
                {
                    try
                    {
                        var pos = e.GetPosition(content);
                        // Raise synchronously so we can honor preventDefault
                        bool cancel = false;
                        try { cancel = Js.RaiseElementEventSync(id, "click", null, null, pos.X, pos.Y); } catch { cancel = false; }
                        if (cancel) { TrySetHandled(e); return; }
                    }
                    catch { }
                };

                // Text input -> "input"
                var tb = content as TextBox;
                if (tb != null)
                {
                    tb.TextChanged += (s, e) => { try { Js.RaiseElementEvent(id, "input", tb.Text ?? ""); } catch { } };
                    tb.LostFocus += (s, e) => { try { Js.RaiseElementEvent(id, "change", tb.Text ?? ""); } catch { } };
                }

                // Combo / Listbox / CheckBox -> "change"
                var combo = content as ComboBox;
                if (combo != null) combo.SelectionChanged += (s, e) =>
                {
                    try
                    {
                        var it = combo.SelectedItem;
                        string txt = "";
                        var feIt = it as FrameworkElement;
                        if (feIt != null)
                        {
                            var cc = feIt as ContentControl;
                            if (cc != null)
                            {
                                var cs = cc.Content as string;
                                txt = cs ?? (cc.Content != null ? cc.Content.ToString() : "");
                            }
                            else
                            {
                                txt = feIt.ToString();
                            }
                        }
                        else if (it != null)
                        {
                            txt = it.ToString();
                        }
                        Js.RaiseElementEvent(id, "change", txt);
                    }
                    catch { try { Js.RaiseElementEventById(id, "change"); } catch { } }
                };
                var list = content as ListBox;
                if (list != null) list.SelectionChanged += (s, e) =>
                {
                    try
                    {
                        var it = list.SelectedItem;
                        string txt = "";
                        var feIt = it as FrameworkElement;
                        if (feIt != null)
                        {
                            var cc = feIt as ContentControl;
                            if (cc != null)
                            {
                                var cs = cc.Content as string;
                                txt = cs ?? (cc.Content != null ? cc.Content.ToString() : "");
                            }
                            else
                            {
                                txt = feIt.ToString();
                            }
                        }
                        else if (it != null)
                        {
                            txt = it.ToString();
                        }
                        Js.RaiseElementEvent(id, "change", txt);
                    }
                    catch { try { Js.RaiseElementEventById(id, "change"); } catch { } }
                };
                var chk = content as CheckBox;
                if (chk != null) chk.Click += (s, e) => { try { Js.RaiseElementEvent(id, "change", null, chk.IsChecked == true); } catch { try { Js.RaiseElementEventById(id, "change"); } catch { } } };
            }

            // Inline on* attribute handlers (onclick/oninput/onchange)
            if (Js != null && n?.Attr != null)
            {
                string on;
                // onclick -> Tapped/Click
                if (n.Attr.TryGetValue("onclick", out on) && !string.IsNullOrWhiteSpace(on))
                {
                    var btn = content as Button;
                    var hbtn = content as HyperlinkButton;
                    var code = PreprocessInlineHandler(on, id);
                    if (btn != null) btn.Click += (s, e) => { try { Js.RunInline(code, new JsContext { BaseUri = _baseUriForResources }); } catch { } };
                    else if (hbtn != null) hbtn.Click += (s, e) => { try { Js.RunInline(code, new JsContext { BaseUri = _baseUriForResources }); } catch { } };
                    else content.Tapped += (s, e) => { try { Js.RunInline(code, new JsContext { BaseUri = _baseUriForResources }); } catch { } };
                }

                // oninput -> TextChanged for TextBox
                if (n.Attr.TryGetValue("oninput", out on) && !string.IsNullOrWhiteSpace(on))
                {
                    var tb = content as TextBox;
                    var code = PreprocessInlineHandler(on, id);
                    if (tb != null) tb.TextChanged += (s, e) => { try { Js.RunInline(code, new JsContext { BaseUri = _baseUriForResources }); } catch { } };
                }

                // onchange -> LostFocus for TextBox; SelectionChanged for ComboBox/ListBox; Click for CheckBox/Radio
                if (n.Attr.TryGetValue("onchange", out on) && !string.IsNullOrWhiteSpace(on))
                {
                    var code = PreprocessInlineHandler(on, id);
                    var tb = content as TextBox; if (tb != null) tb.LostFocus += (s, e) => { try { Js.RunInline(code, new JsContext { BaseUri = _baseUriForResources }); } catch { } };
                    var combo = content as ComboBox; if (combo != null) combo.SelectionChanged += (s, e) => { try { Js.RunInline(code, new JsContext { BaseUri = _baseUriForResources }); } catch { } };
                    var list = content as ListBox; if (list != null) list.SelectionChanged += (s, e) => { try { Js.RunInline(code, new JsContext { BaseUri = _baseUriForResources }); } catch { } };
                    var chk = content as CheckBox; if (chk != null) chk.Click += (s, e) => { try { Js.RunInline(code, new JsContext { BaseUri = _baseUriForResources }); } catch { } };
                }
            }

            return content;
        }

        private static string PreprocessInlineHandler(string code, string id)
        {
            if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(id)) return code;
            try
            {
                // Replace leading 'this.' tokens with document.getElementById('id').
                return Regex.Replace(code, @"\bthis\.", "document.getElementById('" + id.Replace("'", "\\'") + "').");
            }
            catch { return code; }
        }

        private void ApplyComputedStyles(FrameworkElement fe, LiteElement n)
        {
            if (ComputedStyles == null || n == null) return;
            CssComputed st = null;
            if (!ComputedStyles.TryGetValue(n, out st) || st == null)
            {
                try
                {
                    var byTag = ComputedStyles.Keys.FirstOrDefault(k => k != null && string.Equals(k.Tag, n.Tag, StringComparison.OrdinalIgnoreCase));
                    if (byTag != null) ComputedStyles.TryGetValue(byTag, out st);
                }
                catch { }
                if (st == null) return;
            }

            try
            {
                if (!string.IsNullOrEmpty(st.Display) && string.Equals(st.Display, "none", StringComparison.OrdinalIgnoreCase))
                {
                    fe.Visibility = Visibility.Collapsed;
                    return;
                }
            }
            catch { }

            if (st.Foreground != null)
            {
                var c1 = fe as Control;
                var tb = fe as TextBlock;
                if (c1 != null) c1.Foreground = st.Foreground;
                else if (tb != null) tb.Foreground = st.Foreground;
            }
            if (st.FontSize.HasValue)
            {
                double px = st.FontSize.Value;
                var c2 = fe as Control;
                var tb2 = fe as TextBlock;
                if (c2 != null) c2.FontSize = px;
                else if (tb2 != null) tb2.FontSize = px;
            }
            if (st.FontWeight.HasValue)
            {
                var fw = st.FontWeight.Value;
                var c3 = fe as Control;
                var tb3 = fe as TextBlock;
                if (c3 != null) c3.FontWeight = fw;
                else if (tb3 != null) tb3.FontWeight = fw;
            }
            if (st.TextAlign.HasValue)
            {
                var tb = fe as TextBlock;
                if (tb != null) tb.TextAlignment = st.TextAlign.Value;
            }
            if (st.Background != null)
            {
                var border = fe as Border;
                if (border != null) border.Background = st.Background;
                else if (fe is Panel) ((Panel)fe).Background = st.Background;
            }

            // --- background-image + size/position (best effort) ---
            try
            {
                string bgimgVal = null;
                if (st.Map != null &&
                    (st.Map.TryGetValue("background-image", out bgimgVal) ||
                     (st.Map.TryGetValue("background", out bgimgVal) &&
                      bgimgVal != null &&
                      bgimgVal.IndexOf("url(", StringComparison.OrdinalIgnoreCase) >= 0)))
                {
                    var m = Regex.Match(bgimgVal ?? "", @"url\(['""]?(?<u>[^)'""]+)['""]?\)", RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        var u = RewriteImageUrlIfNeeded(m.Groups["u"].Value);
                        var abs = ResolveUri(_baseUriForResources, u);
                        if (abs != null)
                        {
                            var ib = new ImageBrush { ImageSource = new BitmapImage(abs) };

                            string size, position;
                            if (st.Map.TryGetValue("background-size", out size))
                            {
                                size = (size ?? "").Trim().ToLowerInvariant();
                                ib.Stretch = size == "cover" ? Stretch.UniformToFill :
                                             size == "contain" ? Stretch.Uniform :
                                             Stretch.Fill;
                            }
                            if (st.Map.TryGetValue("background-position", out position))
                            {
                                var pos = (position ?? "").ToLowerInvariant();
                                ib.AlignmentX = pos.Contains("left") ? AlignmentX.Left :
                                                pos.Contains("right") ? AlignmentX.Right : AlignmentX.Center;
                                ib.AlignmentY = pos.Contains("top") ? AlignmentY.Top :
                                                pos.Contains("bottom") ? AlignmentY.Bottom : AlignmentY.Center;
                            }

                            var border = fe as Border;
                            if (border != null) border.Background = ib;
                            else if (fe is Panel) ((Panel)fe).Background = ib;
                        }
                    }
                }
            }
            catch { /* don't let backgrounds break layout */ }

        }

        private static void ApplyInlineNonBoxStyles(FrameworkElement fe, LiteElement n)
        {
            if (n?.Attr == null) return;
            string style;
            if (!n.Attr.TryGetValue("style", out style) || string.IsNullOrWhiteSpace(style)) return;

            var kv = ParseInlineStyle(style);
            foreach (var pair in kv)
            {
                var key = pair.Key;
                var val = pair.Value;

                if (key == "color")
                {
                    var brush = TryBrush(val);
                    var c1 = fe as Control;
                    var tb = fe as TextBlock;
                    if (c1 != null && brush != null) c1.Foreground = brush;
                    else if (tb != null && brush != null) tb.Foreground = brush;
                }
                else if (key == "font-size")
                {
                    double px;
                    if (TryPx(val, out px))
                    {
                        var c2 = fe as Control;
                        var tb2 = fe as TextBlock;
                        if (c2 != null) c2.FontSize = px;
                        else if (tb2 != null) tb2.FontSize = px;
                    }
                }
                else if (key == "font-weight")
                {
                    bool bold = string.Equals((val ?? "").Trim(), "bold", StringComparison.OrdinalIgnoreCase);
                    var c3 = fe as Control;
                    var tb3 = fe as TextBlock;
                    if (c3 != null && bold) c3.FontWeight = FontWeights.Bold;
                    else if (tb3 != null && bold) tb3.FontWeight = FontWeights.Bold;
                }
                else if (key == "text-align")
                {
                    var tb = fe as TextBlock;
                    if (tb != null)
                    {
                        var v = (val ?? "").Trim().ToLowerInvariant();
                        if (v == "center") tb.TextAlignment = TextAlignment.Center;
                        else if (v == "right") tb.TextAlignment = TextAlignment.Right;
                        else if (v == "justify") tb.TextAlignment = TextAlignment.Justify;
                        else tb.TextAlignment = TextAlignment.Left;
                    }
                }
                else if (key == "line-height")
                {
                    var tb = fe as TextBlock;
                    double px;
                    if (tb != null && TryPx(val, out px))
                    {
                        tb.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
                        tb.LineHeight = px;
                    }
                }
                else if (key == "text-transform")
                {
                    var tb = fe as TextBlock;
                    if (tb != null)
                    {
                        var v = (val ?? "").Trim().ToLowerInvariant();
                        var t = tb.Text ?? "";
                        if (v == "uppercase") tb.Text = t.ToUpperInvariant();
                        else if (v == "lowercase") tb.Text = t.ToLowerInvariant();
                        else if (v == "capitalize") tb.Text = CapitalizeWords(t);
                    }
                }
            }
        }

        private static void ApplyInlineStyles(FrameworkElement fe, LiteElement n)
        {
            if (n.Attr == null) return;
            string style;
            if (!n.Attr.TryGetValue("style", out style) || string.IsNullOrWhiteSpace(style)) return;

            var kv = ParseInlineStyle(style);
            foreach (var pair in kv)
            {
                var key = pair.Key;
                var val = pair.Value;

                if (key == "color")
                {
                    var brush = TryBrush(val);
                    var c1 = fe as Control;
                    var tb = fe as TextBlock;
                    if (c1 != null && brush != null) c1.Foreground = brush;
                    else if (tb != null && brush != null) tb.Foreground = brush;
                }
                else if (key == "font-size")
                {
                    double px;
                    if (TryPx(val, out px))
                    {
                        var c2 = fe as Control;
                        var tb2 = fe as TextBlock;
                        if (c2 != null) c2.FontSize = px;
                        else if (tb2 != null) tb2.FontSize = px;
                    }
                }
                else if (key == "font-weight")
                {
                    bool bold = string.Equals((val ?? "").Trim(), "bold", StringComparison.OrdinalIgnoreCase);
                    var c3 = fe as Control;
                    var tb3 = fe as TextBlock;
                    if (c3 != null && bold) c3.FontWeight = FontWeights.Bold;
                    else if (tb3 != null && bold) tb3.FontWeight = FontWeights.Bold;
                }
                else if (key == "margin")
                {
                    Thickness th;
                    if (TryThickness(val, out th)) fe.Margin = th;
                }
                else if (key == "margin-top")
                {
                    double mt;
                    if (TryPx(val, out mt)) fe.Margin = new Thickness(fe.Margin.Left, mt, fe.Margin.Right, fe.Margin.Bottom);
                }
                else if (key == "margin-bottom")
                {
                    double mb;
                    if (TryPx(val, out mb)) fe.Margin = new Thickness(fe.Margin.Left, fe.Margin.Top, fe.Margin.Right, mb);
                }
                else if (key == "margin-left")
                {
                    double ml;
                    if (TryPx(val, out ml)) fe.Margin = new Thickness(ml, fe.Margin.Top, fe.Margin.Right, fe.Margin.Bottom);
                }
                else if (key == "margin-right")
                {
                    double mr;
                    if (TryPx(val, out mr)) fe.Margin = new Thickness(fe.Margin.Left, fe.Margin.Top, mr, fe.Margin.Bottom);
                }
                else if (key == "text-align")
                {
                    var tb = fe as TextBlock;
                    if (tb != null)
                    {
                        var v = (val ?? "").Trim().ToLowerInvariant();
                        if (v == "center") tb.TextAlignment = TextAlignment.Center;
                        else if (v == "right") tb.TextAlignment = TextAlignment.Right;
                        else if (v == "justify") tb.TextAlignment = TextAlignment.Justify;
                        else tb.TextAlignment = TextAlignment.Left;
                    }
                }
                else if (key == "background" || key == "background-color")
                {
                    var brush = TryBrush(val);
                    var border = fe as Border;
                    if (border != null && brush != null) border.Background = brush;
                    else if (fe is Panel && brush != null) ((Panel)fe).Background = brush;
                }
                else if (key == "line-height")
                {
                    var tb = fe as TextBlock;
                    double px;
                    if (tb != null && TryPx(val, out px)) { tb.LineStackingStrategy = LineStackingStrategy.BlockLineHeight; tb.LineHeight = px; }
                }
                else if (key == "text-transform")
                {
                    var tb = fe as TextBlock;
                    if (tb != null)
                    {
                        var v = (val ?? "").Trim().ToLowerInvariant();
                        var t = tb.Text ?? "";

                        if (v == "uppercase") tb.Text = t.ToUpperInvariant();
                        else if (v == "lowercase") tb.Text = t.ToLowerInvariant();
                        else if (v == "capitalize") tb.Text = CapitalizeWords(t);
                    }
                }
                else if (key == "background-image")
                {
                    var m = Regex.Match(val ?? "", @"url\(['""]?(?<u>[^)'""]+)['""]?\)", RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        var u = m.Groups["u"].Value;
                        try
                        {
                            Uri absU;
                            if (Uri.TryCreate(u, UriKind.Absolute, out absU))
                            {
                                var ib = new ImageBrush();
                                ib.ImageSource = new BitmapImage(absU);
                                var border = fe as Border;
                                if (border != null) border.Background = ib;
                                else if (fe is Panel) ((Panel)fe).Background = ib;
                            }
                        }
                        catch { }
                    }
                }
            }
        }

        private static bool TryPx(string s, out double px)
        {
            px = 0;
            if (string.IsNullOrWhiteSpace(s)) return false;
            s = s.Trim().ToLowerInvariant();
            if (s.EndsWith("px")) s = s.Substring(0, s.Length - 2);
            double v;
            if (double.TryParse(s, out v)) { px = v; return true; }
            return false;
        }

        private static bool TryThickness(string s, out Thickness th)
        {
            th = new Thickness(0);
            if (string.IsNullOrWhiteSpace(s)) return false;
            var parts = s.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length == 1)
            {
                double v; TryPx(parts[0], out v);
                th = new Thickness(v); return true;
            }
            if (parts.Length == 2)
            {
                double y; TryPx(parts[0], out y);
                double x; TryPx(parts[1], out x);
                th = new Thickness(x, y, x, y); return true;
            }
            if (parts.Length == 3)
            {
                double t; TryPx(parts[0], out t);
                double x; TryPx(parts[1], out x);
                double b; TryPx(parts[2], out b);
                th = new Thickness(x, t, x, b); return true;
            }
            if (parts.Length >= 4)
            {
                double top; TryPx(parts[0], out top);
                double right; TryPx(parts[1], out right);
                double bottom; TryPx(parts[2], out bottom);
                double left; TryPx(parts[3], out left);
                th = new Thickness(left, top, right, bottom); return true;
            }
            return false;
        }

        private static Brush TryBrush(string css)
        {
            if (string.IsNullOrWhiteSpace(css)) return null;
            css = css.Trim();
            try
            {
                if (css.StartsWith("#"))
                {
                    var c = FromHex(css);
                    return new SolidColorBrush(c);
                }
                var name = css.ToLowerInvariant();

                // rgb()/rgba() with integer 0-255 or percent
                if (name.StartsWith("rgb(") || name.StartsWith("rgba("))
                {
                    var inside = name.Substring(name.IndexOf('(') + 1).TrimEnd(')');
                    var parts = inside.Split(',');
                    try
                    {
                        int r = 0, g = 0, b = 0; double a = 1.0;
                        if (parts.Length >= 3)
                        {
                            Func<string, int> toByte = (p) =>
                            {
                                p = p.Trim();
                                if (p.EndsWith("%"))
                                {
                                    double pct; if (double.TryParse(p.TrimEnd('%'), out pct))
                                        return (int)Math.Max(0, Math.Min(255, Math.Round(255 * (pct / 100.0))));
                                }
                                int iv; if (int.TryParse(p, out iv)) return Math.Max(0, Math.Min(255, iv));
                                return 0;
                            };
                            r = toByte(parts[0]); g = toByte(parts[1]); b = toByte(parts[2]);
                            if (parts.Length >= 4) double.TryParse(parts[3].Trim(), out a);
                            byte ab = (byte)Math.Max(0, Math.Min(255, (int)(a * 255)));
                            return new SolidColorBrush(Windows.UI.Color.FromArgb(ab, (byte)r, (byte)g, (byte)b));
                        }
                    }
                    catch { }
                }

                if (name == "black") return new SolidColorBrush(Windows.UI.Colors.Black);
                if (name == "white") return new SolidColorBrush(Windows.UI.Colors.White);
                if (name == "gray") return new SolidColorBrush(Windows.UI.Colors.Gray);
                if (name == "red") return new SolidColorBrush(Windows.UI.Colors.Red);
                if (name == "green") return new SolidColorBrush(Windows.UI.Colors.Green);
                if (name == "blue") return new SolidColorBrush(Windows.UI.Colors.Blue);
                if (name == "dodgerblue") return new SolidColorBrush(Windows.UI.Colors.DodgerBlue);
            }
            catch { }
            return null;
        }

        private static Windows.UI.Color FromHex(string hex)
        {
            hex = hex.TrimStart('#');
            if (hex.Length == 3)
            {
                // #rgb
                byte r = Convert.ToByte(new string(hex[0], 2), 16);
                byte g = Convert.ToByte(new string(hex[1], 2), 16);
                byte b = Convert.ToByte(new string(hex[2], 2), 16);
                return Windows.UI.Color.FromArgb(255, r, g, b);
            }
            if (hex.Length == 4)
            {
                // #argb
                byte a = Convert.ToByte(new string(hex[0], 2), 16);
                byte r = Convert.ToByte(new string(hex[1], 2), 16);
                byte g = Convert.ToByte(new string(hex[2], 2), 16);
                byte b = Convert.ToByte(new string(hex[3], 2), 16);
                return Windows.UI.Color.FromArgb(a, r, g, b);
            }
            if (hex.Length == 6)
            {
                byte r = Convert.ToByte(hex.Substring(0, 2), 16);
                byte g = Convert.ToByte(hex.Substring(2, 2), 16);
                byte b = Convert.ToByte(hex.Substring(4, 2), 16);
                return Windows.UI.Color.FromArgb(255, r, g, b);
            }
            if (hex.Length == 8)
            {
                byte a = Convert.ToByte(hex.Substring(0, 2), 16);
                byte r = Convert.ToByte(hex.Substring(2, 2), 16);
                byte g = Convert.ToByte(hex.Substring(4, 2), 16);
                byte b = Convert.ToByte(hex.Substring(6, 2), 16);
                return Windows.UI.Color.FromArgb(a, r, g, b);
            }
            return Windows.UI.Colors.Black;
        }

        private static Dictionary<string, string> ParseInlineStyle(string style)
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

        // ---------- Visibility / search helpers ----------
        private static bool IsHidden(LiteElement n)
        {
            if (n == null || n.Attr == null) return false;

            string v;

            if (n.Attr.ContainsKey("hidden")) return true;

            if (n.Attr.TryGetValue("aria-hidden", out v) && v != null &&
                v.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)) return true;

            if (n.Attr.TryGetValue("style", out v) && !string.IsNullOrWhiteSpace(v))
            {
                var s = v.ToLowerInvariant();
                if (s.Contains("display:none") || s.Contains("visibility:hidden")) return true;
            }

            return false;
        }

        private static bool IsSearchHost(Uri u)
        {
            if (u == null) return false;
            var h = u.Host.ToLowerInvariant();
            return h.Contains("google.") || h.Contains("bing.") || h.Contains("duckduckgo.");
        }

        private FrameworkElement MakeSyntheticSearch(Uri baseUri, Action<Uri> onNavigate)
        {
            if (baseUri == null || onNavigate == null) return null;

            string endpoint = null;
            var host = baseUri.Host.ToLowerInvariant();

            if (host.Contains("google.")) endpoint = baseUri.Scheme + "://www.google.com/search";
            else if (host.Contains("bing.")) endpoint = baseUri.Scheme + "://www.bing.com/search";
            else if (host.Contains("duckduckgo.")) endpoint = baseUri.Scheme + "://duckduckgo.com/";
            else return null;

            var wrap = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 10) };
            var tb = new TextBox { Width = 260, Margin = new Thickness(0, 0, 8, 0), PlaceholderText = "Search…" };
            var btn = new Button { Content = "Search", Width = 90 };

            btn.Click += (s, e) =>
            {
                var q = Uri.EscapeDataString(tb.Text ?? "");
                Uri nav;
                char sep = endpoint.Contains("?") ? '&' : '?';
                if (host.Contains("duckduckgo.")) nav = new Uri(endpoint + sep + "q=" + q);
                else nav = new Uri(endpoint + "?q=" + q);
                onNavigate(nav);
            };

            wrap.Children.Add(tb);
            wrap.Children.Add(btn);
            return wrap;
        }

        private static bool LooksLikeSearchInput(LiteElement input)
        {
            if (input == null || input.Attr == null || input.Tag != "input") return false;

            string type; input.Attr.TryGetValue("type", out type);
            type = (type ?? "text").Trim().ToLowerInvariant();

            if (!(type == "text" || type == "search" || type == "url" || type == "email" || type == "password"))
                return false;

            string name; input.Attr.TryGetValue("name", out name);
            if (string.IsNullOrWhiteSpace(name)) return false;

            var key = name.Trim().ToLowerInvariant();
            return key == "q" || key == "query" || key == "search" || key == "s" || key == "keywords" || key == "term" || key == "text";
        }

        private static bool IsSearchForm(LiteElement form)
        {
            if (form == null || form.Tag != "form") return false;
            foreach (var d in form.Descendants())
                if (LooksLikeSearchInput(d)) return true;
            return false;
        }

        private bool _renderedOneSearchForm = false;

        // ---------- OpenGraph preview ----------
        private FrameworkElement CreateOpenGraphPreview(LiteElement doc, Uri baseUri, Action<Uri> onNavigate)
        {
            string title = GetMeta(doc, "og:title");
            string desc = GetMeta(doc, "og:description");
            string img = GetMeta(doc, "og:image");
            string url = GetMeta(doc, "og:url");

            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(desc) && string.IsNullOrWhiteSpace(img))
                return null;

            var wrap = new Grid { Margin = new Thickness(8, 12, 8, 12) };
            wrap.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            wrap.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var card = new Border
            {
                Padding = new Thickness(12),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Windows.UI.Colors.DimGray),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(12, 255, 255, 255)),
                CornerRadius = new CornerRadius(4)
            };

            var stack = new StackPanel { Orientation = Orientation.Vertical };
            if (!string.IsNullOrWhiteSpace(title))
                stack.Children.Add(new TextBlock { Text = title.Trim(), FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4), TextWrapping = TextWrapping.WrapWholeWords });

            if (!string.IsNullOrWhiteSpace(desc))
                stack.Children.Add(new TextBlock { Text = desc.Trim(), Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.WrapWholeWords });

            if (!string.IsNullOrWhiteSpace(img))
            {
                var u = ResolveUri(baseUri, img);
                var image = new Image { Stretch = Stretch.Uniform, MaxHeight = 280, MaxWidth = 480 };
                if (u != null) image.Source = new BitmapImage(u);
                stack.Children.Add(image);
            }

            if (!string.IsNullOrWhiteSpace(url))
            {
                var abs = ResolveUri(baseUri, url);
                var btn = new Button
                {
                    Content = "Open",
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(0, 8, 0, 0)
                };
                if (abs != null && onNavigate != null)
                    btn.Click += (s, e) => onNavigate(abs);
                stack.Children.Add(btn);
            }

            card.Child = stack;
            Grid.SetRow(card, 0);
            wrap.Children.Add(card);

            var lbl = new TextBlock
            {
                Text = "This page requires JavaScript. Showing preview.",
                Margin = new Thickness(0, 8, 0, 0),
                Opacity = 0.7
            };
            Grid.SetRow(lbl, 1);
            wrap.Children.Add(lbl);

            return wrap;
        }

        private static string GetMeta(LiteElement root, string propertyValue)
        {
            try
            {
                var m = root.Descendants().FirstOrDefault(n =>
                    n.Tag == "meta" && n.Attr != null &&
                    ((n.Attr.ContainsKey("property") && string.Equals(n.Attr["property"], propertyValue, StringComparison.OrdinalIgnoreCase)) ||
                     (n.Attr.ContainsKey("name") && string.Equals(n.Attr["name"], propertyValue, StringComparison.OrdinalIgnoreCase)))
                    && n.Attr.ContainsKey("content"));
                if (m != null) return m.Attr["content"];
            }
            catch { }
            return null;
        }

        // ---------- Material Icons ----------
        private static bool IsMaterialIcon(LiteElement n)
        {
            if (n == null || n.Attr == null) return false;
            string cls; if (!n.Attr.TryGetValue("class", out cls) || string.IsNullOrWhiteSpace(cls)) return false;
            return cls.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                      .Any(c => string.Equals(c, "material-icons", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(c, "material-symbols-outlined", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(c, "material-symbols-rounded", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(c, "material-symbols-sharp", StringComparison.OrdinalIgnoreCase));
        }

        private FrameworkElement MakeMaterialIcon(LiteElement n)
        {
            var name = (CollapseWs(GatherText(n)) ?? "").Trim().ToLowerInvariant();
            string glyph;
            switch (name)
            {
                case "menu": glyph = "\u2261"; break;                 // ≡
                case "search": glyph = "\uD83D\uDD0D"; break;         // 🔍
                case "clear":
                case "close": glyph = "\u2715"; break;                 // ✕
                case "more_vert": glyph = "\u22EE"; break;            // ⋮
                case "more_horiz": glyph = "\u22EF"; break;           // ⋯
                case "chevron_left": glyph = "\u2039"; break;         // ‹
                case "chevron_right": glyph = "\u203A"; break;        // ›
                case "arrow_back": glyph = "\u2190"; break;           // ←
                case "arrow_forward": glyph = "\u2192"; break;        // →
                case "play_arrow": glyph = "\u25B6"; break;           // ▶
                case "pause": glyph = "\u275A\u275A"; break;          // ❚❚
                case "home": glyph = "\u2302"; break;                 // ⌂
                case "share": glyph = "\u21AA"; break;                // ↪
                default: glyph = name; break;                          // show token if unknown
            }

            var tb = new TextBlock
            {
                Text = glyph,
                FontSize = 20,
                Margin = new Thickness(0, 2, 0, 2),
                VerticalAlignment = VerticalAlignment.Center
            };
            ApplyComputedStyles(tb, n);
            ApplyInlineStyles(tb, n);
            return tb;
        }

        private static string CapitalizeWords(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            var chars = s.ToCharArray();
            bool capNext = true;
            for (int i = 0; i < chars.Length; i++)
            {
                char c = chars[i];
                if (char.IsLetter(c))
                {
                    if (capNext) chars[i] = char.ToUpperInvariant(c);
                    capNext = false;
                }
                else
                {
                    capNext = char.IsWhiteSpace(c) || c == '-' || c == '_' || c == '/';
                }
            }
            return new string(chars);
        }

        private async Task<ImageSource> LoadImageSourceAsync(Uri abs, int decodeWidthHint = 0)
        {
            if (abs == null) return null;

            // Try SVG via reflection (no compile-time dependency).
            if (LooksSvg(abs) && SvgType != null)
            {
                try
                {
                    var svg = (ImageSource)Activator.CreateInstance(SvgType);

                    // Prefer cookie-aware stream provided by the host
                    if (ImageLoader != null)
                    {
                        var stream = await ImageLoader(abs);
                        if (stream != null && SvgSetSourceAsync != null)
                        {
                            var op = SvgSetSourceAsync.Invoke(svg, new object[] { stream }) as IAsyncAction;
                            if (op != null)
                            {
                                try { await op.AsTask(); } catch { }
                                return svg;
                            }
                        }
                    }

                    // Fallback: set UriSource property (may not carry cookies)
                    SvgUriSourceProp?.SetValue(svg, abs);
                    return svg;
                }
                catch
                {
                    // Fall through to raster path on any failure
                }
            }

            // Raster path
            try
            {
                // Guard: WP8.1 cannot decode SVG via BitmapImage; skip if no SvgImageSource
                if (LooksSvg(abs) && SvgType == null)
                {
                    return null; // avoid native crash on unsupported format
                }
                var bmp = new BitmapImage();
                if (decodeWidthHint > 0) bmp.DecodePixelWidth = decodeWidthHint;

                if (ImageLoader != null)
                {
                    var s = await ImageLoader(abs);
                    if (s != null) { await bmp.SetSourceAsync(s); return bmp; }
                }

                bmp.UriSource = abs; // last fallback
                return bmp;
            }
            catch
            {
                return null;
            }
        }

        private Uri ResolveBestImgUri(LiteElement n, Uri baseUri)
        {
            if (n == null) return null;
            string src = null, srcset = null;

            if (n.Attr != null)
            {
                n.Attr.TryGetValue("src", out src);
                if (string.IsNullOrWhiteSpace(src))
                {
                    // common lazy attrs
                    string v;
                    if (n.Attr.TryGetValue("data-src", out v) && !string.IsNullOrWhiteSpace(v)) src = v;
                    else if (n.Attr.TryGetValue("data-original", out v) && !string.IsNullOrWhiteSpace(v)) src = v;
                    else if (n.Attr.TryGetValue("data-lazy", out v) && !string.IsNullOrWhiteSpace(v)) src = v;
                }

                n.Attr.TryGetValue("srcset", out srcset);
            }

            // Prefer non-webp candidate from srcset by device width
            string chosen = null;
            if (!string.IsNullOrWhiteSpace(srcset))
            {
                var dw = Window.Current?.Bounds.Width ?? 360.0;
                var pick = PickSrcFromSrcset(srcset, dw);
                if (!string.IsNullOrWhiteSpace(pick)) chosen = pick;
            }
            if (string.IsNullOrWhiteSpace(chosen)) chosen = src;
            if (string.IsNullOrWhiteSpace(chosen)) return null;

            chosen = RewriteImageUrlIfNeeded(chosen); // turn webp/avif → jpg when possible
            return ResolveUri(baseUri, chosen);
        }
    }

    // ---------- Form submit event payload ----------
    public sealed class FormSubmitEventArgs : EventArgs
    {
        public string Method { get; set; } // "post", "get", etc.
        public Uri Action { get; set; }
        public Dictionary<string, string> Fields { get; set; }
    }
}
 
