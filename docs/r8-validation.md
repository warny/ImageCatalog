# Stabilisation de la recherche

## Référence avant intervention

La branche 119ce92 descend directement de 287e3d0 (#35 à #37). Le [run 51867347422](https://github.com/warny/ImageCatalog/actions/runs/51867347422) réussit sous Windows avec compilation, tests moteur et portables. Il ne lance pas les fenêtres natives. Les signalements du README WindowsTests sont antérieurs à R8. Le code de Reveal est identique sur main et garde un indice à travers UpdateLayout. Le lanceur interrompt les groupes au premier échec.

La galerie ne conserve qu’une tuile et RunPhotoAsync force une seule photo ou consolide. La table PhotographFacts v12 permet des projections JSON supplémentaires. HasAnalysis seul ne prouve aucune compatibilité. InspectSeriesAsync distingue le rendu local, les dépendances documentaires et la portée collective. CampaignIdentity et ReferenceCampaign restent responsables de la réutilisation effective lors du traitement. SemanticProjectionGuard contrôle les associations au moment de publier.

Une série commune multi-racines exige de dissocier le répertoire du checkpoint, le contexte de résolution des alias et la sauvegarde automatique de la consigne dans AnalysisViewModel. Utiliser le premier dossier de la sélection risquerait de remplacer sa consigne. Le traitement ordinaire doit conserver une campagne par dossier.

## Décision pour une série volontaire

CatalogIndexer.FindSource retrouve le propriétaire existant de chaque chemin parmi toutes les racines. ReferenceRunner trie les chemins absolus, CampaignIdentity inclut les fichiers et la consigne. Le dossier de départ sert à résoudre une racine enregistrée. Le checkpoint de série utilise un chemin absolu dans les données locales du catalogue. La consigne de série reste en mémoire et ne passe jamais par SavePrompt. Les campagnes par dossier lisent prompt.md sans déplacer la navigation. Les deux modes conservent les contrôles de projection et la réconciliation du pipeline.

## Résultats de stabilisation

Le [run 51871150403](https://github.com/warny/ImageCatalog/actions/runs/51871150403) du commit 8ffb7d2 confirme la compilation Windows et les deux suites simulées. Les résultats chiffrés ci-dessous sont locaux, sous Linux x64. La compilation WPF utilise EnableWindowsTargeting.

| Contrôle | Debug | Release |
| --- | --- | --- |
| Solution .NET 10 | 0 erreur, 0 avertissement | 0 erreur, 0 avertissement |
| Moteurs | 1 559 réussites | 1 559 réussites |
| Interface portable | 585 réussites | 585 réussites |
| Moteur ciblé | inclus dans la suite | R7 66, R8 38, inclus dans la suite |
| Fenêtres natives | non exécutées | 10 groupes par mode non exécutés |
| Publications autonomes | hors campagne | CLI linux-x64, CLI win-x64, WPF win-x64 réussies |

Les trois sorties contiennent le modèle YuNet, le fournisseur SFace et les bibliothèques ONNX Runtime. La CLI Linux démarre avec --help. Le modèle SFace externe et un démarrage Windows réel restent à contrôler. Les publications valident la production des fichiers pendant la campagne de développement. Elles ne constituent pas des binaires de distribution signés du dernier commit.

Le script verify-reference-recovery.py a vérifié la reprise, les alias réservés, le renommage hors ligne, les mots-clés et la conservation des originaux. Le rejeu final du cas de reprise n’a envoyé aucune requête. Le script verify-gps-recovery.py a réussi avec ExifTool 13.25 et ImageMagick. Ce dernier contrôle porte sur les GPS et les conflits de restauration. Les identifiants, les régions MWG, les références TEI et l’édition R7 sont couverts par les tests métier. L’interopérabilité de tous ces champs avec des éditeurs tiers reste à vérifier.

La migration de v11 vers v12, les UUID conservés, les sauvegardes et restaurations d’albums, les redirections, les contrôles de retour arrière et FTS sont exercés par les suites. La stabilisation ne modifie aucun script de migration, format de checkpoint, seuil SFace ou contrat CLI. La clé de configuration est partagée avec l’analyse via ReferenceRunner. La sélection appelle le même AnalysisRunner, avec IReferenceModel et IChatClient.

## Exécution Windows du 28 décembre 2026

Après le report des correctifs de disposition, de pagination, d’EXIF, d’arborescence, de menu et d’annulation, la solution compile sous Windows en Release sans avertissement. Résultats : 1 564 vérifications des moteurs, 584 vérifications de l’interface portable et 10 groupes natifs sur 10 avec `--background`. Ce mode ne couvre ni le focus réel, ni le clavier et la souris natifs. Le cache Windows présent et le réseau n’ont pas été testés.

## Contrôles encore ouverts

- R8.1. La configuration comparée est celle de l’observation visuelle. Les clés de synthèse et de révision sont vérifiées par la campagne réelle. L’inspection par dossier ne reconstitue pas une ancienne série volontaire. Les états restent datés du dernier contrôle et une fiche absente impose une réindexation.
- R8.2. Le test portable vérifie deux consignes, le périmètre de série et l’annulation du runner. Vérifier la publication partielle, la reprise forcée et les alias sur une série réelle multi-racines. Maj+clic est limité à la page. Pour un élément sorti du filtre, le compteur peut conserver son UUID jusqu’à la désélection. La confirmation l’exclut.
- R8.3. Les commandes de mutation se bloquent dès l’ouverture de R7. Vérifier sur Windows les trois fenêtres ouvertes, les changements de catalogue, l’arrêt avec écritures, l’enregistrement des préférences et la restauration des consignes.
- R8.4. Un appel Single avant l’arrivée de la première entrée pouvait échouer. Le test attend désormais l’entrée tout en refusant les doublons. Reveal pouvait réutiliser un ancien indice après la mise en page. Le conteneur est désormais recherché par objet et vérifié. Les échecs signalés dans Thinking, PhotoEditor et People sont corrigés et leurs groupes réussissent en arrière-plan. La campagne au premier plan reste à exécuter. Les délais affichent la condition attendue.
- R8.5. Le test portable Release simule 24 tuiles. Sans aperçu progressif, première image en 43,3 ms et écran en 456,1 ms. Avec aperçu simulé, première image en 13,8 ms et écran en 58,8 ms. Les images finales arrivent en 465,2 et 460,7 ms avec deux lectures simultanées au maximum. Il s’agit de deux scénarios de fournisseur. Aucune mesure avant/après de rendu WPF réel, de défilement, de changement de mode, de contrôles réalisés ou de NAS physique n’est disponible. Les données de la fiche restent lisibles après suppression physique des fichiers de test.
- R8.6. Avant fusion, reproduire la recette Windows sur une copie de catalogue avec un support déconnectable et un NAS. Aucun changement de feuille de route, de schéma ou de fournisseur IA n’est nécessaire pour ces essais.

## Comparaison des lectures

Les valeurs historiques de la PR restent dans le [guide](recherche-photographique.md#mesures-locales). Les valeurs ci-dessous proviennent du même environnement Linux x64, SDK 10.0.404, Release, SQLite local. Le premier passage utilise les binaires de 119ce92. Les durées incluent l’ouverture et le décompte. Les chiffres sont des médianes de cinq passages à chaud. La charge partagée de la machine varie entre passages. Les écarts ne démontrent pas à eux seuls une accélération ou une régression.

| Photos | Passage | Texte ms | Personne ms | Combiné ms | Début ms | Fin ms | Allocations min–max Kio |
| ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: |
|1000|initial|5.26|6.54|8.94|3.86|5.95|98.4–145.5|
|1000|final|6.36|8.8|8.21|5.06|5.86|98.4–145.5|
|10000|initial|12.48|33.95|44.49|9.5|11.97|96.4–167.7|
|10000|final|9.09|15.98|27.37|5.56|8.36|95.9–167.7|
|50000|initial|37.67|181.17|214.43|16.09|79.97|96.3–166.8|
|50000|final|34.95|200.72|165.2|13.3|59.94|96.1–166.5|
|100000|final|68.38|324.92|528.09|32.51|146.27|96.1–166.5|

### Autres mesures finales

Les colonnes UUID et chemins mesurent la sélection entière et la préparation de la liste de confirmation. Le pic est le maximum cumulé du processus de test, y compris la construction des corpus. Le délai d’annulation inclut les 5 ms avant la demande. Une requête terminée avant interruption ne mesure pas la latence d’annulation.

| Photos | Deux personnes ms | Mot-clé ms | État inconnu ms | Album ms | Recentrage ms | UUID ms | Chemins ms | UUID Mio alloués | Pic Mio | Annulation ms |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
|1000|8.72|7.59|5.86|2.37|6.81|3.91|7.42|0.15|55.0|25.38|
|10000|20.69|11.59|11.46|3.56|35.09|18.51|52.72|1.29|96.3|10.85|
|50000|217.31|114.49|42.53|2.11|146.84|47.5|130.15|5.81|170.0|6.35|
|100000|425.69|170.99|78.84|2.3|438.11|123.91|357.22|11.89|252.9|13.25|

Le lecteur conserve deux requêtes de résultats pour une page, une de plus pour le rang si nécessaire. SearchIds et SearchScope utilisent chacun une requête de résultats, en plus de la validation de connexion et des éventuelles résolutions de personnes. Aucun nouvel index. Les durées de transaction seules ne sont pas instrumentées. Les racines du banc sont fictives. Le test de métadonnées couvre les champs géographiques et techniques sur une photo réelle de test. Le banc de volume ne simule pas toute la diversité des compagnons et des campagnes réelles.
Les quatre corpus ont retourné ok pour PRAGMA integrity_check et aucune ligne pour PRAGMA foreign_key_check. À 50 000 photos, la recherche par personne passe de 181,17 à 200,72 ms alors que la combinaison passe de 214,43 à 165,20 ms. Le plan conserve l’index d’association. Répéter ces mesures sur le poste cible avant d’envisager un nouvel index.
