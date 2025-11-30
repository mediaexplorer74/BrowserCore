using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Windows.Storage.Streams;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace BrowserCore.Engine
{
    /// <summary>
    /// Lightweight orchestrator that composes HtmlLiteParser + CssLoader + DomBasicRenderer.
    /// Clean, dependency-free wrapper suitable for WP8.1 without WebView.
    /// </summary>
    public sealed class CustomHtmlEngine
    {
        public event EventHandler<bool> LoadingChanged;

        /// <summary>
        /// Render HTML into a XAML element using the managed engine pipeline.
        /// </summary>
        public async Task<FrameworkElement> RenderAsync(
            string html,
            Uri baseUri,
            Func<Uri, Task<string>> fetchExternalCssAsync,
            Func<Uri, Task<IRandomAccessStream>> imageLoader,
            Action<Uri> onNavigate,
            double? viewportWidth = null)
        {
            try { LoadingChanged?.Invoke(this, true); } catch { }

            // 1) Parse DOM
            var parser = new HtmlLiteParser(html ?? string.Empty);
            var dom = parser.Parse();

            // 2) Compute CSS cascade (includes inline <style> and external <link>)
            var computed = await CssLoader.ComputeAsync(dom, baseUri, fetchExternalCssAsync, viewportWidth, null);

            // 3) Render DOM to XAML
            var renderer = new DomBasicRenderer
            {
                ComputedStyles = computed,
                ImageLoader = imageLoader
            };

            var element = await renderer.BuildAsync(dom, baseUri, onNavigate, null);

            try { LoadingChanged?.Invoke(this, false); } catch { }
            return element;
        }
    }
}

