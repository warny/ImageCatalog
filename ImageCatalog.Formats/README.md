# ImageCatalog.Formats

Lecture des images et des EXIF, lecture et écriture des compagnons XMP. Dépend de `ImageCatalog.Core` et de Magick.NET.

## Images

- `ImageFileFactory` choisit la classe selon l’extension : JPEG, PNG, GIF ou BMP.
- `ImageSelection` énumère les photos avec les mêmes filtres pour les deux applications.
- `JpegExifReader` lit les EXIF des JPEG sans dépendance externe.
- `PhotoOrientation` lit l’orientation sans décoder les pixels.

## Compagnons XMP

| Classe | Rôle |
| --- | --- |
| `XmpSidecarResolver` | Trouve le compagnon parmi les deux conventions de nom |
| `XmpSidecarReader` | Lit un XMP pour la consultation |
| `XmpMerge` | Modifie uniquement les propriétés nommées |
| `XmpSidecarWriter` | Fusionne et publie le fichier de façon atomique |
| `OriginalMetadata` | Récupère les champs techniques depuis l’original |
| `XmpFaceCache` | Visages, identités et analyses référencées |

Les deux conventions sont `stem` (`photo.xmp`) et `append` (`photo.jpg.xmp`).

`XmpFaceCache` est réparti en fichiers partiels par sujet :

- **lecture** : `XmpObservation` ;
- **écriture d’une analyse** : `XmpSemanticAnalysis`, `XmpAnalysisPublication`, `XmpEditorialRefresh` ;
- **identités** : `XmpPeople`, `XmpNamePublication`, `XmpPersonDetails` ;
- **édition à la main** : `XmpManual` ;
- **règles de fusion** : `XmpEnrichment`.

### Garanties d’écriture

1. Les mises à jour d’un même fichier sont sérialisées dans le processus.
2. Le nouveau document est écrit dans un fichier temporaire du même dossier, puis relu.
3. Les dépendances observées sont contrôlées de nouveau juste avant la mise en place.
4. La version remplacée est conservée avec l’extension `.bak`.

Un document déjà conforme n’est pas réécrit.

## Lancer une campagne

`ReferenceRunner.RunAsync` est le point d’entrée commun à la CLI et à l’application Windows. Il ouvre l’état de reprise, construit le pipeline et recueille les compteurs dans `ReferenceReport`.

`CampaignIdentity` calcule les empreintes qui autorisent la réutilisation d’une analyse. **Les noms des propriétés anonymes font partie de ces empreintes.** Les renommer rend inutilisables les états et analyses existants.

Voir aussi [la fusion des métadonnées](../docs/fusion-metadonnees-xmp.md) et [l’analyse référencée](../docs/analyse-semantique-referencee.md).
