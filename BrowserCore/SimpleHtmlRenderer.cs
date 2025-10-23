using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace BrowserCore
{
    /// <summary>
    /// Simple HTML renderer optimized for Windows Phone 8.1
    /// Bypasses CSS, JavaScript, and complex web features for reliable rendering
    /// </summary>
    public class SimpleHtmlRenderer
    {
        private readonly Dictionary<string, SolidColorBrush> _brushes;
        
        public SimpleHtmlRenderer()
        {
            _brushes = new Dictionary<string, SolidColorBrush>
            {
                ["text"] = new SolidColorBrush(Colors.Black),
                ["heading"] = new SolidColorBrush(Color.FromArgb(255, 51, 51, 51)),
                ["link"] = new SolidColorBrush(Color.FromArgb(255, 0, 102, 204)),
                ["background"] = new SolidColorBrush(Colors.White),
                ["border"] = new SolidColorBrush(Color.FromArgb(255, 200, 200, 200))
            };
        }

        /// <summary>
        /// Convert HTML to simple Windows Phone UI elements
        /// </summary>
        public FrameworkElement RenderSimpleHtml(string html, string pageTitle = "")
        {
            try
            {
                System.Diagnostics.Debug.WriteLine("SimpleHtmlRenderer: Starting simplified HTML rendering");
                
                var mainPanel = new StackPanel
                {
                    Background = new SolidColorBrush(Color.FromArgb(255, 248, 249, 250)), // Light modern background
                    Margin = new Thickness(16)
                    // Note: Spacing property not available in Windows Phone 8.1
                };

                // Add page title if provided
                if (!string.IsNullOrEmpty(pageTitle))
                {
                    var titleBlock = CreateTitleBlock(pageTitle);
                    mainPanel.Children.Add(titleBlock);
                }

                // Extract and render content sections
                var contentSections = ExtractContentSections(html);
                
                foreach (var section in contentSections)
                {
                    var element = CreateSectionElement(section);
                    if (element != null)
                    {
                        mainPanel.Children.Add(element);
                    }
                }

                System.Diagnostics.Debug.WriteLine($"SimpleHtmlRenderer: Created {mainPanel.Children.Count} UI elements");
                
                // Wrap in ScrollViewer for mobile
                return new ScrollViewer
                {
                    Content = mainPanel,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    ZoomMode = ZoomMode.Disabled
                };
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"SimpleHtmlRenderer: Error - {ex.Message}");
                return CreateErrorElement("Unable to display content");
            }
        }

        /// <summary>
        /// Extract meaningful content sections from HTML
        /// </summary>
        private List<ContentSection> ExtractContentSections(string html)
        {
            var sections = new List<ContentSection>();
            
            try
            {
                // Remove scripts and styles completely
                html = Regex.Replace(html, @"<script[^>]*>.*?</script>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                html = Regex.Replace(html, @"<style[^>]*>.*?</style>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                html = Regex.Replace(html, @"<link[^>]*>", "", RegexOptions.IgnoreCase);
                html = Regex.Replace(html, @"<meta[^>]*>", "", RegexOptions.IgnoreCase);

                // Extract title
                var titleMatch = Regex.Match(html, @"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                if (titleMatch.Success)
                {
                    var title = CleanText(titleMatch.Groups[1].Value);
                    if (!string.IsNullOrEmpty(title))
                    {
                        sections.Add(new ContentSection { Type = "title", Content = title });
                    }
                }

                // Extract headings (h1-h6)
                var headingMatches = Regex.Matches(html, @"<h[1-6][^>]*>(.*?)</h[1-6]>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                foreach (Match match in headingMatches)
                {
                    var text = CleanText(match.Groups[1].Value);
                    if (!string.IsNullOrEmpty(text))
                    {
                        sections.Add(new ContentSection { Type = "heading", Content = text });
                    }
                }

                // Extract paragraphs
                var paragraphMatches = Regex.Matches(html, @"<p[^>]*>(.*?)</p>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                foreach (Match match in paragraphMatches)
                {
                    var text = CleanText(match.Groups[1].Value);
                    if (!string.IsNullOrEmpty(text) && text.Length > 10)
                    {
                        sections.Add(new ContentSection { Type = "paragraph", Content = text });
                    }
                }

                // Extract links
                var linkMatches = Regex.Matches(html, @"<a[^>]*href\s*=\s*[""']([^""']+)[""'][^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                foreach (Match match in linkMatches)
                {
                    var url = match.Groups[1].Value;
                    var text = CleanText(match.Groups[2].Value);
                    if (!string.IsNullOrEmpty(text))
                    {
                        sections.Add(new ContentSection { Type = "link", Content = text, Url = url });
                    }
                }

                // Extract any remaining text from divs and spans
                var textMatches = Regex.Matches(html, @"<(?:div|span)[^>]*>(.*?)</(?:div|span)>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                foreach (Match match in textMatches)
                {
                    var text = CleanText(match.Groups[1].Value);
                    if (!string.IsNullOrEmpty(text) && text.Length > 5 && !ContainsHtmlTags(text))
                    {
                        sections.Add(new ContentSection { Type = "text", Content = text });
                    }
                }

                System.Diagnostics.Debug.WriteLine($"SimpleHtmlRenderer: Extracted {sections.Count} content sections");
                return sections;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"SimpleHtmlRenderer: Section extraction error - {ex.Message}");
                return sections;
            }
        }

        /// <summary>
        /// Create UI element for a content section
        /// </summary>
        private FrameworkElement CreateSectionElement(ContentSection section)
        {
            try
            {
                switch (section.Type.ToLower())
                {
                    case "title":
                        return CreateTitleBlock(section.Content);
                    
                    case "heading":
                        return CreateHeadingBlock(section.Content);
                    
                    case "paragraph":
                        return CreateParagraphBlock(section.Content);
                    
                    case "link":
                        return CreateLinkButton(section.Content, section.Url);
                    
                    case "text":
                        return CreateTextBlock(section.Content);
                    
                    default:
                        return null;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"SimpleHtmlRenderer: Element creation error - {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Create title block optimized for mobile readability
        /// </summary>
        private TextBlock CreateTitleBlock(string text)
        {
            return new TextBlock
            {
                Text = text,
                FontSize = 28,
                FontWeight = Windows.UI.Text.FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 50, 49, 48)), // Modern dark gray
                Margin = new Thickness(0, 0, 0, 24),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 36
            };
        }

        /// <summary>
        /// Create heading block with improved mobile styling
        /// </summary>
        private TextBlock CreateHeadingBlock(string text)
        {
            return new TextBlock
            {
                Text = text,
                FontSize = 22,
                FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 50, 49, 48)),
                Margin = new Thickness(0, 20, 0, 12),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 28
            };
        }

        /// <summary>
        /// Create paragraph block with better mobile readability
        /// </summary>
        private TextBlock CreateParagraphBlock(string text)
        {
            return new TextBlock
            {
                Text = text,
                FontSize = 16,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 96, 94, 92)), // Readable gray
                Margin = new Thickness(0, 8, 0, 16),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 24
            };
        }

        /// <summary>
        /// Create simple text block
        /// </summary>
        private TextBlock CreateTextBlock(string text)
        {
            return new TextBlock
            {
                Text = text,
                FontSize = 14,
                Foreground = _brushes["text"],
                Margin = new Thickness(0, 2, 0, 5),
                TextWrapping = TextWrapping.Wrap
            };
        }

        /// <summary>
        /// Create link button optimized for Windows Phone touch interface
        /// </summary>
        private Button CreateLinkButton(string text, string url)
        {
            var textBlock = new TextBlock
            {
                Text = text,
                FontSize = 16,
                FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.White),
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            return new Button
            {
                Content = textBlock,
                Background = new SolidColorBrush(Color.FromArgb(255, 0, 120, 212)), // Windows Phone blue
                BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0, 120, 212)),
                BorderThickness = new Thickness(2),
                Margin = new Thickness(0, 12, 8, 12), // Increased margin for spacing
                Padding = new Thickness(20, 12, 20, 12),
                MinHeight = 48, // Touch-friendly height
                MinWidth = 120,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                // Note: CornerRadius not available in Windows Phone 8.1
                Tag = url
            };
        }

        /// <summary>
        /// Create error element
        /// </summary>
        private FrameworkElement CreateErrorElement(string message)
        {
            return new TextBlock
            {
                Text = message,
                FontSize = 16,
                Foreground = new SolidColorBrush(Colors.Red),
                Margin = new Thickness(10),
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center
            };
        }

        /// <summary>
        /// Clean text content
        /// </summary>
        private string CleanText(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";

            // Remove HTML tags
            text = Regex.Replace(text, @"<[^>]+>", " ");
            
            // Decode HTML entities
            text = text.Replace("&nbsp;", " ")
                      .Replace("&amp;", "&")
                      .Replace("&lt;", "<")
                      .Replace("&gt;", ">")
                      .Replace("&quot;", "\"")
                      .Replace("&#39;", "'");

            // Clean whitespace
            text = Regex.Replace(text, @"\s+", " ");
            text = text.Trim();

            return text;
        }

        /// <summary>
        /// Check if text contains HTML tags
        /// </summary>
        private bool ContainsHtmlTags(string text)
        {
            return text.Contains("<") && text.Contains(">");
        }
    }

    /// <summary>
    /// Content section data structure
    /// </summary>
    public class ContentSection
    {
        public string Type { get; set; }
        public string Content { get; set; }
        public string Url { get; set; }
    }
}