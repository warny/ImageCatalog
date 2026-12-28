using ImageCatalog.Core;
using ImageCatalog.Wpf.Features.PhotoEditor;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace ImageCatalog.Wpf.Features.Search;

/// <summary>Maps the search editor to portable criteria and restores album definitions.</summary>
public partial class SearchWindow
{
    private readonly Dictionary<string,TextBox> fields = [];
    private readonly List<(int Group, Guid Id, string Label)> people = [];
    private readonly List<(int Group, string Word)> terms = [];
    private static readonly string[] Groups = ["Tous", "Au moins un", "Aucun"];
    private CancellationTokenSource? suggestions;

    /// <summary>Creates compact range and metadata controls using the active application style.</summary>
    private void InitializeCriteria()
    {
        Match.ItemsSource = new[] { "Tous les termes", "Au moins un terme", "Expression exacte" };
        Field.ItemsSource = new[] { "Tous les champs", "Titre", "Description", "Mots-clés", "Personnes", "Nom de fichier" };
        PersonGroup.ItemsSource = TermGroup.ItemsSource = Groups;
        PersonGroup.SelectedIndex = TermGroup.SelectedIndex = 0;
        Available.ItemsSource = new[] { "Tous les supports", "Accessible", "Photo disparue", "Support indisponible" };
        Gps.ItemsSource = new[] { "GPS indifférent", "Avec GPS", "Sans GPS" };
        XmpState.ItemsSource = new[] { "Tous les XMP", "XMP absent", "XMP valide", "XMP invalide", "XMP ambigu", "XMP inaccessible", "XMP modifié" };
        LocalState.ItemsSource = new[] { "Tous les états locaux", "Compatible localement", "Noms à résoudre", "Observation obsolète", "Projection invalide", "Conflit", "Erreur de lecture", "Observation absente", "Classique ou externe", "Non contrôlé" };
        SeriesState.ItemsSource = new[] { "Toutes les séries", "Série contrôlée compatible", "Série obsolète", "Série incomplète", "Série indéterminée", "Consolidation désactivée", "Observation à consolider" };
        ConfigurationState.ItemsSource = new[] { "Toutes les configurations", "Modèle et consigne compatibles", "Configuration modifiée", "Configuration indéterminée" };
        ProjectionState.ItemsSource = new[] { "Toutes les projections", "Personnes synchronisées", "Personnes à synchroniser", "Projection conflictuelle", "Projection indéterminée" };
        Semantic.ItemsSource = new[] { "Toutes les analyses", "Analyse présente", "Sans analyse", "Non vérifié" };
        Order.ItemsSource = new[] { "Pertinence", "Date de prise de vue", "Fichier", "Titre", "Répertoire", "Modification" };
        Mode.ItemsSource = new[] { "Galerie", "Liste détaillée", "Grand format" };
        foreach (var label in new[] { "Pays", "Région", "Ville", "Lieu" }) AddField(Geography, label);
        foreach (var label in new[] { "Marque", "Modèle", "Objectif", "Format", "Orientation EXIF (1–8)" }) AddField(Technical, label);
        Technical.Children.Add(new TextBlock { Text = "Intervalles • min … max", FontWeight = FontWeights.SemiBold });
        foreach (var label in new[] { "ISO", "Focale (mm)", "Ouverture", "Exposition (s)", "Largeur", "Hauteur", "Latitude", "Longitude" })
        {
            var host = label is "Latitude" or "Longitude" ? Geography : Technical;
            host.Children.Add(new TextBlock { Text = label });
            var row = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2 };
            host.Children.Add(row);
            foreach (var suffix in new[] { " min", " max" })
            {
                var box = new TextBox { ToolTip = label + suffix };
                fields[label + suffix] = box;
                row.Children.Add(box);
            }
        }
        Apply(new());
        foreach (var text in fields.Values.Concat([Words, Exclude, Folder, Month, Year]))
            text.TextChanged += (_, _) => QueueSearch();
        foreach (var box in new[] { Match, Field, Available, Gps, Semantic, XmpState, LocalState, SeriesState, ConfigurationState, ProjectionState, Order })
            box.SelectionChanged += (_, _) => QueueSearch();
        foreach (var check in new[] { Descending, RevisionDue, DocumentDue, AnonymousFaces, AnonymousRegions, Review, Edited, Undated, Confirmed, Recursive })
            check.Click += (_, _) => QueueSearch();
        StartDate.SelectedDateChanged += (_, _) => QueueSearch();
        EndDate.SelectedDateChanged += (_, _) => QueueSearch();
        Roots.SelectionChanged += (_, _) => QueueSearch();
        Term.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler(Suggest));
    }

    /// <summary>Registers a labeled text input.</summary>
    private void AddField(StackPanel parent, string label)
    {
        parent.Children.Add(new TextBlock { Text = label });
        fields[label] = new TextBox();
        parent.Children.Add(fields[label]);
    }

    /// <summary>Reads an optional invariant integer.</summary>
    private static int? Number(TextBox box) => string.IsNullOrWhiteSpace(box.Text) ? null : int.Parse(box.Text, CultureInfo.InvariantCulture);

    /// <summary>Accepts French decimal commas and open interval endpoints.</summary>
    private Bounds? Range(string label)
    {
        string lower = fields[label + " min"].Text.Trim(), upper = fields[label + " max"].Text.Trim();
        return lower == "" && upper == "" ? null : new(
            lower == "" ? null : double.Parse(lower.Replace(',', '.'), CultureInfo.InvariantCulture),
            upper == "" ? null : double.Parse(upper.Replace(',', '.'), CultureInfo.InvariantCulture));
    }

    /// <summary>Captures a detached immutable request on the dispatcher.</summary>
    internal PhotoSearch Capture()
    {
        var year = Number(Year);
        if (year != null && (StartDate.SelectedDate != null || EndDate.SelectedDate != null))
            throw new ArgumentException("Choisissez une année ou un intervalle de dates.");
        return new(Words.Text, (WordMatch)Match.SelectedIndex, Exclude.Text, (SearchField)Field.SelectedIndex,
            new(people.Where(x => x.Group == 0).Select(x => x.Id).ToArray(), people.Where(x => x.Group == 1).Select(x => x.Id).ToArray(),
                people.Where(x => x.Group == 2).Select(x => x.Id).ToArray()),
            new(terms.Where(x => x.Group == 0).Select(x => x.Word).ToArray(), terms.Where(x => x.Group == 1).Select(x => x.Word).ToArray(),
                terms.Where(x => x.Group == 2).Select(x => x.Word).ToArray()), Confirmed.IsChecked == true,
            year != null ? new DateOnly(year.Value,1,1) : StartDate.SelectedDate is DateTime start ? DateOnly.FromDateTime(start) : null,
            year != null ? new DateOnly(year.Value,12,31) : EndDate.SelectedDate is DateTime end ? DateOnly.FromDateTime(end) : null,
            Undated.IsChecked == true, Number(Month), Roots.SelectedItems.Cast<CatalogStorageRoot>().Select(r => r.StorageRootId).ToArray(),
            Folder.Text, Recursive.IsChecked == true, Available.SelectedIndex <= 0 ? null : (PhotographAvailability)(Available.SelectedIndex-1),
            fields["Pays"].Text, fields["Région"].Text, fields["Ville"].Text, fields["Lieu"].Text, Gps.SelectedIndex == 0 ? null : Gps.SelectedIndex == 1,
            fields["Marque"].Text, fields["Modèle"].Text, fields["Objectif"].Text, fields["Format"].Text,
            Range("ISO"), Range("Focale (mm)"), Range("Ouverture"), Range("Exposition (s)"), Range("Largeur"), Range("Hauteur"),
            Number(fields["Orientation EXIF (1–8)"]), (AnalysisPresence)Semantic.SelectedIndex, AnonymousFaces.IsChecked == true,
            AnonymousRegions.IsChecked == true, Review.IsChecked == true, Edited.IsChecked == true, (PhotoOrder)Order.SelectedIndex,
            Descending.IsChecked == true, Range("Latitude"), Range("Longitude"),
            XmpState.SelectedIndex <= 0 ? null : (CatalogMetadataState)(XmpState.SelectedIndex - 1),
            (LocalCheck)LocalState.SelectedIndex, (SeriesCheck)SeriesState.SelectedIndex,
            RevisionDue.IsChecked == true, DocumentDue.IsChecked == true,
            (ConfigurationCheck)ConfigurationState.SelectedIndex, (ProjectionCheck)ProjectionState.SelectedIndex);
    }

    /// <summary>Restores an album without generating intermediate searches.</summary>
    internal void Apply(PhotoSearch q, Dictionary<Guid,string>? names = null)
    {
        filling = true;
        try
        {
            Words.Text = q.Text;
            Exclude.Text = q.Exclude;
            Field.SelectedIndex = (int)q.Field;
            Match.SelectedIndex = (int)q.Match;
            Confirmed.IsChecked = q.Confirmed;
            Order.SelectedIndex = (int)q.Order;
            Descending.IsChecked = q.Descending;
            StartDate.SelectedDate = q.From?.ToDateTime(TimeOnly.MinValue);
            EndDate.SelectedDate = q.Until?.ToDateTime(TimeOnly.MinValue);
            Year.Clear();
            Month.Text = q.Month?.ToString() ?? "";
            Undated.IsChecked = q.Undated;
            Roots.UnselectAll();
            foreach (var root in Roots.Items.Cast<CatalogStorageRoot>())
                if (q.Roots?.Contains(root.StorageRootId) == true) Roots.SelectedItems.Add(root);
            Folder.Text = q.Directory;
            Recursive.IsChecked = q.Recursive;
            Available.SelectedIndex = q.Availability == null ? 0 : (int)q.Availability + 1;
            Gps.SelectedIndex = q.Gps == null ? 0 : q.Gps.Value ? 1 : 2;
            XmpState.SelectedIndex = q.Metadata is { } state ? (int)state + 1 : 0;
            LocalState.SelectedIndex = (int)q.Local;
            SeriesState.SelectedIndex = (int)q.Series;
            ConfigurationState.SelectedIndex = (int)q.Configuration;
            ProjectionState.SelectedIndex = (int)q.Projection;
            RevisionDue.IsChecked = q.RevisionStale;
            DocumentDue.IsChecked = q.DocumentaryStale;
            Semantic.SelectedIndex = (int)q.Analysis;
            AnonymousFaces.IsChecked = q.AnonymousFaces;
            AnonymousRegions.IsChecked = q.AnonymousRegions;
            Review.IsChecked = q.Review;
            Edited.IsChecked = q.Edited;
            fields["Pays"].Text = q.Country;
            fields["Région"].Text = q.Region;
            fields["Ville"].Text = q.City;
            fields["Lieu"].Text = q.Place;
            fields["Marque"].Text = q.Make;
            fields["Modèle"].Text = q.Model;
            fields["Objectif"].Text = q.Lens;
            fields["Format"].Text = q.Format;
            fields["Orientation EXIF (1–8)"].Text = q.Orientation?.ToString() ?? "";
            foreach (var (label, range) in new[] { ("ISO",q.Iso), ("Focale (mm)",q.Focal), ("Ouverture",q.Aperture),
                ("Exposition (s)",q.Exposure), ("Largeur",q.Width), ("Hauteur",q.Height), ("Latitude",q.Latitude), ("Longitude",q.Longitude) })
            {
                fields[label + " min"].Text = range?.Min?.ToString() ?? "";
                fields[label + " max"].Text = range?.Max?.ToString() ?? "";
            }
            people.Clear();
            terms.Clear();
            Term.Text = "";
            for (int i = 0; i < 3; i++)
            {
                if (q.People is { } p)
                    foreach (var id in new[] { p.All,p.Any,p.None }[i]) people.Add((i,id,names?.GetValueOrDefault(id) ?? id.ToString()));
                if (q.Keywords is { } k)
                    foreach (var word in new[] { k.All,k.Any,k.None }[i]) terms.Add((i,word));
            }
            Chips();
        }
        finally { filling = false; }
    }

    /// <summary>Displays removable filters with their group and stable identity.</summary>
    private void Chips()
    {
        Persons.Children.Clear();
        Terms.Children.Clear();
        foreach (var item in people)
        {
            var button = new Button { Content = $"{Groups[item.Group]} · {item.Label} ×", ToolTip = item.Id.ToString() };
            button.Click += (_, _) => { people.Remove(item); Chips(); QueueSearch(); };
            Persons.Children.Add(button);
        }
        foreach (var item in terms)
        {
            var button = new Button { Content = $"{Groups[item.Group]} · {item.Word} ×" };
            button.Click += (_, _) => { terms.Remove(item); Chips(); QueueSearch(); };
            Terms.Children.Add(button);
        }
    }

    /// <summary>Uses the global R7 picker in read-only mode.</summary>
    private void AddPerson(object sender, RoutedEventArgs args)
    {
        if (Store is not { } store) return;
        var dialog = new PersonPicker(this, null, true, false, store);
        if (dialog.ShowDialog() != true || dialog.Choice is not { Id: Guid id } person || Store != store) return;
        if (!people.Any(x => x.Id == id && x.Group == PersonGroup.SelectedIndex))
            people.Add((PersonGroup.SelectedIndex,id,person.Name));
        Chips();
        QueueSearch();
    }

    /// <summary>Completes exact keyword spelling without blocking text input.</summary>
    private async void Suggest(object sender, TextChangedEventArgs args)
    {
        suggestions?.Cancel();
        if (filling || Store is not { } store || args.OriginalSource is not TextBox box || box.Text.Length == 0) return;
        using var request = new CancellationTokenSource();
        suggestions = request;
        string input = box.Text;
        try
        {
            await Task.Delay(200, request.Token);
            var results = await Task.Run(() => store.SuggestKeywords(input), request.Token);
            if (request.IsCancellationRequested || Store != store || box.Text != input) return;
            Term.ItemsSource = results;
            Term.IsDropDownOpen = results.Length > 0 && box.IsKeyboardFocused;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Fail(ex); }
        finally { if (suggestions == request) suggestions = null; }
    }

    /// <summary>Adds one complete keyword, preserving punctuation and spaces.</summary>
    private void AddKeyword(object sender, RoutedEventArgs args)
    {
        string word = Term.Text.Trim().Normalize();
        if (word.Length == 0) return;
        if (!terms.Contains((TermGroup.SelectedIndex, word))) terms.Add((TermGroup.SelectedIndex,word));
        Term.Text = "";
        Chips();
        QueueSearch();
    }
}
