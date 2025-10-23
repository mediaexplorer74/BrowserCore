using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.Foundation;
using Windows.Foundation.Collections;
using Windows.Phone.UI.Input;
using Windows.Storage;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Data;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;
 
using Windows.System;
using Windows.Data.Json;
using Windows.UI.Xaml.Media;

namespace BrowserCore
{
    public sealed partial class MainPage : Page
    {
        #region Fields and Properties
        
    // Settings
    private ApplicationDataContainer _localSettings = ApplicationData.Current.LocalSettings;
    // TEMP: Open packaged websites/google.html on startup
    private string _defaultHomepage = "ms-appx:///websites/google.html";
    private string _searchEngine = "https://www.google.com/search?q=";
        
        // Navigation and UI State
        private List<TabInfo> _tabs = new List<TabInfo>();
        private int _currentTabIndex = 0;
        
    // Browser Engine (native first, managed stub fallback)
    private IBrowserEngine _engine;
        private WebRenderingEngine _renderer;
        private NetworkSecurityManager _network;
        private string _currentPageTitle;
        private bool _isNavigating = false;
    private static Dictionary<string, string> _cssCache = new Dictionary<string, string>();
    
    // CLRNET Performance Monitoring
    private DispatcherTimer _performanceTimer;
    private CLRNetBrowserEngine _clrnetEngine;
    private CLRNetJavaScriptEngine _clrnetJSEngine;
    private CLRNetWebRenderingEngine _clrnetRenderer;
    private DispatcherTimer _navWatchdog;
    private DateTime _lastTitleChanged = DateTime.MinValue;
    // Lightweight managed navigation history for fallback/HTML-driven links
    private List<string> _history = new List<string>();
    private int _historyIndex = -1; // -1 indicates no history yet
    private bool _suppressHistoryPush = false; // used when navigating via back/forward

        public MainPage()
        {
            this.InitializeComponent();
            this.NavigationCacheMode = NavigationCacheMode.Required;
            
            // Add keyboard shortcut for search
            this.KeyDown += MainPage_KeyDown;
            
            LoadSettings();
            // Default to live Google homepage for full-fidelity rendering
            _defaultHomepage = "https://www.google.com/";
            InitializeBrowser();
            
            // Add default tab
            _tabs.Add(new TabInfo { Title = "New Tab", Url = _defaultHomepage });
        }
        
        #region CLRNET Enhancement Methods

        private void InitializeCLRNetComponents()
        {
            try
            {
                System.Diagnostics.Debug.WriteLine("Initializing CLRNET enhanced components...");
                
                // Initialize enhanced rendering engine with error handling
                try
                {
                    System.Diagnostics.Debug.WriteLine("Initializing CLRNET Graphics Engine...");
                    _clrnetRenderer = new CLRNetWebRenderingEngine();
                    System.Diagnostics.Debug.WriteLine("CLRNET Graphics Engine initialized successfully!");
                }
                catch (Exception renderEx)
                {
                    System.Diagnostics.Debug.WriteLine("CLRNET Graphics Engine initialization error: " + renderEx.Message);
                    _clrnetRenderer = null;
                }
                
                // Initialize enhanced JavaScript engine with error handling
                try
                {
                    System.Diagnostics.Debug.WriteLine("Initializing CLRNET JavaScript Engine...");
                    _clrnetJSEngine = new CLRNetJavaScriptEngine(null, null);
                    System.Diagnostics.Debug.WriteLine("Hardware-accelerated DOM renderer enabled");
                    System.Diagnostics.Debug.WriteLine("CLRNET JavaScript Engine initialized successfully!");
                }
                catch (Exception jsEx)
                {
                    System.Diagnostics.Debug.WriteLine("CLRNET JavaScript Engine initialization error: " + jsEx.Message);
                    _clrnetJSEngine = null;
                }
                
                // Start performance monitoring
                StartPerformanceMonitoring();
                
                // Update UI indicators with null checks
                try
                {
                    UpdateGPUIndicator();
                }
                catch (Exception uiEx)
                {
                    System.Diagnostics.Debug.WriteLine("UI update error: " + uiEx.Message);
                }
                
                System.Diagnostics.Debug.WriteLine("CLRNET components initialized successfully!");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("CLRNET components initialization failed: " + ex.Message);
                System.Diagnostics.Debug.WriteLine("Exception type: " + ex.GetType().Name);
            }
        }

        private void StartPerformanceMonitoring()
        {
            try
            {
                _performanceTimer = new DispatcherTimer();
                _performanceTimer.Interval = TimeSpan.FromSeconds(1); // Update every second
                _performanceTimer.Tick += PerformanceTimer_Tick;
                _performanceTimer.Start();
                
                System.Diagnostics.Debug.WriteLine("Performance monitoring started");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Performance monitoring initialization failed: {ex.Message}");
            }
        }

        private void PerformanceTimer_Tick(object sender, object e)
        {
            try
            {
                UpdatePerformanceIndicators();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Performance update failed: {ex.Message}");
            }
        }

