using ImageCatalog.Wpf.Features.DirectoryNavigation.Autocomplete;
using ImageCatalog.Wpf.Features.DirectoryNavigation.Network;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.DirectoryNavigation;

/// <summary>Provides the platform folder picker.</summary>
public interface IFolderPicker
{
    /// <summary>Returns the selected path or null when the picker is dismissed.</summary>
    string? Pick(string? initialPath);
}

/// <summary>Validates typed paths and exposes navigation commands.</summary>
public sealed class DirectoryPathViewModel : ViewModel, IDisposable
{
    private readonly DirectorySession session;
    private readonly NetworkLocations network;
    private readonly IVirtualDirectoryNavigator virtualNavigation;
    private DirectorySelection? displayed;
    private string text = "";
    private long textRevision;
    private long revisionAtNavigation;

    /// <summary>Connects typed paths, refresh, and the folder picker to the selection session.</summary>
    public DirectoryPathViewModel(DirectorySession session, IFolderPicker picker,
        DirectoryAutocompleteViewModel autocomplete, NetworkLocations network, IErrorPresenter? errors = null,
        IVirtualDirectoryNavigator? virtualNavigation = null)
    {
        this.session = session;
        this.network = network;
        this.virtualNavigation = virtualNavigation ?? session;
        Autocomplete = autocomplete;
        Validate = new(async () =>
        {
            var suggestion = Autocomplete.Selected;
            Autocomplete.Close();
            if (suggestion is not null) Insert(suggestion);
            if (UncPath.TryParse(Text, out var unc) && unc is { Server.Length: > 0, Share: null })
            {
                this.virtualNavigation.SelectVirtual(new(DirectoryNodeKind.Server, unc.Server));
                return;
            }
            await session.SelectAsync(Text);
        }, errors: errors, allowConcurrent: true);
        Browse = new(async () =>
        {
            if (picker.Pick(session.Current?.Path) is { } path)
            {
                SetText(path);
                Autocomplete.Close();
                await session.SelectAsync(path);
            }
        }, errors: errors);
        Reload = new(session.RefreshAsync, () => session.Current is not null && !session.IsLoading, errors);
        session.Changed += OnSelectionChanged;
        network.ComputerKnown += OnComputerKnown;
    }

    public Command Validate { get; }
    public Command Browse { get; }
    public Command Reload { get; }
    public string? Error => session.Error;
    public DirectoryAutocompleteViewModel Autocomplete { get; }
    public string Text
    {
        get => text;
        set
        {
            if (text == value) return;
            SetText(value);
            Autocomplete.Search(value);
        }
    }

    /// <summary>Inserts the chosen path and allows further typing without navigating.</summary>
    public void Complete(DirectorySuggestion suggestion)
    {
        Autocomplete.Close();
        Insert(suggestion);
        Autocomplete.Search(Text);
    }

    /// <summary>Inserts a suggestion without implicitly starting another lookup.</summary>
    private void Insert(DirectorySuggestion suggestion)
    {
        char separator = suggestion.Path.Contains('\\') ? '\\' : System.IO.Path.DirectorySeparatorChar;
        SetText(suggestion.Path.TrimEnd('\\', '/') + separator);
        if (suggestion.IsServer && UncPath.TryParse(suggestion.Path, out var unc))
            network.Remember(unc.Server, ServerOrigin.Known);
    }

    /// <summary>Changes the text without starting an autocomplete lookup.</summary>
    private void SetText(string value)
    {
        text = value;
        textRevision++;
        Notify(nameof(Text));
    }

    /// <summary>Detaches navigation and cancels outstanding suggestions.</summary>
    public void Dispose()
    {
        session.Changed -= OnSelectionChanged;
        network.ComputerKnown -= OnComputerKnown;
        Autocomplete.Dispose();
    }

    /// <summary>Updates an active hostname search from in-memory discoveries only.</summary>
    private void OnComputerKnown(NetworkComputer computer)
    {
        if (Autocomplete.AcceptsUpdates && DirectorySuggestionProvider.IsServerPrefix(Text))
            Autocomplete.Refresh(Text);
    }

    /// <summary>Updates the field after a successful navigation and refreshes validation feedback.</summary>
    private void OnSelectionChanged(object? sender, EventArgs e)
    {
        if (session.IsLoading) revisionAtNavigation = textRevision;
        else if (session.Virtual is { } location)
        {
            Autocomplete.Close();
            if (location.Server is { } server) SetText(@"\\" + network.Remember(server, ServerOrigin.Known).Name);
        }
        else if (session.Current is { } current && !ReferenceEquals(displayed, current))
        {
            displayed = current;
            if (revisionAtNavigation == textRevision)
            {
                Autocomplete.Close();
                SetText(current.Path);
            }
        }
        Notify(nameof(Error));
        Reload.Refresh();
    }
}
