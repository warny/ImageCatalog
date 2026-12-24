# ImageCatalog.Faces

Détection locale des visages et extraction de portraits. Aucun service en ligne n’est utilisé.

| Classe | Rôle |
| --- | --- |
| `YuNetFaceDetector` | Exécute YuNet sur le processeur avec ONNX Runtime. Implémente `IFaceDetector`. |
| `FacePreviewExtractor` | Extrait des portraits depuis l’original, jusqu’à 64 en un seul décodage |
| `FaceImages` | Décode la première trame en contrôlant les limites, puis applique l’orientation |
| `FaceDiagnosticWriter` | Exporte une copie réduite avec les cadres des visages |

## Fonctionnement

- Le modèle reçoit une image de 640 × 640. Le seuil de confiance est 0,75 et le seuil de recouvrement 0,30.
- Les coordonnées produites sont normalisées sur l’image entière et orientée, avec l’origine en haut à gauche.
- Un original de plus de 96 Mio est refusé.
- `YuNetFaceDetector.Identity()` décrit la configuration sans charger le modèle. Une détection enregistrée n’est réutilisée que si cette identité correspond.

Le modèle est livré dans `Models/` et vérifié au chargement. Provenance et licence : [SOURCES.md](Models/SOURCES.md).

`YuNetFaceDetector` garde une session ouverte et doit être libéré. `CachedFaceDetector` (`Formats`) et `LazyCatalogDetector` (`Index`) ne le créent que si une détection est nécessaire.
