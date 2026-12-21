using System.ComponentModel;
using System.Windows;

namespace ImageCatalog.Wpf.Features.Settings;

/// <summary>Hosts the modal preferences editor.</summary>
public partial class SettingsWindow : Window
{
    private readonly SettingsEditor editor;
    private bool saved;

    /// <summary>Connects the editor to the modal lifetime.</summary>
    public SettingsWindow(SettingsEditor editor)
    {
        this.editor = editor;
        InitializeComponent();
        DataContext = editor;
        editor.Saved += OnSaved;
    }

    /// <summary>Selects a local ONNX path without opening an inference session.</summary>
    private void BrowseSFaceModel(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Modèle ONNX (*.onnx)|*.onnx", CheckFileExists = true };
        if (dialog.ShowDialog(this) == true) editor.SelectSFaceModel(dialog.FileName);
    }

    /// <summary>Keeps the dialog open until an active preference write finishes.</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = !editor.CanEdit && !saved;
        base.OnClosing(e);
    }

    /// <summary>Detaches the dialog from the editor on close.</summary>
    protected override void OnClosed(EventArgs e)
    {
        editor.Saved -= OnSaved;
        base.OnClosed(e);
    }

    /// <summary>Closes the modal dialog with a successful result.</summary>
    private void OnSaved(object? sender, EventArgs e)
    {
        saved = true;
        DialogResult = true;
    }
}


/// <summary>Adapts the WPF settings window to the dialog contract.</summary>
public sealed class WindowsSettingsDialog : ISettingsDialog
{
    /// <inheritdoc />
    public bool Edit(SettingsEditor editor)
    {
        var window = new SettingsWindow(editor) { Owner = Application.Current.MainWindow };
        return window.ShowDialog() == true;
    }
}
