using ImageCatalog.Core;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Features.PhotoEditor;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace ImageCatalog.Wpf.WindowsTests;

internal static partial class Program
{
    /// <summary>Exercises the real WPF document, embedded identity and selective draft updates on the STA.</summary>
    private static async Task CheckPhotoEditorAsync()
    {
        var folder = Directory.CreateTempSubdirectory("imagecatalog-editor-");
        try
        {
            string path = Path.Combine(folder.FullName, "test.jpg");
            using (var picture = new ImageMagick.MagickImage(ImageMagick.MagickColors.Coral, 120, 80))
                picture.Write(path);
            var store = CatalogStore.Create(Path.Combine(folder.FullName, "test.imc"));
            await new CatalogIndexer(store, store.GetOrAddRoot(folder.FullName)).SynchronizeAsync(path, default);
            var initial = await store.OpenEditorAsync(path);
            var person = initial.Create("Zoé");
            initial.Title = EditorialText.Template([new("Avec "), initial.Mention(person), new(" !")]);
            initial.Description = EditorialText.Template([new("Été\n\n東京")]);
            initial.AddZone(new(.1f, 0, .6f, .8f));
            await initial.SaveAsync();
            var session = await store.OpenEditorAsync(path);
            var editor = new PhotoEditorWindow(session) { ShowActivated = false, ShowInTaskbar = false };
            editor.Show();
            try
            {
                var title = (RichTextBox)editor.FindName("Caption");
                var keywords = (TextBox)editor.FindName("Terms");
                var photo = (Image)editor.FindName("Photo");
                for (int i = 0; i < 100 && photo.Source == null; i++) await Task.Delay(50);
                Check(photo.Source != null && !session.Dirty, "The oriented editor opens without dirtying the photo.");
                keywords.Text = "Lac";
                Check(session.Title == initial.Title && session.Description == initial.Description && session.Dirty,
                    "Unrelated edits preserve the original documents.");
                title.AppendText(" Paris");
                Check(session.Parts(session.Title).Single(p => p.Target != null).Target == person.Uri,
                    "Editing a suffix preserves the identity element.");
                title.SelectAll();
                title.Selection.Text = "Zoé";
                Check(session.Parts(session.Title).All(p => p.Target == null), "Typing the label does not restore a pointer.");
                title.Undo();
                Check(session.Parts(session.Title).Any(p => p.Target == person.Uri), "Undo restores the identity.");
            }
            finally
            {
                session.Title = initial.Title;
                session.Description = initial.Description;
                session.Keywords = initial.Keywords;
                editor.Close();
            }
        }
        finally { folder.Delete(recursive: true); }
    }
}
