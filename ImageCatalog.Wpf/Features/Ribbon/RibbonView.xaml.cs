using System.Collections.ObjectModel;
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

    public static readonly DependencyProperty IsCollapsedProperty = DependencyProperty.Register(
        nameof(IsCollapsed), typeof(bool), typeof(RibbonView), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public bool IsCollapsed
    {
        get => (bool)GetValue(IsCollapsedProperty);
        set => SetValue(IsCollapsedProperty, value);
    }

    /// <summary>Initializes the shared ribbon template.</summary>
    public RibbonView() => InitializeComponent();
}
