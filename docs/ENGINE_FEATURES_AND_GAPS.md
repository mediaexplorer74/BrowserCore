# Engine Features and Gaps (WP8.1 Managed Renderer)

This document inventories what the current renderer supports and what is missing compared to Chrome Mobile. Use it as a master checklist for implementation and verification.

## Summary

- Rendering pipeline (no WebView): HtmlLiteParser → CssLoader (cascade, vars) → DomBasicRenderer (XAML) with cookie‑aware resources and time‑bounded CSS fetch/compute.
- GPU via XAML compositor (transforms/opacity/clipping). Skia used only for selective image decode paths when available.
- Robustness: DOM/CSS compute off UI thread, fetch caps/timeouts, layout‑cycle guard, global unhandled exception handler.

---

## Current Capabilities (by component)

### Parser: Engine/HtmlLiteParser.cs
- Tolerant HTML-ish parser → `LiteElement` tree
- Treats `<script>`, `<style>`, `<textarea>` as raw blocks
- Mutable DOM helpers: Append/Insert/Prepend

### CSS Loader + Cascade: Engine/CssLoader.cs
- Sources: UA + inline `<style>` + `<link rel="stylesheet">` (DOM order)
- @import expansion (bounded)
- Selectors: tag, `.class`, `#id`, descendant (space), child (`>`), comma groups
- Cascade: specificity, `!important`, source-order
- CSS custom properties: collects root variables; resolves `var(--name[,fallback])` during cascade
- Produces:
  - Typed props for common values (display, foreground/background, font-size/weight, text-align, margin/padding/border)
  - Full property `Map` for renderer fallbacks

### Rendering & Layout: Engine/DomBasicRenderer.cs, Engine/RendererStyles.cs, Engine/SimpleWrapPanel.cs
- Text & inline content: TextBlock/RichTextBlock, b/i/u/strong/em/small/sup/sub, underline, text-transform, line-height
- Lists: `<ul>/<ol>` (disc/decimal), nesting supported
- Layout:
  - Block/inline/inline-block
  - Flexbox (subset): row/column, wrap, `justify-content`, `align-items` via SimpleWrapPanel; gap via margins
  - Grid (basic): `display:grid`; px/% `grid-template-columns/rows`, simple auto‑placement; gap via margins
- Positioning: `relative|absolute|fixed|sticky` with top/left/right/bottom (percent best‑effort); z-index layering for absolute; sticky guardrails
- Overflow: `hidden|auto|scroll` via ScrollViewer/clip
- Box model: margin/padding; border brush/thickness; border-radius; background color/image
- Transforms/transitions (subset): translate/scale/rotate; reposition transition via RepositionThemeTransition
- Visibility/pointer policy (no‑JS):
  - `visibility:hidden` → softened opacity (tappable)
  - `pointer-events:none` ignored to prevent dead UI

### Resources: Engine/ResourceManager.cs, Net/HttpCache.cs
- WinRT HttpClient with cookie/redirect/HSTS handling, mobile UA headers
- Image LRU cache; cookie streams; SVG via SvgImageSource (if available) or raster fallback; optional Skia decode
- `Net/HttpCache.cs` stub (ready for on‑disk caching)

### Orchestration: MainPage.xaml.cs, Engine/CustomHtmlEngine.cs
- Managed pipeline: parse → compute → render (all off UI thread where heavy)
- Fetch caps/timeouts; compute timeout (7s)
- Layout cycle guard: finite MaxWidth wrapper
- Native vs managed routing; watchdog fallback

### JavaScript (optional): Engine/JavaScriptEngine.cs, JsRuntimeAbstraction.cs
- Minimal host: navigate, RequestRender (incremental repaint hook)
- No full ES/DOM/WAAPI

---

## Supported CSS (detail)

