# Recherche photographique R8

## Premier parcours

1. Dans **Recherche**, ouvrez un catalogue ou créez un fichier `.imc`. Sans catalogue, les commandes de gestion des dossiers et les paramètres restent disponibles.
2. Sélectionnez **Indexer les répertoires**. Dans cette fenêtre, choisissez un dossier et sa racine. Désactivez la détection si vous souhaitez uniquement indexer les métadonnées. Lancez l’indexation puis revenez à Recherche.
3. Saisissez par exemple `randonnée lac`. Sélectionnez **Tous les termes**, ajoutez une identité avec **Choisir une personne**, choisissez un mot-clé exact puis validez avec **+**. Un clic sur une étiquette supprime ce filtre. Les contrôles de dates acceptent la même borne de début et de fin pour une date exacte.
4. Cliquez sur une vignette pour lire ses métadonnées. Le double clic ouvre un aperçu de l’original. Un bouton portant un nom dans la fiche lance une nouvelle recherche limitée à cette identité. **Dossier** ouvre le répertoire dans l’espace d’indexation. **Éditer** appelle [l’éditeur R7](edition-manuelle-metadonnees.md).
5. Donnez un nom à la sélection dans **Albums dynamiques**, puis choisissez **Créer**. Pour retrouver les résultats après une nouvelle indexation, sélectionnez l’album et cliquez sur **Exécuter**.

## Audit avant modification

L’audit porte sur `main` après la fusion de la PR #33, commit `22ce02d`.

| Composant | Constat et décision |
| --- | --- |
| App, MainWindow | Le démarrage composait les services autour du dossier courant. La recherche prend la durée de vie de l’application. La première ouverture des répertoires initialise l’arborescence. |
| CatalogWorkspaceViewModel et CatalogConnectionViewModel | La connexion logique possède déjà le magasin et la génération. Les fenêtres réutilisent cette instance et les commandes de création et de changement. Aucun singleton SQLite ni verrou de lecture sur la durée d’une fenêtre. |
| CatalogStore | Connexions courtes, vérification du catalogue, transactions et WAL existants. Un instantané de lecture regroupe le décompte et la page. Les éditions restent soumises aux contrôles de concurrence spécialisés. |
| CatalogSearch et CLI | La commande `--search` conserve son contrat et son curseur. Le lecteur structuré partage son tokenizer littéral et la table FTS5 PhotographSearch. Le classement et les groupes demandent une nouvelle composition SQL. |
| Personnes et R7 | Réutilisation de la recherche globale, des portraits disponibles, des alias, du sélecteur sans création, des références UUID, de la redirection de fusion et de la vue ApplicablePersonAssociation. |
| Galerie | Le modèle de galerie du dossier dépend d’une DirectorySelection unique. La recherche virtualise des rangées et conserve ImageThumbnailViewModel, ThumbnailLoader.OpenAcrossDirectories, les limites de décodage, les caches et la lecture agrandie. |
| Métadonnées | MetadataDirectory suit un dossier et ses compagnons. La fiche de recherche provient de SQLite pour éviter ces ouvertures. Les dimensions, la date EXIF, les mots-clés et la disponibilité existaient. L’appareil, la localisation et les indicateurs R7 manquaient en base. |
| Notifications | PeopleChanged, fin des traitements, publication R7 et compteur local des écritures permettent de regrouper les actualisations sans surveiller tous les XMP. |
| Fermeture | Réutilisation de StopAsync pour l’analyse et l’indexation et de la sauvegarde de la consigne du dossier. Les dialogues d’édition restent modaux. |

## Fenêtres et traitements

La recherche, les répertoires et la gestion des personnes partagent les mêmes paramètres et le même catalogue. La fenêtre des répertoires se masque à la fermeture pour conserver le dossier et les opérations en cours. La fenêtre Personnes peut être fermée et recréée. Un changement de catalogue ferme la consultation des personnes, annule les requêtes obsolètes et réinitialise les filtres locaux. La validation d’un nouveau catalogue peut échouer sans perdre la connexion précédente.

La galerie seule ne lance aucun traitement IA. Les opérations spécialisées partagent leurs gardes d’exécution. L’application demande confirmation avant un arrêt avec traitement ou brouillon de consigne. Elle attend la libération des écritures. L’édition d’identité ou l’enregistrement d’un album en cours bloquent la fermeture.

