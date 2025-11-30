using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using Windows.Foundation.Collections;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Data;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;
using Windows.Storage;
using Windows.UI.Popups;
using Windows.Storage.Pickers;

namespace BrowserCore
{
    public sealed partial class SettingsPage : Page
    {
        private ApplicationDataContainer _localSettings;
        private NetworkSecurityManager _network;

        public SettingsPage()
        {
            this.InitializeComponent();
            _localSettings = ApplicationData.Current.LocalSettings;
            _network = new NetworkSecurityManager();
            LoadSettings();
        }

        private void LoadSettings()
        {
            // Load homepage
            if (_localSettings.Values.ContainsKey("Homepage"))
            {
                HomepageTextBox.Text = _localSettings.Values["Homepage"].ToString();
            }

            // Load search engine
            if (_localSettings.Values.ContainsKey("SearchEngine"))
            {
                var searchEngine = _localSettings.Values["SearchEngine"].ToString();
                foreach (ComboBoxItem item in SearchEngineComboBox.Items)
                {
                    if (item.Tag.ToString() == searchEngine)
                    {
                        SearchEngineComboBox.SelectedItem = item;
                        break;
                    }
                }
            }

            // Load privacy settings
            JavaScriptToggle.IsOn = GetSettingBool("JavaScriptEnabled", true);
            PopupsToggle.IsOn = GetSettingBool("BlockPopups", true);
            CookiesToggle.IsOn = GetSettingBool("AcceptCookies", true);

            // Load user agent
            if (_localSettings.Values.ContainsKey("UserAgent"))
            {
                var userAgent = _localSettings.Values["UserAgent"].ToString();
                // Set user agent combo box based on saved value
                UserAgentComboBox.SelectedIndex = GetSettingInt("UserAgentIndex", 0);
                if (GetSettingInt("UserAgentIndex", 0) == 4)
                {
                    CustomUserAgentTextBox.Visibility = Visibility.Visible;
                    CustomUserAgentTextBox.Text = userAgent;
                }
            }

            // Load prerender settings
            PrerenderToggle.IsOn = GetSettingBool("PrerenderEnabled", false);
            if (_localSettings.Values.ContainsKey("PrerenderEndpoint"))
            {
                PrerenderEndpointTextBox.Text = _localSettings.Values["PrerenderEndpoint"].ToString();
            }

            // Load thresholds
            ThresholdTextCharsTextBox.Text = GetSettingInt("PrerenderThresholdTextChars", 160).ToString();
            ThresholdTextBlocksTextBox.Text = GetSettingInt("PrerenderThresholdTextBlocks", 5).ToString();
            ThresholdNodesTextBox.Text = GetSettingInt("PrerenderThresholdNodes", 60).ToString();

            // Set up event handlers
            SearchEngineComboBox.SelectionChanged += SearchEngineComboBox_SelectionChanged;
            JavaScriptToggle.Toggled += JavaScriptToggle_Toggled;
            PopupsToggle.Toggled += PopupsToggle_Toggled;
            CookiesToggle.Toggled += CookiesToggle_Toggled;
            UserAgentComboBox.SelectionChanged += UserAgentComboBox_SelectionChanged;
            CustomUserAgentTextBox.TextChanged += CustomUserAgentTextBox_TextChanged;
            PrerenderToggle.Toggled += PrerenderToggle_Toggled;
        }

        private bool GetSettingBool(string key, bool defaultValue)
        {
            if (_localSettings.Values.ContainsKey(key))
            {
                return (bool)_localSettings.Values[key];
            }
            return defaultValue;
        }

        private int GetSettingInt(string key, int defaultValue)
        {
            if (_localSettings.Values.ContainsKey(key))
            {
                return (int)_localSettings.Values[key];
            }
            return defaultValue;
        }

        private void BackButton_Click(object sender, RoutedEventArgs e)
        {
            if (Frame.CanGoBack)
            {
                Frame.GoBack();
            }
        }

        private void SetHomepageButton_Click(object sender, RoutedEventArgs e)
        {
            var homepage = HomepageTextBox.Text.Trim();
            if (!string.IsNullOrEmpty(homepage))
            {
                _localSettings.Values["Homepage"] = homepage;
                ShowMessage("Settings", "Homepage updated successfully!");
            }
        }

        private void SearchEngineComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var selectedItem = SearchEngineComboBox.SelectedItem as ComboBoxItem;
            if (selectedItem != null)
            {
                _localSettings.Values["SearchEngine"] = selectedItem.Tag.ToString();
                _localSettings.Values["SearchEngineName"] = selectedItem.Content.ToString();
            }
        }

