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
        DisplayLevels(ThinkingCapabilities.Unknown);
        DisplayReduction(ThinkingCapabilities.Unknown);
        ReductionModel.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler(ModelChanged));
        Loaded += RefreshModels;
        ModelBox.SelectionChanged += (_, _) => { if (IsLoaded && !listing) Probe(false); };
        ModelBox.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler(ModelChanged));
        UrlBox.TextChanged += ClearModels;
    }

    private CancellationTokenSource? loading;
    private static readonly ThinkingCatalog Catalog = new();
    private CancellationTokenSource? probing;
    private CancellationTokenSource? reductionProbe;
    private bool listing;
    private bool filling;
    private ThinkingCapabilities reductionLevels = ThinkingCapabilities.Unknown;
    private ThinkingCapabilities levels = ThinkingCapabilities.Unknown;

    /// <summary>Only commits an explicit choice, including when a previous value is unavailable.</summary>
    private void SelectThinking(object sender, SelectionChangedEventArgs args)
    {
        if (filling || ThinkBox.SelectedValue is not string value) return;
        editor.Think = value;
        DescribeReduction();
        DescribeLevels();
    }

    /// <summary>Leaves unsupported preferences visibly unselected instead of substituting a value.</summary>
    private void DisplayLevels(ThinkingCapabilities supported)
    {
        levels = supported;
        filling = true;
        ThinkBox.ItemsSource = levels.Values.Select(v => new KeyValuePair<string, string>(v, Thinking.Label(v))).ToArray();
        ThinkBox.SelectedValue = editor.Think;
        filling = false;
        DescribeLevels();
    }

    /// <summary>Distinguishes unknown capabilities from advertised restrictions.</summary>
    private void DescribeLevels()
    {
        string note = !levels.Detailed ? (levels.Advertised ? "Réflexion annoncée, niveaux non précisés." :
            "Capacités non vérifiées. Les commandes simples peuvent être refusées.") :
            !levels.Values.Contains("false") ? "Le modèle ne propose pas de désactivation." :
            !levels.Advertised ? "Ce modèle ne prend pas en charge la réflexion." : "";
        if (levels.Default != null) note += $" Par défaut : {Thinking.Label(levels.Default)}.";
        if (!levels.Values.Contains(editor.Think))
            note += $" Niveau conservé ({Thinking.Label(editor.Think)}) non proposé. Choisissez un niveau compatible.";
        ThinkStatus.Text = note.Trim();
    }

    /// <summary>Preserves the independent level even when a server cannot advertise it.</summary>
    private void DisplayReduction(ThinkingCapabilities supported)
    {
        filling = true;
        ReductionThink.ItemsSource = supported.Values.Select(v => new KeyValuePair<string, string>(v, Thinking.Label(v)))
            .Prepend(new("", "Comme pour l’analyse")).ToArray();
        ReductionThink.SelectedValue = editor.ConsolidationThink;
        filling = false;
        reductionLevels = supported;
        DescribeReduction();
    }

    /// <summary>Changes only the text model's requested level.</summary>
    private void SelectReduction(object sender, SelectionChangedEventArgs args)
    {
        if (filling || ReductionThink.SelectedValue is not string value) return;
        editor.ConsolidationThink = value;
        DescribeReduction();
    }

    /// <summary>Rechecks inheritance on changes to either model or level.</summary>
    private void DescribeReduction() =>
        ReductionStatus.Text = reductionLevels.ReductionWarning(editor.Think, editor.ConsolidationThink);

    /// <summary>Debounces edits of the model name.</summary>
    private void ModelChanged(object sender, TextChangedEventArgs args)
    {
        if (IsLoaded && !listing) Probe(false, ReferenceEquals(sender, ReductionModel));
    }

    /// <summary>Discards out-of-date discoveries when the endpoint, model or dialog changes.</summary>
    private async void Probe(bool refresh, bool reduction = false)
    {
        if (reduction) reductionProbe?.Cancel();
        else
        {
            probing?.Cancel();
            Probe(refresh, true);
        }
        using var request = new CancellationTokenSource();
        if (reduction) { reductionProbe = request; DisplayReduction(ThinkingCapabilities.Unknown); }
        else { probing = request; DisplayLevels(ThinkingCapabilities.Unknown); }
        try
        {
            await Task.Delay(350, request.Token);
            string tag = (reduction ? ReductionModel : ModelBox).Text.Trim();
            if (reduction && tag.Length == 0) { DisplayReduction(levels); return; }
            if (tag.Length == 0) return;
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                BaseAddress = AnalysisDefaults.ValidateEndpoint(editor.Url.Trim(), AnalysisDefaults.Naming,
                    AnalysisDefaults.TimeoutSeconds, AnalysisDefaults.ContextWindow),
                Timeout = TimeSpan.FromSeconds(10)
            };
            var result = await Catalog.GetAsync(client, tag, refresh, request.Token);
            if (request.IsCancellationRequested) return;
            if (reduction) DisplayReduction(result);
            else
            {
                DisplayLevels(result);
                if (string.IsNullOrWhiteSpace(ReductionModel.Text)) DisplayReduction(result);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or
            System.Text.Json.JsonException or ArgumentException or NotSupportedException or System.IO.IOException)
        {
            // Older servers can still accept chat requests without metadata.
        }
        finally
        {
            if (reductionProbe == request) reductionProbe = null;
            if (probing == request) probing = null;
        }
    }

    /// <summary>Removes stale suggestions without changing the editable model tag.</summary>
    private void ClearModels(object sender, TextChangedEventArgs e)
    {
        loading?.Cancel();
        probing?.Cancel();
        listing = true;
        reductionProbe?.Cancel();
        DisplayReduction(ThinkingCapabilities.Unknown);
        SetModels([]);
        listing = false;
        DisplayLevels(ThinkingCapabilities.Unknown);
        ModelStatus.Text = "Actualisez la liste pour cette adresse.";
    }

    /// <summary>Preserves the draft even when WPF clears the previous selection.</summary>
    private void SetModels(string[] tags)
    {
        string other = ReductionModel.Text;
        ReductionModel.ItemsSource = tags;
        ReductionModel.SetCurrentValue(ComboBox.TextProperty, other);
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
        probing?.Cancel();
        listing = true;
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
            if (loading == request)
            {
                loading = null;
                listing = false;
                if (!request.IsCancellationRequested) Probe(sender is Button);
            }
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
        probing?.Cancel();
        reductionProbe?.Cancel();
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
