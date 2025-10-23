using System;
using Windows.UI.Core;
using Windows.UI.Xaml.Controls;

namespace BrowserCore
{
    public class WebViewEngine : IBrowserEngine
    {
        private readonly WebView _webView;
        private bool _initialized;

        public event EventHandler<string> NavigationCompleted;
        public event EventHandler<string> TitleChanged;
        public event EventHandler<bool> LoadingStateChanged;

        public WebViewEngine(WebView webView)
        {
            if (webView == null)
            {
                throw new ArgumentNullException("webView");
            }
            _webView = webView;
        }

        public bool Initialize()
        {
            if (_initialized) return true;

            try
            {
                // Wire events
                _webView.NavigationStarting += (s, e) =>
                {
                    try { LoadingStateChanged?.Invoke(this, true); } catch { }
                };
                _webView.NavigationCompleted += (s, e) =>
                {
                    try
                    {
                        LoadingStateChanged?.Invoke(this, false);
                        NavigationCompleted?.Invoke(this, _webView.Source != null ? _webView.Source.ToString() : string.Empty);
                        // Best-effort to get document title
                        TryUpdateTitle();
                    }
                    catch { }
                };

                _initialized = true;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public bool CreateBrowserInstance(IntPtr parentHandle, string initialUrl = "https://www.google.com")
        {
            try
            {
                _webView.Visibility = Windows.UI.Xaml.Visibility.Visible;
                if (!string.IsNullOrEmpty(initialUrl))
                {
                    Navigate(initialUrl);
                }
                return true;
            }
            catch { return false; }
        }

        public void Navigate(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            try
            {
                var safeUrl = url;
                if (!safeUrl.StartsWith("http://") && !safeUrl.StartsWith("https://") && !safeUrl.StartsWith("file://"))
                {
                    safeUrl = "https://" + safeUrl;
                }
                _webView.Navigate(new Uri(safeUrl));
            }
            catch { }
        }

        public void NavigateBack()
        {
            try { if (_webView.CanGoBack) _webView.GoBack(); } catch { }
        }

        public void NavigateForward()
        {
            try { if (_webView.CanGoForward) _webView.GoForward(); } catch { }
        }

        public void RefreshPage()
        {
            try { _webView.Refresh(); } catch { }
        }

        public void StopLoading()
        {
            try { _webView.Stop(); } catch { }
        }

        public bool CanNavigateBack
        {
            get { try { return _webView.CanGoBack; } catch { return false; } }
        }

        public bool CanNavigateForward
        {
            get { try { return _webView.CanGoForward; } catch { return false; } }
        }

        public void ResizeBrowser(int width, int height)
        {
            // WebView auto-stretches in XAML layout; nothing needed here
        }

        public void Dispose()
        {
            // No unmanaged resources; allow GC to collect the WebView when page unloads
        }

        private void TryUpdateTitle()
        {
            try
            {
                // Attempt to read document.title
                var title = _webView.InvokeScript("eval", new string[] { "document && document.title ? document.title : ''" });
                if (!string.IsNullOrEmpty(title))
                {
                    TitleChanged?.Invoke(this, title);
                }
            }
            catch { /* Cross-domain or timing issues; ignore */ }
        }
    }
}
