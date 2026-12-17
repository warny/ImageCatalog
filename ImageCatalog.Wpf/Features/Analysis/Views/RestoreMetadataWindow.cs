using ImageCatalog.Formats.Metadata;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace ImageCatalog.Wpf.Features.Analysis;

/// <summary>Captures an explicit scope and non-destructive restoration policy on the dispatcher.</summary>
public sealed class RestoreMetadataWindow : Window
{
    private readonly ComboBox scope = new() { ItemsSource = new[] { "Sélection", "Dossier courant", "Dossier et sous-dossiers" }, SelectedIndex = 1 };
    private readonly ComboBox mode = new() { ItemsSource = new[] { "Compléter les champs absents", "Réparer les données techniques", "Reconstituer et fusionner les mots-clés" }, SelectedIndex = 0 };
    private readonly CheckBox simulate = new() { Content = "Simuler sans écriture" };
    public bool Recursive => scope.SelectedIndex == 2;
    public RestoreMode Mode => (RestoreMode)(mode.SelectedIndex + 1);
    public bool Simulate => simulate.IsChecked == true;
    public string[] Files { get; private set; } = [];

    /// <summary>Lists the current photo names and allows multiple selection without blocking on file access.</summary>
    public RestoreMetadataWindow(DirectorySelection selection, bool dryRun)
    {
        Title = "Reconstituer les métadonnées XMP";
        Width = 540;
        Height = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new DockPanel { Margin = new Thickness(18) };
        Content = panel;
        simulate.IsChecked = dryRun;
        var list = new ListBox { ItemsSource = selection.Files.Select(f => Path.GetFileName(f)).ToArray(), SelectionMode = SelectionMode.Extended };
        var ok = new Button { Content = "Lancer", IsDefault = true, MinWidth = 100 };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(new Button { Content = "Annuler", IsCancel = true });
        buttons.Children.Add(ok);
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(buttons);
        foreach (var control in new Control[] { scope, mode, simulate })
        {
            control.Margin = new Thickness(0, 0, 0, 12);
            DockPanel.SetDock(control, Dock.Top);
            panel.Children.Add(control);
        }
        panel.Children.Add(list);
        list.SelectionChanged += (_, _) => scope.SelectedIndex = 0;
        ok.Click += (_, _) =>
        {
            Files = scope.SelectedIndex == 0 ? selection.Files.Where(f => list.SelectedItems.Contains(Path.GetFileName(f))).ToArray()
                : selection.Files.ToArray();
            if (Files.Length > 0 || Recursive) DialogResult = true;
            else MessageBox.Show(this, "Sélectionnez au moins une photographie.");
        };
    }
}
