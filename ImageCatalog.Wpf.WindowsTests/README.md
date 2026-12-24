# ImageCatalog.Wpf.WindowsTests

Tests des fenêtres et contrôles réels. Ils exigent Windows et un bureau interactif.

```powershell
# Sans activer les fenêtres ni simuler le clavier et la souris
dotnet run --project ImageCatalog.Wpf.WindowsTests -c Release -- --background

# Campagne complète, à laisser au premier plan
dotnet run --project ImageCatalog.Wpf.WindowsTests -c Release
```

| Option | Effet |
| --- | --- |
| `--background` | Exécution en arrière-plan |
| `--metadata-only` | Contrôles des métadonnées uniquement |
| `--metadata-diagnostics` | Diagnostic des infobulles |
| `--metadata-default-popup` | Infobulle native, incompatible avec `--background` |
| `--network` | Découverte du réseau réel, ignorée par défaut |

Pour tester les partages d’un serveur autorisé, définir `IMAGECATALOG_TEST_UNC_SERVER`.

## Échecs connus

Constatés le 24 décembre 2026 et non corrigés :

- `CheckThinkingViewAsync`, `CheckPhotoEditorAsync` et `CheckPeopleWorkspaceAsync` échouent ;
- `DirectoryTreeView.Reveal` lève parfois une `ArgumentOutOfRangeException`.

La suite s’arrête au premier échec : les contrôles suivants ne sont alors pas exécutés. Le protocole détaillé est dans [VERIFICATION.md](../VERIFICATION.md#infobulle-de-métadonnées-sous-windows).
