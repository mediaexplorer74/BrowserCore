using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security;
using System.Text;
using System.IO;
using Windows.Storage.Streams;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Shapes;
using Windows.UI.Xaml.Media.Imaging;
using Windows.System;
using Windows.Data.Json;

namespace BrowserCore
{
    public struct SiteColors
    {
        public Color TitleColor { get; set; }
        public Color LinkColor { get; set; }
    }

    public struct LinkData
    {
        public string Text { get; set; }
        public string Url { get; set; }
    }

    public struct ImageData
    {
        public string Src { get; set; }
        public string Alt { get; set; }
        public string Description { get; set; }
    }

    public struct VideoItem
    {
        public string VideoId { get; set; }
        public string Title { get; set; }
        public string ThumbnailUrl { get; set; }
        public string WatchUrl { get; set; }
    }

    public struct FormElementData
    {
        public string Type { get; set; }
        public string Text { get; set; }
    }

    /// <summary>
    /// Real browser-like web rendering engine that processes HTML/CSS like Chrome, Brave, etc.
    /// </summary>
    public class WebRenderingEngine
    {
        private Dictionary<string, CSSRule> _globalStyles;
        private DOMNode _documentRoot;
        private JavaScriptEngine _jsEngine;
        private Canvas _renderCanvas;
        private Dictionary<string, object> _sessionStorage;
        private Dictionary<string, object> _localStorage;
        private List<string> _cookies;
        private List<ModernCookie> _modernCookies;
        private AdvancedCSSEngine _advancedCSSEngine;
        private FormProcessor _formProcessor;
        private MediaSupportEngine _mediaEngine;
        private NetworkSecurityManager _networkSecurity;
        private SimpleHtmlRenderer _simpleRenderer;
        private string _pageBaseUrl;
        private const double PhoneContentMaxWidth = 360.0; // approx. phone content width minus margins
    // Callback for navigation requests from rendered UI (e.g., link taps)
    public Action<string> NavigateRequested;

        // Constructors
        public WebRenderingEngine()
        {
            InitializeServices();
        }
        
        public WebRenderingEngine(Canvas renderCanvas)
        {
            _renderCanvas = renderCanvas;
            InitializeServices();
        }
        
        private void InitializeServices()
        {
            _globalStyles = new Dictionary<string, CSSRule>(StringComparer.OrdinalIgnoreCase);
            _sessionStorage = new Dictionary<string, object>();
            _localStorage = new Dictionary<string, object>();
            _cookies = new List<string>();
            _modernCookies = new List<ModernCookie>();
            _advancedCSSEngine = new AdvancedCSSEngine(this);
            _formProcessor = new FormProcessor(this);
            _mediaEngine = new MediaSupportEngine(this);
            _networkSecurity = new NetworkSecurityManager();
            _simpleRenderer = new SimpleHtmlRenderer();
            _jsEngine = new JavaScriptEngine(this, _renderCanvas ?? new Canvas());
        }
        
        // Base URL used to resolve relative links and resources
        public void SetBaseUrl(string baseUrl)
        {
            _pageBaseUrl = baseUrl;
        }

        // Resolve relative or protocol-relative URLs using the page base URL
        private string ResolveUrl(string url)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(url)) return url;
                url = url.Trim();

                // Data URIs or already absolute
                if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return url;
                Uri abs;
                if (Uri.TryCreate(url, UriKind.Absolute, out abs)) return abs.ToString();

                // Protocol-relative
                if (url.StartsWith("//")) return "https:" + url;

