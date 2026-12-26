using System.IO;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.PromptEditor;

/// <summary>Edits the UTF-8 prompt belonging to the displayed physical directory.</summary>
public sealed class PromptEditorViewModel : ViewModel
{
    private readonly SemaphoreSlim io = new(1, 1);
    private string? folder;
    private string? requested;
    private string saved = "";
    private string instruction = "";
    private long revision;
    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal bool HasChanges => instruction != saved;
    public bool CanEdit => folder != null && Paths.Equals(folder, requested);

    public string Instruction
    {
        get => CanEdit ? instruction : "";
        set
        {
            if (!CanEdit || value == instruction) return;
            instruction = value;
            Notify();
        }
    }

    /// <summary>Saves the departing draft and publishes only the latest requested folder's text.</summary>
    internal async Task SelectAsync(string? path)
    {
        if (Paths.Equals(path, requested) && Paths.Equals(folder, path)) return;
        requested = path;
        long ticket = ++revision;
        Notify(nameof(CanEdit));
        Notify(nameof(Instruction));
        await io.WaitAsync();
        try
        {
            if (ticket != revision || Paths.Equals(path, folder)) return;
            await WriteAsync(instruction);
            string next = path == null ? "" : await Task.Run(() => Read(path));
            if (ticket != revision) return;
            folder = path;
            instruction = saved = next;
            Notify(nameof(Instruction));
            Notify(nameof(CanEdit));
        }
        finally { io.Release(); }
    }

    /// <summary>Reads the folder's prompt, treating a missing file as an empty draft.</summary>
    internal static string Read(string path)
    {
        try { return File.ReadAllText(Path.Combine(path, "prompt.md")); }
        catch (FileNotFoundException) { return ""; }
    }

    /// <summary>Serializes the captured analysis draft with navigation and shutdown writes.</summary>
    internal async Task SaveAsync(string path, string value)
    {
        await io.WaitAsync();
        try
        {
            if (!Paths.Equals(folder, path)) throw new IOException("Le dossier de la consigne a changé.");
            await WriteAsync(value);
        }
        finally { io.Release(); }
    }

    /// <summary>Replaces a changed prompt atomically, retaining its draft if saving fails.</summary>
    private async Task WriteAsync(string value)
    {
        if (folder == null || value == saved) return;
        string path = Path.Combine(folder, "prompt.md");
        await Task.Run(() =>
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, value);
                File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
        });
        saved = value;
    }
}
