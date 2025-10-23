using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Reflection;
using System.Globalization;
#if USE_ECMA_EXPERIMENTAL
using EcmaEngine.Interpreter;
using EcmaEngine.Runtime;
#endif
#if USE_NILJS && !WINDOWS_PHONE_APP
using NiL.JS.Core;
using NiL.JS.BaseLibrary;
#endif

namespace BrowserCore.Engine
{
    /// <summary>
    /// JavaScriptEngine
    /// - Default: JS-0 (tiny allowlist for inline handlers). Always available.
    /// - Optional: Full engine via NiL.JS when compiled with USE_NILJS + NuGet "NiL.JS".
    ///   Exposes window/document/location/console/setTimeout/clearTimeout/XMLHttpRequest/localStorage,
    ///   runs inline & external <script> in DOM order (no 'defer'/'async' yet).
    /// </summary>
    public sealed class JavaScriptEngine
    {
        // Optional: Jint ES5 runtime integration (guarded by USE_JINT)
#if USE_JINT && !WINDOWS_PHONE_APP
        private Jint.Engine _jint;
#endif
#if USE_NILJS && !WINDOWS_PHONE_APP
        private Context _nil;
#endif
#if USE_ECMA_EXPERIMENTAL
        private JsInterpreter _exp;
        public bool UseExperimentalEcmaEngine { get; set; } = false;
#endif
        // in JavaScriptEngine fields
        private readonly HashSet<string> _script404 = new HashSet<string>(StringComparer.Ordinal);
        private readonly object _script404Lock = new object();

        // element-level listeners: id -> (event -> [fnName])
        private readonly Dictionary<string, Dictionary<string, List<string>>> _evtEl =
            new Dictionary<string, Dictionary<string, List<string>>>(StringComparer.Ordinal);

        // Optional bridge supplied by host to provide a CookieContainer for managed HttpClient fallbacks.
        public Func<Uri, System.Net.CookieContainer> CookieBridge { get; set; }
        // When false (default), external <script src=> loads are skipped by JS-0 to avoid
        // noisy network errors and unexpected side-effects. Set to true to allow fetching
        // and running external scripts (useful for testing but not recommended by default).
        public bool AllowExternalScripts { get; set; } = true;

        private readonly IJsHost _host;
        private JsContext _ctx;
        private LiteElement _domRoot;
        private volatile bool _repaintRequested;
        private int _nextTimerId;
        private readonly Dictionary<int, Timer> _timers = new Dictionary<int, Timer>();
        // Http client: prefer System.Net.Http for managed use; we'll construct the concrete instance below where needed.
        // Test override for fetching text (useful for unit tests)
        public Func<Uri, Task<string>> FetchOverride { get; set; }
        // Optional subresource policy callback: (uri, kind) => allow?
        public Func<Uri, string, bool> SubresourceAllowed { get; set; }
        // Simple microtask queue for Promise-like scheduling in JS-0
        private readonly Queue<Action> _microtasks = new Queue<Action>();

        // Registered MutationObserver callbacks (store function names scheduled by JS-0)
        private readonly List<string> _mutationObservers = new List<string>();
        // Response registry to avoid embedding very large bodies into emitted JS expressions.
        // We implement an LRU-style registry with capacity and TTL to avoid unbounded growth.
        private class ResponseEntry { public string Body; public DateTime Ts; public ResponseEntry(string b, DateTime t) { Body = b; Ts = t; } }
        private readonly Dictionary<string, ResponseEntry> _responseRegistry = new Dictionary<string, ResponseEntry>();
        private readonly LinkedList<string> _responseLru = new LinkedList<string>();
        private readonly object _responseLock = new object();
        private int _responseCounter = 0;
        private readonly int _responseCapacity = 128; // max number of entries
        private readonly TimeSpan _responseTtl = TimeSpan.FromMinutes(5);
        // Inline threshold: bodies shorter than this will be inlined directly
        private readonly int _inlineThreshold = 1024; // 1KB
                                                      // Background cleanup state
        private volatile bool _responseCleanupRunning = false;
        private readonly List<MutationRecord> _pendingMutations = new List<MutationRecord>();
        private readonly object _mutationLock = new object();
        // ---- Phase 1/2/3 state ----
        private readonly Dictionary<string, List<string>> _evtDoc = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _evtWin = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        // Optional: execute inline <script> blocks when assigning element.innerHTML.
        // Browsers typically do NOT execute scripts added via innerHTML; keep disabled by default.
        public bool ExecuteInlineScriptsOnInnerHTML { get; set; } = true;
        // Track stopPropagation requests inside a single handler execution (JS-0 allowlist)
        private volatile bool _stopPropagationRequested;

        private void RegisterListener(Dictionary<string, List<string>> bag, string evt, string fnName)
        {
            if (string.IsNullOrWhiteSpace(evt) || string.IsNullOrWhiteSpace(fnName)) return;
            List<string> list;
            if (!bag.TryGetValue(evt, out list) || list == null) { list = new List<string>(); bag[evt] = list; }
            if (!list.Contains(fnName)) list.Add(fnName);
        }

        private void RemoveListener(Dictionary<string, List<string>> bag, string evt, string fnName)
        {
            List<string> list; if (!bag.TryGetValue(evt, out list) || list == null) return;
            list.Remove(fnName);
        }

        private void FireDocumentEvent(string evt)
        {
            try
            {
                List<string> list; if (_evtDoc.TryGetValue(evt, out list) && list != null)
                {
                    foreach (var fn in list.ToArray())
                        EnqueueMicrotask(() => { try { RunInline(fn + "({ type:'" + evt + "', target:'document' })", _ctx); } catch { } });
                }
            }
            catch { }
        }

        private void FireWindowEvent(string evt)
        {
            try
            {
                List<string> list; if (_evtWin.TryGetValue(evt, out list) && list != null)
                {
                    foreach (var fn in list.ToArray())
                        EnqueueMicrotask(() => { try { RunInline(fn + "({ type:'" + evt + "', target:'window' })", _ctx); } catch { } });
                }
            }
            catch { }
        }

        // intervals & rAF
        private readonly Dictionary<int, Timer> _intervals = new Dictionary<int, Timer>();
        private int _nextIntervalId;
        private readonly Dictionary<int, Timer> _rafs = new Dictionary<int, Timer>();
        private int _nextRafId;

        // storage (origin-scoped, in-memory)
        private readonly Dictionary<string, Dictionary<string, string>> _localStorageMap =
            new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Dictionary<string, string>> _sessionStorageMap =
            new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        private readonly object _storageLock = new object();
        private const string LocalStorageFile = "lb_localstorage.txt"; // tab-separated: origin\tkey\tvalue per line
        private int _cbCounter;

        // loader/event firing
        private int _pendingAsyncScripts = 0;
        private volatile bool _domContentLoadedFired = false;
        private volatile bool _windowLoadFired = false;

        // lightweight navigation history
        private readonly List<Uri> _history = new List<Uri>();
        private int _historyIndex = -1;

        // Enqueue a microtask to run after current synchronous work
        private void EnqueueMicrotask(Action a)
        {
            if (a == null) return;
            lock (_microtasks) { _microtasks.Enqueue(a); }
            // run microtasks on threadpool to avoid blocking
            Task.Run(() =>
            {
                try
                {
                    Action work = null;
                    while (true)
                    {
                        lock (_microtasks) { if (_microtasks.Count == 0) break; work = _microtasks.Dequeue(); }
                        try { work(); } catch { }
                    }
                }
                catch { }
            });
        }
        private void RegisterElementListener(string id, string evt, string fnName)
        {
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(evt) || string.IsNullOrWhiteSpace(fnName)) return;
            Dictionary<string, List<string>> byEvt;
            if (!_evtEl.TryGetValue(id, out byEvt))
            {
                byEvt = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                _evtEl[id] = byEvt;
            }
            List<string> list;
            if (!byEvt.TryGetValue(evt, out list)) { list = new List<string>(); byEvt[evt] = list; }
            if (!list.Contains(fnName)) list.Add(fnName);
        }

        private void RemoveElementListener(string id, string evt, string fnName)
        {
            Dictionary<string, List<string>> byEvt; if (!_evtEl.TryGetValue(id, out byEvt)) return;
            List<string> list; if (!byEvt.TryGetValue(evt, out list)) return;
            list.Remove(fnName);
        }

        private void FireElementEvent(string id, string evt)
            => FireElementEvent(id, evt, null);

        private void FireElementEvent(string id, string evt, Dictionary<string, string> extra)
        {
            try
            {
                var targetId = id ?? string.Empty;
                // Build bubbling chain: element and its ancestors that have ids
                var chain = new List<string>();
                try
                {
                    LiteElement start = null;
                    if (_domRoot != null && !string.IsNullOrWhiteSpace(id))
                    {
                        foreach (var n in _domRoot.Descendants())
                        {
                            string vid = null;
                            if (n.Attr != null && n.Attr.TryGetValue("id", out vid) && string.Equals(vid, id, StringComparison.Ordinal))
                            { start = n; break; }
                        }
                    }
                    if (start == null)
                    {
                        if (!string.IsNullOrWhiteSpace(id)) chain.Add(id);
                    }
                    else
                    {
                        for (var cur = start; cur != null; cur = cur.Parent)
                        {
                            string cid = null; try { if (cur.Attr != null) cur.Attr.TryGetValue("id", out cid); } catch { }
                            if (!string.IsNullOrWhiteSpace(cid)) chain.Add(cid);
                        }
                    }
                }
                catch { if (!string.IsNullOrWhiteSpace(id)) chain.Add(id); }

                // Deliver to each id in chain until stopPropagation requested
                EnqueueMicrotask(() =>
                {
                    try
                    {
                        bool stop = false;
                        foreach (var curId in chain)
                        {
                            if (stop) break;
                            Dictionary<string, List<string>> byEvt; if (!_evtEl.TryGetValue(curId, out byEvt) || byEvt == null) continue;
                            List<string> list; if (!byEvt.TryGetValue(evt, out list) || list == null) continue;

                            foreach (var fn in list.ToArray())
                            {
                                var sb = new StringBuilder();
                                sb.Append("{ type:'").Append(evt).Append("', target:'#").Append(JsEscape(targetId, '\'')).Append("'");
                                sb.Append(", currentTarget:'#").Append(JsEscape(curId, '\'')).Append("', bubbles:true, cancelable:true");
                                // Append extra props once (based on original event)
                                if (extra != null)
                                {
                                    foreach (var kv in extra)
                                    {
                                        if (string.IsNullOrEmpty(kv.Key)) continue;
                                        sb.Append(", ").Append(kv.Key).Append(":");
                                        bool isBool = string.Equals(kv.Value, "true", StringComparison.OrdinalIgnoreCase) || string.Equals(kv.Value, "false", StringComparison.OrdinalIgnoreCase);
                                        double numTmp;
                                        if (isBool) sb.Append(kv.Value.ToLowerInvariant());
                                        else if (double.TryParse(kv.Value, out numTmp)) sb.Append(kv.Value);
                                        else { sb.Append("'").Append(JsEscape(kv.Value ?? "", '\'')).Append("'"); }
                                    }
                                }
                                sb.Append(" }");
                                var payload = sb.ToString();
                                _stopPropagationRequested = false;
                                try { RunInline(fn + "(" + payload + ")", _ctx); } catch { }
                                if (_stopPropagationRequested) { stop = true; break; }
                            }
                        }
                    }
                    catch { }
                });
            }
            catch { }
        }

        // (optional) let the host raise element events by id - call this from your UI layer
        public void RaiseElementEventById(string id, string evt) => FireElementEvent(id, evt);

