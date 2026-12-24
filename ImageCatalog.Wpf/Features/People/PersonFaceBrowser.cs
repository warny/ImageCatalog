using System.Windows;
using System.Windows.Controls;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.People;

/// <summary>Pages the faces of one person in a gallery and returns to the compared references on request.</summary>
internal sealed class PersonFaceBrowser : WrapPanel
{
    private const int PageSize = 40;
    private readonly PeopleWorkspace workspace;
    private readonly FacePortraitGallery gallery;
    private readonly IErrorPresenter errors;
    private readonly CancellationToken token;
    private readonly Button previous = new() { Content = "Précédente" };
    private readonly Button next = new() { Content = "Suivante" };
    private readonly TextBlock scope = new() { Margin = new Thickness(6) };
    private int generation, offset;
    private Guid person;
    private string heading = "";

    /// <summary>Restores the compared references in the gallery.</summary>
    internal Command Back { get; }

    /// <summary>Builds the hidden page controls of a gallery.</summary>
    /// <param name="workspace">The catalog workspace to read.</param>
    /// <param name="gallery">The gallery shared with the references.</param>
    /// <param name="evidence">The references restored by <see cref="Back"/>.</param>
    /// <param name="returned">Called after the references are restored.</param>
    /// <param name="errors">Presents read failures.</param>
    /// <param name="token">Cancels the reads with their dialog.</param>
    internal PersonFaceBrowser(PeopleWorkspace workspace, FacePortraitGallery gallery, FaceRow[] evidence, Action returned,
        IErrorPresenter errors, CancellationToken token)
    {
        this.workspace = workspace;
        this.gallery = gallery;
        this.errors = errors;
        this.token = token;
        Back = new Command(() =>
        {
            generation++;
            Visibility = Visibility.Collapsed;
            gallery.SetPage(evidence);
            returned();
        });
        Children.Add(new Button { Content = "Revenir aux références", Command = Back });
        Children.Add(previous);
        Children.Add(next);
        Children.Add(scope);
        Visibility = Visibility.Collapsed;
        previous.Click += (_, _) => Read(offset - PageSize);
        next.Click += (_, _) => Read(offset + PageSize);
    }

    /// <summary>Shows the first page of a person.</summary>
    internal void Show(Guid identity, string label)
    {
        person = identity;
        heading = label;
        Read(0);
    }

    /// <summary>Publishes a page only if no newer request replaced it.</summary>
    private void Read(int start)
    {
        int request = ++generation;
        Guid owner = person;
        UiTasks.Start(async () =>
        {
            var rows = await Task.Run(() => workspace.Store.ListOccurrences(new(PersonId: owner, Offset: start, Limit: PageSize + 1)), token);
            if (token.IsCancellationRequested || generation != request) return;
            offset = start;
            Visibility = Visibility.Visible;
            previous.IsEnabled = start > 0;
            next.IsEnabled = rows.Count > PageSize;
            scope.Text = $"{heading} · page {1 + start / PageSize}";
            gallery.SetPage(rows.Take(PageSize).Select(face => new FaceRow(face, heading)).ToArray());
        }, errors);
    }
}
