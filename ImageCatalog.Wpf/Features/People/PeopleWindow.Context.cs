using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.People;

public partial class PeopleWindow
{
    private long menuVersion;
    internal ContextMenu? ActiveMenu { get; private set; }

    /// <summary>Retires detached menus when a selection or its backing projection changes.</summary>
    private void RetireMenu()
    {
        Interlocked.Increment(ref menuVersion);
        if (ActiveMenu is { } menu) menu.IsOpen = false;
    }

    /// <summary>Builds only the requested menu and delegates to the original dispatcher commands.</summary>
    private void ShowMenu(FrameworkElement host, bool keyboard, params string[] ids)
    {
        RefreshEdits();
        if (!MenuAvailable()) return;
        long version = Interlocked.Read(ref menuVersion);
        var menu = new ContextMenu
        {
            PlacementTarget = host, Placement = keyboard ? PlacementMode.Bottom : PlacementMode.MousePoint
        };
        bool MenuAvailable() => !publishing && !editing && reads.SelectionIsCurrent && catalog.CanRunRecognition &&
            catalog.Connection.FaceCatalog?.Store.CatalogId == workspace.Store.CatalogId && !lifetime.IsCancellationRequested;
        foreach (var id in ids)
        {
            if (id.Length == 0) { menu.Items.Add(new Separator()); continue; }
            var item = commands[id];
            bool Available() => version == Interlocked.Read(ref menuVersion) && MenuAvailable() && item.Command.CanExecute(null);
            menu.Items.Add(new MenuItem
            {
                Header = item.Label, ToolTip = item.Description, Tag = id,
                Icon = new System.Windows.Shapes.Path { Data = Geometry.Parse(item.IconPath), Stroke = SystemColors.MenuTextBrush,
                    Stretch = Stretch.Uniform, Width = 16, Height = 16, StrokeThickness = 1.5 },
                Command = new Command(() => item.Command.Execute(null), Available, errors)
            });
        }
        ActiveMenu = menu;
        menu.Closed += (_, _) => { if (ActiveMenu == menu) ActiveMenu = null; };
        menu.IsOpen = true;
    }

    /// <summary>Intercepts right-click before ListBox can collapse a multiple selection.</summary>
    private void RegisterMenu(FrameworkElement host, Func<DependencyObject, bool, Task> open)
    {
        host.PreviewMouseRightButtonDown += (_, e) =>
        {
            if (e.OriginalSource is not DependencyObject source) return;
            e.Handled = true;
            UiTasks.Start(() => open(source, false), errors);
        };
        host.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Apps && !(e.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift)) return;
            if (e.OriginalSource is not DependencyObject source) return;
            e.Handled = true;
            UiTasks.Start(() => open(source, true), errors);
        };
    }
}
