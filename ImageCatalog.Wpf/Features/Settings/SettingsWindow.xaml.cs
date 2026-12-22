using System.Net.Http;
using System.Windows.Controls;
using ImageCatalog.Core;
using ImageCatalog.Ollama;
using System.ComponentModel;
using System.Windows;

namespace ImageCatalog.Wpf.Features.Settings;

/// <summary>Hosts the modal preferences editor.</summary>
public partial class SettingsWindow : Window
{
    private readonly SettingsEditor editor;
    private bool saved;

    /// <summary>Connects the editor to the modal lifetime.</summary>
    public SettingsWindow(SettingsEditor editor)
    {
        this.editor = editor;
        InitializeComponent();
        DataContext = editor;
        editor.Saved += OnSaved;
        Loaded += RefreshModels;
        UrlBox.TextChanged += ClearModels;
    }

    private CancellationTokenSource? loading;

    /// <summary>Removes stale suggestions without changing the editable model tag.</summary>
    private void ClearModels(object sender, TextChangedEventArgs e)
    {
        loading?.Cancel();
        SetModels([]);
        ModelStatus.Text = "Actualisez la liste pour cette adresse.";
    }

    /// <summary>Preserves the draft even when WPF clears the previous selection.</summary>
    private void SetModels(string[] tags)
    {
        string draft = ModelBox.Text;
        ModelBox.ItemsSource = tags;
        ModelBox.SetCurrentValue(ComboBox.TextProperty, draft);
    }

    /// <summary>Loads tags for the current endpoint and ignores superseded requests.</summary>
    private async void RefreshModels(object sender, RoutedEventArgs e)
    {
        loading?.Cancel();
        using var request = new CancellationTokenSource();
        loading = request;
        ModelStatus.Text = "Recherche des modèles…";
        try
        {
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                BaseAddress = AnalysisDefaults.ValidateEndpoint(editor.Url.Trim(), AnalysisDefaults.Naming,
                    AnalysisDefaults.TimeoutSeconds, AnalysisDefaults.ContextWindow),
                Timeout = TimeSpan.FromSeconds(10)
            };
            var tags = await OllamaModels.ListAsync(client, request.Token);
            if (request.IsCancellationRequested) return;
            SetModels(tags);
            ModelStatus.Text = tags.Length == 0 ? "Aucun modèle installé." : "";
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or
            System.Text.Json.JsonException or ArgumentException or NotSupportedException)
        {
            if (!request.IsCancellationRequested)
                ModelStatus.Text = "Liste indisponible. Vérifiez l’adresse ou saisissez le modèle.";
        }
        finally
        {
            if (loading == request) loading = null;
        }
    }

    /// <summary>Restores all three prompt drafts without saving other edits.</summary>
    private void ResetAllPrompts(object sender, RoutedEventArgs e) => editor.ResetAllPrompts();

    /// <summary>Restores one editable introduction.</summary>
    private void ResetPrompt(object sender, RoutedEventArgs e) =>
        editor.ResetPrompt((string)((Button)sender).Tag);

    /// <summary>Selects a local ONNX path without opening an inference session.</summary>
    private void BrowseSFaceModel(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Modèle ONNX (*.onnx)|*.onnx", CheckFileExists = true };
        if (dialog.ShowDialog(this) == true) editor.SelectSFaceModel(dialog.FileName);
    }

    /// <summary>Keeps the dialog open until an active preference write finishes.</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = !editor.CanEdit && !saved;
        base.OnClosing(e);
    }

    /// <summary>Detaches the dialog from the editor on close.</summary>
    protected override void OnClosed(EventArgs e)
    {
        loading?.Cancel();
        editor.Saved -= OnSaved;
        base.OnClosed(e);
    }

    /// <summary>Closes the modal dialog with a successful result.</summary>
    private void OnSaved(object? sender, EventArgs e)
    {
        saved = true;
        DialogResult = true;
    }
}


/// <summary>Adapts the WPF settings window to the dialog contract.</summary>
public sealed class WindowsSettingsDialog : ISettingsDialog
{
    /// <inheritdoc />
    public bool Edit(SettingsEditor editor)
    {
        var window = new SettingsWindow(editor) { Owner = Application.Current.MainWindow };
        return window.ShowDialog() == true;
    }
}
