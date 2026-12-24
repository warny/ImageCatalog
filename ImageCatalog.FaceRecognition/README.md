# ImageCatalog.FaceRecognition

Contrats des modèles de reconnaissance et comparaison des représentations. Ce projet n’a aucune dépendance et n’attribue aucune identité.

| Type | Rôle |
| --- | --- |
| `IFaceRepresentationProvider` | Transforme un visage préparé en vecteur |
| `LocalFaceProvider` | Classe de base : ouvre le modèle, réserve la session pendant un calcul et la ferme proprement |
| `ProviderDescriptor` | Identifie le fournisseur, le modèle, son empreinte et les versions |
| `VerifiedModel` | Lit un modèle local en vérifiant sa taille et son SHA-256 |
| `OperationResult` | Renvoie une valeur ou un diagnostic technique sans donnée sensible |
| `SimilarityVector`, `FaceSimilaritySnapshot` | Comparaison par similarité cosinus |

## Ajouter un modèle

1. Hériter de `LocalFaceProvider` et implémenter `IFaceRepresentationProvider`.
2. Déclarer un `ProviderDescriptor` avec la taille, le SHA-256 et le nombre de dimensions (4 096 au plus).
3. Augmenter `ContractVersion` si la préparation de l’image ou le sens du vecteur change.
4. Adapter les deux applications, qui construisent aujourd’hui `SFaceProvider`.

Les vecteurs de deux fournisseurs différents ne se comparent pas : `SimilarityVector` refuse le calcul.

Exemple complet : [ImageCatalog.FaceRecognition.SFace](../ImageCatalog.FaceRecognition.SFace/README.md).
