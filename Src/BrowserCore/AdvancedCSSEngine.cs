using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Shapes;

namespace BrowserCore
{
    /// <summary>
    /// Advanced CSS Engine with modern CSS3+ features like Chromium
    /// Supports animations, transforms, flexbox, grid, and advanced selectors
    /// </summary>
    public class AdvancedCSSEngine
    {
        #region Fields
        private Dictionary<string, CSSRule> _styleRules;
        private Dictionary<string, CSSKeyframes> _keyframes;
        private Dictionary<string, CSSVariable> _cssVariables;
        private List<CSSMediaQuery> _mediaQueries;
        private WebRenderingEngine _renderingEngine;
        #endregion

        #region Constructor
        public AdvancedCSSEngine(WebRenderingEngine renderingEngine)
        {
            _renderingEngine = renderingEngine;
            _styleRules = new Dictionary<string, CSSRule>();
            _keyframes = new Dictionary<string, CSSKeyframes>();
            _cssVariables = new Dictionary<string, CSSVariable>();
            _mediaQueries = new List<CSSMediaQuery>();
            
            InitializeModernCSSFeatures();
        }
        #endregion

        #region Public Methods

        /// <summary>
        /// Parse modern CSS with advanced features
        /// </summary>
        public void ParseAdvancedCSS(string css)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(css))
                    return;

                // Clean CSS
                css = CleanCSS(css);
                
                // Parse CSS variables
                ParseCSSVariables(css);
                
                // Parse keyframes
                ParseKeyframes(css);
                
                // Parse media queries
                ParseMediaQueries(css);
                
