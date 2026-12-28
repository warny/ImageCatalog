using ImageCatalog.Core;
using ImageCatalog.Index;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace ImageCatalog.Wpf.Features.PhotoEditor;

/// <summary>Keeps references as atomic embedded elements through edits and clipboard operations.</summary>
internal sealed class ReferenceEditor
{
    private readonly Window owner;
    private readonly PhotoEditSession session;
    private readonly RichTextBox box;
    private readonly string original, rendered;
    private readonly Popup popup = new() { Placement = PlacementMode.RelativePoint, StaysOpen = true };
    private readonly ListBox matches = new() { Width = 340, MaxHeight = 230, Focusable = false };
    private TextRange? trigger;
    private CancellationTokenSource? active;
    private static readonly string format = "ImageCatalog.Reference." + Guid.NewGuid();
    private static string? ticket;
    private static EditorialPart[] copied = [];

    /// <summary>Renders the original document once and installs identical commands in both fields.</summary>
    internal ReferenceEditor(Window owner, PhotoEditSession session, RichTextBox box, string original, Action changed)
    {
        (this.owner, this.session, this.box, this.original) = (owner, session, box, original);
        box.Document = new FlowDocument(new Paragraph { Margin = new(0) });
        Write(session.Parts(original));
        box.IsUndoEnabled = false;
        box.IsUndoEnabled = true;
        rendered = Serialize();
        popup.PlacementTarget = box;
        popup.Child = matches;
        matches.ItemTemplate = (DataTemplate)owner.FindResource("Identity");
        matches.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (ItemsControl.ContainerFromElement(matches, e.OriginalSource as DependencyObject) is ListBoxItem item)
            {
                e.Handled = true;
                Accept((PersonRow)item.Content);
            }
        };
        owner.Deactivated += (_, _) => Hide();
        owner.Closed += (_, _) => Hide();
        box.LostKeyboardFocus += (_, _) => Hide();
        box.PreviewMouseDown += (_, _) => Hide();
        box.PreviewKeyDown += Key;
        box.TextChanged += (_, _) => { changed(); Hide(); box.Dispatcher.InvokeAsync(Suggest); };
        box.ContextMenu = new();
        Menu("Rechercher une personne dans la photographie…", () => Pick(false));
        Menu("Rechercher une personne dans le catalogue…", () => Pick(true));
        Menu("Convertir la sélection en texte", () => Write([new(string.Concat(Read(box.Selection).Select(p => p.Text)))]));
        foreach (var (command, label) in new[] { (ApplicationCommands.Copy, "Copier"), (ApplicationCommands.Cut, "Couper"), (ApplicationCommands.Paste, "Coller") })
        {
            box.CommandBindings.Add(new(command, (_, e) => { ClipboardAction(command); e.Handled = true; },
                (_, e) => { e.CanExecute = command == ApplicationCommands.Paste || !box.Selection.IsEmpty; e.Handled = true; }));
            Menu(label, () => ClipboardAction(command));
        }
    }

    /// <summary>Adds a context action bound to the current text selection.</summary>
    private void Menu(string label, Action action)
    {
        var item = new MenuItem { Header = label };
        item.Click += (_, _) => action();
        box.ContextMenu.Items.Add(item);
    }

    /// <summary>Exports resolved text only and validates same-process pointers against the destination.</summary>
    private void ClipboardAction(RoutedCommand command)
    {
        try
        {
            if (command == ApplicationCommands.Paste)
            {
                if (ticket != null && Clipboard.GetData(format) as string == ticket)
                    Write(copied.Select(p => p.Target != null && !session.CanReference(p.Target, p.Type) ? new EditorialPart(p.Text) : p));
                else if (Clipboard.ContainsText()) Write([new(Clipboard.GetText())]);
                return;
            }
            if (box.Selection.IsEmpty) return;
            copied = Read(box.Selection).ToArray();
            var data = new DataObject();
            data.SetText(string.Concat(copied.Select(p => p.Text)));
            data.SetData(format, ticket = Guid.NewGuid().ToString());
            Clipboard.SetDataObject(data, true);
            if (command == ApplicationCommands.Cut) box.Selection.Text = "";
        }
        catch (System.Runtime.InteropServices.ExternalException ex) { MessageBox.Show(owner, ex.Message); }
    }

    /// <summary>Traverses WPF symbols, omitting only the document's terminal paragraph mark.</summary>
    private static IEnumerable<EditorialPart> Read(TextRange range)
    {
        for (var p = range.Start; p != null && p.CompareTo(range.End) < 0; p = p.GetNextContextPosition(LogicalDirection.Forward))
        {
            var next = p.GetAdjacentElement(LogicalDirection.Forward);
            switch (p.GetPointerContext(LogicalDirection.Forward))
            {
                case TextPointerContext.Text:
                    var text = p.GetTextInRun(LogicalDirection.Forward);
                    yield return new(text[..Math.Min(text.Length, p.GetOffsetToPosition(range.End))]);
                    break;
                case TextPointerContext.EmbeddedElement when next is TextBlock { Tag: string reference }:
                    yield return JsonSerializer.Deserialize<EditorialPart>(reference)!;
                    break;
                case TextPointerContext.ElementStart when next is LineBreak:
                case TextPointerContext.ElementEnd when next is Paragraph { NextBlock: not null }:
                    yield return new("\n");
                    break;
            }
        }
    }

    /// <summary>Compares the normalized view with its initial rendering to avoid needless rewrites.</summary>
    internal string Value
    {
        get
        {
            string current = Serialize();
            return current == rendered ? original : current;
        }
    }

    /// <summary>Builds escaped TEI from typed symbols, never parsing pasted markup.</summary>
    private string Serialize() => EditorialText.Template(Read(new(box.Document.ContentStart, box.Document.ContentEnd)));

    /// <summary>Groups a replacement into a single undo unit.</summary>
    private void Write(IEnumerable<EditorialPart> parts)
    {
        var values = parts.ToArray();
        using var change = box.DeclareChangeBlock();
        box.Selection.Text = "";
        foreach (var part in values)
        {
            if (part.Target == null)
            {
                box.Selection.Text = part.Text;
                box.CaretPosition = box.Selection.End;
                continue;
            }
            // Undo rebuilds embedded elements from XAML, which keeps a string tag but drops a record.
            var tag = new TextBlock { Tag = JsonSerializer.Serialize(part), Text = part.Text, Background = Brushes.LightCyan,
                Foreground = Brushes.DarkSlateBlue, FontWeight = FontWeights.SemiBold, IsHitTestVisible = false };
            var container = new InlineUIContainer(tag, box.CaretPosition);
            box.CaretPosition = container.ElementEnd.GetInsertionPosition(LogicalDirection.Forward);
        }
    }

    /// <summary>Uses the shared search dialog at the saved selection.</summary>
    internal void Pick(bool global)
    {
        Hide();
        var picker = new PersonPicker(owner, session, global, false);
        if (picker.ShowDialog() == true) Write([session.Mention(picker.Choice!)]);
        box.Focus();
    }

    /// <summary>Closes suggestions without consuming a literal at sign.</summary>
    private void Hide()
    {
        active?.Cancel();
        popup.IsOpen = false;
        trigger = null;
    }

    /// <summary>Searches at the caret and discards late results after a scope change.</summary>
    private async void Suggest()
    {
        Hide();
        if (!box.IsKeyboardFocused || !box.Selection.IsEmpty) return;
        var end = box.CaretPosition;
        var prefix = end.GetTextInRun(LogicalDirection.Backward);
        if (EditorialText.Query(prefix) is not { } query) return;
        using var request = new CancellationTokenSource();
        active = request;
        try
        {
            if (query.Global) await Task.Delay(150, request.Token);
            var people = await session.SearchAsync(query.Query, query.Global, request.Token);
            if (request.IsCancellationRequested || end.CompareTo(box.CaretPosition) != 0 || people.Length == 0) return;
            trigger = new(end.GetPositionAtOffset(query.Start - prefix.Length), end);
            var rect = end.GetCharacterRect(LogicalDirection.Forward);
            popup.HorizontalOffset = rect.Left;
            popup.VerticalOffset = rect.Bottom;
            matches.ItemsSource = PersonRow.Rows(session, people);
            matches.SelectedIndex = people.Count(p => p.Name == people[0].Name) > 1 ? -1 : 0;
            popup.IsOpen = true;
        }
        catch (Exception) when (request.IsCancellationRequested) { }
        catch (Exception ex) { Infrastructure.FailureHistory.Shared.Report(ex, "Recherche de personnes"); }
        finally { if (active == request) active = null; }
    }

    /// <summary>Handles explicit selection without transferring keyboard focus.</summary>
    private void Key(object sender, KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape && (trigger != null || active != null)) { Hide(); e.Handled = true; }
        if (trigger == null) return;
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            if (matches.SelectedItem is PersonRow row) Accept(row);
        }
        else if (e.Key is System.Windows.Input.Key.Up or System.Windows.Input.Key.Down)
        {
            matches.SelectedIndex = Math.Clamp(matches.SelectedIndex + (e.Key == System.Windows.Input.Key.Up ? -1 : 1), 0, matches.Items.Count - 1);
            matches.ScrollIntoView(matches.SelectedItem);
        }
        else { Hide(); return; }
        e.Handled = true;
    }

    /// <summary>Replaces precisely the active query with a persistent target.</summary>
    private void Accept(PersonRow row)
    {
        if (trigger == null) return;
        box.Selection.Select(trigger.Start, trigger.End);
        Hide();
        Write([session.Mention(row.Person)]);
        box.Focus();
    }
}
