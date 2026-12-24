using ImageCatalog.Core;
using ImageCatalog.Formats.Metadata;
using System.Text.Json;
using System.Xml.Linq;

namespace ImageCatalog.Formats;

public sealed partial class XmpFaceCache
{
    /// <summary>Describes only the three semantic fields from the actual merged RDF tree.</summary>
    private sealed record Fields(string? Title, string? Description, string[] Terms)
    {
        /// <summary>Compares physical values independently of changes to internal provenance.</summary>
        public string Describe(Fields before, EditorialSource? source)
        {
            /// <summary>Labels the observed change without guessing editorial intent.</summary>
            static string Action(string? prior, string? value, bool? owned) =>
                prior == value ? owned == false ? "conservé" : "inchangé" : prior == null ? "créé" : "remplacé";
            string keywords = Terms.SequenceEqual(before.Terms) ? "inchangés" : before.Terms.Length == 0 ? "créés" :
                source?.Policy.Keywords == EditorialMode.Replace ? "remplacés" : "fusionnés";
            return $"Titre ({Action(before.Title, Title, source?.OwnTitle)}) · {Title}\n" +
                $"Description ({Action(before.Description, Description, source?.OwnDescription)}) · {Description}\n" +
                $"Mots-clés ({keywords}) · {string.Join(", ", Terms)}";
        }
    }

    /// <summary>Returns the selected fields only after the guarded writer succeeds.</summary>
    private async Task<SidecarWriteResult> CommitAsync(ReferenceInput input, ReferencedText text, ReferenceHistory? history,
        bool inference, bool simulate, CancellationToken token)
    {
        var observed = await ObserveAsync(input.Path, input.Configuration, token);
        var current = observed.Input;
        if (current.Stamp != input.Stamp || current.ContextKey != input.ContextKey || current.Visual != input.Visual || current.EditorialKey != input.EditorialKey)
            throw new IOException("Projection ou provenance modifiée depuis la capture.");
        var publication = new AnalysisPublication(this, input, observed, text, history, inference);
        // This capture was just byte-checked. The campaign still performs its final series barrier.
        if (publication.IsAlreadyPublished)
            return new SidecarWriteResult(false, current.CompanionHash) { EditorialKey = current.EditorialKey, SemanticResult = publication.Describe() };
        var result = await XmpSidecarWriter.UpdateAsync(observed.Path, publication.Merge, () =>
        {
            if (SourceStamp.Read(input.Path) != input.Stamp || ResolveForWrite(input.Path) != observed.Path)
                throw new IOException("Photographie modifiée.");
        }, token, simulate, expected: observed.Bytes);
        return result with { SemanticResult = publication.Describe(), EditorialKey = publication.EditorialKey };
    }

    /// <summary>Prepares the sealed record of one photograph, then merges it into its companion.</summary>
    private sealed class AnalysisPublication
    {
        private readonly XmpFaceCache cache;
        private readonly ReferenceInput input;
        private readonly Observation observed;
        private readonly AnalysisRecord? old;
        private readonly ReferencedText text;
        private readonly bool inference;
        private readonly PersonReferences context;
        private readonly string title, description;
        private readonly string[] terms;
        private EditorialSource? source;
        private string[] additions = [];
        private AnalysisRecord record;
        private Fields retained;

        /// <summary>Resolves the text and decides the ownership of each keyword before any mutation.</summary>
        public AnalysisPublication(XmpFaceCache cache, ReferenceInput input, Observation observed, ReferencedText text,
            ReferenceHistory? history, bool inference)
        {
            this.cache = cache;
            this.input = input;
            this.observed = observed;
            this.text = text;
            this.inference = inference;
            old = observed.Old;
            retained = observed.Before;
            context = new(1, 1, observed.Input.People, observed.Input.Faces);
            terms = context.ResolveKeywords(text.Keywords);
            title = context.Resolve(text.Title);
            description = context.Resolve(text.Description);
            source = inference ? observed.Source : old?.Source;
            if (inference && source != null) (source, additions) = PlanKeywords(source);
            var managed = inference ? ManageTemplates() : old?.ManagedTerms;
            record = Seal(new(history == null ? 1 : 2, input.Visual, input.Configuration, text, "", history, source,
                managed is { Count: > 0 } ? managed : null));
        }

        /// <summary>Indicates that a new inference reproduced the published record without pending recovery.</summary>
        public bool IsAlreadyPublished => inference && !observed.PendingRecovery && !RecordChanged && observed.Input.CompanionHash != null;

        /// <summary>Identifies the published editorial state.</summary>
        public string EditorialKey => Fingerprint(record with { Published = "" });

        /// <summary>Compares the companion fields with those captured before publication.</summary>
        public string Describe() => retained.Describe(observed.Before, source);

        /// <summary>Compares the complete private provenance.</summary>
        private bool RecordChanged => old == null || old.Published != record.Published ||
            old.Configuration != record.Configuration || old.Visual != record.Visual;

        /// <summary>Binds the record to its visible fields, including those kept by the policy.</summary>
        private AnalysisRecord Seal(AnalysisRecord value) => value with
        {
            Published = PublicationKey(value, source?.OwnTitle == false ? source.FixedTitle : title,
                source?.OwnDescription == false ? source.FixedDescription : description)
        };