        // Extended raise API with extra props
        public void RaiseElementEvent(string id, string evt, string value = null, bool? isChecked = null, double? clientX = null, double? clientY = null)
        {
            var extra = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(id)) extra["id"] = id;
            if (!string.IsNullOrWhiteSpace(value)) extra["value"] = value;
            if (isChecked.HasValue) extra["checked"] = isChecked.Value ? "true" : "false";
            if (clientX.HasValue) extra["clientX"] = clientX.Value.ToString(CultureInfo.InvariantCulture);
            if (clientY.HasValue) extra["clientY"] = clientY.Value.ToString(CultureInfo.InvariantCulture);
            FireElementEvent(id, evt, extra);
        }

        // Synchronous variant that returns whether default should be canceled.
        public bool RaiseElementEventSync(string id, string evt, string value = null, bool? isChecked = null, double? clientX = null, double? clientY = null)
        {
            var extra = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(id)) extra["id"] = id;
            if (!string.IsNullOrWhiteSpace(value)) extra["value"] = value;
            if (isChecked.HasValue) extra["checked"] = isChecked.Value ? "true" : "false";
            if (clientX.HasValue) extra["clientX"] = clientX.Value.ToString(CultureInfo.InvariantCulture);
            if (clientY.HasValue) extra["clientY"] = clientY.Value.ToString(CultureInfo.InvariantCulture);
            return DispatchElementEventSync(id, evt, extra);
        }

        private bool DispatchElementEventSync(string id, string evt, Dictionary<string, string> extra)
        {
            bool canceled = false;
            try
            {
                var targetId = id ?? string.Empty;
                // Build bubbling chain: element and its ancestors that have ids
                var chain = new List<string>();
                try
                {
                    LiteElement start = null;
                    if (_domRoot != null && !string.IsNullOrWhiteSpace(id))
                    {
                        foreach (var n in _domRoot.Descendants())
                        {
                            string vid = null;
                            if (n.Attr != null && n.Attr.TryGetValue("id", out vid) && string.Equals(vid, id, StringComparison.Ordinal))
                            { start = n; break; }
                        }
                    }
                    if (start == null)
                    {
                        if (!string.IsNullOrWhiteSpace(id)) chain.Add(id);
                    }
                    else
                    {
                        for (var cur = start; cur != null; cur = cur.Parent)
                        {
                            string cid = null; try { if (cur.Attr != null) cur.Attr.TryGetValue("id", out cid); } catch { }
                            if (!string.IsNullOrWhiteSpace(cid)) chain.Add(cid);
                        }
                    }
                }
                catch { if (!string.IsNullOrWhiteSpace(id)) chain.Add(id); }

                bool stop = false;
                foreach (var curId in chain)
                {
                    if (stop) break;
                    Dictionary<string, List<string>> byEvt; if (!_evtEl.TryGetValue(curId, out byEvt) || byEvt == null) continue;
                    List<string> list; if (!byEvt.TryGetValue(evt, out list) || list == null) continue;

                    foreach (var fn in list.ToArray())
                    {
                        var sb = new StringBuilder();
                        sb.Append("{ type:'").Append(evt).Append("', target:'#").Append(JsEscape(targetId, '\'')).Append("'");
                        sb.Append(", currentTarget:'#").Append(JsEscape(curId, '\'')).Append("', bubbles:true, cancelable:true");
                        if (extra != null)
                        {
                            foreach (var kv in extra)
                            {
                                if (string.IsNullOrEmpty(kv.Key)) continue;
                                sb.Append(", ").Append(kv.Key).Append(":");
                                bool isBool = string.Equals(kv.Value, "true", StringComparison.OrdinalIgnoreCase) || string.Equals(kv.Value, "false", StringComparison.OrdinalIgnoreCase);
                                double numTmp;
                                if (isBool) sb.Append(kv.Value.ToLowerInvariant());
                                else if (double.TryParse(kv.Value, out numTmp)) sb.Append(kv.Value);
                                else { sb.Append("'").Append(JsEscape(kv.Value ?? "", '\'')).Append("'"); }
                            }
                        }
                        sb.Append(" }");
                        var payload = sb.ToString();
                        _stopPropagationRequested = false;
                        bool cancelThis = false;
                        try { cancelThis = RunInline(fn + "(" + payload + ")", _ctx); } catch { }
                        if (cancelThis) canceled = true;
                        if (_stopPropagationRequested) { stop = true; break; }
                    }
                }
            }
            catch { }
            return canceled;
        }

        // Synchronous hook for XAML: check if an element has a handler for evt (e.g., click/submit)
        public bool HasHandlerFor(string id, string evt)
        {
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(evt)) return false;
            try
            {
                Dictionary<string, List<string>> byEvt; if (!_evtEl.TryGetValue(id, out byEvt) || byEvt == null) return false;
                List<string> list; if (!byEvt.TryGetValue(evt, out list) || list == null) return false;
                return list.Count > 0;
            }
            catch { return false; }
        }


        // ---------------- Intervals ----------------
        private int ScheduleInterval(string codeOrFn, int ms, bool isFnName)
        {
            if (ms < 0) ms = 0;
            var id = Interlocked.Increment(ref _nextIntervalId);
            Timer t = null;
            var repaintHost = _host as IJsHostRepaint;
            TimerCallback tick = _ =>
            {
                try
                {
                    Action run = () => {
                        try
                        {
                            if (isFnName) RunInline(codeOrFn + "()", _ctx);
                            else RunInline(codeOrFn, _ctx);
                        }
                        catch { }
                    };
                    if (repaintHost != null) repaintHost.InvokeOnUiThread(run); else run();
                }
                catch { }
            };
            t = new Timer(tick, null, ms, ms <= 0 ? 1 : ms);
            lock (_intervals) _intervals[id] = t;
            return id;
        }

        private void ClearInterval(int id)
        {
            lock (_intervals)
            {
                Timer t; if (_intervals.TryGetValue(id, out t))
                {
                    try { t.Dispose(); } catch { }
                    _intervals.Remove(id);
                }
            }
        }

        // ---------------- rAF (approx 60 FPS using timeout ~16ms) ----------------
        private int RequestAnimationFrame(string fnName)
        {
            var id = Interlocked.Increment(ref _nextRafId);
            var repaintHost = _host as IJsHostRepaint;
            Timer t = new Timer(_ =>
            {
                try
                {
                    Action run = () => { try { RunInline(fnName + "(Date.now&&Date.now()||0)", _ctx); } catch { } };
                    if (repaintHost != null) repaintHost.InvokeOnUiThread(run); else run();
                }
                catch { }
                finally { CancelAnimationFrame(id); }
            }, null, 16, Timeout.Infinite);
            lock (_rafs) _rafs[id] = t;
            return id;
        }

        private void CancelAnimationFrame(int id)
        {
            lock (_rafs)
            {
                Timer t; if (_rafs.TryGetValue(id, out t))
                {
                    try { t.Dispose(); } catch { }
                    _rafs.Remove(id);
                }
            }
        }

        // ---------------- Storage ----------------
        private static string OriginKey(Uri u)
        {
            if (u == null) return "null://";
            var port = u.IsDefaultPort ? "" : (":" + u.Port);
            return (u.Scheme ?? "http") + "://" + (u.Host ?? "localhost") + port;
        }

        private Dictionary<string, string> GetLocalStorageFor(Uri baseUri)
        {
            var key = OriginKey(baseUri);
            lock (_storageLock)
            {
                Dictionary<string, string> bag;
                if (!_localStorageMap.TryGetValue(key, out bag))
                {
                    bag = new Dictionary<string, string>(StringComparer.Ordinal);
                    _localStorageMap[key] = bag;
                }
                return bag;
            }
        }

        private Dictionary<string, string> GetSessionStorageFor(Uri baseUri)
        {
            var key = OriginKey(baseUri);
            lock (_storageLock)
            {
                Dictionary<string, string> bag;
                if (!_sessionStorageMap.TryGetValue(key, out bag))
                {
                    bag = new Dictionary<string, string>(StringComparer.Ordinal);
                    _sessionStorageMap[key] = bag;
                }
                return bag;
            }
        }

        // Persist localStorage to disk (best-effort)
        private async Task SaveLocalStorageAsync()
        {
            try
            {
                var folder = Windows.Storage.ApplicationData.Current.LocalFolder;
                var file = await folder.CreateFileAsync(LocalStorageFile, Windows.Storage.CreationCollisionOption.ReplaceExisting);
                var sb = new StringBuilder();
                lock (_storageLock)
                {
                    foreach (var origin in _localStorageMap)
                    {
                        if (origin.Value == null) continue;
                        foreach (var kv in origin.Value)
                        {
                            var line = (origin.Key ?? "") + "\t" + (kv.Key ?? "") + "\t" + (kv.Value ?? "");
                            sb.AppendLine(line);
                        }
                    }
                }
                await Windows.Storage.FileIO.WriteTextAsync(file, sb.ToString());
            }
            catch { }
        }

        private async Task RestoreLocalStorageAsync()
        {
            try
            {
                var folder = Windows.Storage.ApplicationData.Current.LocalFolder;
                var file = await folder.GetFileAsync(LocalStorageFile);
                var text = await Windows.Storage.FileIO.ReadTextAsync(file);
                if (string.IsNullOrWhiteSpace(text)) return;
                lock (_storageLock)
                {
                    foreach (var ln in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        try
                        {
                            var parts = ln.Split('\t');
                            if (parts.Length < 3) continue;
                            Dictionary<string, string> bag;
                            if (!_localStorageMap.TryGetValue(parts[0], out bag) || bag == null)
                            {
                                bag = new Dictionary<string, string>(StringComparer.Ordinal);
                                _localStorageMap[parts[0]] = bag;
                            }
                            bag[parts[1]] = parts[2];
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        // ---------------- Cookies (best-effort via CookieBridge) ----------------
        private void SetCookieString(Uri scope, string cookieString)
        {
            try
            {
                if (CookieBridge == null || scope == null || string.IsNullOrWhiteSpace(cookieString)) return;
                var jar = CookieBridge(scope);
                if (jar == null) return;
                jar.SetCookies(scope, cookieString);
            }
            catch { }
        }

        private string GetCookieString(Uri scope)
        {
            try
            {
                if (CookieBridge == null || scope == null) return "";
                var jar = CookieBridge(scope);
                if (jar == null) return "";
                var coll = jar.GetCookies(scope);
                if (coll == null || coll.Count == 0) return "";

                var sb = new StringBuilder();
                bool first = true;

                foreach (System.Net.Cookie cookie in coll)
                {
                    if (!first) sb.Append("; ");
                    first = false;

                    sb.Append(cookie.Name)
                      .Append('=')
                      .Append(cookie.Value ?? string.Empty);
                }

                return sb.ToString();

            }
            catch { return ""; }
        }

        // ---------------- History ----------------
        private static string BaseWithoutFragment(Uri u)
        {
            try
            {
                if (u == null) return null;
                return u.GetComponents(UriComponents.SchemeAndServer | UriComponents.PathAndQuery, UriFormat.UriEscaped);
            }
            catch { return u != null ? ((u.Scheme ?? "") + "://" + (u.Host ?? "") + (u.PathAndQuery ?? "")) : null; }
        }

        private void HistoryPush(Uri u)
        {
            if (u == null) return;
            Uri prev = null; if (_historyIndex >= 0 && _historyIndex < _history.Count) prev = _history[_historyIndex];
            if (_historyIndex >= 0 && _historyIndex < _history.Count - 1)
                _history.RemoveRange(_historyIndex + 1, _history.Count - (_historyIndex + 1));
            _history.Add(u);
            _historyIndex = _history.Count - 1;
            try { if (prev != null && string.Equals(BaseWithoutFragment(prev), BaseWithoutFragment(u), StringComparison.OrdinalIgnoreCase) && !string.Equals(prev.Fragment ?? "", u.Fragment ?? "", StringComparison.Ordinal)) FireWindowEvent("hashchange"); } catch { }
        }

        private void HistoryReplace(Uri u)
        {
            if (u == null) return;
            Uri prev = null; if (_historyIndex >= 0 && _historyIndex < _history.Count) prev = _history[_historyIndex];
            if (_historyIndex < 0) { _history.Add(u); _historyIndex = _history.Count - 1; }
            else _history[_historyIndex] = u;
            try { if (prev != null && string.Equals(BaseWithoutFragment(prev), BaseWithoutFragment(u), StringComparison.OrdinalIgnoreCase) && !string.Equals(prev.Fragment ?? "", u.Fragment ?? "", StringComparison.Ordinal)) FireWindowEvent("hashchange"); } catch { }
        }

        private void HistoryGo(int delta)
        {
            var target = _historyIndex + delta;
            if (target < 0 || target >= _history.Count) return;
            _historyIndex = target;
            try { _host.Navigate(_history[_historyIndex]); } catch { }
            FireWindowEvent("popstate");
        }
        // Handles Phase 1/2/3 builtins; returns true if the line was handled.
        private bool HandlePhase123Builtins(string line, JsContext ctx)
        {
            // ---------- addEventListener / removeEventListener ----------
            var mAddEvt = Regex.Match(line, @"^(?<tgt>document|window)\s*\.addEventListener\s*\(\s*['""](?<evt>[^'""]+)['""]\s*,\s*(?<fn>[A-Za-z_$][A-Za-z0-9_$]*)\s*\)\s*;?$", RegexOptions.IgnoreCase);
            if (mAddEvt.Success)
            {
                var tgt = mAddEvt.Groups["tgt"].Value.ToLowerInvariant();
                var evt = mAddEvt.Groups["evt"].Value;
                var fn = mAddEvt.Groups["fn"].Value;
                if (tgt == "document") RegisterListener(_evtDoc, evt, fn); else RegisterListener(_evtWin, evt, fn);
                return true;
            }
            var mRemEvt = Regex.Match(line, @"^(?<tgt>document|window)\s*\.removeEventListener\s*\(\s*['""](?<evt>[^'""]+)['""]\s*,\s*(?<fn>[A-Za-z_$][A-Za-z0-9_$]*)\s*\)\s*;?$", RegexOptions.IgnoreCase);
            if (mRemEvt.Success)
            {
                var tgt = mRemEvt.Groups["tgt"].Value.ToLowerInvariant();
                var evt = mRemEvt.Groups["evt"].Value;
                var fn = mRemEvt.Groups["fn"].Value;
                if (tgt == "document") RemoveListener(_evtDoc, evt, fn); else RemoveListener(_evtWin, evt, fn);
                return true;
            }

            // ---------- setInterval / clearInterval ----------
            var mSI = Regex.Match(line, @"^\s*setInterval\s*\(\s*(?:['""](?<code>.*?)['""]|(?<fn>[A-Za-z_$][A-Za-z0-9_$]*))\s*,\s*(?<ms>\d+)\s*\)\s*;?$", RegexOptions.IgnoreCase);
            if (mSI.Success)
            {
                var ms = 0; int.TryParse(mSI.Groups["ms"].Value, out ms);
                var code = mSI.Groups["code"].Success ? mSI.Groups["code"].Value : null;
                var fn = mSI.Groups["fn"].Success ? mSI.Groups["fn"].Value : null;
                var id = ScheduleInterval(code ?? fn, ms, isFnName: fn != null);
                try { _host.SetStatus("setInterval id=" + id); } catch { }
                return true;
            }
            var mCI = Regex.Match(line, @"^\s*clearInterval\s*\(\s*(?<id>\d+)\s*\)\s*;?$", RegexOptions.IgnoreCase);
            if (mCI.Success) { int id; if (int.TryParse(mCI.Groups["id"].Value, out id)) ClearInterval(id); return true; }

            // ---------- requestAnimationFrame / cancelAnimationFrame ----------
            var mRaf = Regex.Match(line, @"^\s*requestAnimationFrame\s*\(\s*(?<fn>[A-Za-z_$][A-Za-z0-9_$]*)\s*\)\s*;?$", RegexOptions.IgnoreCase);
            if (mRaf.Success) { var id = RequestAnimationFrame(mRaf.Groups["fn"].Value); try { _host.SetStatus("rAF id=" + id); } catch { } return true; }
            var mCRaf = Regex.Match(line, @"^\s*cancelAnimationFrame\s*\(\s*(?<id>\d+)\s*\)\s*;?$", RegexOptions.IgnoreCase);
            if (mCRaf.Success) { int id; if (int.TryParse(mCRaf.Groups["id"].Value, out id)) CancelAnimationFrame(id); return true; }

            // ---------- localStorage ----------
            var mLSset = Regex.Match(line, @"^\s*localStorage\s*\.setItem\s*\(\s*['""](?<k>.+?)['""]\s*,\s*['""](?<v>.*?)['""]\s*\)\s*;?$", RegexOptions.IgnoreCase);
            if (mLSset.Success)
            {
                var bag = GetLocalStorageFor(ctx?.BaseUri ?? _ctx?.BaseUri);
                lock (_storageLock) bag[mLSset.Groups["k"].Value] = mLSset.Groups["v"].Value;
                return true;
            }
            var mLSgetCb = Regex.Match(line, @"^\s*localStorage\s*\.getItem\s*\(\s*['""](?<k>.+?)['""]\s*,\s*(?<fn>[A-Za-z_$][A-Za-z0-9_$]*)\s*\)\s*;?$", RegexOptions.IgnoreCase);
            if (mLSgetCb.Success)
            {
                var bag = GetLocalStorageFor(ctx?.BaseUri ?? _ctx?.BaseUri);
                string val = null; lock (_storageLock) bag.TryGetValue(mLSgetCb.Groups["k"].Value, out val);
                var esc = JsEscape(val ?? "", '\''); EnqueueMicrotask(() => { try { RunInline(mLSgetCb.Groups["fn"].Value + "('" + esc + "')", _ctx); } catch { } });
                return true;
            }
            var mLSrem = Regex.Match(line, @"^\s*localStorage\s*\.removeItem\s*\(\s*['""](?<k>.+?)['""]\s*\)\s*;?$", RegexOptions.IgnoreCase);
            if (mLSrem.Success)
            {
                var bag = GetLocalStorageFor(ctx?.BaseUri ?? _ctx?.BaseUri);
                lock (_storageLock) bag.Remove(mLSrem.Groups["k"].Value);
                return true;
            }
            if (Regex.IsMatch(line, @"^\s*localStorage\s*\.clear\s*\(\s*\)\s*;?$", RegexOptions.IgnoreCase))
            {
                var bag = GetLocalStorageFor(ctx?.BaseUri ?? _ctx?.BaseUri);
                lock (_storageLock) bag.Clear();
                try { var _ = SaveLocalStorageAsync(); } catch { }
                return true;
            }

            // ---------- sessionStorage (in-memory only) ----------
            var mSSset = Regex.Match(line, @"^\s*sessionStorage\s*\.setItem\s*\(\s*['\""](?<k>.+?)['\""]\s*,\s*['\""](?<v>.*?)['\""]\s*\)\s*;?$", RegexOptions.IgnoreCase);
            if (mSSset.Success)
            {
                var bagSS = GetSessionStorageFor(ctx?.BaseUri ?? _ctx?.BaseUri);
                lock (_storageLock) bagSS[mSSset.Groups["k"].Value] = mSSset.Groups["v"].Value;
                return true;
            }
            var mSSget = Regex.Match(line, @"^\s*sessionStorage\s*\.getItem\s*\(\s*['\""](?<k>.+?)['\""]\s*,\s*(?<fn>[A-Za-z_$][A-Za-z0-9_$]*)\s*\)\s*;?$", RegexOptions.IgnoreCase);
            if (mSSget.Success)
            {
                var bagSS = GetSessionStorageFor(ctx?.BaseUri ?? _ctx?.BaseUri);
                string vSS = null; lock (_storageLock) bagSS.TryGetValue(mSSget.Groups["k"].Value, out vSS);
                var escSS = JsEscape(vSS ?? "", '\''); EnqueueMicrotask(() => { try { RunInline(mSSget.Groups["fn"].Value + "('" + escSS + "')", _ctx); } catch { } });
                return true;
            }
            var mSSrem = Regex.Match(line, @"^\s*sessionStorage\s*\.removeItem\s*\(\s*['\""](?<k>.+?)['\""]\s*\)\s*;?$", RegexOptions.IgnoreCase);
            if (mSSrem.Success)
            {
                var bagSS = GetSessionStorageFor(ctx?.BaseUri ?? _ctx?.BaseUri);
                lock (_storageLock) bagSS.Remove(mSSrem.Groups["k"].Value);
                return true;
            }
            if (Regex.IsMatch(line, @"^\s*sessionStorage\s*\.clear\s*\(\s*\)\s*;?$", RegexOptions.IgnoreCase))
            {
                var bagSS = GetSessionStorageFor(ctx?.BaseUri ?? _ctx?.BaseUri);
                lock (_storageLock) bagSS.Clear();
                return true;
            }

            // ---------- document.cookie ----------
            var mCset = Regex.Match(line, @"^\s*document\s*\.cookie\s*=\s*['""](?<c>.+?)['""]\s*;?$", RegexOptions.IgnoreCase);
            if (mCset.Success) { SetCookieString(ctx?.BaseUri ?? _ctx?.BaseUri, mCset.Groups["c"].Value); return true; }
            var mCget = Regex.Match(line, @"^\s*__getCookie\s*\(\s*(?<fn>[A-Za-z_$][A-Za-z0-9_$]*)\s*\)\s*;?$", RegexOptions.IgnoreCase); // host helper
            if (mCget.Success)
            {
                var s = GetCookieString(ctx?.BaseUri ?? _ctx?.BaseUri);
                var esc = JsEscape(s ?? "", '\'');
                EnqueueMicrotask(() => { try { RunInline(mCget.Groups["fn"].Value + "('" + esc + "')", _ctx); } catch { } });
                return true;
            }

            // ---------- classList on element by id ----------
            var mCls = Regex.Match(line, @"^\s*document\s*\.\s*getElementById\s*\(\s*['""](?<id>.+?)['""]\s*\)\s*\.classList\s*\.(?<op>add|remove|toggle)\s*\(\s*['""](?<cls>.+?)['""]\s*\)\s*;?$", RegexOptions.IgnoreCase);
            if (mCls.Success && _domRoot != null)
            {
                var id = mCls.Groups["id"].Value; var op = mCls.Groups["op"].Value; var cls = mCls.Groups["cls"].Value;
                var doc = new JsDocument(this, _domRoot);
                var el = doc.getElementById(id) as JsDomElement;
                if (el != null)
                {
                    var classes = el.getAttribute("class") ?? "";
                    var set = new HashSet<string>((classes ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
                    if (op == "add") set.Add(cls);
                    else if (op == "remove") set.Remove(cls);
                    else if (op == "toggle") { if (!set.Add(cls)) set.Remove(cls); }
                    el.setAttribute("class", string.Join(" ", set.ToArray()));
                }
                return true;
            }

            // ---------- history ----------
            var mPush = Regex.Match(line, @"^\s*history\s*\.pushState\s*\(\s*.*?,\s*['""](?<url>.*?)['""]\s*\)\s*;?$", RegexOptions.IgnoreCase);
            if (mPush.Success)
            {
                var u = Resolve(ctx?.BaseUri ?? _ctx?.BaseUri, mPush.Groups["url"].Value);
                if (u != null) { HistoryPush(u); try { _host.SetStatus("pushState -> " + u); } catch { } }
                return true;
            }
            var mRep = Regex.Match(line, @"^\s*history\s*\.replaceState\s*\(\s*.*?,\s*['""](?<url>.*?)['""]\s*\)\s*;?$", RegexOptions.IgnoreCase);
            if (mRep.Success)
            {
                var u = Resolve(ctx?.BaseUri ?? _ctx?.BaseUri, mRep.Groups["url"].Value);
                if (u != null) { HistoryReplace(u); try { _host.SetStatus("replaceState -> " + u); } catch { } }
                return true;
            }
            if (Regex.IsMatch(line, @"^\s*history\s*\.back\s*\(\s*\)\s*;?$", RegexOptions.IgnoreCase)) { HistoryGo(-1); return true; }
            if (Regex.IsMatch(line, @"^\s*history\s*\.forward\s*\(\s*\)\s*;?$", RegexOptions.IgnoreCase)) { HistoryGo(1); return true; }
            var mGo = Regex.Match(line, @"^\s*history\s*\.go\s*\(\s*(?<n>-?\d+)\s*\)\s*;?$", RegexOptions.IgnoreCase);
            if (mGo.Success) { int n; if (int.TryParse(mGo.Groups["n"].Value, out n)) HistoryGo(n); return true; }

            // ---------- atob / btoa for innerText ----------
            var mAtob = Regex.Match(line, @"^\s*document\s*\.\s*getElementById\s*\(\s*['""](?<id>.+?)['""]\s*\)\s*\.innerText\s*=\s*atob\s*\(\s*['""](?<b64>.*?)['""]\s*\)\s*;?$", RegexOptions.IgnoreCase);
            if (mAtob.Success && _domRoot != null)
            {
                try
                {
                    var id = mAtob.Groups["id"].Value; var b = mAtob.Groups["b64"].Value;
                    var bytes = Convert.FromBase64String(b);
                    var txt = Encoding.UTF8.GetString(bytes, 0, bytes.Length);
                    var doc = new JsDocument(this, _domRoot);
                    var el = doc.getElementById(id) as JsDomElement;
                    if (el != null) { el.innerText = txt; RequestRepaint(); }
                }
                catch { }
                return true;
            }
            // document.getElementById('id').addEventListener('evt', fn)
            var mElAdd = Regex.Match(line,
                @"^\s*document\s*\.getElementById\s*\(\s*['""](?<id>.+?)['""]\s*\)\s*\.addEventListener\s*\(\s*['""](?<evt>[^'""]+)['""]\s*,\s*(?<fn>[A-Za-z_$][A-Za-z0-9_$]*)\s*\)\s*;?$",
                RegexOptions.IgnoreCase);
            if (mElAdd.Success)
            {
                RegisterElementListener(mElAdd.Groups["id"].Value, mElAdd.Groups["evt"].Value, mElAdd.Groups["fn"].Value);
                return true;
            }

            // document.getElementById('id').removeEventListener('evt', fn)
            var mElRem = Regex.Match(line,
                @"^\s*document\s*\.getElementById\s*\(\s*['""](?<id>.+?)['""]\s*\)\s*\.removeEventListener\s*\(\s*['""](?<evt>[^'""]+)['""]\s*,\s*(?<fn>[A-Za-z_$][A-Za-z0-9_$]*)\s*\)\s*;?$",
                RegexOptions.IgnoreCase);
            if (mElRem.Success)
            {
                RemoveElementListener(mElRem.Groups["id"].Value, mElRem.Groups["evt"].Value, mElRem.Groups["fn"].Value);
                return true;
            }
            var mBtoa = Regex.Match(line, @"^\s*document\s*\.\s*getElementById\s*\(\s*['""](?<id>.+?)['""]\s*\)\s*\.innerText\s*=\s*btoa\s*\(\s*['""](?<txt>.*?)['""]\s*\)\s*;?$", RegexOptions.IgnoreCase);
            if (mBtoa.Success && _domRoot != null)
            {
                try
                {
                    var id = mBtoa.Groups["id"].Value; var t = mBtoa.Groups["txt"].Value;
                    var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(t ?? ""));
                    var doc = new JsDocument(this, _domRoot);
                    var el = doc.getElementById(id) as JsDomElement;
                    if (el != null) { el.innerText = b64; RequestRepaint(); }
                }
                catch { }
                return true;
            }

            return false; // not handled here
        }

        // ----------- JS-0 (always on) patterns (no RegexOptions.Compiled for WP/UWP AOT) -----------
        private static readonly Regex RxXhrNew = new Regex(
            @"^\s*__xhr_new\s*\(\s*['""](?<id>.+?)['""]\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);

        private static readonly Regex RxXhrOpen = new Regex(
            @"^\s*__xhr_open\s*\(\s*['""](?<id>.+?)['""]\s*,\s*['""](?<m>.+?)['""]\s*,\s*['""](?<url>.+?)['""]\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);

        private static readonly Regex RxXhrSetHdr = new Regex(
            @"^\s*__xhr_setRequestHeader\s*\(\s*['""](?<id>.+?)['""]\s*,\s*['""](?<n>.+?)['""]\s*,\s*['""](?<v>.*?)['""]\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);

        private static readonly Regex RxXhrSend = new Regex(
            @"^\s*__xhr_send\s*\(\s*['""](?<id>.+?)['""](?:\s*,\s*['""](?<body>.*?)['""])?\s*,\s*(?<onload>[A-Za-z_$][A-Za-z0-9_$]*)\s*(?:\s*,\s*(?<onerror>[A-Za-z_$][A-Za-z0-9_$]*))?\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);

        private static readonly Regex RxXhrDeliver = new Regex(
            @"^\s*__xhr_deliver\s*\(\s*['""](?<token>.+?)['""]\s*,\s*(?<fn>[A-Za-z_$][A-Za-z0-9_$]*)\s*,\s*(?<status>-?\d+)\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);

        private static readonly Regex RxHrefAssign = new Regex(
            @"^\s*location\s*\.\s*href\s*=\s*(['""])(?<url>.+?)\1\s*;?\s*$",
            RegexOptions.IgnoreCase);

        private static readonly Regex RxAssignCall = new Regex(
            @"^\s*location\s*\.\s*assign\s*\(\s*(['""])(?<url>.+?)\1\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);

        private static readonly Regex RxReplaceCall = new Regex(
            @"^\s*location\s*\.\s*replace\s*\(\s*(['""])(?<url>.+?)\1\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);

        private static readonly Regex RxWindowLoc = new Regex(
            @"^\s*window\s*\.\s*location\s*(?:\.href)?\s*=\s*(['""])(?<url>.+?)\1\s*;?\s*$",
            RegexOptions.IgnoreCase);

        private static readonly Regex RxAlert = new Regex(
            @"^\s*alert\s*\(\s*(['""])(?<msg>.*?)\1\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);

        private static readonly Regex RxConsoleLog = new Regex(
            @"^\s*console\s*\.\s*log\s*\(\s*(['""])(?<msg>.*?)\1\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);

        private static readonly Regex RxGetByIdInnerTextAssign = new Regex(
            @"^\s*document\s*\.\s*getElementById\s*\(\s*(['""])(?<id>.+?)\1\s*\)\s*\.\s*innerText\s*=\s*(['""])(?<val>.*?)\3\s*;?\s*$",
            RegexOptions.IgnoreCase);

        private static readonly Regex RxGetByIdSetAttr = new Regex(
            @"^\s*document\s*\.\s*getElementById\s*\(\s*(['""])(?<id>.+?)\1\s*\)\s*\.\s*setAttribute\s*\(\s*(['""])(?<an>.+?)\3\s*,\s*(['""])(?<av>.*?)\5\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);

        private static readonly Regex RxReturnFalse = new Regex(
            @"^\s*return\s+false\s*;?\s*$",
            RegexOptions.IgnoreCase);

        private static readonly Regex RxEventPreventDefault = new Regex(
            @"^\s*event\s*\.\s*preventDefault\s*\(\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);
        private static readonly Regex RxEventStopPropagation = new Regex(
            @"^\s*event\s*\.\s*stopPropagation\s*\(\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);

        private static readonly Regex RxSetTimeout = new Regex(
            @"^\s*setTimeout\s*\(\s*(['""])(?<code>.*?)\1\s*,\s*(?<ms>\d+)\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);

        private static readonly Regex RxClearTimeout = new Regex(
            @"^\s*clearTimeout\s*\(\s*(?<id>\d+)\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);

        private static readonly Regex RxSetTimeoutFn = new Regex(
            @"^\s*setTimeout\s*\(\s*(?<fn>[A-Za-z_$][A-Za-z0-9_$]*)\s*,\s*(?<ms>\d+)\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);

        // setInterval/clearInterval (mirror setTimeout patterns)
        private static readonly Regex RxSetInterval = new Regex(
            @"^\s*setInterval\s*\(\s*(['""])(?<code>.*?)\1\s*,\s*(?<ms>\d+)\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);
        private static readonly Regex RxSetIntervalFn = new Regex(
            @"^\s*setInterval\s*\(\s*(?<fn>[A-Za-z_$][A-Za-z0-9_$]*)\s*,\s*(?<ms>\d+)\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);
        private static readonly Regex RxClearInterval = new Regex(
            @"^\s*clearInterval\s*\(\s*(?<id>\d+)\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);

        private static readonly Regex RxWindowOpen = new Regex(
            @"^\s*window\s*\.\s*open\s*\(\s*([""'])(?<url>.+?)\1(?:\s*,\s*([""'])(?<target>.+?)\3)?\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase
        );

        private static readonly Regex RxLocationReload = new Regex(
            @"^\s*(?:window\s*\.\s*)?location\s*\.\s*reload\s*\(\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);

        private static readonly Regex RxVoidZero = new Regex(
            @"^\s*void\s*\(\s*0\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);

        // Match: document.getElementById("id").style.property = "value";
        private static readonly Regex RxElStyleSet = new Regex(
            @"^\s*document\s*\.\s*getElementById\s*\(\s*([""'])(?<id>.+?)\1\s*\)\s*\.\s*style\s*\.\s*(?<prop>[A-Za-z\-]+)\s*=\s*([""'])(?<val>.*?)\5\s*;?\s*$",
            RegexOptions.IgnoreCase
        );

        // Match: document.getElementById("id").classList.add/remove/toggle("class");
        private static readonly Regex RxElClassListOp = new Regex(
            @"^\s*document\s*\.\s*getElementById\s*\(\s*([""'])(?<id>.+?)\1\s*\)\s*\.\s*classList\s*\.\s*(?<op>add|remove|toggle)\s*\(\s*([""'])(?<cls>.+?)\5\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase
        );

        // Match: document.getElementById("id").onclick = handlerFn;
        private static readonly Regex RxElOnAssign = new Regex(
            @"^\s*document\s*\.\s*getElementById\s*\(\s*([""'])(?<id>.+?)\1\s*\)\s*\.\s*on(?<evt>[a-z]+)\s*=\s*(?<fn>[A-Za-z_$][A-Za-z0-9_$]*)\s*;?\s*$",
            RegexOptions.IgnoreCase
        );

        // Match: history.pushState(anything, "title", "url");
        private static readonly Regex RxHistoryPush = new Regex(
            @"^\s*history\s*\.\s*pushState\s*\(.*?,\s*(?:([""']).*?\1\s*,\s*)?([""'])(?<url>.+?)\2\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase
        );

        // Match: history.replaceState(anything, "title", "url");
        private static readonly Regex RxHistoryReplace = new Regex(
            @"^\s*history\s*\.\s*replaceState\s*\(.*?,\s*(?:([""']).*?\1\s*,\s*)?([""'])(?<url>.+?)\2\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase
        );

        private static readonly Regex RxFetchText = new Regex(
            @"^\s*fetchText\s*\(\s*(['""])(?<url>.*?)\1\s*,\s*(['""])(?<id>.*?)\3\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);
        private static readonly Regex RxFetchThen = new Regex(
            @"^\s*fetch\s*\(\s*(['""])(?<url>.*?)\1\s*\)\s*\.then\s*\(\s*(['""])(?<code>.*?)\3\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);
        private static readonly Regex RxFetchThenFunc = new Regex(
            @"^\s*fetch\s*\(\s*(['""])(?<url>.*?)\1\s*\)\s*\.then\s*\(\s*(?<fn>[A-Za-z_$][A-Za-z0-9_$]*)\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);

        private static readonly Regex RxPromiseThenFunc = new Regex(
            @"^\s*Promise\s*\.\s*resolve\s*\(\s*\)\s*\.then\s*\(\s*(?<fn>[A-Za-z_$][A-Za-z0-9_$]*)\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);

        private static readonly Regex RxNewMutationObserver = new Regex(
            @"^\s*new\s+MutationObserver\s*\(\s*(?<fn>[A-Za-z_$][A-Za-z0-9_$]*)\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase);
        private void XhrNew(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return;
            lock (_xhrLock) _xhr[id] = new XhrState { Id = id, Method = "GET" };
        }

        private void XhrOpen(string id, string method, string url, JsContext ctx)
        {
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(method) || string.IsNullOrWhiteSpace(url)) return;
            Uri resolved = Resolve(ctx?.BaseUri ?? _ctx?.BaseUri, url);
            if (resolved == null) return;
            lock (_xhrLock)
            {
                XhrState st;
                if (!_xhr.TryGetValue(id, out st)) { st = new XhrState { Id = id }; _xhr[id] = st; }
                st.Method = method.ToUpperInvariant();
                st.Url = resolved;
            }
        }

        private void XhrSetHeader(string id, string name, string value)
        {
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) return;
            lock (_xhrLock)
            {
                XhrState st; if (!_xhr.TryGetValue(id, out st)) return;
                st.Headers[name] = value ?? "";
            }
        }

        private void XhrSend(string id, string body, string onloadFn, string onerrorFn, JsContext ctx)
        {
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(onloadFn)) return;

            XhrState st;
            lock (_xhrLock)
            {
                if (!_xhr.TryGetValue(id, out st)) { return; }
                st.Body = body;
                st.OnLoadFn = onloadFn;
                st.OnErrorFn = onerrorFn;
            }

            if (st.Url == null) return;

            Task.Run(async () =>
            {
                int status = -1;
                string text = null;
                Exception error = null;

                try
                {
                    var handler = CreateManagedHandler(st.Url);
                    using (var client = new System.Net.Http.HttpClient(handler))
                    {
                        var req = new HttpRequestMessage(new HttpMethod(st.Method ?? "GET"), st.Url);
                        BuildSafeSubresourceHeaders(req, ctx?.BaseUri ?? _ctx?.BaseUri);

                        foreach (var kv in st.Headers)
                            try { req.Headers.TryAddWithoutValidation(kv.Key, kv.Value); } catch { }

                        if (!string.IsNullOrEmpty(st.Body) && st.Method != null &&
                           (string.Equals(st.Method, "POST", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(st.Method, "PUT", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(st.Method, "PATCH", StringComparison.OrdinalIgnoreCase)))
                        {
                            string ct = null; st.Headers.TryGetValue("Content-Type", out ct);
                            req.Content = new StringContent(st.Body, Encoding.UTF8,
                                string.IsNullOrEmpty(ct) ? "application/x-www-form-urlencoded; charset=UTF-8" : ct);
                        }

                        var resp = await client.SendAsync(req).ConfigureAwait(false);
                        status = (int)resp.StatusCode;

                        var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                        string enc = null; try { enc = string.Join(",", resp.Content.Headers.ContentEncoding); } catch { }
                        text = DecodeBytes(bytes, enc);
                    }
                }
                catch (Exception ex)
                {
                    error = ex;
                    status = -1;
                    text = ex.Message ?? "Network error";
                }

                try
                {
                    if (error != null && !string.IsNullOrWhiteSpace(st.OnErrorFn))
                    {
                        var escErr = JsEscape(text ?? "", '\'');
                        EnqueueMicrotask(() => { try { RunInline(st.OnErrorFn + "(" + status + ",'" + escErr + "')", _ctx); } catch { } });
                        return;
                    }

                    var bodyOut = text ?? "";
                    if (bodyOut.Length <= _inlineThreshold)
                    {
                        var esc = JsEscape(bodyOut, '\'');
                        EnqueueMicrotask(() => { try { RunInline(st.OnLoadFn + "(" + status + ",'" + esc + "')", _ctx); } catch { } });
                    }
                    else
                    {
                        var token = RegisterResponseBody(bodyOut);
                        EnqueueMicrotask(() => { try { RunInline("__xhr_deliver('" + token + "'," + st.OnLoadFn + "," + status + ")", _ctx); } catch { } });
                    }
                }
                catch { }
                finally
                {
                    try { lock (_xhrLock) _xhr.Remove(id); } catch { }
                }
            });
        }


        // No full JS engine bundled here; we keep a tiny allowlist (JS-0) for inline handlers.
        public JavaScriptEngine(IJsHost host)
        {
            _host = host ?? new JsHostAdapter(_ => { }, (_, __) => { }, _ => { });
            try { _http = new System.Net.Http.HttpClient(CreateManagedHandler(null)); } catch { _http = new System.Net.Http.HttpClient(); }
            try { var _ = RestoreLocalStorageAsync(); } catch { }
#if !USE_NILJS
            // start a background cleanup task to evict expired or over-capacity response tokens
            if (!_responseCleanupRunning)
            {
                _responseCleanupRunning = true;
                Task.Run(async () =>
                {
                    try
                    {
                        while (_responseCleanupRunning)
                        {
                            try
                            {
                                lock (_responseLock)
                                {
                                    var now = DateTime.UtcNow;
                                    var expired = _responseRegistry.Where(kv => now - kv.Value.Ts > _responseTtl).Select(kv => kv.Key).ToList();
                                    foreach (var k in expired) { _responseRegistry.Remove(k); _responseLru.Remove(k); }
                                    while (_responseLru.Count > _responseCapacity)
                                    {
                                        var last = _responseLru.Last.Value;
                                        _responseLru.RemoveLast();
                                        _responseRegistry.Remove(last);
                                    }
                                }
                            }
                            catch { }
                            await Task.Delay(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                        }
                    }
                    catch { }
                });
            }
#endif
#if USE_NILJS && !WINDOWS_PHONE_APP
            try
            {
                // NiL.JS context initialized here when compiled with USE_NILJS
                _nilInit();
            }
            catch { }
#endif

#if USE_JINT && !WINDOWS_PHONE_APP
            try
            {
                _jint = new Jint.Engine(cfg => cfg.Strict(false));
                InitJintGlobals();
            }
            catch { _jint = null; }
#endif
#if USE_ECMA_EXPERIMENTAL
            try { _exp = new JsInterpreter(); } catch { _exp = null; }
#endif
        }

        // Expose a safe immediate persist for host to call (fire-and-forget)
        public void PersistLocalStorage()
        {
            try { var _ = SaveLocalStorageAsync(); } catch { }
        }

        // Reflection helper: robustly obtain a PropertyInfo across different framework variants.
        private static PropertyInfo GetPropertyBestEffort(object obj, string name)
        {
            if (obj == null || string.IsNullOrEmpty(name)) return null;
            try
            {
                var t = obj.GetType();
                try { var p = t.GetRuntimeProperty(name); if (p != null) return p; } catch { }
                try { var ti = t.GetTypeInfo(); if (ti != null) { var dp = ti.GetDeclaredProperty(name); if (dp != null) return dp; } } catch { }
            }
            catch { }
            return null;
        }

#if USE_NILJS && !WINDOWS_PHONE_APP
        private void _nilInit()
        {
            try
            {
                _nil = new Context();
                _nil.DefineVariable("console").Assign(JSValue.Marshal(new
                {
                    log = new Action<object>((o) => { try { _host.SetStatus(o == null ? string.Empty : o.ToString()); } catch { } })
                }));
                _nil.DefineVariable("alert").Assign(JSValue.Marshal(new Action<object>((o) => { try { _host.SetStatus(o == null ? string.Empty : o.ToString()); } catch { } })));
                _nil.DefineVariable("__host_get_href").Assign(JSValue.Marshal(new Func<string>(() => _ctx != null && _ctx.BaseUri != null ? _ctx.BaseUri.AbsoluteUri : string.Empty)));
                _nil.DefineVariable("__host_set_href").Assign(JSValue.Marshal(new Action<string>((url) => { try { Navigate(url); } catch { } })));
                _nil.DefineVariable("__host_setTimeout_code").Assign(JSValue.Marshal(new Func<string, int, int>((code, ms) => ScheduleTimeout(code ?? string.Empty, ms))));
                _nil.DefineVariable("__host_clearTimeout").Assign(JSValue.Marshal(new Action<int>((id) => { try { ClearTimeout(id); } catch { } })));
                _nil.Eval("if(typeof location==='undefined'){location={};} Object.defineProperty(location,'href',{get:__host_get_href,set:__host_set_href});");
                _nil.Eval("function setTimeout(fn,ms){ if(typeof fn==='function'){ return __host_setTimeout_code('('+fn.toString()+')()', ms|0); } return __host_setTimeout_code(String(fn||''), ms|0);} ");
                _nil.Eval("function clearTimeout(id){ __host_clearTimeout(id|0); }");
                _nil.Eval("if (typeof window==='undefined'){ window = {}; } window.location = location;");
                _nilSyncDocument();
            }
            catch { _nil = null; }
        }

        

        private void _nilSyncDocument()
        {
            try
            {
                if (_nil == null) return;
                var doc = new JsDocument(this, _domRoot ?? new LiteElement("html"));
                _nil.DefineVariable("document").Assign(JSValue.Marshal(doc));
                _nil.Eval("if (typeof window==='undefined'){ window = {}; } window.document = document;");
            }
            catch { }
        }
#endif

#region CLRNET/SafeHttp Handler
        // Prefer CLRNET SafeHttpClientHandler when available; otherwise fall back to HttpClientHandler.
        private System.Net.Http.HttpMessageHandler CreateManagedHandler(Uri scope)
        {
            try
            {
                // Try facade first (type-forwarded)
                var t = Type.GetType("System.Net.Http.SafeHttpClientHandler, CLRNet.Facade.System.Net.Http");
                if (t == null) t = Type.GetType("System.Net.Http.SafeHttpClientHandler, CLRNet.Core.OverlaySupport");
                if (t == null) t = Type.GetType("System.Net.Http.SafeHttpClientHandler");
                if (t != null)
                {
                    var h = Activator.CreateInstance(t) as System.Net.Http.HttpMessageHandler;
                    if (h != null) return h;
                }
            }
            catch { }

            var handler = new System.Net.Http.HttpClientHandler();
            // Attach cookies only on fallback handler
            try { if (CookieBridge != null && scope != null) handler.CookieContainer = CookieBridge(scope); } catch { }
            // Enable gzip/deflate when supported
            try { handler.AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate; } catch { }
            // Best-effort TLS 1.2
            try
            {
                var prop = GetPropertyBestEffort(handler, "SslProtocols");
                if (prop != null)
                {
                    var enumType = prop.PropertyType; // SslProtocols enum
                    var tls12 = Enum.Parse(enumType, "Tls12");
                    prop.SetValue(handler, tls12);
                }
            }
            catch { }
            return handler;
        }
#endregion

#if USE_JINT
        private void InitJintGlobals()
        {
            if (_jint == null) return;
            try
            {
                // console.log bridge
                _jint.SetValue("console", new
                {
                    log = new Action<object>((o) => { try { _host.SetStatus(o?.ToString() ?? string.Empty); } catch { } })
                });
                // alert bridge
                _jint.SetValue("alert", new Action<object>((o) => { try { _host.SetStatus(o?.ToString() ?? string.Empty); } catch { } }));
                // location.href get/set (very small subset)
                _jint.SetValue("__host_location_href", _ctx?.BaseUri?.AbsoluteUri ?? string.Empty);
                _jint.SetValue("location", new Jint.Native.Object.ObjectInstance(_jint));
                _jint.SetValue("setTimeout", new Func<string, int, int>((code, ms) => ScheduleTimeout(code ?? string.Empty, ms)));
                _jint.SetValue("clearTimeout", new Action<int>((id) => ClearTimeout(id)));
                // Define getters/setters for location.href via simple functions
                _jint.SetValue("__host_get_href", new Func<string>(() => _ctx?.BaseUri?.AbsoluteUri ?? string.Empty));
                _jint.SetValue("__host_set_href", new Action<string>((url) => { try { Navigate(url); } catch { } }));
                _jint.Execute("Object.defineProperty(location,'href',{get:__host_get_href,set:__host_set_href});");
            }
            catch { }
        }
#endif


        /// <summary>Provide navigation context (base URI, etc.) and bind/refresh the global �window�.</summary>
        public void Reset(JsContext ctx)
        {
            _ctx = ctx ?? new JsContext();
            // No-op for full engine reset when NiL.JS is not present.
#if USE_JINT && !WINDOWS_PHONE_APP
            try
            {
                // Update location href for Jint side when context changes
                if (_jint != null)
                {
                    var href = _ctx?.BaseUri?.AbsoluteUri ?? string.Empty;
                    _jint.SetValue("__host_location_href", href);
                }
            }
            catch { }
#endif
#if USE_NILJS && !WINDOWS_PHONE_APP
            try { _nilSyncDocument(); } catch { }
#endif
        }

        // Request the host to re-render if available (non-breaking: optional interface)
        private void RequestRepaint()
        {
            // Coalesce frequent requests
            if (_repaintRequested) return;
            _repaintRequested = true;
            var repaint = _host as IJsHostRepaint;
            if (repaint != null)
            {
                try { repaint.RequestRender(); }
                catch { /* swallow */ }
            }
            else
            {
                // fallback: set status so developer sees mutations
                try { _host.SetStatus("[DOM mutated]"); } catch { }
            }
            // after the host is requested to repaint, schedule any MutationObserver callbacks
            try { InvokeMutationObservers(); } catch { }
            _repaintRequested = false;
        }

        // When the DOM changes, invoke any registered MutationObserver callbacks as microtasks
        private void InvokeMutationObservers()
        {
            try
            {
                lock (_mutationObservers)
                {
                    foreach (var fn in _mutationObservers.ToArray())
                    {
                        var f = fn;
                        // Build a minimal mutation record: choose a simple target selector if available
                        string target = "document";
                        try
                        {
                            if (_domRoot != null)
                            {
                                var body = _domRoot.FindById("body");
                                if (body != null)
                                {
                                    string id = null;
                                    if (body.Attr != null && body.Attr.TryGetValue("id", out id) && !string.IsNullOrWhiteSpace(id)) target = "#" + id;
                                    else target = "body";
                                }
                            }
                        }
                        catch { }
                        // build added/removed arrays and attributes snapshot from recorded pending mutations
                        string added = "[]";
                        string removed = "[]";
                        string attrs = "{}";
                        try
                        {
                            List<MutationRecord> copy = null;
                            lock (_mutationLock) { if (_pendingMutations.Count > 0) { copy = new List<MutationRecord>(_pendingMutations); _pendingMutations.Clear(); } }
                            if (copy != null && copy.Count > 0)
                            {
                                var sbA = new StringBuilder(); sbA.Append("["); bool firstA = true;
                                var sbR = new StringBuilder(); sbR.Append("["); bool firstR = true;
                                foreach (var mr in copy)
                                {
                                    if (mr.Type == "childList" && mr.Added != null)
                                    {
                                        foreach (var s in mr.Added)
                                        {
                                            if (!firstA) sbA.Append(","); sbA.Append('"'); sbA.Append(JsEscape(s, '\'')); sbA.Append('"'); firstA = false;
                                        }
                                    }
                                    if (mr.Type == "childList" && mr.Removed != null)
                                    {
                                        foreach (var s in mr.Removed)
                                        {
                                            if (!firstR) sbR.Append(","); sbR.Append('"'); sbR.Append(JsEscape(s, '\'')); sbR.Append('"'); firstR = false;
                                        }
                                    }
                                    if (mr.Type == "attributes" && mr.Attrs != null)
                                    {
                                        var sbAttr = new StringBuilder(); sbAttr.Append("{"); bool first = true;
                                        foreach (var kv in mr.Attrs)
                                        {
                                            if (!first) sbAttr.Append(","); sbAttr.Append("\""); sbAttr.Append(kv.Key); sbAttr.Append("\":\""); sbAttr.Append(JsEscape(kv.Value ?? "", '\'')); sbAttr.Append("\""); first = false;
                                        }
                                        sbAttr.Append("}"); attrs = sbAttr.ToString();
                                    }
                                }
                                sbA.Append("]"); sbR.Append("]"); added = sbA.ToString(); removed = sbR.ToString();
                            }
                        }
                        catch { }
                        try
                        {
                            if (_domRoot != null)
                            {
                                var bodyEl = _domRoot.FindById("body");
                                if (bodyEl == null)
                                {
                                    var list = _domRoot.QueryByTag("body");
                                    bodyEl = list != null ? list.FirstOrDefault() : null;
                                }
                                if (bodyEl != null && bodyEl.Attr != null && bodyEl.Attr.Count > 0)
                                {
                                    var sbAttr = new StringBuilder();
                                    sbAttr.Append("{");
                                    bool first = true;
                                    foreach (var kv in bodyEl.Attr)
                                    {
                                        if (!first) sbAttr.Append(",");
                                        sbAttr.Append("\""); sbAttr.Append(kv.Key); sbAttr.Append("\":\""); sbAttr.Append(JsEscape(kv.Value ?? "", '\'')); sbAttr.Append("\"");
                                        first = false;
                                    }
                                    sbAttr.Append("}");
                                    attrs = sbAttr.ToString();
                                }
                            }
                        }
                        catch { }
                        var rec = "[{ type: 'childList', target: '" + target + "', addedNodes: " + added + ", removedNodes: " + removed + ", attributes: " + attrs + " }]";
                        EnqueueMicrotask(() => { try { RunInline(f + "(" + rec + ")", _ctx); } catch { } });
                    }
                }
            }
            catch { }
        }

        // ---- XHR shim state ----
        private sealed class XhrState
        {
            public string Id;
            public string Method;
            public Uri Url;
            public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public string Body;
            public string OnLoadFn;
            public string OnErrorFn;
        }

        private readonly Dictionary<string, XhrState> _xhr =
            new Dictionary<string, XhrState>(StringComparer.Ordinal);
        private readonly object _xhrLock = new object();

        // Convert a Windows.Data.Json.IJsonValue to a JS literal string (no whitespace) - limited support for objects/arrays/primitives
        private static string JsonToJsLiteral(Windows.Data.Json.IJsonValue v)
        {
            if (v == null) return "null";
            try
            {
                var vt = v.ValueType;
                if (vt == Windows.Data.Json.JsonValueType.Object)
                {
                    var jo = v.GetObject();
                    var sb = new StringBuilder(); sb.Append('{'); bool first = true;
                    var keys = jo.Keys; foreach (var key in keys)
                    {
                        if (!first) sb.Append(','); first = false;
                        sb.Append('"'); sb.Append(key); sb.Append('"'); sb.Append(':'); sb.Append(JsonToJsLiteral(jo.GetNamedValue(key)));
                    }
                    sb.Append('}'); return sb.ToString();
                }
                if (vt == Windows.Data.Json.JsonValueType.Array)
                {
                    var ja = v.GetArray(); var sba = new StringBuilder(); sba.Append('['); bool f2 = true;
                    foreach (var it in ja)
                    {
                        if (!f2) sba.Append(','); f2 = false; sba.Append(JsonToJsLiteral(it));
                    }
                    sba.Append(']'); return sba.ToString();
                }
                if (vt == Windows.Data.Json.JsonValueType.String)
                {
                    return '"' + JsEscape(v.GetString() ?? "", '"') + '"';
                }
                if (vt == Windows.Data.Json.JsonValueType.Number)
                {
                    return v.GetNumber().ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                if (vt == Windows.Data.Json.JsonValueType.Boolean)
                {
                    try { return v.GetBoolean() ? "true" : "false"; } catch { return "false"; }
                }
                return "null";
            }
            catch { return "null"; }
        }

        private class MutationRecord
        {
            public string Type { get; set; }
            public List<string> Added { get; set; }
            public List<string> Removed { get; set; }
            public Dictionary<string, string> Attrs { get; set; }
        }

        private sealed class JsFuncDef
        {
            public List<string> Params = new List<string>();
            public string Body;        // block body source
            public string Expr;        // expression body source (arrow)
        }

        private readonly Dictionary<string, JsFuncDef> _userFunctionsEx = new Dictionary<string, JsFuncDef>(StringComparer.Ordinal);

        /// <summary>Expose current DOM to the engine (for document.* bridge).</summary>
        public void SetDom(LiteElement domRoot)
        {
            _domRoot = domRoot;
            // JS is �enabled� in this app; hide server noscript overlays & flip no-js ? js
            this.SanitizeForScriptingEnabled(domRoot);
#if USE_NILJS && !WINDOWS_PHONE_APP
            try { _nilSyncDocument(); } catch { }
#endif
        }

        #region JS enabled sanitizer
        // INSIDE: public sealed class JavaScriptEngine { ... }
        private void SanitizeForScriptingEnabled(LiteElement rootArg = null)
        {
            var root = rootArg ?? _domRoot;          // OK in instance method
            if (root == null) return;

            // flip no-js ? js on <html>/<body>
            Action<LiteElement> flipClass = n =>
            {
                if (n == null) return;
                var attrs = n.Attr;
                if (attrs == null) return;

                string cls;
                if (!attrs.TryGetValue("class", out cls) || string.IsNullOrWhiteSpace(cls)) return;

                var parts = new HashSet<string>(
                    cls.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries),
                    StringComparer.OrdinalIgnoreCase);

                var changed = false;
                if (parts.Remove("no-js")) changed = true;
                if (!parts.Contains("js")) { parts.Add("js"); changed = true; }
                if (changed) attrs["class"] = string.Join(" ", parts.ToArray());
            };

            try
            {
                var html = (root.QueryByTag("html") ?? Enumerable.Empty<LiteElement>()).FirstOrDefault();
                if (html != null) flipClass(html);
                var body = (root.QueryByTag("body") ?? Enumerable.Empty<LiteElement>()).FirstOrDefault();
                if (body != null) flipClass(body);
            }
            catch { }

            try
            {
                var toRemove = new List<LiteElement>();
                foreach (var n in root.Descendants())
                    if (string.Equals(n.Tag, "noscript", StringComparison.OrdinalIgnoreCase))
                        toRemove.Add(n);
                foreach (var n in toRemove) n.Parent?.Children.Remove(n);
            }
            catch { }

            this.RequestRepaint();                    // OK in instance method
        }

        #endregion


        private int ScheduleTimeout(string code, int ms)
        {
            if (ms < 0) ms = 0;
            var id = Interlocked.Increment(ref _nextTimerId);
            Timer t = null;
            var repaintHost = _host as IJsHostRepaint;
            if (repaintHost != null)
            {
                t = new Timer(state =>
                {
                    try
                    {
                        repaintHost.InvokeOnUiThread(() => { try { RunInline(code, _ctx); } catch { } });
                    }
                    catch { }
                    try { FlushMicrotasks(); } catch { }
                    try { ClearTimeout(id); } catch { }
                }, null, ms, Timeout.Infinite);
            }
            else
            {
                t = new Timer(state =>
                {
                    try { RunInline(code, _ctx); } catch { }
                    try { FlushMicrotasks(); } catch { }
                    try { ClearTimeout(id); } catch { }
                }, null, ms, Timeout.Infinite);
            }
            lock (_timers) { _timers[id] = t; }
            return id;
        }

        private int ScheduleInterval(string code, int ms)
        {
            if (ms < 0) ms = 0;
            var id = Interlocked.Increment(ref _nextTimerId);
            Timer t = null;
            var repaintHost = _host as IJsHostRepaint;
            if (repaintHost != null)
            {
                t = new Timer(state =>
                {
                    try { repaintHost.InvokeOnUiThread(() => { try { RunInline(code, _ctx); } catch { } }); } catch { }
                    try { FlushMicrotasks(); } catch { }
                }, null, ms, ms);
            }
            else
            {
                t = new Timer(state => { try { RunInline(code, _ctx); } catch { } try { FlushMicrotasks(); } catch { } }, null, ms, ms);
            }
            lock (_timers) { _timers[id] = t; }
            return id;
        }

        // Small Response-like wrapper for JS-0 so fetch(...).then(fnName) can be invoked as fnName(response)
        // The response provides .text() and .json() methods which call host helper __hostResolveText to
        // schedule the then-callback. We create the object as an immediately-invoked expression string.
        private class SimpleResponse
        {
            private readonly string _body;
            private readonly int _status;
            private readonly string _statusText;
            private readonly bool _ok;
            public SimpleResponse(string body, int status = 200, string statusText = "OK", bool ok = true)
            {
                _body = body ?? "";
                _status = status;
                _statusText = statusText ?? string.Empty;
                _ok = ok;
            }
            // Emit a response object; small bodies are inlined as literals, larger ones are tokenized.
            public string EmitResponseObject(Func<string, string> registerToken, Func<int> getInlineThreshold)
            {
                var inlineThreshold = getInlineThreshold == null ? 1024 : getInlineThreshold();
                if ((_body ?? "").Length <= inlineThreshold)
                {
                    // inline: embed body directly using single-quote escaping
                    var esc = JsEscape(_body ?? "", '\'');
                    var sb = new StringBuilder();
                    sb.Append("(function(){var o={};");
                    sb.Append($"o.status={_status}|0;");
                    sb.Append("o.statusText='").Append(JsEscape(_statusText, '\'')).Append("';");
                    sb.Append(_ok ? "o.ok=true;" : "o.ok=false;");
                    sb.Append("o.text=function(a){if(typeof a==='string')return (function(){a('" + esc + "');return {then:function(fn){fn('" + esc + "');}}})(); if(a&&typeof a.then==='function')return a;return {then:function(fn){fn('" + esc + "');}};};");
                    sb.Append("o.json=function(a){try{var j=JSON.parse('" + esc + "'); if(typeof a==='string') return (function(){__hostResolveText('" + esc + "',a);return {then:function(fn){fn(j);}} })(); if(a&&typeof a.then==='function')return a; return {then:function(fn){fn(j);}} }catch(e){ if(typeof a==='string') return __hostResolveText('" + esc + "',a); if(a&&typeof a.then==='function') return a; return {then:function(fn){fn(null);}}};");
                    sb.Append("return o;})()");
                    return sb.ToString();
                }
                else
                {
                    var token = registerToken != null ? registerToken(_body) : Guid.NewGuid().ToString("N");
                    var sb = new StringBuilder();
                    sb.Append("(function(){var o={};");
                    sb.Append($"o.status={_status}|0;");
                    sb.Append("o.statusText='").Append(JsEscape(_statusText, '\'')).Append("';");
                    sb.Append(_ok ? "o.ok=true;" : "o.ok=false;");
                    sb.Append("o.text=function(a){if(typeof a==='string')return __hostResolveToken('");
                    sb.Append(token);
                    sb.Append("',a);if(a&&typeof a.then==='function')return a;return {then:function(fn){return __hostResolveToken('");
                    sb.Append(token);
                    sb.Append("',fn);}};};");
                    sb.Append("o.json=function(a){if(typeof a==='string')return __hostResolveToken('");
                    sb.Append(token);
                    sb.Append("',a);if(a&&typeof a.then==='function')return a;return {then:function(fn){return __hostResolveToken('");
                    sb.Append(token);
                    sb.Append("',fn);}};};");
                    sb.Append("return o;})()");
                    return sb.ToString();
                }
            }
        }

        // Register response body in registry and return token; thread-safe and compact token generation.
        private string RegisterResponseBody(string body)
        {
            try
            {
                var id = Interlocked.Increment(ref _responseCounter);
                var token = "r" + id.ToString("x");
                lock (_responseLock)
                {
                    // Evict expired entries first
                    var now = DateTime.UtcNow;
                    var expired = _responseRegistry.Where(kv => now - kv.Value.Ts > _responseTtl).Select(kv => kv.Key).ToList();
                    foreach (var k in expired) { _responseRegistry.Remove(k); _responseLru.Remove(k); }

                    _responseRegistry[token] = new ResponseEntry(body ?? "", DateTime.UtcNow);
                    _responseLru.AddFirst(token);
                    // Enforce capacity
                    while (_responseLru.Count > _responseCapacity)
                    {
                        var last = _responseLru.Last.Value;
                        _responseLru.RemoveLast();
                        _responseRegistry.Remove(last);
                    }
                }
                return token;
            }
            catch { return Guid.NewGuid().ToString("N"); }
        }

        // Explicit purge of all registered tokens (e.g., on navigation)
        public void PurgeResponseRegistry()
        {
            lock (_responseLock)
            {
                _responseRegistry.Clear();
                _responseLru.Clear();
            }
        }

        // For tests: get current registry count
        public int GetResponseRegistryCount()
        {
            lock (_responseLock) { return _responseRegistry.Count; }
        }
        private System.Net.Http.HttpClient _http;

        private void ClearTimeout(int id)
        {
            lock (_timers)
            {
                Timer t; if (_timers.TryGetValue(id, out t))
                {
                    try { t.Dispose(); } catch { }
                    _timers.Remove(id);
                }
            }
        }

        // Drain microtasks immediately
        private void FlushMicrotasks()
        {
            try
            {
                while (true)
                {
                    Action work = null;
                    lock (_microtasks)
                    {
                        if (_microtasks.Count == 0) break;
                        work = _microtasks.Dequeue();
                    }
                    try { work?.Invoke(); } catch { }
                }
            }
            catch { }
        }

        /// <summary>Run a small, inline handler body (e.g., onclick="..."). Return true if default should be canceled.</summary>
        public bool RunInline(string js, JsContext ctx = null)
        {
            if (string.IsNullOrWhiteSpace(js)) return false;
            // preserve/override context while running
            var prevCtx = _ctx;
            if (ctx != null) _ctx = ctx;
#if USE_NILJS && !WINDOWS_PHONE_APP
            try
            {
                if (_nil != null)
                {
                    _nilSyncDocument();
                    var expr = "(function(){ var __r=(function(){" + js + "})(); return __r===false; })()";
                    var val = _nil.Eval(expr);
                    if (val != null && string.Equals(val.ToString(), "true", StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch { }
#endif
#if USE_JINT && !WINDOWS_PHONE_APP
            // Try Jint first for ES5 inline code; wrap to capture return value
            try
            {
                if (_jint != null)
                {
                    // Sync location-href variable
                    _jint.SetValue("__host_location_href", _ctx?.BaseUri?.AbsoluteUri ?? string.Empty);
                    var wrapped = "(function(){" + js + "})()";
                    var val = _jint.Execute(wrapped).GetCompletionValue();
                    try
                    {
                        // if explicit false is returned, cancel default
                        if (val.IsBoolean() && !val.AsBoolean()) return true;
                    }
                    catch { }
                }
            }
            catch { /* fall back to JS-0 allowlist below */ }
#endif
#if USE_ECMA_EXPERIMENTAL
            // Try experimental interpreter as an optional path
            try
            {
                if (UseExperimentalEcmaEngine && _exp != null)
                {
                    var wrapped = "(function(){" + js + "})()";
                    var v = _exp.Execute(wrapped);
                    if (v.Type == JsValue.Kind.Boolean && v.Bool == false) return true;
                }
            }
            catch { /* fall back to JS-0 allowlist below */ }
#endif
            // JS-0 allowlist
            var parts = js.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var raw in parts)
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;
                // Phase 1/2/3 builtins
                if (HandlePhase123Builtins(line, _ctx)) continue;

                // return false;
                if (RxReturnFalse.IsMatch(line)) return true;
                // Separate default prevention vs propagation: only preventDefault cancels default.
                if (RxEventPreventDefault.IsMatch(line)) return true;
                if (RxEventStopPropagation.IsMatch(line)) { _stopPropagationRequested = true; continue; }

                // document.getElementById('id').innerHTML = '...'
                var mHtmlAssign = System.Text.RegularExpressions.Regex.Match(line,
                    @"^\s*document\s*\.\s*getElementById\s*\(\s*(['""])(?<id>.+?)\1\s*\)\s*\.\s*innerHTML\s*=\s*(['""])(?<val>.*?)\3\s*;?\s*$",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (mHtmlAssign.Success && _domRoot != null)
                {
                    try
                    {
                        var id = mHtmlAssign.Groups["id"].Value;
                        var val = mHtmlAssign.Groups["val"].Value;
                        var doc = new JsDocument(this, _domRoot);
                        var el = doc.getElementById(id) as JsDomElement;
                        if (el != null) { el.innerHTML = val; RequestRepaint(); }
                    }
                    catch { }
                    continue;
                }

                // document.getElementById('id').setInnerHTML('...', true|false)
                var mSetHtml = System.Text.RegularExpressions.Regex.Match(line,
                    @"^\s*document\s*\.\s*getElementById\s*\(\s*(['""])(?<id>.+?)\1\s*\)\s*\.\s*setInnerHTML\s*\(\s*(['""])(?<val>.*?)\3\s*,\s*(?<flag>true|false)\s*\)\s*;?\s*$",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (mSetHtml.Success && _domRoot != null)
                {
                    try
                    {
                        var id = mSetHtml.Groups["id"].Value;
                        var val = mSetHtml.Groups["val"].Value;
                        var flag = string.Equals(mSetHtml.Groups["flag"].Value, "true", StringComparison.OrdinalIgnoreCase);
                        var doc = new JsDocument(this, _domRoot);
                        var el = doc.getElementById(id) as JsDomElement;
                        if (el != null) { el.setInnerHTML(val, flag); RequestRepaint(); }
                    }
                    catch { }
                    continue;
                }

                // location.href = '�'
                var mHref = RxHrefAssign.Match(line);
                if (mHref.Success) { Navigate(mHref.Groups["url"].Value); continue; }

                // window.location=� or window.location.href=�
                var mW = RxWindowLoc.Match(line);
                if (mW.Success) { Navigate(mW.Groups["url"].Value); continue; }

                // location.assign('�')
                var mAssign = RxAssignCall.Match(line);
                if (mAssign.Success) { Navigate(mAssign.Groups["url"].Value); continue; }

                // location.replace('�')
                var mReplace = RxReplaceCall.Match(line);
                if (mReplace.Success) { Navigate(mReplace.Groups["url"].Value); continue; }

                // alert('�')
                var mAlert = RxAlert.Match(line);
                if (mAlert.Success) { _host.SetStatus(mAlert.Groups["msg"].Value ?? ""); continue; }

                // console.log('�')
                var mLog = RxConsoleLog.Match(line);
                if (mLog.Success) { _host.SetStatus(mLog.Groups["msg"].Value ?? ""); continue; }
                var mOpen = RxWindowOpen.Match(line);
                if (mOpen.Success) { Navigate(mOpen.Groups["url"].Value); continue; }
                if (RxLocationReload.IsMatch(line)) { try { if (_ctx?.BaseUri != null) _host.Navigate(_ctx.BaseUri); else RequestRepaint(); } catch { } continue; }
                if (RxVoidZero.IsMatch(line)) { continue; }

                // document.getElementById('id').innerText = '...'
                var mSetText = RxGetByIdInnerTextAssign.Match(line);
                if (mSetText.Success)
                {
                    var id = mSetText.Groups["id"].Value;
                    var val = mSetText.Groups["val"].Value;
                    if (_domRoot != null)
                    {
                        var doc = new JsDocument(this, _domRoot);
                        var el = doc.getElementById(id) as JsDomElement;
                        if (el != null) el.innerText = val;
                    }
                    continue;
                }

                // document.getElementById('id').setAttribute('name','value')
                var mSetAttr = RxGetByIdSetAttr.Match(line);
                if (mSetAttr.Success)
                {
                    var id = mSetAttr.Groups["id"].Value;
                    var an = mSetAttr.Groups["an"].Value;
                    var av = mSetAttr.Groups["av"].Value;
                    if (_domRoot != null)
                    {
                        var doc = new JsDocument(this, _domRoot);
                        var el = doc.getElementById(id) as JsDomElement;
                        if (el != null) el.setAttribute(an, av);
                    }
                    continue;
                }

                // document.getElementById('id').style.prop = 'val'
                var mStyle = RxElStyleSet.Match(line);
                if (mStyle.Success)
                {
                    var id = mStyle.Groups["id"].Value;
                    var prop = (mStyle.Groups["prop"].Value ?? "").Trim().ToLowerInvariant();
                    var val = mStyle.Groups["val"].Value ?? "";
                    TryUpdateInlineStyle(id, prop, val);
                    continue;
                }

                // document.getElementById('id').classList.add/remove/toggle('cls')
                var mCls = RxElClassListOp.Match(line);
                if (mCls.Success)
                {
                    var id = mCls.Groups["id"].Value; var op = mCls.Groups["op"].Value.ToLowerInvariant(); var cls = mCls.Groups["cls"].Value;
                    TryUpdateClassList(id, op, cls);
                    continue;
                }

                // document.getElementById('id').onclick = fnName  (and oninput/onchange)
                var mOn = RxElOnAssign.Match(line);
                if (mOn.Success)
                {
                    var id = mOn.Groups["id"].Value; var evt = mOn.Groups["evt"].Value.ToLowerInvariant(); var fn = mOn.Groups["fn"].Value;
                    var evtName = evt == "click" ? "click" : evt == "input" ? "input" : evt == "change" ? "change" : evt;
                    RegisterElementListener(id, evtName, fn);
                    continue;
                }

                // setTimeout('code', ms)
                var mTO = RxSetTimeout.Match(line);
                if (mTO.Success)
                {
                    var code = mTO.Groups["code"].Value;
                    int ms; if (!int.TryParse(mTO.Groups["ms"].Value, out ms)) ms = 0;
                    var id = ScheduleTimeout(code, ms);
                    // no return value to JS-0, but we can SetStatus with id for debugging
                    try { _host.SetStatus("setTimeout id=" + id); } catch { }
                    continue;
                }

                // setTimeout(fnName, ms)
                var mTO2 = RxSetTimeoutFn.Match(line);
                if (mTO2.Success)
                {
                    int ms2 = 0; int.TryParse(mTO2.Groups["ms"].Value, out ms2);
                    var fn = mTO2.Groups["fn"].Value;
                    var id2 = ScheduleTimeout(fn + "()", ms2);
                    try { _host.SetStatus("setTimeout id=" + id2); } catch { }
                    continue;
                }

                // setInterval('code', ms)
                var mSI = RxSetInterval.Match(line);
                if (mSI.Success)
                {
                    var code = mSI.Groups["code"].Value; int ms; if (!int.TryParse(mSI.Groups["ms"].Value, out ms)) ms = 0;
                    var id = ScheduleInterval(code, ms);
                    try { _host.SetStatus("setInterval id=" + id); } catch { }
                    continue;
                }

                // setInterval(fnName, ms)
                var mSIF = RxSetIntervalFn.Match(line);
                if (mSIF.Success)
                {
                    int ms = 0; int.TryParse(mSIF.Groups["ms"].Value, out ms);
                    var fn = mSIF.Groups["fn"].Value;
                    var id = ScheduleInterval(fn + "()", ms);
                    try { _host.SetStatus("setInterval id=" + id); } catch { }
                    continue;
                }

                // clearTimeout(id)
                var mClear = RxClearTimeout.Match(line);
                if (mClear.Success)
                {
                    int id; if (int.TryParse(mClear.Groups["id"].Value, out id)) ClearTimeout(id);
                    continue;
                }

                // clearInterval(id)
                var mCI = RxClearInterval.Match(line);
                if (mCI.Success)
                {
                    int id; if (int.TryParse(mCI.Groups["id"].Value, out id)) ClearTimeout(id);
                    continue;
                }

                // history.pushState/replaceState(..., url)
                var mHP = RxHistoryPush.Match(line);
                if (mHP.Success) { var u = Resolve(_ctx?.BaseUri, mHP.Groups["url"].Value); if (u != null) { HistoryPush(u); } continue; }
                var mHR = RxHistoryReplace.Match(line);
                if (mHR.Success) { var u = Resolve(_ctx?.BaseUri, mHR.Groups["url"].Value); if (u != null) { HistoryReplace(u); } continue; }

                                // navigator.serviceWorker.register(...) no-op to keep sites from hard-failing
                if (Regex.IsMatch(line, @"^\s*navigator\s*\.\s*serviceWorker\s*\.\s*register\s*\(", RegexOptions.IgnoreCase))
                {
                    try { _host.SetStatus("serviceWorker.register: no-op"); } catch { }
                    continue;
                }// fetchText('url','elementId') -> populates element.innerText with fetched content
                var mFetch = RxFetchText.Match(line);
                if (mFetch.Success)
                {
                    var url = mFetch.Groups["url"].Value;
                    var id = mFetch.Groups["id"].Value;
                    var resolved = Resolve(_ctx?.BaseUri ?? null, url);
                    if (resolved != null && _domRoot != null)
                    {
                        // fire-and-forget fetch; when done, set element innerText and request repaint
                        Task.Run(async () =>
                        {
                            try
                            {
                                string txt;
                                if (FetchOverride != null) txt = await FetchOverride(resolved).ConfigureAwait(false);
                                else txt = await _http.GetStringAsync(resolved).ConfigureAwait(false);
                                var doc = new JsDocument(this, _domRoot);
                                var el = doc.getElementById(id) as JsDomElement;
                                if (el != null) { el.innerText = txt; RequestRepaint(); }
                            }
                            catch (Exception ex) { try { _host.SetStatus("fetchText failed: " + ex.Message); } catch { } }
                        });
                    }
                    continue;
                }

                // fetch('url').then('code') -> fetch then execute inline code (supports '%s' substitution)
                var mFThen = RxFetchThen.Match(line);
                if (mFThen.Success)
                {
                    var url = mFThen.Groups["url"].Value;
                    var code = mFThen.Groups["code"].Value;
                    var resolved = Resolve(_ctx?.BaseUri ?? null, url);
                    if (resolved != null)
                    {
                        Task.Run(async () =>
                        {
                            try
                            {
                                string txt = null;
                                if (FetchOverride != null) txt = await FetchOverride(resolved).ConfigureAwait(false);
                                else txt = await FetchScriptStringAsync(resolved, _ctx?.BaseUri).ConfigureAwait(false);
                                var exec = code;
                                if (!string.IsNullOrEmpty(exec) && exec.Contains("%s")) exec = exec.Replace("%s", txt ?? "");
                                try { RunInline(exec, _ctx); } catch { }
                            }
                            catch { }
                        });
                    }
                    continue;
                }

                // fetch('url').then(fnName) -> fetch then call fnName(fetchedText)
                var mFThenFn = RxFetchThenFunc.Match(line);
                if (mFThenFn.Success)
                {
                    var url = mFThenFn.Groups["url"].Value;
                    var fn = mFThenFn.Groups["fn"].Value;
                    var resolved = Resolve(_ctx?.BaseUri ?? null, url);
                    if (resolved != null)
                    {
                        Task.Run(async () =>
                        {
                            try
                            {
                                string txt = null;
                                if (FetchOverride != null) txt = await FetchOverride(resolved).ConfigureAwait(false);
                                else txt = await FetchScriptStringAsync(resolved, _ctx?.BaseUri).ConfigureAwait(false);
                                // schedule as microtask to run in JS-0 and pass a lightweight Response-like object
                                var sr = new SimpleResponse(txt);
                                var respExpr = sr.EmitResponseObject(RegisterResponseBody, () => _inlineThreshold);
                                EnqueueMicrotask(() => { try { RunInline(fn + "(" + respExpr + ")", _ctx); } catch { } });
                            }
                            catch { }
                        });
                    }
                    continue;
                }

                // __hostResolveToken('token','fnName') -> run microtask calling fnName(body) with body from registry
                if (line.StartsWith("__hostResolveToken(", StringComparison.Ordinal))
                {
                    try
                    {
                        var inside = line.Substring("__hostResolveToken(".Length).Trim();
                        if (inside.EndsWith(")")) inside = inside.Substring(0, inside.Length - 1).Trim();
                        // split token and fnName
                        var comma = inside.IndexOf(',');
                        if (comma > 0)
                        {
                            var tokenPart = inside.Substring(0, comma).Trim();
                            var fnPart = inside.Substring(comma + 1).Trim();
                            if ((tokenPart.StartsWith("\"") && tokenPart.EndsWith("\"")) || (tokenPart.StartsWith("'") && tokenPart.EndsWith("'")))
                                tokenPart = tokenPart.Substring(1, tokenPart.Length - 2);
                            if ((fnPart.StartsWith("\"") && fnPart.EndsWith("\"")) || (fnPart.StartsWith("'") && fnPart.EndsWith("'")))
                                fnPart = fnPart.Substring(1, fnPart.Length - 2);
                            string body = null;
                            lock (_responseLock)
                            {
                                ResponseEntry pair;
                                if (_responseRegistry.TryGetValue(tokenPart, out pair))
                                {
                                    var now = DateTime.UtcNow;
                                    if (now - pair.Ts > _responseTtl)
                                    {
                                        // expired
                                        _responseRegistry.Remove(tokenPart);
                                        _responseLru.Remove(tokenPart);
                                    }
                                    else
                                    {
                                        body = pair.Body;
                                        // update recency
                                        _responseRegistry[tokenPart] = new ResponseEntry(pair.Body, now);
                                        _responseLru.Remove(tokenPart);
                                        _responseLru.AddFirst(tokenPart);
                                    }
                                }
                            }
                            if (body != null)
                            {
                                // schedule callback depending on expected resolution type: if fnPart appears to expect JSON
                                // we try to parse and emit a JS literal representing the parsed object for json().then(fn)
                                if (fnPart.EndsWith(".json_callback", StringComparison.Ordinal))
                                {
                                    // internal marker: if fn name ends with .json_callback we unwrap as JSON
                                    try
                                    {
                                        var parsed = Windows.Data.Json.JsonValue.Parse(body) as Windows.Data.Json.IJsonValue;
                                        var literal = JsonToJsLiteral(parsed);
                                        EnqueueMicrotask(() => { try { RunInline(fnPart.Substring(0, fnPart.Length - ".json_callback".Length) + "(" + literal + ")", _ctx); } catch { } });
                                    }
                                    catch
                                    {
                                        var escErr = JsEscape(body, '\'');
                                        EnqueueMicrotask(() => { try { RunInline(fnPart + "('" + escErr + "')", _ctx); } catch { } });
                                    }
                                }
                                else
                                {
                                    var esc = JsEscape(body, '\'');
                                    EnqueueMicrotask(() => { try { RunInline(fnPart + "('" + esc + "')", _ctx); } catch { } });
                                }
                            }
                        }
                    }
                    catch { }
                    continue;
                }

                // Promise.resolve().then(fnName) -> schedule microtask that calls fnName()
                var mPThenFn = RxPromiseThenFunc.Match(line);
                if (mPThenFn.Success)
                {
                    var fn = mPThenFn.Groups["fn"].Value;
                    EnqueueMicrotask(() => { try { RunInline(fn + "()", _ctx); } catch { } });
                    continue;
                }

                // new MutationObserver(fnName) -> register a callback name to be invoked on DOM mutations
                var mNewMO = RxNewMutationObserver.Match(line);
                if (mNewMO.Success)
                {
                    var fn = mNewMO.Groups["fn"].Value;
                    try { lock (_mutationObservers) { if (!_mutationObservers.Contains(fn)) _mutationObservers.Add(fn); } } catch { }
                    continue;
                }

                // Promise.resolve().then('code') -> schedule microtask
                if (line.StartsWith("Promise.resolve().then(", StringComparison.Ordinal))
                {
                    try
                    {
                        var inside = line.Substring("Promise.resolve().then(".Length).Trim();
                        if (inside.EndsWith(")")) inside = inside.Substring(0, inside.Length - 1).Trim();
                        if (inside.StartsWith("\"") && inside.EndsWith("\""))
                        {
                            var code = inside.Substring(1, inside.Length - 2);
                            EnqueueMicrotask(() => { try { RunInline(code, ctx); } catch { } });
                        }
                    }
                    catch { }
                    continue;
                }

                // minimal support for scheduling microtasks via Promise.resolve().then(fn) style patterns
                if (line.StartsWith("__enqueueMicrotask(", StringComparison.Ordinal))
                {
                    // pattern: __enqueueMicrotask('code'); we'll eval code later on threadpool
                    var arg = line.Substring("__enqueueMicrotask(".Length).Trim();
                    if (arg.EndsWith(")")) arg = arg.Substring(0, arg.Length - 1).Trim();
                    if (arg.StartsWith("\"") && arg.EndsWith("\"")) arg = arg.Substring(1, arg.Length - 2);
                    var codeToRun = arg;
                    EnqueueMicrotask(() => { try { RunInline(codeToRun, ctx); } catch { } });
                    continue;
                }

                // __hostResolveText('<body>','fnName') -> schedule microtask to call fnName('<body>')
                if (line.StartsWith("__hostResolveText(", StringComparison.Ordinal))
                {
                    try
                    {
                        var inside = line.Substring("__hostResolveText(".Length).Trim();
                        if (inside.EndsWith(")")) inside = inside.Substring(0, inside.Length - 1).Trim();
                        // naive split by comma (body may contain commas but is quoted)
                        var comma = inside.LastIndexOf(',');
                        if (comma > 0)
                        {
                            var bodyPart = inside.Substring(0, comma).Trim();
                            var fnPart = inside.Substring(comma + 1).Trim();
                            // strip surrounding quotes from fnPart
                            if ((fnPart.StartsWith("\"") && fnPart.EndsWith("\"")) || (fnPart.StartsWith("'") && fnPart.EndsWith("'")))
                                fnPart = fnPart.Substring(1, fnPart.Length - 2);
                            // strip quotes from bodyPart if present
                            string body = bodyPart;
                            if ((body.StartsWith("\"") && body.EndsWith("\"")) || (body.StartsWith("'") && body.EndsWith("'")))
                                body = body.Substring(1, body.Length - 2);
                            // schedule microtask that calls fnPart(body)
                            var escaped = body; // body is already host-escaped when embedded
                            EnqueueMicrotask(() => { try { RunInline(fnPart + "('" + escaped + "')", _ctx); } catch { } });
                        }
                    }
                    catch { }
                    continue;
                }

                // --------- XHR host shims (moved OUTSIDE __hostResolveText block so they execute) ---------
                var mXnew = RxXhrNew.Match(line);
                if (mXnew.Success) { XhrNew(mXnew.Groups["id"].Value); continue; }

                var mXopen = RxXhrOpen.Match(line);
                if (mXopen.Success) { XhrOpen(mXopen.Groups["id"].Value, mXopen.Groups["m"].Value, mXopen.Groups["url"].Value, ctx); continue; }

                var mXhdr = RxXhrSetHdr.Match(line);
                if (mXhdr.Success) { XhrSetHeader(mXhdr.Groups["id"].Value, mXhdr.Groups["n"].Value, mXhdr.Groups["v"].Value); continue; }

                var mXsend = RxXhrSend.Match(line);
                if (mXsend.Success)
                {
                    var id = mXsend.Groups["id"].Value;
                    var body = mXsend.Groups["body"].Success ? mXsend.Groups["body"].Value : null;
                    var onload = mXsend.Groups["onload"].Value;
                    var onerr = mXsend.Groups["onerror"].Success ? mXsend.Groups["onerror"].Value : null;
                    XhrSend(id, body, onload, onerr, ctx);
                    continue;
                }

                var mXdel = RxXhrDeliver.Match(line);
                if (mXdel.Success)
                {
                    var token = mXdel.Groups["token"].Value;
                    var fn = mXdel.Groups["fn"].Value;
                    int st = 0; int.TryParse(mXdel.Groups["status"].Value, out st);
                    string body = null;
                    lock (_responseLock)
                    {
                        ResponseEntry pair;
                        if (_responseRegistry.TryGetValue(token, out pair))
                        {
                            var now = DateTime.UtcNow;
                            if (now - pair.Ts <= _responseTtl)
                            {
                                body = pair.Body;
                                _responseRegistry[token] = new ResponseEntry(pair.Body, now);
                                _responseLru.Remove(token); _responseLru.AddFirst(token);
                            }
                            else { _responseRegistry.Remove(token); _responseLru.Remove(token); }
                        }
                    }
                    if (body != null)
                    {
                        var esc = JsEscape(body, '\'');
                        EnqueueMicrotask(() => { try { RunInline(fn + "(" + st + ",'" + esc + "')", _ctx); } catch { } });
                    }
                    continue;
                }
            }

            // restore context
            if (ctx != null) _ctx = prevCtx;
            return false;
        }

        public async Task RunScriptsAsync(LiteElement domRoot, Uri baseUri)
        {
            if (domRoot == null) return;
            try { System.Diagnostics.Debug.WriteLine("[Diag] RunScriptsAsync start (Phase123)"); } catch { }

            _domRoot = domRoot;

            var immediate = new List<LiteElement>();
            var deferred = new List<LiteElement>();
            var asyncs = new List<LiteElement>();

            // classify
            foreach (var n in domRoot.Descendants())
            {
                if (n.Tag != "script") continue;
                var hasAsync = n.Attr != null && (n.Attr.ContainsKey("async"));
                var hasDefer = n.Attr != null && (n.Attr.ContainsKey("defer"));
                var type = n.Attr != null && n.Attr.ContainsKey("type") ? (n.Attr["type"] ?? "").Trim().ToLowerInvariant() : "";
                var treatAsDefer = hasDefer || type == "module";

                if (hasAsync) asyncs.Add(n);
                else if (treatAsDefer) deferred.Add(n);
                else immediate.Add(n);
            }

            // helper to fetch+run a single script node
            Func<LiteElement, Task> runOne = async (node) =>
            {
                string src = null; if (node.Attr != null) node.Attr.TryGetValue("src", out src);
                if (!string.IsNullOrWhiteSpace(src))
                {
                    var resolved = Resolve(baseUri, src) ?? Resolve(_ctx?.BaseUri, src);
                    if (resolved == null) return;

                    if (!AllowExternalScripts)
                    {
                        try { System.Diagnostics.Debug.WriteLine($"[Diag] Script skipped (external scripts disabled) {resolved}"); } catch { }
                        return;
                    }

                    try
                    {
                        var txt = await FetchScriptStringAsync(resolved, baseUri).ConfigureAwait(false);
                        if (txt == null) return;
                        RunInline(txt, new JsContext { BaseUri = resolved });
                    }
                    catch (Exception ex) { try { System.Diagnostics.Debug.WriteLine($"[Diag] ScriptFetchFail {resolved} {ex}"); } catch { } }
                }
                else
                {
                    try { RunInline(node.Text ?? "", new JsContext { BaseUri = baseUri }); }
                    catch (Exception ex) { try { System.Diagnostics.Debug.WriteLine($"[Diag] RunInline exception: {ex}"); } catch { } }
                }
            };

            // 1) run immediate (in order)
            foreach (var s in immediate) await runOne(s).ConfigureAwait(false);

            // 2) kick off async (fire-and-forget, counted exactly once)
            foreach (var s in asyncs)
            {
                Interlocked.Increment(ref _pendingAsyncScripts);
                await Task.Run(async () =>
                 {
                     try
                     {
                         await runOne(s).ConfigureAwait(false);
                     }
                     catch { }
                     finally
                     {
                         try { DecAndMaybeFireLoad(); } catch { }
                     }
                 });
            }

            // 3) run deferred (in order, after parsing)
            foreach (var s in deferred) await runOne(s).ConfigureAwait(false);

            // 4) DOMContentLoaded
            if (!_domContentLoadedFired)
            {
                _domContentLoadedFired = true;
                FireDocumentEvent("DOMContentLoaded");
            }

            // 5) window.load (when asyncs done, or immediately if none)
            if (Volatile.Read(ref _pendingAsyncScripts) == 0 && !_windowLoadFired)
            {
                _windowLoadFired = true;
                FireWindowEvent("load");
            }
            this.SanitizeForScriptingEnabled(_domRoot);
            RequestRepaint();
        }

        private void DecAndMaybeFireLoad()
        {
            if (Interlocked.Decrement(ref _pendingAsyncScripts) == 0 && _domContentLoadedFired && !_windowLoadFired)
            {
                _windowLoadFired = true;
                FireWindowEvent("load");
            }
        }

        // ------------------------------------------------------------------------------------
        // helpers
        private void Navigate(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            Uri abs = null;
            if (!Uri.TryCreate(url, UriKind.Absolute, out abs) && _ctx != null && _ctx.BaseUri != null)
            {
                Uri rel;
                if (Uri.TryCreate(_ctx.BaseUri, url, out rel)) abs = rel;
            }
            if (abs != null) _host.Navigate(abs);
        }

        // Robust script fetch helper mirroring the main engine's request behavior for diagnostics.
        // IMPORTANT: For X/Twitter hosts, we DO NOT fall back to WinRT; we try managed + legacy rewrite, then bail.
        private async Task<string> FetchScriptStringAsync(Uri uri, Uri referer = null, bool triedRedirect = false)
        {
            if (uri == null) return null;
            try { if (SubresourceAllowed != null && !SubresourceAllowed(uri, "script")) return null; } catch { }
            lock (_script404Lock) { if (_script404.Contains(uri.AbsoluteUri)) return null; }

            // Identify X/Twitter/CDN hosts
            Func<string, bool> isXHost = h =>
                (h ?? "").IndexOf("abs.twimg.com", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (h ?? "").IndexOf("twimg.com", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (h ?? "").IndexOf("twitter.com", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (h ?? "").IndexOf("x.com", StringComparison.OrdinalIgnoreCase) >= 0;

            var host = uri.Host ?? string.Empty;

            // 1) Managed-first path with cookie bridge + safe headers
            try
            {
                var handler = CreateManagedHandler(uri);
                using (var client = new System.Net.Http.HttpClient(handler))
                {
                    var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, uri) { Version = new Version(1, 1) };
                    BuildSafeSubresourceHeaders(req, referer);
                    try
                    {
                        var cached = await BrowserCore.Net.HttpCache.Instance.GetStringAsync(client, req).ConfigureAwait(false);
                        if (!string.IsNullOrEmpty(cached)) return cached;
                    }
                    catch { }
                    var resp = await client.SendAsync(req).ConfigureAwait(false);

                    // Follow basic redirects
                    if ((int)resp.StatusCode >= 300 && (int)resp.StatusCode < 400 && resp.Headers?.Location != null)
                    {
                        var loc = resp.Headers.Location;
                        if (!loc.IsAbsoluteUri && req.RequestUri != null) loc = new Uri(req.RequestUri, loc);
                        return await FetchScriptStringAsync(loc, referer, true).ConfigureAwait(false);
                    }

                    // Try legacy rewrite on 404 for X/Twitter
                    if ((int)resp.StatusCode == 404 && isXHost(host))
                    {
                        lock (_script404Lock) { _script404.Add(req.RequestUri.AbsoluteUri); }
                        var alt = TryRewriteXAsset(uri);
                        if (alt != null)
                        {
                            var altReq = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, alt) { Version = new Version(1, 1) };
                            BuildSafeSubresourceHeaders(altReq, referer);
                            var altResp = await client.SendAsync(altReq).ConfigureAwait(false);
                            if (altResp.IsSuccessStatusCode)
                            {
                                var altBytes = await altResp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                                string enc = null; try { enc = string.Join(",", altResp.Content.Headers.ContentEncoding); } catch { }
                                var result = DecodeBytes(altBytes, enc);
                                return result;
                            }
                        }
                        // bail � don�t try other stacks for these hosts
                        return null;
                    }

                    if (!resp.IsSuccessStatusCode)
                    {
                        // If X/Twitter host => bail quietly (avoids WinRT 0x80072EFD spam)
                        if (isXHost(host)) return null;

                        // Non-X host: try our shared managed client (_http) below
                    }
                    else
                    {
                        var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                        string enc = null; try { enc = string.Join(",", resp.Content.Headers.ContentEncoding); } catch { }
                        var result = DecodeBytes(bytes, enc);
                        return result;
                    }
                }
            }
            catch
            {
                // Managed-first threw; if X/Twitter host, bail. Otherwise, try generic managed below.
                if (isXHost(host)) return null;
            }

            // 2) Generic path using this class's shared managed HttpClient (_http)
            try
            {
                var req = new HttpRequestMessage(HttpMethod.Get, uri);
                BuildSafeSubresourceHeaders(req, referer);

                var resp = await _http.SendAsync(req).ConfigureAwait(false);

                // Follow simple redirects
                if ((int)resp.StatusCode >= 300 && (int)resp.StatusCode < 400 && resp.Headers?.Location != null)
                {
                    var loc = resp.Headers.Location;
                    if (!loc.IsAbsoluteUri && req.RequestUri != null) loc = new Uri(req.RequestUri, loc);
                    return await FetchScriptStringAsync(loc, referer, true).ConfigureAwait(false);
                }

                // Legacy rewrite for X/Twitter on 404 (one try)
                if ((int)resp.StatusCode == 404 && isXHost(host))
                {
                    lock (_script404Lock) { _script404.Add(req.RequestUri.AbsoluteUri); }
                    var alt = TryRewriteXAsset(uri);
                    if (alt != null)
                    {
                        var altReq = new HttpRequestMessage(HttpMethod.Get, alt);
                        BuildSafeSubresourceHeaders(altReq, referer);
                        var altResp = await _http.SendAsync(altReq).ConfigureAwait(false);
                        if (altResp.IsSuccessStatusCode)
                        {
                            var altBytes = await altResp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                            string enc = null; try { enc = string.Join(",", altResp.Content.Headers.ContentEncoding); } catch { }
                            var altResult = DecodeBytes(altBytes, enc);
                            return altResult;
                        }
                    }
                    return null; // bail � do not try further paths
                }

                if (!resp.IsSuccessStatusCode) return null;

                var b2 = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                string enc2 = null; try { enc2 = string.Join(",", resp.Content.Headers.ContentEncoding); } catch { }
                var result = DecodeBytes(b2, enc2);
                return result;
            }
            catch
            {
                return null;
            }
        }

        // Build a minimal, WP/UWP-safe header set for subresource (script) requests.
        private static void BuildSafeSubresourceHeaders(System.Net.Http.HttpRequestMessage req, Uri referer)
        {
            if (req == null) return;
            const string ua = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/87.0.4280.141 Safari/537.36";
            try { req.Headers.TryAddWithoutValidation("User-Agent", ua); } catch { }
            try { req.Headers.TryAddWithoutValidation("Accept", "*/*"); } catch { }
            try { req.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9"); } catch { }
            if (referer != null) { try { req.Headers.Referrer = new Uri(referer.AbsoluteUri); } catch { } }
            // Intentionally NOT setting Accept-Encoding / Connection / Host / DNT / Sec-* / UIR
        }

        // Simple rewrite for Twitter/X bundles that frequently move from "client-web" to "client-web-legacy".
        private static Uri TryRewriteXAsset(Uri u)
        {
            if (u == null) return null;
            var s = u.AbsoluteUri;
            if (s.IndexOf("/responsive-web/client-web/", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var alt = s.Replace("/responsive-web/client-web/", "/responsive-web/client-web-legacy/");
                try { return new Uri(alt); } catch { }
            }
            return null;
        }

        public static string DecodeBytes(byte[] bytes, string contentEncoding)
        {
            try
            {
                if (bytes == null || bytes.Length == 0) return "";
                Stream s = new MemoryStream(bytes);
                if (!string.IsNullOrEmpty(contentEncoding))
                {
                    var ce = contentEncoding.ToLowerInvariant();
                    if (ce.Contains("br"))
                    {
                        try
                        {
                            // Brotli may not be available on this target; attempt via reflection and fall through on failure
                            Type broType = null;
                            try { broType = typeof(System.IO.Compression.GZipStream).GetTypeInfo().Assembly.GetType("System.IO.Compression.BrotliStream"); } catch { }
                            if (broType == null)
                            {
                                try { broType = Type.GetType("System.IO.Compression.BrotliStream"); } catch { }
                            }
                            if (broType != null)
                            {
                                // Use the BrotliStream type via reflection to avoid compile-time dependency when absent
                                using (var bro = (Stream)Activator.CreateInstance(broType, new object[] { s, CompressionMode.Decompress }))
                                using (var ms = new MemoryStream())
                                {
                                    bro.CopyTo(ms);
                                    return Encoding.UTF8.GetString(ms.ToArray(), 0, (int)ms.Length);
                                }
                            }
                        }
                        catch { /* platform may not have Brotli - fall through */ }
                    }
                    if (ce.Contains("gzip"))
                    {
                        using (var gz = new GZipStream(s, CompressionMode.Decompress))
                        using (var ms = new MemoryStream())
                        {
                            gz.CopyTo(ms);
                            return Encoding.UTF8.GetString(ms.ToArray(), 0, (int)ms.Length);
                        }
                    }
                    if (ce.Contains("deflate"))
                    {
                        using (var dz = new DeflateStream(s, CompressionMode.Decompress))
                        using (var ms = new MemoryStream())
                        {
                            dz.CopyTo(ms);
                            return Encoding.UTF8.GetString(ms.ToArray(), 0, (int)ms.Length);
                        }
                    }
                }
                // no encoding declared: assume UTF8 (use index/count overload where available)
                try { return Encoding.UTF8.GetString(bytes, 0, bytes.Length); } catch { try { return Encoding.UTF8.GetString(bytes, 0, bytes.Length); } catch { return ""; } }
            }
            catch { try { return Encoding.UTF8.GetString(bytes, 0, bytes.Length); } catch { try { return Encoding.UTF8.GetString(bytes, 0, bytes.Length); } catch { return ""; } } }
        }

        // Public helper so a full JS engine binding (or tests) can call into the same fetch logic.
        public async Task<string> FetchAsync(Uri uri, Uri referer = null)
        {
            if (uri == null) return null;
            if (FetchOverride != null) return await FetchOverride(uri).ConfigureAwait(false);
            // reuse existing FetchScriptStringAsync logic (it implements managed fallback and decoding)
            try { return await FetchScriptStringAsync(uri, referer).ConfigureAwait(false); } catch { return null; }
        }

        // Minimal fetch with options: method/headers/body (text). Returns decoded text.
        public async Task<string> FetchAsync(Uri uri, Uri referer, string method, Dictionary<string, string> headers, string body)
        {
            if (uri == null) return null;
            try
            {
                var handler = CreateManagedHandler(uri);
                using (var client = new System.Net.Http.HttpClient(handler))
                {
                    var req = new System.Net.Http.HttpRequestMessage(new System.Net.Http.HttpMethod(string.IsNullOrEmpty(method) ? "GET" : method), uri)
                    { Version = new Version(1, 1) };
                    BuildSafeSubresourceHeaders(req, referer);
                    if (headers != null)
                    {
                        foreach (var kv in headers)
                        {
                            try { req.Headers.TryAddWithoutValidation(kv.Key, kv.Value); } catch { }
                        }
                    }
                    if (!string.IsNullOrEmpty(body) && !string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
                    {
                        string ct = null; if (headers != null) headers.TryGetValue("Content-Type", out ct);
                        req.Content = new System.Net.Http.StringContent(body ?? string.Empty, Encoding.UTF8,
                            string.IsNullOrEmpty(ct) ? "text/plain;charset=UTF-8" : ct);
                    }
                    var resp = await client.SendAsync(req).ConfigureAwait(false);
                    var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    string enc = null; try { enc = string.Join(",", resp.Content.Headers.ContentEncoding); } catch { }
                    return DecodeBytes(bytes, enc);
                }
            }
            catch { return null; }
        }

        // Detailed fetch returning status/headers/body for Response-like objects
        public async Task<FetchResult> FetchDetailedAsync(Uri uri, Uri referer, string method = null, Dictionary<string, string> headers = null, string body = null)
        {
            if (uri == null) return null;
            try
            {
                var handler = CreateManagedHandler(uri);
                using (var client = new System.Net.Http.HttpClient(handler))
                {
                    var req = new System.Net.Http.HttpRequestMessage(new System.Net.Http.HttpMethod(string.IsNullOrEmpty(method) ? "GET" : method), uri)
                    { Version = new Version(1, 1) };
                    BuildSafeSubresourceHeaders(req, referer);
                    if (headers != null)
                    {
                        foreach (var kv in headers)
                            try { req.Headers.TryAddWithoutValidation(kv.Key, kv.Value); } catch { }
                    }
                    if (!string.IsNullOrEmpty(body) && !string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
                    {
                        string ct = null; if (headers != null) headers.TryGetValue("Content-Type", out ct);
                        req.Content = new System.Net.Http.StringContent(body ?? string.Empty, Encoding.UTF8,
                            string.IsNullOrEmpty(ct) ? "text/plain;charset=UTF-8" : ct);
                    }
                    var resp = await client.SendAsync(req).ConfigureAwait(false);
                    var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    string enc = null; try { enc = string.Join(",", resp.Content.Headers.ContentEncoding); } catch { }
                    var txt = DecodeBytes(bytes, enc);
                    var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    try { foreach (var kv in resp.Headers) h[kv.Key] = string.Join(",", kv.Value ?? new string[0]); } catch { }
                    try { foreach (var kv in resp.Content.Headers) h[kv.Key] = string.Join(",", kv.Value ?? new string[0]); } catch { }
                    return new FetchResult
                    {
                        Body = txt ?? string.Empty,
                        Status = (int)resp.StatusCode,
                        StatusText = resp.ReasonPhrase ?? string.Empty,
                        Headers = h,
                        Ok = ((int)resp.StatusCode >= 200 && (int)resp.StatusCode < 300)
                    };
                }
            }
            catch { return null; }
        }

        // URL helper: resolves relative to baseUri and returns absolute string
        public string CreateUrl(string url, string baseUri)
        {
            try
            {
                Uri b = null;
                if (!string.IsNullOrWhiteSpace(baseUri)) Uri.TryCreate(baseUri, UriKind.Absolute, out b);
                Uri outUri = null;
                if (Uri.TryCreate(url, UriKind.Absolute, out outUri)) return outUri.AbsoluteUri;
                if (b != null && Uri.TryCreate(b, url, out outUri)) return outUri.AbsoluteUri;
            }
            catch { }
            return null;
        }

        // Parse query string into dictionary-style key/value pairs (URLSearchParams-like)
        public Dictionary<string, string> ParseQuery(string query)
        {
            var d = new Dictionary<string, string>();
            if (string.IsNullOrWhiteSpace(query)) return d;
            var q = query;
            if (q.StartsWith("?")) q = q.Substring(1);
            var parts = q.Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var p in parts)
            {
                var kv = p.Split(new[] { '=' }, 2);
                try
                {
                    var k = Uri.UnescapeDataString(kv[0]);
                    var v = kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : "";
                    if (!d.ContainsKey(k)) d[k] = v;
                }
                catch { }
            }
            return d;
        }

        // TextEncoder/Decoder helpers
        public byte[] TextEncodeUtf8(string s) { return s == null ? new byte[0] : Encoding.UTF8.GetBytes(s); }
        public string TextDecodeUtf8(byte[] data) { try { return data == null ? "" : Encoding.UTF8.GetString(data, 0, data.Length); } catch { return ""; } }

        // crypto.getRandomValues helper
        public byte[] CryptoGetRandomValues(int length)
        {
            try
            {
                if (length <= 0) return new byte[0];
                var buf = new byte[length];
                try
                {
                    // Try to use System.Security.Cryptography.RandomNumberGenerator via reflection so code compiles
                    // even when System.Security.Cryptography isn't available at compile-time on older targets.
                    try
                    {
                        var rngType = Type.GetType("System.Security.Cryptography.RandomNumberGenerator");
                        if (rngType != null)
                        {
                            MethodInfo createMethod = null;
                            try { createMethod = rngType.GetRuntimeMethod("Create", new Type[0]); } catch { }
                            if (createMethod == null)
                            {
                                try { var ti = rngType.GetTypeInfo(); if (ti != null) createMethod = ti.GetDeclaredMethod("Create"); } catch { }
                            }
                            if (createMethod == null)
                            {
                                try { var ti3 = rngType.GetTypeInfo(); if (ti3 != null) createMethod = ti3.GetDeclaredMethod("Create"); } catch { }
                            }
                            if (createMethod != null)
                            {
                                using (var rng = (IDisposable)createMethod.Invoke(null, null))
                                {
                                    MethodInfo getBytes = null;
                                    try { getBytes = rng.GetType().GetRuntimeMethod("GetBytes", new Type[] { typeof(byte[]) }); } catch { }
                                    if (getBytes == null)
                                    {
                                        try { var ti2 = rng.GetType().GetTypeInfo(); if (ti2 != null) getBytes = ti2.GetDeclaredMethod("GetBytes"); } catch { }
                                    }
                                    if (getBytes == null)
                                    {
                                        try { var gi3 = rng.GetType().GetTypeInfo(); if (gi3 != null) getBytes = gi3.GetDeclaredMethod("GetBytes"); } catch { }
                                    }
                                    if (getBytes != null) getBytes.Invoke(rng, new object[] { buf });
                                }
                            }
                            else
                            {
                                throw new Exception("No RNG create method");
                            }
                        }
                        else
                        {
                            throw new Exception("RNG type not found");
                        }
                    }
                    catch
                    {
                        // Fallback for UWP: use Windows.Security.Cryptography.CryptographicBuffer
                        var wb = Windows.Security.Cryptography.CryptographicBuffer.GenerateRandom((uint)length);
                        Windows.Security.Cryptography.CryptographicBuffer.CopyToByteArray(wb, out buf);
                    }
                }
                catch { /* final fallback: zeros */ }
                return buf;
            }
            catch { return new byte[0]; }
        }

        // Minimal JS string escape using StringBuilder to minimize temporary allocations.
        // Supports either single-quote or double-quote embedding.
        private static string JsEscape(string s, char quote = '\'')
        {
            if (s == null) return "";
            var sb = new StringBuilder(s.Length + 32);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c == quote) { sb.Append('\\'); sb.Append(c); }
                        else if (c < 32 || c == '\u2028' || c == '\u2029')
                        {
                            // encode as \uXXXX for control and line-sep chars
                            sb.Append("\\u"); sb.Append(((int)c).ToString("x4"));
                        }
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        // (old single-quote helper removed) use JsEscape(string, char) defined above

        private void TryUpdateInlineStyle(string id, string prop, string val)
        {
            try
            {
                if (_domRoot == null || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(prop)) return;
                var doc = new JsDocument(this, _domRoot);
                var el = doc.getElementById(id) as JsDomElement; if (el == null) return;
                var style = el.getAttribute("style") ?? string.Empty;
                var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var part in style.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = part.Split(new[] { ':' }, 2); if (kv.Length == 2) dict[kv[0].Trim()] = kv[1].Trim();
                }
                dict[prop] = val ?? string.Empty;
                var sb = new StringBuilder(); bool first = true; foreach (var kv in dict)
                { if (!first) sb.Append(';'); first = false; sb.Append(kv.Key).Append(':').Append(kv.Value); }
                el.setAttribute("style", sb.ToString());
            }
            catch { }
        }

        // Result of a network fetch used to construct Response-like objects in JS-0
        public sealed class FetchResult
        {
            public string Body;
            public int Status;
            public string StatusText;
            public Dictionary<string, string> Headers;
            public bool Ok;
        }

        // ---------------- Script blocks (very small subset) ----------------
        private readonly Dictionary<string, string> _userFunctions = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>
        /// Execute a multi-line <script> block.
        /// Tries ES5-lite interpreter first; if parsing fails, falls back to line-by-line allowlist runner.
        /// </summary>
        public void ExecuteScriptBlock(string code, JsContext ctx)
        {
            if (string.IsNullOrWhiteSpace(code)) return;
            var prev = _ctx; if (ctx != null) _ctx = ctx;
            try
            {
#if USE_NILJS && !WINDOWS_PHONE_APP
                // Try full NiL.JS engine first for proper JavaScript execution
                try
                {
                    if (_nil != null)
                    {
                        _nilSyncDocument();
                        _nil.Eval(code);
                        return;
                    }
                    else
                    {
                        // NiL.JS not initialized, fall back immediately
                    }
                }
                catch (Exception ex)
                {
                    // Log the exception but don't rethrow - fall back to mini runner
                    try { System.Diagnostics.Debug.WriteLine($"[JS] NiL.JS failed: {ex.Message}"); } catch { }
                }
#endif

                // Try advanced ES5-lite execution
                try
                {
                    var mini = new JsMiniRunner(this);
                    if (mini.Execute(code)) return;
                }
                catch { /* fall back */ }

                // Fallback: very simple splitter + allowlist
                foreach (var stmt in SplitTopLevelStatements(code))
                {
                    var s = (stmt ?? "").Trim(); if (s.Length == 0) continue;
                    // function foo(){...}
                    var mFn = Regex.Match(s, @"^\s*function\s+([A-Za-z_$][A-Za-z0-9_$]*)\s*\([^)]*\)\s*\{([\s\S]*)\}\s*;?\s*$", RegexOptions.Singleline);
                    if (mFn.Success) { try { _userFunctions[mFn.Groups[1].Value] = mFn.Groups[2].Value ?? ""; } catch { } continue; }

                    // bare call: foo();
                    var mCall = Regex.Match(s, @"^\s*([A-Za-z_$][A-Za-z0-9_$]*)\s*\(\s*\)\s*;?\s*$");
                    if (mCall.Success)
                    {
                        string body; if (_userFunctions.TryGetValue(mCall.Groups[1].Value, out body)) { ExecuteScriptBlock(body, _ctx); continue; }
                    }
                    try { RunInline(s, _ctx); } catch { }
                }
            }
            finally { _ctx = prev; }
        }

        private static IEnumerable<string> SplitTopLevelStatements(string code)
        {
            if (code == null) yield break;
            var sb = new StringBuilder();
            int depthParen = 0, depthBrace = 0, depthBracket = 0;
            bool inStr = false; char strQ = '\0'; bool esc = false;
            for (int i = 0; i < code.Length; i++)
            {
                char c = code[i];
                sb.Append(c);
                if (inStr)
                {
                    if (esc) { esc = false; continue; }
                    if (c == '\\') { esc = true; continue; }
                    if (c == strQ) { inStr = false; strQ = '\0'; }
                    continue;
                }
                if (c == '\'' || c == '"') { inStr = true; strQ = c; continue; }
                if (c == '(') depthParen++;
                else if (c == ')') depthParen = Math.Max(0, depthParen - 1);
                else if (c == '{') depthBrace++;
                else if (c == '}') depthBrace = Math.Max(0, depthBrace - 1);
                else if (c == '[') depthBracket++;
                else if (c == ']') depthBracket = Math.Max(0, depthBracket - 1);

                if (c == ';' && depthParen == 0 && depthBrace == 0 && depthBracket == 0)
                {
                    yield return sb.ToString(); sb.Clear();
                }
            }
            var tail = sb.ToString(); if (!string.IsNullOrWhiteSpace(tail)) yield return tail;
        }

        // ---------------- ES5-lite interpreter (Phase 1/2/3 scaffolding) ----------------
        private sealed class JsMiniRunner
        {
            private readonly JavaScriptEngine _e;
            private string _src; private int _pos; private int _len;
            private readonly Dictionary<string, JsVal> _globals = new Dictionary<string, JsVal>(StringComparer.Ordinal);

            private sealed class JsVal
            {
                public double? Num; public string Str; public bool? Bool; public object Obj;
                public static JsVal FromNum(double n) { var v = new JsVal(); v.Num = n; return v; }
                public static JsVal FromStr(string s) { var v = new JsVal(); v.Str = s; return v; }
                public static JsVal FromBool(bool b) { var v = new JsVal(); v.Bool = b; return v; }
                public static JsVal Null() { return new JsVal(); }
                public override string ToString() { if (Str != null) return Str; if (Num.HasValue) return Num.Value.ToString(System.Globalization.CultureInfo.InvariantCulture); if (Bool.HasValue) return Bool.Value ? "true" : "false"; return "null"; }
                public bool Truthy() { if (Bool.HasValue) return Bool.Value; if (Num.HasValue) return Math.Abs(Num.Value) > 1e-9; if (Str != null) return Str.Length > 0; return false; }
            }

            private sealed class ReturnEx : Exception { public JsVal Value; public ReturnEx(JsVal v) { Value = v; } }

            // Host object shims (very small)
            private sealed class HostDocument { public JavaScriptEngine E; public HostDocument(JavaScriptEngine e) { E = e; } }
            private sealed class HostElement { public JavaScriptEngine E; public string Id; public LiteElement Node; public HostElement(JavaScriptEngine e, string id) { E = e; Id = id; } }
            private sealed class HostStyle { public JavaScriptEngine E; public string Id; public LiteElement Node; public HostStyle(JavaScriptEngine e, string id) { E = e; Id = id; } }
            private sealed class HostClassList { public JavaScriptEngine E; public string Id; public LiteElement Node; public HostClassList(JavaScriptEngine e, string id) { E = e; Id = id; } }
            private sealed class HostDataset { public JavaScriptEngine E; public LiteElement Node; public HostDataset(JavaScriptEngine e, LiteElement node) { E = e; Node = node; } }
            private sealed class HostConsole { public JavaScriptEngine E; public HostConsole(JavaScriptEngine e) { E = e; } }
            private sealed class HostNavigator { public JavaScriptEngine E; public HostNavigator(JavaScriptEngine e) { E = e; } }
            private sealed class HostClipboard { public JavaScriptEngine E; public HostClipboard(JavaScriptEngine e) { E = e; } }
            private sealed class HostPerformance { public JavaScriptEngine E; public HostPerformance(JavaScriptEngine e) { E = e; } }
            private sealed class HostHistory { public JavaScriptEngine E; public HostHistory(JavaScriptEngine e) { E = e; } }
            private sealed class HostWindow { public JavaScriptEngine E; public HostWindow(JavaScriptEngine e) { E = e; } }
            private sealed class HostLocation { public JavaScriptEngine E; public HostLocation(JavaScriptEngine e) { E = e; } }
            private sealed class HostJSON { public JavaScriptEngine E; public HostJSON(JavaScriptEngine e) { E = e; } }
            private sealed class HostObjectType { public JavaScriptEngine E; public HostObjectType(JavaScriptEngine e) { E = e; } }
            private sealed class HostMapType { public JavaScriptEngine E; public HostMapType(JavaScriptEngine e) { E = e; } }
            private sealed class HostSetType { public JavaScriptEngine E; public HostSetType(JavaScriptEngine e) { E = e; } }
            private sealed class HostLocalStorage { public JavaScriptEngine E; public bool Session; public HostLocalStorage(JavaScriptEngine e, bool s) { E = e; Session = s; } }
            private sealed class HostMap { public readonly Dictionary<string, JsVal> Data = new Dictionary<string, JsVal>(StringComparer.Ordinal); }
            private sealed class HostSet { public readonly HashSet<string> Data = new HashSet<string>(StringComparer.Ordinal); }
            private sealed class HostFunc { public Func<List<JsVal>, JsVal> F; public HostFunc(Func<List<JsVal>, JsVal> f) { F = f; } }
            private sealed class HostFetchResp { public JavaScriptEngine E; public System.Threading.Tasks.Task<FetchResult> Task; }
            private sealed class HostPromiseType { public JavaScriptEngine E; public HostPromiseType(JavaScriptEngine e) { E = e; } }
            private sealed class PromiseHandler { public bool IsFulfill; public JsFuncDef Fn; public HostPromise Next; }
            private sealed class HostPromise
            {
                public JavaScriptEngine E;
                public int State; // 0=pending, 1=resolved, -1=rejected
                public JsVal Value;
                public List<PromiseHandler> Handlers = new List<PromiseHandler>();
            }

            public JsMiniRunner(JavaScriptEngine e) { _e = e; InitHostGlobals(); }

            private void InitHostGlobals()
            {
                _globals["document"] = new JsVal { Obj = new HostDocument(_e) };
                _globals["console"] = new JsVal { Obj = new HostConsole(_e) };
                _globals["history"] = new JsVal { Obj = new HostHistory(_e) };
                _globals["window"] = new JsVal { Obj = new HostWindow(_e) };
                _globals["JSON"] = new JsVal { Obj = new HostJSON(_e) };
                _globals["Promise"] = new JsVal { Obj = new HostPromiseType(_e) };
                _globals["Object"] = new JsVal { Obj = new HostObjectType(_e) };
                _globals["Map"] = new JsVal { Obj = new HostMapType(_e) };
                _globals["Set"] = new JsVal { Obj = new HostSetType(_e) };

                // Navigator/performance globals (also accessible via window.navigator/performance)
                _globals["navigator"] = new JsVal { Obj = new HostNavigator(_e) };
                _globals["performance"] = new JsVal { Obj = new HostPerformance(_e) };
                _globals["localStorage"] = new JsVal { Obj = new HostLocalStorage(_e, false) };
                _globals["sessionStorage"] = new JsVal { Obj = new HostLocalStorage(_e, true) };

                // Minimal Date.now()
                var dateMap = new Dictionary<string, JsVal>(StringComparer.Ordinal);
                dateMap["now"] = new JsVal { Obj = new HostFunc(args => { try { var ms = (DateTime.UtcNow - new DateTime(1970,1,1)).TotalMilliseconds; return JsVal.FromNum(ms); } catch { return JsVal.FromNum(0); } }) };
                _globals["Date"] = new JsVal { Obj = dateMap };

                // Timers: setTimeout/clearTimeout/setInterval/clearInterval return numeric IDs
                _globals["setTimeout"] = new JsVal { Obj = new HostFunc(args =>
                {
                    try
                    {
                        var code = ToStr(args.Count > 0 ? args[0] : JsVal.Null());
                        int ms = (int)ToNum(args.Count > 1 ? args[1] : JsVal.FromNum(0));
                        var id = _e.ScheduleTimeout(string.IsNullOrEmpty(code) ? "" : code, ms);
                        return JsVal.FromNum(id);
                    }
                    catch { return JsVal.FromNum(0); }
                }) };
                _globals["clearTimeout"] = new JsVal { Obj = new HostFunc(args => { try { int id = (int)ToNum(args.Count > 0 ? args[0] : JsVal.FromNum(0)); _e.ClearTimeout(id); } catch { } return JsVal.Null(); }) };
                _globals["setInterval"] = new JsVal { Obj = new HostFunc(args =>
                {
                    try
                    {
                        var code = ToStr(args.Count > 0 ? args[0] : JsVal.Null());
                        int ms = (int)ToNum(args.Count > 1 ? args[1] : JsVal.FromNum(0));
                        var id = _e.ScheduleInterval(string.IsNullOrEmpty(code) ? "" : code, ms);
                        return JsVal.FromNum(id);
                    }
                    catch { return JsVal.FromNum(0); }
                }) };
                _globals["clearInterval"] = new JsVal { Obj = new HostFunc(args => { try { int id = (int)ToNum(args.Count > 0 ? args[0] : JsVal.FromNum(0)); _e.ClearTimeout(id); } catch { } return JsVal.Null(); }) };

                // queueMicrotask(fn)
                _globals["queueMicrotask"] = new JsVal { Obj = new HostFunc(args => { try { var a = args.Count > 0 ? args[0] : JsVal.Null(); var f = a.Obj as JsFuncDef; if (f != null) { _e.EnqueueMicrotask(() => { try { var r = new JsMiniRunner(_e); r.InvokeFunction(f, new List<JsVal>()); } catch { } }); } else { var code = ToStr(a); if (!string.IsNullOrEmpty(code)) _e.EnqueueMicrotask(() => { try { _e.RunInline(code, _e._ctx); } catch { } }); } } catch { } return JsVal.Null(); }) };

                // atob/btoa helpers (string only)
                _globals["atob"] = new JsVal { Obj = new HostFunc(args => { try { var s = ToStr(args.Count > 0 ? args[0] : JsVal.Null()); var bytes = Convert.FromBase64String(s ?? ""); var txt = Encoding.UTF8.GetString(bytes, 0, bytes.Length); return JsVal.FromStr(txt); } catch { return JsVal.FromStr(""); } }) };
                _globals["btoa"] = new JsVal { Obj = new HostFunc(args => { try { var s = ToStr(args.Count > 0 ? args[0] : JsVal.Null()); var bytes = Encoding.UTF8.GetBytes(s ?? ""); var b64 = Convert.ToBase64String(bytes); return JsVal.FromStr(b64); } catch { return JsVal.FromStr(""); } }) };
            }

            public bool Execute(string code)
            {
                if (string.IsNullOrWhiteSpace(code)) return true;
                _src = code; _pos = 0; _len = code.Length;
                try
                {
                    SkipWs();
                    while (!Eof())
                    {
                        ParseStatement();
                        SkipWs();
                    }
                    return true;
                }
                catch { return false; }
            }

            // ---------- Lexer helpers ----------
            private bool Eof() { return _pos >= _len; }
            private char Cur() { return _pos < _len ? _src[_pos] : '\0'; }
            private char Peek(int d) { int i = _pos + d; return i < _len ? _src[i] : '\0'; }
            private void Next() { _pos++; }
            private void SkipWs()
            {
                while (!Eof())
                {
                    char c = Cur();
                    if (char.IsWhiteSpace(c)) { _pos++; continue; }
                    if (c == '/' && Peek(1) == '/') { while (!Eof() && Cur() != '\n') _pos++; continue; }
                    if (c == '/' && Peek(1) == '*') { _pos += 2; while (!Eof() && !(Cur() == '*' && Peek(1) == '/')) _pos++; if (!Eof()) _pos += 2; continue; }
                    break;
                }
            }

            private bool Match(string s)
            { SkipWs(); if (_pos + s.Length <= _len && string.Compare(_src, _pos, s, 0, s.Length, StringComparison.Ordinal) == 0) { _pos += s.Length; return true; } return false; }
            private void Expect(string s) { if (!Match(s)) throw new Exception("expect " + s); }

            private string ParseIdent()
            {
                SkipWs(); if (Eof()) throw new Exception("ident");
                int start = _pos; char c = Cur();
                if (!(char.IsLetter(c) || c == '_' || c == '$')) throw new Exception("ident");
                Next();
                while (!Eof()) { c = Cur(); if (char.IsLetterOrDigit(c) || c == '_' || c == '$') Next(); else break; }
                return _src.Substring(start, _pos - start);
            }

            private string ParseString()
            {
                SkipWs(); char q = Cur(); if (q != '\'' && q != '"') throw new Exception("string");
                Next(); var sb = new StringBuilder(); bool esc = false;
                while (!Eof())
                {
                    char c = Cur(); Next();
                    if (esc) { sb.Append(c); esc = false; continue; }
                    if (c == '\\') { esc = true; continue; }
                    if (c == q) break; sb.Append(c);
                }
                return sb.ToString();
            }

            private JsVal ParseNumber()
            {
                SkipWs(); int start = _pos; bool dot = false; if (Cur() == '-') Next();
                while (!Eof()) { char c = Cur(); if (char.IsDigit(c)) Next(); else if (c == '.' && !dot) { dot = true; Next(); } else break; }
                var s = _src.Substring(start, _pos - start); double d = 0; double.TryParse(s, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out d); return JsVal.FromNum(d);
            }

            // ---------- Parser/Eval ----------
            private void ParseStatement()
            {
                SkipWs();
                if (Match("var") || Match("let") || Match("const")) { ParseVarDecl(); return; }
                if (Match("if")) { ParseIf(); return; }
                if (Match("while")) { ParseWhile(); return; }
                if (Match("for")) { ParseFor(); return; }
                if (Match("try")) { ParseTryCatchFinally(); return; }
                if (Match("throw")) { var exv = ParseExpression(); Expect(";"); throw new ThrowEx(exv); }
                if (Match("return")) { JsVal v = JsVal.Null(); if (!Match(";")) { v = ParseExpression(); Expect(";"); } throw new ReturnEx(v); }
                if (Match("{")) { while (!Match("}")) ParseStatement(); return; }
                // function decl (parse params)
                if (Match("function"))
                {
                    var name = ParseIdent(); Expect("(");
                    var ps = new List<string>();
                    if (!Match(")"))
                    {
                        do { var p = ParseIdent(); ps.Add(p); } while (Match(","));
                        Expect(")");
                    }
                    Expect("{"); int bodyStart = _pos; int depth = 1; while (!Eof() && depth > 0) { if (Cur() == '{') depth++; else if (Cur() == '}') depth--; Next(); }
                    string body = _src.Substring(bodyStart, Math.Max(0, _pos - bodyStart - 1));
                    try { _e._userFunctions[name] = body; } catch { }
                    try { var def = new JsFuncDef { Body = body }; for (int i = 0; i < ps.Count; i++) def.Params.Add(ps[i]); _e._userFunctionsEx[name] = def; _globals[name] = new JsVal { Obj = def }; } catch { }
                    return;
                }
                // expression / call / assignment
                var exprStart = _pos; var v2 = ParseExpression(); Expect(";");
                // Best-effort call routing for known globals: console.log, alert, window.open, location.reload, history.pushState/replaceState
                // We detect these by re-reading the slice and letting RunInline handle them when they match allowlist.
                try
                {
                    var slice = _src.Substring(exprStart, Math.Max(0, _pos - exprStart));
                    if (slice.IndexOf("console.", StringComparison.Ordinal) >= 0 || slice.IndexOf("alert(", StringComparison.Ordinal) >= 0 || slice.IndexOf("window.", StringComparison.Ordinal) >= 0 || slice.IndexOf("location.", StringComparison.Ordinal) >= 0 || slice.IndexOf("history.", StringComparison.Ordinal) >= 0 || slice.IndexOf("document.getElementById", StringComparison.Ordinal) >= 0 || slice.IndexOf(".style", StringComparison.Ordinal) >= 0 || slice.IndexOf("classList", StringComparison.Ordinal) >= 0)
                    {
                        try
                        {
                            var mStyle = Regex.Match(slice, @"document\s*\.\s*getElementById\s*\(\s*(['""])(?<id>[^'""]+)\1\s*\)\s*\.\s*style\s*\.\s*(?<prop>[A-Za-z-]+)\s*=", RegexOptions.IgnoreCase);
                            if (mStyle.Success)
                            {
                                var id = mStyle.Groups["id"].Value; var prop = mStyle.Groups["prop"].Value; _e.TryUpdateInlineStyle(id, prop, ToStr(v2));
                            }
                            else
                            {
                                var mInner = Regex.Match(slice, @"document\s*\.\s*getElementById\s*\(\s*(['""])(?<id>[^'""]+)\1\s*\)\s*\.\s*innerText\s*=\s*(['""])(?<val>.*?)\3", RegexOptions.IgnoreCase);
                                if (mInner.Success)
                                {
                                    var id2 = mInner.Groups["id"].Value; var val2 = mInner.Groups["val"].Value;
                                    try { var doc2 = new JsDocument(_e, _e._domRoot); var el2 = doc2.getElementById(id2) as JsDomElement; if (el2 != null) el2.innerText = val2; } catch { }
                                }
                                else
                                {
                                    var mHref = Regex.Match(slice, @"(?:window\s*\.\s*)?location\s*\.\s*href\s*=\s*(['""])(?<u>.*?)\1", RegexOptions.IgnoreCase);
                                    if (mHref.Success)
                                    {
                                        try { var url = mHref.Groups["u"].Value; var abs = Resolve(_e._ctx?.BaseUri, url); if (abs != null) _e._host.Navigate(abs); else _e.Navigate(url); } catch { }
                                    }
                                    else
                                    {
                                var mCls = Regex.Match(slice, @"document\s*\.\s*getElementById\s*\(\s*(['""])(?<id>[^'""]+)\1\s*\)\s*\.\s*classList\s*\.\s*(?<op>add|remove|toggle)\s*\(\s*(['""])(?<cls>[^'""]+)\4\s*\)", RegexOptions.IgnoreCase);
                                        if (mCls.Success) _e.TryUpdateClassList(mCls.Groups["id"].Value, mCls.Groups["op"].Value, mCls.Groups["cls"].Value);
                                        else _e.RunInline(slice, _e._ctx);
                                    }
                                }
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }

            private void ParseVarDecl()
            {
                var name = ParseIdent(); JsVal val = JsVal.Null(); if (Match("=")) val = ParseExpression(); Expect(";"); _globals[name] = val;
            }

            private void ParseIf()
            {
                Expect("("); var cond = ParseExpression(); Expect(")"); if (Match("{")) { if (cond.Truthy()) { while (!Match("}")) ParseStatement(); if (Match("else")) { if (Match("{")) { while (!Match("}")) { SkipBlock(); } } } } else { SkipBlockBody(); if (Match("else")) { if (Match("{")) { while (!Match("}")) ParseStatement(); } } } }
                else { // single statement
                    if (cond.Truthy()) ParseStatement(); else { SkipOneStatement(); if (Match("else")) ParseStatement(); }
                }
            }

            private void ParseWhile()
            {
                int save;
                Expect("("); var condStart = _pos; var cond = ParseExpression(); Expect(")");
                if (Match("{"))
                {
                    int bodyStart = _pos; while (cond.Truthy()) { _pos = bodyStart; while (!Match("}")) ParseStatement(); _pos = condStart; cond = ParseExpression(); Expect(")"); Expect("{"); bodyStart = _pos; }
                    // consume remaining body
                    while (!Match("}")) SkipBlock();
                }
                else { save = _pos; if (cond.Truthy()) { ParseStatement(); _pos = condStart; cond = ParseExpression(); Expect(")"); _pos = save; } else { SkipOneStatement(); } }
            }

            private void SkipBlockBody() { int depth = 1; while (!Eof() && depth > 0) { if (Cur() == '{') depth++; else if (Cur() == '}') depth--; Next(); } }
            private void SkipBlock() { if (Cur() == '{') { SkipBlockBody(); } else SkipOneStatement(); }
            private void SkipOneStatement() { if (Match("{")) { SkipBlockBody(); } else { while (!Eof() && Cur() != ';' && Cur() != '}') Next(); if (Cur() == ';') Next(); } }

            private JsVal ParseExpression() { return ParseAssignment(); }

            private sealed class ThrowEx : Exception { public JsVal Value; public ThrowEx(JsVal v) { Value = v; } }

            private void ParseTryCatchFinally()
            {
                // try { ... } [catch (e) { ... }] [finally { ... }]
                string tryBody = CaptureBodyAsText();
                bool hasCatch = false; string catchVar = null; string catchBody = null; bool hasFinally = false; string finallyBody = null;
                SkipWs();
                if (Match("catch"))
                {
                    hasCatch = true; Expect("("); catchVar = ParseIdent(); Expect(")"); catchBody = CaptureBodyAsText();
                }
                SkipWs();
                if (Match("finally"))
                {
                    hasFinally = true; finallyBody = CaptureBodyAsText();
                }
                try
                {
                    ExecuteString(tryBody);
                }
                catch (ThrowEx te)
                {
                    if (hasCatch)
                    {
                        if (!string.IsNullOrEmpty(catchVar)) _globals[catchVar] = te.Value ?? JsVal.Null();
                        ExecuteString(catchBody);
                    }
                }
                finally
                {
                    if (hasFinally) ExecuteString(finallyBody);
                }
            }

            private void ParseFor()
            {
                // Supports:
                //  - for (var k in expr) stmt;
                //  - for (k in expr) stmt;
                //  - for (init; cond; post) stmt;
                Expect("(");
                SkipWs();

                // Try for-in first
                int forHeadStart = _pos;
                bool hadVar = Match("var");
                SkipWs();
                string vname = null; int afterVarPos = _pos;
                try { vname = ParseIdent(); }
                catch { vname = null; }
                SkipWs();
                if (vname != null && Match("in"))
                {
                    // for-in branch
                    var iterable = ParseExpression();
                    Expect(")");
                    string body = CaptureBodyAsText();
                    var dict = iterable.Obj as Dictionary<string, JsVal>;
                    var list = iterable.Obj as List<JsVal>;
                    if (dict != null)
                    {
                        foreach (var kv in dict)
                        {
                            _globals[vname] = JsVal.FromStr(kv.Key);
                            ExecuteString(body);
                        }
                    }
                    else if (list != null)
                    {
                        for (int i = 0; i < list.Count; i++) { _globals[vname] = JsVal.FromNum(i); ExecuteString(body); }
                    }
                    return;
                }

                // Not for-in: reset and parse general for(init;cond;post)
                _pos = forHeadStart;
                // init
                if (Match(";"))
                {
                    // no init
                }
                else if (Match("var"))
                {
                    // simple "var name[=expr]" inside for header
                    SkipWs(); var nm = ParseIdent();
                    if (Match("=")) { var initv = ParseExpression(); _globals[nm] = initv; }
                    else { _globals[nm] = JsVal.Null(); }
                    Expect(";");
                }
                else
                {
                    // expression initializer
                    var _ = ParseExpression();
                    Expect(";");
                }

                // Remember cond and post positions
                int condStart = _pos;
                bool hasCond = true;
                JsVal condValFirst = null;
                if (Match(";"))
                {
                    hasCond = false; // always true
                }
                else
                {
                    // evaluate once to advance to ';'
                    condValFirst = ParseExpression();
                    Expect(";");
                }

                int postStart = _pos;
                // Skip post expression without executing it initially: scan to matching ')'
                int scanPos = _pos; int depth = 0; bool foundClose = false; int closePos = _pos;
                while (!Eof())
                {
                    char ch = Cur();
                    if (ch == '\'') { ParseString(); continue; }
                    if (ch == '"') { ParseString(); continue; }
                    if (ch == '(') { depth++; Next(); continue; }
                    if (ch == ')') { if (depth == 0) { foundClose = true; closePos = _pos; break; } depth--; Next(); continue; }
                    Next();
                }
                if (!foundClose) { if (!Eof() && Cur() == ')') closePos = _pos; }
                _pos = closePos;
                Expect(")");

                // Capture body as text for simple iteration execution
                string bodyText = CaptureBodyAsText();
                int afterBody = _pos;

                // Loop
                while (true)
                {
                    bool condOk = true;
                    if (hasCond)
                    {
                        _pos = condStart;
                        var c = ParseExpression();
                        Expect(";");
                        condOk = c != null && c.Truthy();
                    }
                    if (!condOk) break;

                    // Execute body
                    try { ExecuteString(bodyText); } catch { }

                    // Execute post
                    _pos = postStart;
                    if (postStart < closePos)
                    {
                        try { var __tmp = ParseExpression(); } catch { }
                    }
                    // move past ')'
                    try { Expect(")"); } catch { }
                }

                // position after the entire for statement
                _pos = afterBody;
            }

            private string CaptureBodyAsText()
            {
                SkipWs(); if (Match("{")) { int start = _pos; int depth = 1; while (!Eof() && depth > 0) { if (Cur() == '{') depth++; else if (Cur() == '}') depth--; Next(); } return _src.Substring(start, Math.Max(0, _pos - start - 1)); }
                int s = _pos; while (!Eof() && Cur() != ';') Next(); if (!Eof()) Next(); return _src.Substring(s, _pos - s);
            }

            private void ExecuteString(string code)
            { var child = new JsMiniRunner(_e); child._globals.Clear(); foreach (var kv in _globals) child._globals[kv.Key] = kv.Value; child._src = code ?? ""; child._pos = 0; child._len = child._src.Length; child.SkipWs(); while (!child.Eof()) { child.ParseStatement(); child.SkipWs(); } foreach (var kv in child._globals) _globals[kv.Key] = kv.Value; }

            private JsVal ParseAssignment()
            {
                int save = _pos; try
                {
                    // IDENT = expr (simple)
                    var name = ParseIdent(); if (Match("=")) { var v = ParseAssignment(); _globals[name] = v; return v; }
                    // Deep lvalue chain: base.prop[...].prop
                    _pos = save;
                    string baseNm; List<string> chain;
                    if (TryParseDeepLValue(out baseNm, out chain))
                    {
                        if (Match("="))
                        {
                            var rhs = ParseAssignment();
                            JsVal cur; _globals.TryGetValue(baseNm, out cur);
                            for (int i = 0; i < chain.Count - 1; i++) cur = GetMember(cur, chain[i]);
                            var prop = chain[chain.Count - 1];
                            // Host: location.href
                            if (cur != null && cur.Obj is HostLocation && string.Equals(prop, "href", StringComparison.Ordinal))
                            { try { var s = ToStr(rhs); var abs = Resolve(_e._ctx?.BaseUri, s); if (abs != null) _e._host.Navigate(abs); else _e.Navigate(s); } catch { } return rhs; }
                            // Host: element.innerText / textContent
                            var hel = cur != null ? cur.Obj as HostElement : null;
                            if (hel != null && string.Equals(prop, "innerText", StringComparison.Ordinal))
                            { try { if (!string.IsNullOrEmpty(hel.Id)) { var doc = new JsDocument(_e, _e._domRoot); var el = doc.getElementById(hel.Id) as JsDomElement; if (el != null) el.innerText = ToStr(rhs); } else if (hel.Node != null) { hel.Node.RemoveAllChildren(); var t = new LiteElement("#text"); t.Text = ToStr(rhs); hel.Node.Append(t); _e.RequestRepaint(); } } catch { } return rhs; }
                            if (hel != null && string.Equals(prop, "textContent", StringComparison.Ordinal))
                            { try { if (!string.IsNullOrEmpty(hel.Id)) { var doc = new JsDocument(_e, _e._domRoot); var el = doc.getElementById(hel.Id) as JsDomElement; if (el != null) el.innerText = ToStr(rhs); } else if (hel.Node != null) { hel.Node.RemoveAllChildren(); var t = new LiteElement("#text"); t.Text = ToStr(rhs); hel.Node.Append(t); _e.RequestRepaint(); } } catch { } return rhs; }
                            // JS-0 DOM bridge element.innerText / textContent / id
                            var jde = cur != null ? cur.Obj as JsDomElement : null;
                            if (jde != null)
                            {
                                if (string.Equals(prop, "innerText", StringComparison.Ordinal))
                                { try { jde.innerText = ToStr(rhs); } catch { } return rhs; }
                                if (string.Equals(prop, "textContent", StringComparison.Ordinal))
                                { try { jde.innerText = ToStr(rhs); } catch { } return rhs; }
                                if (string.Equals(prop, "id", StringComparison.Ordinal))
                                { try { jde.id = ToStr(rhs); } catch { } return rhs; }
                            }
                            // dataset write: dataset.foo = 'bar'
                            var hds = cur != null ? cur.Obj as HostDataset : null;
                            if (hds != null)
                            { try { if (hds.Node != null && !string.IsNullOrEmpty(prop)) hds.Node.SetAttribute("data-" + prop, ToStr(rhs)); } catch { } return rhs; }
                            // Host: style.prop
                            var hst = cur != null ? cur.Obj as HostStyle : null; if (hst != null)
                            { try { var vstr = ToStr(rhs); if (!string.IsNullOrEmpty(hst.Id)) _e.TryUpdateInlineStyle(hst.Id, prop, vstr); else if (hst.Node != null) { var style = hst.Node.GetAttribute("style") ?? ""; var dict = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase); foreach (var part in style.Split(new[]{';'},StringSplitOptions.RemoveEmptyEntries)) { var kv=part.Split(new[]{':'},2); if (kv.Length==2) dict[kv[0].Trim()] = kv[1].Trim(); } dict[prop]=vstr??""; var sb=new StringBuilder(); bool first=true; foreach(var kv in dict){ if(!first) sb.Append(';'); first=false; sb.Append(kv.Key).Append(':').Append(kv.Value);} hst.Node.SetAttribute("style", sb.ToString()); } } catch { } return rhs; }
                            // User map fallback
                            JsVal root; if (!_globals.TryGetValue(baseNm, out root) || !(root.Obj is Dictionary<string, JsVal>)) root = new JsVal { Obj = new Dictionary<string, JsVal>(StringComparer.Ordinal) };
                            var map = root.Obj as Dictionary<string, JsVal>; map[prop] = rhs; _globals[baseNm] = root; return rhs;
                        }
                        _pos = save;
                    }
                    _pos = save; return ParseOr();
                }
                catch { _pos = save; return ParseOr(); }
            }

            private bool TryParseDeepLValue(out string baseName, out List<string> keys)
            {
                baseName = null; keys = new List<string>(); int p = _pos;
                try
                {
                    var nm = ParseIdent(); if (string.IsNullOrEmpty(nm)) { _pos = p; return false; }
                    baseName = nm;
                    while (true)
                    {
                        SkipWs(); if (Match(".")) { var k = ParseIdent(); keys.Add(k); continue; }
                        if (Match("[")) { var kv = ParseExpression(); Expect("]"); keys.Add(ToStr(kv)); continue; }
                        break;
                    }
                    if (keys.Count == 0) { _pos = p; return false; }
                    return true;
                }
                catch { _pos = p; baseName = null; keys = null; return false; }
            }

            private bool TryParseObjPropLValue(out string objName, out string prop)
            {
                objName = null; prop = null; int p = _pos; try
                {
                    SkipWs(); int start = _pos; var id = ParseIdent(); if (string.IsNullOrEmpty(id)) { _pos = p; return false; }
                    SkipWs(); if (Match(".")) { var key = ParseIdent(); if (string.IsNullOrEmpty(key)) { _pos = p; return false; } objName = id; prop = key; return true; }
                    if (Match("[")) { var s = ParseExpression(); Expect("]"); objName = id; prop = ToStr(s); return true; }
                    _pos = p; return false;
                }
                catch { _pos = p; return false; }
            }

            private JsVal ParseOr() { var v = ParseAnd(); while (true) { if (Match("||")) { var r = ParseAnd(); v = JsVal.FromBool(v.Truthy() || r.Truthy()); } else break; } return v; }
            private JsVal ParseAnd() { var v = ParseEquality(); while (true) { if (Match("&&")) { var r = ParseEquality(); v = JsVal.FromBool(v.Truthy() && r.Truthy()); } else break; } return v; }
            private JsVal ParseEquality() { var v = ParseRel(); while (true) { if (Match("===") || Match("==")) { var r = ParseRel(); v = JsVal.FromBool(ToStr(v) == ToStr(r)); } else if (Match("!==") || Match("!=")) { var r2 = ParseRel(); v = JsVal.FromBool(ToStr(v) != ToStr(r2)); } else break; } return v; }
            private JsVal ParseRel() { var v = ParseAdd(); while (true) { if (Match("<=")) { var r = ParseAdd(); v = JsVal.FromBool(ToNum(v) <= ToNum(r)); } else if (Match(">=")) { var r2 = ParseAdd(); v = JsVal.FromBool(ToNum(v) >= ToNum(r2)); } else if (Match("<")) { var r3 = ParseAdd(); v = JsVal.FromBool(ToNum(v) < ToNum(r3)); } else if (Match(">")) { var r4 = ParseAdd(); v = JsVal.FromBool(ToNum(v) > ToNum(r4)); } else if (Match("instanceof")) { var ctor = ParseAdd(); v = JsVal.FromBool(InstanceOf(v, ctor)); } else break; } return v; }
            private JsVal ParseAdd() { var v = ParseMul(); while (true) { if (Match("+")) { var r = ParseMul(); if (v.Str != null || r.Str != null) v = JsVal.FromStr(ToStr(v) + ToStr(r)); else v = JsVal.FromNum(ToNum(v) + ToNum(r)); } else if (Match("-")) { var r2 = ParseMul(); v = JsVal.FromNum(ToNum(v) - ToNum(r2)); } else break; } return v; }
            private JsVal ParseMul() { var v = ParseUnary(); while (true) { if (Match("*")) { var r = ParseUnary(); v = JsVal.FromNum(ToNum(v) * ToNum(r)); } else if (Match("/")) { var r2 = ParseUnary(); var denom = ToNum(r2); v = JsVal.FromNum(denom == 0 ? 0 : ToNum(v) / denom); } else if (Match("%")) { var r3 = ParseUnary(); v = JsVal.FromNum(ToNum(v) % ToNum(r3)); } else break; } return v; }
            private JsVal ParseUnary()
            {
                if (Match("typeof")) { var tv = ParseUnary(); return JsVal.FromStr(TypeOf(tv)); }
                if (Match("!")) { var v = ParseUnary(); return JsVal.FromBool(!v.Truthy()); }
                if (Match("-")) { var v2 = ParseUnary(); return JsVal.FromNum(-ToNum(v2)); }
                if (Match("+")) { var v3 = ParseUnary(); return JsVal.FromNum(ToNum(v3)); }
                if (Match("new"))
                {
                    var type = ParseIdent();
                    if (string.Equals(type, "Promise", StringComparison.Ordinal))
                    {
                        Expect("("); JsVal exec = null; if (!Match(")")) { exec = ParseExpression(); Expect(")"); }
                        var p = new HostPromise { E = _e, State = 0, Value = JsVal.Null() };
                        var resolve = new JsFuncDef { Body = null }; resolve.Params.Add("v");
                        var reject = new JsFuncDef { Body = null }; reject.Params.Add("e");
                        // Call executor if function provided
                        var fdef = exec != null ? exec.Obj as JsFuncDef : null;
                        if (fdef != null)
                        {
                            try
                            {
                                var runner = new JsMiniRunner(_e);
                                // Provide resolve/reject as callable HostFunc to executor
                                var resHF = new JsVal { Obj = new HostFunc(a => { var v = a.Count > 0 ? a[0] : JsVal.Null(); p.State = 1; p.Value = v; // schedule handlers
                                    _e.EnqueueMicrotask(() => { try { ProcessPromiseHandlers(p); } catch { } }); return JsVal.Null(); }) };
                                var rejHF = new JsVal { Obj = new HostFunc(a => { var v = a.Count > 0 ? a[0] : JsVal.Null(); p.State = -1; p.Value = v; _e.EnqueueMicrotask(() => { try { ProcessPromiseHandlers(p); } catch { } }); return JsVal.Null(); }) };
                                // Execute executor(resolve,reject)
                                var child = new JsMiniRunner(_e);
                                child.InvokeFunction(fdef, new List<JsVal> { resHF, rejHF });
                            }
                            catch { }
                        }
                        return new JsVal { Obj = p };
                    }
                }
                return ParsePrimary();
            }
            private JsVal ParsePrimary()
            {
                SkipWs(); char c = Cur();
                JsVal v = null;
                if (c == '\'' || c == '"') v = JsVal.FromStr(ParseString());
                else if (char.IsDigit(c) || c == '-') v = ParseNumber();
                else if (Match("true")) v = JsVal.FromBool(true);
                else if (Match("false")) v = JsVal.FromBool(false);
                else if (Match("null")) v = JsVal.Null();
                else if (Match("{")) { v = ParseObjectLiteral(); }
                else if (Match("[")) { v = ParseArrayLiteral(); }
                else if (TryParseArrowFunction(out v)) { }
                else if (Match("(")) { v = ParseExpression(); Expect(")"); }
                else if (Match("function")) { v = ParseFunctionExpression(); }
                else { var id = ParseIdent(); JsVal tmp; if (_globals.TryGetValue(id, out tmp)) v = tmp; else v = JsVal.Null(); }

                while (true)
                {
                    if (Match(".")) { var name = ParseIdent(); v = GetMember(v, name); continue; }
                    if (Match("[")) { var key = ParseExpression(); Expect("]"); v = GetIndex(v, key); continue; }
                    if (Match("(")) { var args = ParseArguments(); v = Invoke(v, args); continue; }
                    break;
                }
                return v ?? JsVal.Null();
            }

            private bool TryParseArrowFunction(out JsVal func)
            {
                func = null; int p0 = _pos; try
                {
                    // (a,b)=>expr or a=>expr
                    List<string> ps = new List<string>();
                    if (Match("("))
                    {
                        if (!Match(")"))
                        {
                            do { var p = ParseIdent(); ps.Add(p); } while (Match(","));
                            Expect(")");
                        }
                    }
                    else
                    {
                        // single param form
                        var single = ParseIdent(); ps.Add(single);
                    }
                    SkipWs(); if (!Match("=>")) { _pos = p0; return false; }
                    SkipWs();
                    var def = new JsFuncDef(); for (int i = 0; i < ps.Count; i++) def.Params.Add(ps[i]);
                    if (Match("{"))
                    {
                        int start = _pos; int depth = 1; while (!Eof() && depth > 0) { if (Cur() == '{') depth++; else if (Cur() == '}') depth--; Next(); }
                        def.Body = _src.Substring(start, Math.Max(0, _pos - start - 1));
                    }
                    else
                    {
                        int es = _pos; var _ = ParseExpression(); int ee = _pos; def.Expr = _src.Substring(es, ee - es);
                    }
                    func = new JsVal { Obj = def }; return true;
                }
                catch { _pos = p0; func = null; return false; }
            }

            private JsVal ParseFunctionExpression()
            {
                Expect("("); var ps = new List<string>(); if (!Match(")")) { do { var p = ParseIdent(); ps.Add(p); } while (Match(",")); Expect(")"); }
                Expect("{"); int bodyStart = _pos; int depth = 1; while (!Eof() && depth > 0) { if (Cur() == '{') depth++; else if (Cur() == '}') depth--; Next(); }
                string body = _src.Substring(bodyStart, Math.Max(0, _pos - bodyStart - 1));
                var def = new JsFuncDef { Body = body }; for (int i = 0; i < ps.Count; i++) def.Params.Add(ps[i]);
                return new JsVal { Obj = def };
            }

            private JsVal ParseObjectLiteral()
            {
                var dict = new Dictionary<string, JsVal>(StringComparer.Ordinal);
                SkipWs(); if (Match("}")) return new JsVal { Obj = dict };
                while (true) { string key; SkipWs(); if (Cur() == '\'' || Cur() == '"') key = ParseString(); else key = ParseIdent(); Expect(":"); var val = ParseExpression(); dict[key] = val; if (Match("}")) break; Expect(","); }
                return new JsVal { Obj = dict };
            }

            private JsVal ParseArrayLiteral()
            {
                var list = new List<JsVal>(); SkipWs(); if (Match("]")) return new JsVal { Obj = list }; while (true) { var v = ParseExpression(); list.Add(v); if (Match("]")) break; Expect(","); } return new JsVal { Obj = list };
            }

            private List<JsVal> ParseArguments()
            { var args = new List<JsVal>(); SkipWs(); if (Match(")")) return args; do { var a = ParseExpression(); args.Add(a); } while (Match(",")); Expect(")"); return args; }

            private JsVal GetMember(JsVal obj, string name)
            {
                if (obj == null) return JsVal.Null();
                var map = obj.Obj as Dictionary<string, JsVal>; if (map != null) { JsVal v; return map.TryGetValue(name, out v) ? v : JsVal.Null(); }
                var arr = obj.Obj as List<JsVal>; if (arr != null) { if (name == "length") return JsVal.FromNum(arr.Count); return JsVal.Null(); }

                // Host objects
                if (obj.Obj is HostDocument)
                {
                    if (name == "cookie")
                    {
                        try { var s = _e.GetCookieString(_e._ctx != null ? _e._ctx.BaseUri : null); return JsVal.FromStr(s ?? ""); } catch { return JsVal.FromStr(""); }
                    }
                    if (name == "location") return new JsVal { Obj = new HostLocation(_e) };
                    if (name == "getElementById")
                        return new JsVal { Obj = new HostFunc(args =>
                        {
                            string id = ToStr(args.Count > 0 ? args[0] : JsVal.Null());
                            try
                            {
                                var doc = new JsDocument(_e, _e._domRoot);
                                var jel = doc.getElementById(id) as JsDomElement;
                                LiteElement node = null; try { if (jel != null) node = jel._node; } catch { }
                                return new JsVal { Obj = new HostElement(_e, id) { Node = node } };
                            }
                            catch { return new JsVal { Obj = new HostElement(_e, id) }; }
                        }) };
                    if (name == "querySelector")
                        return new JsVal { Obj = new HostFunc(args =>
                        {
                            try
                            {
                                string sel = ToStr(args.Count > 0 ? args[0] : JsVal.Null());
                                var doc = new JsDocument(_e, _e._domRoot);
                                var jsel = doc.querySelector(sel) as JsDomElement;
                                if (jsel != null)
                                {
                                    var idv = jsel.getAttribute("id");
                                    return new JsVal { Obj = new HostElement(_e, idv) };
                                }
                            }
                            catch { }
                            return JsVal.Null();
                        }) };
                    if (name == "querySelectorAll")
                        return new JsVal { Obj = new HostFunc(args =>
                        {
                            try
                            {
                                string sel = ToStr(args.Count > 0 ? args[0] : JsVal.Null());
                                var doc = new JsDocument(_e, _e._domRoot);
                                var results = new List<JsVal>();
                                var nodeArray = doc.querySelectorAll(sel) as object[];
                                if (nodeArray != null)
                                {
                                    for (int i = 0; i < nodeArray.Length; i++)
                                    {
                                        var el = nodeArray[i] as JsDomElement;
                                        if (el != null)
                                        {
                                            var idv = el.getAttribute("id");
                                            results.Add(new JsVal { Obj = new HostElement(_e, idv) });
                                        }
                                    }
                                }
                                return new JsVal { Obj = results };
                            }
                            catch { return new JsVal { Obj = new List<JsVal>() }; }
                        }) };
                    if (name == "createElement")
                        return new JsVal { Obj = new HostFunc(args =>
                        {
                            try
                            {
                                string tag = ToStr(args.Count > 0 ? args[0] : JsVal.Null());
                                var doc = new JsDocument(_e, _e._domRoot);
                                var el = doc.createElement(tag);
                                return new JsVal { Obj = el };
                            }
                            catch { return JsVal.Null(); }
                        }) };
                    if (name == "createTextNode")
                        return new JsVal { Obj = new HostFunc(args =>
                        {
                            try
                            {
                                string text = ToStr(args.Count > 0 ? args[0] : JsVal.Null());
                                var doc = new JsDocument(_e, _e._domRoot);
                                var t = doc.createTextNode(text);
                                return new JsVal { Obj = t };
                            }
                            catch { return JsVal.Null(); }
                        }) };
                    if (name == "appendChild")
                        return new JsVal { Obj = new HostFunc(args =>
                        {
                            try
                            {
                                var doc = new JsDocument(_e, _e._domRoot);
                                var child = args.Count > 0 ? args[0].Obj as JsDomNodeBase : null;
                                if (child != null) doc.appendChild(child);
                            }
                            catch { }
                            return JsVal.Null();
                        }) };
                    if (name == "removeChild")
                        return new JsVal { Obj = new HostFunc(args =>
                        {
                            try
                            {
                                var b = new JsDocument(_e, _e._domRoot).body;
                                var child = args.Count > 0 ? args[0].Obj as JsDomNodeBase : null;
                                if (child != null)
                                {
                                    try { b._node.Children.Remove(child._node); } catch { }
                                    _e.RequestRepaint();
                                }
                            }
                            catch { }
                            return JsVal.Null();
                        }) };
                    if (name == "body")
                    {
                        try { return new JsVal { Obj = new JsDocument(_e, _e._domRoot).body }; } catch { return JsVal.Null(); }
                    }
                    return JsVal.Null();
                }
                // JS-0 DOM objects (new document.createElement, etc.)
                if (obj.Obj is JsDomElement)
                {
                    var jde = (JsDomElement)obj.Obj;
                    if (name == "appendChild")
                        return new JsVal { Obj = new HostFunc(args => { try { var child = args.Count > 0 ? args[0].Obj as JsDomNodeBase : null; if (child != null) jde.appendChild(child); } catch { } return JsVal.Null(); }) };
                    if (name == "removeChild")
                        return new JsVal { Obj = new HostFunc(args => { try { var child = args.Count > 0 ? args[0].Obj as JsDomNodeBase : null; if (child != null) jde.removeChild(child); } catch { } return JsVal.Null(); }) };
                    if (name == "setAttribute")
                        return new JsVal { Obj = new HostFunc(args => { try { string an = ToStr(args.Count > 0 ? args[0] : JsVal.Null()); string av = ToStr(args.Count > 1 ? args[1] : JsVal.Null()); jde.setAttribute(an, av); } catch { } return JsVal.Null(); }) };
                    if (name == "getAttribute")
                        return new JsVal { Obj = new HostFunc(args => { try { string an = ToStr(args.Count > 0 ? args[0] : JsVal.Null()); var v = jde.getAttribute(an); return v == null ? JsVal.Null() : JsVal.FromStr(v); } catch { } return JsVal.Null(); }) };
                    if (name == "innerText")
                    {
                        try { return JsVal.FromStr(jde.innerText ?? ""); } catch { return JsVal.Null(); }
                    }
                    if (name == "style") return new JsVal { Obj = new HostStyle(_e, null) { Node = jde._node } };
                    if (name == "classList") return new JsVal { Obj = new HostClassList(_e, null) { Node = jde._node } };
                    if (name == "dataset") return new JsVal { Obj = new HostDataset(_e, jde._node) };
                    if (name == "dataset")
                    {
                        try
                        {
                            var maps = new Dictionary<string, JsVal>(StringComparer.OrdinalIgnoreCase);
                            var n = jde._node; if (n != null && n.Attr != null)
                            {
                                foreach (var kv in n.Attr)
                                    if (kv.Key != null && kv.Key.StartsWith("data-", StringComparison.OrdinalIgnoreCase))
                                        maps[kv.Key.Substring(5)] = JsVal.FromStr(kv.Value);
                            }
                            return new JsVal { Obj = maps };
                        }
                        catch { return new JsVal { Obj = new Dictionary<string, JsVal>() }; }
                    }
                    if (name == "getBoundingClientRect")
                    {
                        return new JsVal { Obj = new HostFunc(args =>
                        {
                            var rect = new Dictionary<string, JsVal>(StringComparer.Ordinal)
                            { {"x",JsVal.FromNum(0)},{"y",JsVal.FromNum(0)},{"left",JsVal.FromNum(0)},{"top",JsVal.FromNum(0)},{"width",JsVal.FromNum(0)},{"height",JsVal.FromNum(0)},{"right",JsVal.FromNum(0)},{"bottom",JsVal.FromNum(0)} };
                            return new JsVal { Obj = rect };
                        }) };
                    }
                    if (name == "querySelector") return new JsVal { Obj = new HostFunc(args => { try { string s = ToStr(args.Count > 0 ? args[0] : JsVal.Null()); var r = jde.querySelector(s) as JsDomElement; return r == null ? JsVal.Null() : new JsVal { Obj = r }; } catch { } return JsVal.Null(); }) };
                    if (name == "querySelectorAll") return new JsVal { Obj = new HostFunc(args => { try { string s = ToStr(args.Count > 0 ? args[0] : JsVal.Null()); var arrs = jde.querySelectorAll(s) as object[]; var list = new List<JsVal>(); if (arrs != null) { for (int i = 0; i < arrs.Length; i++) { var el = arrs[i] as JsDomElement; if (el != null) list.Add(new JsVal { Obj = el }); } } return new JsVal { Obj = list }; } catch { } return new JsVal { Obj = new List<JsVal>() }; }) };
                    return JsVal.Null();
                }
                if (obj.Obj is HostElement)
                {
                    var he = (HostElement)obj.Obj;
                    if (name == "style") return new JsVal { Obj = new HostStyle(_e, he.Id) { Node = he.Node } };
                    if (name == "classList") return new JsVal { Obj = new HostClassList(_e, he.Id) { Node = he.Node } };
                    if (name == "dataset") return new JsVal { Obj = new HostDataset(_e, he.Node) };
                    if (name == "addEventListener")
                    {
                        return new JsVal { Obj = new HostFunc(args =>
                        {
                            try
                            {
                                string evt = ToStr(args.Count > 0 ? args[0] : JsVal.Null());
                                // ensure element has id
                                if (string.IsNullOrEmpty(he.Id) && he.Node != null)
                                {
                                    var genId = "auto_" + (_e._cbCounter++).ToString();
                                    he.Node.SetAttribute("id", genId); he.Id = genId;
                                }
                                if (!string.IsNullOrEmpty(he.Id))
                                {
                                    var v = args.Count > 1 ? args[1] : JsVal.Null();
                                    var def = v != null ? v.Obj as JsFuncDef : null;
                                    if (def != null)
                                    {
                                        var gen = "__cb" + (_e._cbCounter++).ToString();
                                        try { _e._userFunctionsEx[gen] = def; } catch { }
                                        _e.RegisterElementListener(he.Id, evt, gen);
                                    }
                                    else
                                    {
                                        var nameStr = ToStr(v);
                                        if (!string.IsNullOrWhiteSpace(nameStr)) _e.RegisterElementListener(he.Id, evt, nameStr);
                                    }
                                }
                            }
                            catch { }
                            return JsVal.Null();
                        }) };
                    }
                    if (name == "setAttribute") return new JsVal { Obj = new HostFunc(args => { string an = ToStr(args.Count > 0 ? args[0] : JsVal.Null()); string av = ToStr(args.Count > 1 ? args[1] : JsVal.Null()); try { var doc = new JsDocument(_e, _e._domRoot); var el = doc.getElementById(he.Id) as JsDomElement; if (el != null) el.setAttribute(an, av); } catch { } return JsVal.Null(); }) };
                    if (name == "getAttribute") return new JsVal { Obj = new HostFunc(args => { string an = ToStr(args.Count > 0 ? args[0] : JsVal.Null()); try { var doc = new JsDocument(_e, _e._domRoot); var el = doc.getElementById(he.Id) as JsDomElement; if (el != null) { var v = el.getAttribute(an); return v == null ? JsVal.Null() : JsVal.FromStr(v); } } catch { } return JsVal.Null(); }) };
                    if (name == "innerText") { try { var doc = new JsDocument(_e, _e._domRoot); var el = doc.getElementById(he.Id) as JsDomElement; if (el != null) return JsVal.FromStr(el.innerText ?? ""); } catch { } return JsVal.Null(); }
                    if (name == "removeAttribute") return new JsVal { Obj = new HostFunc(args => { string an = ToStr(args.Count > 0 ? args[0] : JsVal.Null()); try { var doc = new JsDocument(_e, _e._domRoot); var el = doc.getElementById(he.Id) as JsDomElement; if (el != null) el.setAttribute(an, null); } catch { } return JsVal.Null(); }) };
                    if (name == "hasAttribute") return new JsVal { Obj = new HostFunc(args => { string an = ToStr(args.Count > 0 ? args[0] : JsVal.Null()); try { var doc = new JsDocument(_e, _e._domRoot); var el = doc.getElementById(he.Id) as JsDomElement; if (el != null) { var v = el.getAttribute(an); return JsVal.FromBool(!string.IsNullOrEmpty(v)); } } catch { } return JsVal.FromBool(false); }) };
                    return JsVal.Null();
                }
                if (obj.Obj is JsFuncDef)
                {
                    var fdef = (JsFuncDef)obj.Obj;
                    // use hidden bag in globals for function properties
                    Dictionary<string, JsVal> bag = null; JsVal ex;
                    var gkey = "__fn_" + fdef.GetHashCode().ToString();
                    if (_globals.TryGetValue(gkey, out ex)) bag = ex.Obj as Dictionary<string, JsVal>;
                    if (bag == null) { bag = new Dictionary<string, JsVal>(StringComparer.Ordinal); _globals[gkey] = new JsVal { Obj = bag }; }
                    JsVal got;
                    if (string.Equals(name, "prototype", StringComparison.Ordinal))
                    {
                        if (!bag.TryGetValue("prototype", out got)) { got = new JsVal { Obj = new Dictionary<string, JsVal>(StringComparer.Ordinal) }; bag["prototype"] = got; }
                        return got;
                    }
                    if (bag.TryGetValue(name, out got)) return got;
                    return JsVal.Null();
                }
                if (obj.Obj is HostStyle)
                {
                    if (name == "setProperty") { var hs = (HostStyle)obj.Obj; return new JsVal { Obj = new HostFunc(args => { string prop = ToStr(args.Count > 0 ? args[0] : JsVal.Null()); string val = ToStr(args.Count > 1 ? args[1] : JsVal.Null()); try { if (!string.IsNullOrEmpty(hs.Id)) _e.TryUpdateInlineStyle(hs.Id, prop, val); else if (hs.Node != null) { var style = hs.Node.GetAttribute("style") ?? ""; var dict = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase); foreach (var part in style.Split(new[] {';'}, StringSplitOptions.RemoveEmptyEntries)) { var kv = part.Split(new[]{':'},2); if (kv.Length==2) dict[kv[0].Trim()] = kv[1].Trim(); } dict[prop]=val??""; var sb=new StringBuilder(); bool first=true; foreach(var kv in dict){ if(!first) sb.Append(';'); first=false; sb.Append(kv.Key).Append(':').Append(kv.Value);} hs.Node.SetAttribute("style", sb.ToString()); } } catch { } return JsVal.Null(); }) }; }
                    return JsVal.Null();
                }
                if (obj.Obj is HostClassList)
                {
                    var cl = (HostClassList)obj.Obj;
                    if (name == "add" || name == "remove" || name == "toggle") return new JsVal { Obj = new HostFunc(args => { string cls = ToStr(args.Count > 0 ? args[0] : JsVal.Null()); try { if (!string.IsNullOrEmpty(cl.Id)) _e.TryUpdateClassList(cl.Id, name, cls); else if (cl.Node != null) { if (name=="add") cl.Node.AddClass(cls); else if (name=="remove") cl.Node.RemoveClass(cls); else cl.Node.ToggleClass(cls); } } catch { } return JsVal.Null(); }) };
                    if (name == "contains") return new JsVal { Obj = new HostFunc(args => { string cls = ToStr(args.Count > 0 ? args[0] : JsVal.Null()); try { if (cl.Node != null) { var cur = cl.Node.GetAttribute("class") ?? ""; var set = new HashSet<string>(cur.Split(new[]{' '},StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal); return JsVal.FromBool(set.Contains(cls)); } } catch { } return JsVal.FromBool(false); }) };
                    return JsVal.Null();
                }
                if (obj.Obj is HostDataset)
                {
                    var ds = (HostDataset)obj.Obj;
                    if (name == "set") return new JsVal { Obj = new HostFunc(args => { try { var k = ToStr(args.Count>0?args[0]:JsVal.Null()); var v = ToStr(args.Count>1?args[1]:JsVal.Null()); if (ds.Node!=null && !string.IsNullOrEmpty(k)) ds.Node.SetAttribute("data-"+k, v??""); } catch { } return JsVal.Null(); }) };
                    // reading arbitrary key as property
                    try { var v = ds.Node != null ? ds.Node.GetAttribute("data-" + name) : null; if (v != null) return JsVal.FromStr(v); } catch { }
                    return JsVal.Null();
                }
                if (obj.Obj is HostClipboard)
                {
                    if (name == "readText")
                        return new JsVal { Obj = new HostFunc(args =>
                        {
                            string text = "";
                            try
                            {
#if HAS_CLIPBOARD
                                var data = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
                                if (data != null && data.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text))
                                {
                                    var op = data.GetTextAsync(); op.AsTask().Wait(500);
                                    try { text = op.GetResults(); } catch { }
                                }
#endif
                            }
                            catch { }
                            var fn = args.Count>0 ? args[0].Obj as JsFuncDef : null;
                            if (fn != null) { var r = new JsMiniRunner(_e); r.InvokeFunction(fn, new List<JsVal> { JsVal.FromStr(text) }); return JsVal.Null(); }
                            return JsVal.FromStr(text);
                        }) };
                    if (name == "writeText")
                        return new JsVal { Obj = new HostFunc(args =>
                        {
                            try
                            {
#if HAS_CLIPBOARD
                                var s = ToStr(args.Count>0?args[0]:JsVal.Null());
                                var pkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
                                pkg.SetText(s ?? "");
                                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
                                Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
#endif
                            }
                            catch { }
                            return JsVal.Null();
                        }) };
                    return JsVal.Null();
                }
                if (obj.Obj is HostConsole)
                {
                    if (name == "log") return new JsVal { Obj = new HostFunc(args => { try { _e._host.SetStatus(args.Count > 0 ? ToStr(args[0]) : ""); } catch { } return JsVal.Null(); }) };
                    return JsVal.Null();
                }
                if (obj.Obj is HostHistory)
                {
                    if (name == "pushState") return new JsVal { Obj = new HostFunc(args => { try { string url = ToStr(args.Count > 2 ? args[2] : JsVal.Null()); var u = Resolve(_e._ctx?.BaseUri, url); if (u != null) _e.HistoryPush(u); } catch { } return JsVal.Null(); }) };
                    if (name == "replaceState") return new JsVal { Obj = new HostFunc(args => { try { string url = ToStr(args.Count > 2 ? args[2] : JsVal.Null()); var u = Resolve(_e._ctx?.BaseUri, url); if (u != null) _e.HistoryReplace(u); } catch { } return JsVal.Null(); }) };
                    return JsVal.Null();
                }
                if (obj.Obj is HostWindow)
                {
                    if (name == "open") return new JsVal { Obj = new HostFunc(args => { try { string url = ToStr(args.Count > 0 ? args[0] : JsVal.Null()); _e.Navigate(url); } catch { } return JsVal.Null(); }) };
                    if (name == "innerWidth") { try { double w = 0; try { w = Windows.UI.Xaml.Window.Current.Bounds.Width; } catch { } return JsVal.FromNum(w); } catch { return JsVal.FromNum(0); } }
                    if (name == "innerHeight") { try { double h = 0; try { h = Windows.UI.Xaml.Window.Current.Bounds.Height; } catch { } return JsVal.FromNum(h); } catch { return JsVal.FromNum(0); } }
                    if (name == "navigator") return new JsVal { Obj = new HostNavigator(_e) };
                    if (name == "performance") return new JsVal { Obj = new HostPerformance(_e) };
                    if (name == "matchMedia")
                        return new JsVal { Obj = new HostFunc(args =>
                        {
                            try
                            {
                                string q = ToStr(args.Count > 0 ? args[0] : JsVal.Null());
                                bool matches = false;
                                double w = 0; double h = 0; try { var b = Windows.UI.Xaml.Window.Current.Bounds; w = b.Width; h = b.Height; } catch { }
                                if (!string.IsNullOrEmpty(q))
                                {
                                    var s = q.ToLowerInvariant();
                                    if (s.Contains("prefers-color-scheme")) { matches = s.Contains("light"); }
                                    var mw = System.Text.RegularExpressions.Regex.Match(s, @"min-width\s*:\s*(\d+)px");
                                    if (mw.Success) { double v; if (double.TryParse(mw.Groups[1].Value, out v)) matches = matches || (w >= v); }
                                    var xw = System.Text.RegularExpressions.Regex.Match(s, @"max-width\s*:\s*(\d+)px");
                                    if (xw.Success) { double v; if (double.TryParse(xw.Groups[1].Value, out v)) matches = matches || (w <= v); }
                                }
                                var m = new Dictionary<string, JsVal>(StringComparer.Ordinal) { { "matches", JsVal.FromBool(matches) } };
                                return new JsVal { Obj = m };
                            }
                            catch { return new JsVal { Obj = new Dictionary<string, JsVal>(StringComparer.Ordinal) { { "matches", JsVal.FromBool(false) } } }; }
                        }) };
                    if (name == "fetch")
                    {
                        return new JsVal { Obj = new HostFunc(args =>
                        {
                            try
                            {
                                var url = ToStr(args.Count > 0 ? args[0] : JsVal.Null());
                                Uri abs = null; try { abs = Resolve(_e._ctx?.BaseUri, url); } catch { }
                                // options: { method, headers:{}, body }
                                string method = null; string body = null; Dictionary<string,string> headers = null;
                                if (args.Count > 1)
                                {
                                    var opts = args[1].Obj as Dictionary<string, JsVal>;
                                    if (opts != null)
                                    {
                                        JsVal mv; if (opts.TryGetValue("method", out mv)) method = ToStr(mv);
                                        JsVal bv; if (opts.TryGetValue("body", out bv)) body = ToStr(bv);
                                        JsVal hv; if (opts.TryGetValue("headers", out hv))
                                        {
                                            var hmap = hv.Obj as Dictionary<string, JsVal>;
                                            if (hmap != null)
                                            {
                                                headers = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                                                foreach (var kv in hmap) headers[kv.Key] = ToStr(kv.Value);
                                            }
                                        }
                                    }
                                }
                                System.Threading.Tasks.Task<FetchResult> task = _e.FetchDetailedAsync(abs ?? new Uri(url), _e._ctx?.BaseUri, method, headers, body);
                                return new JsVal { Obj = new HostFetchResp { E = _e, Task = task } };
                            }
                            catch { return JsVal.Null(); }
                        }) };
                    }
                    if (name == "location") return new JsVal { Obj = new HostLocation(_e) };
                    return JsVal.Null();
                }
                if (obj.Obj is HostNavigator)
                {
                    if (name == "clipboard")
                    {
                        return new JsVal { Obj = new HostClipboard(_e) };
                    }
                    if (name == "userAgent")
                    {
                        try
                        {
                            // Reuse the desktop-ish UA used for network requests
                            var ua = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120 Safari/537.36";
                            return JsVal.FromStr(ua);
                        }
                        catch { return JsVal.FromStr("Mozilla/5.0"); }
                    }
                    if (name == "platform") { return JsVal.FromStr("Win32"); }
                    if (name == "language") { try { var l = Windows.Globalization.ApplicationLanguages.Languages; return JsVal.FromStr((l != null && l.Count > 0) ? l[0] : "en-US"); } catch { return JsVal.FromStr("en-US"); } }
                    if (name == "languages")
                    {
                        try
                        {
                            var list = new List<JsVal>(); var langs = Windows.Globalization.ApplicationLanguages.Languages; if (langs != null) { foreach (var s in langs) list.Add(JsVal.FromStr(s)); }
                            return new JsVal { Obj = list };
                        }
                        catch { return new JsVal { Obj = new List<JsVal>() }; }
                    }
                    if (name == "onLine") { return JsVal.FromBool(true); }
                    if (name == "hardwareConcurrency") { return JsVal.FromNum(1); }
                    return JsVal.Null();
                }
                if (obj.Obj is HostClassList)
                {
                    var cl = (HostClassList)obj.Obj;
                    if (name == "add") return new JsVal { Obj = new HostFunc(args => { try { var cls = ToStr(args.Count > 0 ? args[0] : JsVal.Null()); if (cl.Node != null) { var cur = cl.Node.GetAttribute("class") ?? ""; var set = new HashSet<string>(cur.Split(new[]{' '},StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal); set.Add(cls); cl.Node.SetAttribute("class", string.Join(" ", set.ToArray())); } } catch { } return JsVal.Null(); }) };
                    if (name == "remove") return new JsVal { Obj = new HostFunc(args => { try { var cls = ToStr(args.Count > 0 ? args[0] : JsVal.Null()); if (cl.Node != null) { var cur = cl.Node.GetAttribute("class") ?? ""; var set = new HashSet<string>(cur.Split(new[]{' '},StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal); set.Remove(cls); cl.Node.SetAttribute("class", string.Join(" ", set.ToArray())); } } catch { } return JsVal.Null(); }) };
                    if (name == "toggle") return new JsVal { Obj = new HostFunc(args => { try { var cls = ToStr(args.Count > 0 ? args[0] : JsVal.Null()); if (cl.Node != null) { var cur = cl.Node.GetAttribute("class") ?? ""; var set = new HashSet<string>(cur.Split(new[]{' '},StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal); if (!set.Add(cls)) set.Remove(cls); cl.Node.SetAttribute("class", string.Join(" ", set.ToArray())); } } catch { } return JsVal.Null(); }) };
                    if (name == "contains") return new JsVal { Obj = new HostFunc(args => { try { var cls = ToStr(args.Count > 0 ? args[0] : JsVal.Null()); if (cl.Node != null) { var cur = cl.Node.GetAttribute("class") ?? ""; var set = new HashSet<string>(cur.Split(new[]{' '},StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal); return JsVal.FromBool(set.Contains(cls)); } } catch { } return JsVal.FromBool(false); }) };
                    return JsVal.Null();
                }
                if (obj.Obj is HostLocalStorage)
                {
                    var h = (HostLocalStorage)obj.Obj;
                    if (name == "getItem") return new JsVal { Obj = new HostFunc(args => { try { string k = ToStr(args.Count > 0 ? args[0] : JsVal.Null()); var bag = h.Session ? _e.GetSessionStorageFor(_e._ctx?.BaseUri) : _e.GetLocalStorageFor(_e._ctx?.BaseUri); string v=null; lock(_e._storageLock) bag.TryGetValue(k, out v); return JsVal.FromStr(v??""); } catch { return JsVal.Null(); } }) };
                    if (name == "setItem") return new JsVal { Obj = new HostFunc(args => { try { string k = ToStr(args.Count > 0 ? args[0] : JsVal.Null()); string v = ToStr(args.Count > 1 ? args[1] : JsVal.Null()); var bag = h.Session ? _e.GetSessionStorageFor(_e._ctx?.BaseUri) : _e.GetLocalStorageFor(_e._ctx?.BaseUri); lock(_e._storageLock) bag[k]=v??""; if(!h.Session) _e.PersistLocalStorage(); } catch { } return JsVal.Null(); }) };
                    if (name == "removeItem") return new JsVal { Obj = new HostFunc(args => { try { string k = ToStr(args.Count > 0 ? args[0] : JsVal.Null()); var bag = h.Session ? _e.GetSessionStorageFor(_e._ctx?.BaseUri) : _e.GetLocalStorageFor(_e._ctx?.BaseUri); lock(_e._storageLock) bag.Remove(k); if(!h.Session) _e.PersistLocalStorage(); } catch { } return JsVal.Null(); }) };
                    if (name == "clear") return new JsVal { Obj = new HostFunc(args => { try { var bag = h.Session ? _e.GetSessionStorageFor(_e._ctx?.BaseUri) : _e.GetLocalStorageFor(_e._ctx?.BaseUri); lock(_e._storageLock) bag.Clear(); if(!h.Session) _e.PersistLocalStorage(); } catch { } return JsVal.Null(); }) };
                    return JsVal.Null();
                }
                if (obj.Obj is HostPerformance)
                {
                    if (name == "now")
                    {
                        return new JsVal { Obj = new HostFunc(args => { try { var sw = System.Diagnostics.Stopwatch.GetTimestamp(); var freq = (double)System.Diagnostics.Stopwatch.Frequency; var ms = (sw * 1000.0) / freq; return JsVal.FromNum(ms); } catch { return JsVal.FromNum(0); } }) };
                    }
                    return JsVal.Null();
                }
                if (obj.Obj is HostObjectType)
                {
                    if (name == "defineProperty")
                    {
                        // value-only defineProperty: Object.defineProperty(obj, key, { value: v })
                        return new JsVal { Obj = new HostFunc(args =>
                        {
                            try
                            {
                                var target = args.Count > 0 ? args[0] : null;
                                var key = ToStr(args.Count > 1 ? args[1] : JsVal.Null());
                                var desc = args.Count > 2 ? args[2] : null;
                                if (target == null || string.IsNullOrEmpty(key) || desc == null) return JsVal.Null();
                                JsVal vprop = JsVal.Null();
                                var dmap = desc.Obj as Dictionary<string, JsVal>;
                                if (dmap != null)
                                {
                                    JsVal tmp; if (dmap.TryGetValue("value", out tmp)) vprop = tmp;
                                }
                                // plain object
                                var maps = target.Obj as Dictionary<string, JsVal>;
                                if (maps != null) { maps[key] = vprop; return JsVal.Null(); }
                                // function object: attach via hidden map
                                var fdef = target.Obj as JsFuncDef;
                                if (fdef != null)
                                {
                                    // emulate a simple property bag via a parallel map in globals
                                    Dictionary<string, JsVal> bag;
                                    var gkey = "__fn_" + fdef.GetHashCode().ToString();
                                    JsVal ex;
                                    if (!_globals.TryGetValue(gkey, out ex) || (bag = ex.Obj as Dictionary<string, JsVal>) == null)
                                    { bag = new Dictionary<string, JsVal>(StringComparer.Ordinal); _globals[gkey] = new JsVal { Obj = bag }; }
                                    bag[key] = vprop; return JsVal.Null();
                                }
                            }
                            catch { }
                            return JsVal.Null();
                        }) };
                    }
                    return JsVal.Null();
                }
                if (obj.Obj is HostFetchResp)
                {
                    var resp = (HostFetchResp)obj.Obj;
                    if (name == "then")
                    {
                        return new JsVal { Obj = new HostFunc(args =>
                        {
                            var fn = args.Count > 0 ? args[0].Obj as JsFuncDef : null;
                            if (fn != null && resp.Task != null)
                            {
                                resp.Task.ContinueWith(t =>
                                {
                                    try
                                    {
                                        var fr = t.Result ?? new FetchResult();
                                        // Build Response-like object
                                        var ro = new Dictionary<string, JsVal>(StringComparer.Ordinal);
                                        ro["status"] = JsVal.FromNum(fr.Status);
                                        ro["statusText"] = JsVal.FromStr(fr.StatusText ?? "");
                                        ro["ok"] = JsVal.FromBool(fr.Ok);
                                        // headers object
                                        var hdrs = new Dictionary<string, JsVal>(StringComparer.OrdinalIgnoreCase);
                                        if (fr.Headers != null) { foreach (var kv in fr.Headers) hdrs[kv.Key] = JsVal.FromStr(kv.Value ?? ""); }
                                        ro["headers"] = new JsVal { Obj = hdrs };
                                        // text(fn?) and json(fn?) — call callback immediately when provided
                                        ro["text"] = new JsVal { Obj = new HostFunc(a => { var f = a.Count > 0 ? a[0].Obj as JsFuncDef : null; if (f != null) { var r2 = new JsMiniRunner(_e); r2.InvokeFunction(f, new List<JsVal> { JsVal.FromStr(fr.Body ?? "") }); } return JsVal.FromStr(fr.Body ?? ""); }) };
                                        ro["json"] = new JsVal { Obj = new HostFunc(a => { var f = a.Count > 0 ? a[0].Obj as JsFuncDef : null; JsVal arg; try { var j = Windows.Data.Json.JsonValue.Parse(fr.Body ?? ""); arg = FromJson(j); } catch { arg = JsVal.Null(); } if (f != null) { var r2 = new JsMiniRunner(_e); r2.InvokeFunction(f, new List<JsVal> { arg }); } return arg; }) };
                                        var runner = new JsMiniRunner(_e);
                                        runner.InvokeFunction(fn, new List<JsVal> { new JsVal { Obj = ro } });
                                    }
                                    catch { }
                                });
                            }
                            return JsVal.Null();
                        }) };
                    }
                    if (name == "text")
                    {
                        return new JsVal { Obj = new HostFunc(args =>
                        {
                            var fn = args.Count > 0 ? args[0].Obj as JsFuncDef : null;
                            if (fn != null && resp.Task != null)
                            {
                                resp.Task.ContinueWith(t =>
                                {
                                    try
                                    {
                                        var text = (t.Result != null ? t.Result.Body : "") ?? "";
                                        var runner = new JsMiniRunner(_e);
                                        runner.InvokeFunction(fn, new List<JsVal> { JsVal.FromStr(text) });
                                    }
                                    catch { }
                                });
                            }
                            return JsVal.Null();
                        }) };
                    }
                    if (name == "json")
                    {
                        return new JsVal { Obj = new HostFunc(args =>
                        {
                            var fn = args.Count > 0 ? args[0].Obj as JsFuncDef : null;
                            if (fn != null && resp.Task != null)
                            {
                                resp.Task.ContinueWith(t =>
                                {
                                    try
                                    {
                                        var s = (t.Result != null ? t.Result.Body : "") ?? ""; Windows.Data.Json.IJsonValue jv = null; try { jv = Windows.Data.Json.JsonValue.Parse(s); } catch { }
                                        var arg = jv != null ? FromJson(jv) : JsVal.Null();
                                        var runner = new JsMiniRunner(_e);
                                        runner.InvokeFunction(fn, new List<JsVal> { arg });
                                    }
                                    catch { }
                                });
                            }
                            return JsVal.Null();
                        }) };
                    }
                    return JsVal.Null();
                }
                if (obj.Obj is HostLocation)
                {
                    if (name == "href") { var u = _e._ctx != null && _e._ctx.BaseUri != null ? _e._ctx.BaseUri.AbsoluteUri : ""; return JsVal.FromStr(u); }
                    if (name == "reload") return new JsVal { Obj = new HostFunc(args => { try { var b = _e._ctx != null ? _e._ctx.BaseUri : null; if (b != null) _e._host.Navigate(b); else _e.RequestRepaint(); } catch { } return JsVal.Null(); }) };
                    return JsVal.Null();
                }
                if (obj.Obj is HostJSON)
                {
                    if (name == "parse") return new JsVal { Obj = new HostFunc(args => { try { var s = ToStr(args.Count > 0 ? args[0] : JsVal.Null()); var v = Windows.Data.Json.JsonValue.Parse(s); return FromJson(v); } catch { return JsVal.Null(); } }) };
                    if (name == "stringify") return new JsVal { Obj = new HostFunc(args => { try { return JsVal.FromStr(ToJson(args.Count > 0 ? args[0] : JsVal.Null())); } catch { return JsVal.FromStr("null"); } }) };
                    return JsVal.Null();
                }
                if (obj.Obj is HostPromiseType)
                {
                    if (name == "resolve")
                    {
                        return new JsVal { Obj = new HostFunc(args => { var p = new HostPromise { E = _e, State = 1, Value = args.Count > 0 ? args[0] : JsVal.Null() }; return new JsVal { Obj = p }; }) };
                    }
                    if (name == "reject")
                    {
                        return new JsVal { Obj = new HostFunc(args => { var p = new HostPromise { E = _e, State = -1, Value = args.Count > 0 ? args[0] : JsVal.Null() }; return new JsVal { Obj = p }; }) };
                    }
                    return JsVal.Null();
                }
                if (obj.Obj is HostPromise)
                {
                    var hp = (HostPromise)obj.Obj;
                    if (name == "then")
                        return new JsVal { Obj = new HostFunc(args =>
                        {
                            var onFulfilled = args.Count > 0 ? args[0].Obj as JsFuncDef : null;
                            var onRejected = args.Count > 1 ? args[1].Obj as JsFuncDef : null;
                            var next = new HostPromise { E = _e, State = 0, Value = JsVal.Null() };
                            if (onFulfilled != null) hp.Handlers.Add(new PromiseHandler { IsFulfill = true, Fn = onFulfilled, Next = next });
                            else hp.Handlers.Add(new PromiseHandler { IsFulfill = true, Fn = null, Next = next });
                            if (onRejected != null) hp.Handlers.Add(new PromiseHandler { IsFulfill = false, Fn = onRejected, Next = next });

                            // If already settled, schedule processing immediately
                            if (hp.State != 0)
                            {
                                _e.EnqueueMicrotask(() => { try { ProcessPromiseHandlers(hp); } catch { } });
                            }
                            return new JsVal { Obj = next };
                        }) };
                    if (name == "catch")
                        return new JsVal { Obj = new HostFunc(args =>
                        {
                            var onRejected = args.Count > 0 ? args[0].Obj as JsFuncDef : null;
                            var next = new HostPromise { E = _e, State = 0, Value = JsVal.Null() };
                            if (onRejected != null) hp.Handlers.Add(new PromiseHandler { IsFulfill = false, Fn = onRejected, Next = next });
                            if (hp.State != 0) { _e.EnqueueMicrotask(() => { try { ProcessPromiseHandlers(hp); } catch { } }); }
                            return new JsVal { Obj = next };
                        }) };
                    if (name == "finally")
                        return new JsVal { Obj = new HostFunc(args =>
                        {
                            var onFinally = args.Count > 0 ? args[0].Obj as JsFuncDef : null;
                            var next = new HostPromise { E = _e, State = 0, Value = JsVal.Null() };
                            // Wrap finally to pass through the value unchanged
                            JsFuncDef passthrough = null;
                            if (onFinally != null)
                            {
                                passthrough = new JsFuncDef { Body = null };
                                passthrough.Params.Add("v");
                                // When called, run onFinally(); then resolve with original v
                                _e.EnqueueMicrotask(() => { }); // ensure globals exist
                            }
                            hp.Handlers.Add(new PromiseHandler { IsFulfill = true, Fn = onFinally, Next = next });
                            hp.Handlers.Add(new PromiseHandler { IsFulfill = false, Fn = onFinally, Next = next });
                            if (hp.State != 0) { _e.EnqueueMicrotask(() => { try { ProcessPromiseHandlers(hp); } catch { } }); }
                            return new JsVal { Obj = next };
                        }) };
                    return JsVal.Null();
                }
                return JsVal.Null();
            }

            private JsVal GetIndex(JsVal obj, JsVal key)
            { var map = obj.Obj as Dictionary<string, JsVal>; if (map != null) { JsVal v; return map.TryGetValue(ToStr(key), out v) ? v : JsVal.Null(); } var arr = obj.Obj as List<JsVal>; if (arr != null) { int i = (int)ToNum(key); if (i >= 0 && i < arr.Count) return arr[i]; return JsVal.Null(); } return JsVal.Null(); }

            private JsVal Invoke(JsVal callee, List<JsVal> args)
            { var host = callee.Obj as HostFunc; if (host != null) { try { return host.F(args ?? new List<JsVal>()); } catch { return JsVal.Null(); } } var def = callee.Obj as JsFuncDef; if (def != null) { return InvokeFunction(def, args ?? new List<JsVal>()); } return JsVal.Null(); }

            private JsVal InvokeFunction(JsFuncDef def, List<JsVal> args)
            {
                var initial = new Dictionary<string, JsVal>(_globals, StringComparer.Ordinal);
                for (int i = 0; i < def.Params.Count; i++) { var v = (i < args.Count) ? args[i] : JsVal.Null(); initial[def.Params[i]] = v; }
                var child = new JsMiniRunner(_e); child._globals.Clear(); foreach (var kv in initial) child._globals[kv.Key] = kv.Value;
                try
                {
                    // Arrow function with expression body => implicit return
                    if (!string.IsNullOrWhiteSpace(def.Expr))
                    {
                        child._src = def.Expr ?? ""; child._pos = 0; child._len = child._src.Length; child.SkipWs();
                        var result = child.ParseExpression();
                        return result ?? JsVal.Null();
                    }
                }
                catch { }
                try
                {
                    child._src = def.Body ?? ""; child._pos = 0; child._len = child._src.Length; child.SkipWs();
                    while (!child.Eof()) { child.ParseStatement(); child.SkipWs(); }
                }
                catch (ReturnEx rex) { return rex.Value ?? JsVal.Null(); }
                catch { }
                return JsVal.Null();
            }
            private static string TypeOf(JsVal v) {
                if (v == null) return "undefined";
                if (v.Obj is HostFunc || v.Obj is JsFuncDef) return "function";
                if (v.Str != null) return "string";
                if (v.Num.HasValue) return "number";
                if (v.Bool.HasValue) return "boolean";
                if (v.Obj != null) return "object";
                // Null/unknown => report undefined for broader compat (undeclared checks)
                return "undefined";
            }

            private static bool InstanceOf(JsVal v, JsVal ctor)
            {
                if (v == null || ctor == null) return false;
                var c = ctor.Obj;
                if (c is HostPromiseType) return v.Obj is HostPromise;
                if (c is HostMapType) return v.Obj is HostMap;
                if (c is HostSetType) return v.Obj is HostSet;
                if (c is HostObjectType) return v.Obj != null;
                return false;
            }

            private static double ToNum(JsVal v) { if (v == null) return 0; if (v.Num.HasValue) return v.Num.Value; double d = 0; if (v.Str != null) { double.TryParse(v.Str, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out d); return d; } if (v.Bool.HasValue) return v.Bool.Value ? 1 : 0; return 0; }
            private static string ToStr(JsVal v) { if (v == null) return ""; if (v.Str != null) return v.Str; if (v.Num.HasValue) return v.Num.Value.ToString(System.Globalization.CultureInfo.InvariantCulture); if (v.Bool.HasValue) return v.Bool.Value ? "true" : "false"; return ""; }

            private static JsVal FromJson(Windows.Data.Json.IJsonValue jv)
            {
                if (jv == null) return JsVal.Null();
                switch (jv.ValueType)
                {
                    case Windows.Data.Json.JsonValueType.String:
                        try { return JsVal.FromStr(jv.GetString()); } catch { return JsVal.FromStr(""); }
                    case Windows.Data.Json.JsonValueType.Boolean:
                        try { return JsVal.FromBool(jv.GetBoolean()); } catch { return JsVal.FromBool(false); }
                    case Windows.Data.Json.JsonValueType.Array:
                        try { var a = jv.GetArray(); var list = new List<JsVal>(); foreach (var it in a) list.Add(FromJson(it)); return new JsVal { Obj = list }; } catch { return new JsVal { Obj = new List<JsVal>() }; }
                    case Windows.Data.Json.JsonValueType.Object:
                        try { var o = jv.GetObject(); var dict = new Dictionary<string, JsVal>(StringComparer.Ordinal); foreach (var kv in o) dict[kv.Key] = FromJson(kv.Value); return new JsVal { Obj = dict }; } catch { return new JsVal { Obj = new Dictionary<string, JsVal>() }; }
                    default: return JsVal.Null();
                }
            }

            private static string ToJson(JsVal v)
            {
                if (v == null) return "null";
                if (v.Str != null) return "\"" + (v.Str ?? "").Replace("\"", "\\\"") + "\"";
                if (v.Num.HasValue) return v.Num.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (v.Bool.HasValue) return v.Bool.Value ? "true" : "false";
                var map = v.Obj as Dictionary<string, JsVal>; if (map != null) { var sb = new StringBuilder(); sb.Append("{"); bool first = true; foreach (var kv in map) { if (!first) sb.Append(","); first = false; sb.Append("\"").Append(kv.Key.Replace("\"", "\\\"")).Append("\":").Append(ToJson(kv.Value)); } sb.Append("}"); return sb.ToString(); }
                var arr = v.Obj as List<JsVal>; if (arr != null) { var sb = new StringBuilder(); sb.Append("["); for (int i = 0; i < arr.Count; i++) { if (i > 0) sb.Append(","); sb.Append(ToJson(arr[i])); } sb.Append("]"); return sb.ToString(); }
                return "null";
            }

            // Process promise handlers for a settled promise
            private void ProcessPromiseHandlers(HostPromise p)
            {
                if (p == null || p.State == 0) return;
                var handlers = p.Handlers != null ? p.Handlers.ToArray() : new PromiseHandler[0];
                for (int i = 0; i < handlers.Length; i++)
                {
                    var h = handlers[i]; if (h == null) continue;
                    bool match = (p.State == 1 && h.IsFulfill) || (p.State == -1 && !h.IsFulfill);
                    if (!match) continue;
                    try
                    {
                        if (h.Fn != null)
                        {
                            var r = new JsMiniRunner(_e);
                            var ret = r.InvokeFunction(h.Fn, new List<JsVal> { p.Value });
                            var rp = ret != null ? ret.Obj as HostPromise : null;
                            if (rp != null)
                            {
                                // adopt
                                if (rp.State == 0)
                                {
                                    rp.Handlers.Add(new PromiseHandler { IsFulfill = true, Fn = null, Next = h.Next });
                                    rp.Handlers.Add(new PromiseHandler { IsFulfill = false, Fn = null, Next = h.Next });
                                }
                                else
                                {
                                    if (h.Next != null) { h.Next.State = rp.State; h.Next.Value = rp.Value; _e.EnqueueMicrotask(() => { try { ProcessPromiseHandlers(h.Next); } catch { } }); }
                                }
                            }
                            else
                            {
                                if (h.Next != null) { h.Next.State = 1; h.Next.Value = ret ?? JsVal.Null(); _e.EnqueueMicrotask(() => { try { ProcessPromiseHandlers(h.Next); } catch { } }); }
                            }
                        }
                        else
                        {
                            // no handler => propagate as-is
                            if (h.Next != null) { h.Next.State = p.State; h.Next.Value = p.Value; _e.EnqueueMicrotask(() => { try { ProcessPromiseHandlers(h.Next); } catch { } }); }
                        }
                    }
                    catch { }
                }
            }
        }

        private void TryUpdateClassList(string id, string op, string cls)
        {
            try
            {
                if (_domRoot == null || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(cls)) return;
                var doc = new JsDocument(this, _domRoot);
                var el = doc.getElementById(id) as JsDomElement; if (el == null) return;
                var cur = el.getAttribute("class") ?? string.Empty;
                var set = new HashSet<string>(cur.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
                bool changed = false;
                if (op == "add") { if (!set.Contains(cls)) { set.Add(cls); changed = true; } }
                else if (op == "remove") { if (set.Remove(cls)) changed = true; }
                else if (op == "toggle") { if (!set.Remove(cls)) { set.Add(cls); } changed = true; }
                if (changed) el.setAttribute("class", string.Join(" ", set.ToArray()));
            }
            catch { }
        }

        private static Uri Resolve(Uri baseUri, string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            Uri abs;
            if (Uri.TryCreate(url, UriKind.Absolute, out abs)) return abs;
            if (baseUri != null && Uri.TryCreate(baseUri, url, out abs)) return abs;
            return null;
        }

        // --------------------------- Document / Element bridge (minimal) ---------------------------
        private sealed class JsDocument
        {
            private readonly JavaScriptEngine _e;
            private LiteElement _root;
            public JsDocument(JavaScriptEngine e, LiteElement root) { _e = e; _root = root; }

            public object getElementById(string id)
            {
                if (string.IsNullOrEmpty(id) || _root == null) return null;
                foreach (var n in _root.Descendants())
                {
                    if (n.Attr != null)
                    {
                        string v; if (n.Attr.TryGetValue("id", out v) && string.Equals(v, id, StringComparison.Ordinal)) return new JsDomElement(_e, n);
                    }
                }
                return null;
            }

            public object[] getElementsByTagName(string tag)
            {
                if (string.IsNullOrEmpty(tag) || _root == null) return new object[0];
                var list = new List<object>();
                foreach (var n in _root.Descendants())
                    if (!n.IsText && string.Equals(n.Tag, tag, StringComparison.OrdinalIgnoreCase))
                        list.Add(new JsDomElement(_e, n));
                return list.ToArray();
            }

            // supports only: "#id", ".class", "tag"
            public object querySelector(string sel)
            {
                var all = querySelectorAll(sel);
                return all != null && all.Length > 0 ? all[0] : null;
            }

            public object[] querySelectorAll(string sel)
            {
                if (string.IsNullOrWhiteSpace(sel) || _root == null) return new object[0];
                sel = sel.Trim();
                var list = new List<object>();
                if (sel.StartsWith("#"))
                {
                    var id = sel.Substring(1);
                    var e1 = getElementById(id);
                    return e1 == null ? new object[0] : new[] { e1 };
                }
                else if (sel.StartsWith("."))
                {
                    var cls = sel.Substring(1);
                    foreach (var n in _root.Descendants())
                    {
                        string v;
                        if (n.Attr != null && n.Attr.TryGetValue("class", out v) && !string.IsNullOrWhiteSpace(v))
                        {
                            var parts = v.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                            for (int i = 0; i < parts.Length; i++)
                                if (string.Equals(parts[i], cls, StringComparison.Ordinal)) { list.Add(new JsDomElement(_e, n)); break; }
                        }
                    }
                }
                else
                {
                    // support descendant selectors like "div span" and attribute selectors like "tag[attr=value]"
                    if (sel.Contains(" "))
                    {
                        var parts = sel.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        var current = new List<LiteElement> { _root };
                        foreach (var p in parts)
                        {
                            var next = new List<LiteElement>();
                            foreach (var c in current)
                                foreach (var d in c.Descendants())
                                    if (MatchesSimpleSelector(d, p)) next.Add(d);
                            current = next;
                        }
                        foreach (var it in current) list.Add(new JsDomElement(_e, it));
                    }
                    else
                    {
                        // single-part tag or attribute selector
                        foreach (var n in _root.Descendants()) if (MatchesSimpleSelector(n, sel)) list.Add(new JsDomElement(_e, n));
                    }
                }
                return list.ToArray();
            }

            internal static bool MatchesSimpleSelector(LiteElement n, string sel)
            {
                if (string.IsNullOrWhiteSpace(sel)) return false;

                // Adjacent sibling selector a + b or general sibling a ~ b
                if (sel.Contains("+") || sel.Contains("~"))
                {
                    // handle e.g. "div + p" or "li ~ li"
                    var parts = sel.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 3 && (parts[1] == "+" || parts[1] == "~"))
                    {
                        var a = parts[0];
                        var op = parts[1];
                        var b = parts[2];
                        // This function is called per candidate element 'n' � check if n matches 'b' and has preceding sibling matching 'a'
                        if (!MatchesSimpleSelector(n, b)) return false;
                        var parent = FindParent(n);
                        if (parent == null) return false;
                        var siblings = parent.Children;
                        int idx = siblings.IndexOf(n);
                        if (idx <= 0) return false;
                        if (op == "+")
                        {
                            var prev = siblings[idx - 1];
                            return MatchesSimpleSelector(prev, a);
                        }
                        else
                        {
                            for (int i = 0; i < idx; i++) if (MatchesSimpleSelector(siblings[i], a)) return true;
                            return false;
                        }
                    }
                }

                // attribute selectors and tag
                // supported forms:
                // tag, tag[attr], tag[attr='val'], tag[attr^='val'], tag[attr$='val'], tag[attr*='val'], tag[attr~='val'], tag[attr|='val']
                var m = System.Text.RegularExpressions.Regex.Match(sel,
                    @"^(?:(?<tag>[a-zA-Z0-9_-]+))?(?:\[(?<attr>[a-zA-Z0-9_-]+)(?:(?<op>\^=|\$=|\*=|~=|\|=|=)(?:'(?<val1>[^']*)'|""(?<val2>[^""]*)""))?\])?$");
                if (m.Success)
                {
                    var tag = m.Groups["tag"].Value;
                    var attr = m.Groups["attr"].Value;
                    var op = m.Groups["op"].Value;
                    var val = m.Groups["val1"].Success ? m.Groups["val1"].Value : (m.Groups["val2"].Success ? m.Groups["val2"].Value : null);
                    if (!string.IsNullOrEmpty(tag) && !string.Equals(n.Tag, tag, StringComparison.OrdinalIgnoreCase)) return false;
                    if (string.IsNullOrEmpty(attr)) return true;
                    if (n.Attr == null) return false;
                    string av; if (!n.Attr.TryGetValue(attr, out av)) return false;
                    if (string.IsNullOrEmpty(op))
                    {
                        // presence or exact match if value provided
                        if (val == null) return !string.IsNullOrEmpty(av);
                        return string.Equals(av, val, StringComparison.Ordinal);
                    }
                    switch (op)
                    {
                        case "^=": return av != null && av.StartsWith(val, StringComparison.Ordinal);
                        case "$=": return av != null && av.EndsWith(val, StringComparison.Ordinal);
                        case "*=": return av != null && av.IndexOf(val, StringComparison.Ordinal) >= 0;
                        case "~=":
                            {
                                var parts = (av ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                                foreach (var p in parts) if (string.Equals(p, val, StringComparison.Ordinal)) return true;
                                return false;
                            }
                        case "|=":
                            return av != null && (string.Equals(av, val, StringComparison.Ordinal) || (av.StartsWith(val + "-", StringComparison.Ordinal)));
                        case "=":
                            return string.Equals(av, val, StringComparison.Ordinal);
                        default:
                            return false;
                    }
                }

                // fallback: tag name only
                return string.Equals(n.Tag, sel, StringComparison.OrdinalIgnoreCase);
            }

            private static LiteElement FindParent(LiteElement n)
            {
                if (n == null) return null;
                return n.Parent;
            }

            // Public helper used by tests to run selector queries against a LiteElement root
            public static class QueryHelper
            {
                public static LiteElement[] QuerySelectorAll(LiteElement root, string sel)
                {
                    if (root == null || string.IsNullOrWhiteSpace(sel)) return new LiteElement[0];
                    sel = sel.Trim();
                    var list = new List<LiteElement>();
                    if (sel.StartsWith("#"))
                    {
                        var id = sel.Substring(1);
                        var e = root.FindById(id);
                        return e == null ? new LiteElement[0] : new[] { e };
                    }
                    else if (sel.StartsWith("."))
                    {
                        var cls = sel.Substring(1);
                        foreach (var n in root.Descendants()) if (n.Classes.Contains(cls, StringComparer.OrdinalIgnoreCase)) list.Add(n);
                        return list.ToArray();
                    }

                    if (sel.Contains(" "))
                    {
                        var parts = sel.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        var current = new List<LiteElement> { root };
                        foreach (var p in parts)
                        {
                            var next = new List<LiteElement>();
                            foreach (var c in current)
                                foreach (var d in c.Descendants())
                                    if (MatchesSimpleSelector(d, p)) next.Add(d);
                            current = next;
                        }
                        return current.ToArray();
                    }

                    foreach (var n in root.Descendants()) if (MatchesSimpleSelector(n, sel)) list.Add(n);
                    return list.ToArray();
                }
            }

            // inside class JsDocument
            public JsDomElement createElement(string tag)
            {
                if (string.IsNullOrWhiteSpace(tag)) return null;

                // Just create the element. Do NOT assign to el.Attr (setter is non-public).
                var el = new LiteElement(tag.ToLowerInvariant());
                return new JsDomElement(_e, el);
            }

            public JsDomText createTextNode(string text)
            {
                var t = new LiteElement("#text");
                t.Text = text ?? "";
                return new JsDomText(_e, t);
            }

            public JsDomElement body
            {
                get
                {
                    foreach (var n in _root.Children) if (n.Tag == "body") return new JsDomElement(_e, n);
                    // fallback to root
                    return new JsDomElement(_e, _root);
                }
            }

            // naive append to <body> (or root)
            public void appendChild(object child)
            {
                var j = child as JsDomNodeBase;
                if (j == null) return;
                var host = body;
                host._node.Children.Add(j._node);
                // record mutation
                try
                {
                    string __tmpId = null;
                    var name = j._node.Tag == "#text" ? (j._node.Text ?? "") : (j._node.Attr != null && j._node.Attr.TryGetValue("id", out __tmpId) ? "#" + __tmpId : j._node.Tag);
                    lock (_e._mutationLock)
                    {
                        _e._pendingMutations.Add(new MutationRecord { Type = "childList", Added = new List<string> { name }, Removed = new List<string>() });
                    }
                }
                catch { }
                _e.RequestRepaint();
            }

            public void removeChild(object child)
            {
                var j = child as JsDomNodeBase;
                if (j == null) return;
                var host = body;
                try
                {
                    if (host != null && host._node != null)
                    {
                        host._node.Children.Remove(j._node);
                        lock (_e._mutationLock)
                        {
                            string __tmpId3 = null;
                            var name = j._node.Tag == "#text" ? (j._node.Text ?? "") : (j._node.Attr != null && j._node.Attr.TryGetValue("id", out __tmpId3) ? "#" + __tmpId3 : j._node.Tag);
                            _e._pendingMutations.Add(new MutationRecord { Type = "childList", Added = new List<string>(), Removed = new List<string> { name } });
                        }
                        _e.RequestRepaint();
                    }
                }
                catch { }
            }
        }

        private abstract class JsDomNodeBase
        {
            protected readonly JavaScriptEngine _e;
            internal readonly LiteElement _node;
            protected JsDomNodeBase(JavaScriptEngine e, LiteElement n) { _e = e; _node = n; }
        }

        private sealed class JsDomText : JsDomNodeBase
        {
            public JsDomText(JavaScriptEngine e, LiteElement n) : base(e, n) { }
            public string nodeType => "text";
            public string data { get { return _node.Text ?? ""; } set { _node.Text = value ?? ""; } }
        }

        private sealed class JsDomElement : JsDomNodeBase
        {
            public JsDomElement(JavaScriptEngine e, LiteElement n) : base(e, n) { }
            public string tagName => (_node.Tag ?? "").ToUpperInvariant();

            // inside class JsDomElement
            public string id
            {
                get
                {
                    if (_node.Attr == null) return null;
                    string v;
                    return _node.Attr.TryGetValue("id", out v) ? v : null;
                }
                set
                {
                    // Attr's setter is inaccessible; only mutate the existing dictionary.
                    if (_node.Attr != null)
                        _node.Attr["id"] = value ?? "";
                }
            }

            public string innerText
            {
                get { return CollectText(_node); }
                set
                {
                    // keep the element node as-is; replace its children with a single #text child
                    _node.Children.Clear();

                    var textNode = new LiteElement("#text") { Text = value ?? "" };
                    _node.Children.Add(textNode);

                    try
                    {
                        // record a childList mutation (added a text node)
                        lock (_e._mutationLock)
                        {
                            _e._pendingMutations.Add(new MutationRecord
                            {
                                Type = "childList",
                                Added = new List<string> { value ?? "" },
                                Removed = new List<string>()
                            });
                        }
                    }
                    catch { }

                    _e.RequestRepaint();
                }
            }

            public string innerHTML
            {
                get
                {
                    try { return SerializeChildren(_node); } catch { return innerText; }
                }
                set
                {
                    try
                    {
                        var html = value ?? string.Empty;
                        // Parse fragment and replace children
                        var parser = new HtmlLiteParser(html);
                        var doc = parser.Parse();
                        // choose body children if present; otherwise use document children
                        LiteElement container = null;
                        try
                        {
                            container = (doc.QueryByTag("body") ?? System.Linq.Enumerable.Empty<LiteElement>()).FirstOrDefault();
                            if (container == null) container = doc;
                        }
                        catch { container = doc; }

                        _node.RemoveAllChildren();
                        foreach (var ch in container.Children)
                        {
                            var clone = CloneTree(ch);
                            _node.Append(clone);
                        }
                        // Optionally execute inline <script> blocks in the assigned fragment
                        if (_e.ExecuteInlineScriptsOnInnerHTML)
                        {
                            try
                            {
                                foreach (var s in _node.SelfAndDescendants())
                                {
                                    if (!string.Equals(s.Tag, "script", StringComparison.OrdinalIgnoreCase)) continue;
                                    // skip external scripts here
                                    if (s.Attr != null && s.Attr.ContainsKey("src")) continue;
                                    var code = s.CollectText();
                                    if (!string.IsNullOrWhiteSpace(code))
                                    {
                                        try { _e.RunInline(code, new JsContext { BaseUri = _e._ctx?.BaseUri }); } catch { }
                                    }
                                }
                            }
                            catch { }
                        }
                        _e.RequestRepaint();
                    }
                    catch { }
                }
            }

            // Per-call override to control script execution when assigning innerHTML
            public void setInnerHTML(string html, bool executeScripts)
            {
                bool prev = _e.ExecuteInlineScriptsOnInnerHTML;
                try
                {
                    _e.ExecuteInlineScriptsOnInnerHTML = executeScripts;
                    this.innerHTML = html ?? string.Empty;
                }
                finally { _e.ExecuteInlineScriptsOnInnerHTML = prev; }
            }

            public void setAttribute(string name, string value)
            {
                if (string.IsNullOrWhiteSpace(name)) return;

                // We can't assign to _node.Attr (setter is inaccessible). Only mutate if it's already created.
                var attrs = _node.Attr;
                if (attrs == null)
                {
                    // Nothing we can do without a public setter/initializer; just return.
                    return;
                }

                attrs[name] = value ?? "";

                // record attribute mutation
                try
                {
                    lock (_e._mutationLock)
                    {
                        var changed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            [name] = value ?? ""
                        };
                        _e._pendingMutations.Add(new MutationRecord { Type = "attributes", Attrs = changed });
                    }
                }
                catch { }

                _e.RequestRepaint();
            }

            public string getAttribute(string name)
            {
                if (_node.Attr == null || string.IsNullOrWhiteSpace(name)) return null;
                string v; return _node.Attr.TryGetValue(name, out v) ? v : null;
            }

            public void appendChild(object child)
            {
                var j = child as JsDomNodeBase; if (j == null) return;
                _node.Children.Add(j._node);
                try
                {
                    string __tmpId2 = null;
                    var name = j._node.Tag == "#text" ? (j._node.Text ?? "") : (j._node.Attr != null && j._node.Attr.TryGetValue("id", out __tmpId2) ? "#" + __tmpId2 : j._node.Tag);
                    lock (_e._mutationLock) { _e._pendingMutations.Add(new MutationRecord { Type = "childList", Added = new List<string> { name }, Removed = new List<string>() }); }
                }
                catch { }
                _e.RequestRepaint();
            }

            public string value
            {
                get
                {
                    if (_node == null) return null;
                    var tag = (_node.Tag ?? "").ToLowerInvariant();
                    if (tag == "textarea") return CollectText(_node);
                    if (_node.Attr == null) return null;
                    string v; return _node.Attr.TryGetValue("value", out v) ? v : null;
                }
                set
                {
                    if (_node == null) return;
                    var tag = (_node.Tag ?? "").ToLowerInvariant();
                    if (tag == "textarea") { innerText = value ?? ""; return; }
                    if (_node.Attr != null) _node.Attr["value"] = value ?? "";
                    _e.RequestRepaint();
                }
            }

            public void removeChild(object child)
            {
                var j = child as JsDomNodeBase; if (j == null) return;
                try
                {
                    _node.Children.Remove(j._node);
                    string __tmpId4 = null;
                    var name = j._node.Tag == "#text" ? (j._node.Text ?? "") : (j._node.Attr != null && j._node.Attr.TryGetValue("id", out __tmpId4) ? "#" + __tmpId4 : j._node.Tag);
                    lock (_e._mutationLock) { _e._pendingMutations.Add(new MutationRecord { Type = "childList", Added = new List<string>(), Removed = new List<string> { name } }); }
                }
                catch { }
                _e.RequestRepaint();
            }

            public object querySelector(string sel) { return new JsDocument(_e, _node).querySelector(sel); }
            public object[] querySelectorAll(string sel) { return new JsDocument(_e, _node).querySelectorAll(sel); }

            private static string CollectText(LiteElement n)
            {
                if (n == null) return "";
                if (n.IsText) return n.Text ?? "";
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < n.Children.Count; i++) sb.Append(CollectText(n.Children[i]));
                return sb.ToString();
            }
            private static LiteElement CloneTree(LiteElement n)
            {
                if (n == null) return null;
                var c = new LiteElement(n.Tag);
                c.Text = n.Text;
                try
                {
                    if (n.Attr != null)
                    {
                        foreach (var kv in n.Attr)
                            c.Attr[kv.Key] = kv.Value;
                    }
                }
                catch { }
                try
                {
                    for (int i = 0; i < n.Children.Count; i++)
                    {
                        var childClone = CloneTree(n.Children[i]);
                        if (childClone != null) c.Append(childClone);
                    }
                }
                catch { }
                return c;
            }

            private static string SerializeChildren(LiteElement n)
            {
                var sb = new System.Text.StringBuilder();
                try
                {
                    for (int i = 0; i < n.Children.Count; i++) SerializeNode(n.Children[i], sb);
                }
                catch { }
                return sb.ToString();
            }

            private static void SerializeNode(LiteElement n, System.Text.StringBuilder sb)
            {
                if (n == null || sb == null) return;
                if (n.IsText) { sb.Append(EscapeHtml(n.Text ?? "")); return; }
                var tag = n.Tag ?? "";
                sb.Append('<').Append(tag);
                try
                {
                    if (n.Attr != null)
                    {
                        foreach (var kv in n.Attr)
                        {
                            if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                            sb.Append(' ').Append(kv.Key).Append('=').Append('\"').Append(EscapeHtml(kv.Value ?? "")).Append('\"');
                        }
                    }
                }
                catch { }
                // void tags
                if (LiteDomUtil.IsVoid(tag)) { sb.Append('/').Append('>'); return; }
                sb.Append('>');
                // Raw-text containers: script/style/textarea should not HTML-escape their text content
                if (string.Equals(tag, "script", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(tag, "style", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(tag, "textarea", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        for (int i = 0; i < n.Children.Count; i++)
                        {
                            var ch = n.Children[i];
                            if (ch != null && ch.IsText) sb.Append(ch.Text ?? "");
                            else SerializeNode(ch, sb);
                        }
                    }
                    catch { }
                }
                else
                {
                    for (int i = 0; i < n.Children.Count; i++) SerializeNode(n.Children[i], sb);
                }
                sb.Append("</").Append(tag).Append('>');
            }

            private static string EscapeHtml(string s)
            {
                if (string.IsNullOrEmpty(s)) return string.Empty;
                return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
            }
            private static void SanitizeForScriptingEnabled(JavaScriptEngine self, LiteElement rootArg = null)
            {
                if (self == null) return;
                var root = rootArg ?? self._domRoot;
                if (root == null) return;

                Action<LiteElement> flipClass = n =>
                {
                    if (n == null) return;
                    var attrs = n.Attr;
                    if (attrs == null) return;

                    string cls;
                    if (!attrs.TryGetValue("class", out cls) || string.IsNullOrWhiteSpace(cls)) return;

                    var parts = new HashSet<string>(
                        cls.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries),
                        StringComparer.OrdinalIgnoreCase);

                    var changed = false;
                    if (parts.Remove("no-js")) changed = true;
                    if (!parts.Contains("js")) { parts.Add("js"); changed = true; }
                    if (changed) attrs["class"] = string.Join(" ", parts.ToArray());
                };

                try
                {
                    var html = (root.QueryByTag("html") ?? Enumerable.Empty<LiteElement>()).FirstOrDefault();
                    if (html != null) flipClass(html);
                    var body = (root.QueryByTag("body") ?? Enumerable.Empty<LiteElement>()).FirstOrDefault();
                    if (body != null) flipClass(body);
                }
                catch { }

                try
                {
                    var toRemove = new List<LiteElement>();
                    foreach (var n in root.Descendants())
                        if (string.Equals(n.Tag, "noscript", StringComparison.OrdinalIgnoreCase))
                            toRemove.Add(n);
                    foreach (var n in toRemove) n.Parent?.Children.Remove(n);
                }
                catch { }

                self.RequestRepaint();
            }


        }
    }

    // ------------------- Host interface + context (stable) -------------------

    public interface IJsHost
    {
        void Navigate(Uri target);
        void PostForm(Uri target, string body);
        void SetStatus(string s);
    }

    // Optional host interface: if implemented, JavaScriptEngine will call RequestRender() when DOM changes
    public interface IJsHostRepaint
    {
        // Request the host to schedule a UI re-render. Implementations should marshal to UI thread.
        void RequestRender();

        // Optional: host can provide a helper to invoke code on the UI thread. Timers and
        // other background callbacks should use this to safely mutate UI-bound data.
        void InvokeOnUiThread(Action action);
    }

    public sealed class JsContext
    {
        public Uri BaseUri { get; set; }
    }

    /// <summary>Convenience adapter so callers can pass delegates.</summary>
    public sealed class JsHostAdapter : IJsHost, IJsHostRepaint
    {
        private readonly Action<Uri> _navigate;
        private readonly Action<Uri, string> _post;
        private readonly Action<string> _status;
        private readonly Action _requestRender;
        private readonly Action<Action> _invokeOnUiThread;

        public JsHostAdapter(Action<Uri> navigate, Action<Uri, string> post, Action<string> status, Action requestRender = null, Action<Action> invokeOnUiThread = null)
        {
            _navigate = navigate ?? (_ => { });
            _post = post ?? ((_, __) => { });
            _status = status ?? (_ => { });
            _requestRender = requestRender ?? (() => { try { _status("[DOM mutated]"); } catch { } });
            _invokeOnUiThread = invokeOnUiThread ?? (a => { try { a(); } catch { } });
        }

        public void Navigate(Uri target) => _navigate(target);
        public void PostForm(Uri target, string body) => _post(target, body);
        public void SetStatus(string s) => _status(s);

        // IJsHostRepaint implementation
        public void RequestRender() { try { _requestRender(); } catch { } }
        public void InvokeOnUiThread(Action action) { if (action == null) return; try { _invokeOnUiThread(action); } catch { } }

    }
}
