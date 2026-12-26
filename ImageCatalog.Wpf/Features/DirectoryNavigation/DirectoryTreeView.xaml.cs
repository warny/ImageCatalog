using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace ImageCatalog.Wpf.Features.DirectoryNavigation;

/// <summary>Reveals model selections in a virtualized tree without changing keyboard focus.</summary>
public partial class DirectoryTreeView : UserControl
{
    private DirectoryTreeViewModel? model;
    private DispatcherOperation? pending;

    /// <summary>Initializes the directory navigation controls and their view-only subscriptions.</summary>
    public DirectoryTreeView()
    {
        InitializeComponent();
        Loaded += (_, _) => AttachModel();
        Unloaded += (_, _) => DetachModel();
        DataContextChanged += (_, _) => { if (IsLoaded) AttachModel(); };
    }

    /// <summary>Observes the active model while the view is loaded.</summary>
    private void AttachModel()
    {
        DetachModel();
        model = DataContext as DirectoryTreeViewModel;
        if (model is null) return;
        model.PropertyChanged += OnModelChanged;
        ScheduleReveal();
    }

    /// <summary>Detaches model listeners and cancels pending visual work.</summary>
    private void DetachModel()
    {
        if (model is not null) model.PropertyChanged -= OnModelChanged;
        model = null;
        pending?.Abort();
        pending = null;
    }

    /// <summary>Queues visual realization when navigation commits a model selection.</summary>
    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DirectoryTreeViewModel.SelectedNode)) ScheduleReveal();
    }

    /// <summary>Waits for bindings and layout before asking virtualizing panels to realize the selected branch.</summary>
    private void ScheduleReveal()
    {
        pending?.Abort();
        pending = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            pending = null;
            if (model?.SelectedNode is not { IsSelected: true, IsAttached: true } node || Reveal(node)) return;
            pending = Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
            {
                pending = null;
                if (model?.SelectedNode == node && node.IsSelected) Reveal(node);
            });
        });
    }

    /// <summary>Realizes each ancestor by index and scrolls the final container into view.</summary>
    private bool Reveal(DirectoryNode selected)
    {
        var ancestry = new Stack<DirectoryNode>();
        for (DirectoryNode? node = selected; node is not null; node = node.Parent) ancestry.Push(node);
        ItemsControl owner = NavigationTree;
        while (ancestry.TryPop(out var node))
        {
            if (model?.SelectedNode != selected || !node.IsAttached) return false;
            int index = owner.Items.IndexOf(node);
            if (index < 0) return false;
            if (owner.ItemContainerGenerator.ContainerFromIndex(index) is not TreeViewItem)
            {
                owner.ApplyTemplate();
                owner.UpdateLayout();
                var panel = FindItemsHost(owner, owner);
                if (panel == null || !panel.IsLoaded || model?.SelectedNode != selected || !node.IsAttached)
                    return false;
                index = owner.Items.IndexOf(node);
                if (index < 0 || index >= owner.Items.Count) return false;
                panel.BringIndexIntoViewPublic(index);
                owner.UpdateLayout();
            }
            if (!node.IsAttached || model?.SelectedNode != selected ||
                owner.ItemContainerGenerator.ContainerFromItem(node) is not TreeViewItem item ||
                !ReferenceEquals(item.DataContext, node)) return false;
            if (ancestry.Count > 0 && node.IsExpanded && !item.IsExpanded)
                item.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            owner = item;
        }
        if (owner is TreeViewItem target)
        {
            target.SetCurrentValue(TreeViewItem.IsSelectedProperty, true);
            target.BringIntoView();
            return true;
        }
        return false;
    }

    /// <summary>Finds the virtualizing panel owned by a specific tree level.</summary>
    private static VirtualizingPanel? FindItemsHost(DependencyObject visual, ItemsControl owner)
    {
        if (visual is VirtualizingPanel panel && ItemsControl.GetItemsOwner(panel) == owner) return panel;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
        {
            if (FindItemsHost(VisualTreeHelper.GetChild(visual, i), owner) is { } child) return child;
        }
        return null;
    }

    /// <summary>Scrolls a mouse or keyboard selection without changing keyboard focus.</summary>
    private void OnTreeItemSelected(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is TreeViewItem item) item.BringIntoView();
    }
}