- Selectors: tag, `.class`, `#id`, descendant, child, comma groups; specificity & `!important`
- Variables: `var(--name[,fallback])` from root custom props
- Box model: margin, padding, border (basic), border-radius, box-sizing (approx)
- Background: color, image (single layer), repeat/position/size (best‑effort)
- Text: font-size, family, weight (keywords + 100..900), style, line-height, text-align, text-transform, underline; wrapping
- Layout: block/inline/inline-block; flex row/column/wrap/justify/align; basic grid with px/% tracks; list bullets/decimal
- Position: relative/absolute/fixed/sticky; top/left/right/bottom; z-index
- Overflow: hidden/auto/scroll; clipping for hidden
- Transforms: translate/scale/rotate; transition (reposition approximation)
- Visibility/pointer policy for no‑JS: see above

---

## Gaps vs Chrome Mobile (priority)

### Selectors & Cascade
- Missing: attribute selectors (`[type=...]`), pseudo‑classes (`:hover`, `:focus`, `:active`, `:first/last-of-type`, `:empty`, etc.), pseudo‑elements (`::before`, `::after`)
- Missing: adjacent `+` and general sibling `~` combinators
- Missing: comprehensive media queries; calc() and CSS Typed OM

### Shorthands & Colors
- Background: multiple layers; full position/size semantics; gradients
- Border: style variants (dashed/dotted), side‑specific styles/widths/colors; image borders
- Colors: hsl()/hsla(), color()/lab()/lch(); CSS named color space conversions
- Effects: box-shadow, text-shadow, filter/backdrop-filter, mix-blend-mode, masks

### Layout
- Flex: baseline alignment, flex-basis auto/min-content; order/align-self; precise percent/min-size behavior
- Grid: `fr` units, `minmax()`, `auto-fit/auto-fill`, named lines/areas, subgrid; proper auto-placement algorithm
- Multicol: real column balancing/gaps
- Tables/Floats: not implemented
- Writing modes / vertical text: not implemented

### Positioning & Overflow
- Sticky: intersection/anchors; refined behavior under nested scrollers
- Overflow: momentum/elastic scroll; overscroll affordances

### Transforms/Animations
- Keyframe animations (`@keyframes`), WAAPI; 3D transforms, perspective, backface‑visibility

### Text & Typography
- Hyphenation, ligatures, variable fonts, kerning, font‑feature‑settings

### Compositing & GPU
- No Vulkan compositor; no layer promotion; no paint holding; limited effects pipeline

### JS & APIs
- Full ES engine, DOM APIs, Fetch/XHR, Workers, WebGL/WebGPU, WAAPI not present

### Networking
- Persistent HTTP cache; HTTP/2/3; CSP/CORS; preload/prefetch/prerender hooks

### Accessibility & Interaction
- ARIA roles/mapping; screen reader semantics; keyboard/focus model parity

---

## Recommendations (High‑ROI next work)

1) Selector expansion + specificity
   - Attribute selectors, :not(), :nth-child() subset; adjacent sibling `+`
2) Shorthands & colors
   - Full background/border shorthands; hsl()/rgba() completeness; gradients (single linear‑gradient to brush)
3) Flex/Grid refinements + gap
   - Align‑self, order; simple `fr` approximation; `minmax(px,1fr)` heuristics; gap via margins
4) Text & lists
   - list-style-type variants; better letter‑spacing/word‑break handling
5) Transforms/Transitions
   - Opacity fade; common easing (ease/linear/ease-in/out) mapping
6) Networking
   - Implement on‑disk HttpCache with ETag/Last‑Modified
7) Stability & perf
   - Keep parse/compute off UI; maintain global and per‑resource caps; incremental repaint dirty‑set

---

## File Index

- Html Parser: `BrowserCore/Engine/HtmlLiteParser.cs`
- CSS Engine: `BrowserCore/Engine/CssLoader.cs`
- Renderer/Layout: `BrowserCore/Engine/DomBasicRenderer.cs`, `BrowserCore/Engine/RendererStyles.cs`, `BrowserCore/Engine/SimpleWrapPanel.cs`
- Resources: `BrowserCore/Engine/ResourceManager.cs`, `BrowserCore/Net/HttpCache.cs`
- Orchestrator: `BrowserCore/MainPage.xaml.cs`, `BrowserCore/Engine/CustomHtmlEngine.cs`
- JS (optional): `BrowserCore/Engine/JavaScriptEngine.cs`, `BrowserCore/Engine/JsRuntimeAbstraction.cs`