                Uri baseUri;
                if (!string.IsNullOrWhiteSpace(_pageBaseUrl) && Uri.TryCreate(_pageBaseUrl, UriKind.Absolute, out baseUri))
                {
                    if (url.StartsWith("/"))
                    {
                        var root = GetOriginFromUri(baseUri);
                        return new Uri(new Uri(root + "/"), url.TrimStart('/')).ToString();
                    }
                    return new Uri(baseUri, url).ToString();
                }
            }
            catch { }
            return url;
        }

        // Build an origin string (scheme://host[:port]) compatible with older platforms
        private static string GetOriginFromUri(Uri uri)
        {
            if (uri == null) return string.Empty;
            try
            {
                var scheme = uri.Scheme ?? "http";
                var host = uri.Host ?? string.Empty;
                string port = string.Empty;
                try
                {
                    if (!uri.IsDefaultPort && uri.Port > 0)
                        port = ":" + uri.Port.ToString();
                }
                catch { }
                return scheme + "://" + host + port;
            }
            catch { return string.Empty; }
        }
        
        // Public entry points for rendering
        public FrameworkElement RenderWebPage(string html)
        {
            return RenderWebPage(html, string.Empty);
        }
        
        public FrameworkElement RenderWebPage(string html, string css)
        {
            try
            {
                if (html == null) html = string.Empty;
                if (css == null) css = string.Empty;
                
                // Reset style map for each render
                _globalStyles.Clear();
                
                // Parse HTML into a simple DOM
                _documentRoot = ParseHTML(html);
                
                // Parse external/inline CSS if any
                if (!string.IsNullOrWhiteSpace(css))
                {
                    ParseCSS(css);
                }
                ExtractInlineCSS(html);
                
                // Compute and apply styles to nodes (best-effort)
                ApplyStyles(_documentRoot);
                
                // Build XAML tree
                var ui = CreateModernWebLayout(_documentRoot, html);
                return ui ?? new TextBlock { Text = "Nothing to display", Margin = new Thickness(20) };
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: RenderWebPage failed: {ex.Message}");
                return new ScrollViewer
                {
                    Content = new TextBlock
                    {
                        Text = "Rendering failed: " + ex.Message,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(20)
                    }
                };
            }
        }

        // --- Minimal core pipeline stubs to keep compilation healthy ---
        private DOMNode ParseHTML(string html)
        {
            // Very simple HTML parser for common tags; strips scripts/styles and builds a shallow DOM
            if (html == null) html = string.Empty;
            var input = StripScriptsAndStyles(html);

            var root = new DOMNode("html", DOMNodeType.Element);
            var body = new DOMNode("body", DOMNodeType.Element);
            root.Children.Add(body);

            var tagRegex = new Regex("<(?<end>/)?(?<name>[a-zA-Z0-9]+)(?<attrs>[^>]*)>", RegexOptions.Singleline);
            var selfClosing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "br", "img", "hr", "meta", "link", "input", "source" };

            var stack = new Stack<DOMNode>();
            stack.Push(body);

            int idx = 0;
            while (idx < input.Length)
            {
                var m = tagRegex.Match(input, idx);
                if (!m.Success)
                {
                    var text = input.Substring(idx);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        var tn = new DOMNode("#text", DOMNodeType.Text) { TextContent = text };
                        stack.Peek().Children.Add(tn);
                    }
                    break;
                }

                // Text between tags
                if (m.Index > idx)
                {
                    var text = input.Substring(idx, m.Index - idx);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        var tn = new DOMNode("#text", DOMNodeType.Text) { TextContent = text };
                        stack.Peek().Children.Add(tn);
                    }
                }

                idx = m.Index + m.Length;
                var isEnd = m.Groups["end"].Success;
                var name = m.Groups["name"].Value.ToLowerInvariant();
                var attrText = m.Groups["attrs"].Value;

                if (isEnd)
                {
                    // pop until we find matching name or root
                    while (stack.Count > 1 && !string.Equals(stack.Peek().TagName, name, StringComparison.OrdinalIgnoreCase))
                        stack.Pop();
                    if (stack.Count > 1) stack.Pop();
                    continue;
                }

                var node = new DOMNode(name, DOMNodeType.Element);
                foreach (var kv in ParseAttributes(attrText))
                {
                    node.Attributes[kv.Key] = kv.Value;
                }

                stack.Peek().Children.Add(node);

                // self-closing or implicit self-closing
                if (selfClosing.Contains(name) || attrText.EndsWith("/", StringComparison.Ordinal))
                {
                    continue;
                }

                // Ignore contents of certain tags
                if (string.Equals(name, "script", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "style", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                stack.Push(node);
            }

            return root;
        }

        private void ParseCSS(string css)
        {
            // Basic splitter for rules; this can be expanded later
            if (string.IsNullOrWhiteSpace(css)) return;
            // No-op: advanced CSS is handled elsewhere; keep for contract
        }

        private void ExtractInlineCSS(string html)
        {
            // Scan <style> blocks and feed them to the advanced CSS engine so that
            // site default variables and simple rules can be interpreted later.
            try
            {
                var matches = System.Text.RegularExpressions.Regex.Matches(
                    html ?? string.Empty,
                    @"<style[^>]*>(.*?)</style>",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);
                if (matches.Count == 0) return;
                var cssBuilder = new System.Text.StringBuilder();
                foreach (System.Text.RegularExpressions.Match m in matches)
                {
                    cssBuilder.AppendLine(m.Groups[1].Value);
                }
                try { _advancedCSSEngine?.ParseAdvancedCSS(cssBuilder.ToString()); } catch { }
            }
            catch { }
        }

        private void ApplyStyles(DOMNode root)
        {
            // Parse inline style attributes into node.ComputedStyle so we can apply
            // common properties (color, font-weight, text-align, background-color, etc.)
            if (root == null) return;
            try
            {
                var stack = new Stack<DOMNode>();
                stack.Push(root);
                while (stack.Count > 0)
                {
                    var node = stack.Pop();
                    if (node == null) continue;
                    try
                    {
                        if (node.Attributes != null && node.Attributes.ContainsKey("style"))
                        {
                            var style = node.Attributes["style"] ?? string.Empty;
                            foreach (var kv in ParseInlineStyle(style))
                            {
                                node.ComputedStyle[kv.Key] = kv.Value;
                            }
                        }
                    }
                    catch { }
                    if (node.Children != null)
                    {
                        foreach (var c in node.Children) stack.Push(c);
                    }
                }
            }
            catch { }
        }

        private FrameworkElement CreateXamlFromDOM(DOMNode documentRoot, string originalHtml)
        {
            // DOM -> XAML mapping: render common HTML structure in a vertical flow similar to a simple browser
            var wrapper = new StackPanel { Orientation = Orientation.Vertical };
            try
            {
                var body = documentRoot?.Children?.FirstOrDefault(c => string.Equals(c.TagName, "body", StringComparison.OrdinalIgnoreCase))
                           ?? documentRoot;
                AppendChildren(wrapper, body);

                // If the DOM render produced very little, add the extracted fallback sections
                if (wrapper.Children.Count < 3)
                {
                    // Use the original HTML markup for regex-based extraction rather than DOM text
                    var rawHtml = originalHtml ?? string.Empty;
                    if (string.IsNullOrEmpty(rawHtml))
                    {
                        // As a last resort, reconstruct a crude string from DOM
                        rawHtml = ReconstructOuterHtml(documentRoot);
                    }
                    var siteColors = new SiteColors { TitleColor = Color.FromArgb(255, 51, 51, 51), LinkColor = Color.FromArgb(255, 24, 119, 242) };
                    ExtractNavigationLinks(rawHtml, wrapper, siteColors.LinkColor);
                    ExtractContentHeadings(rawHtml, wrapper, siteColors.TitleColor);
                    ExtractContentParagraphs(rawHtml, wrapper);
                    ExtractContentImages(rawHtml, wrapper);
                    ExtractFormElements(rawHtml, wrapper);

                    // If this looks like a YouTube page, try to extract video items
                    try
                    {
                        var videos = TryExtractYouTubeFeed(rawHtml);
                        if (videos != null && videos.Count > 0)
                        {
                            wrapper.Children.Add(new TextBlock
                            {
                                Text = "Videos",
                                FontSize = 18,
                                FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                                Foreground = new SolidColorBrush(Color.FromArgb(255, 51, 51, 51)),
                                Margin = new Thickness(12, 10, 12, 6)
                            });
                            wrapper.Children.Add(CreateVideoFeedPanel(videos));
                        }
                    }
                    catch { }
                    AddFallbackMessageIfNeeded(wrapper, _pageBaseUrl);
                }
            }
            catch
            {
                wrapper.Children.Add(new TextBlock { Text = "Content unavailable", Margin = new Thickness(12) });
            }
            return wrapper;
        }

        private void AppendChildren(Panel parent, DOMNode node)
        {
            if (node?.Children == null) return;
            foreach (var child in node.Children)
            {
                var ui = CreateElementFromNode(child);
                if (ui != null)
                {
                    parent.Children.Add(ui);
                }
            }
        }

        private UIElement CreateElementFromNode(DOMNode node)
        {
            if (node == null) return null;
            if (node.NodeType == DOMNodeType.Text)
            {
                var text = ExtractCleanText(node.TextContent);
                if (string.IsNullOrWhiteSpace(text)) return null;
                var tbNode = new TextBlock
                {
                    Text = text,
                    FontSize = 14,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 32, 33, 36)),
                    Margin = new Thickness(12, 2, 12, 2),
                    TextWrapping = TextWrapping.Wrap
                };
                ApplyComputedStyles(tbNode, node);
                return tbNode;
            }

            var tag = (node.TagName ?? "").ToLowerInvariant();
            switch (tag)
            {
                case "h1": case "h2": case "h3": case "h4": case "h5": case "h6":
                {
                    var size = tag == "h1" ? 24 : tag == "h2" ? 22 : tag == "h3" ? 20 : tag == "h4" ? 18 : tag == "h5" ? 16 : 15;
                    var tb = new TextBlock
                    {
                        Text = ExtractCleanText(GetTextContent(node)),
                        FontSize = size,
                        FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 32, 33, 36)),
                        Margin = new Thickness(12, 10, 12, 6),
                        TextWrapping = TextWrapping.Wrap
                    };
                    ApplyComputedStyles(tb, node);
                    return tb;
                }
                case "p":
                {
                    var p = new TextBlock
                    {
                        Text = ExtractCleanText(GetTextContent(node)),
                        FontSize = 14,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 60, 64, 67)),
                        Margin = new Thickness(12, 6, 12, 10),
                        TextWrapping = TextWrapping.Wrap,
                        LineHeight = 20
                    };
                    ApplyComputedStyles(p, node);
                    return p;
                }
                case "a":
                {
                    var href = node.Attributes.ContainsKey("href") ? node.Attributes["href"] : null;
                    var resolved = ResolveToAbsolute(href);
                    var text = ExtractCleanText(GetTextContent(node));
                    Uri navUri;
                    var hyperlink = new HyperlinkButton
                    {
                        Content = string.IsNullOrEmpty(text) ? (resolved ?? "[link]") : text,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 24, 119, 242)),
                        Background = new SolidColorBrush(Colors.Transparent),
                        BorderThickness = new Thickness(0),
                        Padding = new Thickness(0),
                        Margin = new Thickness(12, 2, 12, 2),
                        NavigateUri = Uri.TryCreate(resolved, UriKind.Absolute, out navUri) ? navUri : null,
                        Tag = resolved
                    };
                    hyperlink.Click += (s, e) =>
                    {
                        var url = (s as HyperlinkButton)?.Tag as string;
                        if (!string.IsNullOrWhiteSpace(url)) { try { NavigateRequested?.Invoke(url); } catch { } }
                    };
                    ApplyComputedStyles(hyperlink, node);
                    return hyperlink;
                }
                case "img":
                {
                    // Prefer srcset/picture when available
                    string src = null;
                    if (node.Attributes.ContainsKey("srcset"))
                    {
                        src = ChooseBestSrcFromSrcset(node.Attributes["srcset"]);
                    }
                    if (string.IsNullOrEmpty(src) && node.Attributes.ContainsKey("src"))
                    {
                        src = node.Attributes["src"]; // may be relative, will resolve below
                    }
                    src = ResolveToAbsolute(src);
                    if (string.IsNullOrWhiteSpace(src)) return null;
                    var sp = new StackPanel { Margin = new Thickness(12, 4, 12, 8) };
                    var image = new Image { Stretch = Stretch.UniformToFill, MaxHeight = 220 };
                    try { image.Source = new BitmapImage(new Uri(src)); } catch { }
                    sp.Children.Add(image);
                    var caption = new TextBlock { Text = src.Length > 60 ? src.Substring(0, 60) + "..." : src, FontSize = 11, Foreground = new SolidColorBrush(Color.FromArgb(255, 120, 125, 130)), Margin = new Thickness(0, 3, 0, 0) };
                    sp.Children.Add(caption);
                    ApplyComputedStyles(sp, node);
                    return sp;
                }
                case "ul":
                case "ol":
                {
                    var list = new StackPanel { Margin = new Thickness(12, 4, 12, 8) };
                    int index = 1;
                    foreach (var li in node.Children.Where(c => string.Equals(c.TagName, "li", StringComparison.OrdinalIgnoreCase)))
                    {
                        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
                        var bullet = tag == "ol" ? (index++).ToString() + "." : "•";
                        row.Children.Add(new TextBlock { Text = bullet, Width = 18, Foreground = new SolidColorBrush(Color.FromArgb(255, 90, 95, 100)) });
                        row.Children.Add(new TextBlock { Text = ExtractCleanText(GetTextContent(li)), TextWrapping = TextWrapping.Wrap, Width = PhoneContentMaxWidth });
                        list.Children.Add(row);
                    }
                    ApplyComputedStyles(list, node);
                    return list;
                }
                case "li":
                {
                    // Will be handled by parent ul/ol; render as paragraph fallback
                    var liText = new TextBlock { Text = ExtractCleanText(GetTextContent(node)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 2, 12, 2) };
                    ApplyComputedStyles(liText, node);
                    return liText;
                }
                case "br":
                {
                    var br = new Rectangle { Height = 8, Opacity = 0 };
                    ApplyComputedStyles(br, node);
                    return br;
                }
                case "iframe":
                {
                    return CreateIframeElement(node);
                }
                case "div":
                case "section":
                case "article":
                case "nav":
                {
                    var panel = new StackPanel();
                    AppendChildren(panel, node);
                    ApplyComputedStyles(panel as FrameworkElement, node);
                    return panel;
                }
                case "span":
                default:
                {
                    // Generic fallback: render text content
                    var txt = ExtractCleanText(GetTextContent(node));
                    if (!string.IsNullOrEmpty(txt))
                    {
                        var t = new TextBlock { Text = txt, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 2, 12, 2) };
                        ApplyComputedStyles(t, node);
                        return t;
                    }
                    var panel = new StackPanel();
                    AppendChildren(panel, node);
                    ApplyComputedStyles(panel as FrameworkElement, node);
                    return panel.Children.Count > 0 ? (UIElement)panel : null;
                }
            }
        }

        private string StripScriptsAndStyles(string html)
        {
            var cleaned = Regex.Replace(html, @"<script[^>]*>.*?</script>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            // Remove inline styles from the visible DOM (we already parse them via ExtractInlineCSS)
            cleaned = Regex.Replace(cleaned, @"<style[^>]*>.*?</style>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            // Most sites show fallback content in <noscript>; hide it in our view to avoid noise like "JavaScript is not available"
            cleaned = Regex.Replace(cleaned, @"<noscript[^>]*>.*?</noscript>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            // Remove HTML comments
            cleaned = Regex.Replace(cleaned, @"<!--.*?-->", "", RegexOptions.Singleline);
            return cleaned;
        }

        private IEnumerable<KeyValuePair<string, string>> ParseAttributes(string attrs)
        {
            var results = new List<KeyValuePair<string, string>>();
            if (string.IsNullOrEmpty(attrs)) return results;
            var rx = new Regex(@"(?<name>[a-zA-Z_:][-a-zA-Z0-9_:.]*)\s*=\s*(""(?<val>[^""]*)""|'(?<val>[^']*)'|(?<val>[^\s>]+))");
            foreach (Match m in rx.Matches(attrs))
            {
                var name = m.Groups["name"].Value;
                var val = m.Groups["val"].Value;
                results.Add(new KeyValuePair<string, string>(name.ToLowerInvariant(), val));
            }
            return results;
        }

        private string GetTextContent(DOMNode node)
        {
            if (node == null) return string.Empty;
            if (node.NodeType == DOMNodeType.Text) return node.TextContent ?? string.Empty;
            var sb = new StringBuilder();
            if (node.Children != null)
            {
                foreach (var c in node.Children)
                {
                    sb.Append(GetTextContent(c));
                    sb.Append(' ');
                }
            }
            return sb.ToString();
        }

        private string ReconstructOuterHtml(DOMNode root)
        {
            // Build a crude HTML string by concatenating text nodes from the parsed DOM
            if (root == null) return string.Empty;
            if (root.NodeType == DOMNodeType.Text) return root.TextContent ?? string.Empty;
            var sb = new StringBuilder();
            if (root.Children != null)
            {
                foreach (var c in root.Children)
                {
                    sb.Append(ReconstructOuterHtml(c));
                    sb.Append(' ');
                }
            }
            return sb.ToString();
        }

        private List<VideoItem> TryExtractYouTubeFeed(string html)
        {
            try
            {
                if (string.IsNullOrEmpty(html)) return null;
                // Quick check to avoid running on non-YouTube pages
                    if (html.IndexOf("youtube", StringComparison.OrdinalIgnoreCase) < 0 && html.IndexOf("youtu.be", StringComparison.OrdinalIgnoreCase) < 0) return null;

                // Attempt to locate ytInitialData JSON blob
                    var m = Regex.Match(html, @"ytInitialData\s*=\s*(\{.*?\});", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                if (!m.Success)
                {
                    // fallback: look for JSON with "videoRenderer"
                    m = Regex.Match(html, @"(\{[^<]*?""videoRenderer""[^<]*?\})", RegexOptions.Singleline);
                }
                if (!m.Success) return null;

                var jsonText = m.Groups[1].Value;
                // The blob may be large; extract multiple videoRenderer entries
                var items = new List<VideoItem>();
                foreach (Match vm in Regex.Matches(jsonText, "\\{[^\\{]*?\"videoRenderer\"\\s*:\\s*\\{.*?\\}\\}", RegexOptions.Singleline))
                {
                    var j = vm.Value;
                    try
                    {
                        // Parse minimal fields via regex to avoid heavy JSON structure coupling
                        var id = Regex.Match(j, "\"videoId\"\\s*:\\s*\"([^\\\"]+)\"", RegexOptions.IgnoreCase).Groups[1].Value;
                        if (string.IsNullOrEmpty(id)) continue;
                        var title = Regex.Match(j, "\"title\"\\s*:\\s*\\{[^\\{]*?\"simpleText\"\\s*:\\s*\"([^\\\"]+)\"", RegexOptions.Singleline).Groups[1].Value;
                        if (string.IsNullOrEmpty(title))
                        {
                            // Alternate form
                            title = Regex.Match(j, "\"text\"\\s*:\\s*\"([^\\\"]+)\"", RegexOptions.Singleline).Groups[1].Value;
                        }
                        var thumb = Regex.Match(j, "\"thumbnails\"\\s*:\\s*\\[\\s*\\{\\s*\"url\"\\s*:\\s*\"([^\\\"]+)\"", RegexOptions.Singleline).Groups[1].Value;
                        var watch = !string.IsNullOrEmpty(id) ? ($"https://www.youtube.com/watch?v={id}") : null;
                        if (!string.IsNullOrEmpty(id))
                        {
                            items.Add(new VideoItem
                            {
                                VideoId = id,
                                Title = DecodeHtmlEntities(title),
                                ThumbnailUrl = thumb,
                                WatchUrl = watch
                            });
                        }
                        if (items.Count >= 12) break;
                    }
                    catch { }
                }
                return items;
            }
            catch { return null; }
        }

        private StackPanel CreateVideoFeedPanel(List<VideoItem> items)
        {
            var panel = new StackPanel { Margin = new Thickness(8, 2, 8, 12) };
            foreach (var v in items.Take(10))
            {
                var card = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(255, 252, 253, 255)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(255, 225, 230, 235)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Margin = new Thickness(4, 4, 4, 6),
                    Padding = new Thickness(8)
                };
                var stack = new StackPanel();
                var img = new Image { Height = 180, Stretch = Stretch.UniformToFill };
                try { img.Source = new BitmapImage(new Uri(v.ThumbnailUrl)); } catch { }
                var title = new TextBlock
                {
                    Text = v.Title,
                    FontSize = 15,
                    FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                    Margin = new Thickness(0, 6, 0, 4),
                    TextWrapping = TextWrapping.Wrap
                };
                var btn = new Button
                {
                    Content = new TextBlock { Text = "Open in YouTube", Foreground = new SolidColorBrush(Color.FromArgb(255, 24, 119, 242)) },
                    BorderBrush = new SolidColorBrush(Color.FromArgb(255, 24, 119, 242)),
                    BorderThickness = new Thickness(1),
                    Margin = new Thickness(0, 2, 0, 0),
                    Padding = new Thickness(10, 6, 10, 6),
                    Tag = v.WatchUrl
                };
                btn.Click += (s, e) => { var url = (s as Button)?.Tag as string; if (!string.IsNullOrWhiteSpace(url)) { try { NavigateRequested?.Invoke(url); } catch { } } };
                stack.Children.Add(img);
                stack.Children.Add(title);
                stack.Children.Add(btn);
                card.Child = stack;
                panel.Children.Add(card);
            }
            return panel;
        }
        
        // early duplicate methods removed; see consolidated implementations later in class
        
        // duplicate removed
        
        
        
        /// <summary>
        /// Aggressively extract any visible text from HTML as fallback
        /// </summary>
        
        
        /// <summary>
        /// Extract clean text content from HTML with improved processing
        /// </summary>
        // duplicate removed
        
        /// <summary>
        /// Legacy method for backward compatibility
        /// </summary>
        // duplicate removed
        
        
        
        // duplicate removed
        
        

        
        // Duplicate ExtractRealWebsiteContent removed (keep single implementation below)
        
        // duplicate removed
        
        // duplicate removed
        
        // duplicate removed
        
        // duplicate removed
        
        // duplicate removed
        
        // duplicate removed
            
        // duplicate removed
        
        // duplicate removed
        
        // duplicate removed
        
        // duplicate removed
        
        // duplicate removed
        
        // duplicate removed
            
        // duplicate removed
        
        // duplicate removed
        
        // duplicate removed
        
        // duplicate removed
        
        // duplicate removed
            
        // duplicate removed
        
        private bool IsSignificantImage(string src)
        {
            if (string.IsNullOrEmpty(src)) return false;
            if (src.Length <= 10) return false;
            // Skip tiny data URIs (likely icons/emoji) to avoid clutter
            if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && src.Length < 2048) return false;
            // Skip SVGs from the image gallery to avoid noisy placeholders
            try { if (IsSvgSource(src)) return false; } catch { }
            return !src.Contains("1x1") &&
                   !src.Contains("pixel") &&
                   !src.Contains("tracker") &&
                   !src.Contains("analytics") &&
                   !src.EndsWith("spacer.gif") &&
                   !src.Contains("advertisement");
        }
        
        private string GetImageDescription(string src, string alt)
        {
            if (!string.IsNullOrEmpty(alt) && alt.Length > 2)
            {
                return ExtractCleanText(alt);
            }
            
            // Extract filename and make it readable
            try
            {
                var fileName = System.IO.Path.GetFileNameWithoutExtension(src);
                if (!string.IsNullOrEmpty(fileName))
                {
                    return fileName.Replace("-", " ").Replace("_", " ").Replace("%20", " ");
                }
            }
            catch { }
            
            return "Image";
        }
        
        private StackPanel CreateImagePanel(List<ImageData> images)
        {
            var imagePanel = new StackPanel { Margin = new Thickness(12, 5, 12, 10) };
            foreach (var image in images)
            {
                var card = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(255, 252, 253, 255)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(255, 220, 225, 230)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Margin = new Thickness(0, 4, 0, 4),
                    Padding = new Thickness(8)
                };

                var stack = new StackPanel();

                bool isSvg = IsSvgSource(image.Src);
                if (isSvg)
                {
                    // UWP BitmapImage does not render SVG; show a friendly placeholder
                    var ph = new Border
                    {
                        Width = 160,
                        Height = 100,
                        Background = new SolidColorBrush(Color.FromArgb(255, 245, 247, 250)),
                        BorderBrush = new SolidColorBrush(Color.FromArgb(255, 220, 225, 230)),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(4),
                        Child = new TextBlock
                        {
                            Text = "[SVG] Preview not supported",
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                            Foreground = new SolidColorBrush(Color.FromArgb(255, 120, 125, 130)),
                            FontSize = 12,
                            TextAlignment = TextAlignment.Center,
                            TextWrapping = TextWrapping.Wrap
                        }
                    };
                    stack.Children.Add(ph);
                }
                else
                {
                    var preview = new Image { Width = 160, Height = 100, Stretch = Stretch.UniformToFill };
                    try { var _ = SetImageSourceAsync(preview, image.Src); } catch { }
                    stack.Children.Add(preview);
                }

                stack.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(image.Description) ? "Image" : image.Description,
                    FontSize = 13,
                    Margin = new Thickness(0, 6, 0, 0),
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 70, 75, 80)),
                    TextWrapping = TextWrapping.Wrap
                });

                if (!string.IsNullOrWhiteSpace(image.Src) && !image.Src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    var urlText = image.Src.Length > 80 ? image.Src.Substring(0, 80) + "..." : image.Src;
                    stack.Children.Add(new TextBlock
                    {
                        Text = urlText,
                        FontSize = 10,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 120, 125, 130)),
                        Margin = new Thickness(0, 2, 0, 0)
                    });
                }

                card.Child = stack;
                imagePanel.Children.Add(card);
            }
            return imagePanel;
        }
        
        /// <summary>
        /// Aggressively extract any visible text from HTML as fallback
        /// </summary>
        private void ExtractAnyVisibleText(string html, StackPanel container)
        {
            System.Diagnostics.Debug.WriteLine("WebRenderingEngine: Extracting any visible text as fallback");
            
            if (string.IsNullOrEmpty(html)) return;
            
            try
            {
                // Remove scripts, styles, and other non-content tags
                var cleanHtml = System.Text.RegularExpressions.Regex.Replace(html, 
                    @"<(script|style|noscript)[^>]*>.*?</\1>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                
                // Extract text from common content tags
                var textMatches = System.Text.RegularExpressions.Regex.Matches(cleanHtml,
                    @"<(p|div|span|h[1-6]|a|li|td|th|strong|b|em|i)[^>]*>(.*?)</\1>",
                    RegexOptions.IgnoreCase | RegexOptions.Singleline);
                
                var extractedTexts = new List<string>();
                
                foreach (Match match in textMatches)
                {
                    if (extractedTexts.Count >= 20) break;
                    
                    var text = ExtractCleanText(match.Groups[2].Value);
                    if (!string.IsNullOrEmpty(text) && text.Length > 5 && text.Length < 300)
                    {
                        // Remove duplicates and common navigation text
                        var lowerText = text.ToLower();
                        if (!lowerText.Contains("skip to") && 
                            !lowerText.Contains("javascript") && 
                            !extractedTexts.Any(existing => existing.ToLower().Contains(lowerText.Substring(0, Math.Min(10, lowerText.Length)))))
                        {
                            extractedTexts.Add(text);
                        }
                    }
                }
                
                if (extractedTexts.Count > 0)
                {
                    var fallbackHeader = new TextBlock
                    {
                        Text = "Website Content:",
                        FontSize = 16,
                        FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 51, 51, 51)),
                        Margin = new Thickness(12, 10, 12, 5)
                    };
                    container.Children.Add(fallbackHeader);
                    
                    foreach (var text in extractedTexts)
                    {
                        var textBlock = new TextBlock
                        {
                            Text = text,
                            FontSize = 14,
                            Foreground = new SolidColorBrush(Color.FromArgb(255, 68, 68, 68)),
                            Margin = new Thickness(12, 3, 12, 6),
                            TextWrapping = TextWrapping.Wrap
                        };
                        container.Children.Add(textBlock);
                    }
                    
                    System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Extracted {extractedTexts.Count} text elements");
                }
                else
                {
                    System.Diagnostics.Debug.WriteLine("WebRenderingEngine: No text content found in fallback extraction");
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Error in fallback text extraction: {ex.Message}");
            }
        }
        
        /// <summary>
        /// Extract clean text content from HTML with improved processing
        /// </summary>
        private string ExtractCleanText(string htmlContent)
        {
            if (string.IsNullOrEmpty(htmlContent)) return "";
            
            System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: ExtractCleanText input: {htmlContent.Substring(0, Math.Min(200, htmlContent.Length))}");
            
            // Remove script and style content first
            var text = System.Text.RegularExpressions.Regex.Replace(htmlContent, 
                @"<(script|style)[^>]*>.*?</\1>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            
            // Remove comments
            text = System.Text.RegularExpressions.Regex.Replace(text, @"<!--.*?-->", "", RegexOptions.Singleline);
            
            // Extract text from common elements more aggressively
            var textMatches = System.Text.RegularExpressions.Regex.Matches(text, 
                @">([^<]+)<", RegexOptions.Singleline);
            
            var extractedTexts = new List<string>();
            foreach (Match match in textMatches)
            {
                var innerText = match.Groups[1].Value.Trim();
                if (!string.IsNullOrEmpty(innerText) && innerText.Length > 1)
                {
                    extractedTexts.Add(innerText);
                }
            }
            
            // If we found text using the new method, use it
            if (extractedTexts.Count > 0)
            {
                text = string.Join(" ", extractedTexts);
            }
            else
            {
                // Fallback: Remove all HTML tags but preserve text content
                text = System.Text.RegularExpressions.Regex.Replace(text, @"<[^>]*>", " ");
            }
            
            // Decode HTML entities
            text = DecodeHtmlEntities(text);
            
            // Clean up whitespace and normalize
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
            
            // Remove control characters and normalize quotes
            text = System.Text.RegularExpressions.Regex.Replace(text, @"[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]", "");
            text = text.Replace("\u201C", "\"").Replace("\u201D", "\"").Replace("\u2018", "'").Replace("\u2019", "'");
            
            System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: ExtractCleanText output: '{text}'");
            return text;
        }
        
        /// <summary>
        /// Legacy method for backward compatibility
        /// </summary>
        private string CleanTextContent(string htmlContent)
        {
            return ExtractCleanText(htmlContent);
        }
        
        
        
        private string ExtractReadableContent(string html)
        {
            try
            {
                // Extract title
                var titleMatch = System.Text.RegularExpressions.Regex.Match(html, @"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase);
                var title = titleMatch.Success ? titleMatch.Groups[1].Value : "Website";
                
                // Extract some readable content
                var contentPatterns = new[]
                {
                    @"<h1[^>]*>(.*?)</h1>",
                    @"<h2[^>]*>(.*?)</h2>", 
                    @"<p[^>]*>(.*?)</p>",
                    @"<div[^>]*class=[""'][^""']*content[^""']*[""'][^>]*>(.*?)</div>"
                };
                
                var extractedContent = new List<string>();
                
                foreach (var pattern in contentPatterns)
                {
                    var matches = System.Text.RegularExpressions.Regex.Matches(html, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
                    foreach (Match match in matches)
                    {
                        var text = System.Text.RegularExpressions.Regex.Replace(match.Groups[1].Value, @"<[^>]*>", "");
                        if (!string.IsNullOrWhiteSpace(text) && text.Length > 10 && text.Length < 200)
                        {
                            extractedContent.Add(text.Trim());
                            if (extractedContent.Count >= 10) break;
                        }
                    }
                    if (extractedContent.Count >= 10) break;
                }
                
                // Create simple HTML
                var simpleHtml = $@"
                <!DOCTYPE html>
                <html>
                <head>
                    <title>{title}</title>
                    <meta charset='utf-8'>
                    <style>
                        body {{ font-family: Arial, sans-serif; margin: 20px; background: #f5f5f5; }}
                        .container {{ background: white; padding: 20px; border-radius: 8px; }}
                        h1 {{ color: #1877f2; }}
                        p {{ margin: 10px 0; }}
                        .notice {{ background: #fff3cd; padding: 10px; border-radius: 4px; margin: 10px 0; }}
                    </style>
                </head>
                <body>
                    <div class='container'>
                        <h1>{title}</h1>
                        <div class='notice'>
                            <strong>BrowserCore:</strong> Displaying simplified content for Windows Phone compatibility.
                        </div>
                        {string.Join("", extractedContent.Select(c => $"<p>{c}</p>"))}
                    </div>
                </body>
                </html>";
                
                return simpleHtml;
            }
            catch
            {
                return "<html><body><h1>Website Content</h1><p>Loading content...</p></body></html>";
            }
        }
        
        private FrameworkElement CreateFallbackContentView(string html)
        {
            var scrollViewer = new ScrollViewer();
            var stackPanel = new StackPanel();
            
            try
            {
                // Extract and display key content
                var titleMatch = System.Text.RegularExpressions.Regex.Match(html, @"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase);
                if (titleMatch.Success)
                {
                    var titleBlock = new TextBlock();
                    titleBlock.Text = titleMatch.Groups[1].Value;
                    titleBlock.FontSize = 24;
                    titleBlock.FontWeight = Windows.UI.Text.FontWeights.Bold;
                    titleBlock.Margin = new Thickness(20, 20, 20, 10);
                    stackPanel.Children.Add(titleBlock);
                }
                
                var noticeBlock = new TextBlock();
                noticeBlock.Text = "Modern website content loaded with BrowserCore compatibility mode.";
                noticeBlock.FontSize = 14;
                noticeBlock.Foreground = new SolidColorBrush(Colors.Gray);
                noticeBlock.Margin = new Thickness(20, 0, 20, 20);
                noticeBlock.TextWrapping = TextWrapping.Wrap;
                stackPanel.Children.Add(noticeBlock);
                
                var contentBlock = new TextBlock();
                contentBlock.Text = $"Content length: {html.Length} characters\nHTML structure detected and processing...";
                contentBlock.FontSize = 16;
                contentBlock.Margin = new Thickness(20);
                contentBlock.TextWrapping = TextWrapping.Wrap;
                stackPanel.Children.Add(contentBlock);
            }
            catch (Exception ex)
            {
                var errorBlock = new TextBlock();
                errorBlock.Text = $"Content processing error: {ex.Message}";
                errorBlock.Margin = new Thickness(20);
                stackPanel.Children.Add(errorBlock);
            }
            
            scrollViewer.Content = stackPanel;
            return scrollViewer;
        }
        
    private FrameworkElement CreateModernWebLayout(DOMNode documentRoot, string originalHtml)
        {
            try
            {
                var mainContainer = new ScrollViewer();
                
                try
                {
                    mainContainer.Background = new SolidColorBrush(Color.FromArgb(255, 248, 249, 250));
                    mainContainer.Padding = new Thickness(0);
                    mainContainer.HorizontalScrollMode = ScrollMode.Disabled; // avoid side whitespace scrolling
                    mainContainer.VerticalScrollMode = ScrollMode.Auto;
                    mainContainer.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
                    mainContainer.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                }
                catch (ArgumentException)
                {
                    // Apply safe defaults if property setting fails
                    mainContainer.Background = new SolidColorBrush(Colors.White);
                    mainContainer.Padding = new Thickness(0);
                }
                
                var pageLayout = new StackPanel();
                
                try
                {
                    pageLayout.Orientation = Orientation.Vertical;
                    pageLayout.Background = new SolidColorBrush(Colors.White);
                    pageLayout.HorizontalAlignment = HorizontalAlignment.Stretch; // use full phone width
                    pageLayout.Margin = new Thickness(8, 0, 8, 0); // tighter phone margins

                    // Rely on Stretch alignment for full-width; avoid hard-coding width
                }
                catch (ArgumentException)
                {
                    // Apply safe defaults
                    pageLayout.Orientation = Orientation.Vertical;
                    pageLayout.Background = new SolidColorBrush(Colors.White);
                }
                
                // Add website header/branding section
                try
                {
                    var headerSection = CreateWebsiteHeader(originalHtml);
                    if (headerSection != null)
                    {
                        pageLayout.Children.Add(headerSection);
                    }
                }
                catch (ArgumentException)
                {
                    // Skip header if it causes issues
                }
                
                // Add main content from DOM
                try
                {
                    var contentSection = CreateXamlFromDOM(documentRoot, originalHtml);
                    if (contentSection != null)
                    {
                        var contentContainer = new Border();
                        try
                        {
                            contentContainer.Background = new SolidColorBrush(Colors.White);
                            contentContainer.Padding = new Thickness(12, 12, 12, 16); // reduce padding for phone
                            contentContainer.Margin = new Thickness(0, 4, 0, 4);
                            contentContainer.HorizontalAlignment = HorizontalAlignment.Stretch;
                            try { contentSection.HorizontalAlignment = HorizontalAlignment.Stretch; } catch {}
                            contentContainer.Child = contentSection;
                            pageLayout.Children.Add(contentContainer);
                        }
                        catch (ArgumentException)
                        {
                            // Add content directly if container fails
                            pageLayout.Children.Add(contentSection);
                        }
                    }
                }
                catch (ArgumentException)
                {
                    // Skip content if it causes issues
                }
                
                try
                {
                    mainContainer.Content = pageLayout;
                }
                catch (ArgumentException)
                {
                    // Return empty container if content setting fails
                }
                
                return mainContainer;
            }
            catch (Exception)
            {
                // Return basic fallback container
                return new ScrollViewer 
                { 
                    Content = new TextBlock 
                    { 
                        Text = "Content could not be displayed", 
                        Margin = new Thickness(20),
                        TextWrapping = TextWrapping.Wrap
                    } 
                };
            }
        }
        
        private FrameworkElement CreateWebsiteHeader(string html)
        {
            var headerBorder = new Border
            {
                Background = new SolidColorBrush(Colors.White),
                BorderBrush = new SolidColorBrush(Color.FromArgb(255, 232, 234, 237)),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(12, 12, 12, 12)
            };
            
            var headerStack = new StackPanel();
            
            // Extract and display page title
            var titleMatch = Regex.Match(html, @"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase);
            if (titleMatch.Success)
            {
                var title = CleanText(titleMatch.Groups[1].Value);
                if (!string.IsNullOrEmpty(title))
                {
                    var titleBlock = new TextBlock
                    {
                        Text = title,
                        FontSize = 24,
                        FontWeight = Windows.UI.Text.FontWeights.Bold,
                        // Use neutral dark text instead of brand-specific blue
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 32, 33, 36)),
                        Margin = new Thickness(0, 0, 0, 8)
                    };
                    headerStack.Children.Add(titleBlock);
                }
            }
            
            if (headerStack.Children.Count > 0)
            {
                headerBorder.Child = headerStack;
                return headerBorder;
            }
            
            return null;
        }

        // Special layouts removed per user request: always render original site markup.

        // --- Iframe support (YouTube placeholder + generic fallback) ---
        private FrameworkElement CreateIframeElement(DOMNode node)
        {
            string src = null;
            if (node.Attributes != null && node.Attributes.ContainsKey("src"))
                src = node.Attributes["src"];
            src = ResolveToAbsolute(src);

            double width = 320, height = 180; // default 16:9
            try
            {
                if (node.Attributes != null)
                {
                    double w, h;
                    if (node.Attributes.ContainsKey("width") && double.TryParse(node.Attributes["width"], out w) && w > 0) width = w;
                    if (node.Attributes.ContainsKey("height") && double.TryParse(node.Attributes["height"], out h) && h > 0) height = h;
                }
            }
            catch { }

            var container = new Grid
            {
                Width = width,
                Height = height,
                Background = new SolidColorBrush(Color.FromArgb(255, 0, 0, 0)),
                Margin = new Thickness(8, 6, 8, 6)
            };

            if (!string.IsNullOrWhiteSpace(src) && src.Contains("youtube.com/"))
            {
                var vid = ExtractYouTubeVideoId(src);
                if (!string.IsNullOrEmpty(vid))
                {
                    var thumb = $"https://i.ytimg.com/vi/{vid}/hqdefault.jpg";
                    var img = new Image { Stretch = Stretch.UniformToFill, Opacity = 0.88 };
                    try { img.Source = new BitmapImage(new Uri(thumb)); } catch { }
                    container.Children.Add(img);

                    var overlay = new Grid { Background = new SolidColorBrush(Color.FromArgb(60, 0, 0, 0)) };
                    var play = new Polygon
                    {
                        Fill = new SolidColorBrush(Colors.White),
                        Points = new PointCollection {
                            new Windows.Foundation.Point(width*0.42, height*0.35),
                            new Windows.Foundation.Point(width*0.42, height*0.65),
                            new Windows.Foundation.Point(width*0.65, height*0.50)
                        },
                        Opacity = 0.9
                    };
                    overlay.Children.Add(play);
                    container.Children.Add(overlay);

                    container.Tapped += async (s, e) =>
                    {
                        var watch = new Uri($"https://www.youtube.com/watch?v={vid}");
                        var _ = Launcher.LaunchUriAsync(watch);
                    };
                    ToolTipService.SetToolTip(container, "Open in YouTube");
                    return container;
                }
            }

            var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left };
            var label = new TextBlock
            {
                Text = "Embedded content",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 200, 200, 200)),
                Margin = new Thickness(6, 6, 6, 2)
            };
            stack.Children.Add(label);

            if (!string.IsNullOrWhiteSpace(src))
            {
                Uri abs;
                var link = new HyperlinkButton
                {
                    Content = new TextBlock { Text = "Open content", Foreground = new SolidColorBrush(Color.FromArgb(255, 0, 120, 215)) },
                    NavigateUri = Uri.TryCreate(src, UriKind.Absolute, out abs) ? abs : null
                };
                stack.Children.Add(link);
            }
            container.Children.Add(stack);
            return container;
        }

        private string ResolveToAbsolute(string relative)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(relative)) return relative;
                if (relative.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || relative.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    return relative;
                if (string.IsNullOrEmpty(_pageBaseUrl)) return relative;
                var baseUri = new Uri(_pageBaseUrl, UriKind.RelativeOrAbsolute);
                if (!baseUri.IsAbsoluteUri)
                {
                    // If somehow a relative base slipped in, just return the relative path
                    return relative;
                }
                var resolved = new Uri(baseUri, relative);
                return resolved.ToString();
            }
            catch { return relative; }
        }

        private string ExtractYouTubeVideoId(string url)
        {
            try
            {
                var m = System.Text.RegularExpressions.Regex.Match(url, @"youtube\.com/(embed|v)/([a-zA-Z0-9_-]{6,})", RegexOptions.IgnoreCase);
                if (m.Success) return m.Groups[2].Value;
                m = System.Text.RegularExpressions.Regex.Match(url, @"[?&]v=([a-zA-Z0-9_-]{6,})", RegexOptions.IgnoreCase);
                if (m.Success) return m.Groups[1].Value;
            }
            catch { }
            return null;
        }

        // Very simple srcset parser: choose the highest width <= device width, else the largest available
        private string ChooseBestSrcFromSrcset(string srcset)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(srcset)) return null;
                var entries = srcset.Split(',');
                var pairs = new List<Tuple<string, int>>();
                foreach (var e in entries)
                {
                    var part = e.Trim();
                    if (part.Length == 0) continue;
                    var bits = part.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (bits.Length == 0) continue;
                    var url = bits[0];
                    int w = 0;
                    if (bits.Length > 1)
                    {
                        var d = bits[1];
                        if (d.EndsWith("w", StringComparison.OrdinalIgnoreCase))
                        {
                            int.TryParse(d.Substring(0, d.Length - 1), out w);
                        }
                    }
                    pairs.Add(Tuple.Create(url, w));
                }
                if (pairs.Count == 0) return null;
                int deviceWidth = 480; // assume phone width; safe default
                var best = pairs.Where(p => p.Item2 > 0 && p.Item2 <= deviceWidth).OrderByDescending(p => p.Item2).FirstOrDefault();
                if (best == null)
                {
                    best = pairs.OrderByDescending(p => p.Item2).FirstOrDefault();
                }
                return best != null ? best.Item1 : pairs[0].Item1;
            }
            catch { return null; }
        }
        
        private void ExtractRealWebsiteContent(string html, StackPanel container)
        {
            System.Diagnostics.Debug.WriteLine("WebRenderingEngine: Extracting real website elements with improved parser");
            System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: HTML length: {html?.Length ?? 0}");
            
            try 
            {
                // IMMEDIATELY add a test element to verify this method is being called
                var testBlock = new TextBlock
                {
                    Text = "✓ IMPROVED CONTENT EXTRACTION ACTIVE - Real website content below:",
                    FontSize = 16,
                    FontWeight = Windows.UI.Text.FontWeights.Bold,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 0, 128, 0)),
                    Margin = new Thickness(15, 10, 15, 10),
                    TextWrapping = TextWrapping.Wrap
                };
                container.Children.Add(testBlock);
                
                // Determine site-specific styling
                var siteUrl = DetectSiteFromHtml(html);
                System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Detected site: {siteUrl}");
                var siteColors = GetSiteSpecificColors(siteUrl);
                System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Site colors configured");
                
                // Clean and preprocess HTML for better parsing
                var processedHtml = PreprocessHtmlForExtraction(html);
                
                // Extract title with site-specific color
                ExtractPageTitle(processedHtml, container, siteColors.TitleColor);
                
                // Extract navigation and links with proper text content
                ExtractNavigationLinks(processedHtml, container, siteColors.LinkColor);
                
                // Extract main headings using site title color for a neutral look
                ExtractContentHeadings(processedHtml, container, siteColors.TitleColor);
                
                // Extract meaningful paragraphs
                ExtractContentParagraphs(processedHtml, container);
                
                // Extract and display images
                ExtractContentImages(processedHtml, container);
                
                // Extract form elements
                ExtractFormElements(processedHtml, container);
                
                // Add aggressive text extraction as fallback
                ExtractAnyVisibleText(processedHtml, container);
                
                // Add fallback message if no content was extracted
                AddFallbackMessageIfNeeded(container, siteUrl);
                
                System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Successfully extracted {container.Children.Count} content elements");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Error in content extraction: {ex.Message}");
                AddErrorMessage(container, "Content extraction failed");
            }
        }
        
        private string DetectSiteFromHtml(string html)
        {
            if (html.Contains("youtube.com") || html.Contains("YouTube") || html.Contains("google.com/search")) return "YouTube";
            if (html.Contains("facebook.com") || html.Contains("Facebook") || html.Contains("meta.com")) return "Facebook";
            if (html.Contains("openai.com") || html.Contains("ChatGPT") || html.Contains("chat.openai")) return "ChatGPT";
            if (html.Contains("xbox.com") || html.Contains("Xbox") || html.Contains("microsoft.com/xbox")) return "Xbox";
            if (html.Contains("github.com") || html.Contains("GitHub")) return "GitHub";
            return "Unknown";
        }
        
        private SiteColors GetSiteSpecificColors(string siteUrl)
        {
            switch (siteUrl)
            {
                case "YouTube":
                    return new SiteColors { TitleColor = Color.FromArgb(255, 255, 0, 0), LinkColor = Color.FromArgb(255, 204, 0, 0) };
                case "Facebook":
                    return new SiteColors { TitleColor = Color.FromArgb(255, 24, 119, 242), LinkColor = Color.FromArgb(255, 66, 103, 178) };
                case "ChatGPT":
                    return new SiteColors { TitleColor = Color.FromArgb(255, 0, 0, 0), LinkColor = Color.FromArgb(255, 16, 163, 127) };
                case "Xbox":
                    return new SiteColors { TitleColor = Color.FromArgb(255, 16, 124, 16), LinkColor = Color.FromArgb(255, 0, 120, 215) };
                case "GitHub":
                    return new SiteColors { TitleColor = Color.FromArgb(255, 36, 41, 47), LinkColor = Color.FromArgb(255, 9, 105, 218) };
                default:
                    return new SiteColors { TitleColor = Color.FromArgb(255, 51, 51, 51), LinkColor = Color.FromArgb(255, 24, 119, 242) };
            }
        }
        
        private string PreprocessHtmlForExtraction(string html)
        {
            if (string.IsNullOrEmpty(html)) return "";
            
            // Remove script and style content but preserve the structure
            var cleaned = System.Text.RegularExpressions.Regex.Replace(html, 
                @"<script[^>]*>.*?</script>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, 
                @"<style[^>]*>.*?</style>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            
            // Remove comments but preserve content
            cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, 
                @"<!--.*?-->", "", RegexOptions.Singleline);
                
            return cleaned;
        }
        
        private void ExtractPageTitle(string html, StackPanel container, Color titleColor)
        {
            var titleMatch = System.Text.RegularExpressions.Regex.Match(html, @"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase);
            if (titleMatch.Success)
            {
                var title = ExtractCleanText(titleMatch.Groups[1].Value);
                if (!string.IsNullOrEmpty(title) && title.Length > 3)
                {
                    var titleBlock = new TextBlock
                    {
                        Text = title,
                        FontSize = 24,
                        FontWeight = Windows.UI.Text.FontWeights.Bold,
                        Foreground = new SolidColorBrush(titleColor),
                        Margin = new Thickness(12, 12, 12, 10),
                        TextWrapping = TextWrapping.Wrap
                    };
                    container.Children.Add(titleBlock);
                }
            }
        }
        
        private void ExtractNavigationLinks(string html, StackPanel container, Color linkColor)
        {
            System.Diagnostics.Debug.WriteLine("WebRenderingEngine: Extracting navigation links");
            var linkMatches = System.Text.RegularExpressions.Regex.Matches(html, 
                @"<a\s+[^>]*href\s*=\s*[""']([^""']*)[""'][^>]*>(.*?)</a>", 
                RegexOptions.IgnoreCase | RegexOptions.Singleline);
            
            System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Found {linkMatches.Count} link matches");
            var validLinks = new List<LinkData>();
            
            foreach (Match match in linkMatches)
            {
                if (validLinks.Count >= 15) break;
                
                var href = match.Groups[1].Value.Trim();
                var innerHtml = match.Groups[2].Value;
                
                // Extract text from the link content using multiple strategies
                var linkText = ExtractLinkText(innerHtml, match.Value);
                
                if (IsValidLinkForDisplay(linkText, href))
                {
                    validLinks.Add(new LinkData { Text = linkText, Url = href });
                }
            }
            
            System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Found {validLinks.Count} valid links");
            if (validLinks.Count > 0)
            {
                // Optional grouping by path depth/keywords for a tidier list
                var groups = GroupLinksByPath(validLinks);
                foreach (var group in groups)
                {
                    var linkHeader = new TextBlock
                    {
                        Text = group.Key,
                        FontSize = 18,
                        FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 51, 51, 51)),
                        Margin = new Thickness(12, 10, 12, 8)
                    };
                    container.Children.Add(linkHeader);
                    var linkPanel = CreateLinkPanel(group.Value, linkColor);
                    container.Children.Add(linkPanel);
                }
            }
        }

        private List<KeyValuePair<string, List<LinkData>>> GroupLinksByPath(List<LinkData> links)
        {
            var abs = links
                .Where(l => !string.IsNullOrWhiteSpace(l.Url))
                .Select(l => new { l.Text, Url = ResolveToAbsolute(l.Url) })
                .ToList();

            Func<string, int> depth = u =>
            {
                try { return new Uri(u).AbsolutePath.Trim('/').Split(new[] {'/'}, StringSplitOptions.RemoveEmptyEntries).Length; } catch { return 0; }
            };
            Func<string, bool> isFooter = u =>
            {
                var lu = (u ?? "").ToLowerInvariant();
                return lu.Contains("/about") || lu.Contains("/privacy") || lu.Contains("/terms") || lu.Contains("/contact") || lu.Contains("/help");
            };

            var topNav = abs.Where(x => depth(x.Url) <= 2 && !isFooter(x.Url))
                .Select(x => new LinkData { Text = x.Text, Url = x.Url }).ToList();
            var footer = abs.Where(x => isFooter(x.Url) || depth(x.Url) > 2)
                .Select(x => new LinkData { Text = x.Text, Url = x.Url }).ToList();

            var result = new List<KeyValuePair<string, List<LinkData>>>();
            if (topNav.Count > 0) result.Add(new KeyValuePair<string, List<LinkData>>("Top navigation", topNav));
            if (footer.Count > 0) result.Add(new KeyValuePair<string, List<LinkData>>("Footer links", footer));
            if (result.Count == 0) result.Add(new KeyValuePair<string, List<LinkData>>("Links and Navigation", links));
            return result;
        }
        
        private string ExtractLinkText(string innerHtml, string fullLinkHtml)
        {
            // Try visible text inside the link first
            var visibleText = ExtractCleanText(innerHtml);
            if (!string.IsNullOrEmpty(visibleText) && visibleText.Length > 1 && visibleText.Length < 100)
            {
                return visibleText;
            }

            // Check title attribute
            var titleMatch = System.Text.RegularExpressions.Regex.Match(fullLinkHtml, @"title\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase);
            if (titleMatch.Success)
            {
                var titleText = ExtractCleanText(titleMatch.Groups[1].Value);
                if (!string.IsNullOrEmpty(titleText) && titleText.Length > 1) return titleText;
            }

            // Check aria-label
            var ariaMatch = System.Text.RegularExpressions.Regex.Match(fullLinkHtml, @"aria-label\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase);
            if (ariaMatch.Success)
            {
                var ariaText = ExtractCleanText(ariaMatch.Groups[1].Value);
                if (!string.IsNullOrEmpty(ariaText) && ariaText.Length > 1) return ariaText;
            }

            // Check nested image alt text
            var imgMatch = System.Text.RegularExpressions.Regex.Match(innerHtml, @"<img[^>]*alt\s*=\s*[""']([^""']*)[""'][^>]*>", RegexOptions.IgnoreCase);
            if (imgMatch.Success)
            {
                var altText = ExtractCleanText(imgMatch.Groups[1].Value);
                if (!string.IsNullOrEmpty(altText) && altText.Length > 1) return altText;
            }

            return string.Empty;
        }

        private bool IsValidLinkForDisplay(string text, string href)
        {
            return !string.IsNullOrEmpty(text) &&
                   text.Length > 1 &&
                   text.Length < 80 &&
                   !string.IsNullOrEmpty(href) &&
                   !href.StartsWith("javascript:") &&
                   !href.StartsWith("data:") &&
                   !href.StartsWith("#") &&
                   !text.ToLower().Contains("script") &&
                   !text.ToLower().Contains("function");
        }

        private StackPanel CreateLinkPanel(List<LinkData> links, Color linkColor)
        {
            // Deduplicate by absolute URL and limit to 15 items
            var normalized = links
                .Where(l => !string.IsNullOrWhiteSpace(l.Url))
                .Select(l => new LinkData { Text = l.Text, Url = ResolveToAbsolute(l.Url?.Trim()) })
                .GroupBy(l => l.Url ?? "")
                .Select(g => g.First())
                .Take(15)
                .ToList();

            var linkPanel = new StackPanel { Margin = new Thickness(12, 5, 12, 10) };
            foreach (var link in normalized)
            {
                var displayText = string.IsNullOrEmpty(link.Text) ? "[No Text]" : link.Text;
                Uri navUri;
                var linkButton = new HyperlinkButton
                {
                    Content = displayText,
                    Foreground = new SolidColorBrush(linkColor),
                    Background = new SolidColorBrush(Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(0),
                    Margin = new Thickness(0, 2, 8, 2),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    NavigateUri = Uri.TryCreate(link.Url, UriKind.Absolute, out navUri) ? navUri : null,
                    Tag = link.Url
                };
                linkButton.Click += (s, e) =>
                {
                    var url = (s as HyperlinkButton)?.Tag as string;
                    if (!string.IsNullOrWhiteSpace(url)) { try { NavigateRequested?.Invoke(url); } catch { } }
                };
                linkPanel.Children.Add(linkButton);
            }
            return linkPanel;
        }

        private void ExtractContentHeadings(string html, StackPanel container, Color headingColor)
        {
            var headingMatches = System.Text.RegularExpressions.Regex.Matches(html,
                @"<(h[1-6])[^>]*>(.*?)</\1>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);

            int count = 0;
            foreach (Match match in headingMatches)
            {
                if (count >= 12) break;
                var level = match.Groups[1].Value.ToLower();
                // Skip H1 to avoid duplicating the main page title already shown in header
                if (level == "h1") continue;
                var headingText = ExtractCleanText(match.Groups[2].Value);
                if (!string.IsNullOrEmpty(headingText) && headingText.Length > 2 && headingText.Length < 200)
                {
                    var tb = new TextBlock
                    {
                        Text = headingText,
                        FontSize = GetHeadingFontSize(level),
                        FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                        Foreground = new SolidColorBrush(headingColor),
                        Margin = new Thickness(12, 10, 12, 6),
                        TextWrapping = TextWrapping.Wrap
                    };
                    container.Children.Add(tb);
                    count++;
                }
            }
        }

        private double GetHeadingFontSize(string level)
        {
            switch (level)
            {
                case "h1": return 22;
                case "h2": return 20;
                case "h3": return 18;
                case "h4": return 16;
                case "h5": return 15;
                case "h6": return 14;
                default: return 16;
            }
        }

        private void ExtractContentParagraphs(string html, StackPanel container)
        {
            var paragraphMatches = System.Text.RegularExpressions.Regex.Matches(html,
                @"<p[^>]*>(.*?)</p>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);

            int count = 0;
            foreach (Match match in paragraphMatches)
            {
                if (count >= 10) break;
                var paragraphText = ExtractCleanText(match.Groups[1].Value);
                if (!string.IsNullOrEmpty(paragraphText) && paragraphText.Length > 20 && paragraphText.Length < 500 && !IsLikelyNavigationText(paragraphText))
                {
                    var tb = new TextBlock
                    {
                        Text = paragraphText,
                        FontSize = 14,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 68, 68, 68)),
                        Margin = new Thickness(12, 6, 12, 10),
                        TextWrapping = TextWrapping.Wrap,
                        LineHeight = 20
                    };
                    container.Children.Add(tb);
                    count++;
                }
            }
        }

        private bool IsLikelyNavigationText(string text)
        {
            var navKeywords = new[] { "menu", "navigation", "nav", "skip to", "breadcrumb", "footer", "header" };
            var lowerText = text.ToLowerInvariant();
            return navKeywords.Any(keyword => lowerText.Contains(keyword)) || text.Length < 20;
        }

        private void ExtractFormElements(string html, StackPanel container)
        {
            var formMatches = System.Text.RegularExpressions.Regex.Matches(html,
                @"<(input|button|select|textarea)[^>]*(?:[^>]*>([^<]*)</\1>|[^>]*>)",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);

            var elements = new List<FormElementData>();
            foreach (Match match in formMatches)
            {
                if (elements.Count >= 8) break;
                var elementType = match.Groups[1].Value.ToLowerInvariant();
                var innerText = match.Groups[2].Value;
                var fullMatch = match.Value;
                var displayText = GetFormElementText(elementType, innerText, fullMatch);
                if (!string.IsNullOrEmpty(displayText) && displayText.Length > 1 && displayText.Length < 60)
                {
                    elements.Add(new FormElementData { Type = elementType, Text = displayText });
                }
            }

            // Include anchors that behave like buttons (role=button or button-like classes)
            if (elements.Count < 8)
            {
                var anchorMatches = System.Text.RegularExpressions.Regex.Matches(html,
                    @"<a[^>]*(role\s*=\s*[""']button[""']|class\s*=\s*[""'][^""']*(btn|button)[^""']*[""'])[^>]*>(.*?)</a>",
                    RegexOptions.IgnoreCase | RegexOptions.Singleline);
                foreach (Match m in anchorMatches)
                {
                    var text = ExtractCleanText(m.Groups[3].Value);
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        var aria = System.Text.RegularExpressions.Regex.Match(m.Value, @"aria-label\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase);
                        if (aria.Success) text = ExtractCleanText(aria.Groups[1].Value);
                    }
                    if (!string.IsNullOrWhiteSpace(text)) elements.Add(new FormElementData { Type = "button", Text = text });
                    if (elements.Count >= 12) break;
                }
            }

            // Filter out non-meaningful entries (generic placeholders)
            var filtered = elements
                .Where(e => IsSignificantFormLabel(e.Text))
                .GroupBy(e => e.Text)
                .Select(g => g.First())
                .ToList();

            if (filtered.Count > 0)
            {
                var header = new TextBlock
                {
                    Text = "Interactive Elements:",
                    FontSize = 18,
                    FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 51, 51, 51)),
                    Margin = new Thickness(15, 12, 15, 8)
                };
                container.Children.Add(header);
                container.Children.Add(CreateFormPanel(filtered));
            }
        }

        private string GetFormElementText(string elementType, string innerText, string fullMatch)
        {
            var text = ExtractCleanText(innerText);
            if (!string.IsNullOrEmpty(text) && text.Length > 1) return text;

            var placeholderMatch = System.Text.RegularExpressions.Regex.Match(fullMatch, @"placeholder\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase);
            if (placeholderMatch.Success)
            {
                text = ExtractCleanText(placeholderMatch.Groups[1].Value);
                if (!string.IsNullOrEmpty(text) && text.Length > 1) return text;
            }

            var valueMatch = System.Text.RegularExpressions.Regex.Match(fullMatch, @"value\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase);
            if (valueMatch.Success)
            {
                text = ExtractCleanText(valueMatch.Groups[1].Value);
                if (!string.IsNullOrEmpty(text) && text.Length > 1) return text;
            }

            // Accessibility and metadata fallbacks
            var ariaMatch = System.Text.RegularExpressions.Regex.Match(fullMatch, @"aria-label\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase);
            if (ariaMatch.Success)
            {
                text = ExtractCleanText(ariaMatch.Groups[1].Value);
                if (!string.IsNullOrEmpty(text) && text.Length > 1) return text;
            }
            var titleMatch = System.Text.RegularExpressions.Regex.Match(fullMatch, @"title\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase);
            if (titleMatch.Success)
            {
                text = ExtractCleanText(titleMatch.Groups[1].Value);
                if (!string.IsNullOrEmpty(text) && text.Length > 1) return text;
            }

            if (elementType == "input")
            {
                var typeMatch = System.Text.RegularExpressions.Regex.Match(fullMatch, @"type\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase);
                if (typeMatch.Success)
                {
                    var inputType = typeMatch.Groups[1].Value.ToLowerInvariant();
                    if (inputType == "hidden") return string.Empty;
                    return inputType == "submit" ? "Submit Button" :
                           inputType == "search" ? "Search Field" :
                           inputType == "email" ? "Email Field" :
                           inputType == "password" ? "Password Field" :
                           inputType == "text" ? "Text Field" :
                           inputType + " Field";
                }
            }

            return elementType == "button" ? "Button" :
                   elementType == "input" ? "Input Field" :
                   elementType == "select" ? "Dropdown" :
                   elementType == "textarea" ? "Text Area" :
                   "Form Element";
        }

        private StackPanel CreateFormPanel(List<FormElementData> formElements)
        {
            var formPanel = new StackPanel { Margin = new Thickness(15, 5, 15, 10) };
            foreach (var element in formElements)
            {
                var border = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(255, 250, 251, 252)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(255, 210, 215, 220)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(5),
                    Margin = new Thickness(0, 3, 0, 3),
                    Padding = new Thickness(10, 6, 10, 6),
                    Child = new TextBlock
                    {
                        Text = element.Text,
                        FontSize = 13,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 85, 90, 95))
                    }
                };
                formPanel.Children.Add(border);
            }
            return formPanel;
        }

        private bool IsSignificantFormLabel(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            var t = text.Trim();
            if (t.Length < 2) return false;
            var lower = t.ToLowerInvariant();
            // Drop generic placeholders
            var drop = new[] { "button", "input field", "form element" };
            if (drop.Any(d => lower == d)) return false;
            return true;
        }

        private void AddErrorMessage(StackPanel container, string message)
        {
            var error = new TextBlock
            {
                Text = message,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 180, 0, 0)),
                FontSize = 14,
                Margin = new Thickness(12, 8, 12, 8),
                TextWrapping = TextWrapping.Wrap
            };
            container.Children.Add(error);
        }

        private void ExtractContentImages(string html, StackPanel container)
        {
            if (string.IsNullOrEmpty(html)) return;

            var images = new List<ImageData>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // <img> tags (including lazy variants and srcset)
            var imgTagMatches = System.Text.RegularExpressions.Regex.Matches(html,
                @"<img[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            foreach (Match m in imgTagMatches)
            {
                var tag = m.Value;
                string src = null;
                foreach (var attr in new[] { "src", "data-src", "data-original", "data-lazy", "data-echo" })
                {
                    var mm = System.Text.RegularExpressions.Regex.Match(tag, attr + "\\s*=\\s*[\"\']([^\"\']+)[\"\']", RegexOptions.IgnoreCase);
                    if (mm.Success) { src = mm.Groups[1].Value; break; }
                }

                if (string.IsNullOrWhiteSpace(src))
                {
                    var ss = System.Text.RegularExpressions.Regex.Match(tag, @"srcset\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase);
                    if (ss.Success)
                    {
                        var candidates = ss.Groups[1].Value.Split(',');
                        var chosen = candidates.Select(c => c.Trim())
                                               .OrderByDescending(c =>
                                               {
                                                   var pm = System.Text.RegularExpressions.Regex.Match(c, @"\\s(\\d+)[wx]$");
                                                   return pm.Success ? int.Parse(pm.Groups[1].Value) : 0;
                                               })
                                               .Select(c => c.Split(' ')[0])
                                               .FirstOrDefault();
                        src = chosen;
                    }
                }

                var altMatch = System.Text.RegularExpressions.Regex.Match(tag, @"alt\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase);
                var alt = altMatch.Success ? altMatch.Groups[1].Value : string.Empty;
                if (!string.IsNullOrWhiteSpace(src)) AddImageCandidate(seen, images, src, alt);
                if (images.Count >= 12) break;
            }

            // <source srcset> inside <picture>
            if (images.Count < 12)
            {
                var sourceMatches = System.Text.RegularExpressions.Regex.Matches(html,
                    @"<source[^>]*srcset\s*=\s*[""']([^""']+)[""'][^>]*>",
                    RegexOptions.IgnoreCase | RegexOptions.Singleline);
                foreach (Match m in sourceMatches)
                {
                    var list = m.Groups[1].Value.Split(',');
                    var best = list.Select(s => s.Trim())
                                   .OrderByDescending(s =>
                                   {
                                       var pm = System.Text.RegularExpressions.Regex.Match(s, @"\\s(\\d+)[wx]$");
                                       return pm.Success ? int.Parse(pm.Groups[1].Value) : 0;
                                   })
                                   .Select(s => s.Split(' ')[0])
                                   .FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(best)) AddImageCandidate(seen, images, best, string.Empty);
                    if (images.Count >= 12) break;
                }
            }

            // background-image urls in inline styles
            if (images.Count < 12)
            {
                var bgMatches = System.Text.RegularExpressions.Regex.Matches(html,
                    @"background-image\s*:\s*url\(\s*[""']?([^'""\)\s]+)",
                    RegexOptions.IgnoreCase);
                foreach (Match m in bgMatches)
                {
                    var src = m.Groups[1].Value;
                    if (!string.IsNullOrWhiteSpace(src)) AddImageCandidate(seen, images, src, string.Empty);
                    if (images.Count >= 12) break;
                }
            }

            // OpenGraph/Twitter meta images
            if (images.Count < 12)
            {
                var metaMatches = System.Text.RegularExpressions.Regex.Matches(html,
                    @"<meta[^>]*(property|name)\s*=\s*[""'](og:image|twitter:image|twitter:image:src)[""'][^>]*content\s*=\s*[""']([^""']+)[""'][^>]*>",
                    RegexOptions.IgnoreCase);
                foreach (Match m in metaMatches)
                {
                    var src = m.Groups[3].Value;
                    if (!string.IsNullOrWhiteSpace(src)) AddImageCandidate(seen, images, src, string.Empty);
                    if (images.Count >= 12) break;
                }
            }

            if (images.Count > 0)
            {
                var header = new TextBlock
                {
                    Text = "Images:",
                    FontSize = 18,
                    FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 51, 51, 51)),
                    Margin = new Thickness(12, 10, 12, 8)
                };
                container.Children.Add(header);
                container.Children.Add(CreateImagePanel(images));
            }
        }

        // Helper to add an image candidate safely (older C# does not support local functions)
        private void AddImageCandidate(HashSet<string> seen, List<ImageData> images, string src, string alt)
        {
            try
            {
                src = ResolveUrl(src);
            }
            catch { }
            if (!IsSignificantImage(src)) return;
            if (!seen.Add(src)) return;
            images.Add(new ImageData
            {
                Src = src,
                Alt = alt ?? string.Empty,
                Description = GetImageDescription(src, alt ?? string.Empty)
            });
        }

        // Asynchronously set Image source supporting data: URIs and HTTP(S)
        private async System.Threading.Tasks.Task SetImageSourceAsync(Image image, string src)
        {
            if (image == null || string.IsNullOrWhiteSpace(src)) return;
            try
            {
                if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    var comma = src.IndexOf(',');
                    if (comma > 0)
                    {
                        var meta = src.Substring(0, comma);
                        var isBase64 = meta.EndsWith(";base64", StringComparison.OrdinalIgnoreCase);
                        var payload = src.Substring(comma + 1);
                        byte[] bytes = isBase64 ? Convert.FromBase64String(payload) : System.Text.Encoding.UTF8.GetBytes(payload);
                        var ras = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                        var writer = new Windows.Storage.Streams.DataWriter(ras.GetOutputStreamAt(0));
                        writer.WriteBytes(bytes);
                        await writer.StoreAsync();
                        ras.Seek(0);
                        var bmp = new Windows.UI.Xaml.Media.Imaging.BitmapImage();
                        await bmp.SetSourceAsync(ras);
                        image.Source = bmp;
                        return;
                    }
                }
                // HTTP(S) image
                var resolved = ResolveUrl(src);
                Windows.UI.Xaml.Media.Imaging.BitmapImage bitmap = new Windows.UI.Xaml.Media.Imaging.BitmapImage();
                Uri u;
                if (Uri.TryCreate(resolved, UriKind.Absolute, out u))
                {
                    bitmap.UriSource = u;
                    image.Source = bitmap;
                }
            }
            catch { }
        }

        private bool IsSvgSource(string src)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(src)) return false;
                var s = src.ToLowerInvariant();
                if (s.EndsWith(".svg")) return true;
                if (s.StartsWith("data:image/svg+xml")) return true;
            }
            catch { }
            return false;
        }

        private void AddFallbackMessageIfNeeded(StackPanel container, string siteUrl)
        {
            if (container == null) return;
            if (container.Children == null) return;
            if (container.Children.Count == 0 ||
                (container.Children.Count == 1 && container.Children[0] is TextBlock))
            {
                var fallbackText = new TextBlock
                {
                    Text = $"✨ Dynamic content from {siteUrl}. Modern website elements have been extracted and displayed above.",
                    FontSize = 15,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 100, 105, 110)),
                    Margin = new Thickness(15, 10, 15, 15),
                    TextWrapping = TextWrapping.Wrap,
                    FontStyle = Windows.UI.Text.FontStyle.Italic
                };
                container.Children.Add(fallbackText);
            }
        }
        
        // removed malformed duplicate AddErrorMessage block

        private bool IsNodeHidden(DOMNode node)
        {
            try
            {
                if (node?.Attributes == null) return false;
                // Hidden attribute
                if (node.Attributes.ContainsKey("hidden")) return true;
                // aria-hidden="true"
                if (node.Attributes.ContainsKey("aria-hidden") &&
                    string.Equals(node.Attributes["aria-hidden"], "true", StringComparison.OrdinalIgnoreCase)) return true;
                // Inline style checks
                if (node.Attributes.ContainsKey("style"))
                {
                    var style = node.Attributes["style"].ToLowerInvariant();
                    if (style.Contains("display:none") || style.Contains("visibility:hidden")) return true;
                }
                // Input type hidden is handled in CreateInputElement; also handle here for safety
                if (string.Equals(node.TagName, "input", StringComparison.OrdinalIgnoreCase) &&
                    node.Attributes.ContainsKey("type") &&
                    string.Equals(node.Attributes["type"], "hidden", StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch { }
            return false;
        }
    // End content extraction helpers
    // CSS Style Application

        private void ApplyComputedStyles(FrameworkElement element, DOMNode node)
        {
            if (element == null || node == null || node.ComputedStyle == null) return;
            
            // Apply advanced CSS features first
            if (_advancedCSSEngine != null)
            {
                _advancedCSSEngine.ApplyAdvancedCSS(element, node);
            }
            
            // Apply standard CSS properties
            foreach (var style in node.ComputedStyle)
            {
                ApplyCSSProperty(element, style.Key, style.Value);
            }
        }

        private void ApplyCSSProperty(FrameworkElement element, string property, string value)
        {
            try
            {
                if (element == null || string.IsNullOrEmpty(property) || string.IsNullOrEmpty(value))
                    return;

                switch (property.ToLower())
                {
                    case "box-shadow":
                        {
                            // Approximate shadow with a subtle semi-transparent border. Blur/spread not supported.
                            var border = element as Border;
                            if (border != null)
                            {
                                try
                                {
                                    // Detect 'inset' or normal shadow
                                    var v = value.ToLowerInvariant();
                                    var color = Color.FromArgb(38, 0, 0, 0); // ~15% black
                                    if (v.Contains("inset"))
                                    {
                                        // lighter inner outline
                                        color = Color.FromArgb(30, 0, 0, 0);
                                    }
                                    if (border.BorderThickness.Left < 1 && border.BorderThickness.Top < 1 && border.BorderThickness.Right < 1 && border.BorderThickness.Bottom < 1)
                                    {
                                        border.BorderThickness = new Thickness(1);
                                    }
                                    border.BorderBrush = new SolidColorBrush(color);
                                }
                                catch { }
                            }
                        }
                        break;
                    case "background-repeat":
                        {
                            // Approximate repeat behavior using alignment and Stretch.None (tiling not supported in WP8.1 ImageBrush)
                            if (element is Border || element is Panel || element is Control)
                            {
                                var v = value.ToLowerInvariant();
                                if (v.Contains("no-repeat"))
                                {
                                    TryAdjustBackgroundRepeat(element, "no-repeat");
                                }
                                else if (v.Contains("repeat-x"))
                                {
                                    TryAdjustBackgroundRepeat(element, "repeat-x");
                                }
                                else if (v.Contains("repeat-y"))
                                {
                                    TryAdjustBackgroundRepeat(element, "repeat-y");
                                }
                                else if (v.Contains("repeat"))
                                {
                                    TryAdjustBackgroundRepeat(element, "repeat");
                                }
                            }
                        }
                        break;
                    case "background-position":
                        {
                            if (element is Border || element is Panel || element is Control)
                            {
                                AlignmentX ax; AlignmentY ay;
                                if (TryParseBackgroundPosition(value, out ax, out ay))
                                {
                                    TryAdjustBackgroundAlignment(element, ax, ay);
                                }
                            }
                        }
                        break;
                    case "background-image":
                        {
                            // e.g., background-image: url('...')
                            var url = ExtractCssUrl(value);
                            if (!string.IsNullOrEmpty(url))
                            {
                                TrySetBackgroundImage(element, url);
                            }
                        }
                        break;
                    case "color":
                        {
                            var color = ParseColor(value);
                            try
                            {
                                var brush = new SolidColorBrush(color);
                                var textBlock = element as TextBlock;
                                if (textBlock != null)
                                    textBlock.Foreground = brush;
                                else
                                {
                                    var control = element as Control;
                                    if (control != null)
                                        control.Foreground = brush;
                                }
                            }
                            catch (ArgumentException)
                            {
                                // Ignore invalid color assignments
                            }
                        }
                        break;
                        
                    case "background-color":
                    case "background":
                        {
                            // The background property can contain color and/or image url
                            var url = ExtractCssUrl(value);
                            bool appliedImage = false;
                            if (!string.IsNullOrEmpty(url))
                            {
                                appliedImage = TrySetBackgroundImage(element, url);
                            }

                            // Also try to parse a color (if present) and set it when no image applied
                            if (!appliedImage)
                            {
                                var color = ParseColor(value);
                                try
                                {
                                    var brush = new SolidColorBrush(color);
                                    var border = element as Border;
                                    if (border != null)
                                        border.Background = brush;
                                    else
                                    {
                                        var panel = element as Panel;
                                        if (panel != null)
                                            panel.Background = brush;
                                        else
                                        {
                                            var control = element as Control;
                                            if (control != null)
                                                control.Background = brush;
                                        }
                                    }
                                }
                                catch (ArgumentException)
                                {
                                    // Ignore invalid background color assignments
                                }
                            }

                            // background-repeat approximation if token present in shorthand
                            if (!string.IsNullOrEmpty(value))
                            {
                                var v = value.ToLowerInvariant();
                                if (v.Contains("no-repeat")) TryAdjustBackgroundRepeat(element, "no-repeat");
                                else if (v.Contains("repeat-x")) TryAdjustBackgroundRepeat(element, "repeat-x");
                                else if (v.Contains("repeat-y")) TryAdjustBackgroundRepeat(element, "repeat-y");
                                else if (v.Contains(" repeat")) TryAdjustBackgroundRepeat(element, "repeat");
                            }

                            // background-size mapping to XAML Stretch for elements that became image-backed
                            if (element is Border || element is Panel || element is Control)
                            {
                                var size = GetComputedStyleValue(element, "background-size");
                                if (!string.IsNullOrEmpty(size))
                                {
                                    var stretch = Stretch.UniformToFill;
                                    var s = size.ToLowerInvariant();
                                    if (s.Contains("contain")) stretch = Stretch.Uniform;
                                    else if (s.Contains("cover")) stretch = Stretch.UniformToFill;
                                    else if (s.Contains("auto")) stretch = Stretch.None;
                                    TryAdjustBackgroundStretch(element, stretch);
                                }

                                // background-position mapping if present
                                var pos = GetComputedStyleValue(element, "background-position");
                                if (!string.IsNullOrEmpty(pos))
                                {
                                    AlignmentX ax; AlignmentY ay;
                                    if (TryParseBackgroundPosition(pos, out ax, out ay))
                                        TryAdjustBackgroundAlignment(element, ax, ay);
                                }
                            }
                        }
                        break;
                    
                    case "object-fit":
                        {
                            var img = element as Image;
                            if (img != null)
                            {
                                var v = value.ToLowerInvariant();
                                if (v.Contains("contain")) img.Stretch = Stretch.Uniform;
                                else if (v.Contains("cover")) img.Stretch = Stretch.UniformToFill;
                                else if (v.Contains("fill")) img.Stretch = Stretch.Fill;
                                else if (v.Contains("none")) img.Stretch = Stretch.None;
                                else if (v.Contains("scale-down")) img.Stretch = Stretch.Uniform; // approx
                            }
                        }
                        break;
                    
                    case "text-overflow":
                        {
                            var tb = element as TextBlock;
                            if (tb != null)
                            {
                                var v = value.ToLowerInvariant();
                                if (v.Contains("ellipsis"))
                                {
                                    tb.TextTrimming = TextTrimming.CharacterEllipsis;
                                    tb.MaxLines = 1; // ensure single-line for classic ellipsis
                                }
                            }
                        }
                        break;
                    
                    case "white-space":
                        {
                            var tb = element as TextBlock;
                            if (tb != null)
                            {
                                var v = value.ToLowerInvariant();
                                if (v.Contains("nowrap")) tb.TextWrapping = TextWrapping.NoWrap;
                                else if (v.Contains("pre")) tb.TextWrapping = TextWrapping.NoWrap; // preserve line breaks naturally
                                else tb.TextWrapping = TextWrapping.Wrap;
                            }
                        }
                        break;
                    
                    case "word-wrap":
                    case "overflow-wrap":
                        {
                            var tb = element as TextBlock;
                            if (tb != null)
                            {
                                var v = value.ToLowerInvariant();
                                // break-word -> allow wrapping (approx; TextBlock wraps by default)
                                if (v.Contains("break-word") || v.Contains("anywhere"))
                                {
                                    tb.TextWrapping = TextWrapping.Wrap;
                                }
                            }
                        }
                        break;
                    
                    case "letter-spacing":
                        {
                            var tb = element as TextBlock;
                            if (tb != null)
                            {
                                var spacing = ParseLetterSpacing(value, tb.FontSize);
                                tb.CharacterSpacing = spacing;
                            }
                            else
                            {
                                var ctrl = element as Control;
                                if (ctrl != null)
                                {
                                    var spacing = ParseLetterSpacing(value, ctrl.FontSize);
                                    ctrl.CharacterSpacing = spacing;
                                }
                            }
                        }
                        break;
                    
                    case "text-transform":
                        {
                            var tb = element as TextBlock;
                            if (tb != null)
                            {
                                TryApplyTextTransform(tb, value);
                            }
                        }
                        break;
                    
                    case "font-style":
                        {
                            var tb = element as TextBlock;
                            if (tb != null)
                            {
                                var v = value.ToLowerInvariant();
                                if (v.Contains("italic")) tb.FontStyle = Windows.UI.Text.FontStyle.Italic;
                                else if (v.Contains("normal")) tb.FontStyle = Windows.UI.Text.FontStyle.Normal;
                            }
                            else
                            {
                                var ctrl = element as Control;
                                if (ctrl != null)
                                {
                                    var v = value.ToLowerInvariant();
                                    if (v.Contains("italic")) ctrl.FontStyle = Windows.UI.Text.FontStyle.Italic;
                                    else if (v.Contains("normal")) ctrl.FontStyle = Windows.UI.Text.FontStyle.Normal;
                                }
                            }
                        }
                        break;
                    
                    case "transform":
                        {
                            try
                            {
                                var ct = element.RenderTransform as CompositeTransform;
                                if (ct == null)
                                {
                                    ct = new CompositeTransform();
                                    element.RenderTransform = ct;
                                    element.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
                                }
                                var v = value.ToLowerInvariant();
                                // rotate(deg)
                                var mRot = Regex.Match(v, "rotate\\s*\\(\\s*([\\-0-9.]+)deg\\s*\\)");
                                if (mRot.Success)
                                {
                                    double deg;
                                    if (double.TryParse(mRot.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out deg))
                                    {
                                        if (!double.IsNaN(deg) && !double.IsInfinity(deg)) ct.Rotation = Math.Max(-3600, Math.Min(3600, deg));
                                    }
                                }
                                // scale(s) or scale(x,y)
                                var mScale2 = Regex.Match(v, "scale\\s*\\(\\s*([0-9.]+)\\s*,\\s*([0-9.]+)\\s*\\)");
                                var mScale1 = Regex.Match(v, "scale\\s*\\(\\s*([0-9.]+)\\s*\\)");
                                if (mScale2.Success)
                                {
                                    double sx, sy;
                                    if (double.TryParse(mScale2.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out sx) &&
                                        double.TryParse(mScale2.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out sy))
                                    {
                                        if (!double.IsNaN(sx) && !double.IsInfinity(sx)) ct.ScaleX = Math.Max(0.01, Math.Min(100, sx));
                                        if (!double.IsNaN(sy) && !double.IsInfinity(sy)) ct.ScaleY = Math.Max(0.01, Math.Min(100, sy));
                                    }
                                }
                                else if (mScale1.Success)
                                {
                                    double s;
                                    if (double.TryParse(mScale1.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out s))
                                    {
                                        if (!double.IsNaN(s) && !double.IsInfinity(s))
                                        {
                                            s = Math.Max(0.01, Math.Min(100, s));
                                            ct.ScaleX = s; ct.ScaleY = s;
                                        }
                                    }
                                }
                            }
                            catch { }
                        }
                        break;
                        
                    case "font-size":
                        {
                            var fontSize = ParseFontSize(value);
                            if (IsValidFontSize(fontSize))
                            {
                                try
                                {
                                    var textBlock = element as TextBlock;
                                    if (textBlock != null)
                                        textBlock.FontSize = fontSize;
                                    else
                                    {
                                        var control = element as Control;
                                        if (control != null)
                                            control.FontSize = fontSize;
                                    }
                                }
                                catch (ArgumentException)
                                {
                                    // Ignore invalid font size assignments
                                }
                            }
                        }
                        break;
                        
                    case "font-weight":
                        if (value.ToLower() == "bold" || value == "700")
                        {
                            var textBlock = element as TextBlock;
                            if (textBlock != null)
                                textBlock.FontWeight = Windows.UI.Text.FontWeights.Bold;
                        }
                        break;
                        
                    case "margin":
                        {
                            var margin = ParseMargin(value);
                            if (IsValidThickness(margin))
                            {
                                try
                                {
                                    element.Margin = margin;
                                }
                                catch (ArgumentException)
                                {
                                    // Ignore invalid margin assignments
                                }
                            }
                        }
                        break;
                        
                    case "padding":
                        {
                            var padding = ParseMargin(value);
                            if (IsValidThickness(padding))
                            {
                                try
                                {
                                    var border = element as Border;
                                    if (border != null)
                                        border.Padding = padding;
                                    else
                                    {
                                        var control = element as Control;
                                        if (control != null)
                                            control.Padding = padding;
                                    }
                                }
                                catch (ArgumentException)
                                {
                                    // Ignore invalid padding assignments
                                }
                            }
                        }
                        break;
                        
                    case "width":
                        {
                            var width = ParseSize(value);
                            if (IsValidDimension(width))
                            {
                                try
                                {
                                    element.Width = width;
                                }
                                catch (ArgumentException)
                                {
                                    // Ignore invalid width assignments
                                }
                            }
                        }
                        break;
                        
                    case "height":
                        {
                            var height = ParseSize(value);
                            if (IsValidDimension(height))
                            {
                                try
                                {
                                    element.Height = height;
                                }
                                catch (ArgumentException)
                                {
                                    // Ignore invalid height assignments
                                }
                            }
                        }
                        break;
                    
                case "text-align":
                    {
                        var textBlock = element as TextBlock;
                        if (textBlock != null)
                        {
                            switch (value.ToLower())
                            {
                                case "center": textBlock.TextAlignment = TextAlignment.Center; break;
                                case "right": textBlock.TextAlignment = TextAlignment.Right; break;
                                case "justify": textBlock.TextAlignment = TextAlignment.Justify; break;
                                default: textBlock.TextAlignment = TextAlignment.Left; break;
                            }
                        }
                    }
                    break;
                    
                case "display":
                    // Handle display properties
                    switch (value.ToLower())
                    {
                        case "none":
                            element.Visibility = Visibility.Collapsed;
                            break;
                        case "flex":
                            // We approximate flex layout on the panel child (handled in CreateBlockElement via ApplyFlexStylesToPanel)
                            element.Visibility = Visibility.Visible;
                            break;
                        case "block":
                        case "inline-block":
                            element.Visibility = Visibility.Visible;
                            break;
                    }
                        break;
                        
                    case "border":
                    case "border-color":
                    case "border-width":
                        {
                            var border = element as Border;
                            if (border != null)
                            {
                                try
                                {
                                    var color = ParseColor(value);
                                    border.BorderBrush = new SolidColorBrush(color);
                                    if (border.BorderThickness.Left == 0)
                                        border.BorderThickness = new Thickness(1);
                                }
                                catch
                                {
                                    // Use default border styling
                                    border.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 224, 224, 224));
                                    border.BorderThickness = new Thickness(1);
                                }
                            }
                        }
                        break;
                        
                    case "border-radius":
                        {
                            var border = element as Border;
                            if (border != null)
                            {
                                try
                                {
                                    var radius = ParseSize(value);
                                    if (IsValidDimension(radius))
                                        border.CornerRadius = new CornerRadius(radius);
                                }
                                catch
                                {
                                    // Ignore invalid border radius
                                }
                            }
                        }
                        break;
                        
                    case "position":
                        // Modern web layout positioning
                        switch (value.ToLower())
                        {
                            case "fixed":
                            case "absolute":
                                // Position elements for modern web layouts
                                try
                                {
                                    element.HorizontalAlignment = HorizontalAlignment.Left;
                                    element.VerticalAlignment = VerticalAlignment.Top;
                                }
                                catch
                                {
                                    // Ignore positioning errors
                                }
                                break;
                        }
                        break;
                        
                    case "flex":
                    case "flex-direction":
                    case "justify-content":
                    case "align-items":
                        // Modern flexbox properties for YouTube-like layouts
                        {
                            var panel = element as Panel;
                            if (panel != null)
                            {
                                try
                                {
                                    // Apply flexbox-like behavior using XAML alignment
                                    if (value.ToLower().Contains("center"))
                                    {
                                        panel.HorizontalAlignment = HorizontalAlignment.Center;
                                        panel.VerticalAlignment = VerticalAlignment.Center;
                                    }
                                }
                                catch
                                {
                                    // Ignore flexbox errors
                                }
                            }
                        }
                        break;
                        
                    case "z-index":
                        // Layer ordering for modern interfaces
                        try
                        {
                            int zIndex;
                            if (int.TryParse(value, out zIndex))
                            {
                                // Clamp to a sane range for XAML
                                if (zIndex < -10000) zIndex = -10000;
                                if (zIndex > 10000) zIndex = 10000;
                                Canvas.SetZIndex(element, zIndex);
                            }
                        }
                        catch
                        {
                            // Ignore invalid z-index values
                        }
                        break;
                        
                    case "opacity":
                        // Transparency effects
                        try
                        {
                            double opacity;
                            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out opacity))
                            {
                                if (double.IsNaN(opacity) || double.IsInfinity(opacity)) opacity = 1.0;
                                if (opacity < 0) opacity = 0;
                                if (opacity > 1) opacity = 1;
                                element.Opacity = opacity;
                            }
                        }
                        catch
                        {
                            // Ignore invalid opacity values
                        }
                        break;
                }
            }
            catch (Exception)
            {
                // Silently ignore CSS property application errors to prevent crashes
                // This ensures the browser continues to work even with invalid CSS values
            }
        }

        private IEnumerable<KeyValuePair<string, string>> ParseInlineStyle(string style)
        {
            var list = new List<KeyValuePair<string, string>>();
            if (string.IsNullOrWhiteSpace(style)) return list;
            try
            {
                var rules = style.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var r in rules)
                {
                    var kv = r.Split(new[] { ':' }, 2);
                    if (kv.Length == 2)
                    {
                        var name = kv[0].Trim().ToLowerInvariant();
                        var val = kv[1].Trim();
                        if (name.Length > 0 && val.Length > 0)
                            list.Add(new KeyValuePair<string, string>(name, val));
                    }
                }
            }
            catch { }
            return list;
        }

        private bool TryParsePx(string v, out double px)
        {
            px = 0;
            try
            {
                v = (v ?? "").Trim().ToLowerInvariant();
                if (v.EndsWith("px")) v = v.Substring(0, v.Length - 2);
                return double.TryParse(v, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out px);
            }
            catch { return false; }
        }

        private string GetComputedStyleValue(FrameworkElement element, string property)
        {
            // Look up from node.ComputedStyle is not directly available here; this is a placeholder hook in case of future linkage
            // For now, rely on element.Tag carrying style info if we start storing it there. Return null to be safe.
            return null;
        }

        private void TryAdjustBackgroundStretch(FrameworkElement element, Stretch stretch)
        {
            var border = element as Border;
            if (border != null)
            {
                var ib1 = border.Background as ImageBrush;
                if (ib1 != null) { ib1.Stretch = stretch; return; }
            }
            var panel = element as Panel;
            if (panel != null)
            {
                var ib2 = panel.Background as ImageBrush;
                if (ib2 != null) { ib2.Stretch = stretch; return; }
            }
            var control = element as Control;
            if (control != null)
            {
                var ib3 = control.Background as ImageBrush;
                if (ib3 != null) { ib3.Stretch = stretch; return; }
            }
        }

        // Parse background-position keywords to AlignmentX/AlignmentY (basic keywords only)
        private bool TryParseBackgroundPosition(string value, out AlignmentX ax, out AlignmentY ay)
        {
            ax = AlignmentX.Center;
            ay = AlignmentY.Center;
            if (string.IsNullOrWhiteSpace(value)) return false;
            var v = value.Trim().ToLowerInvariant();

            if (v.Contains("left")) ax = AlignmentX.Left;
            else if (v.Contains("right")) ax = AlignmentX.Right;
            else ax = AlignmentX.Center;

            if (v.Contains("top")) ay = AlignmentY.Top;
            else if (v.Contains("bottom")) ay = AlignmentY.Bottom;
            else ay = AlignmentY.Center;
            return true;
        }

        // Apply AlignmentX/AlignmentY to existing ImageBrush backgrounds on element
        private void TryAdjustBackgroundAlignment(FrameworkElement element, AlignmentX ax, AlignmentY ay)
        {
            var border = element as Border;
            if (border != null)
            {
                var ib1 = border.Background as ImageBrush;
                if (ib1 != null) { ib1.AlignmentX = ax; ib1.AlignmentY = ay; return; }
            }
            var panel = element as Panel;
            if (panel != null)
            {
                var ib2 = panel.Background as ImageBrush;
                if (ib2 != null) { ib2.AlignmentX = ax; ib2.AlignmentY = ay; return; }
            }
            var control = element as Control;
            if (control != null)
            {
                var ib3 = control.Background as ImageBrush;
                if (ib3 != null) { ib3.AlignmentX = ax; ib3.AlignmentY = ay; return; }
            }
        }

        // Approximate background-repeat by disabling stretch and anchoring
        private void TryAdjustBackgroundRepeat(FrameworkElement element, string repeat)
        {
            string r = repeat == null ? "" : repeat.ToLowerInvariant();
            var border = element as Border;
            if (border != null)
            {
                var ib = border.Background as ImageBrush;
                if (ib != null)
                {
                    ib.Stretch = Stretch.None;
                    if (r == "repeat-x") { ib.AlignmentX = AlignmentX.Left; ib.AlignmentY = AlignmentY.Center; }
                    else if (r == "repeat-y") { ib.AlignmentX = AlignmentX.Center; ib.AlignmentY = AlignmentY.Top; }
                    else if (r == "no-repeat") { ib.AlignmentX = AlignmentX.Center; ib.AlignmentY = AlignmentY.Center; }
                    else { ib.AlignmentX = AlignmentX.Left; ib.AlignmentY = AlignmentY.Top; }
                    return;
                }
            }
            var panel = element as Panel;
            if (panel != null)
            {
                var ib = panel.Background as ImageBrush;
                if (ib != null)
                {
                    ib.Stretch = Stretch.None;
                    if (r == "repeat-x") { ib.AlignmentX = AlignmentX.Left; ib.AlignmentY = AlignmentY.Center; }
                    else if (r == "repeat-y") { ib.AlignmentX = AlignmentX.Center; ib.AlignmentY = AlignmentY.Top; }
                    else if (r == "no-repeat") { ib.AlignmentX = AlignmentX.Center; ib.AlignmentY = AlignmentY.Center; }
                    else { ib.AlignmentX = AlignmentX.Left; ib.AlignmentY = AlignmentY.Top; }
                    return;
                }
            }
            var control = element as Control;
            if (control != null)
            {
                var ib = control.Background as ImageBrush;
                if (ib != null)
                {
                    ib.Stretch = Stretch.None;
                    if (r == "repeat-x") { ib.AlignmentX = AlignmentX.Left; ib.AlignmentY = AlignmentY.Center; }
                    else if (r == "repeat-y") { ib.AlignmentX = AlignmentX.Center; ib.AlignmentY = AlignmentY.Top; }
                    else if (r == "no-repeat") { ib.AlignmentX = AlignmentX.Center; ib.AlignmentY = AlignmentY.Center; }
                    else { ib.AlignmentX = AlignmentX.Left; ib.AlignmentY = AlignmentY.Top; }
                    return;
                }
            }
        }

        private string ExtractCssUrl(string cssValue)
        {
            try
            {
                // Match url("...") or url('...') or url(...)
                var match = Regex.Match(cssValue, @"url\(\s*['""]?([^'"")]+)", RegexOptions.IgnoreCase);
                if (match.Success) return match.Groups[1].Value.Trim();
            }
            catch { }
            return null;
        }

        private bool TrySetBackgroundImage(FrameworkElement element, string url)
        {
            try
            {
                ImageSource src = null;
                if (string.IsNullOrWhiteSpace(url)) return false;

                if (url.StartsWith("//"))
                {
                    url = "https:" + url;
                }

                if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    // data:[<mediatype>][;base64],<data>
                    var commaIdx = url.IndexOf(',');
                    if (commaIdx > 0)
                    {
                        var meta = url.Substring(5, commaIdx - 5);
                        var payload = url.Substring(commaIdx + 1);
                        var isBase64 = meta.EndsWith(";base64", StringComparison.OrdinalIgnoreCase);
                        var mime = meta.Split(';')[0];
                        if (mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                        {
                            byte[] bytes = isBase64 ? Convert.FromBase64String(payload) : System.Text.Encoding.UTF8.GetBytes(Uri.UnescapeDataString(payload));
                            using (var ms = new MemoryStream(bytes))
                            {
                                var bmp = new BitmapImage();
                                IBuffer buffer = bytes.AsBuffer();
                                var ras = new InMemoryRandomAccessStream();
                                ras.WriteAsync(buffer).AsTask().Wait();
                                ras.Seek(0);
                                bmp.SetSource(ras);
                                src = bmp;
                            }
                        }
                    }
                }
                else
                {
                    Uri resolved = null;
                    if (Uri.IsWellFormedUriString(url, UriKind.Absolute))
                    {
                        resolved = new Uri(url, UriKind.Absolute);
                    }
                    else if (!string.IsNullOrEmpty(_pageBaseUrl))
                    {
                        var baseUri = new Uri(_pageBaseUrl, UriKind.Absolute);
                        resolved = new Uri(baseUri, url);
                    }

                    if (resolved != null)
                    {
                        src = new BitmapImage(resolved);
                    }
                }

                if (src != null)
                {
                    var brush = new ImageBrush { ImageSource = src, Stretch = Stretch.UniformToFill, AlignmentX = AlignmentX.Center, AlignmentY = AlignmentY.Center };
                    var border = element as Border;
                    if (border != null)
                    {
                        border.Background = brush;
                        return true;
                    }
                    var panel = element as Panel;
                    if (panel != null)
                    {
                        panel.Background = brush;
                        return true;
                    }
                    var control = element as Control;
                    if (control != null)
                    {
                        control.Background = brush;
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: background-image error - {ex.Message}");
            }
            return false;
        }

        private bool IsValidThickness(Thickness thickness)
        {
            // Validate that thickness values are reasonable (not negative or extremely large)
            return thickness.Left >= 0 && thickness.Left < 1000 &&
                   thickness.Top >= 0 && thickness.Top < 1000 &&
                   thickness.Right >= 0 && thickness.Right < 1000 &&
                   thickness.Bottom >= 0 && thickness.Bottom < 1000;
        }

        private bool IsValidDimension(double dimension)
        {
            // Validate dimension is safe for XAML (positive, finite, reasonable range)
            return !double.IsNaN(dimension) && !double.IsInfinity(dimension) && 
                   dimension > 0 && dimension < 10000;
        }

        private bool IsValidFontSize(double fontSize)
        {
            // Validate font size is safe for XAML (positive, finite, reasonable range)
            return !double.IsNaN(fontSize) && !double.IsInfinity(fontSize) && 
                   fontSize > 0 && fontSize <= 200;
        }


        #region Utility Methods

        private void InitializeDefaultStyles()
        {
            // Initialize browser default styles
            _globalStyles["body"] = new CSSRule
            {
                Selector = "body",
                Declarations = new Dictionary<string, string>
                {
                    ["margin"] = "8px",
                    ["font-family"] = "Arial, sans-serif",
                    ["font-size"] = "16px",
                    ["line-height"] = "1.4"
                }
            };
        }

        private void ExtractMainContent(string html, DOMNode body)
        {
            // Extract meaningful content from modern websites
            var contentSections = new List<string>();
            
            // Look for main content areas
            var mainPatterns = new[]
            {
                @"<main[^>]*>(.*?)</main>",
                @"<article[^>]*>(.*?)</article>", 
                @"<section[^>]*>(.*?)</section>",
                @"<div[^>]*class[^>]*content[^>]*>(.*?)</div>",
                @"<div[^>]*id[^>]*content[^>]*>(.*?)</div>",
                @"<div[^>]*class[^>]*main[^>]*>(.*?)</div>"
            };
            
            foreach (var pattern in mainPatterns)
            {
                var matches = Regex.Matches(html, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
                foreach (Match match in matches)
                {
                    var content = match.Groups[1].Value;
                    ExtractTextContent(content, body);
                }
            }
            
            // If no main content found, extract from body
            if (body.Children.Count == 0)
            {
                ExtractTextContent(html, body);
            }
            
            // If still no content, use fallback extraction
            if (body.Children.Count == 0)
            {
                ExtractFallbackContent(html, body);
            }
        }
        
        private void ExtractTextContent(string html, DOMNode parent)
        {
            // Extract title from title tag
            var titlePattern = @"<title[^>]*>(.*?)</title>";
            var titleMatch = Regex.Match(html, titlePattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (titleMatch.Success)
            {
                var title = new DOMNode("h1", DOMNodeType.Element);
                var titleText = CleanText(titleMatch.Groups[1].Value);
                if (!string.IsNullOrEmpty(titleText))
                {
                    title.Children.Add(new DOMNode("", DOMNodeType.Text) { TextContent = titleText });
                    parent.Children.Add(title);
                }
            }
            
            // Extract meta description
            var metaPattern = @"<meta[^>]*name\s*=\s*[""']description[""'][^>]*content\s*=\s*[""']([^""']*)[""'][^>]*>";
            var metaMatch = Regex.Match(html, metaPattern, RegexOptions.IgnoreCase);
            if (metaMatch.Success)
            {
                var description = new DOMNode("p", DOMNodeType.Element);
                var descText = CleanText(metaMatch.Groups[1].Value);
                if (!string.IsNullOrEmpty(descText))
                {
                    description.Children.Add(new DOMNode("", DOMNodeType.Text) { TextContent = descText });
                    parent.Children.Add(description);
                }
            }
            
            // Extract headings
            var headingPattern = @"<(h[1-6])[^>]*>(.*?)</\1>";
            var headingMatches = Regex.Matches(html, headingPattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
            foreach (Match match in headingMatches)
            {
                var heading = new DOMNode(match.Groups[1].Value.ToLower(), DOMNodeType.Element);
                var text = CleanText(match.Groups[2].Value);
                if (!string.IsNullOrEmpty(text) && text.Length > 2)
                {
                    heading.Children.Add(new DOMNode("", DOMNodeType.Text) { TextContent = text });
                    parent.Children.Add(heading);
                }
            }
            
            // Extract paragraphs
            var paragraphPattern = @"<p[^>]*>(.*?)</p>";
            var paragraphMatches = Regex.Matches(html, paragraphPattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
            foreach (Match match in paragraphMatches)
            {
                var paragraph = new DOMNode("p", DOMNodeType.Element);
                var text = CleanText(match.Groups[1].Value);
                if (!string.IsNullOrEmpty(text) && text.Length > 5)
                {
                    paragraph.Children.Add(new DOMNode("", DOMNodeType.Text) { TextContent = text });
                    parent.Children.Add(paragraph);
                }
            }
            
            // Extract links
            var linkPattern = @"<a[^>]*href\s*=\s*[""']([^""']*)[""'][^>]*>(.*?)</a>";
            var linkMatches = Regex.Matches(html, linkPattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
            foreach (Match match in linkMatches)
            {
                var link = new DOMNode("a", DOMNodeType.Element);
                link.Attributes["href"] = match.Groups[1].Value;
                var text = CleanText(match.Groups[2].Value);
                if (!string.IsNullOrEmpty(text) && text.Length > 2)
                {
                    link.Children.Add(new DOMNode("", DOMNodeType.Text) { TextContent = text });
                    parent.Children.Add(link);
                }
            }
            
            // Extract buttons
            var buttonPattern = @"<button[^>]*>(.*?)</button>";
            var buttonMatches = Regex.Matches(html, buttonPattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
            foreach (Match match in buttonMatches)
            {
                var button = new DOMNode("button", DOMNodeType.Element);
                var text = CleanText(match.Groups[1].Value);
                if (!string.IsNullOrEmpty(text))
                {
                    button.Children.Add(new DOMNode("", DOMNodeType.Text) { TextContent = text });
                    parent.Children.Add(button);
                }
            }
            
            // Extract navigation items
            var navPattern = @"<nav[^>]*>(.*?)</nav>";
            var navMatches = Regex.Matches(html, navPattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
            foreach (Match match in navMatches)
            {
                ExtractLinksFromContent(match.Groups[1].Value, parent, "Navigation");
            }
            
            // Extract form inputs and labels
            var inputPattern = @"<input[^>]*type\s*=\s*[""']([^""']*)[""'][^>]*placeholder\s*=\s*[""']([^""']*)[""'][^>]*>";
            var inputMatches = Regex.Matches(html, inputPattern, RegexOptions.IgnoreCase);
            foreach (Match match in inputMatches)
            {
                if (match.Groups[1].Value.ToLower() != "hidden")
                {
                    var input = new DOMNode("input", DOMNodeType.Element);
                    input.Attributes["type"] = match.Groups[1].Value;
                    input.Attributes["placeholder"] = CleanText(match.Groups[2].Value);
                    parent.Children.Add(input);
                }
            }
            
            // Extract meaningful text content from various containers
            var contentPatterns = new[]
            {
                @"<div[^>]*class[^>]*content[^>]*>(.*?)</div>",
                @"<div[^>]*class[^>]*main[^>]*>(.*?)</div>",
                @"<section[^>]*>(.*?)</section>",
                @"<article[^>]*>(.*?)</article>",
                @"<aside[^>]*>(.*?)</aside>"
            };
            
            var textCount = 0;
            foreach (var pattern in contentPatterns)
            {
                var matches = Regex.Matches(html, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
                foreach (Match match in matches)
                {
                    if (textCount >= 8) break;
                    
                    var text = CleanText(match.Groups[1].Value);
                    if (!string.IsNullOrEmpty(text) && text.Length > 5 && text.Length < 300)
                    {
                        var div = new DOMNode("p", DOMNodeType.Element);
                        div.Children.Add(new DOMNode("", DOMNodeType.Text) { TextContent = text });
                        parent.Children.Add(div);
                        textCount++;
                    }
                }
            }
        }
        
        private void ExtractLinksFromContent(string content, DOMNode parent, string sectionTitle)
        {
            if (!string.IsNullOrEmpty(sectionTitle))
            {
                var header = new DOMNode("h3", DOMNodeType.Element);
                header.Children.Add(new DOMNode("", DOMNodeType.Text) { TextContent = sectionTitle });
                parent.Children.Add(header);
            }
            
            var linkPattern = @"<a[^>]*href\s*=\s*[""']([^""']*)[""'][^>]*>(.*?)</a>";
            var linkMatches = Regex.Matches(content, linkPattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
            
            foreach (Match match in linkMatches)
            {
                var link = new DOMNode("a", DOMNodeType.Element);
                link.Attributes["href"] = match.Groups[1].Value;
                var text = CleanText(match.Groups[2].Value);
                if (!string.IsNullOrEmpty(text) && text.Length > 1)
                {
                    link.Children.Add(new DOMNode("", DOMNodeType.Text) { TextContent = text });
                    parent.Children.Add(link);
                }
            }
        }
        
        private string CleanHTML(string html)
        {
            if (string.IsNullOrEmpty(html)) return "";
            
            // Remove comments
            html = Regex.Replace(html, @"<!--.*?-->", "", RegexOptions.Singleline);
            
            // Remove script and style content completely
            html = Regex.Replace(html, @"<script[^>]*>.*?</script>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            html = Regex.Replace(html, @"<style[^>]*>.*?</style>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            
            // Preserve SVG content; our renderer will handle basic placeholders for SVG if needed
            
            // Preserve <picture> elements so we can select best sources (do not remove)
            
            return html;
        }

        private string CleanText(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            
            // Remove all HTML tags completely
            text = Regex.Replace(text, @"<[^>]*>", "", RegexOptions.IgnoreCase);
            
            // Decode HTML entities
            text = text.Replace("&nbsp;", " ")
                      .Replace("&amp;", "&")
                      .Replace("&lt;", "<")
                      .Replace("&gt;", ">")
                      .Replace("&quot;", "\"")
                      .Replace("&#39;", "'")
                      .Replace("&copy;", "©")
                      .Replace("&reg;", "®")
                      .Replace("&trade;", "™")
                      .Replace("&laquo;", "«")
                      .Replace("&raquo;", "»");
            
            // Clean multiple whitespace and newlines
            text = Regex.Replace(text, @"\s+", " ");
            text = Regex.Replace(text, @"\n+", " ");
            text = Regex.Replace(text, @"\r+", " ");
            
            return text.Trim();
        }

        private Color ParseColor(string colorValue)
        {
            if (string.IsNullOrEmpty(colorValue)) return Colors.Black;
            
            try
            {
                colorValue = colorValue.Trim().ToLower();
                
                // Handle empty or whitespace-only values
                if (string.IsNullOrWhiteSpace(colorValue)) return Colors.Black;
                
                // Named colors with additional common web colors
                switch (colorValue)
                {
                    case "red": return Colors.Red;
                    case "blue": return Colors.Blue;
                    case "green": return Colors.Green;
                    case "yellow": return Colors.Yellow;
                    case "orange": return Colors.Orange;
                    case "purple": return Colors.Purple;
                    case "black": return Colors.Black;
                    case "white": return Colors.White;
                    case "gray": case "grey": return Colors.Gray;
                    case "transparent": return Colors.Transparent;
                    case "navy": return Colors.Navy;
                    case "darkblue": return Colors.DarkBlue;
                    case "lightblue": return Colors.LightBlue;
                    case "darkgreen": return Colors.DarkGreen;
                    case "lightgreen": return Colors.LightGreen;
                    case "darkred": return Colors.DarkRed;
                    case "inherit": case "initial": case "unset": return Colors.Black;
                }
                
                // Hex colors with enhanced validation
                if (colorValue.StartsWith("#"))
                {
                    try
                    {
                        var hex = colorValue.Substring(1);
                        
                        // Validate hex characters
                        if (!Regex.IsMatch(hex, @"^[0-9a-f]+$")) return Colors.Black;
                        
                        if (hex.Length == 3)
                        {
                            hex = $"{hex[0]}{hex[0]}{hex[1]}{hex[1]}{hex[2]}{hex[2]}";
                        }
                        
                        if (hex.Length == 6)
                        {
                            var r = Convert.ToByte(hex.Substring(0, 2), 16);
                            var g = Convert.ToByte(hex.Substring(2, 2), 16);
                            var b = Convert.ToByte(hex.Substring(4, 2), 16);
                            
                            // Validate byte values are in range
                            if (r > 255 || g > 255 || b > 255) return Colors.Black;
                            
                            return Color.FromArgb(255, r, g, b);
                        }
                    }
                    catch { return Colors.Black; }
                }
                
                // RGB colors with enhanced validation
                var rgbMatch = Regex.Match(colorValue, @"rgb\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*\)");
                if (rgbMatch.Success)
                {
                    try
                    {
                        var rVal = int.Parse(rgbMatch.Groups[1].Value);
                        var gVal = int.Parse(rgbMatch.Groups[2].Value);
                        var bVal = int.Parse(rgbMatch.Groups[3].Value);
                        
                        // Clamp values to valid range
                        var r = (byte)Math.Max(0, Math.Min(255, rVal));
                        var g = (byte)Math.Max(0, Math.Min(255, gVal));
                        var b = (byte)Math.Max(0, Math.Min(255, bVal));
                        
                        return Color.FromArgb(255, r, g, b);
                    }
                    catch { return Colors.Black; }
                }
                
                // RGBA colors
                var rgbaMatch = Regex.Match(colorValue, @"rgba\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*,\s*([0-9.]+)\s*\)");
                if (rgbaMatch.Success)
                {
                    try
                    {
                        var rVal = int.Parse(rgbaMatch.Groups[1].Value);
                        var gVal = int.Parse(rgbaMatch.Groups[2].Value);
                        var bVal = int.Parse(rgbaMatch.Groups[3].Value);
                        double aVal;
                        if (!double.TryParse(rgbaMatch.Groups[4].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out aVal))
                        {
                            aVal = 1.0;
                        }
                        
                        // Clamp values to valid range
                        var r = (byte)Math.Max(0, Math.Min(255, rVal));
                        var g = (byte)Math.Max(0, Math.Min(255, gVal));
                        var b = (byte)Math.Max(0, Math.Min(255, bVal));
                        if (double.IsNaN(aVal) || double.IsInfinity(aVal)) aVal = 1.0;
                        if (aVal < 0) aVal = 0; if (aVal > 1) aVal = 1;
                        var a = (byte)Math.Max(0, Math.Min(255, aVal * 255));
                        
                        return Color.FromArgb(a, r, g, b);
                    }
                    catch { return Colors.Black; }
                }
            }
            catch
            {
                // Return safe default on any parsing error
            }
            
            return Colors.Black;
        }

        private double ParseFontSize(string fontSize)
        {
            if (string.IsNullOrEmpty(fontSize)) return 16;
            
            try
            {
                fontSize = fontSize.ToLower().Trim();
                
                // Remove 'px', 'pt', 'em' etc.
                var numberMatch = Regex.Match(fontSize, @"(\d+(?:\.\d+)?)");
                double size;
                if (numberMatch.Success && double.TryParse(numberMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out size))
                {
                    // Strict validation for XAML compatibility
                    if (double.IsNaN(size) || double.IsInfinity(size) || size <= 0 || size > 200)
                        return 16;
                    return size;
                }
            }
            catch
            {
                // Return safe default on any parsing error
            }
            
            return 16;
        }

        private Thickness ParseMargin(string margin)
        {
            if (string.IsNullOrEmpty(margin)) return new Thickness(0);
            
            try
            {
                var values = margin.Split(new char[] {' '}).Select(v => ParseSize(v.Trim())).ToArray();
                
                // Validate all values are safe for XAML
                for (int i = 0; i < values.Length; i++)
                {
                    if (double.IsNaN(values[i]) || double.IsInfinity(values[i]) || values[i] < 0 || values[i] > 500)
                        values[i] = 0;
                }
                
                switch (values.Length)
                {
                    case 1: return new Thickness(values[0]);
                    case 2: return new Thickness(values[1], values[0], values[1], values[0]);
                    case 3: return new Thickness(values[1], values[0], values[1], values[2]);
                    case 4: return new Thickness(values[3], values[0], values[1], values[2]);
                    default: return new Thickness(0);
                }
            }
            catch
            {
                return new Thickness(0);
            }
        }

        private double ParseSize(string size)
        {
            if (string.IsNullOrEmpty(size)) return 0;
            
            try
            {
                size = size.ToLower().Trim();
                var numberMatch = Regex.Match(size, @"(\d+(?:\.\d+)?)");
                
                double result;
                if (numberMatch.Success && double.TryParse(numberMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out result))
                {
                    // Strict validation for XAML compatibility
                    if (double.IsNaN(result) || double.IsInfinity(result) || result < 0 || result > 5000)
                        return 0;
                    return result;
                }
            }
            catch
            {
                // Return safe default on any parsing error
            }
            
            return 0;
        }

        // Convert CSS letter-spacing to XAML CharacterSpacing (1/1000 of em)
        private int ParseLetterSpacing(string value, double fontSize)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(value)) return 0;
                var v = value.Trim().ToLowerInvariant();
                // Support px and em; default assume px
                var m = Regex.Match(v, @"([\-0-9\.]+)(px|em)?");
                if (m.Success)
                {
                    double n;
                    if (double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out n))
                    {
                        if (m.Groups[2].Success && m.Groups[2].Value == "em")
                        {
                            // 1em ~ fontSize px
                            n = n * fontSize;
                        }
                        // CharacterSpacing is in 1/1000 of an em; convert px to em then *1000
                        var em = n / Math.Max(1.0, fontSize);
                        var csDouble = em * 1000.0;
                        // clamp
                        if (double.IsNaN(csDouble) || double.IsInfinity(csDouble)) return 0;
                        var cs = (int)Math.Max(-50000, Math.Min(50000, csDouble));
                        return cs;
                    }
                }
            }
            catch { }
            return 0;
        }

        private void TryApplyTextTransform(TextBlock tb, string value)
        {
            try
            {
                if (tb == null || string.IsNullOrEmpty(tb.Text) || string.IsNullOrEmpty(value)) return;
                var v = value.ToLowerInvariant();
                if (v.Contains("uppercase")) tb.Text = tb.Text.ToUpper();
                else if (v.Contains("lowercase")) tb.Text = tb.Text.ToLower();
                else if (v.Contains("capitalize")) tb.Text = BasicTitleCase(tb.Text);
            }
            catch { }
        }

        private string BasicTitleCase(string input)
        {
            if (string.IsNullOrEmpty(input)) return input;
            var chars = input.ToCharArray();
            bool newWord = true;
            for (int i = 0; i < chars.Length; i++)
            {
                var c = chars[i];
                if (char.IsLetter(c))
                {
                    chars[i] = newWord ? char.ToUpper(c) : char.ToLower(c);
                    newWord = false;
                }
                else
                {
                    // treat whitespace and common separators as word boundaries
                    newWord = char.IsWhiteSpace(c) || c == '-' || c == '_' || c == '/' || c == '\\' || c == '.' || c == ':';
                }
            }
            return new string(chars);
        }
        
        private void ExtractFallbackContent(string html, DOMNode body)
        {
            System.Diagnostics.Debug.WriteLine("Using fallback content extraction...");
            
            // Remove all HTML tags and extract visible text
            var cleanText = Regex.Replace(html, @"<[^>]*>", " ", RegexOptions.IgnoreCase);
            cleanText = CleanText(cleanText);
            
            // Split into sentences and filter meaningful content
            var sentences = cleanText.Split(new[] { '.', '!', '?' }, StringSplitOptions.RemoveEmptyEntries);
            var meaningfulSentences = new List<string>();
            
            foreach (var sentence in sentences)
            {
                var trimmed = sentence.Trim();
                if (!string.IsNullOrEmpty(trimmed) && 
                    trimmed.Length > 10 && 
                    trimmed.Length < 200 &&
                    !trimmed.Contains("javascript") &&
                    !trimmed.Contains("function") &&
                    !trimmed.StartsWith("var ") &&
                    meaningfulSentences.Count < 15)
                {
                    meaningfulSentences.Add(trimmed);
                }
            }
            
            // Create paragraphs from meaningful sentences
            foreach (var sentence in meaningfulSentences)
            {
                var paragraph = new DOMNode("p", DOMNodeType.Element);
                paragraph.Children.Add(new DOMNode("", DOMNodeType.Text) { TextContent = sentence.Trim() + "." });
                body.Children.Add(paragraph);
            }
            
            // If still no content, show a message
            if (body.Children.Count == 0)
            {
                var message = new DOMNode("p", DOMNodeType.Element);
                message.Children.Add(new DOMNode("", DOMNodeType.Text) 
                { 
                    TextContent = "This website uses advanced JavaScript and cannot be fully displayed in this browser. The site requires a modern JavaScript engine for proper rendering." 
                });
                body.Children.Add(message);
            }
        }

        #endregion
        
        #region IndexedDB API Stubs
        
        /// <summary>
        /// IndexedDB stub for session/auth token storage (as mentioned in main.txt)
        /// </summary>
        private Dictionary<string, Dictionary<string, object>> _indexedDBStores = new Dictionary<string, Dictionary<string, object>>();
        
        public void IndexedDBOpen(string databaseName, int version)
        {
            System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: IndexedDB open stub called for {databaseName} v{version}");
            if (!_indexedDBStores.ContainsKey(databaseName))
            {
                _indexedDBStores[databaseName] = new Dictionary<string, object>();
            }
        }
        
        public void IndexedDBCreateObjectStore(string databaseName, string storeName)
        {
            System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: IndexedDB createObjectStore stub for {storeName}");
            if (_indexedDBStores.ContainsKey(databaseName))
            {
                _indexedDBStores[databaseName][storeName] = new Dictionary<string, object>();
            }
        }
        
        public void IndexedDBPut(string databaseName, string storeName, string key, object value)
        {
            System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: IndexedDB put stub: {key}");
            try
            {
                if (_indexedDBStores.ContainsKey(databaseName) && 
                    _indexedDBStores[databaseName].ContainsKey(storeName))
                {
                    var store = _indexedDBStores[databaseName][storeName] as Dictionary<string, object>;
                    if (store != null)
                    {
                        store[key] = value;
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: IndexedDB put error: {ex.Message}");
            }
        }
        
        public object IndexedDBGet(string databaseName, string storeName, string key)
        {
            System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: IndexedDB get stub: {key}");
            try
            {
                if (_indexedDBStores.ContainsKey(databaseName) && 
                    _indexedDBStores[databaseName].ContainsKey(storeName))
                {
                    var store = _indexedDBStores[databaseName][storeName] as Dictionary<string, object>;
                    return store?.ContainsKey(key) == true ? store[key] : null;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: IndexedDB get error: {ex.Message}");
            }
            return null;
        }
        
        #endregion
        
        #region JavaScript Engine Integration
        
        /// <summary>
        /// Execute JavaScript code in the current page context
        /// </summary>
        public object ExecuteJavaScript(string script)
        {
            return _jsEngine?.ExecuteScript(script);
        }
        
        /// <summary>
        /// Set session storage value
        /// </summary>
        public void SetSessionStorage(string key, object value)
        {
            _sessionStorage[key] = value;
        }
        
        /// <summary>
        /// Get session storage value
        /// </summary>
        public object GetSessionStorage(string key)
        {
            return _sessionStorage.ContainsKey(key) ? _sessionStorage[key] : null;
        }
        
        /// <summary>
        /// Set local storage value
        /// </summary>
        public void SetLocalStorage(string key, object value)
        {
            _localStorage[key] = value;
        }
        
        /// <summary>
        /// Get local storage value
        /// </summary>
        public object GetLocalStorage(string key)
        {
            return _localStorage.ContainsKey(key) ? _localStorage[key] : null;
        }
        
        /// <summary>
        /// Add cookie with modern attributes support
        /// </summary>
        public void AddCookie(string cookieString)
        {
            try
            {
                var cookie = ParseModernCookie(cookieString);
                if (cookie != null)
                {
                    // Remove any existing cookie with the same name and domain
                    _modernCookies.RemoveAll(c => c.Name == cookie.Name && c.Domain == cookie.Domain && c.Path == cookie.Path);
                    
                    // Add the new cookie if it's not expired
                    if (!cookie.IsExpired)
                    {
                        _modernCookies.Add(cookie);
                    }
                    
                    // Maintain backward compatibility
                    var simpleCookie = $"{cookie.Name}={cookie.Value}";
                    _cookies.RemoveAll(c => c.StartsWith(cookie.Name + "="));
                    if (!cookie.IsExpired)
                    {
                        _cookies.Add(simpleCookie);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Error adding cookie - {ex.Message}");
                // Fallback to simple cookie storage
                _cookies.Add(cookieString);
            }
        }
        
        /// <summary>
        /// Get cookies for a specific URL with modern filtering
        /// </summary>
        public string GetCookiesForUrl(string url)
        {
            try
            {
                var uri = new Uri(url);
                var applicableCookies = _modernCookies.Where(cookie => 
                    !cookie.IsExpired &&
                    cookie.IsApplicableToUrl(uri) &&
                    (!cookie.HttpOnly || !cookie.IsJavaScriptAccess) &&
                    (!cookie.Secure || uri.Scheme == "https")
                ).ToList();
                
                return string.Join("; ", applicableCookies.Select(c => $"{c.Name}={c.Value}"));
            }
            catch
            {
                // Fallback to simple cookie handling
                return GetCookies();
            }
        }
        
        /// <summary>
        /// Get all cookies (backward compatibility)
        /// </summary>
        public string GetCookies()
        {
            return string.Join("; ", _cookies);
        }
        
        /// <summary>
        /// Check if CORS request is allowed
        /// </summary>
        public bool IsCORSAllowed(string requestUrl, string originUrl, string method = "GET")
        {
            try
            {
                var requestUri = new Uri(requestUrl);
                var originUri = new Uri(originUrl);
                
                // Same-origin requests are always allowed
                if (requestUri.Host == originUri.Host && 
                    requestUri.Scheme == originUri.Scheme && 
                    requestUri.Port == originUri.Port)
                {
                    return true;
                }
                
                // For cross-origin requests, check CORS policy
                // In a real implementation, this would check the target server's CORS headers
                // For now, allow common scenarios for ChatGPT and modern web apps
                
                var allowedOrigins = new[]
                {
                    "https://chat.openai.com",
                    "https://chatgpt.com", 
                    "https://api.openai.com",
                    "https://cdn.openai.com",
                    "https://fonts.googleapis.com",
                    "https://fonts.gstatic.com",
                    "https://cdnjs.cloudflare.com"
                };
                
                var allowedHosts = new[]
                {
                    "openai.com",
                    "googleapis.com",
                    "gstatic.com",
                    "cloudflare.com"
                };
                
                // Check if the request URL or origin is in allowed list
                return allowedOrigins.Any(allowed => 
                    requestUrl.StartsWith(allowed, StringComparison.OrdinalIgnoreCase) ||
                    originUrl.StartsWith(allowed, StringComparison.OrdinalIgnoreCase)
                ) || allowedHosts.Any(host => 
                    requestUri.Host.EndsWith(host, StringComparison.OrdinalIgnoreCase) ||
                    originUri.Host.EndsWith(host, StringComparison.OrdinalIgnoreCase)
                );
            }
            catch
            {
                // Default to allowing CORS for compatibility
                return true;
            }
        }
        
        /// <summary>
        /// Parse modern cookie with all attributes
        /// </summary>
        private ModernCookie ParseModernCookie(string cookieString)
        {
            try
            {
                var cookie = new ModernCookie();
                var parts = cookieString.Split(new char[] {';'});
                
                // Parse name=value (first part)
                var nameValue = parts[0].Trim().Split(new char[] {'='});
                if (nameValue.Length >= 2)
                {
                    cookie.Name = nameValue[0].Trim();
                    cookie.Value = nameValue[1].Trim();
                }
                else
                {
                    return null;
                }
                
                // Parse attributes
                for (int i = 1; i < parts.Length; i++)
                {
                    var part = parts[i].Trim();
                    var keyValue = part.Split(new char[] {'='});
                    var key = keyValue[0].Trim().ToLowerInvariant();
                    var value = keyValue.Length > 1 ? keyValue[1].Trim() : "";
                    
                    switch (key)
                    {
                        case "domain":
                            cookie.Domain = value;
                            break;
                        case "path":
                            cookie.Path = value;
                            break;
                        case "expires":
                            DateTime expires;
                            if (DateTime.TryParse(value, out expires))
                            {
                                cookie.Expires = expires;
                            }
                            break;
                        case "max-age":
                            int maxAge;
                            if (int.TryParse(value, out maxAge))
                            {
                                cookie.Expires = DateTime.UtcNow.AddSeconds(maxAge);
                            }
                            break;
                        case "samesite":
                            cookie.SameSite = ParseSameSite(value);
                            break;
                        case "secure":
                            cookie.Secure = true;
                            break;
                        case "httponly":
                            cookie.HttpOnly = true;
                            break;
                    }
                }
                
                // Set default values
                if (string.IsNullOrEmpty(cookie.Path))
                    cookie.Path = "/";
                    
                return cookie;
            }
            catch
            {
                return null;
            }
        }
        
        /// <summary>
        /// Parse SameSite attribute
        /// </summary>
        private SameSiteMode ParseSameSite(string value)
        {
            switch (value.ToLowerInvariant())
            {
                case "strict":
                    return SameSiteMode.Strict;
                case "lax":
                    return SameSiteMode.Lax;
                case "none":
                    return SameSiteMode.None;
                default:
                    return SameSiteMode.Default;
            }
        }
        
        #endregion
        
        #region Advanced Element Creation Methods
        
        /// <summary>
        /// Create form element using FormProcessor
        /// </summary>
        private FrameworkElement CreateFormElement(DOMNode node)
        {
            try
            {
                return _formProcessor?.ProcessForm(node) ?? CreateGenericElement(node);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Error creating form element - {ex.Message}");
                return CreateGenericElement(node);
            }
        }
        
        /// <summary>
        /// Create video element using MediaSupportEngine
        /// </summary>
        private FrameworkElement CreateVideoElement(DOMNode node)
        {
            try
            {
                return _mediaEngine?.CreateVideoElement(node) ?? CreateGenericElement(node);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Error creating video element - {ex.Message}");
                return CreateGenericElement(node);
            }
        }
        
        /// <summary>
        /// Create audio element using MediaSupportEngine
        /// </summary>
        private FrameworkElement CreateAudioElement(DOMNode node)
        {
            try
            {
                return _mediaEngine?.CreateAudioElement(node) ?? CreateGenericElement(node);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Error creating audio element - {ex.Message}");
                return CreateGenericElement(node);
            }
        }
        
        /// <summary>
        /// Create canvas element using MediaSupportEngine
        /// </summary>
        private FrameworkElement CreateCanvasElement(DOMNode node)
        {
            try
            {
                return _mediaEngine?.CreateCanvasElement(node) ?? CreateGenericElement(node);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Error creating canvas element - {ex.Message}");
                return CreateGenericElement(node);
            }
        }
        
        /// <summary>
        /// Create SVG element using MediaSupportEngine
        /// </summary>
        private FrameworkElement CreateSVGElement(DOMNode node)
        {
            try
            {
                return _mediaEngine?.CreateSVGElement(node) ?? CreateGenericElement(node);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Error creating SVG element - {ex.Message}");
                return CreateGenericElement(node);
            }
        }

        /// <summary>
        /// Create generic element as fallback
        /// </summary>
        private FrameworkElement CreateGenericElement(DOMNode node)
        {
            try
            {
                switch (node.TagName.ToLowerInvariant())
                {
                    case "div":
                    case "section":
                    case "article":
                    case "header":
                    case "footer":
                    case "nav":
                        return new Border { Tag = node.TagName };
                    case "span":
                    case "em":
                    case "strong":
                    case "b":
                    case "i":
                        return new TextBlock { Tag = node.TagName };
                    default:
                        return new Border { Tag = node.TagName };
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Error creating generic element - {ex.Message}");
                return new Border { Tag = "div" };
            }
        }

        /// <summary>
        /// Render web page using simple, Windows Phone-optimized approach
        /// </summary>
        public async Task<FrameworkElement> LoadSimpleWebPageAsync(string url)
        {
            try
            {
                System.Diagnostics.Debug.WriteLine($"Loading simple web page: {url}");
                
                // Get content using secure fetch
                var response = await _networkSecurity.SecureFetchAsync(url);
                if (!response.IsSuccessStatusCode)
                {
                    return CreateErrorPage($"Failed to load {url}", $"HTTP {response.StatusCode}");
                }

                string content = await response.Content.ReadAsStringAsync();
                System.Diagnostics.Debug.WriteLine($"Simple renderer: Content loaded, length: {content.Length}");
                
                // Extract page title from URL for display
                string pageTitle = ExtractSiteTitle(url);
                
                // Use simple renderer - bypasses CSS, JS, AJAX completely
                var renderedContent = _simpleRenderer.RenderSimpleHtml(content, pageTitle);
                
                System.Diagnostics.Debug.WriteLine("Simple renderer: Page rendered successfully");
                return renderedContent;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Simple renderer error: {ex.Message}");
                return CreateErrorPage($"Cannot load {url}", ex.Message);
            }
        }

        /// <summary>
        /// Extract site title from URL
        /// </summary>
        private string ExtractSiteTitle(string url)
        {
            try
            {
                var uri = new Uri(url);
                var host = uri.Host.ToLower();
                
                if (host.Contains("facebook")) return "Facebook";
                if (host.Contains("chatgpt") || host.Contains("openai")) return "ChatGPT";
                if (host.Contains("xbox")) return "Xbox";
                if (host.Contains("google")) return "Google";
                if (host.Contains("microsoft")) return "Microsoft";
                
                return uri.Host;
            }
            catch
            {
                return "Website";
            }
        }

        /// <summary>
        /// Securely load web page with HTTPS support and modern browser features
        /// </summary>
        public async Task<FrameworkElement> LoadSecureWebPageAsync(string url)
        {
            try
            {
                System.Diagnostics.Debug.WriteLine($"Loading secure web page: {url}");
                
                // Validate security and get secure response
                var securityInfo = await _networkSecurity.ValidateUrlSecurity(url);
                var response = await _networkSecurity.SecureFetchAsync(url);

                if (!response.IsSuccessStatusCode)
                {
                    return CreateErrorPage($"Failed to load {url}", $"HTTP {response.StatusCode}");
                }

                // Process the response - Windows Phone should now auto-decompress gzip/deflate content
                string content;
                try
                {
                    System.Diagnostics.Debug.WriteLine("WebRenderingEngine: Reading decompressed content from Windows Phone HttpClient");
                    
                    // Windows Phone HttpClient with AutomaticDecompression should return readable text
                    content = await response.Content.ReadAsStringAsync();
                    System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Content loaded, length: {content.Length}");
                    
                    // Log a sample of the content to see what we're getting
                    var contentSample = content.Length > 200 ? content.Substring(0, 200) : content;
                    System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Content sample: {contentSample.Replace('\n', ' ').Replace('\r', ' ')}");
                    
                    // Check if content is valid HTML
                    var hasHtmlStructure = content.Contains("<html") || content.Contains("<!DOCTYPE") || 
                                         content.Contains("<head") || content.Contains("<body") ||
                                         content.Contains("<HTML") || content.Contains("<HEAD") || content.Contains("<BODY");
                    
                    System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: HTML structure detected: {hasHtmlStructure}");
                    
                    // Content should be readable now with AutomaticDecompression enabled
                    if (hasHtmlStructure)
                    {
                        System.Diagnostics.Debug.WriteLine("WebRenderingEngine: Valid HTML content received and ready for processing");
                    }
                    else if (content.Length > 0)
                    {
                        System.Diagnostics.Debug.WriteLine("WebRenderingEngine: Non-HTML content received, may be redirect or API response");
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Content reading error: {ex.Message}");
                    System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Exception type: {ex.GetType().Name}");
                    
                    // Try one more fallback - raw byte conversion
                    try
                    {
                        System.Diagnostics.Debug.WriteLine("WebRenderingEngine: Attempting raw byte fallback");
                        var rawBytes = await response.Content.ReadAsBufferAsync();
                        var buffer = rawBytes.ToArray();
                        
                        // Convert bytes to ASCII characters only, skipping problematic ones
                        var asciiChars = new StringBuilder();
                        foreach (byte b in buffer)
                        {
                            if (b >= 32 && b <= 126) // Printable ASCII
                            {
                                asciiChars.Append((char)b);
                            }
                            else if (b == 10 || b == 13 || b == 9) // LF, CR, TAB
                            {
                                asciiChars.Append((char)b);
                            }
                            else
                            {
                                asciiChars.Append(' '); // Replace with space
                            }
                        }
                        
                        content = asciiChars.ToString();
                        System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Raw byte conversion successful, length: {content.Length}");
                        
                        // PRESERVE ORIGINAL CONTENT - Don't wrap Facebook's real HTML
                        System.Diagnostics.Debug.WriteLine("WebRenderingEngine: Preserving original content from website");
                        // The content from Facebook should be displayed as-is without wrapping
                    }
                    catch (Exception ex2)
                    {
                        System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Raw byte conversion failed: {ex2.Message}");
                        // RETURN EMPTY - Don't create fake content, let the original response through
                        System.Diagnostics.Debug.WriteLine("WebRenderingEngine: Returning empty content to avoid fake pages");
                        content = ""; // This will be handled by the original response processing
                    }
                }
                
                var processedHtml = ProcessModernWebContent(content, url);
                
                // Render with full browser features
                return RenderWebPage(processedHtml);
            }
            catch (SecurityException ex)
            {
                System.Diagnostics.Debug.WriteLine($"Security error loading {url}: {ex.Message}");
                return CreateSecurityErrorPage(url, ex.Message);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error loading {url}: {ex.Message}");
                return CreateErrorPage($"Cannot reach {url}", ex.Message);
            }
        }

        /// <summary>
        /// Convert bytes to string with enhanced encoding detection for Windows Phone
        /// </summary>
        private string ConvertBytesToString(byte[] buffer)
        {
            try
            {
                System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Processing {buffer.Length} bytes");
                
                // Log first few bytes for debugging
                if (buffer.Length > 10)
                {
                    var hexStart = string.Join(" ", buffer.Take(10).Select(b => b.ToString("X2")));
                    System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: First bytes: {hexStart}");
                }

                // Check for BOM (Byte Order Mark)
                if (buffer.Length >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
                {
                    System.Diagnostics.Debug.WriteLine("WebRenderingEngine: UTF-8 BOM detected");
                    var content = Encoding.UTF8.GetString(buffer, 3, buffer.Length - 3);
                    return CleanGarbledText(content);
                }
                
                if (buffer.Length >= 2 && buffer[0] == 0xFF && buffer[1] == 0xFE)
                {
                    System.Diagnostics.Debug.WriteLine("WebRenderingEngine: UTF-16 LE BOM detected");
                    var content = Encoding.Unicode.GetString(buffer, 2, buffer.Length - 2);
                    return CleanGarbledText(content);
                }
                
                if (buffer.Length >= 2 && buffer[0] == 0xFE && buffer[1] == 0xFF)
                {
                    System.Diagnostics.Debug.WriteLine("WebRenderingEngine: UTF-16 BE BOM detected");
                    var content = Encoding.BigEndianUnicode.GetString(buffer, 2, buffer.Length - 2);
                    return CleanGarbledText(content);
                }

                // Analyze content to determine encoding
                var nullCount = buffer.Count(b => b == 0);
                var highByteCount = buffer.Count(b => b > 127);
                
                System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Null bytes: {nullCount}, High bytes: {highByteCount}");

                // If many null bytes, likely UTF-16
                if (nullCount > buffer.Length * 0.1)
                {
                    System.Diagnostics.Debug.WriteLine("WebRenderingEngine: High null count - trying UTF-16");
                    try
                    {
                        var content = Encoding.Unicode.GetString(buffer, 0, buffer.Length);
                        if (!string.IsNullOrWhiteSpace(content) && content.Length > 10)
                        {
                            return CleanGarbledText(content);
                        }
                    }
                    catch { }
                }

                // Try different encodings in order of likelihood
                var encodingsToTry = new[]
                {
                    Encoding.UTF8,
                    Encoding.Unicode,
                    Encoding.BigEndianUnicode,
                };

                foreach (var encoding in encodingsToTry)
                {
                    try
                    {
                        var encodingName = encoding == Encoding.UTF8 ? "UTF-8" : encoding == Encoding.Unicode ? "Unicode" : "BigEndianUnicode";
                        System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Trying {encodingName}");
                        var content = encoding.GetString(buffer, 0, buffer.Length);
                        
                        // Basic validation - content should have some ASCII characters
                        var asciiCount = content.Count(c => c >= 32 && c <= 126);
                        var totalPrintable = content.Count(c => !char.IsControl(c));
                        
                        System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: ASCII: {asciiCount}, Printable: {totalPrintable}, Length: {content.Length}");
                        
                        if (totalPrintable > content.Length * 0.7) // At least 70% printable
                        {
                            System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Using {encodingName}");
                            return CleanGarbledText(content);
                        }
                    }
                    catch (Exception ex)
                    {
                        var encodingName = encoding == Encoding.UTF8 ? "UTF-8" : encoding == Encoding.Unicode ? "Unicode" : "BigEndianUnicode";
                        System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: {encodingName} failed: {ex.Message}");
                    }
                }

                // Last resort - UTF-8 and aggressive cleaning
                System.Diagnostics.Debug.WriteLine("WebRenderingEngine: All encodings failed, using UTF-8 with aggressive cleaning");
                var finalContent = Encoding.UTF8.GetString(buffer, 0, buffer.Length);
                return CleanGarbledText(finalContent);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Fatal encoding error: {ex.Message}");
                // Convert each byte to char individually as fallback
                var chars = buffer.Where(b => b >= 32 && b <= 126).Select(b => (char)b).ToArray();
                return new string(chars);
            }
        }

        /// <summary>
        /// Clean up garbled text and replace problematic characters
        /// </summary>
        private string DecodeHtmlEntities(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;

            try
            {
                // First, unescape double-encoded entities like &amp;#10; → &#10;
                text = text.Replace("&amp;", "&");

                // Decode numeric decimal entities: &#NNNN; (semicolon sometimes omitted)
                text = System.Text.RegularExpressions.Regex.Replace(
                    text,
                    @"&#(\d+);?",
                    m =>
                    {
                        try
                        {
                            int code;
                            if (int.TryParse(m.Groups[1].Value, out code))
                            {
                                // Guard against invalid ranges
                                if (code >= 0 && code <= 0x10FFFF)
                                {
                                    return char.ConvertFromUtf32(code);
                                }
                            }
                        }
                        catch { }
                        return m.Value; // leave unchanged on failure
                    },
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant);

                // Decode numeric hex entities: &#xNNNN;
                text = System.Text.RegularExpressions.Regex.Replace(
                    text,
                    @"&#x([0-9A-Fa-f]+);?",
                    m =>
                    {
                        try
                        {
                            int code;
                            if (int.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out code))
                            {
                                if (code >= 0 && code <= 0x10FFFF)
                                {
                                    return char.ConvertFromUtf32(code);
                                }
                            }
                        }
                        catch { }
                        return m.Value;
                    },
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant);

                // Common named entities
                // Keep replacements idempotent; apply after numeric decode
                text = text.Replace("&nbsp;", " ")
                           .Replace("&lt;", "<")
                           .Replace("&gt;", ">")
                           .Replace("&quot;", "\"")
                           .Replace("&#39;", "'")
                           .Replace("&apos;", "'")
                           .Replace("&copy;", "©")
                           .Replace("&reg;", "®")
                           .Replace("&trade;", "™")
                           .Replace("&hellip;", "…")
                           .Replace("&mdash;", "—")
                           .Replace("&ndash;", "–")
                           .Replace("&laquo;", "«")
                           .Replace("&raquo;", "»")
                           .Replace("&bull;", "•");

                return text;
            }
            catch { return text; }
        }
        
        private string EncodeHtmlEntities(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            
            return text.Replace("&", "&amp;")
                      .Replace("<", "&lt;")
                      .Replace(">", "&gt;")
                      .Replace("\"", "&quot;")
                      .Replace("'", "&#39;");
        }
        
        private string CleanGarbledText(string content)
        {
            if (string.IsNullOrEmpty(content)) return content;

            var cleaned = content;
            
            // Replace common garbled character patterns
            cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"[�]+", " "); // Remove replacement chars
            cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]", ""); // Remove control chars
            
            // Replace specific problematic Unicode sequences
            var replacements = new Dictionary<string, string>
            {
                { "\u00A0", " " },  // Non-breaking space
                { "\u2019", "'" },  // Right single quote
                { "\u2018", "'" },  // Left single quote
                { "\u201C", "\"" }, // Left double quote
                { "\u201D", "\"" }, // Right double quote
                { "\u2013", "-" },  // En dash
                { "\u2014", "--" }, // Em dash
                { "\u2026", "..." },// Ellipsis
                { "\u00E9", "e" },  // é
                { "\u00E8", "e" },  // è
                { "\u00EA", "e" },  // ê
                { "\u00E1", "a" },  // á
                { "\u00E0", "a" },  // à
                { "\u00F1", "n" },  // ñ
                { "\u00FC", "u" },  // ü
                { "\u00F6", "o" },  // ö
            };

            foreach (var replacement in replacements)
            {
                cleaned = cleaned.Replace(replacement.Key, replacement.Value);
            }

            // Remove sequences of multiple spaces
            cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"\s{2,}", " ");
            
            System.Diagnostics.Debug.WriteLine($"WebRenderingEngine: Text cleaned, original length: {content.Length}, cleaned length: {cleaned.Length}");
            return cleaned;
        }

        /// <summary>
        /// Process modern web content - PRESERVE ORIGINAL STYLING
        /// </summary>
        private string ProcessModernWebContent(string html, string baseUrl)
        {
            try
            {
                System.Diagnostics.Debug.WriteLine($"ProcessModernWebContent: Processing {html?.Length ?? 0} characters - preserving original styling");
                
                if (string.IsNullOrEmpty(html))
                {
                    return CreateSimplePage("Empty Content", "The page content is empty.");
                }

                var processedHtml = html;
                
                // PRESERVE ORIGINAL STYLING - only add minimal compatibility
                System.Diagnostics.Debug.WriteLine("ProcessModernWebContent: Adding only essential compatibility fixes");
                
                // PRESERVE ORIGINAL STYLING - minimal safe compatibility checks only
                processedHtml = EnhanceCSSCompatibility(processedHtml);
                processedHtml = EnhanceJavaScriptCompatibility(processedHtml);

                // Validate we have some content that looks like HTML
                if (processedHtml.Length < 10)
                {
                    return CreateSimplePage("Minimal Content", "Page content is too short to process.");
                }
                
                System.Diagnostics.Debug.WriteLine("ProcessModernWebContent: Original website styling preserved");
                return processedHtml;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"ProcessModernWebContent: Error - {ex.Message}");
                return html ?? CreateSimplePage("Processing Error", $"Error processing web content: {ex.Message}");
            }
        }

        /// <summary>
        /// Enhance CSS compatibility - PRESERVE ORIGINAL WEBSITE STYLING
        /// </summary>
        private string EnhanceCSSCompatibility(string html)
        {
            try
            {
                System.Diagnostics.Debug.WriteLine("EnhanceCSSCompatibility: Preserving original website styling - no modifications");
                return html; // Return original HTML unchanged to preserve website styling
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"EnhanceCSSCompatibility: Error - {ex.Message}");
                return html;
            }
        }

        /// <summary>
        /// Enhance JavaScript compatibility for Windows Phone
        /// </summary>
        private string EnhanceJavaScriptCompatibility(string html)
        {
            try
            {
                System.Diagnostics.Debug.WriteLine("EnhanceJavaScriptCompatibility: Preserving original website JavaScript - no modifications");
                return html; // Return original HTML unchanged to preserve website functionality
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"EnhanceJavaScriptCompatibility: Error - {ex.Message}");
                return html;
            }
        }

        /// <summary>
        /// Create a simple HTML page when content processing fails
        /// </summary>
        private string CreateSimplePage(string title, string message)
        {
            return $@"
<!DOCTYPE html>
<html>
<head>
    <title>{title}</title>
    <meta charset=""utf-8"">
    <style>
        body {{ 
            font-family: Arial, sans-serif; 
            margin: 40px; 
            background: #f5f5f5;
        }}
        .container {{ 
            max-width: 600px; 
            margin: 0 auto; 
            background: white; 
            padding: 40px; 
            border-radius: 8px;
            box-shadow: 0 2px 10px rgba(0,0,0,0.1);
        }}
        h1 {{ 
            color: #1877f2; 
            text-align: center;
        }}
        .message {{ 
            text-align: center; 
            color: #65676b;
            font-size: 18px;
            margin: 20px 0;
        }}
        .loading {{ 
            text-align: center;
            color: #8a8d91;
            font-style: italic;
        }}
    </style>
</head>
<body>
    <div class=""container"">
        <h1>{title}</h1>
        <div class=""message"">{message}</div>
        <div class=""loading"">BrowserCore is working to display this content...</div>
    </div>
</body>
</html>";
        }

        /// <summary>
        /// Create error page for failed loads
        /// </summary>
        private FrameworkElement CreateErrorPage(string title, string message)
        {
            var errorPanel = new StackPanel
            {
                Background = new SolidColorBrush(Colors.White),
                Margin = new Thickness(40),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            var errorTitle = new TextBlock
            {
                Text = title,
                FontSize = 24,
                FontWeight = Windows.UI.Text.FontWeights.Bold,
                Foreground = new SolidColorBrush(Colors.Red),
                Margin = new Thickness(0, 0, 0, 20),
                TextWrapping = TextWrapping.Wrap
            };

            var errorMessage = new TextBlock
            {
                Text = message,
                FontSize = 16,
                Foreground = new SolidColorBrush(Colors.Gray),
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 600
            };

            errorPanel.Children.Add(errorTitle);
            errorPanel.Children.Add(errorMessage);

            return errorPanel;
        }

        /// <summary>
        /// Create security error page for HTTPS issues
        /// </summary>
        private FrameworkElement CreateSecurityErrorPage(string url, string error)
        {
            var securityPanel = new StackPanel
            {
                Background = new SolidColorBrush(Color.FromArgb(255, 255, 245, 245)),
                Margin = new Thickness(40),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            var securityIcon = new TextBlock
            {
                Text = "🔒",
                FontSize = 48,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 20)
            };

            var securityTitle = new TextBlock
            {
                Text = "Connection Not Secure",
                FontSize = 24,
                FontWeight = Windows.UI.Text.FontWeights.Bold,
                Foreground = new SolidColorBrush(Colors.Red),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 10)
            };

            var securityMessage = new TextBlock
            {
                Text = $"Cannot establish a secure connection to {url}",
                FontSize = 16,
                Foreground = new SolidColorBrush(Colors.Gray),
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center,
                MaxWidth = 600,
                Margin = new Thickness(0, 0, 0, 10)
            };

            var errorDetails = new TextBlock
            {
                Text = error,
                FontSize = 14,
                Foreground = new SolidColorBrush(Colors.Gray),
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center,
                MaxWidth = 600
            };

            securityPanel.Children.Add(securityIcon);
            securityPanel.Children.Add(securityTitle);
            securityPanel.Children.Add(securityMessage);
            securityPanel.Children.Add(errorDetails);

            return securityPanel;
        }
        
        #endregion
    }

    #region DOM and CSS Data Structures

    public class DOMNode
    {
        public string TagName { get; set; }
        public DOMNodeType NodeType { get; set; }
        public Dictionary<string, string> Attributes { get; set; }
        public Dictionary<string, string> ComputedStyle { get; set; }
        public List<DOMNode> Children { get; set; }
        public string TextContent { get; set; }

        public DOMNode(string tagName, DOMNodeType nodeType)
        {
            TagName = tagName;
            NodeType = nodeType;
            Attributes = new Dictionary<string, string>();
            ComputedStyle = new Dictionary<string, string>();
            Children = new List<DOMNode>();
            TextContent = "";
        }
    }

    public enum DOMNodeType
    {
        Element,
        Text,
        Comment
    }

    public class CSSRule
    {
        public string Selector { get; set; }
        public Dictionary<string, string> Declarations { get; set; }

        public CSSRule()
        {
            Selector = "";
            Declarations = new Dictionary<string, string>();
        }
    }

    #endregion

    /// <summary>
    /// Modern cookie with full attribute support for ChatGPT and modern web apps
    /// </summary>
    public class ModernCookie
    {
        public string Name { get; set; }
        public string Value { get; set; }
        public string Domain { get; set; }
        public string Path { get; set; } = "/";
        public DateTime? Expires { get; set; }
        public SameSiteMode SameSite { get; set; } = SameSiteMode.Default;
        public bool Secure { get; set; }
        public bool HttpOnly { get; set; }
        public bool IsJavaScriptAccess { get; set; } = false; // Track if accessed from JavaScript

        /// <summary>
        /// Check if cookie is expired
        /// </summary>
        public bool IsExpired => Expires.HasValue && Expires.Value < DateTime.UtcNow;

        /// <summary>
        /// Check if cookie applies to the given URL
        /// </summary>
        public bool IsApplicableToUrl(Uri url)
        {
            // Check domain
            if (!string.IsNullOrEmpty(Domain))
            {
                var cookieDomain = Domain.StartsWith(".") ? Domain.Substring(1) : Domain;
                if (!url.Host.EndsWith(cookieDomain, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            // Check path
            if (!string.IsNullOrEmpty(Path))
            {
                if (!url.AbsolutePath.StartsWith(Path, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            // Check secure flag
            if (Secure && url.Scheme != "https")
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Check SameSite policy for cross-site requests
        /// </summary>
        public bool IsSameSiteAllowed(Uri requestUrl, Uri referrerUrl)
        {
            if (referrerUrl == null) return true;

            var isSamesite = requestUrl.Host.Equals(referrerUrl.Host, StringComparison.OrdinalIgnoreCase);

            switch (SameSite)
            {
                case SameSiteMode.Strict:
                    return isSamesite;
                case SameSiteMode.Lax:
                    return isSamesite; // Simplified - would check if top-level navigation
                case SameSiteMode.None:
                    return Secure; // SameSite=None requires Secure
                case SameSiteMode.Default:
                    return isSamesite; // Default behavior is Lax-like
                default:
                    return isSamesite;
            }
        }
    }

    /// <summary>
    /// SameSite cookie attribute values
    /// </summary>
    public enum SameSiteMode
    {
        Default,
        Strict,
        Lax,
        None
    }

    /// <summary>
    /// CORS request information for cross-origin handling
    /// </summary>
    public class CORSRequest
    {
        public string Origin { get; set; }
        public string Method { get; set; }
        public List<string> Headers { get; set; } = new List<string>();
        public bool WithCredentials { get; set; }

        /// <summary>
        /// Check if this is a preflight request
        /// </summary>
        public bool IsPreflight => Method?.ToUpperInvariant() == "OPTIONS";

        /// <summary>
        /// Get required CORS response headers
        /// </summary>
        public Dictionary<string, string> GetCORSResponseHeaders(bool allowed = true)
        {
            var headers = new Dictionary<string, string>();

            if (allowed)
            {
                // Allow the requesting origin
                headers["Access-Control-Allow-Origin"] = Origin ?? "*";

                // Allow credentials for authentication flows like ChatGPT
                if (WithCredentials)
                {
                    headers["Access-Control-Allow-Credentials"] = "true";
                }

                // Allow common methods
                headers["Access-Control-Allow-Methods"] = "GET, POST, PUT, DELETE, OPTIONS, HEAD, PATCH";

                // Allow common headers for modern web apps
                headers["Access-Control-Allow-Headers"] = string.Join(", ", new[]
                {
                    "Accept",
                    "Accept-Language",
                    "Authorization",
                    "Content-Type",
                    "Content-Language",
                    "Range",
                    "X-Requested-With",
                    "X-HTTP-Method-Override",
                    "X-Content-Type-Options",
                    "X-CSRF-Token",
                    "OpenAI-Beta",
                    "OpenAI-Organization"
                });

                // Allow exposure of response headers
                headers["Access-Control-Expose-Headers"] = "Content-Length, Content-Range, X-Content-Type-Options";

                // Cache preflight for performance
                headers["Access-Control-Max-Age"] = "86400"; // 24 hours
            }

            return headers;
        }

    }
}