        private void UpdatePerformanceIndicators()
        {
            try
            {
                // Ensure UI element exists before accessing it
                if (PerformanceIndicator == null)
                {
                    return;
                }
                
                string performanceText = "CLRNET: ";
                
                if (_clrnetEngine != null)
                {
                    try
                    {
                        var metrics = _clrnetEngine.GetPerformanceMetrics();
                        performanceText += "FPS: " + metrics.AverageFPS.ToString("F1") + " | GPU: " + (metrics.IsGPUAccelerated ? "ON" : "OFF");
                    }
                    catch (Exception metricsEx)
                    {
                        System.Diagnostics.Debug.WriteLine("Metrics retrieval error: " + metricsEx.Message);
                        performanceText += "FPS: N/A";
                    }
                }
                else
                {
                    performanceText += "Engine: Initializing";
                }
                
                if (_clrnetJSEngine != null)
                {
                    try
                    {
                        var jsStats = _clrnetJSEngine.GetPerformanceStats();
                        performanceText += " | JIT: " + jsStats.CompiledFunctionsCount;
                    }
                    catch (Exception jsEx)
                    {
                        System.Diagnostics.Debug.WriteLine("JS stats error: " + jsEx.Message);
                    }
                }
                
                if (_clrnetRenderer != null)
                {
                    try
                    {
                        var renderStats = _clrnetRenderer.GetRenderingStats();
                        performanceText += " | Render: " + renderStats.AverageRenderTime.ToString("F0") + "ms";
                    }
                    catch (Exception renderEx)
                    {
                        System.Diagnostics.Debug.WriteLine("Render stats error: " + renderEx.Message);
                    }
                }
                
                // Safely update UI on UI thread
                try
                {
                    PerformanceIndicator.Text = performanceText;
                }
                catch (Exception uiEx)
                {
                    System.Diagnostics.Debug.WriteLine("UI update error: " + uiEx.Message);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Performance indicator update failed: {ex.Message}");
            }
        }

        private void UpdateGPUIndicator()
        {
            try
            {
                if (_clrnetEngine != null)
                {
                    var metrics = _clrnetEngine.GetPerformanceMetrics();
                    GPUIndicator.Fill = new SolidColorBrush(metrics.IsGPUAccelerated ? 
                        Windows.UI.Colors.LimeGreen : Windows.UI.Colors.Orange);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"GPU indicator update failed: {ex.Message}");
            }
        }

        #endregion

        #endregion

        #region Browser Initialization

        private void InitializeBrowser()
        {
            try
            {
                System.Diagnostics.Debug.WriteLine("Initializing CLRNET-Enhanced browser engine...");
                StatusText.Text = "Initializing CLRNET browser...";
                
                // Try CLRNET-enhanced engine first with comprehensive error handling
                try
                {
                    System.Diagnostics.Debug.WriteLine("Attempting to create CLRNET Browser Engine...");
                    _clrnetEngine = new CLRNetBrowserEngine();
                    _engine = _clrnetEngine;
                    System.Diagnostics.Debug.WriteLine("Using CLRNET-Enhanced Browser Engine");
                    
                    // Initialize enhanced components with protective wrapper
                    try
                    {
                        InitializeCLRNetComponents();
                        System.Diagnostics.Debug.WriteLine("CLRNET components loaded successfully");
                    }
                    catch (System.IO.FileNotFoundException fileEx)
                    {
                        System.Diagnostics.Debug.WriteLine("CLRNET files not found (expected in ARM/managed mode): " + fileEx.Message);
                        // Continue with managed-only mode
                    }
                    catch (Exception componentEx)
                    {
                        System.Diagnostics.Debug.WriteLine("CLRNET component initialization warning: " + componentEx.Message);
                        // Continue anyway - components can work in fallback mode
                    }
                }
                catch (System.IO.FileNotFoundException fileEx)
                {
                    System.Diagnostics.Debug.WriteLine("CLRNET native files not found (running in pure managed mode): " + fileEx.Message);
                    // Fall back to Chromium engine but suppress this specific error
                    try
                    {
                        _engine = new ChromiumEngine();
                    }
                    catch
                    {
                        _engine = new ChromiumEngineStub();
                        System.Diagnostics.Debug.WriteLine("Using ChromiumEngineStub as final fallback");
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("CLRNET engine initialization error: " + ex.Message + " (Type: " + ex.GetType().Name + ")");
                    try
                    {
                        _engine = new ChromiumEngine();
                    }
                    catch
                    {
                        _engine = new ChromiumEngineStub();
                        System.Diagnostics.Debug.WriteLine("Using ChromiumEngineStub as final fallback");
                    }
                }

                // Hook events on current engine
                _engine.NavigationCompleted += ChromiumEngine_NavigationCompleted;
                _engine.TitleChanged += ChromiumEngine_PageTitleChanged;
                _engine.LoadingStateChanged += ChromiumEngine_LoadingStateChanged;

                if (_engine.Initialize())
                {
                    var containerHandle = GetContainerHandle();
                    if (containerHandle != IntPtr.Zero)
                    {
                        if (_engine.CreateBrowserInstance(containerHandle, _defaultHomepage))
                        {
                            System.Diagnostics.Debug.WriteLine("CLRNET browser engine initialized successfully!");
                            StatusText.Text = "CLRNET Enhanced Browser Ready 🚀";
                            AddressBar.Text = _defaultHomepage;
                            // If startup URL is a packaged resource, render it via managed pipeline
                            if (!string.IsNullOrEmpty(_defaultHomepage) &&
                                (_defaultHomepage.StartsWith("ms-appx:///", StringComparison.OrdinalIgnoreCase) ||
                                 _defaultHomepage.StartsWith("websites/", StringComparison.OrdinalIgnoreCase) ||
                                 _defaultHomepage.StartsWith("/websites/", StringComparison.OrdinalIgnoreCase)))
                            {
                                BeginManagedRender(_defaultHomepage);
                            }
                        }
                        else
                        {
                            StatusText.Text = "Failed to create Chromium browser instance";
                        }
                    }
                    else
                    {
                        StatusText.Text = "Failed to get container handle";
                    }
                }
                else
                {
                    System.Diagnostics.Debug.WriteLine("Native engine init failed, falling back to managed stub renderer.");
                    StatusText.Text = "Using managed renderer";
                    try
                    {
                        if (_engine != null)
                        {
                            _engine.NavigationCompleted -= ChromiumEngine_NavigationCompleted;
                            _engine.TitleChanged -= ChromiumEngine_PageTitleChanged;
                            _engine.LoadingStateChanged -= ChromiumEngine_LoadingStateChanged;
                            _engine.Dispose();
                        }
                    }
                    catch { }

                        _engine = new ChromiumEngineStub();
                    _engine.NavigationCompleted += ChromiumEngine_NavigationCompleted;
                    _engine.TitleChanged += ChromiumEngine_PageTitleChanged;
                    _engine.LoadingStateChanged += ChromiumEngine_LoadingStateChanged;

                    if (_engine.Initialize())
                    {
                        var containerHandle = GetContainerHandle();
                        if (containerHandle != IntPtr.Zero)
                        {
                                // Ensure Chromium container is visible and show managed host
                                if (ChromiumContainer != null) ChromiumContainer.Visibility = Visibility.Visible;
                                if (ManagedRenderHost != null) ManagedRenderHost.Visibility = Visibility.Visible;
                            if (_engine.CreateBrowserInstance(containerHandle, _defaultHomepage))
                            {
                                AddressBar.Text = _defaultHomepage;
                                StatusText.Text = "Managed renderer ready";
                                    // Kick off managed fetch and render for initial page
                                    BeginManagedRender(_defaultHomepage);
                            }
                            else
                            {
                                    StatusText.Text = "Failed to create stub browser instance";
                            }
                        }
                        else
                        {
                            StatusText.Text = "Failed to get container handle";
                        }
                    }
                    else
                    {
                            StatusText.Text = "Failed to initialize stub engine";
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Chromium initialization failed: " + ex.Message);
                StatusText.Text = "Chromium initialization failed: " + ex.Message;
            }
        }

        #endregion

        #region Helper Methods

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass, string lpszWindow);

        private IntPtr GetContainerHandle()
        {
            try
            {
                // For stub implementation, we don't need a real window handle
                // Return a dummy non-zero handle to indicate success
                return new IntPtr(1); // Dummy handle for stub mode
            }
            catch
            {
                return IntPtr.Zero;
            }
        }

        private void LoadSettings()
        {
            if (_localSettings.Values.ContainsKey("Homepage"))
            {
                _defaultHomepage = _localSettings.Values["Homepage"].ToString();
            }
            if (_localSettings.Values.ContainsKey("SearchEngine"))
            {
                _searchEngine = _localSettings.Values["SearchEngine"].ToString();
            }
            _renderer = new WebRenderingEngine(ChromiumCanvas);
            // Route in-page link taps from managed renderer through our browser navigation
            try { _renderer.NavigateRequested = Renderer_NavigateRequested; } catch { }
            _network = new NetworkSecurityManager();
        }

        private string GetCurrentPageTitle()
        {
            return _currentPageTitle ?? "BrowserCore";
        }

        private async void BeginManagedRender(string url)
        {
            try
            {
                // Remember last URL for settings test tool
                try { _localSettings.Values["LastUrl"] = url; } catch { }
                LoadingProgress.Visibility = Visibility.Visible;
                LoadingProgress.IsIndeterminate = true;
                StatusText.Text = $"Fetching {url}...";
                string html = null;
                // Support local packaged content via ms-appx scheme
                if (url.StartsWith("ms-appx:///", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var appxUri = new Uri(url);
                        var file = await Windows.Storage.StorageFile.GetFileFromApplicationUriAsync(appxUri);
                        html = await Windows.Storage.FileIO.ReadTextAsync(file);
                    }
                    catch (Exception exAppx)
                    {
                        System.Diagnostics.Debug.WriteLine("Appx read failed: " + exAppx.Message);
                    }
                }
                else
                {
                    // Fetch HTML using NetworkSecurityManager
                    var response = await _network.SecureFetchAsync(url);
                    if (response != null && response.IsSuccessStatusCode)
                    {
                        html = await response.Content.ReadAsStringAsync();
                    }
                }
                if (!string.IsNullOrEmpty(html))
                {
                    // Determine base URL for resources
                    var resourceBase = ExtractPreferredBaseUrl(html, url);
                    if (string.IsNullOrWhiteSpace(resourceBase)) resourceBase = url;

                    // Use new Engine pipeline (HtmlLiteParser + CssLoader + DomBasicRenderer)
                    try
                    {
                        StatusText.Text = "Parsing DOM...";
                        var parser = new BrowserCore.Engine.HtmlLiteParser(html);
                        var dom = parser.Parse();

                        StatusText.Text = "Computing styles...";
                        Uri baseUri = null; try { baseUri = new Uri(resourceBase); } catch { }
                        double viewport = 360; try { viewport = Math.Max(320, ChromiumCanvas.ActualWidth > 0 ? ChromiumCanvas.ActualWidth : 360); } catch { }

                        // Delegate to fetch external CSS with caps and timeout to avoid long stalls
                        int cssFetched = 0; const int cssMax = 4; const int cssTimeoutMs = 6000; const int cssMaxChars = 220000;
                        Func<Uri, System.Threading.Tasks.Task<string>> fetchCss = async (Uri abs) =>
                        {
                            try
                            {
                                if (abs == null) return null;
                                if (cssFetched >= cssMax) return null;
                                cssFetched++;
                                var tFetch = _network.SecureFetchAsync(abs.ToString());
                                var tDelay = System.Threading.Tasks.Task.Delay(cssTimeoutMs);
                                var completed = await System.Threading.Tasks.Task.WhenAny(tFetch, tDelay);
                                if (completed != tFetch) return null;
                                var resp = await tFetch;
                                if (resp != null && resp.IsSuccessStatusCode)
                                {
                                    var css = await resp.Content.ReadAsStringAsync();
                                    if (!string.IsNullOrEmpty(css) && css.Length <= cssMaxChars) return css;
                                }
                            }
                            catch { }
                            return null;
                        };

                        // Bound the compute phase; if it times out, continue with empty styles
                        System.Collections.Generic.Dictionary<BrowserCore.Engine.LiteElement, BrowserCore.Engine.CssComputed> computed = null;
                        try
                        {
                            // Offload compute to background thread and bound by timeout
                            var tCompute = System.Threading.Tasks.Task.Run(() =>
                                BrowserCore.Engine.CssLoader.ComputeAsync(
                                    dom,
                                    baseUri,
                                    fetchCss,
                                    viewport,
                                    m => { try { System.Diagnostics.Debug.WriteLine(m); } catch { } }
                                )
                            );
                            var done = await System.Threading.Tasks.Task.WhenAny(tCompute, System.Threading.Tasks.Task.Delay(7000));
                            computed = done == tCompute ? await tCompute : new System.Collections.Generic.Dictionary<BrowserCore.Engine.LiteElement, BrowserCore.Engine.CssComputed>();
                        }
                        catch { computed = new System.Collections.Generic.Dictionary<BrowserCore.Engine.LiteElement, BrowserCore.Engine.CssComputed>(); }

                        StatusText.Text = "Rendering content...";
                        var domRenderer = new BrowserCore.Engine.DomBasicRenderer
                        {
                            ComputedStyles = computed
                        };

                        // Cookie-aware image loader
                        domRenderer.ImageLoader = async (Uri imgUri) =>
                        {
                            try
                            {
                                var r = await _network.SecureFetchAsync(imgUri.ToString());
                                if (r != null && r.IsSuccessStatusCode)
                                {
                                    var buf = await r.Content.ReadAsBufferAsync();
                                    var ms = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                                    var dw = new Windows.Storage.Streams.DataWriter(ms.GetOutputStreamAt(0));
                                    dw.WriteBuffer(buf);
                                    await dw.StoreAsync();
                                    ms.Seek(0);
                                    return ms;
                                }
                            }
                            catch { }
                            return null;
                        };

                        // Bridge for link clicks
                        Action<Uri> onNavigate = (Uri u) => { try { if (u != null) NavigateInternal(u.ToString(), true); } catch { } };

                        var element = await domRenderer.BuildAsync(dom, baseUri, onNavigate, null);

                        // Guard against layout cycles by constraining content width to viewport
                        try
                        {
                            double hostWidth = 360;
                            try { hostWidth = ChromiumCanvas.ActualWidth > 0 ? ChromiumCanvas.ActualWidth : 360; } catch { }
                            var border = new Border
                            {
                                MaxWidth = Math.Max(320, hostWidth),
                                HorizontalAlignment = HorizontalAlignment.Stretch,
                                Child = element
                            };
                            element = border;
                        }
                        catch { }

                        if (ManagedRenderHost != null)
                        {
                            ManagedRenderHost.Content = element;
                            ManagedRenderHost.Visibility = Visibility.Visible;
                        }
                        ChromiumPlaceholder.Visibility = Visibility.Collapsed;
                        StatusText.Text = "Done";
                    }
                    catch (Exception engEx)
                    {
                        System.Diagnostics.Debug.WriteLine("Engine pipeline failed, falling back to basic renderer: " + engEx.Message);

                        // Fallback to legacy renderer path
                        try
                        {
                            // Inline stylesheets then render with existing WebRenderingEngine
                            html = await InlineExternalStylesheetsAsync(html, resourceBase);
                        }
                        catch { }
                        _renderer.SetBaseUrl(resourceBase);
                        var element = _renderer.RenderWebPage(html, "");
                        if (ManagedRenderHost != null)
                        {
                            ManagedRenderHost.Content = element;
                            ManagedRenderHost.Visibility = Visibility.Visible;
                        }
                        ChromiumPlaceholder.Visibility = Visibility.Collapsed;
                        StatusText.Text = "Done";
                    }
                }
                else
                {
                    StatusText.Text = "Failed to fetch page";
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Managed render failed: " + ex.Message);
                StatusText.Text = "Managed render failed: " + ex.Message;
            }
            finally
            {
                LoadingProgress.Visibility = Visibility.Collapsed;
                LoadingProgress.IsIndeterminate = false;
            }
        }

        private class ContentStats
        {
            public int TextBlocks { get; set; }
            public int TextChars { get; set; }
            public int Images { get; set; }
            public int Nodes { get; set; }
        }

        private ContentStats AnalyzeVisualContent(FrameworkElement root)
        {
            var stats = new ContentStats();
            try
            {
                if (root == null) return stats;
                var stack = new Stack<DependencyObject>();
                stack.Push(root);
                while (stack.Count > 0)
                {
                    var d = stack.Pop();
                    stats.Nodes++;
                    var tb = d as TextBlock;
                    if (tb != null)
                    {
                        stats.TextBlocks++;
                        var t = tb.Text ?? string.Empty;
                        stats.TextChars += t.Length;
                    }
                    var img = d as Image;
                    if (img != null) stats.Images++;
                    int count = VisualTreeHelper.GetChildrenCount(d);
                    for (int i = 0; i < count; i++)
                    {
                        stack.Push(VisualTreeHelper.GetChild(d, i));
                    }
                }
            }
            catch { }
            return stats;
        }

        private async System.Threading.Tasks.Task<Tuple<FrameworkElement, string, bool>> TryPrerenderIfNeeded(string url, string originalHtml, FrameworkElement initial)
        {
            try
            {
                var stats = AnalyzeVisualContent(initial);
                // Read thresholds (defaults: 160 chars, 5 blocks, 60 nodes)
                int tChars = 160, tBlocks = 5, tNodes = 60;
                try { if (_localSettings.Values.ContainsKey("PrerenderThresholdTextChars")) tChars = (int)_localSettings.Values["PrerenderThresholdTextChars"]; } catch {}
                try { if (_localSettings.Values.ContainsKey("PrerenderThresholdTextBlocks")) tBlocks = (int)_localSettings.Values["PrerenderThresholdTextBlocks"]; } catch {}
                try { if (_localSettings.Values.ContainsKey("PrerenderThresholdNodes")) tNodes = (int)_localSettings.Values["PrerenderThresholdNodes"]; } catch {}
                // Heuristic: if very little text and few controls, attempt prerender (modern sites often render via JS)
                bool looksSparse = stats.TextChars < tChars && stats.TextBlocks < tBlocks && stats.Nodes < tNodes;
                // Force prerender for known JS-heavy domains
                try
                {
                    var lowerUrl = (url ?? "").ToLowerInvariant();
                    if (lowerUrl.Contains("google.") || lowerUrl.Contains("youtube.com") || lowerUrl.Contains("x.com") || lowerUrl.Contains("twitter.com"))
                    {
                        looksSparse = true;
                    }
                }
                catch { }
                bool prerenderEnabled = true;
                if (_localSettings.Values.ContainsKey("PrerenderEnabled"))
                {
                    try { prerenderEnabled = (bool)_localSettings.Values["PrerenderEnabled"]; } catch { prerenderEnabled = true; }
                }
                string prerenderEndpoint = null;
                if (_localSettings.Values.ContainsKey("PrerenderEndpoint"))
                {
                    prerenderEndpoint = _localSettings.Values["PrerenderEndpoint"].ToString();
                }
                // First, try a packaged snapshot if available (works even when endpoint is not configured)
                try
                {
                    var snapshot = await TryLoadPackagedSnapshotAsync(url);
                    if (!string.IsNullOrEmpty(snapshot))
                    {
                        var prBaseSnap = ExtractPreferredBaseUrl(snapshot, url);
                        if (string.IsNullOrWhiteSpace(prBaseSnap)) prBaseSnap = url;
                        try { snapshot = await InlineExternalStylesheetsAsync(snapshot, prBaseSnap); } catch { }
                        _renderer.SetBaseUrl(prBaseSnap);
                        var snapElement = _renderer.RenderWebPage(snapshot, "");
                        var betterSnap = AnalyzeVisualContent(snapElement);
                        if (betterSnap.TextChars >= stats.TextChars || betterSnap.TextBlocks >= stats.TextBlocks)
                        {
                            return Tuple.Create(snapElement, snapshot, true);
                        }
                    }
                }
                catch { }

                if (!prerenderEnabled || !looksSparse)
                {
                    return Tuple.Create(initial, originalHtml, false);
                }

                StatusText.Text = "Requesting prerender...";
                var reqUrl = prerenderEndpoint;
                if (!reqUrl.Contains("{url}"))
                {
                    // Append as query parameter if no placeholder provided
                    reqUrl = reqUrl.TrimEnd('/') + "?url=" + Uri.EscapeDataString(url);
                }
                else
                {
                    reqUrl = reqUrl.Replace("{url}", Uri.EscapeDataString(url));
                }

                string prerenderHtml = null;
                try
                {
                    if (reqUrl.StartsWith("ms-appx:///", StringComparison.OrdinalIgnoreCase))
                    {
                        // Load packaged prerender template directly from appx instead of HttpClient
                        // Strip query component for file resolution (avoid Uri.GetLeftPart/UriPartial on WP8.1)
                        var pathOnlyStr = reqUrl.Split(new[] { '?' }, 2)[0];
                        var file = await Windows.Storage.StorageFile.GetFileFromApplicationUriAsync(new Uri(pathOnlyStr));
                        prerenderHtml = await Windows.Storage.FileIO.ReadTextAsync(file);
                    }
                    else if (reqUrl.StartsWith("websites/", StringComparison.OrdinalIgnoreCase) || reqUrl.StartsWith("/websites/", StringComparison.OrdinalIgnoreCase))
                    {
                        // Map relative packaged path to ms-appx and load
                        var relative = reqUrl.TrimStart('/');
                        // Strip query if present
                        var relativePathOnly = relative.Split(new[] { '?' }, 2)[0];
                        var appx = new Uri("ms-appx:///" + relativePathOnly);
                        var file = await Windows.Storage.StorageFile.GetFileFromApplicationUriAsync(appx);
                        prerenderHtml = await Windows.Storage.FileIO.ReadTextAsync(file);
                    }
                    else
                    {
                        if (string.IsNullOrWhiteSpace(prerenderEndpoint))
                        {
                            return Tuple.Create(initial, originalHtml, false);
                        }
                        var resp = await _network.SecureFetchAsync(reqUrl);
                        if (resp != null && resp.IsSuccessStatusCode)
                        {
                            prerenderHtml = await resp.Content.ReadAsStringAsync();
                        }
                    }
                }
                catch (Exception exPre)
                {
                    System.Diagnostics.Debug.WriteLine("Prerender fetch failed: " + exPre.Message);
                }

                if (!string.IsNullOrEmpty(prerenderHtml))
                {
                    // Optional: inline stylesheets again (prerendered pages may still have links)
                    try {
                        var prBase = ExtractPreferredBaseUrl(prerenderHtml, url);
                        if (string.IsNullOrWhiteSpace(prBase)) prBase = url;
                        prerenderHtml = await InlineExternalStylesheetsAsync(prerenderHtml, prBase);
                        _renderer.SetBaseUrl(prBase);
                    } catch { _renderer.SetBaseUrl(url); }
                    var prerenderElement = _renderer.RenderWebPage(prerenderHtml, "");
                    var better = AnalyzeVisualContent(prerenderElement);
                    if (better.TextChars > stats.TextChars + 100 || better.TextBlocks >= 5)
                    {
                        return Tuple.Create(prerenderElement, prerenderHtml, true);
                    }
                }
            }
            catch { }
            return Tuple.Create(initial, originalHtml, false);
        }

        private async System.Threading.Tasks.Task<string> TryLoadPackagedSnapshotAsync(string url)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(url)) return null;
                Uri u;
                if (!Uri.TryCreate(url, UriKind.Absolute, out u)) return null;
                var host = u.Host;
                if (string.IsNullOrWhiteSpace(host)) return null;
                // Look for ms-appx:///websites/snapshots/<host>.html
                var appx = new Uri("ms-appx:///websites/snapshots/" + host + ".html");
                var file = await Windows.Storage.StorageFile.GetFileFromApplicationUriAsync(appx);
                var html = await Windows.Storage.FileIO.ReadTextAsync(file);
                return html;
            }
            catch { return null; }
        }

        // Fetch <link rel="stylesheet"> resources and inline them into the HTML as <style> blocks
        private async System.Threading.Tasks.Task<string> InlineExternalStylesheetsAsync(string html, string pageUrl)
        {
            if (string.IsNullOrWhiteSpace(html)) return html;

            try
            {
                var matches = System.Text.RegularExpressions.Regex.Matches(
                    html,
                    @"<link[^>]*rel\s*=\s*[""']stylesheet[""'][^>]*href\s*=\s*[""']([^""']+)[""'][^>]*>",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);

                if (matches.Count == 0) return html;

                var inlinedCss = new System.Text.StringBuilder();
                int fetched = 0;
                foreach (System.Text.RegularExpressions.Match m in matches)
                {
                    if (fetched >= 5) break; // cap for performance
                    var href = m.Groups[1].Value.Trim();
                    var absoluteHref = ResolveUrl(pageUrl, href);
                    if (string.IsNullOrEmpty(absoluteHref)) continue;

                    try
                    {
                        string css = null;
                        if (_cssCache.ContainsKey(absoluteHref))
                        {
                            css = _cssCache[absoluteHref];
                        }
                        else
                        {
                            if (absoluteHref.StartsWith("ms-appx:///", StringComparison.OrdinalIgnoreCase))
                            {
                                try
                                {
                                    var file = await Windows.Storage.StorageFile.GetFileFromApplicationUriAsync(new Uri(absoluteHref));
                                    css = await Windows.Storage.FileIO.ReadTextAsync(file);
                                }
                                catch { }
                            }
                            else
                            {
                                // Add basic timeout by racing with Task.Delay
                                var fetchTask = _network.SecureFetchAsync(absoluteHref);
                                var completed = await System.Threading.Tasks.Task.WhenAny(fetchTask, System.Threading.Tasks.Task.Delay(8000));
                                if (completed == fetchTask)
                                {
                                    var resp = await fetchTask;
                                    if (resp != null && resp.IsSuccessStatusCode)
                                    {
                                        css = await resp.Content.ReadAsStringAsync();
                                    }
                                }
                            }
                            // Cache small stylesheets
                            if (!string.IsNullOrEmpty(css) && css.Length < 200000)
                            {
                                _cssCache[absoluteHref] = css;
                            }
                        }
                        if (!string.IsNullOrEmpty(css))
                        {
                            try { css = RewriteCssUrls(css, absoluteHref); } catch { }
                            inlinedCss.AppendLine("<style>");
                            inlinedCss.AppendLine(css);
                            inlinedCss.AppendLine("</style>");
                            fetched++;
                        }
                    }
                    catch { }
                }

                if (inlinedCss.Length > 0)
                {
                    // Insert after <head> if possible, otherwise prepend
                    var headMatch = System.Text.RegularExpressions.Regex.Match(html, @"<head[^>]*>", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (headMatch.Success)
                    {
                        html = html.Insert(headMatch.Index + headMatch.Length, inlinedCss.ToString());
                    }
                    else
                    {
                        html = inlinedCss.ToString() + html;
                    }
                }
            }
            catch { }

            return html;
        }

        // Resolve relative/root/protocol-relative URLs
        private string ResolveUrl(string baseUrl, string relative)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(relative)) return null;
                relative = relative.Trim();

                if (relative.StartsWith("//"))
                {
                    var b = new Uri(baseUrl);
                    return b.Scheme + ":" + relative;
                }

                if (relative.StartsWith("http://") || relative.StartsWith("https://"))
                {
                    return relative;
                }

                var baseUri = new Uri(baseUrl);
                var resolved = new Uri(baseUri, relative);
                return resolved.ToString();
            }
            catch { return relative; }
        }