L’utilisateur peut ajuster les deux séparateurs, la taille des vignettes, le mode galerie, liste ou grand format et le tri. Les réglages de présentation locaux sont dans `%LocalAppData%\ImageCatalog\search-layout.json`. Les albums sont dans le catalogue. Le bouton **Diagnostics** donne accès à l’historique commun des exceptions.

## Sélection et traitements

Le clic marque une photo et ouvre sa fiche. Ctrl+clic ajoute ou retire un UUID. Maj+clic sélectionne un intervalle sur la page courante. **Ajouter la page** conserve les autres pages. **Tous les résultats** lit les UUID de la requête exécutée, y compris pour un album. **Désélectionner** laisse la fiche consultable. Le tri, le mode et la pagination préservent les UUID. Un changement de critères ou de catalogue les efface.

**Traiter la sélection…** recoupe les UUID marqués avec les résultats actuels. La confirmation liste les chemins retenus et compte les exclusions. Une photo disparue des résultats peut rester dans le compteur initial. La campagne utilise ensuite la liste figée. Le contrôle et l’indexation écrivent dans le catalogue. La détection et la reconnaissance utilisent les traitements du catalogue. La synchronisation publie les confirmations humaines avec identifiants publics ou les simule selon le réglage. Vérifiez cette option avant de confirmer.

L’analyse incrémentale, la réanalyse forcée, la consolidation seule et la résolution passent par les services de Répertoires. Enregistrez le brouillon de consigne avant le lancement. Chaque dossier utilise son prompt.md, vide si absent. La résolution des noms ne demande pas d’inférence. Une erreur, une annulation ou un avertissement interrompt la succession des groupes. Relancer le même périmètre en mode incrémental réutilise les observations compatibles. Une réanalyse forcée peut refaire le travail des groupes terminés.

Pour l’analyse ou la consolidation, **Série unique pour l’analyse** demande une consigne commune et une confirmation distincte. Les fichiers prompt.md restent intacts. Le checkpoint de série se trouve dans `%LocalAppData%\ImageCatalog\series\<catalogue>.json`. Reprendre avec la même sélection et la même consigne. Une seule série interrompue par catalogue dispose de cet emplacement. La liste de fichiers et les réglages entrent dans la clé de campagne existante.

## Contrat et opérateurs

`ImageCatalog.Core.PhotoSearch` ne dépend ni de WPF ni d’Ollama. `CatalogStore.FindPhotos` renvoie un `PhotoPage` avec total, décalage et résultats identifiés par UUID, racine et chemin relatif. Les critères de familles différentes sont combinés par ET.

- **Texte**. FTS5 unicode61 couvre fichier, titre, description, mots-clés et noms ou alias confirmés. Tous les termes, au moins un terme ou expression contiguë. L’exclusion retire les résultats contenant un des termes interdits. Les expressions sont exactes au niveau des jetons FTS, avec la normalisation du tokenizer. Le moteur protège les opérateurs et la ponctuation. Une saisie non vide sans terme exploitable est signalée. Limites de 8 192 caractères et 128 termes par saisie.
- **Personnes**. Les trois groupes obligatoires, alternatifs et interdits sont indépendants. Une photo satisfait toutes les obligations, au moins une alternative si le groupe est rempli et aucune interdiction. Un maximum de 64 sélections s’applique à l’ensemble des trois groupes. Les régions R7 identifiées reposent sur des associations confirmées à la photo. Une occurrence doit appartenir à la détection courante. Une association globale doit correspondre à la version du contenu. Les associations automatiques applicables sont incluses, sauf avec le filtre humain. Les états fragiles et à vérifier restent consultables. Les inconnus ne fournissent pas de noms. Les noms littéraux déjà présents dans un titre restent du texte recherchable.
- **Mots-clés**. Même logique de groupes, comparaison du mot-clé entier après normalisation Unicode, suppression des espaces périphériques et conversion en majuscules invariantes. Un mot-clé de plusieurs mots est une seule valeur. Les suggestions proviennent de mots-clés encore associés.
- **Dates**. Date EXIF de prise de vue du catalogue, sans remplacement par la date de modification. Bornes inclusives, année civile, mois éventuellement commun à plusieurs années ou absence de date. L’année saisie se transforme en intervalle dans l’album.
- **Lieu et technique**. Fragments de pays, région, ville, lieu, marque, modèle et objectif. La comparaison SQLite lower est limitée pour les majuscules non ASCII. Format par extension, orientation EXIF 1 à 8, intervalles inclusifs en pixels, ISO, millimètres, ouverture et secondes. Les coordonnées sont normalisées par la même routine EXIF/XMP que la consultation. Pour un rectangle, renseigner latitude et longitude signées en degrés décimaux. Un compagnon illisible ne permet pas de conclure à l’absence de GPS : la photo n’apparaît alors pas dans ce filtre. Un rectangle traversant le méridien de changement de date nécessite deux recherches.
- **Emplacement**. Aucune racine sélectionnée couvre le catalogue entier. Les racines sélectionnées sont alternatives. Un chemin absolu limite la recherche au dossier ou à son arborescence. La disponibilité est la dernière observation indexée. Les photos disparues et les supports inaccessibles restent distincts.
- **Traitement**. Présence de la propriété d’analyse, absence vérifiée ou état non vérifié. La présence ne garantit pas la fraîcheur. **Vérifier la fraîcheur locale** lit explicitement les fichiers accessibles par dossier et enregistre la comparaison locale, la configuration visuelle, le contexte documentaire, la projection humaine et l’historique de série. Un renommage résoluble, une projection à synchroniser et un conflit ont des filtres distincts. La compatibilité locale seule ne valide ni le modèle ni la série. La série est indéterminée si la sélection ne correspond plus. Une consolidation désactivée ne crée aucune demande de révision. La vérification ne certifie pas les paramètres de synthèse et de révision. Une nouvelle indexation peut effacer le contrôle. Une modification externe reste invisible jusqu’au prochain contrôle. Les anciens albums sans ces critères restent exécutables. Les filtres couvrent aussi les occurrences courantes non identifiées, les zones manuelles anonymes, les corrections de champs et les statuts de révision de la vue métier.

