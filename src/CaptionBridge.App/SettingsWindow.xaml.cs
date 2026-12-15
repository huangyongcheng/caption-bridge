using System;
using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using CaptionBridge.Core.Config;
using CaptionBridge.Core.Security;

namespace CaptionBridge.App;

/// <summary>Edits a copy of <see cref="AppConfig"/>; the caller applies it when the dialog returns true.</summary>
public partial class SettingsWindow : Window
{
    private readonly ConfigStore _store;
    private bool _removeKey;

    public AppConfig Result { get; }
    /// <summary>True when the API key was saved or removed.</summary>
    public bool KeyChanged { get; private set; }

    public SettingsWindow(AppConfig current, ConfigStore store)
    {
        InitializeComponent();
        Theme.Track(this);
        _store = store;
        Result = Clone(current);
        Load();
    }

    private static AppConfig Clone(AppConfig c) =>
        JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(c, ConfigStore.Json), ConfigStore.Json)!;

    private bool _removeHanziToken;

    private static bool SafeHas(string target)
    {
        try { return CredentialStore.Read(target) != null; }
        catch (Exception) { return false; }
    }

    private void OnClearHanziToken(object sender, RoutedEventArgs e)
    {
        _removeHanziToken = true;
        HanziToken.Clear();
        ClearHanziToken.IsEnabled = false;
        HanziStatus.Text = "The token will be removed when you click Save.";
    }

    private void Load()
    {
        var c = Result;
        var hasKey = SafeHasKey();
        KeyStatus.Text = hasKey
            ? "A key is saved in Windows Credential Manager. Type a new one to replace it."
            : Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") is { Length: > 0 }
                ? "No key saved here; using the ANTHROPIC_API_KEY environment variable."
                : "No key saved. Paste your Anthropic API key (it is stored in Windows Credential Manager, never in a file).";
        ClearKey.IsEnabled = hasKey;
        var hasToken = SafeHas(CredentialStore.HanzilingoTokenTarget);
        HanziStatus.Text = hasToken
            ? "A token is saved in Windows Credential Manager: words you add in Meetings → Learn English go to your Hanzilingo notebook."
            : "No token: added words are saved to a local file (_Vocabulary\\vocabulary.csv in the transcripts folder). " +
              "To send them to Hanzilingo, paste the token from hanzilingo.com → Settings → Extension.";
        ClearHanziToken.IsEnabled = hasToken;
        var theme = Theme.Normalize(c.Theme);
        foreach (System.Windows.Controls.ComboBoxItem item in ThemeBox.Items)
            if ((string)item.Tag == theme) ThemeBox.SelectedItem = item;
        Model.Text = c.Translator.Model;
        TranslateEnabled.IsChecked = c.Translator.Enabled;

        FontSizeSlider.Value = c.Overlay.FontSize;
        OpacitySlider.Value = c.Overlay.Opacity;
        ShowOriginal.IsChecked = c.Overlay.ShowOriginal;
        ClickThroughHotkey.Text = c.Overlay.ClickThroughHotkey;
        OverlayHotkey.Text = c.Overlay.ToggleOverlayHotkey;

        FinalizeSlider.Value = c.Reader.FinalizeDelayMs;

        SaveTranscript.IsChecked = c.Transcript.Enabled;
        TranscriptFolder.Text = c.Transcript.ResolveFolder();
    }

    private static bool SafeHasKey()
    {
        try { return CredentialStore.Read(CredentialStore.ApiKeyTarget) != null; }
        catch { return false; }
    }

    private void OnClearKey(object sender, RoutedEventArgs e)
    {
        _removeKey = true;
        ApiKey.Clear();
        ClearKey.IsEnabled = false;
        KeyStatus.Text = "The saved key will be removed when you click Save.";
    }

    private void OnBrowseTranscriptFolder(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Folder for meeting transcripts",
            UseDescriptionForTitle = true,
            InitialDirectory = TranscriptFolder.Text,
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK) TranscriptFolder.Text = dlg.SelectedPath;
    }

    private void OnEditSelectors(object sender, RoutedEventArgs e) => OpenForEdit(ConfigStore.SelectorsFile);
    private void OnEditGlossary(object sender, RoutedEventArgs e) => OpenForEdit(ConfigStore.GlossaryFile);

    private void OpenForEdit(string file)
    {
        var path = _store.EnsureUserCopy(file);
        Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = true });
        KeyStatus.Text = $"Editing {path}. Click Save here after saving the file to reload it.";
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var hotkeyError = ValidateHotkey(ClickThroughHotkey.Text) ?? ValidateHotkey(OverlayHotkey.Text);
        if (hotkeyError != null)
        {
            ShowError(hotkeyError);
            return;
        }

        try
        {
            var key = ApiKey.Password.Trim();
            if (key.Length > 0)
            {
                CredentialStore.Write(CredentialStore.ApiKeyTarget, key);
                KeyChanged = true;
            }
            else if (_removeKey)
            {
                CredentialStore.Delete(CredentialStore.ApiKeyTarget);
                KeyChanged = true;
            }
        }
        catch (Exception ex)
        {
            ShowError($"Could not save the API key to Credential Manager: {ex.Message}");
            return;
        }

        try
        {
            var token = HanziToken.Password.Trim();
            if (token.Length > 0) CredentialStore.Write(CredentialStore.HanzilingoTokenTarget, token);
            else if (_removeHanziToken) CredentialStore.Delete(CredentialStore.HanzilingoTokenTarget);
        }
        catch (Exception ex)
        {
            ShowError($"Could not save the Hanzilingo token to Credential Manager: {ex.Message}");
            return;
        }

        var c = Result;
        c.Theme = (ThemeBox.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag as string ?? Theme.FollowSystem;
        c.Translator.Model = string.IsNullOrWhiteSpace(Model.Text) ? "claude-haiku-5-5" : Model.Text.Trim();
        c.Translator.Enabled = TranslateEnabled.IsChecked == true;
        c.Overlay.FontSize = Math.Round(FontSizeSlider.Value);
        c.Overlay.Opacity = Math.Round(OpacitySlider.Value, 2);
        c.Overlay.ShowOriginal = ShowOriginal.IsChecked == true;
        c.Overlay.ClickThroughHotkey = ClickThroughHotkey.Text.Trim();
        c.Overlay.ToggleOverlayHotkey = OverlayHotkey.Text.Trim();
        c.Reader.FinalizeDelayMs = (int)FinalizeSlider.Value;
        c.Transcript.Enabled = SaveTranscript.IsChecked == true;
        var defaultFolder = new TranscriptOptions().ResolveFolder();
        c.Transcript.Folder = string.Equals(TranscriptFolder.Text.Trim(), defaultFolder, StringComparison.OrdinalIgnoreCase)
            ? "" : TranscriptFolder.Text.Trim();

        DialogResult = true;
    }

    private static string? ValidateHotkey(string text) =>
        string.IsNullOrWhiteSpace(text) || NativeMethods.TryParseHotkey(text, out _, out _)
            ? null
            : $"\"{text}\" is not a valid hotkey. Use a form like Ctrl+Alt+T (leave empty for none).";

    private void ShowError(string message)
    {
        Error.Text = message;
        Error.Visibility = Visibility.Visible;
    }
}
