using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI;
using Windows.UI.Xaml.Media;
using System.Threading.Tasks;
using Windows.Web.Http;

namespace BrowserCore
{
    /// <summary>
    /// Advanced form processing system like Chromium browsers
    /// Handles form validation, submission, and user interaction
    /// </summary>
    public class FormProcessor
    {
        #region Fields
        private WebRenderingEngine _renderingEngine;
        private Dictionary<string, FormData> _formDataCache;
        private Dictionary<string, FormValidationRules> _validationRules;
        private HttpClient _httpClient;
        #endregion

        #region Events
        public event EventHandler<FormSubmissionEventArgs> FormSubmitting;
        public event EventHandler<FormSubmissionEventArgs> FormSubmitted;
        public event EventHandler<FormValidationEventArgs> FormValidationFailed;
        #endregion

        #region Constructor
        public FormProcessor(WebRenderingEngine renderingEngine)
        {
            _renderingEngine = renderingEngine;
            _formDataCache = new Dictionary<string, FormData>();
            _validationRules = new Dictionary<string, FormValidationRules>();
            _httpClient = new HttpClient();
            
            InitializeDefaultValidationRules();
        }
        #endregion

        #region Public Methods
        
        /// <summary>
        /// Process form elements from HTML and create interactive forms
        /// </summary>
        public StackPanel ProcessForm(DOMNode formNode)
        {
            var formPanel = new StackPanel { Orientation = Orientation.Vertical };
            var formId = formNode.Attributes.ContainsKey("id") ? formNode.Attributes["id"] : Guid.NewGuid().ToString();
            var formData = new FormData { FormId = formId };
            
            try
            {
                // Extract form attributes
                var action = formNode.Attributes.ContainsKey("action") ? formNode.Attributes["action"] : "";
                var method = formNode.Attributes.ContainsKey("method") ? formNode.Attributes["method"].ToUpper() : "GET";
                
                formData.Action = action;
                formData.Method = method;
                
                // Add form title if present
                var title = CreateFormTitle(formNode);
                if (title != null)
                    formPanel.Children.Add(title);
                
                // Process form fields
                ProcessFormFields(formNode, formPanel, formData);
                
                // Add submit button if not present
                if (!formData.HasSubmitButton)
                {
                    var submitButton = CreateSubmitButton(formData);
                    formPanel.Children.Add(submitButton);
                }
                
                // Store form data
                _formDataCache[formId] = formData;
                
                // Add form styling
                ApplyFormStyling(formPanel);
                
                return formPanel;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"FormProcessor: Error processing form - {ex.Message}");
                return CreateErrorForm($"Error processing form: {ex.Message}");
            }
        }

        /// <summary>
        /// Validate form data before submission
        /// </summary>
        public FormValidationResult ValidateForm(string formId)
        {
            var result = new FormValidationResult { IsValid = true };
            
            try
            {
                if (!_formDataCache.ContainsKey(formId))
                {
                    result.IsValid = false;
                    result.ErrorMessage = "Form not found";
                    return result;
                }

                var formData = _formDataCache[formId];
                var validationRules = _validationRules.ContainsKey(formId) 
                    ? _validationRules[formId] 
                    : new FormValidationRules();

                // Validate required fields
                foreach (var field in formData.Fields.Where(f => f.IsRequired))
                {
                    if (string.IsNullOrWhiteSpace(field.Value))
                    {
                        result.IsValid = false;
                        result.Errors.Add($"{field.Name} is required");
                    }
                }

                // Validate email fields
                foreach (var field in formData.Fields.Where(f => f.Type == "email"))
                {
                    if (!string.IsNullOrEmpty(field.Value) && !IsValidEmail(field.Value))
                    {
                        result.IsValid = false;
                        result.Errors.Add($"{field.Name} must be a valid email address");
                    }
                }

                // Validate phone fields
                foreach (var field in formData.Fields.Where(f => f.Type == "tel"))
                {
                    if (!string.IsNullOrEmpty(field.Value) && !IsValidPhone(field.Value))
                    {
                        result.IsValid = false;
                        result.Errors.Add($"{field.Name} must be a valid phone number");
                    }
                }

                // Validate URL fields
                foreach (var field in formData.Fields.Where(f => f.Type == "url"))
                {
                    if (!string.IsNullOrEmpty(field.Value) && !IsValidUrl(field.Value))
                    {
                        result.IsValid = false;
                        result.Errors.Add($"{field.Name} must be a valid URL");
                    }
                }

                // Validate number fields
                foreach (var field in formData.Fields.Where(f => f.Type == "number"))
                {
                    double temp;
                    if (!string.IsNullOrEmpty(field.Value) && !double.TryParse(field.Value, out temp))
                    {
                        result.IsValid = false;
                        result.Errors.Add($"{field.Name} must be a valid number");
                    }
                }

                return result;
            }
            catch (Exception ex)
            {
                result.IsValid = false;
                result.ErrorMessage = $"Validation error: {ex.Message}";
                return result;
            }
        }