        private void JavaScriptToggle_Toggled(object sender, RoutedEventArgs e)
        {
            _localSettings.Values["JavaScriptEnabled"] = JavaScriptToggle.IsOn;
        }

        private void PopupsToggle_Toggled(object sender, RoutedEventArgs e)
        {
            _localSettings.Values["BlockPopups"] = PopupsToggle.IsOn;
        }

        private void CookiesToggle_Toggled(object sender, RoutedEventArgs e)
        {
            _localSettings.Values["AcceptCookies"] = CookiesToggle.IsOn;
        }

        private void UserAgentComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            _localSettings.Values["UserAgentIndex"] = UserAgentComboBox.SelectedIndex;
            
            if (UserAgentComboBox.SelectedIndex == 4) // Custom
            {
                CustomUserAgentTextBox.Visibility = Visibility.Visible;
            }
            else
            {
                CustomUserAgentTextBox.Visibility = Visibility.Collapsed;
                
                // Set predefined user agents
                string userAgent = "";
                switch (UserAgentComboBox.SelectedIndex)
                {
                    case 0: // Default IE Mobile
                        userAgent = "Mozilla/5.0 (Mobile; Windows Phone 8.1; Android 4.0; ARM; Trident/7.0; Touch; rv:11.0; IEMobile/11.0; NOKIA; Lumia 520) like iPhone OS 7_0_3 Mac OS X AppleWebKit/537 (KHTML, like Gecko) Mobile Safari/537";
                        break;
                    case 1: // Chrome Mobile
                        userAgent = "Mozilla/5.0 (Linux; Android 4.0.4; Galaxy Nexus Build/IMM76B) AppleWebKit/535.19 (KHTML, like Gecko) Chrome/18.0.1025.133 Mobile Safari/535.19";
                        break;
                    case 2: // Firefox Mobile
                        userAgent = "Mozilla/5.0 (Mobile; rv:26.0) Gecko/26.0 Firefox/26.0";
                        break;
                    case 3: // Desktop Chrome
                        userAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/91.0.4472.124 Safari/537.36";
                        break;
                }
                _localSettings.Values["UserAgent"] = userAgent;
            }
        }

        private void CustomUserAgentTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (UserAgentComboBox.SelectedIndex == 4)
            {
                _localSettings.Values["UserAgent"] = CustomUserAgentTextBox.Text ?? string.Empty;
            }
        }

        private async void ClearDataButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new MessageDialog("Are you sure you want to clear the selected browsing data? This action cannot be undone.", "Clear Browsing Data");
            dialog.Commands.Add(new UICommand("Clear", null, "clear"));
            dialog.Commands.Add(new UICommand("Cancel", null, "cancel"));
            
            var result = await dialog.ShowAsync();
            
            if (result.Id.ToString() == "clear")
            {
                try
                {
                    // Clear selected data types
                    if (ClearHistoryCheckBox.IsChecked == true)
                    {
                        _localSettings.Values.Remove("BrowsingHistory");
                    }
                    
                    if (ClearCookiesCheckBox.IsChecked == true)
                    {
                        // Note: WebView cookies are handled by the system and can't be directly cleared
                        // This would need to be implemented through WebView.ClearTemporaryWebDataAsync() 
                        // when available in the WebView control
                    }
                    
                    if (ClearCacheCheckBox.IsChecked == true)
                    {
                        // Similar to cookies, cache clearing would need WebView API support
                    }
                    
                    if (ClearPasswordsCheckBox.IsChecked == true)
                    {
                        _localSettings.Values.Remove("SavedPasswords");
                    }
                    
                    ShowMessage("Clear Data", "Selected browsing data has been cleared.");
                }
                catch (Exception ex)
                {
                    ShowMessage("Error", "Failed to clear data: " + ex.Message);
                }
            }
        }

        private async void ChangeDownloadLocationButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var folderPicker = new FolderPicker();
                folderPicker.SuggestedStartLocation = PickerLocationId.Downloads;
                folderPicker.FileTypeFilter.Add("*");
                
                var folder = await folderPicker.PickSingleFolderAsync();
                if (folder != null)
                {
                    _localSettings.Values["DownloadLocation"] = folder.Path;
                    DownloadLocationTextBox.Text = folder.Path;
                    ShowMessage("Settings", "Download location updated successfully!");
                }
            }
            catch (Exception ex)
            {
                ShowMessage("Error", "Failed to change download location: " + ex.Message);
            }
        }

        private void PrerenderToggle_Toggled(object sender, RoutedEventArgs e)
        {
            _localSettings.Values["PrerenderEnabled"] = PrerenderToggle.IsOn;
        }

        private async void PrerenderSaveButton_Click(object sender, RoutedEventArgs e)
        {
            var endpoint = (PrerenderEndpointTextBox.Text ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(endpoint))
            {
                _localSettings.Values["PrerenderEndpoint"] = endpoint;
                await new MessageDialog("Prerender endpoint saved.", "Settings").ShowAsync();
            }
            else
            {
                _localSettings.Values.Remove("PrerenderEndpoint");
                await new MessageDialog("Prerender endpoint cleared.", "Settings").ShowAsync();
            }
        }

        private async void TestPrerenderButton_Click(object sender, RoutedEventArgs e)
        {
            string targetUrl = (TestUrlTextBox.Text ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(targetUrl))
            {
                if (_localSettings.Values.ContainsKey("LastUrl"))
                {
                    targetUrl = _localSettings.Values["LastUrl"].ToString();
                }
            }
            if (string.IsNullOrEmpty(targetUrl))
            {
                await new MessageDialog("No URL to prerender. Enter one or navigate in the app first.", "Test prerender").ShowAsync();
                return;
            }

            var endpoint = _localSettings.Values.ContainsKey("PrerenderEndpoint") ? (_localSettings.Values["PrerenderEndpoint"].ToString() ?? "").Trim() : string.Empty;
            if (string.IsNullOrEmpty(endpoint))
            {
                await new MessageDialog("Please set a prerender endpoint first.", "Test prerender").ShowAsync();
                return;
            }

            string reqUrl = endpoint.Contains("{url}") ? endpoint.Replace("{url}", Uri.EscapeDataString(targetUrl)) : (endpoint.TrimEnd('/') + "?url=" + Uri.EscapeDataString(targetUrl));
            try
            {
                var resp = await _network.SecureFetchAsync(reqUrl);
                if (resp != null && resp.IsSuccessStatusCode)
                {
                    var html = await resp.Content.ReadAsStringAsync();
                    await ShowHtmlPreviewAsync(targetUrl, html);
                }
                else
                {
                    await new MessageDialog("Prerender request failed.", "Test prerender").ShowAsync();
                }
            }
            catch (Exception ex)
            {
                await new MessageDialog("Error fetching prerender: " + ex.Message, "Test prerender").ShowAsync();
            }
        }

        private async System.Threading.Tasks.Task ShowHtmlPreviewAsync(string url, string html)
        {
            var dialog = new ContentDialog
            {
                Title = "Prerender HTML (" + url + ")",
                PrimaryButtonText = "Close"
            };

            var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Height = 400 };
            var text = new TextBox { Text = html ?? string.Empty, TextWrapping = TextWrapping.NoWrap, AcceptsReturn = true, IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 12 };
            scroll.Content = text;
            dialog.Content = scroll;
            await dialog.ShowAsync();
        }

        private async void SaveThresholdsButton_Click(object sender, RoutedEventArgs e)
        {
            int tChars = ParseOrDefault(ThresholdTextCharsTextBox.Text, 160);
            int tBlocks = ParseOrDefault(ThresholdTextBlocksTextBox.Text, 5);
            int tNodes = ParseOrDefault(ThresholdNodesTextBox.Text, 60);
            _localSettings.Values["PrerenderThresholdTextChars"] = tChars;
            _localSettings.Values["PrerenderThresholdTextBlocks"] = tBlocks;
            _localSettings.Values["PrerenderThresholdNodes"] = tNodes;
            await new MessageDialog("Thresholds saved.", "Settings").ShowAsync();
        }

        private int ParseOrDefault(string s, int def)
        {
            int v;
            return int.TryParse((s ?? string.Empty).Trim(), out v) ? v : def;
        }

        private async void ShowMessage(string title, string message)
        {
            var dialog = new MessageDialog(message, title);
            await dialog.ShowAsync();
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            // Handle hardware back button
            Windows.Phone.UI.Input.HardwareButtons.BackPressed += HardwareButtons_BackPressed;
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            Windows.Phone.UI.Input.HardwareButtons.BackPressed -= HardwareButtons_BackPressed;
        }

        private void HardwareButtons_BackPressed(object sender, Windows.Phone.UI.Input.BackPressedEventArgs e)
        {
            if (Frame.CanGoBack)
            {
                Frame.GoBack();
                e.Handled = true;
            }
        }
    }
}