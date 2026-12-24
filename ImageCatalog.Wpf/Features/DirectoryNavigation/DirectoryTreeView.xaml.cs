using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace ImageCatalog.Wpf.Features.DirectoryNavigation;

/// <summary>Reveals model selections in a virtualized tree without changing keyboard focus.</summary>
public partial class DirectoryTreeView : UserControl
{
    private const int MaximumDescents = 3;
    private const double HeaderHeight = 20;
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

    /// <summary>Descends again from the root when layout recycles an ancestor container during the descent.</summary>
    private bool Reveal(DirectoryNode selected)
    {
        for (int attempt = 0; attempt < MaximumDescents; attempt++)
        {
            if (model?.SelectedNode != selected || !selected.IsAttached) return false;
            if (FindTarget(selected) is not { } target) continue;
            target.SetCurrentValue(TreeViewItem.IsSelectedProperty, true);
            ShowHeader(target);
            // The scroll itself can recycle the target when the panel corrects its estimated sizes.
            if (ReferenceEquals(target.DataContext, selected) && target.IsVisible) return true;
        }
        return false;
    }

    /// <summary>Realizes each ancestor by index, down to the container of the selected node.</summary>
    private TreeViewItem? FindTarget(DirectoryNode selected)
    {
        var ancestry = new Stack<DirectoryNode>();
        for (DirectoryNode? node = selected; node is not null; node = node.Parent) ancestry.Push(node);
        ItemsControl owner = NavigationTree;
        while (ancestry.TryPop(out var node))
        {
            if (model?.SelectedNode != selected || !node.IsAttached || Realize(owner, node) is not { } item) return null;
            if (ancestry.TryPeek(out var next))
            {
                if (node.IsExpanded && !item.IsExpanded) item.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
                // An ancestor outside the viewport would be recycled by the layout that realizes its child.
                if (item.ItemContainerGenerator.ContainerFromItem(next) is null) ShowHeader(item);
                if (!ReferenceEquals(item.DataContext, node)) return null;
            }
            owner = item;
        }
        return owner as TreeViewItem;
    }

    /// <summary>Returns the container of a child, realizing it when the virtualizing panel has not done so.</summary>
    private static TreeViewItem? Realize(ItemsControl owner, DirectoryNode node)
    {
        if (owner.ItemContainerGenerator.ContainerFromItem(node) is null) BringIntoViewport(owner, node);
        return owner.ItemContainerGenerator.ContainerFromItem(node) as TreeViewItem;
    }

    /// <summary>Scrolls to the header at its real position: offsets by index rely on average sizes, distorted by expanded branches.</summary>
    private static void ShowHeader(TreeViewItem item)
    {
        item.BringIntoView(new Rect(0, 0, 1, HeaderHeight));
        item.UpdateLayout();
    }

    /// <summary>Scrolls to a child by index. The index is read after layout, which may have recycled the owner.</summary>
    private static void BringIntoViewport(ItemsControl owner, DirectoryNode node)
    {
        owner.ApplyTemplate();
        owner.UpdateLayout();
        int index = owner.Items.IndexOf(node);
        if (index < 0) return;
        FindItemsHost(owner, owner)?.BringIndexIntoViewPublic(index);
        owner.UpdateLayout();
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
