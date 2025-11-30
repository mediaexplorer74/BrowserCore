#include <windows.h>

// Simple stub implementation without CEF dependencies
// This allows testing P/Invoke integration before adding full CEF support

// Callback function pointers
typedef void (*NavigationCallback)(const char* url);
typedef void (*TitleCallback)(const char* title);
typedef void (*LoadingCallback)(int isLoading);

static NavigationCallback g_navigationCallback = nullptr;
static TitleCallback g_titleCallback = nullptr;
static LoadingCallback g_loadingCallback = nullptr;

extern "C" {

__declspec(dllexport) int InitializeChromium()
{
    // Simulate successful initialization
    // In real implementation, this would initialize CEF
    return 1;
}

__declspec(dllexport) void ShutdownChromium()
{
    // Cleanup - nothing to do in stub version
}

__declspec(dllexport) int CreateBrowser(void* parentHwnd, const char* url)
{
    // Simulate browser creation and trigger callbacks
    if (g_navigationCallback) {
        g_navigationCallback(url ? url : "about:blank");
    }
    if (g_titleCallback) {
        g_titleCallback("BrowserCore - Chromium Ready");
    }
    if (g_loadingCallback) {
        g_loadingCallback(0); // Not loading
    }
    return 1;
}

__declspec(dllexport) void NavigateToUrl(const char* url)
{
    // Simulate navigation
    if (g_navigationCallback && url) {
        g_navigationCallback(url);
    }
    if (g_titleCallback) {
        g_titleCallback("Loading...");
    }
}

__declspec(dllexport) void GoBack()
{
    // Stub - would navigate back
}

__declspec(dllexport) void GoForward()
{
    // Stub - would navigate forward
}

__declspec(dllexport) void Refresh()
{
    // Stub - would refresh page
}

__declspec(dllexport) void Stop()
{
    // Stub - would stop loading
}

__declspec(dllexport) int CanGoBack()
{
    // Stub - return false for now
    return 0;
}

__declspec(dllexport) int CanGoForward()
{
    // Stub - return false for now  
    return 0;
}

__declspec(dllexport) void SetSize(int width, int height)
{
    // Stub - would resize browser
}

// Callback setters
__declspec(dllexport) void SetNavigationCallback(NavigationCallback callback)
{
    g_navigationCallback = callback;
}

__declspec(dllexport) void SetTitleCallback(TitleCallback callback)
{
    g_titleCallback = callback;
}

__declspec(dllexport) void SetLoadingCallback(LoadingCallback callback)
{
    g_loadingCallback = callback;
}

} // extern "C"

// DLL Entry Point
BOOL APIENTRY DllMain(HMODULE hModule, DWORD ul_reason_for_call, LPVOID lpReserved)
{
    switch (ul_reason_for_call)
    {
    case DLL_PROCESS_ATTACH:
        break;
    case DLL_THREAD_ATTACH:
        break;
    case DLL_THREAD_DETACH:
        break;
    case DLL_PROCESS_DETACH:
        break;
    }
    return TRUE;
}