## Albums et sauvegarde

Une définition JSON v1 contient la requête, le tri, le mode et la taille. La liste ne lit pas les définitions. **Mettre à jour** remplace les critères de l’album sélectionné. **Renommer** conserve les critères enregistrés. **Dupliquer** crée un UUID distinct. **Supprimer** demande confirmation et retire une seule définition. Deux écritures concurrentes sur une même révision ne peuvent pas s’écraser. Une version future reste listée et protégée des modifications.

Un changement de nom conserve l’UUID. La résolution suit les redirections de fusion sans réécrire les critères. Une suppression définitive empêche d’exécuter la référence et signale la personne introuvable. Aucun homonyme n’est choisi. Redéfinir les critères et mettre à jour l’album pour remplacer la référence. Une racine disparue bloque également le chargement de la définition.

La [migration 012](catalogue-sqlite.md#migration-012) est additive. Les sauvegardes SQLite du catalogue incluent les albums et les champs projetés. Les originaux et leurs compagnons XMP doivent toujours être sauvegardés séparément.

## Exécution et fonctionnement hors ligne

Les requêtes sont paramétrées. Le tri est limité aux colonnes prévues, avec l’identifiant numérique de ligne comme seconde clé. Sans texte, la pertinence utilise la date de prise de vue. Les ensembles de personnes et mots-clés utilisent des sous-requêtes pour garantir une ligne par photo. Les noms et les mots-clés ne sont assemblés que pour la page matérialisée. La galerie demande 80 éléments, le contrat accepte de 1 à 500. Un rafraîchissement peut rechercher le rang de la photo sélectionnée pour la retrouver même si elle change de page.

La saisie déclenche une recherche après 320 ms. Le bouton de recherche est immédiat. L’annulation interrompt SQLite, conserve la page affichée, et chaque réponse est vérifiée contre la requête et le catalogue courants. Les changements de masse sont regroupés à intervalles de 650 ms et différés pendant l’indexation ou l’analyse. Une modification effectuée par une autre application peut nécessiter **Actualiser**.

Les miniatures sont indépendantes de la recherche. Les tuiles visibles des supports connus indisponibles consultent le cache mémoire et le cache Windows uniquement. Une absence de miniature laisse l’emplacement vide. Si un support est déconnecté après le dernier contrôle, les fournisseurs asynchrones peuvent encore tenter un accès. Un résultat ne disparaît pas pour cette raison. Seules les commandes exigeant le fichier sont conditionnées par sa disponibilité indexée.

## Mesures locales

Linux x64, .NET 10, Release, SQLite local. Exécuter `dotnet run -c Release --project ImageCatalog.Tests -- --bench-r8`. Chaque corpus comprend deux racines fictives, deux homonymes, deux mots-clés, vingt années possibles et des dates absentes. Les chemins des originaux ne sont pas montés. Les médianes de cinq exécutions après échauffement incluent ouverture, contrôles du catalogue, décompte et matérialisation de 80 éléments au plus.

| Photos | Texte (ms) | Personne (ms) | Combiné (ms) | Première page (ms) | Dernière page (ms) | Allocations par recherche (Kio) |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 000 | 3,08 | 3,69 | 4,64 | 2,58 | 2,94 | 98–146 |
| 10 000 | 7,03 | 18,39 | 19,79 | 4,41 | 6,11 | 96–168 |
| 50 000 | 24,36 | 81,53 | 114,93 | 9,18 | 43,85 | 96–167 |

Les deux dernières colonnes temporelles utilisent une recherche sans filtre, triée par date. Le texte seul recherche « randonnée ». La requête combinée associe « lac », une personne, le mot-clé Été et une date minimale au 1er janvier 2001. Sur 50 000 lignes, elle retourne 3 333 résultats. Les allocations sont les moyennes par scénario mesurées sur le thread appelant via GC.GetAllocatedBytesForCurrentThread. La plage exclut les caches natifs SQLite et les images. Il ne s’agit pas du pic mémoire de l’application.

Chaque page utilise deux requêtes de résultats. L’ouverture vérifie cinq valeurs SQLite du catalogue. Chaque UUID actif sélectionné demande en plus une lecture de redirection et une de validité, avec une lecture de plus par fusion. Le test par personne et le test combiné en utilisent donc neuf au total, les autres sept, hors gestion de transaction et initialisation du pilote. Retrouver la position d’une sélection lors d’une actualisation peut ajouter une requête. Pas de commande SQLite par vignette. Les sous-requêtes de projection sont limitées à la page.

Le banc imprime EXPLAIN QUERY PLAN. Les plans observés utilisent l’index virtuel FTS5 et la clé entière de Photograph, IX_PersonAssociation_Person, la clé unique de Keyword et IX_PhotographKeyword_Keyword pour l’intersection. La pagination chronologique parcourt IX_Photograph_CaptureDate. Les tris composites peuvent utiliser une table temporaire. Le coût de la pagination OFFSET augmente avec le décalage. Aucun nouvel index de tri n’a été ajouté.

Le lecteur SQLite effectue zéro ouverture d’original ou de XMP, zéro décodage et zéro appel IA. Le test de métadonnées retire physiquement l’original et le compagnon avant de relire la fiche. Les fichiers de la base et de son journal restent nécessaires. Le banc n’inclut ni les miniatures ni un NAS. Mesurer ces deux postes sur la machine Windows cible.

## Validation Windows

Exécuter `dotnet run -c Release --project ImageCatalog.Wpf.WindowsTests -- --background` sur un poste Windows puis vérifier avec le clavier et la souris.

1. Démarrer sans Ollama ni modèles installés, sans catalogue configuré. Ouvrir les répertoires, fermer, rouvrir, créer un catalogue et indexer sans détection.
2. Afficher les trois fenêtres en parallèle. Vérifier la réactivation, les redimensionnements et la restauration des préférences après redémarrage. Changer de catalogue pendant une saisie rapide et vérifier que les anciens résultats ne reviennent pas.
3. Sélectionner deux homonymes par portrait et UUID, un alias, des groupes opposés et une date. Tester deux fichiers homonymes, le défilement, le tri et les changements de page.
4. Éditer une photo R7, créer une région, renommer puis fusionner une identité dans Personnes. Vérifier l’actualisation et la sélection. Tester chaque action d’album puis la restauration d’une sauvegarde.
5. Débrancher un support de test. Vérifier les résultats, la fiche, le comportement des caches et les commandes après contrôle de disponibilité. Mesurer séparément la latence des miniatures sur le NAS.
6. Sur une copie, demander une réanalyse puis une consolidation explicites. Vérifier leur périmètre, l’annulation de la fermeture et la fin contrôlée des traitements. Contrôler les erreurs dans Diagnostics.

## Feuille de route

R8 couvre la recherche structurée locale et les albums. Les étapes ultérieures pourront ajouter une carte, des critères sémantiques et une recherche de similarité. La surveillance permanente des XMP et les changements d’architecture de reconnaissance restent hors de ce lot.
