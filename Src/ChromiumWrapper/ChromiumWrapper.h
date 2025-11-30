#pragma once

#include "cef_app.h"
#include "cef_browser.h"
#include "cef_client.h"
#include "cef_browser_process_handler.h"

// CEF Browser Client for handling browser events
class SimpleBrowserClient : public CefClient,
                          public CefDisplayHandler,
                          public CefLifeSpanHandler,
                          public CefLoadHandler {
public:
    SimpleBrowserClient();
    ~SimpleBrowserClient();

    // CefClient methods
    virtual CefRefPtr<CefDisplayHandler> GetDisplayHandler() override {
        return this;
    }
    virtual CefRefPtr<CefLifeSpanHandler> GetLifeSpanHandler() override {
        return this;
    }
    virtual CefRefPtr<CefLoadHandler> GetLoadHandler() override {
        return this;
    }

    // CefDisplayHandler methods
    virtual void OnTitleChange(CefRefPtr<CefBrowser> browser,
                              const CefString& title) override;
    virtual void OnAddressChange(CefRefPtr<CefBrowser> browser,
                                CefRefPtr<CefFrame> frame,
                                const CefString& url) override;

    // CefLifeSpanHandler methods
    virtual void OnAfterCreated(CefRefPtr<CefBrowser> browser) override;
    virtual bool DoClose(CefRefPtr<CefBrowser> browser) override;
    virtual void OnBeforeClose(CefRefPtr<CefBrowser> browser) override;

    // CefLoadHandler methods
    virtual void OnLoadStart(CefRefPtr<CefBrowser> browser,
                           CefRefPtr<CefFrame> frame,
                           TransitionType transition_type) override;
    virtual void OnLoadEnd(CefRefPtr<CefBrowser> browser,
                          CefRefPtr<CefFrame> frame,
                          int httpStatusCode) override;
    virtual void OnLoadError(CefRefPtr<CefBrowser> browser,
                           CefRefPtr<CefFrame> frame,
                           ErrorCode errorCode,
                           const CefString& errorText,
                           const CefString& failedUrl) override;

    // Browser reference
    CefRefPtr<CefBrowser> GetBrowser() { return browser_; }
    void SetBrowser(CefRefPtr<CefBrowser> browser) { browser_ = browser; }

    // Callbacks for C# interop
    void SetNavigationCallback(void(*callback)(const char*));
    void SetLoadingCallback(void(*callback)(bool));
    void SetTitleCallback(void(*callback)(const char*));

private:
    CefRefPtr<CefBrowser> browser_;
    
    // Callback function pointers for C# interop
    void(*navigation_callback_)(const char*);
    void(*loading_callback_)(bool);
    void(*title_callback_)(const char*);

    IMPLEMENT_REFCOUNTING(SimpleBrowserClient);
};

// CEF Application class
class SimpleApp : public CefApp, public CefBrowserProcessHandler {
public:
    SimpleApp();

    // CefApp methods
    virtual CefRefPtr<CefBrowserProcessHandler> GetBrowserProcessHandler() override {
        return this;
    }

    // CefBrowserProcessHandler methods
    virtual void OnContextInitialized() override;

private:
    IMPLEMENT_REFCOUNTING(SimpleApp);
};

// C-style interface for P/Invoke from C#
extern "C" {
    __declspec(dllexport) int InitializeChromium();
    __declspec(dllexport) void ShutdownChromium();
    __declspec(dllexport) int CreateBrowser(HWND parent_hwnd, const char* url);
    __declspec(dllexport) void NavigateToUrl(const char* url);
    __declspec(dllexport) void GoBack();
    __declspec(dllexport) void GoForward();
    __declspec(dllexport) void Refresh();
    __declspec(dllexport) void Stop();
    __declspec(dllexport) int CanGoBack();
    __declspec(dllexport) int CanGoForward();
    __declspec(dllexport) void SetSize(int width, int height);
    __declspec(dllexport) void SetNavigationCallback(void(*callback)(const char*));
    __declspec(dllexport) void SetLoadingCallback(void(*callback)(bool));
    __declspec(dllexport) void SetTitleCallback(void(*callback)(const char*));
}