# ImageCatalog.RecognitionPipeline

Calcule les représentations manquantes des visages d’un catalogue. Fait le lien entre `ImageCatalog.Index` et `ImageCatalog.Faces`.

`IncrementalRecognition.RunAsync` parcourt une sélection, ou tout le catalogue par pages de 100 photos. Pour chaque photo :

1. lire les visages et leur état dans le catalogue ;
2. passer à la suivante si tout est à jour ;
3. vérifier que l’original n’a pas changé ;
4. décoder l’image une seule fois ;
5. aligner chaque visage en 112 × 112 à partir de ses cinq repères (`AlignedFaceImage`) ;
6. calculer sa représentation ;
7. vérifier de nouveau l’original, puis enregistrer toute la photo.

Un seul original est décodé à la fois. Chaque photo est enregistrée indépendamment : une interruption conserve le travail déjà publié, et une relance ne calcule que ce qui manque.

Cette classe ne détecte pas les visages et n’attribue aucune identité. `RecognitionRun` compte les résultats et les erreurs, sans chemin ni valeur de représentation. L’appelant possède le fournisseur et doit le libérer.