        /// <summary>
        /// Submit form data like Chromium browsers
        /// </summary>
        public async Task<FormSubmissionResult> SubmitForm(string formId)
        {
            var result = new FormSubmissionResult();
            
            try
            {
                if (!_formDataCache.ContainsKey(formId))
                {
                    result.Success = false;
                    result.ErrorMessage = "Form not found";
                    return result;
                }

                var formData = _formDataCache[formId];
                
                // Validate form before submission
                var validationResult = ValidateForm(formId);
                if (!validationResult.IsValid)
                {
                    result.Success = false;
                    result.ErrorMessage = string.Join("; ", validationResult.Errors);
                    FormValidationFailed?.Invoke(this, new FormValidationEventArgs 
                    { 
                        FormId = formId, 
                        ValidationResult = validationResult 
                    });
                    return result;
                }

                // Fire form submitting event
                var submittingArgs = new FormSubmissionEventArgs { FormData = formData };
                FormSubmitting?.Invoke(this, submittingArgs);

                // Submit form
                if (!string.IsNullOrEmpty(formData.Action))
                {
                    result = await SubmitFormToServer(formData);
                }
                else
                {
                    result = ProcessFormLocally(formData);
                }

                // Fire form submitted event
                var submittedArgs = new FormSubmissionEventArgs 
                { 
                    FormData = formData, 
                    Result = result 
                };
                FormSubmitted?.Invoke(this, submittedArgs);

                return result;
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorMessage = $"Submission error: {ex.Message}";
                return result;
            }
        }

        /// <summary>
        /// Update form field value
        /// </summary>
        public void UpdateFieldValue(string formId, string fieldName, string value)
        {
            try
            {
                if (_formDataCache.ContainsKey(formId))
                {
                    var formData = _formDataCache[formId];
                    var field = formData.Fields.FirstOrDefault(f => f.Name == fieldName);
                    if (field != null)
                    {
                        field.Value = value;
                        field.LastModified = DateTime.Now;
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"FormProcessor: Error updating field value - {ex.Message}");
            }
        }
        #endregion

        #region Private Methods

        private void InitializeDefaultValidationRules()
        {
            // Initialize common validation patterns
        }

        private TextBlock CreateFormTitle(DOMNode formNode)
        {
            var titleNode = formNode.Children.FirstOrDefault(c => c.TagName?.ToLower() == "h1" || 
                                                                 c.TagName?.ToLower() == "h2" || 
                                                                 c.TagName?.ToLower() == "legend");
            
            if (titleNode != null && !string.IsNullOrEmpty(titleNode.TextContent))
            {
                return new TextBlock
                {
                    Text = titleNode.TextContent,
                    FontSize = 20,
                    FontWeight = Windows.UI.Text.FontWeights.Bold,
                    Margin = new Thickness(0, 0, 0, 20),
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 32, 33, 36))
                };
            }
            
