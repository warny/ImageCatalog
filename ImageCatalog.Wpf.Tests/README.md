# ImageCatalog.Wpf.Tests

Tests des composants de l’application Windows qui ne dépendent pas de WPF : navigation, préférences, analyse, reconnaissance, miniatures et règles d’édition.

```powershell
dotnet run --project ImageCatalog.Wpf.Tests -c Release
```

Le projet ne référence pas `ImageCatalog.Wpf`. Il compile une partie de ses fichiers, déclarés un par un ou par dossier dans le `.csproj`. En conséquence :

- un fichier testé ici ne doit utiliser aucun type WPF ;
- un nouveau fichier dont dépend un composant testé doit être ajouté au `.csproj`, sinon ce projet ne compile plus.

Les tests sont appelés depuis `Program.cs`. Les fenêtres et contrôles réels sont testés par [ImageCatalog.Wpf.WindowsTests](../ImageCatalog.Wpf.WindowsTests/README.md).

Les tests portables de recherche capturent les requêtes de deux dossiers, vérifient la consigne volontaire d’une série et annulent un traitement bloqué. Les contrôles réels de sélection nécessitent [WindowsTests](../ImageCatalog.Wpf.WindowsTests/README.md).
