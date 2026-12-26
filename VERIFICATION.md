# Vérification de livraison

Compilation de la solution en Release avec le SDK .NET 10.0.404 : 0 erreur, 0 avertissement.

Exécutable ImageCatalog.Tests : 24 vérifications réussies.

- Aperçus 512 × 512 et empreintes SHA-256 inchangées pour JPEG, PNG, GIF et BMP.
- Création des XMP, conservation des propriétés personnalisées, des traductions et des mots-clés manuels.
- Sauvegarde du XMP précédent et refus de remplacer un XMP invalide.
- Barrières entre analyse, synthèse, révision et écriture.
- Reprise depuis le JSON, simulation sans écriture et refus des collisions de noms.
- Échec d'analyse sans écriture XMP.
- Charge utile et réponse HTTP Ollama vérifiées avec un serveur simulé.
- Commande CLI --help exécutée avec succès.

Non vérifiés ici : serveur Ollama réel, pertinence des descriptions, NAS/SMB réel, exécution Windows et import Lightcraft.

## Infobulle de métadonnées sous Windows

Exécuter depuis la racine du dépôt dans une session Windows interactive.
Laisser la fenêtre de test au premier plan et le pointeur immobile pendant
les assertions. Le mode ciblé conserve l’ouverture native par survol et
le contrôle du titre rendu. Il s’exécute de préférence avant la suite complète.

```powershell
dotnet run --project ImageCatalog.Wpf.WindowsTests -c Debug -- --metadata-only --metadata-diagnostics
dotnet run --project ImageCatalog.Wpf.WindowsTests -c Release -- --metadata-only --metadata-diagnostics
dotnet run --project ImageCatalog.Wpf.WindowsTests -c Release -- --metadata-only --metadata-diagnostics --metadata-default-popup
dotnet run --project ImageCatalog.Wpf.WindowsTests -c Debug -- --metadata-diagnostics
dotnet run --project ImageCatalog.Wpf.WindowsTests -c Release -- --metadata-diagnostics
```

Le passage avec `--metadata-default-popup` conserve le placement et la durée
usuels pour comparer le comportement du popup sans les réglages de la fixture.

Le mode `--background` est compatible avec `--metadata-only` et
`--metadata-diagnostics`. Il ouvre l’infobulle par WPF, valide le popup
présenté, l’identité du DataContext, la publication dans le modèle, les
notifications et le titre visible lu par `TextRange`. Les fenêtres restent
inactives et aucune entrée système n’est envoyée.
`--metadata-default-popup` compare le comportement du service de survol.
Son association avec `--background` retourne le code 2.

```powershell
dotnet run --project ImageCatalog.Wpf.WindowsTests -c Debug -- --background
dotnet run --project ImageCatalog.Wpf.WindowsTests -c Release -- --background --metadata-diagnostics
dotnet run --project ImageCatalog.Wpf.WindowsTests -c Release -- --background --metadata-only --metadata-diagnostics
```

Attendre un code de sortie 0 et une infobulle ouverte contenant « Titre de
test ». À l’ouverture, une lecture doit être en cours. Après libération du
résultat différé, le modèle et le popup doivent afficher le titre. L’option
de diagnostic imprime la durée effective avant survol, les paramètres de
survol et de fondu Windows, puis une observation du popup après publication.
En cas de timeout, conserver le message complet.

- `Closed` avant la publication, `mouseOver=False` ou l’absence de source de
  présentation orientent le diagnostic vers le cycle de vie du popup.
- `release=RanToCompletion` et une lecture annulée indiquent que le résultat
  a été libéré pendant ou après la disparition du consommateur. Les
  notifications `IsLoading` et `Groups` indiquent l’ordre des événements.
- Une lecture terminée suivie de groupes vides ou d’une erreur appelle une
  vérification de la publication du modèle. Des groupes présents avec une
  liaison inactive ou un DataContext différent orientent vers le XAML.
- Si le titre apparaît dans les inlines du popup visible, il est rendu.
  Le diagnostic imprime aussi la valeur agrégée `TextBlock.Text` pour
  différencier une erreur de parcours ou de lecture du test.

## Campagne de stabilité des popups natifs

Sur le bureau Windows interactif, laisser la console et les fenêtres de test
au premier plan. Exécuter depuis la racine du dépôt. La campagne lance la
suite complète vingt fois de suite dans chaque configuration. Elle s’arrête
au premier échec et conserve la sortie de chaque passage hors du dépôt.

