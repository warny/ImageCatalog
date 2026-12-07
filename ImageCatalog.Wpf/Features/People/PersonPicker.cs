using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using ImageCatalog.Core;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.People;

/// <summary>Selects a destination explicitly using debounced, paginated catalog reads.</summary>
internal sealed class PersonPicker : Window
{
    private readonly CatalogStore store;
    private readonly Guid? excluded;
    private readonly TextBox search = new() { Margin = new(0, 0, 0, 8) };
    private readonly ListBox list = new() { DisplayMemberPath = "Label" };
    private readonly PeopleReadCoordinator reads = new();
    private readonly System.Windows.Threading.DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly IErrorPresenter errors;
    private int offset;
    private const int PageSize = 60;
    public Guid? SelectedPerson => (list.SelectedItem as PickerRow)?.Person.PersonId;

    /// <summary>Builds a keyboard-accessible picker scoped to one validated catalog.</summary>
    internal PersonPicker(CatalogStore store, string title, Guid? excluded, IErrorPresenter errors)
    {
        this.store = store;
        this.excluded = excluded;
        this.errors = errors;
        Title = title;
        Width = 480;
        Height = 535;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new DockPanel { Margin = new Thickness(14) };
        DockPanel.SetDock(search, Dock.Top);
        search.ToolTip = "Rechercher un nom ou un alias";
        System.Windows.Automation.AutomationProperties.SetName(search, "Rechercher une personne");
        panel.Children.Add(search);
        var actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(actions, Dock.Bottom);
        var previous = new Button { Content = "‹ Précédents", Margin = new Thickness(2) };
        var next = new Button { Content = "Suivants ›", Margin = new Thickness(2) };
        var confirm = new Button { Content = "Confirmer", IsDefault = true, IsEnabled = false, Margin = new Thickness(2) };
        actions.Children.Add(previous); actions.Children.Add(next); actions.Children.Add(confirm);
        actions.Children.Add(new Button { Content = "Annuler", IsCancel = true, Margin = new Thickness(2) });
        panel.Children.Add(actions);
        panel.Children.Add(list);
        Content = panel;
        confirm.Click += (_, _) => { if (SelectedPerson.HasValue) DialogResult = true; };
        list.SelectionChanged += (_, _) => confirm.IsEnabled = SelectedPerson.HasValue;
        list.MouseDoubleClick += (_, _) => { if (SelectedPerson.HasValue) DialogResult = true; };
        previous.Click += (_, _) => { offset = int.Max(0, offset - PageSize); UiTasks.Start(ReloadAsync, errors); };
        next.Click += (_, _) => { if (list.Items.Count >= PageSize - 1) offset += PageSize; UiTasks.Start(ReloadAsync, errors); };
        search.TextChanged += (_, _) => { offset = 0; reads.Cancel(); timer.Stop(); timer.Start(); };
        timer.Tick += (_, _) => { timer.Stop(); UiTasks.Start(ReloadAsync, errors); };
        Loaded += (_, _) => { search.Focus(); UiTasks.Start(ReloadAsync, errors); };
        Closed += (_, _) => { timer.Stop(); reads.Dispose(); };
    }

    /// <summary>Publishes only the current page and preserves no implicit destination.</summary>
    private async Task ReloadAsync()
    {
        using var request = reads.Begin(default);
        string text = search.Text;
        int skip = offset;
        try
        {
            var rows = await Task.Run(() => store.SearchPeople(text, null, skip, PageSize)
                .Where(person => person.PersonId != excluded).Select(person => new PickerRow(person)).ToArray(), request.Token);
            if (reads.IsCurrent(request)) list.ItemsSource = rows;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { reads.Finish(request); }
    }

    /// <summary>Distinguishes homonyms using a stable identifier suffix and photograph count.</summary>
    private sealed record PickerRow(CatalogPersonSummary Person)
    {
        public string Label => $"{Person.PrimaryName ?? "Sans nom"} · {Person.PersonId.ToString("N")[^6..]} · {Person.PhotographCount} photo(s)";
    }
}
