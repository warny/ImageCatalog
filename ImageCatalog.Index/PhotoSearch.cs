using ImageCatalog.Core;
using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.Json;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore
{
    /// <summary>Returns normalized suggestions from keywords still in use.</summary>
    public string[] SuggestKeywords(string prefix)
    {
        using var db = Connect(readOnly: true);
        using var cmd = Command(db, null, """
            SELECT min(pk.OriginalName) FROM Keyword k JOIN PhotographKeyword pk USING(KeywordId)
            WHERE instr(k.NormalizedName,$text)>0 GROUP BY k.KeywordId ORDER BY k.NormalizedName LIMIT 50
            """, [("$text", KeywordKey(prefix.Normalize()))]);
        using var reader = cmd.ExecuteReader();
        var result = new List<string>();
        while (reader.Read()) result.Add(reader.GetString(0));
        return result.ToArray();
    }

    /// <summary>Searches a consistent snapshot. SQLite interruption stops scans even before the first row.</summary>
    public PhotoPage FindPhotos(PhotoSearch query, int offset = 0, int limit = 80, CancellationToken token = default,
        Action<string>? explain = null, Guid? anchor = null)
    {
        token.ThrowIfCancellationRequested();
        if (offset < 0 || limit is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(limit));
        using var db = Connect(readOnly: true);
        using var tx = db.BeginTransaction(deferred: true);
        using var stop = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
        try
        {
            var filter = new PhotoFilter(query);
            var (source, order) = filter.Build(db, tx);
            token.ThrowIfCancellationRequested();
            using var count = Command(db, tx, "SELECT count(*) " + source, filter.Values);
            long total = (long)count.ExecuteScalar()!;
            token.ThrowIfCancellationRequested();
            if (anchor is Guid selected && total > limit)
            {
                using var rank = Command(db, tx, $"""
                    SELECT position FROM (
                        SELECT p.PhotographId, row_number() OVER (ORDER BY {order.Expression} {order.Direction},p.PhotographRowId)-1 AS position
                        {source}) WHERE PhotographId=$selected
                    """, [.. filter.Values, ("$selected", Bytes(selected))]);
                if (rank.ExecuteScalar() is long position) offset = checked((int)(position / limit * limit));
            }
            if (anchor != null && offset >= total) offset = 0;
            var sql = $"""
                WITH page AS MATERIALIZED (
                    SELECT p.PhotographRowId AS rid, {order.Expression} AS sort {source}
                    ORDER BY sort {order.Direction},rid LIMIT $limit OFFSET $offset)
                SELECT p.PhotographId,p.StorageRootId,r.RootPath,p.RelativePath,p.FileName,
                  coalesce(p.Title,p.DefaultTitle),coalesce(p.Description,p.DefaultDescription),p.CaptureDate,p.Availability,
                  (SELECT group_concat(OriginalName, ', ') FROM PhotographKeyword WHERE PhotographId=p.PhotographId),
                  (SELECT json_group_object(hex(n.PersonId),n.DisplayName) FROM PersonName n WHERE IsPrimary=1 AND n.PersonId IN
                    (SELECT a.PersonId FROM ApplicablePersonAssociation a WHERE a.PhotographId=p.PhotographId
                     AND NOT EXISTS(SELECT 1 FROM PersonLifecycle l WHERE l.PersonId=a.PersonId)
                     AND NOT EXISTS(SELECT 1 FROM PersonMerge m WHERE m.SourcePersonId=a.PersonId))),
                  p.Width,p.Height,p.Orientation,f.HasAnalysis,f.Fields
                FROM page JOIN Photograph p ON p.PhotographRowId=rid JOIN StorageRoot r USING(StorageRootId)
                LEFT JOIN PhotographFacts f USING(PhotographId) ORDER BY page.sort {order.Direction},rid
                """;
            filter.Values.Add(("$limit", limit));
            filter.Values.Add(("$offset", offset));
            if (explain != null)
            {
                using var plan = Command(db, tx, "EXPLAIN QUERY PLAN " + sql, filter.Values);
                using var lines = plan.ExecuteReader();
                while (lines.Read()) explain(lines.GetString(3));
            }
            using var cmd = Command(db, tx, sql, filter.Values);
            using var rows = cmd.ExecuteReader();
            List<PhotoHit> photos = [];
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                string root = rows.GetString(2), relative = rows.GetString(3);
                photos.Add(new(Id((byte[])rows[0]), Id((byte[])rows[1]), root, relative, System.IO.Path.Combine(root, relative),
                    rows.GetString(4), Text(rows, 5), Text(rows, 6), Text(rows, 7), (PhotographAvailability)rows.GetInt32(8),
                    Text(rows, 9) ?? "", JsonSerializer.Deserialize<Dictionary<string,string>>(rows.GetString(10))!
                        .ToDictionary(pair => Guid.ParseExact(pair.Key, "N"), pair => pair.Value), Integer(rows, 11), Integer(rows, 12), Integer(rows, 13),
                    Integer(rows, 14) switch { 1 => AnalysisPresence.Present, 0 => AnalysisPresence.Absent, _ => AnalysisPresence.Unverified },
                    Text(rows, 15)));
            }
            return new(total, photos, offset);
        }
        catch (SqliteException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
    }

    /// <summary>Builds a closed SQL vocabulary and binds all caller values.</summary>
    private sealed class PhotoFilter(PhotoSearch q)
    {
        internal readonly List<(string, object?)> Values = [];
        private readonly List<string> predicates = [];
        private const string Folder = "r.RootPath || '/' || substr(p.RelativePath,1,length(p.RelativePath)-length(p.FileName))";

        /// <summary>Allocates a unique placeholder.</summary>
        private string Bind(object value)
        {
            string key = "$v" + Values.Count;
            Values.Add((key, value));
            return key;
        }

        /// <summary>Quotes only literal tokens, including reserved FTS operators.</summary>
        private string? Words(string input, WordMatch mode)
        {
            if (string.IsNullOrWhiteSpace(input)) return null;
            var tokens = LiteralTerms(input);
            if (tokens.Length == 0) throw new ArgumentException("Saisissez au moins un terme.");
            string expression = mode == WordMatch.Phrase ? "\"" + string.Join(" ", tokens) + "\"" :
                string.Join(mode == WordMatch.Any ? " OR " : " AND ", tokens.Select(s => "\"" + s + "\""));
            return Bind(q.Field == SearchField.Everywhere ? expression : $"{q.Field} : ({expression})");
        }

        /// <summary>Combines independent inclusion and exclusion sets without multiplying photographs.</summary>
        private void Groups<T>(Criteria<T>? groups, string relation, Func<T, object> key)
        {
            if (groups == null) return;
            if (groups.All.Length + groups.Any.Length + groups.None.Length > 64) throw new ArgumentException("Maximum 64 valeurs par groupe.");
            /// <summary>Supports both Unicode compositions stored by earlier catalogs.</summary>
            string Parameters(T value)
            {
                object normalized = key(value);
                if (normalized is string word && word.Normalize(System.Text.NormalizationForm.FormD) is string decomposed && word != decomposed)
                    return Bind(word) + "," + Bind(decomposed);
                return Bind(normalized);
            }
            foreach (var value in groups.All) predicates.Add("p.PhotographId IN (" + relation + " IN (" + Parameters(value) + "))");
            if (groups.Any.Length > 0) predicates.Add("p.PhotographId IN (" + relation + " IN (" + string.Join(",", groups.Any.Select(Parameters)) + "))");
            if (groups.None.Length > 0) predicates.Add("p.PhotographId NOT IN (" + relation + " IN (" + string.Join(",", groups.None.Select(Parameters)) + "))");
        }

        /// <summary>Checks finite interval endpoints before building comparisons.</summary>
        private void Range(string column, Bounds? interval)
        {
            if (interval == null) return;
            if (interval.Min > interval.Max || !double.IsFinite(interval.Min ?? 0) || !double.IsFinite(interval.Max ?? 0))
                throw new ArgumentException("Intervalle invalide.");
            if (interval.Min is double min) predicates.Add(column + ">=" + Bind(min));
            if (interval.Max is double max) predicates.Add(column + "<=" + Bind(max));
        }

        /// <summary>Combines indexed capture time and scoped logical paths, never probing disks.</summary>
        private void Scope()
        {
            if (q.From > q.Until || q.Month is < 1 or > 12 || q.Undated && (q.From != null || q.Until != null || q.Month != null))
                throw new ArgumentException("Période incompatible.");
            if (q.Undated) predicates.Add("p.CaptureDate IS NULL");
            if (q.From is DateOnly start) predicates.Add("p.CaptureDate>=" + Bind(start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
            if (q.Until is DateOnly end) predicates.Add("p.CaptureDate<=" + Bind(end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "Z"));
            if (q.Month is int month) predicates.Add("cast(substr(p.CaptureDate,6,2) as integer)=" + Bind(month));
            if (q.Roots is { Length: > 0 }) predicates.Add("p.StorageRootId IN (" + string.Join(",", q.Roots.Select(id => Bind(Bytes(id)))) + ")");
            if (!string.IsNullOrWhiteSpace(q.Directory))
            {
                string directory = q.Directory.Trim().Replace('\\','/').TrimEnd('/') + "/";
                string path = "rtrim(replace(r.RootPath,char(92),'/'),'/') || '/' || replace(substr(p.RelativePath,1,length(p.RelativePath)-length(p.FileName)),char(92),'/')";
                string value = Bind(directory);
                predicates.Add((q.Recursive ? $"substr({path},1,length({value}))" : $"({path})") + "=" + value + (OperatingSystem.IsWindows() ? " COLLATE NOCASE" : ""));
            }
            if (q.Availability != null) predicates.Add("p.Availability=" + Bind((int)q.Availability));
        }

        /// <summary>Uses the shared lifecycle and review views for current associations.</summary>
        private void States()
        {
            if (q.AnonymousFaces) predicates.Add("""
                p.ContentVerificationPending=0 AND EXISTS(SELECT 1 FROM FaceOccurrence o WHERE o.DetectionId=p.CurrentDetectionId AND o.IsIgnored=0
                  AND NOT EXISTS(SELECT 1 FROM ApplicablePersonAssociation a WHERE a.FaceOccurrenceId=o.FaceOccurrenceId
                    AND NOT EXISTS(SELECT 1 FROM PersonLifecycle l WHERE l.PersonId=a.PersonId)))
                """);
            if (q.Review) predicates.Add($"p.PhotographId IN (SELECT a.PhotographId FROM ApplicablePersonAssociation a JOIN {GroupingReview} g USING(PersonAssociationId) WHERE g.ReviewStatus IN (3,4))");
            if (q.AnonymousRegions) predicates.Add("f.Anonymous=1");
            if (q.Edited) predicates.Add("f.Edited=1");
            if (!Enum.IsDefined(q.Configuration) || !Enum.IsDefined(q.Projection) || !Enum.IsDefined(q.Local) || !Enum.IsDefined(q.Series) ||
                q.Metadata is { } state && !Enum.IsDefined(state)) throw new ArgumentException("État inconnu.");
            if (q.Metadata is { } metadata) predicates.Add("p.MetadataState=" + Bind((int)metadata));
            if (q.Local != LocalCheck.Any)
                predicates.Add("coalesce(json_extract(f.Fields,'$.Local'),'Unknown')=" + Bind(q.Local.ToString()));
            if (q.Series != SeriesCheck.Any)
                predicates.Add("coalesce(json_extract(f.Fields,'$.Series'),'Unknown')=" + Bind(q.Series.ToString()));
            if (q.Configuration != ConfigurationCheck.Any)
                predicates.Add("coalesce(json_extract(f.Fields,'$.Configuration'),'Unknown')=" + Bind(q.Configuration.ToString()));
            if (q.Projection != ProjectionCheck.Any)
                predicates.Add("coalesce(json_extract(f.Fields,'$.Projection'),'Unknown')=" + Bind(q.Projection.ToString()));
            if (q.RevisionStale) predicates.Add("json_extract(f.Fields,'$.RevisionState')='Stale'");
            if (q.DocumentaryStale) predicates.Add("json_extract(f.Fields,'$.Documentary')='Stale'");
            if (q.Analysis != AnalysisPresence.Any) predicates.Add(q.Analysis switch
            {
                AnalysisPresence.Unverified => "f.HasAnalysis IS NULL",
                AnalysisPresence.Absent => "f.HasAnalysis=0",
                _ => "f.HasAnalysis=1"
            });
        }

        /// <summary>Uses only fields captured during indexing.</summary>
        private void Metadata()
        {
            foreach (var (name, value) in new[] { ("Country",q.Country), ("State",q.Region), ("City",q.City),
                ("Location",q.Place), ("Make",q.Make), ("Model",q.Model), ("LensModel",q.Lens) })
                if (!string.IsNullOrWhiteSpace(value)) predicates.Add($"instr(lower(json_extract(f.Fields,'$.{name}')),lower({Bind(value.Trim())}))>0");
            const string located = "(json_extract(f.Fields,'$.GPSLatitude') IS NOT NULL AND json_extract(f.Fields,'$.GPSLongitude') IS NOT NULL)";
            // An unreadable companion may hold coordinates: only a verified one proves their absence.
            if (q.Gps != null) predicates.Add(q.Gps.Value ? located : "f.HasAnalysis IS NOT NULL AND NOT " + located);
            if (!string.IsNullOrWhiteSpace(q.Format))
            {
                string suffix = Bind("." + q.Format.Trim().TrimStart('.'));
                predicates.Add($"substr(p.FileName,-length({suffix}))={suffix} COLLATE NOCASE");
            }
            Range("json_extract(f.Fields,'$.GPSLatitude')", q.Latitude);
            Range("json_extract(f.Fields,'$.GPSLongitude')", q.Longitude);
            Range("p.Width", q.Width);
            Range("p.Height", q.Height);
            if (q.Orientation != null) predicates.Add("p.Orientation=" + Bind(q.Orientation.Value));
            Range("json_extract(f.Fields,'$.Iso')", q.Iso);
            Range("json_extract(f.Fields,'$.FocalLength')", q.Focal);
            Range("json_extract(f.Fields,'$.Aperture')", q.Aperture);
            Range("json_extract(f.Fields,'$.ExposureTime')", q.Exposure);
        }

        /// <summary>Resolves absorbed identities within the query snapshot and rejects missing references.</summary>
        internal (string Source, (string Expression, string Direction) Order) Build(SqliteConnection db, SqliteTransaction tx)
        {
            if (q.Orientation is < 1 or > 8 || q.Availability is { } availability && !Enum.IsDefined(availability) ||
                !Enum.IsDefined(q.Field) || !Enum.IsDefined(q.Match) || !Enum.IsDefined(q.Analysis) || !Enum.IsDefined(q.Order))
                throw new ArgumentException("Critère inconnu.");
            var search = Words(q.Text, q.Match);
            var exclude = Words(q.Exclude, WordMatch.Any);
            if (exclude != null) predicates.Add($"p.PhotographRowId NOT IN (SELECT rowid FROM PhotographSearch WHERE PhotographSearch MATCH {exclude})");
            Groups(q.Keywords, "SELECT pk.PhotographId FROM PhotographKeyword pk JOIN Keyword k USING(KeywordId) WHERE k.NormalizedName",
                value => KeywordKey(value.Normalize()));
            Groups(q.People, "SELECT a.PhotographId FROM ApplicablePersonAssociation a " +
                (q.Confirmed ? "JOIN PersonAssociation c USING(PersonAssociationId) WHERE c.ConfirmedUtc IS NOT NULL AND " : "WHERE ") +
                "NOT EXISTS(SELECT 1 FROM PersonLifecycle l WHERE l.PersonId=a.PersonId) AND a.PersonId",
                id => Bytes(ResolvePersonId(db, tx, id)));
            Scope();
            Metadata();
            States();
            string source = "FROM Photograph p JOIN StorageRoot r USING(StorageRootId) LEFT JOIN PhotographFacts f USING(PhotographId) ";
            if (search != null)
            {
                source += "JOIN PhotographSearch ON PhotographSearch.rowid=p.PhotographRowId ";
                predicates.Add("PhotographSearch MATCH " + search);
            }
            string order = q.Order switch
            {
                PhotoOrder.File => "p.FileName COLLATE NOCASE", PhotoOrder.Title => "coalesce(p.Title,p.DefaultTitle) COLLATE NOCASE",
                PhotoOrder.Folder => Folder, PhotoOrder.Modified => "p.LastWriteUtc",
                PhotoOrder.Relevance when search != null => "PhotographSearch.rank",
                _ => "p.CaptureDate"
            };
            return (source + (predicates.Count == 0 ? "" : "WHERE " + string.Join(" AND ", predicates)), (order, q.Descending ? "DESC" : "ASC"));
        }
    }
}
