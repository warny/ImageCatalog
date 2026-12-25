using ImageCatalog.Core;
using System.Text.Json;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore
{
    /// <summary>Reads lightweight definitions, leaving unknown versions intact.</summary>
    public List<AlbumInfo> Albums()
    {
        using var db = Connect(readOnly: true);
        using var cmd = Command(db, null, "SELECT AlbumId,Name,Revision,Version FROM SearchAlbum ORDER BY NameKey", []);
        using var rows = cmd.ExecuteReader();
        List<AlbumInfo> items = [];
        while (rows.Read()) items.Add(new(Id((byte[])rows[0]), rows.GetString(1), rows.GetInt64(2), rows.GetInt32(3)));
        return items;
    }

    /// <summary>Loads criteria without materializing any result or replacing a missing person by name.</summary>
    public AlbumDefinition ReadAlbum(AlbumInfo item)
    {
        using var db = Connect(readOnly: true);
        string json = Scalar(db, null, "SELECT Definition FROM SearchAlbum WHERE AlbumId=$id AND Revision=$rev AND Version=1",
            ("$id", Bytes(item.Id)), ("$rev", item.Revision)) as string ??
            throw new InvalidDataException("Album modifié, supprimé ou de version incompatible. Actualisez la liste.");
        var definition = JsonSerializer.Deserialize<AlbumDefinition>(json);
        return definition is { Search: not null, Size: >= 60 and <= 480, View: >= 0 and <= 2 } ? definition :
            throw new InvalidDataException("Présentation d’album invalide.");
    }

    /// <summary>Creates a new independent definition or updates exactly the revision displayed.</summary>
    public AlbumInfo SaveAlbum(string name, AlbumDefinition definition, AlbumInfo? previous = null)
    {
        name = name.Trim().Normalize();
        if (name.Length is < 1 or > 160 || definition.Size is < 60 or > 480 || definition.View is < 0 or > 2)
            throw new ArgumentException("Nom ou présentation invalide.");
        var id = previous?.Id ?? identifiers.Next();
        string json = JsonSerializer.Serialize(definition);
        return Write((db, tx) =>
        {
            string key = name.ToUpperInvariant();
            if (Long(db, tx, "SELECT count(*) FROM SearchAlbum WHERE NameKey=$key AND AlbumId<>$id",
                ("$key", key), ("$id", Bytes(id))) != 0) throw new ArgumentException("Ce nom est déjà utilisé.");
            if (previous == null)
                Execute(db, tx, "INSERT INTO SearchAlbum VALUES($id,$name,$key,1,1,$data)",
                    ("$id", Bytes(id)), ("$name", name), ("$key", key), ("$data", json));
            else if (Execute(db, tx, """
                UPDATE SearchAlbum SET Name=$name,NameKey=$key,Definition=$data,Revision=Revision+1
                WHERE AlbumId=$id AND Revision=$rev AND Version=1
                """, ("$id", Bytes(id)), ("$name", name), ("$key", key), ("$data", json), ("$rev", previous.Revision)) != 1)
                throw new InvalidOperationException("Album modifié ou incompatible. Actualisez la liste.");
            return new AlbumInfo(id, name, (previous?.Revision ?? 0) + 1, 1);
        });
    }

    /// <summary>Removes the definition only, never its members.</summary>
    public void DeleteAlbum(AlbumInfo item) => Write((db, tx) =>
        Execute(db, tx, "DELETE FROM SearchAlbum WHERE AlbumId=$id AND Revision=$rev AND Version=1",
            ("$id", Bytes(item.Id)), ("$rev", item.Revision)) == 1 ? true :
            throw new InvalidOperationException("Album modifié ou incompatible. Actualisez la liste."));
}
