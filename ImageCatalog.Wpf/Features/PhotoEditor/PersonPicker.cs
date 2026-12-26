using System.Windows;
using System.Windows.Controls;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.PhotoEditor;

/// <summary>Provides disambiguating labels and cached portraits without querying a recognition model.</summary>
internal sealed record PersonRow(EditPerson Person, string Detail)
{
    public string Name => Person.Name;
    public byte[]? Portrait => Person.Portrait;

    /// <summary>Separates homonyms even if the catalog contains no portrait or alias.</summary>
    internal static PersonRow[] Rows(PhotoEditSession session, IEnumerable<EditPerson> people) =>
        people.Select((p, i) => new PersonRow(p, $"{i + 1} · " +
            (session.Associated(p.Uri) ? "Photo" : "Catalogue") + (p.Pending ? " · nouvelle personne" : "") +
            (p.Detail.Length > 0 ? " · " + p.Detail : ""))).ToArray();
}

/// <summary>Shared search dialog for text insertion, association and region identification.</summary>
internal sealed class PersonPicker : Window
{
    private readonly PhotoEditSession? session;
    private readonly CatalogStore? store;
    private readonly TextBox query = new() { Padding = new(6) };
    private readonly CheckBox global = new() { Content = "Tout le catalogue", Margin = new(0, 10, 0, 10) };
    private readonly ListBox results = new();
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 6) };
    private CancellationTokenSource? active;
    public EditPerson? Choice { get; private set; }

    /// <summary>Builds a cancellable picker without persisting identity reservations.</summary>
    internal PersonPicker(Window owner, PhotoEditSession? session, bool catalog, bool identify, CatalogStore? store = null)
    {
        this.session = session;
        this.store = store;
        if (store != null) global.Visibility = Visibility.Collapsed;
        Owner = owner;
        Width = 480;
        Height = 535;
        Title = "Rechercher une personne";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        global.IsChecked = catalog;
        results.ItemTemplate = (DataTemplate)owner.FindResource("Identity");
        var panel = new DockPanel { Margin = new(16) };
        Content = panel;
        var top = new StackPanel();
        top.Children.Add(new Label { Content = "_Nom, prénom ou surnom", Target = query });
        top.Children.Add(query);
        top.Children.Add(global);
        DockPanel.SetDock(top, Dock.Top);
        panel.Children.Add(top);
        var actions = new WrapPanel();
        var cancel = new Button { Content = "Annuler", IsCancel = true, Padding = new(8) };
        var ok = new Button { Content = "Choisir", IsDefault = true, Padding = new(8), Margin = new(6, 0, 0, 0) };
        if (identify && session != null)
        {
            var create = new Button { Content = "Créer ce nom", Padding = new(8), Margin = new(0, 0, 8, 0) };
            create.Click += (_, _) =>
            {
                if (string.IsNullOrWhiteSpace(query.Text)) { query.Focus(); return; }
                Choice = session.Create(query.Text);
                DialogResult = true;
            };
            actions.Children.Add(create);
        }
        actions.Children.Add(cancel);
        actions.Children.Add(ok);
        DockPanel.SetDock(actions, Dock.Bottom);
        panel.Children.Add(actions);
        DockPanel.SetDock(message, Dock.Bottom);
        panel.Children.Add(message);
        panel.Children.Add(results);
        ok.Click += (_, _) => Accept();
        results.MouseDoubleClick += (_, _) => Accept();
        query.TextChanged += (_, _) => Search();
        global.Click += (_, _) => Search();
        Loaded += (_, _) => { query.Focus(); Search(); };
        Closed += (_, _) => active?.Cancel();
    }

    /// <summary>Requires an explicit selection even for identically named entries.</summary>
    private void Accept()
    {
        if (results.SelectedItem is not PersonRow row) return;
        Choice = row.Person;
        DialogResult = true;
    }

    /// <summary>Only the latest lookup may update the list.</summary>
    private async void Search()
    {
        active?.Cancel();
        using var request = new CancellationTokenSource();
        active = request;
        results.ItemsSource = null;
        message.Text = "Recherche…";
        try
        {
            if (global.IsChecked == true) await Task.Delay(170, request.Token);
            string term = query.Text;
            var people = store != null ? await Task.Run(() => store.FindEditPeople(term, request.Token)) :
                await session!.SearchAsync(term, global.IsChecked == true, request.Token);
            if (request.IsCancellationRequested) return;
            results.ItemsSource = session != null ? PersonRow.Rows(session, people) :
                people.Select(p => new PersonRow(p, $"{p.Detail} · {p.Id:N}")).ToArray();
            message.Text = people.Length == 0 ? "Aucun résultat" : $"{people.Length} résultats · précisez le nom pour affiner.";
        }
        catch (Exception) when (request.IsCancellationRequested) { }
        catch (Exception ex) { message.Text = ex.Message; FailureHistory.Shared.Report(ex, Title); }
        finally { if (active == request) active = null; }
    }
}
