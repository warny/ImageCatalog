using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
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
    private readonly CheckBox unknown = new() { Content = "Chercher parmi les personnes inconnues" };
    private readonly ListBox list = new();
    private readonly PeoplePortraitLoader portraits;
    private readonly PeopleReadCoordinator reads = new();
    private readonly System.Windows.Threading.DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly IErrorPresenter errors;
    private int offset;
    private const int PageSize = 60;
    internal string? SelectedLabel => list.SelectedItem is PickerRow row ? new PersonRow(row.Person).Label : null;
    public Guid? SelectedPerson => (list.SelectedItem as PickerRow)?.Person.PersonId;

    /// <summary>Builds a keyboard-accessible picker scoped to one validated catalog.</summary>
    internal PersonPicker(CatalogStore store, PeoplePortraitLoader portraits, string title, Guid? excluded, IErrorPresenter errors)
    {
        this.store = store;
        this.portraits = portraits;
        list.ItemTemplate = PickerTemplate();
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        VirtualizingPanel.SetCacheLength(list, new VirtualizationCacheLength(0));
        ScrollViewer.SetCanContentScroll(list, true);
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
        DockPanel.SetDock(unknown, Dock.Top);
        panel.Children.Add(unknown);
        unknown.Click += (_, _) => { offset = 0; UiTasks.Start(ReloadAsync, errors); };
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
        search.TextChanged += (_, _) => { offset = 0; list.ItemsSource = null; reads.Cancel(); timer.Stop(); timer.Start(); };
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
        list.SelectedItem = null;
        list.ItemsSource = null;
        var state = unknown.IsChecked == true ? PersonState.Unknown : PersonState.Active;
        try
        {
            var rows = await Task.Run(() => store.SearchPeople(state, text, null, skip, PageSize)
                .Where(person => person.PersonId != excluded).Select(person => new PickerRow(person, portraits)).ToArray(), request.Token);
            if (reads.IsCurrent(request)) list.ItemsSource = rows;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { reads.Finish(request); }
    }

    private static DataTemplate PickerTemplate()
    {
        var row = new FrameworkElementFactory(typeof(StackPanel));
        row.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        var portrait = new FrameworkElementFactory(typeof(PickerPortrait));
        portrait.SetValue(WidthProperty, 46d);
        portrait.SetValue(HeightProperty, 46d);
        portrait.SetValue(MarginProperty, new Thickness(3));
        row.AppendChild(portrait);
        var label = new FrameworkElementFactory(typeof(TextBlock));
        label.SetBinding(TextBlock.TextProperty, new Binding("Label"));
        label.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        row.AppendChild(label);
        return new DataTemplate { VisualTree = row };
    }

    /// <summary>Distinguishes homonyms using a stable identifier suffix and photograph count.</summary>
    internal sealed record PickerRow(CatalogPersonSummary Person, PeoplePortraitLoader Portraits)
    {
        public string Label => $"{Person.PrimaryName ?? "Sans nom"} · {Person.PersonId.ToString("N")[^6..]} · {Person.PhotographCount} photo(s)";
    }
}

/// <summary>Loads the stored picker portrait only while its recycled container is visible.</summary>
public sealed class PickerPortrait : Image
{
    private CancellationTokenSource? active;

    public PickerPortrait()
    {
        Stretch = Stretch.Uniform;
        Loaded += (_, _) => Refresh();
        Unloaded += (_, _) => ClearPortrait();
        DataContextChanged += (_, _) => { if (IsLoaded) Refresh(); };
    }

    private void Refresh()
    {
        ClearPortrait();
        if (DataContext is PersonPicker.PickerRow { Person.RepresentativeFaceOccurrenceId: { } id } row)
            UiTasks.Start(() => ReadAsync(row.Portraits, id), null);
    }

    private async Task ReadAsync(PeoplePortraitLoader loader, Guid id)
    {
        using var request = new CancellationTokenSource();
        active = request;
        try
        {
            var portrait = await loader.ReadAsync(id, request.Token);
            if (ReferenceEquals(active, request) && !request.IsCancellationRequested) Source = portrait;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { if (ReferenceEquals(active, request)) active = null; }
    }

    private void ClearPortrait()
    {
        active?.Cancel();
        active = null;
        Source = null;
    }
}
