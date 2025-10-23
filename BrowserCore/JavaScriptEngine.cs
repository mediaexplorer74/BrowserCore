using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.Web.Http;
using Windows.Networking.Sockets;
using Windows.Storage;

namespace BrowserCore
{
    /// <summary>
    /// JavaScript Engine for executing JavaScript code in web pages
    /// Provides Chromium-like JavaScript execution capabilities
    /// </summary>
    public class JavaScriptEngine
    {
        #region Fields
        private Dictionary<string, object> _globalVariables;
        private Dictionary<string, Func<object[], object>> _globalFunctions;
        private WebRenderingEngine _renderingEngine;
        private Canvas _renderCanvas;
        private StringBuilder _consoleOutput;
        private List<string> _loadedScripts;
        private Dictionary<string, object> _domElements;
        #endregion

        #region Events
        public event EventHandler<string> ConsoleLog;
        public event EventHandler<string> ScriptError;
        public event EventHandler DOMContentLoaded;
        #endregion

        #region Constructor
        public JavaScriptEngine(WebRenderingEngine renderingEngine, Canvas renderCanvas)
        {
            _renderingEngine = renderingEngine;
            _renderCanvas = renderCanvas;
            _globalVariables = new Dictionary<string, object>();
            _globalFunctions = new Dictionary<string, Func<object[], object>>();
            _consoleOutput = new StringBuilder();
            _loadedScripts = new List<string>();
            _domElements = new Dictionary<string, object>();
            
            InitializeBuiltInObjects();
        }
        #endregion

        #region Public Methods
        
        /// <summary>
        /// Execute JavaScript code with Chromium-like behavior
        /// </summary>
        public object ExecuteScript(string script)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(script))
                    return null;

                // Clean and prepare script
                script = script.Trim();
                
                // Handle common JavaScript patterns
                var result = ProcessJavaScriptStatements(script);
                
