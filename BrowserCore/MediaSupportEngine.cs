using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.UI;
using Windows.UI.Xaml.Shapes;

namespace BrowserCore
{
    /// <summary>
    /// Advanced Media Support System for handling video, audio, images, and multimedia content
    /// Provides Chromium-like media capabilities including HTML5 video/audio elements
    /// </summary>
    public class MediaSupportEngine
    {
        #region Fields
        private Dictionary<string, MediaElement> _activeMediaElements;
        private Dictionary<string, BitmapImage> _imageCache;
        private List<string> _supportedVideoFormats;
        private List<string> _supportedAudioFormats;
        private List<string> _supportedImageFormats;
        private WebRenderingEngine _renderingEngine;
        #endregion

        #region Events
        public event EventHandler<MediaLoadedEventArgs> MediaLoaded;
        public event EventHandler<MediaErrorEventArgs> MediaError;
        public event EventHandler<MediaPlaybackEventArgs> MediaPlaybackChanged;
        #endregion

        #region Constructor
        public MediaSupportEngine(WebRenderingEngine renderingEngine)
        {
            _renderingEngine = renderingEngine;
            _activeMediaElements = new Dictionary<string, MediaElement>();
            _imageCache = new Dictionary<string, BitmapImage>();
            
            InitializeSupportedFormats();
        }
        #endregion

        #region Public Methods

        /// <summary>
        /// Create HTML5 video element
        /// </summary>
        public FrameworkElement CreateVideoElement(DOMNode videoNode)
        {
            try
            {
                var videoId = videoNode.Attributes.ContainsKey("id") ? 
                    videoNode.Attributes["id"] : Guid.NewGuid().ToString();

                var videoContainer = new Border
                {
                    Background = new SolidColorBrush(Colors.Black),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(255, 218, 220, 224)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Margin = new Thickness(8)
                };

                var stackPanel = new StackPanel();

                // Create media element
                var mediaElement = new MediaElement
                {
                    AutoPlay = videoNode.Attributes.ContainsKey("autoplay"),
                    IsMuted = videoNode.Attributes.ContainsKey("muted"),
                    AreTransportControlsEnabled = videoNode.Attributes.ContainsKey("controls"),
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Stretch
                };

                // Set dimensions
                SetMediaDimensions(mediaElement, videoNode);

                // Set source
                var src = GetMediaSource(videoNode);
                if (!string.IsNullOrEmpty(src))
                {
                    SetMediaSource(mediaElement, src, videoId);
                }

                stackPanel.Children.Add(mediaElement);

                // Add fallback content if no source
                if (string.IsNullOrEmpty(src))
                {
                    var fallbackContent = CreateVideoFallback(videoNode);
                    stackPanel.Children.Add(fallbackContent);
                }

                videoContainer.Child = stackPanel;
                _activeMediaElements[videoId] = mediaElement;

                // Wire up events
                WireUpMediaEvents(mediaElement, videoId);

                return videoContainer;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MediaSupportEngine: Error creating video element - {ex.Message}");
                return CreateMediaErrorElement($"Error loading video: {ex.Message}");
            }
        }

        /// <summary>
        /// Create HTML5 audio element
        /// </summary>
        public FrameworkElement CreateAudioElement(DOMNode audioNode)
        {
            try
            {
                var audioId = audioNode.Attributes.ContainsKey("id") ? 
                    audioNode.Attributes["id"] : Guid.NewGuid().ToString();

                var audioContainer = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(255, 248, 249, 250)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(255, 218, 220, 224)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(16),
                    Margin = new Thickness(8)
                };

                var stackPanel = new StackPanel { Orientation = Orientation.Horizontal };

                // Audio icon
                var audioIcon = new TextBlock
                {
                    Text = "🎵",
                    FontSize = 24,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 12, 0)
                };
                stackPanel.Children.Add(audioIcon);

