using System;
using System.Runtime.InteropServices;
using Windows.UI.Xaml.Controls;

namespace BrowserCore
{
    /// <summary>
    /// Native Chromium Engine Integration
    /// Provides modern Chromium browsing capabilities via CEF
    /// </summary>
    public class ChromiumEngine : IBrowserEngine
    {
        #region Native Interop

        [DllImport("ChromiumWrapper.dll", EntryPoint = "InitializeChromium", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern int InitializeChromium();

        [DllImport("ChromiumWrapper.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void ShutdownChromium();

        [DllImport("ChromiumWrapper.dll", EntryPoint = "CreateBrowser", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern int CreateBrowser(IntPtr parentHwnd, [MarshalAs(UnmanagedType.LPStr)] string url);

        [DllImport("ChromiumWrapper.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void NavigateToUrl([MarshalAs(UnmanagedType.LPStr)] string url);

        [DllImport("ChromiumWrapper.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void GoBack();

        [DllImport("ChromiumWrapper.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void GoForward();

        [DllImport("ChromiumWrapper.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void Refresh();

        [DllImport("ChromiumWrapper.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "Stop")]
        private static extern void StopBrowser();

        public void Stop()
        {
            try
            {
                StopBrowser();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Stop failed: " + ex.Message);
            }
        }

        [DllImport("ChromiumWrapper.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int CanGoBack();

        [DllImport("ChromiumWrapper.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int CanGoForward();

        [DllImport("ChromiumWrapper.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void SetSize(int width, int height);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void NavigationCallback([MarshalAs(UnmanagedType.LPStr)] string url);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void TitleCallback([MarshalAs(UnmanagedType.LPStr)] string title);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void LoadingCallback(int isLoading);

        [DllImport("ChromiumWrapper.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void SetNavigationCallback(NavigationCallback callback);

        [DllImport("ChromiumWrapper.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void SetTitleCallback(TitleCallback callback);

        [DllImport("ChromiumWrapper.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void SetLoadingCallback(LoadingCallback callback);

        #endregion

        #region Events

        public event EventHandler<string> NavigationCompleted;
        public event EventHandler<string> TitleChanged;
        public event EventHandler<bool> LoadingStateChanged;

        #endregion

        #region Private Fields

        private bool _isInitialized = false;
        private bool _disposed = false;
        private IntPtr _parentHandle;
        private NavigationCallback _navigationCallback;
        private TitleCallback _titleCallback;
        private LoadingCallback _loadingCallback;

        #endregion

        #region Constructor

        public ChromiumEngine()
        {
            // Keep callback delegates alive
            _navigationCallback = OnNavigationCallback;
            _titleCallback = OnTitleCallback;
            _loadingCallback = OnLoadingCallback;
        }

        #endregion

        #region Public Methods

        /// <summary>
        /// Initialize Chromium engine
        /// </summary>
        public bool Initialize()
        {
            if (_isInitialized)
                return true;

            try
            {
                // Try to call a simple function first to test DLL loading
                System.Diagnostics.Debug.WriteLine("Attempting to load ChromiumWrapper.dll...");
                
                int result = InitializeChromium();
                System.Diagnostics.Debug.WriteLine("InitializeChromium returned: " + result);
                
                if (result == 1)
                {
                    _isInitialized = true;
                    
                    // Set up callbacks
                    SetNavigationCallback(_navigationCallback);
                    SetTitleCallback(_titleCallback);
                    SetLoadingCallback(_loadingCallback);
                    
                    System.Diagnostics.Debug.WriteLine("Chromium engine initialized successfully!");
                    return true;
                }
                else
                {
                    System.Diagnostics.Debug.WriteLine("InitializeChromium failed with result: " + result);
                }
            }
            catch (DllNotFoundException dllEx)
            {
                System.Diagnostics.Debug.WriteLine("DLL not found: " + dllEx.Message);
                System.Diagnostics.Debug.WriteLine("Make sure ChromiumWrapper.dll is in the app package");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Failed to initialize Chromium: " + ex.Message);
                System.Diagnostics.Debug.WriteLine("Exception type: " + ex.GetType().Name);
            }

            return false;
        }

        /// <summary>
        /// Create browser instance with parent window handle
        /// </summary>
        public bool CreateBrowserInstance(IntPtr parentHandle, string initialUrl = "https://www.google.com")
        {
            if (!_isInitialized)
            {
                throw new InvalidOperationException("Chromium engine not initialized");
            }

            _parentHandle = parentHandle;
            
            try
            {
                int result = CreateBrowser(parentHandle, initialUrl);
                return result == 1;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Failed to create browser: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Navigate to specified URL
        /// </summary>
        public void Navigate(string url)
        {
            if (string.IsNullOrEmpty(url))
                return;

            try
            {
                NavigateToUrl(url);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Navigation failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Navigate back in history
        /// </summary>
        public void NavigateBack()
        {
            try
            {
                GoBack();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Navigate back failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Navigate forward in history
        /// </summary>
        public void NavigateForward()
        {
            try
            {
                GoForward();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Navigate forward failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Refresh current page
        /// </summary>
        public void RefreshPage()
        {
            try
            {
                Refresh();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Refresh failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Stop loading current page
        /// </summary>
        public void StopLoading()
        {
            try
            {
                Stop();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Stop loading failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Check if can navigate back
        /// </summary>
        public bool CanNavigateBack
        {
            get
            {
                try
                {
                    return CanGoBack() == 1;
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// Check if can navigate forward
        /// </summary>
        public bool CanNavigateForward
        {
            get
            {
                try
                {
                    return CanGoForward() == 1;
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// Resize browser window
        /// </summary>
        public void ResizeBrowser(int width, int height)
        {
            try
            {
                SetSize(width, height);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Resize failed: " + ex.Message);
            }
        }

        #endregion

        #region Private Callback Methods

        private void OnNavigationCallback(string url)
        {
            NavigationCompleted?.Invoke(this, url);
        }

        private void OnTitleCallback(string title)
        {
            TitleChanged?.Invoke(this, title);
        }

        private void OnLoadingCallback(int isLoading)
        {
            LoadingStateChanged?.Invoke(this, isLoading == 1);
        }

        #endregion

        #region IDisposable Implementation

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                if (disposing)
                {
                    // Dispose managed resources
                }

                if (_isInitialized)
                {
                    try
                    {
                        ShutdownChromium();
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine("Chromium shutdown error: " + ex.Message);
                    }
                    
                    _isInitialized = false;
                }

                _disposed = true;
            }
        }

        #endregion
    }
}