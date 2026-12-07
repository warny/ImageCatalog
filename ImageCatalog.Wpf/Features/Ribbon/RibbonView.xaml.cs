using System.Collections.ObjectModel;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ImageCatalog.Wpf.Features.Ribbon;

/// <summary>Describes a command exposed in a presentation-only ribbon.</summary>
public sealed record RibbonItem(string CommandId, string Label, string Description, RibbonIcon Icon, ICommand Command)
{
    public string IconPath => RibbonIconPaths.For(Icon);
}

/// <summary>Groups related commands without depending on application services.</summary>
public sealed record RibbonGroup(string Title, IReadOnlyList<RibbonItem> Items);

/// <summary>Describes one permanent or contextual tab.</summary>
public sealed record RibbonTab(string Title, IReadOnlyList<RibbonGroup> Groups);

/// <summary>Uses the standard keyboard- and automation-aware WPF tab and button controls.</summary>
public partial class RibbonView : UserControl
{
    internal ObservableCollection<RibbonTab> Tabs { get; } = [];
    public IReadOnlyList<RibbonTab> VisibleTabs => Tabs;
    private RibbonTab? contextualTab;
    private string? preferenceKey;

    /// <summary>Shows one context for the visible selection without changing permanent tabs.</summary>
    internal void SetContext(RibbonTab? context)
    {
        if (contextualTab?.Title == context?.Title) return;
        if (contextualTab is not null) Tabs.Remove(contextualTab);
        contextualTab = context;
        if (context is not null) Tabs.Add(context);
    }

    /// <summary>Restores the collapse state independently for each application window.</summary>
    internal void RestoreCollapseState(string key)
    {
        try
        {
            IsCollapsed = Registry.GetValue(@"HKEY_CURRENT_USER\Software\ImageCatalog", key, 0) is 1;
            preferenceKey = key;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException) { }
    }

    /// <summary>Stores an explicit collapse or expansion when Windows preferences are writable.</summary>
    private static void RememberCollapse(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not RibbonView { preferenceKey: { } key }) return;
        try { Registry.SetValue(@"HKEY_CURRENT_USER\Software\ImageCatalog", key, args.NewValue is true ? 1 : 0); }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException) { }
    }

    public static readonly DependencyProperty IsCollapsedProperty = DependencyProperty.Register(
        nameof(IsCollapsed), typeof(bool), typeof(RibbonView), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, RememberCollapse));

    public bool IsCollapsed
    {
        get => (bool)GetValue(IsCollapsedProperty);
        set => SetValue(IsCollapsedProperty, value);
    }

    /// <summary>Initializes the shared ribbon template.</summary>
    public RibbonView() => InitializeComponent();
}
