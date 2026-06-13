using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Spotlight.Core.Settings;

namespace Spotlight.App.Views;

/// <summary>
/// Modal settings editor. Validates with
/// <see cref="SettingsValidator.Validate"/> before saving and shows errors
/// inline. The API key is only ever read from / written to a
/// <see cref="PasswordBox"/> — never logged or shown in plaintext.
/// </summary>
public sealed partial class SettingsFlyout : ContentDialog
{
    private readonly SettingsModel _current;

    /// <summary>The validated model the caller should persist. Null until a successful save.</summary>
    public SettingsModel? Result { get; private set; }

    public SettingsFlyout(SettingsModel current)
    {
        InitializeComponent();
        _current = current;

        // Seed fields from the live model.
        ApiKeyBox.Password = current.ApiKey;
        BaseUrlBox.Text = string.IsNullOrWhiteSpace(current.BaseUrl) ? SettingsModel.DefaultBaseUrl : current.BaseUrl;
        ModelBox.Text = string.IsNullOrWhiteSpace(current.Model) ? SettingsModel.DefaultModel : current.Model;
        HotkeyBox.Text = string.IsNullOrWhiteSpace(current.Hotkey) ? SettingsModel.DefaultHotkey : current.Hotkey;

        PrimaryButtonClick += OnSaveRequested;
    }

    private void OnSaveRequested(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var candidate = new SettingsModel
        {
            ApiKey = ApiKeyBox.Password,
            BaseUrl = BaseUrlBox.Text.Trim(),
            Model = ModelBox.Text.Trim(),
            Hotkey = HotkeyBox.Text.Trim(),
        };

        SettingsValidationResult validation = SettingsValidator.Validate(candidate);
        if (!validation.IsValid)
        {
            // Keep the dialog open and surface the messages inline.
            args.Cancel = true;
            ErrorText.Text = string.Join("\n", validation.Errors);
            ErrorPanel.Visibility = Visibility.Visible;
            return;
        }

        Result = candidate;
    }
}