        // Extract a preferred base URL from the document content when available
        private string ExtractPreferredBaseUrl(string html, string fallbackUrl)
        {
            try
            {
                if (string.IsNullOrEmpty(html)) return fallbackUrl;
                // <base href="...">
                var m = System.Text.RegularExpressions.Regex.Match(html, @"<base[^>]*href\s*=\s*[""']([^""']+)[""']", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (m.Success) return m.Groups[1].Value;
                // <link rel="canonical" href="...">
                m = System.Text.RegularExpressions.Regex.Match(html, @"<link[^>]*rel\s*=\s*[""']canonical[""'][^>]*href\s*=\s*[""']([^""']+)[""']", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (m.Success) return m.Groups[1].Value;
                // <meta property="og:url" content="...">
                m = System.Text.RegularExpressions.Regex.Match(html, @"<meta[^>]*property\s*=\s*[""']og:url[""'][^>]*content\s*=\s*[""']([^""']+)[""']", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (m.Success) return m.Groups[1].Value;
            }
            catch { }
            return fallbackUrl;
        }

        // Rewrite url(...) references in CSS to be absolute based on the stylesheet URL
        private string RewriteCssUrls(string cssContent, string cssUrl)
        {
            try
            {
                if (string.IsNullOrEmpty(cssContent) || string.IsNullOrEmpty(cssUrl)) return cssContent;
                var baseUri = new Uri(cssUrl);
                return System.Text.RegularExpressions.Regex.Replace(
                    cssContent,
                    "url\\(\\s*(['\\\"]?)([^'\\\")]+)\\1\\s*\\)",
                    m =>
                    {
                        var raw = m.Groups[2].Value.Trim();
                        if (raw.StartsWith("data:") || raw.StartsWith("http://") || raw.StartsWith("https://") || raw.StartsWith("//"))
                        {
                            return m.Value; // leave as-is
                        }
                        try
                        {
                            var resolved = new Uri(baseUri, raw).ToString();
                            return "url(" + resolved + ")";
                        }
                        catch { return m.Value; }
                    },
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            }
            catch { return cssContent; }
        }

        #endregion

        #region Chromium Event Handlers
        
        private async void ChromiumEngine_LoadingStateChanged(object sender, bool isLoading)
        {
            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                try
                {
                    _isNavigating = isLoading;
                    LoadingProgress.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
                    LoadingProgress.IsIndeterminate = isLoading;
                    RefreshIcon.Symbol = isLoading ? Symbol.Cancel : Symbol.Refresh;
                    StatusText.Text = isLoading ? "Loading..." : "Done";
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("Chromium loading state changed error: " + ex.Message);
                }
            });
        }

        private async void ChromiumEngine_NavigationCompleted(object sender, string url)
        {
            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                try
                {
                    AddressBar.Text = url;
                    SecurityIcon.Symbol = url.StartsWith("https://") ? Symbol.ProtectedDocument : Symbol.Globe;
                    // Update native-backed state
                    UpdateBackForwardEnabled();

                    // Reflect navigation in managed history when appropriate
                    if (!_suppressHistoryPush)
                    {
                        PushHistory(url);
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("Chromium navigation completed error: " + ex.Message);
                }
            });
        }

        private async void ChromiumEngine_PageTitleChanged(object sender, string title)
        {
            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                try
                {
                    _lastTitleChanged = DateTime.Now;
                    _currentPageTitle = !string.IsNullOrEmpty(title) ? title : "Untitled";
                    if (_currentTabIndex < _tabs.Count)
                    {
                        _tabs[_currentTabIndex].Title = _currentPageTitle;
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("Chromium page title changed error: " + ex.Message);
                }
            });
        }

