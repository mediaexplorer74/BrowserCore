using System;

namespace BrowserCore
{
    public interface IBrowserEngine : IDisposable
    {
        // Events
        event EventHandler<string> NavigationCompleted;
        event EventHandler<string> TitleChanged;
        event EventHandler<bool> LoadingStateChanged;

        // Lifecycle
        bool Initialize();
        bool CreateBrowserInstance(IntPtr parentHandle, string initialUrl = "https://www.google.com");

        // Navigation
        void Navigate(string url);
        void NavigateBack();
        void NavigateForward();
        void RefreshPage();
        void StopLoading();

        // State
        bool CanNavigateBack { get; }
        bool CanNavigateForward { get; }

        // Layout
        void ResizeBrowser(int width, int height);
    }
}