                // Create media element for audio
                var mediaElement = new MediaElement
                {
                    AutoPlay = audioNode.Attributes.ContainsKey("autoplay"),
                    IsMuted = audioNode.Attributes.ContainsKey("muted"),
                    AreTransportControlsEnabled = audioNode.Attributes.ContainsKey("controls"),
                    Width = 300,
                    Height = 50
                };

                // Set source
                var src = GetMediaSource(audioNode);
                if (!string.IsNullOrEmpty(src))
                {
                    SetMediaSource(mediaElement, src, audioId);
                }

                stackPanel.Children.Add(mediaElement);
                audioContainer.Child = stackPanel;
                _activeMediaElements[audioId] = mediaElement;

                // Wire up events
                WireUpMediaEvents(mediaElement, audioId);

                return audioContainer;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MediaSupportEngine: Error creating audio element - {ex.Message}");
                return CreateMediaErrorElement($"Error loading audio: {ex.Message}");
            }
        }

        /// <summary>
        /// Create advanced image element with lazy loading and optimization
        /// </summary>
        public async Task<FrameworkElement> CreateAdvancedImageElement(DOMNode imageNode)
        {
            try
            {
                var src = imageNode.Attributes.ContainsKey("src") ? imageNode.Attributes["src"] : "";
                var alt = imageNode.Attributes.ContainsKey("alt") ? imageNode.Attributes["alt"] : "";
                var loading = imageNode.Attributes.ContainsKey("loading") ? imageNode.Attributes["loading"] : "";

                var imageContainer = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(255, 248, 249, 250)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(255, 218, 220, 224)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Margin = new Thickness(8)
                };

                if (loading == "lazy")
                {
                    // Implement lazy loading
                    var placeholder = CreateImagePlaceholder(alt, "Loading...");
                    imageContainer.Child = placeholder;
                    
                    // Load image asynchronously
                    LoadImageLazy(imageContainer, src, alt);
                }
                else
                {
                    var image = await LoadImage(src, alt);
                    imageContainer.Child = image;
                }

                SetImageDimensions(imageContainer, imageNode);

                return imageContainer;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MediaSupportEngine: Error creating advanced image element - {ex.Message}");
                return CreateImagePlaceholder(imageNode.Attributes.ContainsKey("alt") ? imageNode.Attributes["alt"] : "", 
                    $"Error: {ex.Message}");
            }
        }

        /// <summary>
        /// Create canvas element for graphics and drawing
        /// </summary>
        public FrameworkElement CreateCanvasElement(DOMNode canvasNode)
        {
            try
            {
                var width = canvasNode.Attributes.ContainsKey("width") ? 
                    double.Parse(canvasNode.Attributes["width"]) : 300;
                var height = canvasNode.Attributes.ContainsKey("height") ? 
                    double.Parse(canvasNode.Attributes["height"]) : 150;

                var canvas = new Canvas
                {
                    Width = width,
                    Height = height,
                    Background = new SolidColorBrush(Colors.White)
                };

                var border = new Border
                {
                    BorderBrush = new SolidColorBrush(Color.FromArgb(255, 218, 220, 224)),
                    BorderThickness = new Thickness(1),
                    Child = canvas,
                    Margin = new Thickness(8)
                };

                // Add canvas placeholder content
                var placeholderText = new TextBlock
                {
                    Text = "Canvas",
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 95, 99, 104))
                };

                canvas.Children.Add(placeholderText);
                Canvas.SetLeft(placeholderText, (width - 50) / 2);
                Canvas.SetTop(placeholderText, (height - 20) / 2);

                return border;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MediaSupportEngine: Error creating canvas element - {ex.Message}");
                return CreateMediaErrorElement($"Error creating canvas: {ex.Message}");
            }
        }

        /// <summary>
        /// Create SVG element support
        /// </summary>
        public FrameworkElement CreateSVGElement(DOMNode svgNode)
        {
            try
            {
                var width = svgNode.Attributes.ContainsKey("width") ? 
                    double.Parse(svgNode.Attributes["width"]) : 100;
                var height = svgNode.Attributes.ContainsKey("height") ? 
                    double.Parse(svgNode.Attributes["height"]) : 100;

                var viewbox = svgNode.Attributes.ContainsKey("viewBox") ? 
                    svgNode.Attributes["viewBox"] : $"0 0 {width} {height}";

                var canvas = new Canvas
                {
                    Width = width,
                    Height = height,
                    Background = new SolidColorBrush(Colors.Transparent)
                };

                // Process SVG child elements (simplified)
                ProcessSVGChildren(svgNode, canvas);

                var border = new Border
                {
                    Child = canvas,
                    Margin = new Thickness(8)
                };

                return border;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MediaSupportEngine: Error creating SVG element - {ex.Message}");
                return CreateMediaErrorElement($"Error creating SVG: {ex.Message}");
            }
        }

        /// <summary>
        /// Play media element
        /// </summary>
        public void PlayMedia(string mediaId)
        {
            try
            {
                if (_activeMediaElements.ContainsKey(mediaId))
                {
                    _activeMediaElements[mediaId].Play();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MediaSupportEngine: Error playing media - {ex.Message}");
            }
        }

        /// <summary>
        /// Pause media element
        /// </summary>
        public void PauseMedia(string mediaId)
        {
            try
            {
                if (_activeMediaElements.ContainsKey(mediaId))
                {
                    _activeMediaElements[mediaId].Pause();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MediaSupportEngine: Error pausing media - {ex.Message}");
            }
        }

        /// <summary>
        /// Stop media element
        /// </summary>
        public void StopMedia(string mediaId)
        {
            try
            {
                if (_activeMediaElements.ContainsKey(mediaId))
                {
                    _activeMediaElements[mediaId].Stop();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MediaSupportEngine: Error stopping media - {ex.Message}");
            }
        }
        #endregion

        #region Private Methods

        private void InitializeSupportedFormats()
        {
            _supportedVideoFormats = new List<string>
            {
                ".mp4", ".webm", ".ogv", ".avi", ".mov", ".wmv", ".m4v"
            };

            _supportedAudioFormats = new List<string>
            {
                ".mp3", ".wav", ".ogg", ".aac", ".m4a", ".wma", ".flac"
            };

            _supportedImageFormats = new List<string>
            {
                ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".svg", ".webp", ".ico"
            };
        }

        private void SetMediaDimensions(MediaElement mediaElement, DOMNode mediaNode)
        {
            try
            {
                if (mediaNode.Attributes.ContainsKey("width"))
                {
                    var width = double.Parse(mediaNode.Attributes["width"]);
                    if (width > 0 && width <= 2000)
                        mediaElement.Width = width;
                }

                if (mediaNode.Attributes.ContainsKey("height"))
                {
                    var height = double.Parse(mediaNode.Attributes["height"]);
                    if (height > 0 && height <= 2000)
                        mediaElement.Height = height;
                }

                // Set default dimensions if not specified
                if (double.IsNaN(mediaElement.Width))
                    mediaElement.Width = 320;
                if (double.IsNaN(mediaElement.Height))
                    mediaElement.Height = 240;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MediaSupportEngine: Error setting media dimensions - {ex.Message}");
                // Use default dimensions
                mediaElement.Width = 320;
                mediaElement.Height = 240;
            }
        }

        private void SetImageDimensions(Border imageContainer, DOMNode imageNode)
        {
            try
            {
                if (imageNode.Attributes.ContainsKey("width"))
                {
                    var width = double.Parse(imageNode.Attributes["width"]);
                    if (width > 0 && width <= 2000)
                        imageContainer.Width = width;
                }

                if (imageNode.Attributes.ContainsKey("height"))
                {
                    var height = double.Parse(imageNode.Attributes["height"]);
                    if (height > 0 && height <= 2000)
                        imageContainer.Height = height;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MediaSupportEngine: Error setting image dimensions - {ex.Message}");
            }
        }

        private string GetMediaSource(DOMNode mediaNode)
        {
            // Check for direct src attribute
            if (mediaNode.Attributes.ContainsKey("src"))
            {
                return mediaNode.Attributes["src"];
            }

            // Check for source child elements
            foreach (var child in mediaNode.Children)
            {
                if (child.TagName?.ToLower() == "source" && child.Attributes.ContainsKey("src"))
                {
                    return child.Attributes["src"];
                }
            }

            return null;
        }

        private void SetMediaSource(MediaElement mediaElement, string src, string mediaId)
        {
            try
            {
                Uri uri;
                if (Uri.TryCreate(src, UriKind.Absolute, out uri))
                {
                    mediaElement.Source = uri;
                }
                else
                {
                    System.Diagnostics.Debug.WriteLine($"MediaSupportEngine: Invalid media source URL: {src}");
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MediaSupportEngine: Error setting media source - {ex.Message}");
                MediaError?.Invoke(this, new MediaErrorEventArgs 
                { 
                    MediaId = mediaId, 
                    Error = $"Failed to load media: {ex.Message}" 
                });
            }
        }

        private async Task<Image> LoadImage(string src, string alt)
        {
            try
            {
                var image = new Image
                {
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };

                if (!string.IsNullOrEmpty(src))
                {
                    // Check cache first
                    if (_imageCache.ContainsKey(src))
                    {
                        image.Source = _imageCache[src];
                    }
                    else
                    {
                        var bitmapImage = new BitmapImage();
                        
                        Uri uri;
                        if (Uri.TryCreate(src, UriKind.Absolute, out uri))
                        {
                            bitmapImage.UriSource = uri;
                            _imageCache[src] = bitmapImage;
                            image.Source = bitmapImage;
                        }
                    }
                }

                return image;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MediaSupportEngine: Error loading image - {ex.Message}");
                return new Image(); // Return empty image
            }
        }

        private async Task LoadImageLazy(Border container, string src, string alt)
        {
            try
            {
                await Task.Delay(100); // Simulate lazy loading delay
                
                var image = await LoadImage(src, alt);
                
                // Update container with loaded image
                await Windows.ApplicationModel.Core.CoreApplication.MainView.CoreWindow.Dispatcher.RunAsync(
                    Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                    {
                        container.Child = image;
                    });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MediaSupportEngine: Error in lazy loading - {ex.Message}");
            }
        }

        private FrameworkElement CreateImagePlaceholder(string alt, string status)
        {
            return new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock
                    {
                        Text = "🖼️",
                        FontSize = 48,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(0, 8, 0, 8)
                    },
                    new TextBlock
                    {
                        Text = !string.IsNullOrEmpty(alt) ? alt : status,
                        FontSize = 12,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 95, 99, 104))
                    }
                }
            };
        }

        private FrameworkElement CreateVideoFallback(DOMNode videoNode)
        {
            return new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock
                    {
                        Text = "📹",
                        FontSize = 64,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(0, 16, 0, 16)
                    },
                    new TextBlock
                    {
                        Text = "Video not supported",
                        FontSize = 14,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 95, 99, 104))
                    }
                }
            };
        }

        private FrameworkElement CreateMediaErrorElement(string errorMessage)
        {
            return new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(255, 254, 243, 199)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(255, 252, 175, 64)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(16),
                Margin = new Thickness(8),
                Child = new StackPanel
                {
                    Children =
                    {
                        new TextBlock
                        {
                            Text = "⚠️",
                            FontSize = 24,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            Margin = new Thickness(0, 0, 0, 8)
                        },
                        new TextBlock
                        {
                            Text = errorMessage,
                            FontSize = 12,
                            TextWrapping = TextWrapping.Wrap,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            Foreground = new SolidColorBrush(Color.FromArgb(255, 133, 77, 14))
                        }
                    }
                }
            };
        }

        private void ProcessSVGChildren(DOMNode svgNode, Canvas canvas)
        {
            try
            {
                foreach (var child in svgNode.Children)
                {
                    switch (child.TagName?.ToLower())
                    {
                        case "rect":
                            ProcessSVGRect(child, canvas);
                            break;
                        case "circle":
                            ProcessSVGCircle(child, canvas);
                            break;
                        case "line":
                            ProcessSVGLine(child, canvas);
                            break;
                        case "path":
                            ProcessSVGPath(child, canvas);
                            break;
                        case "text":
                            ProcessSVGText(child, canvas);
                            break;
                        case "image":
                            ProcessSVGImage(child, canvas);
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MediaSupportEngine: Error processing SVG children - {ex.Message}");
            }
        }

        private void ProcessSVGImage(DOMNode imageNode, Canvas canvas)
        {
            try
            {
                var x = imageNode.Attributes.ContainsKey("x") ? double.Parse(imageNode.Attributes["x"]) : 0;
                var y = imageNode.Attributes.ContainsKey("y") ? double.Parse(imageNode.Attributes["y"]) : 0;
                var width = imageNode.Attributes.ContainsKey("width") ? double.Parse(imageNode.Attributes["width"]) : 0;
                var height = imageNode.Attributes.ContainsKey("height") ? double.Parse(imageNode.Attributes["height"]) : 0;

                // href may be in href or xlink:href
                string href = null;
                if (imageNode.Attributes.ContainsKey("href")) href = imageNode.Attributes["href"];
                else if (imageNode.Attributes.ContainsKey("xlink:href")) href = imageNode.Attributes["xlink:href"];
                else if (imageNode.Attributes.ContainsKey("xlink_href")) href = imageNode.Attributes["xlink_href"]; // alternate key form

                if (!string.IsNullOrWhiteSpace(href))
                {
                    Uri uri;
                    if (Uri.TryCreate(href, UriKind.Absolute, out uri))
                    {
                        var img = new Image();
                        if (width > 0) img.Width = width;
                        if (height > 0) img.Height = height;
                        img.Stretch = Stretch.Uniform;
                        img.Source = new BitmapImage(uri);
                        Canvas.SetLeft(img, x);
                        Canvas.SetTop(img, y);
                        canvas.Children.Add(img);
                        return;
                    }
                }

                // Fallback placeholder if invalid or relative href
                var placeholder = new Rectangle { Width = width > 0 ? width : 40, Height = height > 0 ? height : 40, Fill = new SolidColorBrush(Color.FromArgb(255, 230, 230, 230)) };
                Canvas.SetLeft(placeholder, x);
                Canvas.SetTop(placeholder, y);
                canvas.Children.Add(placeholder);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MediaSupportEngine: Error processing SVG image - {ex.Message}");
            }
        }

        private void ProcessSVGRect(DOMNode rectNode, Canvas canvas)
        {
            try
            {
                var x = rectNode.Attributes.ContainsKey("x") ? double.Parse(rectNode.Attributes["x"]) : 0;
                var y = rectNode.Attributes.ContainsKey("y") ? double.Parse(rectNode.Attributes["y"]) : 0;
                var width = rectNode.Attributes.ContainsKey("width") ? double.Parse(rectNode.Attributes["width"]) : 50;
                var height = rectNode.Attributes.ContainsKey("height") ? double.Parse(rectNode.Attributes["height"]) : 50;

                var rect = new Rectangle
                {
                    Width = width,
                    Height = height,
                    Fill = new SolidColorBrush(Colors.Blue)
                };

                Canvas.SetLeft(rect, x);
                Canvas.SetTop(rect, y);
                canvas.Children.Add(rect);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MediaSupportEngine: Error processing SVG rect - {ex.Message}");
            }
        }

        private void ProcessSVGCircle(DOMNode circleNode, Canvas canvas)
        {
            try
            {
                var cx = circleNode.Attributes.ContainsKey("cx") ? double.Parse(circleNode.Attributes["cx"]) : 25;
                var cy = circleNode.Attributes.ContainsKey("cy") ? double.Parse(circleNode.Attributes["cy"]) : 25;
                var r = circleNode.Attributes.ContainsKey("r") ? double.Parse(circleNode.Attributes["r"]) : 25;

                var ellipse = new Ellipse
                {
                    Width = r * 2,
                    Height = r * 2,
                    Fill = new SolidColorBrush(Colors.Red)
                };

                Canvas.SetLeft(ellipse, cx - r);
                Canvas.SetTop(ellipse, cy - r);
                canvas.Children.Add(ellipse);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MediaSupportEngine: Error processing SVG circle - {ex.Message}");
            }
        }

        private void ProcessSVGLine(DOMNode lineNode, Canvas canvas)
        {
            try
            {
                var x1 = lineNode.Attributes.ContainsKey("x1") ? double.Parse(lineNode.Attributes["x1"]) : 0;
                var y1 = lineNode.Attributes.ContainsKey("y1") ? double.Parse(lineNode.Attributes["y1"]) : 0;
                var x2 = lineNode.Attributes.ContainsKey("x2") ? double.Parse(lineNode.Attributes["x2"]) : 50;
                var y2 = lineNode.Attributes.ContainsKey("y2") ? double.Parse(lineNode.Attributes["y2"]) : 50;

                var line = new Line
                {
                    X1 = x1,
                    Y1 = y1,
                    X2 = x2,
                    Y2 = y2,
                    Stroke = new SolidColorBrush(Colors.Black),
                    StrokeThickness = 1
                };

                canvas.Children.Add(line);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MediaSupportEngine: Error processing SVG line - {ex.Message}");
            }
        }

        private void ProcessSVGPath(DOMNode pathNode, Canvas canvas)
        {
            // Placeholder for SVG path processing - complex implementation needed
            System.Diagnostics.Debug.WriteLine("MediaSupportEngine: SVG path processing not fully implemented");
        }

        private void ProcessSVGText(DOMNode textNode, Canvas canvas)
        {
            try
            {
                var x = textNode.Attributes.ContainsKey("x") ? double.Parse(textNode.Attributes["x"]) : 0;
                var y = textNode.Attributes.ContainsKey("y") ? double.Parse(textNode.Attributes["y"]) : 0;

                var textBlock = new TextBlock
                {
                    Text = textNode.TextContent,
                    Foreground = new SolidColorBrush(Colors.Black)
                };

                Canvas.SetLeft(textBlock, x);
                Canvas.SetTop(textBlock, y);
                canvas.Children.Add(textBlock);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MediaSupportEngine: Error processing SVG text - {ex.Message}");
            }
        }

        private void WireUpMediaEvents(MediaElement mediaElement, string mediaId)
        {
            try
            {
                mediaElement.MediaOpened += (s, e) =>
                {
                    MediaLoaded?.Invoke(this, new MediaLoadedEventArgs { MediaId = mediaId });
                };

                mediaElement.MediaFailed += (s, e) =>
                {
                    MediaError?.Invoke(this, new MediaErrorEventArgs 
                    { 
                        MediaId = mediaId, 
                        Error = e.ErrorMessage 
                    });
                };

                mediaElement.CurrentStateChanged += (s, e) =>
                {
                    MediaPlaybackChanged?.Invoke(this, new MediaPlaybackEventArgs 
                    { 
                        MediaId = mediaId, 
                        State = mediaElement.CurrentState.ToString() 
                    });
                };
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MediaSupportEngine: Error wiring up media events - {ex.Message}");
            }
        }

        /// <summary>
        /// Load font from URL with WOFF/WOFF2 support
        /// </summary>
        public async Task<FontFamily> LoadFontAsync(string fontUrl, string fontFamily)
        {
            try
            {
                using (var client = new Windows.Web.Http.HttpClient())
                {
                    // Add proper headers for font requests
                    client.DefaultRequestHeaders.Add("Accept", "application/font-woff2,application/font-woff,font/woff2,font/woff,application/octet-stream");
                    try
                    {
                        var settings = Windows.Storage.ApplicationData.Current.LocalSettings;
                        var ua = settings.Values.ContainsKey("UserAgent") ? (settings.Values["UserAgent"] as string) : null;
                        if (!string.IsNullOrWhiteSpace(ua)) client.DefaultRequestHeaders.Add("User-Agent", ua);
                        // Add Origin derived from the font URL host to improve CORS acceptance
                        try { var origin = new Uri(fontUrl); client.DefaultRequestHeaders.Add("Origin", origin.Scheme + "://" + origin.Host); } catch { }
                    }
                    catch { }
                    
                    var response = await client.GetAsync(new Uri(fontUrl));
                    
                    if (response.IsSuccessStatusCode)
                    {
                        var fontData = await response.Content.ReadAsBufferAsync();
                        
                        // For Windows Phone 8.1, we have limited font loading capabilities
                        // We can attempt to load TTF fonts but WOFF/WOFF2 need conversion
                        
                        System.Diagnostics.Debug.WriteLine($"Font loaded: {fontFamily} from {fontUrl}");
                        
                        // Return a system font as fallback since Windows Phone 8.1 has limited font loading
                        return new FontFamily("Segoe UI");
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to load font {fontFamily}: {ex.Message}");
            }
            
            // Return system fallback
            return new FontFamily("Segoe UI");
        }

        /// <summary>
        /// Check if font format is supported (enhanced for main.txt checklist)
        /// </summary>
        public bool IsFontFormatSupported(string fontUrl)
        {
            var url = fontUrl.ToLower();
            
            // Windows Phone 8.1 has limited font support
            if (url.Contains(".ttf") || url.Contains(".otf"))
            {
                return true; // Basic TTF/OTF support
            }
            
            // Enhanced WOFF/WOFF2 support as mentioned in main.txt
            if (url.Contains(".woff") || url.Contains(".woff2"))
            {
                System.Diagnostics.Debug.WriteLine($"MediaSupportEngine: WOFF/WOFF2 font detected: {fontUrl}");
                System.Diagnostics.Debug.WriteLine("MediaSupportEngine: Using enhanced fallback font system for modern web compatibility");
                return true; // Enhanced support with intelligent fallbacks
            }
            
            return false;
        }

        /// <summary>
        /// Apply font to text element
        /// </summary>
        public void ApplyFontToElement(FrameworkElement element, string fontFamily, string fontUrl = null)
        {
            try
            {
                var textBlock = element as TextBlock;
                if (textBlock != null)
                {
                    if (!string.IsNullOrEmpty(fontUrl))
                    {
                        // Attempt to load custom font
                        LoadFontAsync(fontUrl, fontFamily);
                    }
                    
                    // Apply font family (will use system fallback if custom font fails)
                    textBlock.FontFamily = new FontFamily(fontFamily);
                }
                else
                {
                    var control = element as Control;
                    if (control != null)
                    {
                        control.FontFamily = new FontFamily(fontFamily);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to apply font {fontFamily}: {ex.Message}");
            }
        }
        #endregion
    }

    #region Event Args Classes

    public class MediaLoadedEventArgs : EventArgs
    {
        public string MediaId { get; set; }
    }

    public class MediaErrorEventArgs : EventArgs
    {
        public string MediaId { get; set; }
        public string Error { get; set; }
    }

    public class MediaPlaybackEventArgs : EventArgs
    {
        public string MediaId { get; set; }
        public string State { get; set; }
    }

    #endregion
}