        /// <summary>Applies the keyword policy and records only the terms introduced by this analysis.</summary>
        private (EditorialSource Source, string[] Additions) PlanKeywords(EditorialSource baseline)
        {
            var policy = baseline.Policy;
            var incoming = baseline.OriginalTerms ?? [];
            bool replace = policy.Keywords == EditorialMode.Replace;
            bool hasKeywords = baseline.Keywords.Length + baseline.Generated.Length > 0 ||
                incoming.Length > 0 && policy.Technical is RestoreMode.Complete or RestoreMode.Reconstruct;
            bool generate = replace || policy.Keywords == EditorialMode.Merge || policy.Keywords == EditorialMode.Complete && !hasKeywords;
            var accepted = terms.Where(term => replace || !Has(baseline.Suppressed ?? [], term)).DistinctBy(XmpMerge.TermKey).ToArray();
            var existing = baseline.Keywords.Concat(baseline.ExternalTerms ?? []).Concat(incoming).Select(XmpMerge.TermKey).ToHashSet();
            var owned = baseline.Introduced ?? [];
            if (generate)
                owned = owned.Concat(accepted.Where(term => !existing.Contains(XmpMerge.TermKey(term)))).DistinctBy(XmpMerge.TermKey).ToArray();
            if (replace) owned = owned.Where(term => Has(accepted, term)).ToArray();
            return (baseline with
            {
                Generated = generate ? accepted : baseline.Generated,
                Introduced = owned,
                Suppressed = replace ? [] : baseline.Suppressed
            }, generate ? accepted : []);
        }

        /// <summary>Associates the keyword templates with the literals this analysis may later rename.</summary>
        private Dictionary<string, string> ManageTemplates()
        {
            var managed = new Dictionary<string, string>();
            for (int i = 0; i < terms.Length; i++)
            {
                var term = terms[i];
                var template = text.Keywords[i];
                if (!PersonReferences.IsKeywordTemplate(template) || Has(text.Keywords, term)) continue;
                bool alreadyManaged = old?.ManagedTerms?.GetValueOrDefault(template) == term && Has(observed.Before.Terms, term);
                bool introduced = source == null ? !Has(observed.Before.Terms, term) :
                    Has(additions, term) && Has(source.Introduced ?? [], term);
                if (introduced || alreadyManaged) managed[template] = term;
            }
            RetainTemplates(managed);
            return managed;
        }

        /// <summary>Keeps the exact templates of an earlier response when a merge leaves their literals in the bag.</summary>
        /// <remarks>They stay separate from the new model output, and a user literal is never adopted.</remarks>
        private void RetainTemplates(Dictionary<string, string> managed)
        {
            if (source == null || source.Policy.Keywords == EditorialMode.Replace || old?.ManagedTerms == null) return;
            foreach (var (template, literal) in old.ManagedTerms)
                if (observed.Before.Terms.Contains(literal) && !text.Keywords.Contains(literal) && context.Resolve(template) == literal)
                    managed.TryAdd(template, literal);
            var templates = managed.Keys.Except(text.Keywords).ToArray();
            if (templates.Length > 0) source = source with { RetainedTemplates = templates };
        }

        /// <summary>Merges the recovered metadata, the authorized text and its provenance.</summary>
        public void Merge(IReadOnlyList<XElement> all, XElement target, bool exists)
        {
            if (exists != (observed.Bytes != null)) throw new IOException("Compagnon apparu ou disparu.");
            List<string> changes = [];
            var edits = ReadCorrections(all, input.Stamp);
            if (edits != null && inference) ReleaseReplacedEdits(all, target, edits);
            if (inference && source != null)
                cache.Original(input.Path, input.Stamp).Merge(all, target, source.Policy.Technical, changes,
                    analysis: edits?.Keywords == true || old != null && old.Source?.Policy.Technical != RestoreMode.Preserve,
                    mergeTerms: source.Policy.Keywords == EditorialMode.Merge,
                    protectTitle: edits?.Title != null, protectDescription: edits?.Description != null);
            if (!inference && record.ManagedTerms != null) record = Seal(RefreshTerms(record, all, context));
            if (RecordChanged) WriteRecord(all, target, changes);
            var tree = all.ToArray();
            retained = new(Editorial(tree, "title"), Editorial(tree, "description"), XmpMerge.Values(XmpMerge.Find(tree, Dublin + "subject")));
        }

        /// <summary>Forgets the manual status of fields explicitly replaced by the policy.</summary>
        private void ReleaseReplacedEdits(IReadOnlyList<XElement> all, XElement target, Corrections edits)
        {
            if (source == null) throw new InvalidDataException("Politique éditoriale requise pour une photo annotée.");
            var next = edits with
            {
                Title = source.Policy.Title == EditorialMode.Replace ? null : edits.Title,
                Description = source.Policy.Description == EditorialMode.Replace ? null : edits.Description,
                Keywords = edits.Keywords && source.Policy.Keywords != EditorialMode.Replace
            };
            if (next != edits) StoreCorrections(all, target, next);
        }

        /// <summary>Writes the owned fields, then the sealed private record.</summary>
        private void WriteRecord(IReadOnlyList<XElement> all, XElement target, List<string> changes)
        {
            var merge = new XmpMerge(all, target, changes);
            if (source?.OwnTitle != false) WriteEditorial(merge, "title", title);
            if (source?.OwnDescription != false) WriteEditorial(merge, "description", description);
            if (source == null && inference && (old == null || !old.Text.Keywords.SequenceEqual(text.Keywords)))
                additions = terms;
            if (additions.Length > 0)
                merge.Apply(XmpMerge.Array(Dublin + "subject", "Bag", additions),
                    source?.Policy.Keywords == EditorialMode.Replace ? MergeAction.Replace : MergeAction.Merge);
            var json = JsonSerializer.Serialize(record);
            if (GetProperty(all, Analysis) is { } existing) existing.Value = json;
            else target.Add(new XElement(Analysis, json));
        }
    }
}