```powershell
$logs = Join-Path $env:TEMP ('ImageCatalog-Wpf-' + [guid]::NewGuid())
New-Item -ItemType Directory -Path $logs | Out-Null
foreach ($config in @('Debug', 'Release')) {
    dotnet build ImageCatalog.Wpf.WindowsTests -c $config
    if ($LASTEXITCODE -ne 0) { throw "Échec de compilation $config" }
    $suite = "ImageCatalog.Wpf.WindowsTests\bin\$config\net10.0-windows\ImageCatalog.Wpf.WindowsTests.dll"
    foreach ($attempt in 1..20) {
        $log = Join-Path $logs "$config-$attempt.log"
        dotnet $suite --metadata-diagnostics 2>&1 | Tee-Object -FilePath $log
        if ($LASTEXITCODE -ne 0) { throw "Échec $config passage $attempt. Journal $log" }
    }
}
```

W1 attend que le popup d’autocomplétion soit ouvert et que sa ligne soit
chargée, visible, dimensionnée, mesurée, arrangée et rattachée à une fenêtre
native. Le test exige aussi le focus du champ de chemin. Le clic est injecté
dans le même tour du Dispatcher, avec les protections Win32 de premier plan
et d’occlusion. Le diagnostic indique aussi les événements d’ouverture et
de fermeture et l’état du générateur de conteneurs.

Pour W2, le résultat différé est libéré après présentation du popup natif.
Le message d’échec indique si le titre a atteint les groupes du modèle et
fournit les états de chargement, de liaison et de rendu. Comparer, au besoin,
avec le mode ciblé et `--metadata-default-popup` ci-dessus. Les deux
scénarios attendent la présentation native au lieu d’inférer la réalisation
visuelle à partir de la seule ouverture du popup. Le défaut d’attente avant
clic est établi pour W1. Pour W2, une fermeture anticipée ou une publication
asynchrone interrompue restent des hypothèses jusqu’à l’observation des logs.

## Nombre de vérifications WPF portables

`ProgressiveThumbnailTests.CheckIndexInvalidationAsync` exécute hors
Windows l’assertion « The resolved path must still identify the cached bitmap ».
Ce scénario ajoute `NAME.JPG.jpg` à côté de `name.jpg.jpg` et vérifie que le
chemin exact remplace le chemin replié dans le cache. La garde Windows
conserve la compatibilité avec les dossiers insensibles à la casse. Elle
explique les 377 vérifications sur Windows et les 378 sur Linux. Les
assertions d’invalidation concurrente, de suppression et de recréation de
l’index restent communes.

## Validation de la consolidation

Sous Windows, les configurations Debug et Release ont chacune réussi
765 vérifications moteur, 377 vérifications WPF portables, cinq passages
de la suite WPF en arrière-plan et un passage ciblé des métadonnées avec
diagnostic. L’association incompatible des options retourne le code 2.
Les essais au premier plan des deux configurations se sont arrêtés au
contrôle Win32 du premier plan avant la première frappe. La campagne
interactive de vingt passages par configuration reste à exécuter.

## R8 — Recherche WPF et feuille de route

Le [guide de la fenêtre Recherche](docs/recherche-photographique.md) décrit le partage du catalogue, les albums et les actions contextuelles. Les étapes suivantes restent séparées de R8, notamment les cartes et la similarité visuelle.

- Moteur ciblé avec `dotnet run -c Release --project ImageCatalog.Tests -- --r8`.
- Corpus synthétiques et plans avec `dotnet run -c Release --project ImageCatalog.Tests -- --bench-r8`.
- Intégration de l’édition des régions dans la suite complète et dans `--r7`.
- Tests portables via `dotnet run -c Release --project ImageCatalog.Wpf.Tests`.
- [Recette interactive et tests STA Windows](docs/recherche-photographique.md#validation-windows), dont le changement de catalogue et l’accès à une sélection hors ligne.

### Isolation des contrôles natifs

Sur un bureau Windows interactif, lancer `dotnet run -c Release --project ImageCatalog.Wpf.WindowsTests -- --background --r8` puis répéter sans `--background`. Isoler de même `--thinking --r7 --people --navigation`. Conserver les sorties et les erreurs de nettoyage. Exécuter ensuite la suite complète dans les deux modes. Vérifier les exclusions hors ligne et le texte de confirmation avant toute publication sur des copies. Les [résultats Linux](docs/r8-validation.md) ne couvrent pas les entrées natives.
