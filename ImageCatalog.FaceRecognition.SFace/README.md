# ImageCatalog.FaceRecognition.SFace

Modèle de reconnaissance SFace d’OpenCV Zoo, exécuté sur le processeur avec ONNX Runtime.

- **Entrée** : tenseur `data`, `float32`, dimensions `[1,3,112,112]`, visage aligné en RVB.
- **Sortie** : tenseur `fc1`, `float32`, dimensions `[1,128]`.

`SFaceProvider` vérifie le fichier, ouvre la session et contrôle ces signatures avant tout calcul. `ModelMetadata` les expose sans dépendre de la session. `SFaceLoadReport` sert au diagnostic du chargement.

## Le modèle n’est pas livré

L’utilisateur fournit `face_recognition_sface_2021dec.onnx`. Seul le fichier dont la taille et le SHA-256 correspondent à la référence est accepté. Les URL et les chemins UNC explicites sont refusés. Provenance, licence et limites : [SOURCES.md](Models/SOURCES.md).

Pour contrôler un fichier local :

```powershell
dotnet run --project ImageCatalog.Tests -c Release -- --verify-local-sface 'C:\models\face_recognition_sface_2021dec.onnx'
```

Les tests ordinaires utilisent un petit graphe ONNX synthétique.
