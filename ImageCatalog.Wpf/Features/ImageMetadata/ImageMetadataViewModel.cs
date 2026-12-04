using System.IO;
using ImageCatalog.Formats.Metadata;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.ImageMetadata;

/// <summary>Owns the consultation state of one logical image across recycled controls.</summary>
public sealed class ImageMetadataViewModel(string path, IImageMetadataService service, IErrorPresenter? errors = null) : ViewModel
{
    private CancellationTokenSource? active;
    private int viewers;
    private bool retired;
    private XmpCompanion companion = new(null);
    public string Name { get; } = Path.GetFileName(path);
    public string InitialFormat { get; } = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
    internal string? FaceCompanion => companion.Ambiguous is null && companion.Alternative is null ? companion.Selected : null;
    internal event Action? CompanionChanged;
    internal long CompanionRevision { get; private set; }
    public bool HasXmp => companion.Exists;
    public string? CompanionName => Path.GetFileName(companion.Selected ?? companion.Ambiguous);
    public string XmpStatus => !HasXmp ? "Aucun fichier XMP associé" :
        companion.Ambiguous is not null ? "Fichier XMP associé présent · association ambiguë" :
        "Fichier XMP associé présent";
    public string BadgeHint => Warning is null ? XmpStatus : $"{XmpStatus}\n{Warning}";
    public string? CompanionNotice => string.Join("\n", new[]
    {
        companion.Alternative is { } alternate ? $"Autre compagnon détecté : {Path.GetFileName(alternate)}." : null,
        companion.Ambiguous is { } ambiguous ? $"Compagnon non attribué de façon certaine : {Path.GetFileName(ambiguous)}." : null
    }.Where(message => message is not null));
    public bool IsLoading => active is not null;
    public string? Warning { get; private set; }
    public IReadOnlyList<MetadataGroup> Groups { get; private set; } = [];

    /// <summary>Updates presence information independently from an optional full read.</summary>
    public void SetCompanion(XmpCompanion value, bool refresh)
    {
        if (retired || (!refresh && companion == value)) return;
        companion = value;
        CompanionRevision++;
        CompanionChanged?.Invoke();
        Notify(nameof(HasXmp));
        Notify(nameof(XmpStatus));
        Notify(nameof(BadgeHint));
        Notify(nameof(CompanionName));
        Notify(nameof(CompanionNotice));
        Cancel();
        if (viewers > 0) Start();
    }

    /// <summary>Begins a lazy read when a tooltip or details control becomes visible.</summary>
    public void Realize()
    {
        if (retired) return;
        if (++viewers == 1) Start();
    }

    /// <summary>Releases results when the last visible consumer detaches.</summary>
    public void Unrealize()
    {
        if (viewers <= 0 || --viewers != 0) return;
        Cancel();
    }

    /// <summary>Invalidates all work for a photo removed from the current gallery.</summary>
    public void Retire()
    {
        retired = true;
        viewers = 0;
        Cancel();
    }

    /// <summary>Creates a request before handing it to the UI task boundary.</summary>
    private void Start()
    {
        var request = new CancellationTokenSource();
        active = request;
        Notify(nameof(IsLoading));
        UiTasks.Start(() => ReadAsync(request, companion), errors);
    }

    /// <summary>Publishes only the matching active request.</summary>
    private async Task ReadAsync(CancellationTokenSource request, XmpCompanion snapshot)
    {
        using (request)
        {
            try
            {
                var data = await service.LoadAsync(path, snapshot, request.Token);
                if (!ReferenceEquals(request, active)) return;
                Groups = FrenchMetadataFormatter.Format(data);
                Warning = data.Warnings.Count > 0 ? string.Join("\n", data.Warnings) : null;
                Notify(nameof(Groups));
                Notify(nameof(Warning));
                Notify(nameof(BadgeHint));
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            finally
            {
                if (ReferenceEquals(active, request))
                {
                    active = null;
                    Notify(nameof(IsLoading));
                }
            }
        }
    }

    /// <summary>Invalidates late completions and drops metadata references.</summary>
    private void Cancel()
    {
        var previous = active;
        active = null;
        previous?.Cancel();
        Groups = [];
        Warning = null;
        Notify(nameof(IsLoading));
        Notify(nameof(Groups));
        Notify(nameof(Warning));
        Notify(nameof(BadgeHint));
    }
}