                // Parse regular CSS rules
                ParseCSSRules(css);
                
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Parsed {_styleRules.Count} rules, {_keyframes.Count} keyframes, {_cssVariables.Count} variables");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error parsing CSS - {ex.Message}");
            }
        }

        /// <summary>
        /// Apply advanced CSS properties to XAML elements
        /// </summary>
        public void ApplyAdvancedCSS(FrameworkElement element, DOMNode node)
        {
            try
            {
                if (element == null || node?.ComputedStyle == null)
                    return;

                foreach (var style in node.ComputedStyle)
                {
                    ApplyAdvancedCSSProperty(element, style.Key, style.Value, node);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error applying CSS - {ex.Message}");
            }
        }

        /// <summary>
        /// Create CSS animation from keyframes
        /// </summary>
        public Storyboard CreateAnimation(string animationName, FrameworkElement target)
        {
            try
            {
                if (!_keyframes.ContainsKey(animationName))
                    return null;

                var keyframe = _keyframes[animationName];
                var storyboard = new Storyboard();

                foreach (var frame in keyframe.Frames)
                {
                    var animation = CreateAnimationFromFrame(frame, target);
                    if (animation != null)
                    {
                        storyboard.Children.Add(animation);
                    }
                }

                return storyboard;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error creating animation - {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Apply CSS Grid layout
        /// </summary>
        public Grid CreateCSSGrid(DOMNode containerNode)
        {
            try
            {
                var grid = new Grid();
                
                var gridTemplateColumns = GetComputedStyle(containerNode, "grid-template-columns");
                var gridTemplateRows = GetComputedStyle(containerNode, "grid-template-rows");
                var gridGap = GetComputedStyle(containerNode, "grid-gap");

                // Parse grid template columns
                if (!string.IsNullOrEmpty(gridTemplateColumns))
                {
                    var columns = ParseGridTemplate(gridTemplateColumns);
                    foreach (var column in columns)
                    {
                        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = column });
                    }
                }

                // Parse grid template rows
                if (!string.IsNullOrEmpty(gridTemplateRows))
                {
                    var rows = ParseGridTemplate(gridTemplateRows);
                    foreach (var row in rows)
                    {
                        grid.RowDefinitions.Add(new RowDefinition { Height = row });
                    }
                }

                return grid;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error creating CSS Grid - {ex.Message}");
                return new Grid();
            }
        }

        /// <summary>
        /// Apply CSS Flexbox layout
        /// </summary>
        public StackPanel CreateFlexbox(DOMNode containerNode)
        {
            try
            {
                var flexDirection = GetComputedStyle(containerNode, "flex-direction");
                var justifyContent = GetComputedStyle(containerNode, "justify-content");
                var alignItems = GetComputedStyle(containerNode, "align-items");

                var orientation = flexDirection?.ToLower() == "column" ? 
                    Orientation.Vertical : Orientation.Horizontal;

                var stackPanel = new StackPanel
                {
                    Orientation = orientation
                };

                // Apply justify-content
                switch (justifyContent?.ToLower())
                {
                    case "center":
                        stackPanel.HorizontalAlignment = HorizontalAlignment.Center;
                        break;
                    case "flex-end":
                        stackPanel.HorizontalAlignment = HorizontalAlignment.Right;
                        break;
                    case "space-between":
                    case "space-around":
                    case "space-evenly":
                        stackPanel.HorizontalAlignment = HorizontalAlignment.Stretch;
                        break;
                }

                // Apply align-items
                switch (alignItems?.ToLower())
                {
                    case "center":
                        stackPanel.VerticalAlignment = VerticalAlignment.Center;
                        break;
                    case "flex-end":
                        stackPanel.VerticalAlignment = VerticalAlignment.Bottom;
                        break;
                }

                return stackPanel;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error creating Flexbox - {ex.Message}");
                return new StackPanel();
            }
        }
        #endregion

        #region Private Methods

        private void InitializeModernCSSFeatures()
        {
            // Initialize CSS variables for modern theming
            _cssVariables["--primary-color"] = new CSSVariable { Name = "--primary-color", Value = "#1a73e8" };
            _cssVariables["--secondary-color"] = new CSSVariable { Name = "--secondary-color", Value = "#34a853" };
            _cssVariables["--background-color"] = new CSSVariable { Name = "--background-color", Value = "#ffffff" };
            _cssVariables["--text-color"] = new CSSVariable { Name = "--text-color", Value = "#202124" };
            _cssVariables["--border-radius"] = new CSSVariable { Name = "--border-radius", Value = "8px" };
            _cssVariables["--shadow"] = new CSSVariable { Name = "--shadow", Value = "0 2px 4px rgba(0,0,0,0.1)" };
        }

        private string CleanCSS(string css)
        {
            // Remove comments
            css = Regex.Replace(css, @"/\*.*?\*/", "", RegexOptions.Singleline);
            
            // Normalize whitespace
            css = Regex.Replace(css, @"\s+", " ");
            
            return css.Trim();
        }

        private void ParseCSSVariables(string css)
        {
            try
            {
                var variablePattern = @"--([a-zA-Z0-9-]+)\s*:\s*([^;]+);";
                var matches = Regex.Matches(css, variablePattern);

                foreach (Match match in matches)
                {
                    var name = "--" + match.Groups[1].Value;
                    var value = match.Groups[2].Value.Trim();
                    
                    _cssVariables[name] = new CSSVariable { Name = name, Value = value };
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error parsing CSS variables - {ex.Message}");
            }
        }

        private void ParseKeyframes(string css)
        {
            try
            {
                var keyframesPattern = @"@keyframes\s+([a-zA-Z0-9-]+)\s*\{([^}]+(?:\}[^}]*)*)\}";
                var matches = Regex.Matches(css, keyframesPattern, RegexOptions.Singleline);

                foreach (Match match in matches)
                {
                    var name = match.Groups[1].Value;
                    var content = match.Groups[2].Value;
                    
                    var keyframe = ParseKeyframeContent(name, content);
                    if (keyframe != null)
                    {
                        _keyframes[name] = keyframe;
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error parsing keyframes - {ex.Message}");
            }
        }

        private void ParseMediaQueries(string css)
        {
            try
            {
                var mediaPattern = @"@media\s+([^{]+)\s*\{([^}]+(?:\}[^}]*)*)\}";
                var matches = Regex.Matches(css, mediaPattern, RegexOptions.Singleline);

                foreach (Match match in matches)
                {
                    var condition = match.Groups[1].Value.Trim();
                    var content = match.Groups[2].Value;
                    
                    var mediaQuery = new CSSMediaQuery
                    {
                        Condition = condition,
                        CSS = content
                    };
                    
                    _mediaQueries.Add(mediaQuery);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error parsing media queries - {ex.Message}");
            }
        }

        private void ParseCSSRules(string css)
        {
            try
            {
                // Remove keyframes and media queries for rule parsing
                css = Regex.Replace(css, @"@keyframes[^}]+\}[^}]*\}", "", RegexOptions.Singleline);
                css = Regex.Replace(css, @"@media[^}]+\}[^}]*\}", "", RegexOptions.Singleline);
                
                var rulePattern = @"([^{}]+)\s*\{([^}]*)\}";
                var matches = Regex.Matches(css, rulePattern);

                foreach (Match match in matches)
                {
                    var selector = match.Groups[1].Value.Trim();
                    var declarations = match.Groups[2].Value.Trim();
                    
                    var rule = ParseCSSRule(selector, declarations);
                    if (rule != null)
                    {
                        _styleRules[selector] = rule;
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error parsing CSS rules - {ex.Message}");
            }
        }

        private CSSRule ParseCSSRule(string selector, string declarations)
        {
            try
            {
                var rule = new CSSRule { Selector = selector };
                
                var declarationPattern = @"([^:]+):([^;]+);?";
                var matches = Regex.Matches(declarations, declarationPattern);

                foreach (Match match in matches)
                {
                    var property = match.Groups[1].Value.Trim();
                    var value = match.Groups[2].Value.Trim();
                    
                    // Resolve CSS variables
                    value = ResolveCSSVariables(value);
                    
                    rule.Declarations[property] = value;
                }

                return rule;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error parsing CSS rule - {ex.Message}");
                return null;
            }
        }

        private CSSKeyframes ParseKeyframeContent(string name, string content)
        {
            try
            {
                var keyframes = new CSSKeyframes { Name = name };
                
                var framePattern = @"([\d.%]+|from|to)\s*\{([^}]*)\}";
                var matches = Regex.Matches(content, framePattern);

                foreach (Match match in matches)
                {
                    var percentage = match.Groups[1].Value.Trim();
                    var declarations = match.Groups[2].Value.Trim();
                    
                    var frame = new CSSKeyframe
                    {
                        Percentage = ParseKeyframePercentage(percentage),
                        Properties = new Dictionary<string, string>()
                    };
                    
                    var declarationPattern = @"([^:]+):([^;]+);?";
                    var declMatches = Regex.Matches(declarations, declarationPattern);

                    foreach (Match declMatch in declMatches)
                    {
                        var property = declMatch.Groups[1].Value.Trim();
                        var value = declMatch.Groups[2].Value.Trim();
                        frame.Properties[property] = ResolveCSSVariables(value);
                    }
                    
                    keyframes.Frames.Add(frame);
                }

                return keyframes;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error parsing keyframe content - {ex.Message}");
                return null;
            }
        }

        private double ParseKeyframePercentage(string percentage)
        {
            try
            {
                if (percentage == "from") return 0.0;
                if (percentage == "to") return 100.0;
                
                percentage = percentage.TrimEnd('%');
                return SafeParseDouble(percentage);
            }
            catch
            {
                return 0.0;
            }
        }

        private string ResolveCSSVariables(string value)
        {
            try
            {
                var variablePattern = @"var\(([^)]+)\)";
                return Regex.Replace(value, variablePattern, match =>
                {
                    var inside = match.Groups[1].Value.Trim();
                    var parts = inside.Split(new char[]{','}, 2);
                    var varName = parts[0].Trim();
                    var fallback = parts.Length > 1 ? parts[1].Trim() : null;
                    string resolved;
                    if (_cssVariables.ContainsKey(varName))
                    {
                        resolved = _cssVariables[varName].Value;
                    }
                    else
                    {
                        resolved = fallback ?? match.Value;
                    }
                    if (!string.IsNullOrEmpty(resolved))
                    {
                        resolved = resolved.Trim().Trim('"').Trim('\'');
                    }
                    return resolved;
                });
            }
            catch
            {
                return value;
            }
        }

        private void ApplyAdvancedCSSProperty(FrameworkElement element, string property, string value, DOMNode node)
        {
            try
            {
                switch (property.ToLower())
                {
                    case "animation":
                        ApplyAnimation(element, value);
                        break;
                    case "position":
                        ApplyModernPositioning(element, node);
                        break;
                    case "transform":
                        ApplyTransform(element, value);
                        break;
                    case "transition":
                        ApplyTransition(element, value);
                        break;
                    case "box-shadow":
                        ApplyBoxShadow(element, value);
                        break;
                    case "linear-gradient":
                    case "radial-gradient":
                        ApplyGradient(element, property, value);
                        break;
                    case "filter":
                        ApplyFilter(element, value);
                        break;
                    case "clip-path":
                        ApplyClipPath(element, value);
                        break;
                    case "grid-template-columns":
                    case "grid-template-rows":
                    case "grid-column":
                    case "grid-row":
                        ApplyGridProperty(element, property, value);
                        break;
                    case "flex":
                    case "flex-grow":
                    case "flex-shrink":
                    case "flex-basis":
                        ApplyFlexProperty(element, property, value);
                        break;
                    default:
                        // Fall back to basic CSS engine
                        ApplyBasicCSSProperty(element, property, value);
                        break;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error applying property {property} - {ex.Message}");
            }
        }

        private void ApplyAnimation(FrameworkElement element, string value)
        {
            try
            {
                var parts = value.Split(' ');
                if (parts.Length > 0)
                {
                    var animationName = parts[0];
                    var storyboard = CreateAnimation(animationName, element);
                    if (storyboard != null)
                    {
                        storyboard.Begin();
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error applying animation - {ex.Message}");
            }
        }

        private void ApplyTransform(FrameworkElement element, string value)
        {
            try
            {
                var transform = new CompositeTransform();
                
                // Parse transform functions
                var translateXMatch = Regex.Match(value, @"translateX\(([^)]+)\)");
                var translateYMatch = Regex.Match(value, @"translateY\(([^)]+)\)");
                var rotateMatch = Regex.Match(value, @"rotate\(([^)]+)\)");
                var scaleMatch = Regex.Match(value, @"scale\(([^)]+)\)");

                if (translateXMatch.Success)
                {
                    transform.TranslateX = ParseSize(translateXMatch.Groups[1].Value);
                }

                if (translateYMatch.Success)
                {
                    transform.TranslateY = ParseSize(translateYMatch.Groups[1].Value);
                }

                if (rotateMatch.Success)
                {
                    var angle = ParseAngle(rotateMatch.Groups[1].Value);
                    transform.Rotation = angle;
                }

                if (scaleMatch.Success)
                {
                    var scale = SafeParseDouble(scaleMatch.Groups[1].Value, 1.0);
                    transform.ScaleX = scale;
                    transform.ScaleY = scale;
                }

                element.RenderTransform = transform;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error applying transform - {ex.Message}");
            }
        }

        private void ApplyTransition(FrameworkElement element, string value)
        {
            try
            {
                // Placeholder for transition implementation
                // In a full implementation, this would create smooth property transitions
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Transition applied: {value}");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error applying transition - {ex.Message}");
            }
        }

        private void ApplyBoxShadow(FrameworkElement element, string value)
        {
            try
            {
                // Create a drop shadow effect
                var border = element as Border;
                if (border != null)
                {
                    // Simple box shadow implementation
                    var shadowBorder = new Border
                    {
                        Background = new SolidColorBrush(Color.FromArgb(50, 0, 0, 0)),
                        Margin = new Thickness(2, 2, 0, 0)
                    };
                    
                    // Position shadow behind element
                    Canvas.SetZIndex(shadowBorder, -1);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error applying box shadow - {ex.Message}");
            }
        }

        private void ApplyGradient(FrameworkElement element, string gradientType, string value)
        {
            try
            {
                // Create linear gradient brush
                var gradientBrush = new LinearGradientBrush();
                
                // Parse gradient colors (simplified)
                var colorMatches = Regex.Matches(value, @"#[0-9a-fA-F]{6}|#[0-9a-fA-F]{3}|rgb\([^)]+\)");
                
                double offset = 0.0;
                double step = colorMatches.Count > 1 ? 1.0 / (colorMatches.Count - 1) : 1.0;
                
                foreach (Match match in colorMatches)
                {
                    var color = ParseColor(match.Value);
                    gradientBrush.GradientStops.Add(new GradientStop
                    {
                        Color = color,
                        Offset = offset
                    });
                    offset += step;
                }

                if (element is Panel)
                {
                    ((Panel)element).Background = gradientBrush;
                }
                else if (element is Border)
                {
                    ((Border)element).Background = gradientBrush;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error applying gradient - {ex.Message}");
            }
        }

        private void ApplyFilter(FrameworkElement element, string value)
        {
            try
            {
                // Placeholder for CSS filter implementation
                // blur(), brightness(), contrast(), etc.
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Filter applied: {value}");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error applying filter - {ex.Message}");
            }
        }

        private void ApplyClipPath(FrameworkElement element, string value)
        {
            try
            {
                // Conservative handling: if clip-path is aggressively hiding content (e.g., inset(50%)), collapse element
                var v = (value ?? "").Trim().ToLowerInvariant();
                if (v.StartsWith("inset("))
                {
                    // Parse inset(top right bottom left)
                    var inside = v.Substring(6).TrimEnd(')');
                    var parts = inside.Split(new[]{' ',','}, StringSplitOptions.RemoveEmptyEntries);
                    // If any inset is >= 50% we assume it's purely decorative/hidden and collapse to avoid big blanks
                    foreach (var p in parts)
                    {
                        if (p.EndsWith("%"))
                        {
                            double pct;
                            if (double.TryParse(p.TrimEnd('%'), out pct) && pct >= 50)
                            {
                                element.Visibility = Visibility.Collapsed;
                                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Collapsing element due to clip-path inset >= 50%: {value}");
                                return;
                            }
                        }
                    }
                }
                // Legacy clip rect(0 0 0 0) also fully hides
                if (v.StartsWith("rect("))
                {
                    var inside = v.Substring(5).TrimEnd(')');
                    var parts = inside.Split(new[]{' ',','}, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.All(p => p == "0" || p == "0px"))
                    {
                        element.Visibility = Visibility.Collapsed;
                        System.Diagnostics.Debug.WriteLine("AdvancedCSSEngine: Collapsing element due to clip: rect(0 0 0 0)");
                        return;
                    }
                }
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Clip-path observed: {value}");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error applying clip-path - {ex.Message}");
            }
        }

        private void ApplyGridProperty(FrameworkElement element, string property, string value)
        {
            try
            {
                // Grid properties are handled in CreateCSSGrid method
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Grid property {property}: {value}");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error applying grid property - {ex.Message}");
            }
        }

        private void ApplyFlexProperty(FrameworkElement element, string property, string value)
        {
            try
            {
                // Flex properties are handled in CreateFlexbox method
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Flex property {property}: {value}");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error applying flex property - {ex.Message}");
            }
        }

        private void ApplyBasicCSSProperty(FrameworkElement element, string property, string value)
        {
            // Delegate to the existing CSS engine for basic properties
            // This would call the original ApplyCSSProperty method
        }

        private Timeline CreateAnimationFromFrame(CSSKeyframe frame, FrameworkElement target)
        {
            try
            {
                // Create appropriate animation based on properties
                foreach (var prop in frame.Properties)
                {
                    switch (prop.Key.ToLower())
                    {
                        case "opacity":
                            var opacityAnimation = new DoubleAnimation
                            {
                                To = SafeParseDouble(prop.Value),
                                Duration = TimeSpan.FromSeconds(1)
                            };
                            Storyboard.SetTarget(opacityAnimation, target);
                            Storyboard.SetTargetProperty(opacityAnimation, "Opacity");
                            return opacityAnimation;
                            
                        case "transform":
                            // Handle transform animations
                            return CreateTransformAnimation(prop.Value, target);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error creating animation from frame - {ex.Message}");
            }
            
            return null;
        }

        private Timeline CreateTransformAnimation(string transform, FrameworkElement target)
        {
            try
            {
                // Parse and create transform animations
                var rotateMatch = Regex.Match(transform, @"rotate\(([^)]+)\)");
                if (rotateMatch.Success)
                {
                    var angle = ParseAngle(rotateMatch.Groups[1].Value);
                    var animation = new DoubleAnimation
                    {
                        To = angle,
                        Duration = TimeSpan.FromSeconds(1)
                    };
                    Storyboard.SetTarget(animation, target);
                    Storyboard.SetTargetProperty(animation, "(UIElement.RenderTransform).(CompositeTransform.Rotation)");
                    return animation;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error creating transform animation - {ex.Message}");
            }
            
            return null;
        }

        private List<GridLength> ParseGridTemplate(string template)
        {
            var lengths = new List<GridLength>();
            
            try
            {
                var parts = template.Split(' ');
                foreach (var part in parts)
                {
                    if (part.Contains("fr"))
                    {
                        var value = SafeParseDouble(part.Replace("fr", ""), 1.0);
                        lengths.Add(new GridLength(value, GridUnitType.Star));
                    }
                    else if (part == "auto")
                    {
                        lengths.Add(GridLength.Auto);
                    }
                    else
                    {
                        var value = ParseSize(part);
                        lengths.Add(new GridLength(value));
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error parsing grid template - {ex.Message}");
            }
            
            return lengths;
        }

        /// <summary>
        /// Safely parse double value with fallback
        /// </summary>
        private double SafeParseDouble(string value, double fallback = 0.0)
        {
            if (string.IsNullOrWhiteSpace(value))
                return fallback;
                
            double result;
            if (double.TryParse(value, out result))
                return result;
            
            System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Failed to parse double value '{value}', using fallback {fallback}");
            return fallback;
        }

        /// <summary>
        /// Safely parse hex byte value with fallback
        /// </summary>
        private byte SafeParseHexByte(string value, byte fallback = 0)
        {
            try
            {
                return Convert.ToByte(value, 16);
            }
            catch (Exception)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Failed to parse hex byte '{value}', using fallback {fallback}");
                return fallback;
            }
        }

        private double ParseSize(string size)
        {
            try
            {
                size = size.ToLower().Trim();
                var match = Regex.Match(size, @"(\d+(?:\.\d+)?)");
                
                double result;
                if (match.Success && double.TryParse(match.Groups[1].Value, out result))
                {
                    return result;
                }
            }
            catch
            {
                // Return default value
            }
            
            return 0;
        }

        private double ParseAngle(string angle)
        {
            try
            {
                angle = angle.ToLower().Replace("deg", "").Trim();
                return SafeParseDouble(angle);
            }
            catch
            {
                return 0;
            }
        }

        private Color ParseColor(string color)
        {
            try
            {
                color = color.Trim();
                
                if (color.StartsWith("#"))
                {
                    if (color.Length == 7) // #RRGGBB
                    {
                        var r = SafeParseHexByte(color.Substring(1, 2));
                        var g = SafeParseHexByte(color.Substring(3, 2));
                        var b = SafeParseHexByte(color.Substring(5, 2));
                        return Color.FromArgb(255, r, g, b);
                    }
                    else if (color.Length == 4) // #RGB
                    {
                        var r = SafeParseHexByte(color.Substring(1, 1) + color.Substring(1, 1));
                        var g = SafeParseHexByte(color.Substring(2, 1) + color.Substring(2, 1));
                        var b = SafeParseHexByte(color.Substring(3, 1) + color.Substring(3, 1));
                        return Color.FromArgb(255, r, g, b);
                    }
                }
                else if (color.StartsWith("rgb("))
                {
                    var values = color.Substring(4, color.Length - 5).Split(',');
                    if (values.Length >= 3)
                    {
                        var r = byte.Parse(values[0].Trim());
                        var g = byte.Parse(values[1].Trim());
                        var b = byte.Parse(values[2].Trim());
                        return Color.FromArgb(255, r, g, b);
                    }
                }
            }
            catch
            {
                // Return default color
            }
            
            return Colors.Black;
        }

        private string GetComputedStyle(DOMNode node, string property)
        {
            return node?.ComputedStyle?.ContainsKey(property) == true ? node.ComputedStyle[property] : null;
        }

        /// <summary>
        /// Process modern CSS value functions and units
        /// </summary>
        private string ProcessModernCSSValue(string value, DOMNode context = null)
        {
            if (string.IsNullOrWhiteSpace(value))
                return value;

            try
            {
                // Process calc() functions
                value = ProcessCalcFunction(value);

                // Process viewport units (vh, vw, vmin, vmax)
                value = ProcessViewportUnits(value);

                // Process CSS variables (var() functions)
                value = ResolveCSSVariables(value);

                return value;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error processing CSS value '{value}' - {ex.Message}");
                return value; // Return original value if processing fails
            }
        }

        /// <summary>
        /// Process calc() CSS function for mathematical calculations
        /// </summary>
        private string ProcessCalcFunction(string value)
        {
            var calcPattern = @"calc\s*\(\s*([^)]+)\s*\)";
            var matches = Regex.Matches(value, calcPattern, RegexOptions.IgnoreCase);

            foreach (Match match in matches)
            {
                var expression = match.Groups[1].Value.Trim();
                var result = EvaluateCalcExpression(expression);
                value = value.Replace(match.Value, result);
            }

            return value;
        }

        /// <summary>
        /// Evaluate calc() mathematical expressions
        /// </summary>
        private string EvaluateCalcExpression(string expression)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(expression))
                    return "0px";
                    
                // Simple calc() evaluation for common cases
                // Replace percentage and pixel calculations
                
                // Handle basic arithmetic: 100% - 20px, 50vh + 10px, etc.
                var cleanExpr = expression.Replace(" ", "");
                
                // For now, handle simple cases like "100% - 20px" or "50vh + 10px"
                var percentPattern = @"(\d+(?:\.\d+)?)%";
                var pixelPattern = @"(\d+(?:\.\d+)?)px";
                var vhPattern = @"(\d+(?:\.\d+)?)vh";
                var vwPattern = @"(\d+(?:\.\d+)?)vw";

                // Convert viewport units to pixels (assuming 800x600 viewport)
                cleanExpr = Regex.Replace(cleanExpr, vhPattern, m => (SafeParseDouble(m.Groups[1].Value) * 6.0).ToString() + "px");
                cleanExpr = Regex.Replace(cleanExpr, vwPattern, m => (SafeParseDouble(m.Groups[1].Value) * 8.0).ToString() + "px");

                // For simple pixel arithmetic
                if (cleanExpr.Contains("px") && (cleanExpr.Contains("+") || cleanExpr.Contains("-")))
                {
                    var parts = cleanExpr.Split(new char[] { '+', '-' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 2)
                    {
                        var isSubtraction = cleanExpr.Contains("-");
                        var val1 = ExtractNumericValue(parts[0].Trim());
                        var val2 = ExtractNumericValue(parts[1].Trim());
                        
                        var result = isSubtraction ? val1 - val2 : val1 + val2;
                        return result + "px";
                    }
                }

                // Return as-is if we can't evaluate
                return expression;
            }
            catch
            {
                return expression;
            }
        }

        /// <summary>
        /// Extract numeric value from CSS value string
        /// </summary>
        private double ExtractNumericValue(string value)
        {
            var numericPattern = @"(\d+(?:\.\d+)?)";
            var match = Regex.Match(value, numericPattern);
            return match.Success ? SafeParseDouble(match.Groups[1].Value) : 0;
        }

        /// <summary>
        /// Process viewport units (vh, vw, vmin, vmax)
        /// </summary>
        private string ProcessViewportUnits(string value)
        {
            // Assume viewport size (800x600) for Windows Phone 8.1
            const double viewportWidth = 800.0;
            const double viewportHeight = 600.0;
            const double viewportMin = 600.0; // min(width, height)
            const double viewportMax = 800.0; // max(width, height)

            // Convert vh units (1vh = 1% of viewport height)
            value = Regex.Replace(value, @"(\d+(?:\.\d+)?)vh\b", m => 
            {
                var val = double.Parse(m.Groups[1].Value);
                return (val * viewportHeight / 100.0) + "px";
            });

            // Convert vw units (1vw = 1% of viewport width)
            value = Regex.Replace(value, @"(\d+(?:\.\d+)?)vw\b", m => 
            {
                var val = double.Parse(m.Groups[1].Value);
                return (val * viewportWidth / 100.0) + "px";
            });

            // Convert vmin units (1vmin = 1% of smaller viewport dimension)
            value = Regex.Replace(value, @"(\d+(?:\.\d+)?)vmin\b", m => 
            {
                var val = double.Parse(m.Groups[1].Value);
                return (val * viewportMin / 100.0) + "px";
            });

            // Convert vmax units (1vmax = 1% of larger viewport dimension)
            value = Regex.Replace(value, @"(\d+(?:\.\d+)?)vmax\b", m => 
            {
                var val = double.Parse(m.Groups[1].Value);
                return (val * viewportMax / 100.0) + "px";
            });

            return value;
        }

        /// <summary>
        /// Apply modern positioning including position: sticky
        /// </summary>
        public void ApplyModernPositioning(FrameworkElement element, DOMNode node)
        {
            var position = GetComputedStyle(node, "position");
            
            if (position == "sticky")
            {
                // Implement position: sticky behavior
                // For Windows Phone 8.1, we can simulate sticky with transforms
                var top = ProcessModernCSSValue(GetComputedStyle(node, "top") ?? "0", node);
                var left = ProcessModernCSSValue(GetComputedStyle(node, "left") ?? "0", node);
                
                // Create sticky positioning behavior (simplified)
                var translateTransform = new TranslateTransform();
                
                // Parse pixel values
                if (top.EndsWith("px"))
                {
                    translateTransform.Y = SafeParseDouble(top.Replace("px", ""));
                }
                if (left.EndsWith("px"))
                {
                    translateTransform.X = SafeParseDouble(left.Replace("px", ""));
                }
                
                element.RenderTransform = translateTransform;
                
                // Add to Canvas for absolute-like positioning
                Canvas.SetTop(element, translateTransform.Y);
                Canvas.SetLeft(element, translateTransform.X);
            }
        }

        /// <summary>
        /// Apply backdrop-filter effects (simplified for Windows Phone 8.1)
        /// </summary>
        public void ApplyBackdropFilter(FrameworkElement element, DOMNode node)
        {
            var backdropFilter = GetComputedStyle(node, "backdrop-filter");
            
            if (!string.IsNullOrEmpty(backdropFilter) && backdropFilter != "none")
            {
                try
                {
                    // Simulate backdrop blur with opacity and background
                    if (backdropFilter.Contains("blur"))
                    {
                        var blurMatch = Regex.Match(backdropFilter, @"blur\((\d+(?:\.\d+)?)px\)");
                        if (blurMatch.Success)
                        {
                            var blurRadius = SafeParseDouble(blurMatch.Groups[1].Value);
                            
                            // Create frosted glass effect with semi-transparent background
                            var border = element as Border ?? new Border { Child = element };
                            border.Background = new SolidColorBrush(Color.FromArgb(128, 255, 255, 255));
                            border.Opacity = 0.8;
                            
                            // Note: Windows Phone 8.1 doesn't support Effects
                            // Alternative: Use additional Border with reduced opacity for shadow effect
                            // This would need to be implemented differently
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"AdvancedCSSEngine: Error applying backdrop-filter - {ex.Message}");
                }
            }
        }
        #endregion
    }

    #region Supporting Classes

    public class CSSKeyframes
    {
        public string Name { get; set; }
        public List<CSSKeyframe> Frames { get; set; } = new List<CSSKeyframe>();
    }

    public class CSSKeyframe
    {
        public double Percentage { get; set; }
        public Dictionary<string, string> Properties { get; set; } = new Dictionary<string, string>();
    }

    public class CSSVariable
    {
        public string Name { get; set; }
        public string Value { get; set; }
    }

    public class CSSMediaQuery
    {
        public string Condition { get; set; }
        public string CSS { get; set; }
    }

    #endregion
}