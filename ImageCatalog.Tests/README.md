# ImageCatalog.Tests

Tests des moteurs : formats, XMP, pipeline, reprise, IA simulée, catalogue, visages et regroupement. Aucun service extérieur n’est nécessaire.

```powershell
dotnet run --project ImageCatalog.Tests -c Release
```

Le programme s’arrête au premier échec avec un code de sortie non nul. En cas de succès, il affiche `PASS` et le nombre de vérifications.

## Ajouter un test

Écrire une classe avec une méthode statique qui reçoit la fonction d’assertion, puis l’appeler dans `Program.cs`. Un test qui n’y est pas appelé n’est jamais exécuté : vérifier que le nombre de vérifications augmente.

- L’IA est simulée par un `HttpMessageHandler` ou par un `IChatClient` factice (`ChatClientTests`).
- Les photos d’essai sont dans `images/`, celles des visages dans `FaceFixtures/` ([provenance](FaceFixtures/SOURCES.md)).
- Travailler sur des copies dans un dossier temporaire.

## Diagnostics et mesures

Certaines options remplacent les tests par une mesure ou un diagnostic :

| Option | Objet |
| --- | --- |
| `--verify-local-sface <fichier>` | Contrôle d’un modèle SFace |
| `--benchmark-references <nombre>` | Analyse référencée |
| `--benchmark-xmp-hashes <dossier>` | Empreintes des XMP |
| `--face-benchmark <dossier> <taille> <parallélisme>` | Détection des visages |
| `--face-cache-benchmark <nombre>` | Réutilisation des détections |
| `--people-workspace-benchmark` | Espace Personnes |
| `--person-grouping-benchmark` | Regroupement |
| `--face-similarity-benchmark` | Similarité |
| `--incremental-recognition-benchmark` | Reconnaissance incrémentale |
| `--recognition-catalog-benchmark` | Reconnaissance dans le catalogue |
| `--bench-r8` | Recherche photographique |

La liste complète est au début de `Program.cs`. Voir aussi [VERIFICATION.md](../VERIFICATION.md).

## Recherche

Utiliser `--r8` pour les requêtes, albums et projections. Les tests de compatibilité des consignes et modèles sont dans la suite complète. Avec `--bench-r8`, le programme vérifie l’intégrité des corpus puis mesure les lectures sur 1 000 à 100 000 photos synthétiques.