        private void MainPage_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            // Ctrl+F to focus search box
            if (e.Key == Windows.System.VirtualKey.F && 
                (Windows.UI.Xaml.Window.Current.CoreWindow.GetKeyState(Windows.System.VirtualKey.Control) & 
                 Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down)
            {
                SearchBox.Focus(FocusState.Programmatic);
                e.Handled = true;
            }
        }
        
        private void SearchBox_GotFocus(object sender, RoutedEventArgs e)
        {
            // Highlight search box when focused
            if (SearchBoxBorder != null)
            {
                SearchBoxBorder.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 66, 133, 244));
                SearchBoxBorder.BorderThickness = new Thickness(2);
            }
        }

        private void SearchBox_LostFocus(object sender, RoutedEventArgs e)
        {
            // Return to normal border when focus lost
            if (SearchBoxBorder != null)
            {
                SearchBoxBorder.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 209, 213, 219));
                SearchBoxBorder.BorderThickness = new Thickness(1);
            }
        }

        #endregion

        #region Navigation Controls

        private async void BackButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // Prefer native back when available; otherwise use managed history
                if (_engine != null && _engine.CanNavigateBack && !ShouldUseManagedRenderer(AddressBar.Text))
                {
                    _engine.NavigateBack();
                }
                else if (_historyIndex > 0)
                {
                    _suppressHistoryPush = true;
                    try
                    {
                        _historyIndex--;
                        var url = _history[_historyIndex];
                        NavigateInternal(url, false);
                    }
                    finally { _suppressHistoryPush = false; }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Chromium back navigation failed: " + ex.Message);
            }
        }

        private async void ForwardButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_engine != null && _engine.CanNavigateForward && !ShouldUseManagedRenderer(AddressBar.Text))
                {
                    _engine.NavigateForward();
                }
                else if (_historyIndex >= 0 && _historyIndex < _history.Count - 1)
                {
                    _suppressHistoryPush = true;
                    try
                    {
                        _historyIndex++;
                        var url = _history[_historyIndex];
                        NavigateInternal(url, false);
                    }
                    finally { _suppressHistoryPush = false; }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Chromium forward navigation failed: " + ex.Message);
            }
        }

        private async void RefreshButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_engine != null)
                {
                    if (_isNavigating)
                    {
                        _engine.StopLoading();
                    }
                    else
                    {
                        _engine.RefreshPage();
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Chromium refresh failed: " + ex.Message);
            }
        }

        private void AddressBar_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                NavigateToUrl(AddressBar.Text);
            }
        }

        private void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                PerformSearch(SearchBox.Text);
            }
        }

        private void SearchButton_Click(object sender, RoutedEventArgs e)
        {
            PerformSearch(SearchBox.Text);
        }

        private void PerformSearch(string query)
        {
            if (string.IsNullOrWhiteSpace(query))
                return;

            try
            {
                string finalUrl = null;
                bool isUrl = IsUrl(query.Trim());
                
                if (isUrl)
                {
                    // Treat as URL - navigate directly
                    finalUrl = FormatUrl(query.Trim());
                    System.Diagnostics.Debug.WriteLine($"Navigating to URL: {finalUrl}");
                    StatusText.Text = $"🌐 Loading {finalUrl}...";
                }
                else
                {
                    // Treat as search query - use selected search engine
                    finalUrl = _searchEngine + Uri.EscapeDataString(query.Trim());
                    System.Diagnostics.Debug.WriteLine($"Searching for: {query}");
                    StatusText.Text = $"🔍 Searching for '{query}'...";
                }
                
                // Update address bar to show final URL
                // Clear search box for next input
                SearchBox.Text = "";
                NavigateInternal(finalUrl, true);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Navigation failed: " + ex.Message);
                StatusText.Text = "Navigation failed: " + ex.Message;
            }
        }

        private void Renderer_NavigateRequested(string url)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(url)) return;
                NavigateInternal(url.Trim(), true);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Renderer_NavigateRequested failed: " + ex.Message);
            }
        }

        private void NavigateInternal(string finalUrl, bool pushHistory)
        {
            if (string.IsNullOrWhiteSpace(finalUrl)) return;
            AddressBar.Text = finalUrl;

            // Update our managed history when requested
            if (pushHistory) PushHistory(finalUrl);

            // Drive native engine when available
            try { if (_engine != null) _engine.Navigate(finalUrl); } catch { }

            if (ShouldUseManagedRenderer(finalUrl))
            {
                BeginManagedRender(finalUrl);
            }
            else
            {
                try { if (ManagedRenderHost != null) ManagedRenderHost.Visibility = Visibility.Collapsed; } catch { }
                StartNavigationWatchdog(finalUrl);
            }
        }

        private void PushHistory(string url)
        {
            try
            {
                if (_suppressHistoryPush) return;
                if (_historyIndex >= 0 && _historyIndex < _history.Count && string.Equals(_history[_historyIndex], url, StringComparison.OrdinalIgnoreCase))
                    return;
                // If we navigated after going back, drop forward entries
                if (_historyIndex >= 0 && _historyIndex < _history.Count - 1)
                {
                    _history.RemoveRange(_historyIndex + 1, _history.Count - (_historyIndex + 1));
                }
                _history.Add(url);
                _historyIndex = _history.Count - 1;
                UpdateBackForwardEnabled();
            }
            catch { }
        }

        private void UpdateBackForwardEnabled()
        {
            try
            {
                bool canBackNative = _engine != null && _engine.CanNavigateBack;
                bool canForwardNative = _engine != null && _engine.CanNavigateForward;
                bool canBackManaged = _historyIndex > 0;
                bool canForwardManaged = _historyIndex >= 0 && _historyIndex < _history.Count - 1;
                if (BackButton != null) BackButton.IsEnabled = canBackNative || canBackManaged;
                if (ForwardButton != null) ForwardButton.IsEnabled = canForwardNative || canForwardManaged;
            }
            catch { }
        }

        private bool ShouldUseManagedRenderer(string url)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(url)) return true;
                var lower = url.ToLowerInvariant();
                if (lower.StartsWith("ms-appx:///") || lower.StartsWith("websites/") || lower.StartsWith("/websites/")) return true;
                // Prefer native for well-known JS-heavy sites
                if (lower.Contains("google.") || lower.Contains("youtube.com") || lower.Contains("x.com") || lower.Contains("twitter.com"))
                    return false;
                bool force = false;
                try { if (_localSettings.Values.ContainsKey("ForceManagedRenderer")) force = (bool)_localSettings.Values["ForceManagedRenderer"]; } catch { }
                if (force) return true;

                // If native engine is unavailable or a stub, use managed renderer
                try
                {
                    if (_engine == null) return true;
                    var engineName = _engine.GetType().Name ?? string.Empty;
                    if (engineName.IndexOf("Stub", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                }
                catch { return true; }

                // Otherwise, prefer native engine for live URLs
                return false;
            }
            catch { return true; }
        }

        private void StartNavigationWatchdog(string url)
        {
            try
            {
                if (_navWatchdog == null)
                {
                    _navWatchdog = new DispatcherTimer();
                    // JS-heavy sites (e.g., Google) need a bit longer to paint
                    _navWatchdog.Interval = TimeSpan.FromSeconds(7);
                    _navWatchdog.Tick += (s, e) =>
                    {
                        try
                        {
                            _navWatchdog.Stop();
                            // If still nothing visible and not explicitly using native-only, render via managed as safety.
                            // Be conservative: fallback only if we haven't seen a title change recently and progress is idle.
                            bool managedVisible = ManagedRenderHost != null && ManagedRenderHost.Visibility == Visibility.Visible;
                            var secondsSinceTitle = (DateTime.Now - _lastTitleChanged).TotalSeconds;
                            bool likelyStalled = secondsSinceTitle > 3 && LoadingProgress.Visibility == Visibility.Collapsed;
                            if (!managedVisible && likelyStalled && !ShouldUseManagedRenderer(AddressBar.Text))
                            {
                                BeginManagedRender(AddressBar.Text);
                                StatusText.Text = "Fallback render (native not visible)";
                            }
                        }
                        catch { }
                    };
                }
                _navWatchdog.Stop();
                _navWatchdog.Start();
            }
            catch { }
        }
        
        private bool IsUrl(string input)
        {
            // Check if input looks like a URL
            if (string.IsNullOrWhiteSpace(input))
                return false;
                
            // Clean up the input
            input = input.Trim().ToLower();
                
            // Already has protocol
            if (input.StartsWith("http://") || input.StartsWith("https://") || 
                input.StartsWith("ftp://") || input.StartsWith("file://"))
                return true;
                
            // Contains domain-like patterns
            if (input.Contains("."))
            {
                // Remove common URL paths/parameters for TLD checking
                string domain = input.Split('/')[0].Split('?')[0].Split('#')[0];
                string[] parts = domain.Split('.');
                
                if (parts.Length >= 2)
                {
                    string lastPart = parts[parts.Length - 1];
                    
                    // Comprehensive TLD list
                    string[] commonTlds = {
                        "com", "org", "net", "edu", "gov", "mil", "int", "io", "co",
                        "uk", "us", "ca", "de", "fr", "jp", "cn", "au", "in", "br",
                        "ru", "it", "es", "nl", "se", "no", "dk", "fi", "be", "ch",
                        "at", "pl", "cz", "hu", "ro", "bg", "hr", "si", "sk", "lt",
                        "lv", "ee", "ie", "pt", "gr", "cy", "mt", "lu", "is", "li",
                        "ad", "mc", "sm", "va", "tv", "cc", "me", "ly", "tk", "ml",
                        "ga", "cf", "biz", "info", "name", "pro", "mobi", "tel",
                        "travel", "museum", "aero", "coop", "jobs", "post", "xxx",
                        "asia", "cat", "app", "dev", "tech", "online", "site", "website"
                    };
                    
                    // Check against known TLDs
                    foreach (string tld in commonTlds)
                    {
                        if (lastPart == tld)
                            return true;
                    }
                    
                    // Also check for 2-3 character TLDs (country codes)
                    if (lastPart.Length >= 2 && lastPart.Length <= 3 && 
                        !lastPart.Contains(" ") && System.Text.RegularExpressions.Regex.IsMatch(lastPart, "^[a-z]+$"))
                    {
                        return true;
                    }
                }
            }
            
            // Contains IP address pattern (IPv4)
            if (System.Text.RegularExpressions.Regex.IsMatch(input, @"^\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}(:\d+)?(/.*)?$"))
                return true;
            
            // Contains localhost patterns
            if (input.StartsWith("localhost") || input.StartsWith("127.0.0.1") || 
                input.StartsWith("0.0.0.0") || input.StartsWith("::1"))
                return true;
                
            return false;
        }
        
        private string FormatUrl(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
                return input;
                
            // Already has protocol
            if (input.StartsWith("http://") || input.StartsWith("https://"))
                return input;
                
            // Add HTTPS protocol
            return "https://" + input;
        }

        private void NavigateToUrl(string input)
        {
            if (string.IsNullOrEmpty(input))
                return;

            try
            {
                string finalUrl = null;
                bool isUrl = IsUrl(input.Trim());
                var raw = input.Trim();
                // Map simple local paths to packaged content
                if (!isUrl)
                {
                    if (raw.StartsWith("ms-appx:///", StringComparison.OrdinalIgnoreCase))
                    {
                        finalUrl = raw;
                        isUrl = true;
                    }
                    else if (raw.StartsWith("websites/", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("/websites/", StringComparison.OrdinalIgnoreCase))
                    {
                        var relative = raw.TrimStart('/');
                        finalUrl = "ms-appx:///" + relative.Replace("\\", "/");
                        isUrl = true;
                    }
                    else if (raw.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || raw.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
                    {
                        // Assume it's inside websites folder
                        finalUrl = "ms-appx:///websites/" + raw.Replace("\\", "/");
                        isUrl = true;
                    }
                    else
                    {
                        finalUrl = null; // continue with URL/search logic
                    }
                }
                
                if (isUrl)
                {
                    // Treat as URL - navigate directly
                    if (string.IsNullOrEmpty(finalUrl))
                    {
                        finalUrl = FormatUrl(raw);
                    }
                    System.Diagnostics.Debug.WriteLine($"Address bar navigating to URL: {finalUrl}");
                    StatusText.Text = $"🌐 Loading {finalUrl}...";
                }
                else
                {
                    // Treat as search query - use selected search engine
                    finalUrl = _searchEngine + Uri.EscapeDataString(input.Trim());
                    System.Diagnostics.Debug.WriteLine($"Address bar searching for: {input}");
                    StatusText.Text = $"🔍 Searching for '{input}'...";
                }

                NavigateInternal(finalUrl, true);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Navigation failed: " + ex.Message);
                StatusText.Text = "Navigation failed: " + ex.Message;
            }
        }

        #endregion

        #region Menu Actions

        private void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            Frame.Navigate(typeof(SettingsPage));
        }

        private void BookmarkButton_Click(object sender, RoutedEventArgs e)
        {
            // Add current page to bookmarks (persist to LocalFolder as JSON)
            try
            {
                string title = GetCurrentPageTitle();
                string url = AddressBar.Text;
                AddBookmarkAsync(title, url);
                StatusText.Text = "Bookmark added: " + title;
            }
            catch { }
        }

        private void TabsButton_Click(object sender, RoutedEventArgs e)
        {
            // TODO: Implement tabs management
            StatusText.Text = "Tabs management coming soon...";
        }

        private void MenuButton_Click(object sender, RoutedEventArgs e)
        {
            // Basic menu actions: Open in external browser
            try
            {
                var currentUrl = AddressBar.Text;
                if (!string.IsNullOrWhiteSpace(currentUrl))
                {
                    var _ = Launcher.LaunchUriAsync(new Uri(currentUrl));
                    StatusText.Text = "Opening in system browser...";
                }
            }
            catch (Exception ex)
            {
                StatusText.Text = "Unable to open externally: " + ex.Message;
            }
        }

        private void RetryButton_Click(object sender, RoutedEventArgs e)
        {
            // Retry loading current page
            try
            {
                string currentUrl = AddressBar.Text;
                if (!string.IsNullOrEmpty(currentUrl))
                {
                    NavigateToUrl(currentUrl);
                }
                else
                {
                    NavigateToUrl(_defaultHomepage);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Retry failed: " + ex.Message);
            }
        }

        #endregion

        #region Navigation and Lifecycle

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            HardwareButtons.BackPressed += HardwareButtons_BackPressed;
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            HardwareButtons.BackPressed -= HardwareButtons_BackPressed;
            
            // Dispose browser engine when navigating away
            if (_engine != null)
            {
                try
                {
                    _engine.StopLoading();
                    _engine.Dispose();
                    _engine = null;
                }
                catch { }
            }
        }

        private void HardwareButtons_BackPressed(object sender, BackPressedEventArgs e)
        {
            if (_engine != null && _engine.CanNavigateBack)
            {
                e.Handled = true;
                _engine.NavigateBack();
            }
        }

        #endregion
    }

    #region Helper Classes

    public class TabInfo
    {
        public string Title { get; set; }
        public string Url { get; set; }
    }

    #endregion

    #region Bookmarks Persistence
    public partial class MainPage
    {
        private async void AddBookmarkAsync(string title, string url)
        {
            try
            {
                var folder = ApplicationData.Current.LocalFolder;
                var file = await folder.CreateFileAsync("bookmarks.json", CreationCollisionOption.OpenIfExists);
                string json = await Windows.Storage.FileIO.ReadTextAsync(file);
                JsonArray arr;
                if (!string.IsNullOrWhiteSpace(json) && JsonArray.TryParse(json, out arr))
                {
                    // parsed successfully
                }
                else
                {
                    arr = new JsonArray();
                }
                var obj = new JsonObject();
                obj["Title"] = JsonValue.CreateStringValue(title ?? "");
                obj["Url"] = JsonValue.CreateStringValue(url ?? "");
                obj["AddedAt"] = JsonValue.CreateStringValue(DateTime.UtcNow.ToString("o"));
                arr.Add(obj);
                await Windows.Storage.FileIO.WriteTextAsync(file, arr.Stringify());
            }
            catch { }
        }
    }

    // BookmarkItem class retained for future typed usage if needed
    public class BookmarkItem
    {
        public string Title { get; set; }
        public string Url { get; set; }
        public DateTime AddedAt { get; set; }
    }
    #endregion
}


