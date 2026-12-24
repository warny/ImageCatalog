using ImageCatalog.Ollama;
using ImageCatalog.Wpf.Infrastructure;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ImageCatalog.Wpf.Features.StatusBar;

/// <summary>Virtualizes request navigation and renders only the selected exchange at most eight times per second.</summary>
public partial class ConversationWindow : Window
{
    private readonly DispatcherTimer timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(125) };
    private readonly Func<Conversation?> current;
    private Conversation? session;
    private Conversation.Entry[] entries = [];
    private Exchange? shown;
    private bool showingThinking;
    private readonly HashSet<Guid> folded = new();
    private (string Path, string Text)[] results = [];

    /// <summary>Keeps the selected path explicit, including offline and simulated results.</summary>
    private void SelectResult(object sender, SelectionChangedEventArgs args) =>
        Publication.Text = Files.SelectedIndex is int index && index >= 0 && index < results.Length ? results[index].Text : "";

    /// <summary>Links an accepted request by its exact path, never by display name or completion order.</summary>
    private void ShowResults(bool changed)
    {
        var next = session?.Results() ?? [];
        if (!changed && results.SequenceEqual(next)) return;
        var prior = Files.SelectedItem as string;
        results = next;
        Files.ItemsSource = results.Select(r => r.Path).ToArray();
        Files.SelectedItem = shown?.State == ExchangeState.Accepted ? shown.Subject : null;
        if (shown == null) Files.SelectedItem = prior;
        if (shown == null && Files.SelectedIndex < 0) Files.SelectedIndex = results.Length - 1;
        if (Files.SelectedIndex < 0) Publication.Text = "Aucun résultat associé à cette tentative.";
    }
    private bool following = true, updating;

    /// <summary>Polls without subscribing the inference workers to any WPF object.</summary>
    internal ConversationWindow(Func<Conversation?> current)
    {
        InitializeComponent();
        this.current = current;
        timer.Tick += (_, _) => Render();
        Closed += (_, _) => timer.Stop();
        timer.Start();
        Render();
    }

    /// <summary>Refreshes the list on membership changes and follows only the selected stream.</summary>
    private void Render()
    {
        var next = current();
        if (next != session) { session = next; following = true; shown = null; }
        RefreshRequests();
        Notice.Text = entries.Length == 0 ? "Aucun appel Ollama dans cet historique · aucune nouvelle inférence visible." :
            $"{entries.Length} échanges · {session?.Removed} retirés · Données personnelles possibles, vérifier avant de copier.";
        int index = Requests.SelectedIndex;
        if (index < 0)
        {
            ClearExchange();
            return;
        }
        var item = entries[index];
        RememberFolding();
        bool changed = false;
        bool show = ShowThoughts.IsChecked == true;
        if (shown?.Id != item.Id || shown.Revision != item.Revision || show != showingThinking)
        {
            showingThinking = show;
            var row = item.Read(show);
            changed = row.Id != shown?.Id || row.State != shown?.State;
            ShowExchange(row);
        }
        bool visible = show && shown!.Thinking.Length != 0;
        ThoughtPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        string displayed = visible && ThoughtPanel.IsExpanded ? shown!.Thinking : "";
        if (ThoughtText.Text != displayed) ThoughtText.Text = displayed;
        ShowResults(changed);
        Meta.Text = Header(shown!);
    }

    /// <summary>Replaces the request list only when its membership changes.</summary>
    private void RefreshRequests()
    {
        var snapshot = session?.Snapshot() ?? [];
        if (entries.SequenceEqual(snapshot)) return;
        folded.RemoveWhere(id => !snapshot.Any(entry => entry.Id == id));
        updating = true;
        entries = snapshot;
        Requests.ItemsSource = entries.Select(e =>
        {
            var info = e.Read(false);
            return $"{info.Start:HH:mm:ss} · {info.Phase} · essai {info.Attempt}\n{info.Subject}";
        }).ToArray();
        int prior = Array.FindIndex(entries, e => e.Id == shown?.Id);
        Requests.SelectedIndex = following || prior < 0 ? entries.Length - 1 : prior;
        if (Requests.SelectedItem != null && following) Requests.ScrollIntoView(Requests.SelectedItem);
        updating = false;
    }

    /// <summary>Empties the details when no request is selected.</summary>
    private void ClearExchange()
    {
        shown = null;
        ThoughtPanel.Visibility = Visibility.Collapsed;
        ThoughtText.Clear();
        ShowResults(false);
        Prompt.Text = Raw.Text = Validated.Text = Resolved.Text = Reason.Text = Meta.Text = Sent.Text = Received.Text = "";
        Details.IsEnabled = false;
    }

    /// <summary>Remembers whether the user folded the visible thinking of the current exchange.</summary>
    private void RememberFolding()
    {
        if (shown == null || !ThoughtPanel.IsVisible) return;
        if (ThoughtPanel.IsExpanded) folded.Remove(shown.Id);
        else folded.Add(shown.Id);
    }

    /// <summary>Displays a new revision and appends only the text received since the previous one.</summary>
    private void ShowExchange(Exchange row)
    {
        if (row.Id != shown?.Id)
        {
            ThoughtPanel.IsExpanded = !folded.Contains(row.Id);
            Prompt.Text = row.Prompt;
            Sent.Text = $"Demande · {row.Start:HH:mm:ss} · {row.Images}";
            Raw.Text = "";
        }
        if (row.Raw.StartsWith(Raw.Text, StringComparison.Ordinal)) Raw.AppendText(row.Raw[Raw.Text.Length..]);
        else Raw.Text = row.Raw;
        shown = row;
        Validated.Text = row.Validated;
        Resolved.Text = row.Resolved;
        Reason.Text = row.Reason;
        Details.IsEnabled = row.Diagnostic is FailureDetails;
        Received.Text = $"Réponse brute · {Label(row.State)} {row.End:HH:mm:ss}";
        if (following) Flow.ScrollToEnd();
    }

    /// <summary>Formats the duration for both running and finished attempts.</summary>
    private static string Header(Exchange row) =>
        $"{row.Subject} · {row.Phase} · {row.Model} · réflexion demandée : {Thinking.Label(row.RequestedThink)} · essai {row.Attempt} · {((row.End ?? DateTimeOffset.Now) - row.Start).TotalSeconds:F1} s · {Label(row.State)}";

    /// <summary>Translates the transport lifecycle for the local viewer.</summary>
    private static string Label(ExchangeState state) => state switch
    {
        ExchangeState.Preparing => "Préparation", ExchangeState.Sent => "Envoi", ExchangeState.Waiting => "Attente",
        ExchangeState.Receiving => "Génération", ExchangeState.Validating => "Validation",
        ExchangeState.Accepted => "Acceptée", ExchangeState.Rejected => "Rejetée", ExchangeState.Retrying => "Nouvel essai",
        ExchangeState.Cancelled => "Annulée", _ => "Échec"
    };

    /// <summary>Freezes navigation when the user selects an older exchange.</summary>
    private void SelectRequest(object sender, SelectionChangedEventArgs args)
    {
        if (updating) return;
        following = false;
        Render();
        Flow.ScrollToTop();
    }

    /// <summary>Stops automatic scrolling on manual upward navigation.</summary>
    private void OnScroll(object sender, ScrollChangedEventArgs args)
    {
        if (args.VerticalChange < 0 && args.ExtentHeightChange == 0) following = false;
    }

    /// <summary>Returns to the most recently started exchange.</summary>
    private void Follow(object sender, RoutedEventArgs args)
    {
        updating = following = true;
        Requests.SelectedIndex = entries.Length - 1;
        updating = false;
        Render();
        if (Requests.SelectedItem != null) Requests.ScrollIntoView(Requests.SelectedItem);
        Flow.ScrollToEnd();
    }

    /// <summary>Displays the original request's error even when another error has followed.</summary>
    private void ShowFailure(object sender, RoutedEventArgs args)
    {
        if (shown?.Diagnostic is FailureDetails error) new FailureWindow([error]) { Owner = this }.Show();
    }

    /// <summary>Formats a redacted exchange for explicit export.</summary>
    private static string Format(Exchange e) =>
        $"{e.Start:O} · {e.Session} · {e.Id}\n{Header(e)} · {e.Images}\n{e.Prompt}\n\nRéponse brute\n{e.Raw}\n{e.Reason}\nValidation\n{e.Validated}\nRendu\n{e.Resolved}";

    /// <summary>Copies only the explicitly chosen part of the current session.</summary>
    private void Copy(object sender, RoutedEventArgs args)
    {
        if (shown == null) return;
        string text = (((Button)sender).Tag as string) switch
        {
            "request" => shown.Prompt, "reply" => shown.Raw,
            "all" => string.Join("\n\n", entries.Select(e => Format(e.Read(false)))), _ => Format(shown)
        };
        try { if (text.Length > 0) Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.ExternalException) { MessageBox.Show(this, "Presse-papiers indisponible."); }
    }

    /// <summary>Clears the retained exchanges without cancelling active workers.</summary>
    private void Clear(object sender, RoutedEventArgs args) { session?.Clear(); Render(); }
}