                return result;
            }
            catch (Exception ex)
            {
                LogError($"JavaScript Error: {ex.Message}");
                ScriptError?.Invoke(this, $"Error executing script: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Process inline scripts from HTML content
        /// </summary>
        public void ProcessInlineScripts(string html)
        {
            try
            {
                // Extract and execute script tags
                var scriptPattern = @"<script[^>]*>(.*?)</script>";
                var matches = Regex.Matches(html, scriptPattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);

                foreach (Match match in matches)
                {
                    var scriptContent = match.Groups[1].Value;
                    if (!string.IsNullOrWhiteSpace(scriptContent))
                    {
                        ExecuteScript(scriptContent);
                    }
                }

                // Process event handlers
                ProcessEventHandlers(html);
                
                // Trigger DOMContentLoaded
                DOMContentLoaded?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                LogError($"Error processing inline scripts: {ex.Message}");
            }
        }

        /// <summary>
        /// Execute AJAX requests like Chromium
        /// </summary>
        public async Task<string> ExecuteAJAX(string url, string method = "GET", string data = null)
        {
            try
            {
                using (var client = new HttpClient())
                {
                    // Apply User-Agent override from settings if available
                    try
                    {
                        var settings = ApplicationData.Current.LocalSettings;
                        var ua = settings.Values.ContainsKey("UserAgent") ? (settings.Values["UserAgent"] as string) : null;
                        if (!string.IsNullOrWhiteSpace(ua))
                        {
                            client.DefaultRequestHeaders.Add("User-Agent", ua);
                        }
                    }
                    catch {}
                    HttpResponseMessage response;
                    
                    if (method.ToUpper() == "POST" && !string.IsNullOrEmpty(data))
                    {
                        var content = new HttpStringContent(data);
                        response = await client.PostAsync(new Uri(url), content);
                    }
                    else
                    {
                        response = await client.GetAsync(new Uri(url));
                    }

                    var result = await response.Content.ReadAsStringAsync();
                    LogConsole($"AJAX {method} {url} - Status: {response.StatusCode}");
                    return result;
                }
            }
            catch (Exception ex)
            {
                LogError($"AJAX Error: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Execute AJAX requests with CORS and modern cookie support for ChatGPT compatibility
        /// </summary>
        public async Task<string> ExecuteAJAXWithCORS(string url, string method = "GET", string data = null, Dictionary<string, string> headers = null)
        {
            try
            {
                using (var client = new HttpClient())
                {
                    // Set modern user agent for ChatGPT compatibility
                    try
                    {
                        var settings = ApplicationData.Current.LocalSettings;
                        var ua = settings.Values.ContainsKey("UserAgent") ? (settings.Values["UserAgent"] as string) : null;
                        client.DefaultRequestHeaders.Add("User-Agent", string.IsNullOrWhiteSpace(ua) ?
                            "Mozilla/5.0 (Windows Phone 8.1; ARM; Trident/7.0; Touch; rv:11.0) like Gecko BrowserCore/1.0" : ua);
                    }
                    catch { }

                    // Add custom headers
                    if (headers != null)
                    {
                        foreach (var header in headers)
                        {
                            try
                            {
                                if (header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                                {
                                    // Content-Type is set on the content, not the request
                                    continue;
                                }
                                client.DefaultRequestHeaders.Add(header.Key, header.Value);
                            }
                            catch (Exception ex)
                            {
                                LogError($"Failed to add header {header.Key}: {ex.Message}");
                            }
                        }
                    }

                    // Get cookies for this URL from the rendering engine
                    var cookies = _renderingEngine?.GetCookiesForUrl(url);
                    if (!string.IsNullOrEmpty(cookies))
                    {
                        client.DefaultRequestHeaders.Add("Cookie", cookies);
                    }

                    // Add CORS headers for cross-origin requests
                    var currentOrigin = GetCurrentOrigin();
                    var targetUri = new Uri(url);
                    var isCrossOrigin = !string.IsNullOrEmpty(currentOrigin) && !url.StartsWith(currentOrigin);
                    
                    if (isCrossOrigin)
                    {
                        client.DefaultRequestHeaders.Add("Origin", currentOrigin);
                        
                        // Check if CORS is allowed
                        var corsAllowed = _renderingEngine?.IsCORSAllowed(url, currentOrigin, method) ?? true;
                        if (!corsAllowed)
                        {
                            throw new UnauthorizedAccessException("CORS policy violation");
                        }
                    }

                    HttpResponseMessage response;
                    
                    // Execute the request
                    if (method.ToUpper() == "POST" && !string.IsNullOrEmpty(data))
                    {
                        var contentType = headers?.ContainsKey("Content-Type") == true 
                            ? headers["Content-Type"] 
                            : "application/x-www-form-urlencoded";
                        
                        var content = new HttpStringContent(data, Windows.Storage.Streams.UnicodeEncoding.Utf8, contentType);
                        response = await client.PostAsync(new Uri(url), content);
                    }
                    else if (method.ToUpper() == "PUT" && !string.IsNullOrEmpty(data))
                    {
                        var contentType = headers?.ContainsKey("Content-Type") == true 
                            ? headers["Content-Type"] 
                            : "application/json";
                        
                        var content = new HttpStringContent(data, Windows.Storage.Streams.UnicodeEncoding.Utf8, contentType);
                        response = await client.PutAsync(new Uri(url), content);
                    }
                    else if (method.ToUpper() == "DELETE")
                    {
                        response = await client.DeleteAsync(new Uri(url));
                    }
                    else
                    {
                        response = await client.GetAsync(new Uri(url));
                    }

                    // Note: Set-Cookie processing simplified for Windows Phone 8.1 HttpClient compatibility

                    var result = await response.Content.ReadAsStringAsync();
                    LogConsole($"AJAX {method} {url} - Status: {response.StatusCode} (CORS: {isCrossOrigin})");
                    return result;
                }
            }
            catch (Exception ex)
            {
                LogError($"AJAX CORS Error: {ex.Message}");
                throw;
            }
        }

        /// <summary>
        /// Get current page origin for CORS checks
        /// </summary>
        private string GetCurrentOrigin()
        {
            // In a real implementation, this would track the current page's origin
            // For now, return a default origin for testing
            return "https://localhost";
        }

        /// <summary>
        /// Get DOM element by ID (like document.getElementById)
        /// </summary>
        public object GetElementById(string id)
        {
            if (_domElements.ContainsKey(id))
                return _domElements[id];
            
            // Search in canvas for XAML elements
            return FindElementInCanvas(id);
        }

        /// <summary>
        /// Set DOM element property
        /// </summary>
        public void SetElementProperty(string elementId, string property, object value)
        {
            try
            {
                var element = GetElementById(elementId);
                if (element != null)
                {
                    // Update element properties based on type
                    if (element is TextBlock && property == "innerHTML")
                    {
                        var textBlock = (TextBlock)element;
                        textBlock.Text = value != null ? value.ToString() : "";
                    }
                    else if (element is FrameworkElement)
                    {
                        var frameworkElement = (FrameworkElement)element;
                        switch (property.ToLower())
                        {
                            case "visibility":
                                frameworkElement.Visibility = value.ToString().ToLower() == "hidden" 
                                    ? Visibility.Collapsed : Visibility.Visible;
                                break;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogError($"Error setting element property: {ex.Message}");
            }
        }

        /// <summary>
        /// Get console output
        /// </summary>
        public string GetConsoleOutput()
        {
            return _consoleOutput.ToString();
        }
        #endregion

        #region Private Methods

        private void InitializeBuiltInObjects()
        {
            // Initialize enhanced console object
            var debugConsole = new DebugConsole(this);
            _globalVariables["console"] = debugConsole;
            
            _globalFunctions["console.log"] = (args) =>
            {
                debugConsole.log(args);
                return null;
            };

            _globalFunctions["console.error"] = (args) =>
            {
                debugConsole.error(args);
                return null;
            };

            _globalFunctions["console.warn"] = (args) =>
            {
                debugConsole.warn(args);
                return null;
            };

            _globalFunctions["console.info"] = (args) =>
            {
                debugConsole.info(args);
                return null;
            };

            _globalFunctions["console.debug"] = (args) =>
            {
                debugConsole.debug(args);
                return null;
            };

            _globalFunctions["console.trace"] = (args) =>
            {
                debugConsole.trace();
                return null;
            };

            _globalFunctions["console.clear"] = (args) =>
            {
                debugConsole.clear();
                return null;
            };

            // Initialize document object functions
            _globalFunctions["document.getElementById"] = (args) =>
            {
                if (args != null && args.Length > 0)
                {
                    return GetElementById(args[0]?.ToString() ?? "");
                }
                return null;
            };

            _globalFunctions["document.createElement"] = (args) =>
            {
                if (args != null && args.Length > 0)
                {
                    var tagName = args[0]?.ToString() ?? "";
                    return CreateElement(tagName);
                }
                return null;
            };

            // Initialize window object functions
            _globalFunctions["alert"] = (args) =>
            {
                var message = args?.Length > 0 ? args[0]?.ToString() : "";
                ShowAlert(message);
                return null;
            };

            _globalFunctions["setTimeout"] = (args) =>
            {
                if (args != null && args.Length >= 2)
                {
                    var callback = args[0]?.ToString() ?? "";
                    var delay = Convert.ToInt32(args[1]);
                    ScheduleCallback(callback, delay);
                }
                return null;
            };

            // Initialize XMLHttpRequest
            _globalFunctions["XMLHttpRequest"] = (args) =>
            {
                return new JSXMLHttpRequest(this);
            };

            // Initialize WebSocket API for ChatGPT streaming
            _globalFunctions["WebSocket"] = (args) =>
            {
                if (args != null && args.Length > 0)
                {
                    return new JSWebSocket(args[0]?.ToString() ?? "", this);
                }
                return null;
            };

            // Initialize EventSource for SSE
            _globalFunctions["EventSource"] = (args) =>
            {
                if (args != null && args.Length > 0)
                {
                    return new JSEventSource(args[0]?.ToString() ?? "", this);
                }
                return null;
            };

            // Initialize IndexedDB for persistent storage
            _globalVariables["indexedDB"] = new JSIndexedDB(this);

            // Initialize localStorage and sessionStorage
            _globalVariables["localStorage"] = new JSStorage(true); // Persistent
            _globalVariables["sessionStorage"] = new JSStorage(false); // Session-only

            // Initialize Internationalization API
            _globalFunctions["Intl.DateTimeFormat"] = (args) =>
            {
                string locale = args?.Length > 0 ? args[0]?.ToString() : "en-US";
                object options = args?.Length > 1 ? args[1] : null;
                return new JSIntl.DateTimeFormat(locale, options);
            };

            _globalFunctions["Intl.NumberFormat"] = (args) =>
            {
                string locale = args?.Length > 0 ? args[0]?.ToString() : "en-US";
                object options = args?.Length > 1 ? args[1] : null;
                return new JSIntl.NumberFormat(locale, options);
            };

            _globalFunctions["Intl.Collator"] = (args) =>
            {
                string locale = args?.Length > 0 ? args[0]?.ToString() : "en-US";
                return new JSIntl.Collator(locale);
            };

            // Initialize History API for SPA navigation
            _globalVariables["history"] = new JSHistory(this);

            // Initialize URL constructor
            _globalFunctions["URL"] = (args) =>
            {
                if (args?.Length > 0)
                {
                    string url = args[0]?.ToString() ?? "";
                    string baseUrl = args.Length > 1 ? args[1]?.ToString() : null;
                    return new JSURL(url, baseUrl);
                }
                return null;
            };

            // Initialize URLSearchParams constructor
            _globalFunctions["URLSearchParams"] = (args) =>
            {
                string query = args?.Length > 0 ? args[0]?.ToString() : "";
                return new JSURLSearchParams(query);
            };

            // Initialize Event constructors
            _globalFunctions["Event"] = (args) =>
            {
                string type = args?.Length > 0 ? args[0]?.ToString() : "";
                object options = args?.Length > 1 ? args[1] : null;
                return new JSEvent(type, options);
            };

            _globalFunctions["CustomEvent"] = (args) =>
            {
                string type = args?.Length > 0 ? args[0]?.ToString() : "";
                object options = args?.Length > 1 ? args[1] : null;
                return new JSCustomEvent(type, options);
            };

            // Initialize window.open for OAuth redirects
            _globalFunctions["window.open"] = (args) =>
            {
                if (args?.Length > 0)
                {
                    string url = args[0]?.ToString() ?? "";
                    string name = args.Length > 1 ? args[1]?.ToString() : "_blank";
                    string features = args.Length > 2 ? args[2]?.ToString() : "";
                    
                    return OpenWindow(url, name, features);
                }
                return null;
            };

            // Initialize Web Audio API
            _globalFunctions["AudioContext"] = (args) => new JSAudioContext(this);
            _globalFunctions["webkitAudioContext"] = (args) => new JSAudioContext(this); // Webkit prefix fallback

            // Initialize Promise support
            _globalFunctions["Promise"] = (args) =>
            {
                return new JSPromise(this);
            };

            // Initialize async/await helpers
            _globalFunctions["__awaiter"] = (args) =>
            {
                // TypeScript async/await transpilation helper
                return null;
            };

            // Initialize JSON object
            _globalFunctions["JSON.parse"] = (args) =>
            {
                if (args != null && args.Length > 0)
                {
                    return ParseJSON(args[0]?.ToString() ?? "");
                }
                return null;
            };

            _globalFunctions["JSON.stringify"] = (args) =>
            {
                if (args != null && args.Length > 0)
                {
                    return StringifyJSON(args[0]);
                }
                return null;
            };

            // Initialize URL API
            _globalFunctions["URL"] = (args) =>
            {
                if (args != null && args.Length > 0)
                {
                    return new JSURL(args[0]?.ToString() ?? "");
                }
                return null;
            };

            // Initialize URLSearchParams
            _globalFunctions["URLSearchParams"] = (args) =>
            {
                string query = "";
                if (args != null && args.Length > 0)
                    query = args[0]?.ToString() ?? "";
                return new JSURLSearchParams(query);
            };

            // Service Worker registration (basic stub for PWA compatibility)
            // Expose navigator as a global object for property access (navigator.userAgent, navigator.serviceWorker)
            _globalVariables["navigator"] = new JSNavigator(this);

            // MutationObserver for DOM change detection
            _globalFunctions["MutationObserver"] = (args) =>
            {
                if (args != null && args.Length > 0)
                {
                    return new JSMutationObserver(args[0], this);
                }
                return null;
            };

            // ResizeObserver for element size change detection
            _globalFunctions["ResizeObserver"] = (args) =>
            {
                if (args != null && args.Length > 0)
                {
                    return new JSResizeObserver(args[0], this);
                }
                return null;
            };

            // Intersection Observer for viewport intersection detection
            _globalFunctions["IntersectionObserver"] = (args) =>
            {
                if (args != null && args.Length > 0)
                {
                    return new JSIntersectionObserver(args[0], this);
                }
                return null;
            };

            // Performance API for web vitals and timing
            _globalFunctions["performance"] = (args) => new JSPerformance(this);

            // Crypto API for secure random values and hashing
            _globalFunctions["crypto"] = (args) => new JSCrypto(this);

            // Fetch API (modern replacement for XMLHttpRequest)
            _globalFunctions["fetch"] = (args) =>
            {
                if (args != null && args.Length > 0)
                {
                    return new JSFetch(args[0].ToString(), this);
                }
                return null;
            };

            // setTimeout/setInterval for proper async timing
            _globalFunctions["setTimeout"] = (args) =>
            {
                if (args != null && args.Length >= 2)
                {
                    return JSTimer.SetTimeout(args[0], Convert.ToInt32(args[1]), this);
                }
                return 0;
            };

            _globalFunctions["setInterval"] = (args) =>
            {
                if (args != null && args.Length >= 2)
                {
                    return JSTimer.SetInterval(args[0], Convert.ToInt32(args[1]), this);
                }
                return 0;
            };

            _globalFunctions["clearTimeout"] = (args) =>
            {
                if (args != null && args.Length > 0)
                {
                    JSTimer.ClearTimeout(Convert.ToInt32(args[0]));
                }
                return null;
            };

            _globalFunctions["clearInterval"] = (args) =>
            {
                if (args != null && args.Length > 0)
                {
                    JSTimer.ClearInterval(Convert.ToInt32(args[0]));
                }
                return null;
            };
        }

        private object ProcessJavaScriptStatements(string script)
        {
            // Handle common JavaScript patterns
            script = script.Trim();
            
            // Variable declarations
            if (script.StartsWith("var ") || script.StartsWith("let ") || script.StartsWith("const "))
            {
                return ProcessVariableDeclaration(script);
            }
            
            // Function calls
            if (script.Contains("(") && script.Contains(")"))
            {
                return ProcessFunctionCall(script);
            }
            
            // Property assignments
            if (script.Contains("=") && !script.Contains("==") && !script.Contains("!="))
            {
                return ProcessAssignment(script);
            }
            
            // Event listener registrations
            if (script.Contains("addEventListener"))
            {
                return ProcessEventListener(script);
            }
            
            // Return the script as-is for complex expressions
            return script;
        }

        private object ProcessVariableDeclaration(string script)
        {
            try
            {
                var match = Regex.Match(script, @"(?:var|let|const)\s+(\w+)\s*=\s*(.+);?");
                if (match.Success)
                {
                    var varName = match.Groups[1].Value;
                    var varValue = EvaluateExpression(match.Groups[2].Value);
                    _globalVariables[varName] = varValue;
                    return varValue;
                }
            }
            catch (Exception ex)
            {
                LogError($"Error processing variable declaration: {ex.Message}");
            }
            return null;
        }

        private object ProcessFunctionCall(string script)
        {
            try
            {
                var match = Regex.Match(script, @"(\w+(?:\.\w+)*)\s*\(([^)]*)\)");
                if (match.Success)
                {
                    var functionName = match.Groups[1].Value;
                    var argsString = match.Groups[2].Value;
                    
                    var args = ParseArguments(argsString);
                    
                    if (_globalFunctions.ContainsKey(functionName))
                    {
                        return _globalFunctions[functionName](args);
                    }
                    
                    // Handle built-in functions
                    switch (functionName.ToLower())
                    {
                        case "settimeout":
                            if (args.Length >= 2)
                            {
                                ScheduleCallback(args[0]?.ToString(), Convert.ToInt32(args[1]));
                            }
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                LogError($"Error processing function call: {ex.Message}");
            }
            return null;
        }

        private object ProcessAssignment(string script)
        {
            try
            {
                var parts = script.Split(new char[] {'='});
                if (parts.Length == 2)
                {
                    var varName = parts[0].Trim();
                    var value = EvaluateExpression(parts[1].Trim().TrimEnd(';'));
                    
                    // Handle DOM element properties
                    if (varName.Contains("."))
                    {
                        var dotIndex = varName.LastIndexOf('.');
                        var elementRef = varName.Substring(0, dotIndex);
                        var property = varName.Substring(dotIndex + 1);
                        
                        if (elementRef.StartsWith("document.getElementById("))
                        {
                            var idMatch = Regex.Match(elementRef, @"document\.getElementById\(['""]([^'""]+)['""]\)");
                            if (idMatch.Success)
                            {
                                SetElementProperty(idMatch.Groups[1].Value, property, value);
                            }
                        }
                    }
                    else
                    {
                        _globalVariables[varName] = value;
                    }
                    
                    return value;
                }
            }
            catch (Exception ex)
            {
                LogError($"Error processing assignment: {ex.Message}");
            }
            return null;
        }

        private object ProcessEventListener(string script)
        {
            try
            {
                var match = Regex.Match(script, @"(\w+)\.addEventListener\(['""](\w+)['""],\s*(.+)\)");
                if (match.Success)
                {
                    var elementName = match.Groups[1].Value;
                    var eventType = match.Groups[2].Value;
                    var handler = match.Groups[3].Value;
                    
                    LogConsole($"Event listener registered: {elementName}.{eventType} -> {handler}");
                }
            }
            catch (Exception ex)
            {
                LogError($"Error processing event listener: {ex.Message}");
            }
            return null;
        }

        private void ProcessEventHandlers(string html)
        {
            // Extract onclick, onload, etc. attributes
            var eventPattern = @"on(\w+)\s*=\s*['""]([^'""]+)['""]";
            var matches = Regex.Matches(html, eventPattern, RegexOptions.IgnoreCase);

            foreach (Match match in matches)
            {
                var eventType = match.Groups[1].Value;
                var handlerCode = match.Groups[2].Value;
                
                LogConsole($"Event handler found: on{eventType} -> {handlerCode}");
                
                // Store for later execution when events occur
                _globalVariables[$"handler_{eventType}"] = handlerCode;
            }
        }

        private object EvaluateExpression(string expression)
        {
            expression = expression.Trim().Trim('"', '\'');
            
            // Handle numbers
            double numValue;
            if (double.TryParse(expression, out numValue))
            {
                return numValue;
            }
            
            // Handle booleans
            if (expression.ToLower() == "true") return true;
            if (expression.ToLower() == "false") return false;
            
            // Handle null/undefined
            if (expression.ToLower() == "null" || expression.ToLower() == "undefined") return null;
            
            // Handle variable references
            if (_globalVariables.ContainsKey(expression))
            {
                return _globalVariables[expression];
            }
            
            // Return as string literal
            return expression;
        }

        private object[] ParseArguments(string argsString)
        {
            if (string.IsNullOrWhiteSpace(argsString))
                return new object[0];
            
            var args = new List<object>();
            var parts = argsString.Split(new char[] {','});
            
            foreach (var part in parts)
            {
                args.Add(EvaluateExpression(part.Trim()));
            }
            
            return args.ToArray();
        }

        private object CreateElement(string tagName)
        {
            switch (tagName.ToLower())
            {
                case "div":
                case "span":
                    return new Border { Tag = tagName };
                case "p":
                    return new TextBlock { Tag = tagName };
                case "button":
                    return new Button { Tag = tagName };
                case "input":
                    return new TextBox { Tag = tagName };
                default:
                    return new Border { Tag = tagName };
            }
        }

        private object FindElementInCanvas(string id)
        {
            // Simple implementation - in a full browser this would traverse the DOM tree
            if (_renderCanvas != null)
            {
                foreach (var child in _renderCanvas.Children)
                {
                    if (child is FrameworkElement)
                    {
                        var element = (FrameworkElement)child;
                        if (element.Name == id)
                        {
                            return element;
                        }
                    }
                }
            }
            return null;
        }

        private async void ScheduleCallback(string callback, int delayMs)
        {
            try
            {
                await Task.Delay(delayMs);
                ExecuteScript(callback);
            }
            catch (Exception ex)
            {
                LogError($"Error in scheduled callback: {ex.Message}");
            }
        }

        private void ShowAlert(string message)
        {
            // In a full implementation, this would show a proper dialog
            LogConsole($"ALERT: {message}");
        }

        private object ParseJSON(string json)
        {
            try
            {
                // Simple JSON parsing - in a full implementation would use proper JSON parser
                LogConsole($"Parsing JSON: {json}");
                return json; // Return as string for now
            }
            catch (Exception ex)
            {
                LogError($"JSON Parse Error: {ex.Message}");
                return null;
            }
        }

        private string StringifyJSON(object obj)
        {
            try
            {
                // Simple JSON stringification
                return obj?.ToString() ?? "null";
            }
            catch (Exception ex)
            {
                LogError($"JSON Stringify Error: {ex.Message}");
                return "null";
            }
        }

        private JSWindow OpenWindow(string url, string name, string features)
        {
            try
            {
                // Create a new window object for OAuth/popup scenarios
                var window = new JSWindow(url, name, this);
                LogConsole($"Opening window: {url} (name: {name})");
                
                // In a real implementation, this would open an actual browser window
                // For Windows Phone, we might navigate the main webview or show a popup
                return window;
            }
            catch (Exception ex)
            {
                LogError($"Failed to open window: {ex.Message}");
                return null;
            }
        }

        private void LogConsole(string message)
        {
            _consoleOutput.AppendLine($"[LOG] {DateTime.Now:HH:mm:ss} {message}");
            ConsoleLog?.Invoke(this, message);
        }

        private void LogError(string message)
        {
            _consoleOutput.AppendLine($"[ERROR] {DateTime.Now:HH:mm:ss} {message}");
            ScriptError?.Invoke(this, message);
        }

        /// <summary>
        /// Enhanced debugging capabilities
        /// </summary>
        public class DebugConsole
        {
            private JavaScriptEngine _engine;
            private List<LogEntry> _logs;

            public class LogEntry
            {
                public DateTime Timestamp { get; set; }
                public string Level { get; set; }
                public string Message { get; set; }
                public string Source { get; set; }
            }

            public DebugConsole(JavaScriptEngine engine)
            {
                _engine = engine;
                _logs = new List<LogEntry>();
            }

            public void log(params object[] args)
            {
                var message = string.Join(" ", args?.Select(a => a?.ToString()) ?? new string[0]);
                AddLog("LOG", message, "console");
                _engine.LogConsole(message);
            }

            public void error(params object[] args)
            {
                var message = string.Join(" ", args?.Select(a => a?.ToString()) ?? new string[0]);
                AddLog("ERROR", message, "console");
                _engine.LogError(message);
            }

            public void warn(params object[] args)
            {
                var message = string.Join(" ", args?.Select(a => a?.ToString()) ?? new string[0]);
                AddLog("WARN", message, "console");
                _engine.LogConsole($"WARNING: {message}");
            }

            public void info(params object[] args)
            {
                var message = string.Join(" ", args?.Select(a => a?.ToString()) ?? new string[0]);
                AddLog("INFO", message, "console");
                _engine.LogConsole($"INFO: {message}");
            }

            public void debug(params object[] args)
            {
                var message = string.Join(" ", args?.Select(a => a?.ToString()) ?? new string[0]);
                AddLog("DEBUG", message, "console");
                _engine.LogConsole($"DEBUG: {message}");
            }

            public void trace()
            {
                // Environment.StackTrace not available in Windows Phone 8.1, use alternative
                var stackTrace = "Stack trace not available on Windows Phone 8.1";
                try
                {
                    throw new Exception("Stack trace");
                }
                catch (Exception ex)
                {
                    stackTrace = ex.StackTrace ?? "No stack trace available";
                }
                AddLog("TRACE", stackTrace, "console");
                _engine.LogConsole($"TRACE: {stackTrace}");
            }

            public List<LogEntry> GetLogs()
            {
                return _logs.ToList();
            }

            public void clear()
            {
                _logs.Clear();
            }

            private void AddLog(string level, string message, string source)
            {
                _logs.Add(new LogEntry
                {
                    Timestamp = DateTime.Now,
                    Level = level,
                    Message = message,
                    Source = source
                });

                // Keep only last 1000 entries to prevent memory issues
                if (_logs.Count > 1000)
                {
                    _logs.RemoveRange(0, _logs.Count - 1000);
                }
            }
        }
        #endregion

        #region Internal helpers (UA, cookies)
        internal string GetUserAgentFromSettings()
        {
            try
            {
                var settings = ApplicationData.Current.LocalSettings;
                if (settings.Values.ContainsKey("UserAgent"))
                {
                    var ua = settings.Values["UserAgent"] as string;
                    if (!string.IsNullOrWhiteSpace(ua)) return ua;
                }
            }
            catch { }
            return "Mozilla/5.0 (Windows Phone 8.1; ARM; Trident/7.0; Touch; rv:11.0) like Gecko BrowserCore/1.0";
        }

        internal string GetCookiesForUrlInternal(string url)
        {
            try { return _renderingEngine?.GetCookiesForUrl(url); } catch { return null; }
        }
        #endregion
    }

    /// <summary>
    /// JavaScript XMLHttpRequest implementation
    /// </summary>
    public class JSXMLHttpRequest
    {
        private JavaScriptEngine _jsEngine;
        private string _method;
        private string _url;
        public int ReadyState { get; private set; }
        public int Status { get; private set; }
        public string ResponseText { get; private set; }

        public JSXMLHttpRequest(JavaScriptEngine jsEngine)
        {
            _jsEngine = jsEngine;
            ReadyState = 0;
        }

        public void Open(string method, string url)
        {
            _method = method;
            _url = url;
            ReadyState = 1;
        }

        public async void Send(string data = null)
        {
            try
            {
                ReadyState = 3;
                
                // Execute AJAX with CORS and cookie support
                ResponseText = await _jsEngine.ExecuteAJAXWithCORS(_url, _method, data, _requestHeaders);
                Status = 200;
                ReadyState = 4;
                
                // Trigger onreadystatechange if it exists
                _jsEngine.ExecuteScript("if(typeof onreadystatechange === 'function') onreadystatechange();");
            }
            catch (Exception ex)
            {
                ResponseText = ex.Message;
                Status = 500;
                ReadyState = 4;
                
                // Trigger error handler
                _jsEngine.ExecuteScript("if(typeof onreadystatechange === 'function') onreadystatechange();");
            }
        }

        private Dictionary<string, string> _requestHeaders = new Dictionary<string, string>();
        
        public void SetRequestHeader(string name, string value)
        {
            _requestHeaders[name] = value;
        }

        public string GetResponseHeader(string name)
        {
            // In a full implementation, this would return actual response headers
            return null;
        }

        public string GetAllResponseHeaders()
        {
            // In a full implementation, this would return all response headers
            return "";
        }
    }

    /// <summary>
    /// JavaScript IndexedDB implementation for Windows Phone 8.1
    /// Provides persistent key-value storage for web applications
    /// </summary>
    public class JSIndexedDB
    {
        private Dictionary<string, JSIDBDatabase> _databases;
        private JavaScriptEngine _engine;

        public JSIndexedDB(JavaScriptEngine engine)
        {
            _engine = engine;
            _databases = new Dictionary<string, JSIDBDatabase>();
        }

        public JSIDBRequest open(string name, int version = 1)
        {
            var request = new JSIDBRequest();
            
            Task.Run(() =>
            {
                try
                {
                    if (!_databases.ContainsKey(name))
                    {
                        _databases[name] = new JSIDBDatabase(name, version);
                    }
                    
                    var db = _databases[name];
                    if (db.version < version)
                    {
                        // Trigger upgrade needed
                        request.result = db;
                        request.readyState = "done";
                        if (request.onupgradeneeded != null)
                        {
                            _engine.ExecuteScript($"{request.onupgradeneeded}({{ target: {{ result: {request.result} }} }})");
                        }
                    }
                    
                    request.result = db;
                    request.readyState = "done";
                    
                    if (request.onsuccess != null)
                    {
                        _engine.ExecuteScript($"{request.onsuccess}({{ target: {{ result: '{db.name}' }} }})");
                    }
                }
                catch (Exception ex)
                {
                    request.error = ex.Message;
                    if (request.onerror != null)
                    {
                        _engine.ExecuteScript($"{request.onerror}({{ target: {{ error: '{ex.Message}' }} }})");
                    }
                }
            });
            
            return request;
        }

        public void deleteDatabase(string name)
        {
            if (_databases.ContainsKey(name))
            {
                _databases.Remove(name);
            }
        }
    }

    public class JSIDBDatabase
    {
        public string name { get; set; }
        public int version { get; set; }
        private Dictionary<string, JSIDBObjectStore> _objectStores;

        public JSIDBDatabase(string dbName, int dbVersion)
        {
            name = dbName;
            version = dbVersion;
            _objectStores = new Dictionary<string, JSIDBObjectStore>();
        }

        public JSIDBObjectStore createObjectStore(string storeName, object options = null)
        {
            var store = new JSIDBObjectStore(storeName);
            _objectStores[storeName] = store;
            return store;
        }

        public JSIDBTransaction transaction(string[] storeNames, string mode = "readonly")
        {
            return new JSIDBTransaction(this, storeNames, mode);
        }

        public JSIDBObjectStore GetObjectStore(string storeName)
        {
            return _objectStores.ContainsKey(storeName) ? _objectStores[storeName] : null;
        }
    }

    public class JSIDBObjectStore
    {
        public string name { get; set; }
        private Dictionary<string, object> _data;

        public JSIDBObjectStore(string storeName)
        {
            name = storeName;
            _data = new Dictionary<string, object>();
        }

        public JSIDBRequest add(object value, string key = null)
        {
            var request = new JSIDBRequest();
            
            if (key == null)
            {
                key = Guid.NewGuid().ToString();
            }
            
            if (!_data.ContainsKey(key))
            {
                _data[key] = value;
                request.result = key;
                request.readyState = "done";
            }
            else
            {
                request.error = "Key already exists";
            }
            
            return request;
        }

        public JSIDBRequest put(object value, string key)
        {
            var request = new JSIDBRequest();
            _data[key] = value;
            request.result = key;
            request.readyState = "done";
            return request;
        }

        public JSIDBRequest get(string key)
        {
            var request = new JSIDBRequest();
            request.result = _data.ContainsKey(key) ? _data[key] : null;
            request.readyState = "done";
            return request;
        }

        public JSIDBRequest delete(string key)
        {
            var request = new JSIDBRequest();
            if (_data.ContainsKey(key))
            {
                _data.Remove(key);
            }
            request.readyState = "done";
            return request;
        }
    }

    public class JSIDBTransaction
    {
        public string mode { get; set; }
        private JSIDBDatabase _db;
        private string[] _storeNames;

        public JSIDBTransaction(JSIDBDatabase db, string[] storeNames, string txMode)
        {
            _db = db;
            _storeNames = storeNames;
            mode = txMode;
        }

        public JSIDBObjectStore objectStore(string name)
        {
            return _db.GetObjectStore(name);
        }
    }

    public class JSIDBRequest
    {
        public object result { get; set; }
        public string error { get; set; }
        public string readyState { get; set; } = "pending";
        public object onsuccess { get; set; }
        public object onerror { get; set; }
        public object onupgradeneeded { get; set; }
    }

    /// <summary>
    /// JavaScript Internationalization (Intl) API implementation
    /// Provides locale-specific formatting for dates, numbers, etc.
    /// </summary>
    public class JSIntl
    {
        public class DateTimeFormat
        {
            private string _locale;
            private object _options;

            public DateTimeFormat(string locale = "en-US", object options = null)
            {
                _locale = locale ?? "en-US";
                _options = options;
            }

            public string format(object date)
            {
                try
                {
                    DateTime dateTime;
                    if (date is DateTime)
                    {
                        dateTime = (DateTime)date;
                    }
                    else if (date is double)
                    {
                        // JavaScript timestamp (milliseconds since epoch)
                        dateTime = new DateTime(1970, 1, 1).AddMilliseconds((double)date);
                    }
                    else
                    {
                        dateTime = DateTime.Now;
                    }

                    // Basic formatting based on locale
                    if (_locale.StartsWith("en"))
                    {
                        return dateTime.ToString("MM/dd/yyyy");
                    }
                    else
                    {
                        return dateTime.ToString("dd/MM/yyyy");
                    }
                }
                catch
                {
                    return DateTime.Now.ToString();
                }
            }
        }

        public class NumberFormat
        {
            private string _locale;
            private object _options;

            public NumberFormat(string locale = "en-US", object options = null)
            {
                _locale = locale ?? "en-US";
                _options = options;
            }

            public string format(object number)
            {
                try
                {
                    double value = Convert.ToDouble(number);
                    
                    // Basic number formatting
                    if (_locale.StartsWith("en"))
                    {
                        return value.ToString("N2"); // English format with commas
                    }
                    else
                    {
                        return value.ToString("F2"); // Basic decimal format
                    }
                }
                catch
                {
                    return "0";
                }
            }
        }

        public class Collator
        {
            private string _locale;

            public Collator(string locale = "en-US")
            {
                _locale = locale ?? "en-US";
            }

            public int compare(string a, string b)
            {
                return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    /// <summary>
    /// JavaScript History API implementation
    /// Enables single-page application navigation
    /// </summary>
    public class JSHistory
    {
        private List<HistoryEntry> _history;
        private int _currentIndex;
        private JavaScriptEngine _engine;

        public class HistoryEntry
        {
            public object state { get; set; }
            public string title { get; set; }
            public string url { get; set; }
        }

        public JSHistory(JavaScriptEngine engine)
        {
            _engine = engine;
            _history = new List<HistoryEntry>();
            _currentIndex = -1;
        }

        public void pushState(object state, string title, string url)
        {
            var entry = new HistoryEntry { state = state, title = title, url = url };
            
            // Remove any forward history
            if (_currentIndex < _history.Count - 1)
            {
                _history.RemoveRange(_currentIndex + 1, _history.Count - _currentIndex - 1);
            }
            
            _history.Add(entry);
            _currentIndex++;
            
            // Trigger navigation event
            TriggerPopState(entry);
        }

        public void replaceState(object state, string title, string url)
        {
            if (_currentIndex >= 0 && _currentIndex < _history.Count)
            {
                _history[_currentIndex] = new HistoryEntry { state = state, title = title, url = url };
            }
        }

        public void back()
        {
            if (_currentIndex > 0)
            {
                _currentIndex--;
                TriggerPopState(_history[_currentIndex]);
            }
        }

        public void forward()
        {
            if (_currentIndex < _history.Count - 1)
            {
                _currentIndex++;
                TriggerPopState(_history[_currentIndex]);
            }
        }

        private void TriggerPopState(HistoryEntry entry)
        {
            // Trigger popstate event
            _engine.ExecuteScript($"if(window.onpopstate) window.onpopstate({{ state: {entry.state}, url: '{entry.url}' }});");
        }
    }

    /// <summary>
    /// JavaScript URL API implementation
    /// Modern URL parsing and manipulation
    /// </summary>
    public class JSURL
    {
        public string href { get; set; }
        public string protocol { get; set; }
        public string hostname { get; set; }
        public string port { get; set; }
        public string pathname { get; set; }
        public string search { get; set; }
        public string hash { get; set; }
        public JSURLSearchParams searchParams { get; set; }

        public JSURL(string url, string baseUrl = null)
        {
            try
            {
                Uri uri;
                if (!string.IsNullOrEmpty(baseUrl))
                {
                    var baseUri = new Uri(baseUrl);
                    uri = new Uri(baseUri, url);
                }
                else
                {
                    uri = new Uri(url);
                }

                href = uri.ToString();
                protocol = uri.Scheme + ":";
                hostname = uri.Host;
                port = uri.Port.ToString();
                pathname = uri.AbsolutePath;
                search = uri.Query;
                hash = uri.Fragment;
                searchParams = new JSURLSearchParams(uri.Query);
            }
            catch
            {
                // Fallback for invalid URLs
                href = url;
                protocol = "http:";
                hostname = "";
                port = "";
                pathname = "";
                search = "";
                hash = "";
                searchParams = new JSURLSearchParams("");
            }
        }

        public override string ToString()
        {
            return href;
        }
    }

    /// <summary>
    /// JavaScript URLSearchParams implementation
    /// Query string manipulation
    /// </summary>
    public class JSURLSearchParams
    {
        private Dictionary<string, List<string>> _params;

        public JSURLSearchParams(string query = "")
        {
            _params = new Dictionary<string, List<string>>();
            
            if (!string.IsNullOrEmpty(query))
            {
                ParseQuery(query.StartsWith("?") ? query.Substring(1) : query);
            }
        }

        private void ParseQuery(string query)
        {
            if (string.IsNullOrEmpty(query)) return;

            var pairs = query.Split(new char[] {'&'});
            foreach (var pair in pairs)
            {
                var parts = pair.Split(new char[] {'='}, 2);
                var key = Uri.UnescapeDataString(parts[0]);
                var value = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "";
                
                if (!_params.ContainsKey(key))
                {
                    _params[key] = new List<string>();
                }
                _params[key].Add(value);
            }
        }

        public void append(string name, string value)
        {
            if (!_params.ContainsKey(name))
            {
                _params[name] = new List<string>();
            }
            _params[name].Add(value);
        }

        public string get(string name)
        {
            return _params.ContainsKey(name) && _params[name].Count > 0 ? _params[name][0] : null;
        }

        public void set(string name, string value)
        {
            _params[name] = new List<string> { value };
        }

        public void delete(string name)
        {
            _params.Remove(name);
        }

        public override string ToString()
        {
            var parts = new List<string>();
            foreach (var kvp in _params)
            {
                foreach (var value in kvp.Value)
                {
                    parts.Add($"{Uri.EscapeDataString(kvp.Key)}={Uri.EscapeDataString(value)}");
                }
            }
            return string.Join("&", parts);
        }
    }

    /// <summary>
    /// JavaScript Event constructor implementation
    /// </summary>
    public class JSEvent
    {
        public string type { get; set; }
        public object target { get; set; }
        public bool bubbles { get; set; }
        public bool cancelable { get; set; }
        public DateTime timeStamp { get; set; }

        public JSEvent(string eventType, object options = null)
        {
            type = eventType;
            timeStamp = DateTime.Now;
            bubbles = false;
            cancelable = false;
            
            // Parse options if provided
            if (options != null)
            {
                // Simple options parsing - in a real implementation you'd use proper JSON parsing
                var optionsStr = options.ToString();
                if (optionsStr.Contains("bubbles"))
                {
                    bubbles = true;
                }
                if (optionsStr.Contains("cancelable"))
                {
                    cancelable = true;
                }
            }
        }

        public void preventDefault()
        {
            // Event prevention logic
        }

        public void stopPropagation()
        {
            // Stop bubbling logic
        }
    }

    /// <summary>
    /// JavaScript CustomEvent constructor implementation
    /// </summary>
    public class JSCustomEvent : JSEvent
    {
        public object detail { get; set; }

        public JSCustomEvent(string eventType, object options = null) : base(eventType, options)
        {
            if (options != null)
            {
                // Extract detail from options
                // In a real implementation, you'd properly parse the options object
                detail = options;
            }
        }
    }

    /// <summary>
    /// JavaScript Window object for OAuth redirects and popups
    /// </summary>
    public class JSWindow
    {
        public string name { get; set; }
        public string location { get; set; }
        public bool closed { get; set; }
        private JavaScriptEngine _engine;

        public JSWindow(string url, string windowName, JavaScriptEngine engine)
        {
            location = url;
            name = windowName;
            closed = false;
            _engine = engine;
        }

        public void close()
        {
            closed = true;
            // Trigger close event
            _engine.ExecuteScript("if(window.onbeforeunload) window.onbeforeunload();");
        }

        public void focus()
        {
            // Focus the window - for Windows Phone this might bring the app to foreground
        }

        public void postMessage(string message, string origin)
        {
            // Handle cross-window messaging for OAuth flows
            _engine.ExecuteScript($"if(window.onmessage) window.onmessage({{ data: '{message}', origin: '{origin}' }});");
        }
    }

    /// <summary>
    /// JavaScript Storage implementation (localStorage/sessionStorage)
    /// Provides persistent key-value storage
    /// </summary>
    public class JSStorage
    {
        private Dictionary<string, string> _storage;
        private string _storageFile;
        private bool _isPersistent;

        public JSStorage(bool persistent = true)
        {
            _storage = new Dictionary<string, string>();
            _isPersistent = persistent;
            
            if (_isPersistent)
            {
                _storageFile = Windows.Storage.ApplicationData.Current.LocalFolder.Path + "\\localStorage.json";
                LoadFromDisk();
            }
        }

        public void setItem(string key, string value)
        {
            _storage[key] = value;
            if (_isPersistent)
            {
                SaveToDisk();
            }
        }

        public string getItem(string key)
        {
            return _storage.ContainsKey(key) ? _storage[key] : null;
        }

        public void removeItem(string key)
        {
            if (_storage.ContainsKey(key))
            {
                _storage.Remove(key);
                if (_isPersistent)
                {
                    SaveToDisk();
                }
            }
        }

        public void clear()
        {
            _storage.Clear();
            if (_isPersistent)
            {
                SaveToDisk();
            }
        }

        public int length => _storage.Count;

        public string key(int index)
        {
            if (index >= 0 && index < _storage.Count)
            {
                return _storage.Keys.ElementAt(index);
            }
            return null;
        }

        private async void LoadFromDisk()
        {
            try
            {
                var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(_storageFile);
                var json = await Windows.Storage.FileIO.ReadTextAsync(file);
                
                // Simple JSON parsing for key-value pairs
                var lines = json.Split(new char[] {'\n'}, StringSplitOptions.RemoveEmptyEntries);
                foreach (var line in lines)
                {
                    var parts = line.Split(new char[] {':'}, 2);
                    if (parts.Length == 2)
                    {
                        var key = parts[0].Trim().Trim('"');
                        var value = parts[1].Trim().Trim('"', ',');
                        _storage[key] = value;
                    }
                }
            }
            catch
            {
                // File doesn't exist or is corrupted, start fresh
                _storage = new Dictionary<string, string>();
            }
        }

        private async void SaveToDisk()
        {
            try
            {
                var json = "{\n";
                var entries = _storage.Select(kvp => $"  \"{kvp.Key}\": \"{kvp.Value}\"");
                json += string.Join(",\n", entries);
                json += "\n}";

                var folder = Windows.Storage.ApplicationData.Current.LocalFolder;
                var file = await folder.CreateFileAsync("localStorage.json", Windows.Storage.CreationCollisionOption.ReplaceExisting);
                await Windows.Storage.FileIO.WriteTextAsync(file, json);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to save localStorage: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// JavaScript Web Audio API implementation
    /// Basic audio context and audio support
    /// </summary>
    public class JSAudioContext
    {
        public string state { get; set; }
        public double sampleRate { get; set; }
        public double currentTime { get; set; }
        private JavaScriptEngine _engine;

        public JSAudioContext(JavaScriptEngine engine)
        {
            _engine = engine;
            state = "suspended";
            sampleRate = 44100;
            currentTime = 0;
        }

        public async Task<string> resume()
        {
            try
            {
                state = "running";
                return "success";
            }
            catch
            {
                state = "suspended";
                return "error";
            }
        }

        public void suspend()
        {
            state = "suspended";
        }

        public JSAudioBuffer createBuffer(int numberOfChannels, int length, double sampleRate)
        {
            return new JSAudioBuffer(numberOfChannels, length, sampleRate);
        }

        public JSAudioBufferSourceNode createBufferSource()
        {
            return new JSAudioBufferSourceNode(this);
        }

        public JSGainNode createGain()
        {
            return new JSGainNode();
        }
    }

    public class JSAudioBuffer
    {
        public int numberOfChannels { get; set; }
        public int length { get; set; }
        public double sampleRate { get; set; }
        public double duration { get; set; }

        public JSAudioBuffer(int channels, int bufferLength, double rate)
        {
            numberOfChannels = channels;
            length = bufferLength;
            sampleRate = rate;
            duration = length / sampleRate;
        }

        public float[] getChannelData(int channel)
        {
            // Return empty buffer for basic compatibility
            return new float[length];
        }
    }

    public class JSAudioBufferSourceNode
    {
        public JSAudioBuffer buffer { get; set; }
        public bool loop { get; set; }
        private JSAudioContext _context;

        public JSAudioBufferSourceNode(JSAudioContext context)
        {
            _context = context;
        }

        public void connect(object destination)
        {
            // Connect to audio destination
        }

        public void start(double when = 0)
        {
            // Start playback
        }

        public void stop(double when = 0)
        {
            // Stop playback
        }
    }

    public class JSGainNode
    {
        public JSAudioParam gain { get; set; }

        public JSGainNode()
        {
            gain = new JSAudioParam(1.0);
        }

        public void connect(object destination)
        {
            // Connect to audio destination
        }
    }

    public class JSAudioParam
    {
        public double value { get; set; }

        public JSAudioParam(double initialValue)
        {
            value = initialValue;
        }

        public void setValueAtTime(double value, double time)
        {
            this.value = value;
        }
    }

    /// <summary>
    /// JavaScript WebSocket implementation for ChatGPT streaming
    /// </summary>
    public class JSWebSocket
    {
        private JavaScriptEngine _engine;
        private string _url;
        private int _readyState = 0; // 0=CONNECTING, 1=OPEN, 2=CLOSING, 3=CLOSED
        private MessageWebSocket _webSocket;
        
        // WebSocket constants
        public const int CONNECTING = 0;
        public const int OPEN = 1;
        public const int CLOSING = 2;
        public const int CLOSED = 3;

        // Event handlers
        public object onopen { get; set; }
        public object onmessage { get; set; }
        public object onerror { get; set; }
        public object onclose { get; set; }

        public JSWebSocket(string url, JavaScriptEngine engine)
        {
            _engine = engine;
            _url = url;
            _webSocket = new MessageWebSocket();
            
            ConnectAsync();
        }

        private async void ConnectAsync()
        {
            try
            {
                _readyState = CONNECTING;
                
                // Configure MessageWebSocket for Windows Phone 8.1
                _webSocket.Control.MessageType = SocketMessageType.Utf8;
                try
                {
                    var ua = _engine.GetUserAgentFromSettings();
                    if (!string.IsNullOrWhiteSpace(ua)) _webSocket.SetRequestHeader("User-Agent", ua);
                    var origin = BuildOrigin(_url);
                    if (!string.IsNullOrWhiteSpace(origin)) _webSocket.SetRequestHeader("Origin", origin);
                    var cookie = _engine.GetCookiesForUrlInternal(_url);
                    if (!string.IsNullOrWhiteSpace(cookie)) _webSocket.SetRequestHeader("Cookie", cookie);
                }
                catch { }
                
                // Set up message received handler
                _webSocket.MessageReceived += OnMessageReceived;
                _webSocket.Closed += OnWebSocketClosed;
                
                await _webSocket.ConnectAsync(new Uri(_url));
                
                _readyState = OPEN;
                
                // Trigger onopen event
                if (onopen != null)
                {
                    _engine.ExecuteScript(onopen.ToString() + "()");
                }
            }
            catch (Exception ex)
            {
                _readyState = CLOSED;
                if (onerror != null)
                {
                    _engine.ExecuteScript($"{onerror}({{ error: '{ex.Message}' }})");
                }
            }
        }

        private string BuildOrigin(string url)
        {
            try { var u = new Uri(url); return u.Scheme + "://" + u.Host; } catch { return null; }
        }

        private void OnMessageReceived(MessageWebSocket sender, MessageWebSocketMessageReceivedEventArgs args)
        {
            try
            {
                using (var reader = args.GetDataReader())
                {
                    reader.UnicodeEncoding = Windows.Storage.Streams.UnicodeEncoding.Utf8;
                    var message = reader.ReadString(reader.UnconsumedBufferLength);
                    
                    // Trigger onmessage event
                    if (onmessage != null)
                    {
                        _engine.ExecuteScript($"{onmessage}({{ data: '{message.Replace("'", "\\'")}' }})");
                    }
                }
            }
            catch (Exception ex)
            {
                if (onerror != null)
                {
                    _engine.ExecuteScript($"{onerror}({{ error: '{ex.Message}' }})");
                }
            }
        }

        private void OnWebSocketClosed(IWebSocket sender, WebSocketClosedEventArgs args)
        {
            _readyState = CLOSED;
            
            if (onclose != null)
            {
                _engine.ExecuteScript($"{onclose}({{ code: {args.Code}, reason: '{args.Reason}' }})");
            }
        }

        public async void send(string data)
        {
            try
            {
                if (_readyState == OPEN)
                {
                    using (var writer = new Windows.Storage.Streams.DataWriter(_webSocket.OutputStream))
                    {
                        writer.WriteString(data);
                        await writer.StoreAsync();
                        writer.DetachStream();
                    }
                }
            }
            catch (Exception ex)
            {
                if (onerror != null)
                {
                    _engine.ExecuteScript($"{onerror}({{ error: '{ex.Message}' }})");
                }
            }
        }

        public void close(int code = 1000, string reason = "")
        {
            try
            {
                if (_readyState == OPEN)
                {
                    _readyState = CLOSING;
                    _webSocket.Close((ushort)code, reason);
                    _readyState = CLOSED;
                }
            }
            catch (Exception) { }
        }

        public int readyState => _readyState;
        public string url => _url;
        public string protocol => "";
        public string binaryType { get; set; } = "blob";
    }

    /// <summary>
    /// JavaScript EventSource (Server-Sent Events) implementation
    /// </summary>
    public class JSEventSource
    {
        private JavaScriptEngine _engine;
        private string _url;
        private int _readyState = 0; // 0=CONNECTING, 1=OPEN, 2=CLOSED
        private HttpClient _httpClient;
        private CancellationTokenSource _cancellationToken;

        public const int CONNECTING = 0;
        public const int OPEN = 1;
        public const int CLOSED = 2;

        public object onopen { get; set; }
        public object onmessage { get; set; }
        public object onerror { get; set; }

        public JSEventSource(string url, JavaScriptEngine engine)
        {
            _engine = engine;
            _url = url;
            _httpClient = new HttpClient();
            _cancellationToken = new CancellationTokenSource();
            
            ConnectAsync();
        }

        private async void ConnectAsync()
        {
            try
            {
                _readyState = CONNECTING;
                
                _httpClient.DefaultRequestHeaders.Add("Accept", "text/event-stream");
                _httpClient.DefaultRequestHeaders.Add("Cache-Control", "no-cache");
                try
                {
                    var ua = _engine.GetUserAgentFromSettings();
                    if (!string.IsNullOrWhiteSpace(ua)) _httpClient.DefaultRequestHeaders.Add("User-Agent", ua);
                    var origin = BuildOrigin(_url);
                    if (!string.IsNullOrWhiteSpace(origin)) _httpClient.DefaultRequestHeaders.Add("Origin", origin);
                    var cookie = _engine.GetCookiesForUrlInternal(_url);
                    if (!string.IsNullOrWhiteSpace(cookie)) _httpClient.DefaultRequestHeaders.Add("Cookie", cookie);
                }
                catch { }
                
                var response = await _httpClient.GetAsync(new Uri(_url));
                
                if (response.IsSuccessStatusCode)
                {
                    _readyState = OPEN;
                    
                    if (onopen != null)
                    {
                        _engine.ExecuteScript(onopen.ToString() + "()");
                    }
                    
                    var content = await response.Content.ReadAsStringAsync();
                    using (var reader = new System.IO.StringReader(content))
                    {
                        string line;
                        var eventData = new StringBuilder();
                        
                        while ((line = await reader.ReadLineAsync()) != null && !_cancellationToken.Token.IsCancellationRequested)
                        {
                            if (string.IsNullOrEmpty(line))
                            {
                                // Empty line indicates end of event
                                if (eventData.Length > 0)
                                {
                                    var data = eventData.ToString();
                                    eventData.Clear();
                                    
                                    if (onmessage != null)
                                    {
                                        _engine.ExecuteScript($"{onmessage}({{ data: '{data.Replace("'", "\\'")}' }})");
                                    }
                                }
                            }
                            else if (line.StartsWith("data: "))
                            {
                                eventData.AppendLine(line.Substring(6));
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _readyState = CLOSED;
                if (onerror != null)
                {
                    _engine.ExecuteScript($"{onerror}({{ error: '{ex.Message}' }})");
                }
                try
                {
                    await Task.Delay(2000);
                    if (_readyState != OPEN && !_cancellationToken.Token.IsCancellationRequested)
                        ConnectAsync();
                }
                catch { }
            }
        }

        private string BuildOrigin(string url)
        {
            try { var u = new Uri(url); return u.Scheme + "://" + u.Host; } catch { return null; }
        }

        public void close()
        {
            _readyState = CLOSED;
            _cancellationToken.Cancel();
            _httpClient.Dispose();
        }

        public int readyState => _readyState;
        public string url => _url;
    }

    /// <summary>
    /// JavaScript Promise implementation
    /// </summary>
    public class JSPromise
    {
        private JavaScriptEngine _engine;
        private bool _isResolved = false;
        private bool _isRejected = false;
        private object _value = null;
        private List<object> _thenCallbacks = new List<object>();
        private List<object> _catchCallbacks = new List<object>();

        public JSPromise(JavaScriptEngine engine)
        {
            _engine = engine;
        }

        public JSPromise then(object callback)
        {
            if (_isResolved)
            {
                _engine.ExecuteScript($"{callback}({_value})");
            }
            else if (!_isRejected)
            {
                _thenCallbacks.Add(callback);
            }
            return this;
        }

        public JSPromise @catch(object callback)
        {
            if (_isRejected)
            {
                _engine.ExecuteScript($"{callback}({_value})");
            }
            else if (!_isResolved)
            {
                _catchCallbacks.Add(callback);
            }
            return this;
        }

        public void resolve(object value)
        {
            if (!_isResolved && !_isRejected)
            {
                _isResolved = true;
                _value = value;
                
                foreach (var callback in _thenCallbacks)
                {
                    _engine.ExecuteScript($"{callback}({value})");
                }
                _thenCallbacks.Clear();
            }
        }

        public void reject(object reason)
        {
            if (!_isResolved && !_isRejected)
            {
                _isRejected = true;
                _value = reason;
                
                foreach (var callback in _catchCallbacks)
                {
                    _engine.ExecuteScript($"{callback}({reason})");
                }
                _catchCallbacks.Clear();
            }
        }

        public static JSPromise resolve(object value, JavaScriptEngine engine)
        {
            var promise = new JSPromise(engine);
            promise.resolve(value);
            return promise;
        }

        public static JSPromise reject(object reason, JavaScriptEngine engine)
        {
            var promise = new JSPromise(engine);
            promise.reject(reason);
            return promise;
        }
    }

    /// <summary>
    /// JavaScript Navigator implementation with Service Worker support
    /// </summary>
    public class JSNavigator
    {
        private JavaScriptEngine _engine;
        
        public JSNavigator(JavaScriptEngine engine)
        {
            _engine = engine;
        }

        public string userAgent => "Mozilla/5.0 (Windows Phone 8.1; ARM; Trident/7.0; Touch; rv:11.0) like Gecko BrowserCore/1.0";
        public string platform => "Windows Phone";
        public string language => "en-US";
        public bool cookieEnabled => true;
        public bool onLine => true;

        // Service Worker registration stub
        public JSServiceWorkerContainer serviceWorker => new JSServiceWorkerContainer(_engine);
    }

    /// <summary>
    /// Service Worker container for PWA compatibility
    /// </summary>
    public class JSServiceWorkerContainer
    {
        private JavaScriptEngine _engine;
        
        public JSServiceWorkerContainer(JavaScriptEngine engine)
        {
            _engine = engine;
        }

        public JSPromise register(string scriptURL, object options = null)
        {
            // Basic stub - returns resolved promise for compatibility
            var promise = new JSPromise(_engine);
            promise.resolve(new JSServiceWorkerRegistration(_engine));
            return promise;
        }

        public JSServiceWorkerRegistration controller => null;
        public bool ready => true;
    }

    /// <summary>
    /// Service Worker registration stub
    /// </summary>
    public class JSServiceWorkerRegistration
    {
        private JavaScriptEngine _engine;
        
        public JSServiceWorkerRegistration(JavaScriptEngine engine)
        {
            _engine = engine;
        }

        public string scope => "/";
        public JSServiceWorker installing => null;
        public JSServiceWorker waiting => null;
        public JSServiceWorker active => null;

        public JSPromise unregister()
        {
            var promise = new JSPromise(_engine);
            promise.resolve(true);
            return promise;
        }
    }

    /// <summary>
    /// Service Worker stub
    /// </summary>
    public class JSServiceWorker
    {
        public string scriptURL { get; set; }
        public string state { get; set; } = "activated";
    }

    /// <summary>
    /// MutationObserver for DOM change detection
    /// </summary>
    public class JSMutationObserver
    {
        private JavaScriptEngine _engine;
        private object _callback;

        public JSMutationObserver(object callback, JavaScriptEngine engine)
        {
            _engine = engine;
            _callback = callback;
        }

        public void observe(object target, object options = null)
        {
            // Basic stub - would normally watch DOM changes
        }

        public void disconnect()
        {
            // Disconnect observer
        }

        public object[] takeRecords()
        {
            return new object[0];
        }
    }

    /// <summary>
    /// ResizeObserver for element size change detection
    /// </summary>
    public class JSResizeObserver
    {
        private JavaScriptEngine _engine;
        private object _callback;

        public JSResizeObserver(object callback, JavaScriptEngine engine)
        {
            _engine = engine;
            _callback = callback;
        }

        public void observe(object target, object options = null)
        {
            // Basic stub - would normally watch element resize
        }

        public void unobserve(object target)
        {
            // Stop observing element
        }

        public void disconnect()
        {
            // Disconnect observer
        }
    }

    /// <summary>
    /// IntersectionObserver for viewport intersection detection
    /// </summary>
    public class JSIntersectionObserver
    {
        private JavaScriptEngine _engine;
        private object _callback;

        public JSIntersectionObserver(object callback, JavaScriptEngine engine)
        {
            _engine = engine;
            _callback = callback;
        }

        public void observe(object target)
        {
            // Basic stub - would normally watch element intersection
        }

        public void unobserve(object target)
        {
            // Stop observing element
        }

        public void disconnect()
        {
            // Disconnect observer
        }

        public object[] takeRecords()
        {
            return new object[0];
        }
    }

    /// <summary>
    /// Performance API for web vitals and timing
    /// </summary>
    public class JSPerformance
    {
        private JavaScriptEngine _engine;
        private DateTime _navigationStart;

        public JSPerformance(JavaScriptEngine engine)
        {
            _engine = engine;
            _navigationStart = DateTime.UtcNow;
        }

        public double now()
        {
            return (DateTime.UtcNow - _navigationStart).TotalMilliseconds;
        }

        public void mark(string markName)
        {
            // Performance mark stub
        }

        public void measure(string measureName, string startMark = null, string endMark = null)
        {
            // Performance measure stub
        }

        public object[] getEntriesByType(string entryType)
        {
            return new object[0];
        }

        public object[] getEntriesByName(string name, string entryType = null)
        {
            return new object[0];
        }
    }

    /// <summary>
    /// Crypto API for secure random values and hashing
    /// </summary>
    public class JSCrypto
    {
        private JavaScriptEngine _engine;

        public JSCrypto(JavaScriptEngine engine)
        {
            _engine = engine;
        }

        public void getRandomValues(byte[] array)
        {
            // Use Windows Runtime crypto for Windows Phone 8.1
            var buffer = Windows.Security.Cryptography.CryptographicBuffer.GenerateRandom((uint)array.Length);
            Windows.Security.Cryptography.CryptographicBuffer.CopyToByteArray(buffer, out array);
        }

        public string randomUUID()
        {
            return Guid.NewGuid().ToString();
        }

        // Subtle crypto stub for advanced cryptographic operations
        public JSSubtleCrypto subtle => new JSSubtleCrypto(_engine);
    }

    /// <summary>
    /// SubtleCrypto API stub for advanced cryptographic operations
    /// </summary>
    public class JSSubtleCrypto
    {
        private JavaScriptEngine _engine;

        public JSSubtleCrypto(JavaScriptEngine engine)
        {
            _engine = engine;
        }

        public JSPromise encrypt(object algorithm, object key, byte[] data)
        {
            var promise = new JSPromise(_engine);
            // Basic stub - would implement actual encryption
            promise.resolve(data);
            return promise;
        }

        public JSPromise decrypt(object algorithm, object key, byte[] data)
        {
            var promise = new JSPromise(_engine);
            // Basic stub - would implement actual decryption
            promise.resolve(data);
            return promise;
        }

        public JSPromise generateKey(object algorithm, bool extractable, string[] keyUsages)
        {
            var promise = new JSPromise(_engine);
            // Basic stub - would generate cryptographic key
            promise.resolve(new object());
            return promise;
        }
    }

    /// <summary>
    /// Fetch API for modern HTTP requests
    /// </summary>
    public class JSFetch
    {
        private JavaScriptEngine _engine;
        private string _url;

        public JSFetch(string url, JavaScriptEngine engine)
        {
            _engine = engine;
            _url = url;
        }

        public JSPromise fetch(object options = null)
        {
            var promise = new JSPromise(_engine);
            
            Task.Run(async () =>
            {
                try
                {
                    using (var client = new HttpClient())
                    {
                        client.DefaultRequestHeaders.Add("User-Agent", 
                            "Mozilla/5.0 (Windows Phone 8.1; ARM; Trident/7.0; Touch; rv:11.0) like Gecko");
                        
                        var response = await client.GetAsync(new Uri(_url));
                        var content = await response.Content.ReadAsStringAsync();
                        
                        var fetchResponse = new JSFetchResponse(content, (int)response.StatusCode, _engine);
                        promise.resolve(fetchResponse);
                    }
                }
                catch (Exception ex)
                {
                    promise.reject(ex.Message);
                }
            });

            return promise;
        }
    }

    /// <summary>
    /// Fetch Response object
    /// </summary>
    public class JSFetchResponse
    {
        private JavaScriptEngine _engine;
        private string _body;
        
        public JSFetchResponse(string body, int status, JavaScriptEngine engine)
        {
            _engine = engine;
            _body = body;
            this.status = status;
            ok = status >= 200 && status < 300;
        }

        public int status { get; private set; }
        public bool ok { get; private set; }
        public string statusText => ok ? "OK" : "Error";

        public JSPromise text()
        {
            var promise = new JSPromise(_engine);
            promise.resolve(_body);
            return promise;
        }

        public JSPromise json()
        {
            var promise = new JSPromise(_engine);
            try
            {
                // Would parse JSON here
                promise.resolve(_body);
            }
            catch (Exception ex)
            {
                promise.reject(ex.Message);
            }
            return promise;
        }
    }

    /// <summary>
    /// Timer management for setTimeout/setInterval
    /// </summary>
    public static class JSTimer
    {
        private static Dictionary<int, System.Threading.Timer> _timers = new Dictionary<int, System.Threading.Timer>();
        private static int _nextId = 1;

        public static int SetTimeout(object callback, int delay, JavaScriptEngine engine)
        {
            var id = _nextId++;
            var timer = new System.Threading.Timer(_ =>
            {
                engine.ExecuteScript(callback.ToString() + "()");
                _timers.Remove(id);
            }, null, delay, Timeout.Infinite);
            
            _timers[id] = timer;
            return id;
        }

        public static int SetInterval(object callback, int delay, JavaScriptEngine engine)
        {
            var id = _nextId++;
            var timer = new System.Threading.Timer(_ =>
            {
                engine.ExecuteScript(callback.ToString() + "()");
            }, null, delay, delay);
            
            _timers[id] = timer;
            return id;
        }

        public static void ClearTimeout(int id)
        {
            if (_timers.ContainsKey(id))
            {
                _timers[id].Dispose();
                _timers.Remove(id);
            }
        }

        public static void ClearInterval(int id)
        {
            ClearTimeout(id);
        }
    }
}