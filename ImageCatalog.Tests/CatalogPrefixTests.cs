using ImageCatalog.Index;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Tests;

/// <summary>Exercises UUID prefix boundaries and the pre-migration SQLite backup.</summary>
internal static class CatalogPrefixTests
{
    /// <summary>Checks exact bit substitution, parallel generation and historical backup consistency.</summary>
    internal static void Run(string root, Action<bool, string> assert)
    {
        Guid sample = Guid.Parse("01890abc-def1-7abc-bdef-123456789abc");
        byte[] source = sample.ToByteArray(bigEndian: true);
        foreach (int prefix in (int[])[0, 1, 0xff, 0x100, 0xffff, 0x10000, 0x123456, 0xabcdef, 0xffffff])
        {
            Guid result = new CatalogIdGenerator(prefix).Apply(sample);
            byte[] generated = result.ToByteArray(bigEndian: true);
            assert(result.Version == 7 && (generated[8] & 0xc0) == 0x80 && ReadPrefix(result) == prefix &&
                generated.AsSpan(0, 8).SequenceEqual(source.AsSpan(0, 8)) &&
                (generated[11] & 0x3f) == (source[11] & 0x3f) && generated.AsSpan(12).SequenceEqual(source.AsSpan(12)),
                "The network-order UUID prefix only replaces bits 66–89.");
        }
        foreach (int invalid in (int[])[-1, 0x1000000])
        {
            try { _ = new CatalogIdGenerator(invalid); assert(false, "Reject an invalid catalog prefix."); }
            catch (ArgumentOutOfRangeException) { assert(true, "Reject an invalid catalog prefix."); }
        }
        var batch = new Guid[2048];
        var generator = new CatalogIdGenerator(7);
        Parallel.For(0, batch.Length, i => batch[i] = (i % 2 == 0 ? generator : new(7)).Next());
        assert(batch.Distinct().Count() == batch.Length && batch.All(id => ReadPrefix(id) == 7),
            "Parallel generators sharing a prefix retain independent UUIDs.");

        var first = CatalogStore.Create(Path.Combine(root, "prefix-first.imc"));
        var second = CatalogStore.Create(Path.Combine(root, "prefix-second.imc"));
        assert(first.CatalogId != second.CatalogId && first.CatalogPrefix == ReadPrefix(first.CatalogId) &&
            second.CatalogPrefix == ReadPrefix(second.CatalogId) && CatalogStore.Open(first.Path).CatalogPrefix == first.CatalogPrefix,
            "New catalogs persist their allocated prefix with their UUID.");
        Guid person = first.CreatePersonWithFaces("Préfixe", []);
        assert(ReadPrefix(person) == first.CatalogPrefix && ReadPrefix(first.PersonNames(person).Single().PersonNameId) == first.CatalogPrefix &&
            ReadPrefix(first.GetOrAddRoot(root).StorageRootId) == first.CatalogPrefix,
            "Identifiers minted by the engine carry the catalog prefix.");

        string legacy = Path.Combine(root, "prefix-legacy.imc");
        using var historical = new SqliteConnection("Data Source=" + legacy + ";Pooling=False");
        historical.Open();
        using var command = historical.CreateCommand();
        command.CommandText = $"PRAGMA journal_mode=WAL; PRAGMA application_id={CatalogStore.ApplicationId}; PRAGMA user_version=5;";
        command.ExecuteNonQuery();
        foreach (string scriptName in (string[])["005", "005-objects"])
        {
            if (scriptName == "005-objects")
            {
                command.CommandText = """
                    CREATE VIRTUAL TABLE PhotographSearch USING fts5(FileName, Title, Description, Keywords, Persons,
                        tokenize='unicode61 remove_diacritics 2');
                    """;
                command.ExecuteNonQuery();
            }
            using var script = typeof(CatalogStore).Assembly.GetManifestResourceStream($"ImageCatalog.Index.Migrations.{scriptName}.sql")!;
            using var reader = new StreamReader(script);
            command.CommandText = reader.ReadToEnd();
            command.ExecuteNonQuery();
        }
        command.CommandText = """
            INSERT INTO CatalogInfo VALUES($catalog,1,'legacy',5,0,0);
            INSERT INTO Person(PersonId,CreatedUtc,ModifiedUtc) VALUES($person,0,0);
            """;
        command.Parameters.AddWithValue("$catalog", sample.ToByteArray(bigEndian: true));
        command.Parameters.AddWithValue("$person", person.ToByteArray(bigEndian: true));
        command.ExecuteNonQuery();
        var migrated = CatalogStore.Open(legacy);
        var backup = Directory.GetFiles(root, "prefix-legacy.imc.avant-v5-*.sqlite").Single();
        using (var snapshot = new SqliteConnection("Data Source=" + backup + ";Pooling=False"))
        {
            snapshot.Open();
            using var query = snapshot.CreateCommand();
            query.CommandText = "PRAGMA user_version";
            assert((long?)query.ExecuteScalar() == 5, "Automatic backup retains its original schema version.");
            query.CommandText = "SELECT PersonId FROM Person";
            assert(new Guid((byte[])query.ExecuteScalar()!, bigEndian: true) == person, "Backup includes committed WAL data.");
        }
        var alternate = CatalogStore.Open(backup);
        assert(alternate.CatalogId == sample && migrated.CatalogId == sample &&
            alternate.CatalogPrefix == migrated.CatalogPrefix && migrated.ListPeople().Single().PersonId == person,
            "Independent migrations preserve historical identifiers and derive the same prefix.");
    }

    /// <summary>Extracts the 24 catalog bits from an RFC network-order identifier.</summary>
    private static int ReadPrefix(Guid id)
    {
        var bytes = id.ToByteArray(bigEndian: true);
        return (bytes[8] & 63) << 18 | bytes[9] << 10 | bytes[10] << 2 | bytes[11] >> 6;
    }
}