            return null;
        }

        private void ProcessFormFields(DOMNode formNode, StackPanel formPanel, FormData formData)
        {
            ProcessFormFieldsRecursive(formNode, formPanel, formData);
        }

        private void ProcessFormFieldsRecursive(DOMNode node, StackPanel formPanel, FormData formData)
        {
            if (node.TagName?.ToLower() == "input")
            {
                var inputElement = CreateInputField(node, formData);
                if (inputElement != null)
                    formPanel.Children.Add(inputElement);
            }
            else if (node.TagName?.ToLower() == "textarea")
            {
                var textAreaElement = CreateTextAreaField(node, formData);
                if (textAreaElement != null)
                    formPanel.Children.Add(textAreaElement);
            }
            else if (node.TagName?.ToLower() == "select")
            {
                var selectElement = CreateSelectField(node, formData);
                if (selectElement != null)
                    formPanel.Children.Add(selectElement);
            }
            else if (node.TagName?.ToLower() == "button" && 
                     node.Attributes.ContainsKey("type") && 
                     node.Attributes["type"].ToLower() == "submit")
            {
                var submitButton = CreateSubmitButtonFromNode(node, formData);
                if (submitButton != null)
                {
                    formPanel.Children.Add(submitButton);
                    formData.HasSubmitButton = true;
                }
            }
            else if (node.TagName?.ToLower() == "label")
            {
                var labelElement = CreateLabel(node);
                if (labelElement != null)
                    formPanel.Children.Add(labelElement);
            }

            // Process child nodes
            foreach (var child in node.Children)
            {
                ProcessFormFieldsRecursive(child, formPanel, formData);
            }
        }

        private FrameworkElement CreateInputField(DOMNode inputNode, FormData formData)
        {
            try
            {
                var fieldContainer = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 8, 0, 8) };
                
                var type = inputNode.Attributes.ContainsKey("type") ? inputNode.Attributes["type"].ToLower() : "text";
                var name = inputNode.Attributes.ContainsKey("name") ? inputNode.Attributes["name"] : "";
                var placeholder = inputNode.Attributes.ContainsKey("placeholder") ? inputNode.Attributes["placeholder"] : "";
                var required = inputNode.Attributes.ContainsKey("required");
                var value = inputNode.Attributes.ContainsKey("value") ? inputNode.Attributes["value"] : "";

                // Create label if needed
                if (!string.IsNullOrEmpty(placeholder) || !string.IsNullOrEmpty(name))
                {
                    var label = new TextBlock
                    {
                        Text = !string.IsNullOrEmpty(placeholder) ? placeholder : name,
                        FontSize = 14,
                        Margin = new Thickness(0, 0, 0, 4),
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 95, 99, 104))
                    };
                    if (required)
                        label.Text += " *";
                    fieldContainer.Children.Add(label);
                }

                FrameworkElement inputControl = null;

                switch (type)
                {
                    case "text":
                    case "email":
                    case "url":
                    case "tel":
                    case "search":
                        inputControl = new TextBox
                        {
                            PlaceholderText = placeholder,
                            Text = value,
                            Padding = new Thickness(12, 8, 12, 8),
                            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 218, 220, 224)),
                            BorderThickness = new Thickness(1),
                            Background = new SolidColorBrush(Colors.White)
                        };
                        break;
                    
                    case "password":
                        inputControl = new PasswordBox
                        {
                            PlaceholderText = placeholder,
                            Password = value,
                            Padding = new Thickness(12, 8, 12, 8),
                            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 218, 220, 224)),
                            BorderThickness = new Thickness(1),
                            Background = new SolidColorBrush(Colors.White)
                        };
                        break;
                    
                    case "number":
                        inputControl = new TextBox
                        {
                            PlaceholderText = placeholder,
                            Text = value,
                            Padding = new Thickness(12, 8, 12, 8),
                            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 218, 220, 224)),
                            BorderThickness = new Thickness(1),
                            Background = new SolidColorBrush(Colors.White)
                            // InputScope not available in Windows Phone 8.1
                        };
                        break;
                    
                    case "checkbox":
                        inputControl = new CheckBox
                        {
                            Content = placeholder,
                            IsChecked = inputNode.Attributes.ContainsKey("checked")
                        };
                        break;
                    
                    case "radio":
                        inputControl = new RadioButton
                        {
                            Content = placeholder,
                            IsChecked = inputNode.Attributes.ContainsKey("checked")
                        };
                        break;
                    
                    case "submit":
                        inputControl = new Button
                        {
                            Content = !string.IsNullOrEmpty(value) ? value : "Submit",
                            Background = new SolidColorBrush(Color.FromArgb(255, 26, 115, 232)),
                            Foreground = new SolidColorBrush(Colors.White),
                            Padding = new Thickness(16, 10, 16, 10),
                            BorderThickness = new Thickness(0)
                        };
                        ((Button)inputControl).Click += (s, e) => SubmitForm(formData.FormId);
                        formData.HasSubmitButton = true;
                        break;
                }

                if (inputControl != null)
                {
                    fieldContainer.Children.Add(inputControl);
                    
                    // Add to form data
                    var field = new FormField
                    {
                        Name = name,
                        Type = type,
                        Value = value,
                        IsRequired = required,
                        Element = inputControl
                    };
                    formData.Fields.Add(field);
                    
                    // Wire up value change events
                    WireUpValueChangeEvents(inputControl, field, formData.FormId);
                }

                return fieldContainer;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"FormProcessor: Error creating input field - {ex.Message}");
                return null;
            }
        }

        private FrameworkElement CreateTextAreaField(DOMNode textAreaNode, FormData formData)
        {
            try
            {
                var name = textAreaNode.Attributes.ContainsKey("name") ? textAreaNode.Attributes["name"] : "";
                var placeholder = textAreaNode.Attributes.ContainsKey("placeholder") ? textAreaNode.Attributes["placeholder"] : "";
                var required = textAreaNode.Attributes.ContainsKey("required");
                var value = textAreaNode.TextContent;

                var textBox = new TextBox
                {
                    PlaceholderText = placeholder,
                    Text = value,
                    Padding = new Thickness(12, 8, 12, 8),
                    Margin = new Thickness(0, 8, 0, 8),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(255, 218, 220, 224)),
                    BorderThickness = new Thickness(1),
                    Background = new SolidColorBrush(Colors.White),
                    AcceptsReturn = true,
                    TextWrapping = TextWrapping.Wrap,
                    Height = 100
                };

                var field = new FormField
                {
                    Name = name,
                    Type = "textarea",
                    Value = value,
                    IsRequired = required,
                    Element = textBox
                };
                formData.Fields.Add(field);
                
                WireUpValueChangeEvents(textBox, field, formData.FormId);

                return textBox;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"FormProcessor: Error creating textarea field - {ex.Message}");
                return null;
            }
        }

        private FrameworkElement CreateSelectField(DOMNode selectNode, FormData formData)
        {
            try
            {
                var name = selectNode.Attributes.ContainsKey("name") ? selectNode.Attributes["name"] : "";
                var required = selectNode.Attributes.ContainsKey("required");

                var comboBox = new ComboBox
                {
                    Padding = new Thickness(12, 8, 12, 8),
                    Margin = new Thickness(0, 8, 0, 8),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(255, 218, 220, 224)),
                    BorderThickness = new Thickness(1),
                    Background = new SolidColorBrush(Colors.White)
                };

                // Process option elements
                foreach (var child in selectNode.Children.Where(c => c.TagName?.ToLower() == "option"))
                {
                    var optionValue = child.Attributes.ContainsKey("value") ? child.Attributes["value"] : child.TextContent;
                    var optionText = child.TextContent;
                    var isSelected = child.Attributes.ContainsKey("selected");

                    var item = new ComboBoxItem
                    {
                        Content = optionText,
                        Tag = optionValue
                    };

                    comboBox.Items.Add(item);

                    if (isSelected)
                        comboBox.SelectedItem = item;
                }

                var field = new FormField
                {
                    Name = name,
                    Type = "select",
                    Value = comboBox.SelectedItem?.ToString() ?? "",
                    IsRequired = required,
                    Element = comboBox
                };
                formData.Fields.Add(field);
                
                WireUpValueChangeEvents(comboBox, field, formData.FormId);

                return comboBox;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"FormProcessor: Error creating select field - {ex.Message}");
                return null;
            }
        }

        private FrameworkElement CreateSubmitButton(FormData formData)
        {
            var button = new Button
            {
                Content = "Submit",
                Background = new SolidColorBrush(Color.FromArgb(255, 26, 115, 232)),
                Foreground = new SolidColorBrush(Colors.White),
                Padding = new Thickness(16, 12, 16, 12),
                Margin = new Thickness(0, 16, 0, 0),
                BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            button.Click += (s, e) => SubmitForm(formData.FormId);
            return button;
        }

        private FrameworkElement CreateSubmitButtonFromNode(DOMNode buttonNode, FormData formData)
        {
            var text = buttonNode.TextContent;
            if (string.IsNullOrEmpty(text))
                text = "Submit";

            var button = new Button
            {
                Content = text,
                Background = new SolidColorBrush(Color.FromArgb(255, 26, 115, 232)),
                Foreground = new SolidColorBrush(Colors.White),
                Padding = new Thickness(16, 12, 16, 12),
                Margin = new Thickness(0, 16, 0, 0),
                BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            button.Click += (s, e) => SubmitForm(formData.FormId);
            return button;
        }

        private FrameworkElement CreateLabel(DOMNode labelNode)
        {
            return new TextBlock
            {
                Text = labelNode.TextContent,
                FontSize = 14,
                Margin = new Thickness(0, 8, 0, 4),
                Foreground = new SolidColorBrush(Color.FromArgb(255, 32, 33, 36))
            };
        }

        private void ApplyFormStyling(StackPanel formPanel)
        {
            formPanel.Background = new SolidColorBrush(Colors.White);
            formPanel.Margin = new Thickness(20);
            formPanel.Margin = new Thickness(16);
        }

        private StackPanel CreateErrorForm(string errorMessage)
        {
            var errorPanel = new StackPanel();
            errorPanel.Children.Add(new TextBlock
            {
                Text = errorMessage,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 217, 48, 37)),
                FontSize = 14,
                TextWrapping = TextWrapping.Wrap
            });
            return errorPanel;
        }

        private void WireUpValueChangeEvents(FrameworkElement element, FormField field, string formId)
        {
            try
            {
                if (element is TextBox)
                {
                    var textBox = (TextBox)element;
                    textBox.TextChanged += (s, e) => UpdateFieldValue(formId, field.Name, textBox.Text);
                }
                else if (element is PasswordBox)
                {
                    var passwordBox = (PasswordBox)element;
                    passwordBox.PasswordChanged += (s, e) => UpdateFieldValue(formId, field.Name, passwordBox.Password);
                }
                else if (element is CheckBox)
                {
                    var checkBox = (CheckBox)element;
                    checkBox.Checked += (s, e) => UpdateFieldValue(formId, field.Name, "true");
                    checkBox.Unchecked += (s, e) => UpdateFieldValue(formId, field.Name, "false");
                }
                else if (element is RadioButton)
                {
                    var radioButton = (RadioButton)element;
                    radioButton.Checked += (s, e) => UpdateFieldValue(formId, field.Name, "true");
                    radioButton.Unchecked += (s, e) => UpdateFieldValue(formId, field.Name, "false");
                }
                else if (element is ComboBox)
                {
                    var comboBox = (ComboBox)element;
                    comboBox.SelectionChanged += (s, e) => 
                    {
                        var selectedItem = comboBox.SelectedItem as ComboBoxItem;
                        UpdateFieldValue(formId, field.Name, selectedItem != null && selectedItem.Tag != null ? selectedItem.Tag.ToString() : "");
                    };
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"FormProcessor: Error wiring up events - {ex.Message}");
            }
        }

        private async Task<FormSubmissionResult> SubmitFormToServer(FormData formData)
        {
            var result = new FormSubmissionResult();
            
            try
            {
                var formContent = new StringBuilder();
                foreach (var field in formData.Fields)
                {
                    if (!string.IsNullOrEmpty(field.Name) && !string.IsNullOrEmpty(field.Value))
                    {
                        formContent.Append($"{field.Name}={Uri.EscapeDataString(field.Value)}&");
                    }
                }

                var contentString = formContent.ToString().TrimEnd('&');
                var content = new HttpStringContent(contentString);

                HttpResponseMessage response;
                if (formData.Method == "POST")
                {
                    response = await _httpClient.PostAsync(new Uri(formData.Action), content);
                }
                else
                {
                    var url = $"{formData.Action}?{contentString}";
                    response = await _httpClient.GetAsync(new Uri(url));
                }

                result.Success = response.IsSuccessStatusCode;
                result.ResponseContent = await response.Content.ReadAsStringAsync();
                result.StatusCode = (int)response.StatusCode;
                
                return result;
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorMessage = $"Network error: {ex.Message}";
                return result;
            }
        }

        private FormSubmissionResult ProcessFormLocally(FormData formData)
        {
            var result = new FormSubmissionResult
            {
                Success = true,
                ResponseContent = "Form processed locally"
            };

            // Store form data for local processing
            System.Diagnostics.Debug.WriteLine($"FormProcessor: Processing form {formData.FormId} locally");
            foreach (var field in formData.Fields)
            {
                System.Diagnostics.Debug.WriteLine($"  {field.Name}: {field.Value}");
            }

            return result;
        }

        private bool IsValidEmail(string email)
        {
            try
            {
                var emailPattern = @"^[^@\s]+@[^@\s]+\.[^@\s]+$";
                return Regex.IsMatch(email, emailPattern);
            }
            catch
            {
                return false;
            }
        }

        private bool IsValidPhone(string phone)
        {
            try
            {
                var phonePattern = @"^[\+]?[\d\s\-\(\)]{7,}$";
                return Regex.IsMatch(phone, phonePattern);
            }
            catch
            {
                return false;
            }
        }

        private bool IsValidUrl(string url)
        {
            try
            {
                Uri result;
                return Uri.TryCreate(url, UriKind.Absolute, out result);
            }
            catch
            {
                return false;
            }
        }
        #endregion
    }

    #region Supporting Classes

    public class FormData
    {
        public string FormId { get; set; }
        public string Action { get; set; }
        public string Method { get; set; } = "GET";
        public List<FormField> Fields { get; set; } = new List<FormField>();
        public bool HasSubmitButton { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.Now;
    }

    public class FormField
    {
        public string Name { get; set; }
        public string Type { get; set; }
        public string Value { get; set; }
        public bool IsRequired { get; set; }
        public FrameworkElement Element { get; set; }
        public DateTime LastModified { get; set; } = DateTime.Now;
    }

    public class FormValidationRules
    {
        public Dictionary<string, string> FieldPatterns { get; set; } = new Dictionary<string, string>();
        public Dictionary<string, string> CustomValidators { get; set; } = new Dictionary<string, string>();
    }

    public class FormValidationResult
    {
        public bool IsValid { get; set; }
        public List<string> Errors { get; set; } = new List<string>();
        public string ErrorMessage { get; set; }
    }

    public class FormSubmissionResult
    {
        public bool Success { get; set; }
        public string ResponseContent { get; set; }
        public string ErrorMessage { get; set; }
        public int StatusCode { get; set; }
    }

    public class FormSubmissionEventArgs : EventArgs
    {
        public FormData FormData { get; set; }
        public FormSubmissionResult Result { get; set; }
    }

    public class FormValidationEventArgs : EventArgs
    {
        public string FormId { get; set; }
        public FormValidationResult ValidationResult { get; set; }
    }

    #endregion
}