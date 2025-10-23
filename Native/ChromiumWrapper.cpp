#include "ChromiumWrapper.h"
#include <windows.h>
#include <string>

// Conditional compilation for ARM - CEF not available on ARM Windows Phone
#if !defined(_M_ARM) && !defined(__arm__)
#include "include/cef_sandbox_win.h"
#define USE_CEF 1
#else 
#define USE_CEF 0
#endif

#if USE_CEF
// Global variables (CEF-enabled platforms)
CefRefPtr<SimpleApp> app;
CefRefPtr<SimpleBrowserClient> client;
CefRefPtr<CefBrowser> browser;
#else
// Stub variables for ARM (CEF not available)
void* app = nullptr;
void* client = nullptr;
void* browser = nullptr;
#endif

// SimpleBrowserClient Implementation
SimpleBrowserClient::SimpleBrowserClient() 
    : navigation_callback_(nullptr), 
      loading_callback_(nullptr),
      title_callback_(nullptr) {
}

SimpleBrowserClient::~SimpleBrowserClient() {
}

void SimpleBrowserClient::OnTitleChange(CefRefPtr<CefBrowser> browser,
                                       const CefString& title) {
    if (title_callback_) {
        title_callback_(title.ToString().c_str());
    }
}

void SimpleBrowserClient::OnAddressChange(CefRefPtr<CefBrowser> browser,
                                         CefRefPtr<CefFrame> frame,
                                         const CefString& url) {
    if (navigation_callback_) {
        navigation_callback_(url.ToString().c_str());
    }
}

void SimpleBrowserClient::OnAfterCreated(CefRefPtr<CefBrowser> browser) {
    browser_ = browser;
    ::browser = browser;  // Set global reference
}

bool SimpleBrowserClient::DoClose(CefRefPtr<CefBrowser> browser) {
    return false;
}

void SimpleBrowserClient::OnBeforeClose(CefRefPtr<CefBrowser> browser) {
    browser_ = nullptr;
    ::browser = nullptr;
}

void SimpleBrowserClient::OnLoadStart(CefRefPtr<CefBrowser> browser,
                                     CefRefPtr<CefFrame> frame,
                                     TransitionType transition_type) {
    if (loading_callback_) {
        loading_callback_(true);
    }
}

void SimpleBrowserClient::OnLoadEnd(CefRefPtr<CefBrowser> browser,
                                   CefRefPtr<CefFrame> frame,
                                   int httpStatusCode) {
    if (loading_callback_) {
        loading_callback_(false);
    }
}

void SimpleBrowserClient::OnLoadError(CefRefPtr<CefBrowser> browser,
                                     CefRefPtr<CefFrame> frame,
                                     ErrorCode errorCode,
                                     const CefString& errorText,
                                     const CefString& failedUrl) {
    // Handle load errors
    if (loading_callback_) {
        loading_callback_(false);
    }
}

void SimpleBrowserClient::SetNavigationCallback(void(*callback)(const char*)) {
    navigation_callback_ = callback;
}

void SimpleBrowserClient::SetLoadingCallback(void(*callback)(bool)) {
    loading_callback_ = callback;
}

void SimpleBrowserClient::SetTitleCallback(void(*callback)(const char*)) {
    title_callback_ = callback;
}

// SimpleApp Implementation
SimpleApp::SimpleApp() {
}

void SimpleApp::OnContextInitialized() {
    // CEF is now initialized
}

// C-style interface implementation
extern "C" {

int InitializeChromium() {
    // CEF main arguments
    CefMainArgs main_args(GetModuleHandle(nullptr));
    
    // CEF settings
    CefSettings settings;
    settings.no_sandbox = true;
    settings.multi_threaded_message_loop = false;
    
    // Set log level
    settings.log_severity = LOGSEVERITY_WARNING;
    
    // Set user agent to modern Chrome
    CefString(&settings.user_agent) = 
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/91.0.4472.124 Safari/537.36 ChromiumBrowser/1.0";
    
    // Create application instance
    app = new SimpleApp();
    
    // Initialize CEF
    if (!CefInitialize(main_args, settings, app.get(), nullptr)) {
        return 0; // Failed
    }
    
    return 1; // Success
}

void ShutdownChromium() {
    // Close browser if it exists
    if (browser) {
        browser->GetHost()->CloseBrowser(true);
        browser = nullptr;
    }
    
    // Shutdown CEF
    CefShutdown();
}

int CreateBrowser(HWND parent_hwnd, const char* url) {
    if (!parent_hwnd || !url) {
        return 0;
    }
    
    // Create browser client
    client = new SimpleBrowserClient();
    
    // Browser window info
    CefWindowInfo window_info;
    window_info.SetAsChild(parent_hwnd, CefRect(0, 0, 800, 600));
    
    // Browser settings
    CefBrowserSettings browser_settings;
    browser_settings.javascript = STATE_ENABLED;
    browser_settings.javascript_close_windows = STATE_DISABLED;
    browser_settings.javascript_access_clipboard = STATE_DISABLED;
    
    // Create the browser
    bool result = CefBrowserHost::CreateBrowser(
        window_info,
        client.get(),
        CefString(url),
        browser_settings,
        nullptr,
        nullptr
    );
    
    return result ? 1 : 0;
}

void NavigateToUrl(const char* url) {
    if (browser && url) {
        browser->GetMainFrame()->LoadURL(CefString(url));
    }
}

void GoBack() {
    if (browser && browser->CanGoBack()) {
        browser->GoBack();
    }
}

void GoForward() {
    if (browser && browser->CanGoForward()) {
        browser->GoForward();
    }
}

void Refresh() {
    if (browser) {
        browser->Reload();
    }
}

void Stop() {
    if (browser) {
        browser->StopLoad();
    }
}

int CanGoBack() {
    return (browser && browser->CanGoBack()) ? 1 : 0;
}

int CanGoForward() {
    return (browser && browser->CanGoForward()) ? 1 : 0;
}

void SetSize(int width, int height) {
    if (browser) {
        HWND hwnd = browser->GetHost()->GetWindowHandle();
        if (hwnd) {
            SetWindowPos(hwnd, nullptr, 0, 0, width, height, 
                        SWP_NOZORDER | SWP_NOACTIVATE);
        }
    }
}

void SetNavigationCallback(void(*callback)(const char*)) {
    if (client) {
        client->SetNavigationCallback(callback);
    }
}

void SetLoadingCallback(void(*callback)(bool)) {
    if (client) {
        client->SetLoadingCallback(callback);
    }
}

void SetTitleCallback(void(*callback)(const char*)) {
    if (client) {
        client->SetTitleCallback(callback);
    }
}

} // extern "C"