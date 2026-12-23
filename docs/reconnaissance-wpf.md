# Reconnaissance faciale dans WPF

L’intégration R4b bis part de `34bc0085f6cee38b1bab4c0d498b534e6cafd1b1`.
L’audit a relevé un cycle d’annulation commun à l’indexation et à la
fermeture principale, un regroupement jusque-là lié à la durée de vie de
la fenêtre Personnes, et une lecture des personnes protégée par génération.
L’intégration réutilise la connexion active, le mécanisme d’arrêt,
l’indexeur YuNet, le fournisseur CPU SFace, la reconnaissance incrémentale
et le regroupement. Cette étape utilisait SQLite v10. R4c utilise le catalogue v11 de R5a bis.

## Configuration et commandes

Ouvrir **Personnes → Traitements → Paramètres de reconnaissance**. Choisir
le fichier officiel `face_recognition_sface_2021dec.onnx` avec **Parcourir**.
La validation de l’empreinte et du contrat a lieu au lancement d’un calcul.
Le modèle reste sur disque local et ne fait pas partie de la publication.
Les seuils initiaux sont 0,35 (admission), 0,40 (référence fiable) et 0,02
(marge). L’autorisation de créer des personnes quand des références
manquent est facultative et augmente le risque de doublon.

Le sélecteur propose le dossier de la fenêtre principale, ce dossier
avec ses sous-dossiers, ou toutes les photographies déjà indexées.
Un changement de dossier ou de préférences s’applique à la prochaine
campagne.

| Commande | Effet |
| --- | --- |
| Détecter et indexer les visages | Actualise les occurrences et les portraits avec la détection incrémentale. |
| Calculer les embeddings | Calcule les représentations SFace manquantes ou obsolètes et réutilise les fraîches. |
| Regrouper les personnes | Regroupe les représentations admissibles en conservant les décisions humaines. Les références hors périmètre restent disponibles. |
| Reconnaissance complète | Valide le modèle puis enchaîne les trois étapes et actualise l’annuaire. |
| Réexaminer les liens | Vérifie les liens automatiques et propose les transferts. |
| Rechercher les rapprochements | Compare les personnes et propose des fusions à examiner. |

Si plusieurs fournisseurs de représentations sont inscrits dans le
catalogue, chaque opération hors ligne demande de sélectionner le fournisseur
voulu. Une erreur de modèle ne déconnecte pas un catalogue valide. Le
bilan de reconnaissance distingue les états de détection, les sources et
continuités à vérifier, les erreurs par photographie et les refus de
publication. Les publications déjà validées servent à la reprise.
L’arrêt intervient aux frontières coopératives, notamment après le
retour d’une inférence native.

## Validation manuelle sur Windows

1. **Configuration.** Ouvrir les paramètres depuis Personnes, sélectionner
   SFace et enregistrer les seuils. Redémarrer et vérifier les valeurs.
2. **Catalogue réel existant.** Ouvrir une copie v9 R3b depuis **Catalogue →
   Ouvrir un catalogue** et accepter l’ouverture, qui migre la copie vers
   v10. Dans Personnes, choisir **Catalogue entier** puis **Regrouper les
   personnes**. Sur le corpus de référence, vérifier huit personnes,
   quatre associations par comparaison, quatre paires correctement
   regroupées, aucune occurrence non attribuée et une association
   fragile. Comparer les partitions seulement après la campagne. Relancer
   et vérifier les compteurs sans création ni transaction.
3. **Reconnaissance complète.** Créer un catalogue d’essai, sélectionner
   un dossier de photos dans la fenêtre principale et lancer
   **Reconnaissance complète** depuis Personnes. Observer les trois étapes,
   consulter l’annuaire et relancer pour vérifier la réutilisation et la
   stabilité des personnes.
4. **Annulation.** Lancer la reconnaissance sur une série suffisamment
   grande et cliquer **Arrêter** pendant les embeddings. Vérifier la
   conservation des résultats validés et reprendre. Refaire le scénario
   en fermant Personnes puis en demandant l’arrêt depuis le menu Catalogue.
5. **Hors ligne.** Avec des représentations admissibles déjà enregistrées,
   rendre le modèle temporairement indisponible. Vérifier la consultation
   et le regroupement.

Le corpus personnel, la réactivité du rendu et la durée de libération
d’une inférence native sur un bureau Windows doivent être vérifiés sur
le poste de validation.

## Relecture des décisions dans Personnes

Dans **Associations → Validation**, ouvrez les candidatures depuis un visage
ou une personne. La comparaison utilise les références enregistrées, même
si le portrait représentatif a changé. Elle fonctionne sans charger SFace.
Les cadrages et la vue photographique à la demande dépendent des sources
accessibles. Le fond blanc indique une décision humaine. Le dégradé
rouge, jaune et jaune-vert situe les similarités par rapport à la politique
enregistrée. Le score de détection reste distinct. Consultez le
[guide de lecture](validation-identites.md#lecture-des-portraits-associés).

Après un rejet, la comparaison relit les candidatures et permet de confirmer
une autre personne. La preuve reste historique. Si tout est rejeté, le visage
reste libre. Une confirmation humaine lève les rejets de la seule destination,
y compris ceux des personnes absorbées. La suppression définitive retire
la famille fusionnée et invalide ses dépendances. Les liens humains des
autres personnes demeurent protégés. Les preuves insuffisantes sont gris
bleuté, les liens solides documentés sont verts.

## Diagnostiquer un regroupement sans résultat

Dans **Personnes → Traitements**, vérifier le catalogue connecté et attendre
la fin des analyses, modifications et campagnes concurrentes. Choisir le
périmètre et lancer **Regrouper les personnes**. Avec plusieurs fournisseurs,
sélectionner celui des représentations attendues. **Reconnaissance complète**
passe d’abord par la validation SFace, la détection et le calcul incrémental.

Déplier **Dernier compte rendu du catalogue**, placer le curseur dans le
texte et utiliser Ctrl+A puis Ctrl+C. Le rapport est conservé en mémoire
après la disparition de la progression. Copier le texte avant une autre
opération ou un changement de catalogue. Relire les messages d’erreur pour
retirer les chemins personnels avant transmission.

| Observation | Vérification |
| --- | --- |
| Aucun départ ni nouvelle progression | Relever la disponibilité de la commande, la connexion et les traitements en cours. |
| Zéro photo | Vérifier le dossier de la fenêtre principale et la racine permanente. Comparer avec le catalogue entier. |
| Aucune occurrence éligible | Vérifier la détection courante, la disponibilité, la continuité et les visages ignorés. |
| Occurrences sans représentation | Comparer le fournisseur et les compteurs d’erreur de reconnaissance. Le regroupement seul ne calcule aucun embedding. |
| Décisions différées | Examiner les identités avec occurrences courantes sans vecteur ou sans ancrage admissible. Une identité purement historique ne bloque pas une création. |
| Aucun nouveau lien | Comparer les liens humains protégés, les liens inchangés, les ambiguïtés et les réexamens. Une ambiguïté peut être retrouvée sans publication. |
| Conflit ou interruption | Relever la dernière étape et les transactions déjà publiées. Une campagne concurrente peut rendre la photographie observée obsolète. |
| Publications sans changement visible | Vérifier les filtres de nom, de classement, de racine et la pagination. Comparer les compteurs avant et après réouverture de Personnes. |

Les occurrences et vecteurs sont comptés dans le périmètre figé. Les liens
protégés comptent les cibles humaines du parcours des vecteurs exploitables.
Les références de départ et les contradictions humaines portent sur le
catalogue entier. Les personnes sans référence sont décomptées parmi les
propriétaires d’occurrences. Les créations de fondateurs sont distinctes des
rattachements à une personne. La fin de campagne relit l’annuaire et les
compteurs de la fenêtre encore ouverte même en l’absence de notification
d’écriture. Une erreur préalable peut interrompre le traitement avant que
les compteurs du regroupement soient disponibles.

### Comparaison R5a et R5a bis

Même catalogue synthétique v10 copié avant chaque essai, dix photographies
avec une occurrence chacune, deux identités humaines dont une sans nom,
un veto, une représentation manquante, un fondateur automatique, des liens
solide et fragile et une ambiguïté. Regroupement initial des six premières
photos puis campagne sur le catalogue entier avec les mêmes vecteurs et seuils.
Comparaison des membres par position de photographie, indépendamment des UUID.

| Révision | Créations | Rattachements | Humains protégés | Ambiguïtés | Transactions puis rejeu |
| --- | ---: | ---: | ---: | ---: | ---: |
| 183ab0f (v10) | 1 | 2 | 2 | 3 | 5 puis 0 |
| 28c7e44 (première v11) | 1 | 2 | 2 | 3 | 6 puis 0 |
| 07978ff (v11 finale) | 1 | 2 | 2 | 3 | 6 puis 0 |
| Correction 4099b5b | 1 | 2 | 2 | 3 | 5 puis 0 |

La comparaison textuelle SQL réécrivait une preuve v10 inchangée dès
l’ajout du cosinus aux références dans d8917b8, puis d’autres champs de
présentation. Le test CheckLegacyCampaign échoue sur 07978ff. La publication
accepte désormais aussi la sérialisation v10 exacte de la même décision.
Les versions, l’ordre des références, la marge, la politique et le fournisseur
restent déterminants. Une preuve retirée ou invalidée ne correspond pas à
cette forme. Les décisions obtenues sont identiques dans les quatre essais.

Cette écriture supplémentaire ne démontre pas la cause du blocage Windows
signalé. Les tests portables des deux traitements et des trois périmètres
utilisent des photos de test déjà indexées et un fournisseur de test.
La comparaison sur le catalogue réel reste nécessaire. Sur des copies
indépendantes, noter le SHA, le traitement, le périmètre, le fournisseur,
le rapport et l’évolution des compteurs. Ne pas purger les représentations
ni modifier les seuils pour faire cet essai.

## Dernière tentative et décisions différées

Le panneau remplace le précédent résultat dès le démarrage effectif.
Une commande concurrente refusée ne constitue pas une tentative. Le rapport
est conservé en mémoire dans l’espace catalogue, y compris si Personnes est
fermée puis rouverte. Une autre connexion validée le réinitialise. En cas de
déconnexion, utiliser **Copier le dernier compte rendu du catalogue** dans
le menu Catalogue de la fenêtre principale avant de se reconnecter.

Les heures locales avec décalage, la durée, le type, l’identifiant et le
chemin du catalogue, le dossier et le périmètre proviennent de la tentative.
Le fournisseur et la politique sont précisés lorsqu’ils ont été déterminés.
Une annulation, une interruption, une erreur du modèle, un conflit, une
erreur SQLite ou une perte de connexion conservent leur diagnostic. Si la
réouverture échoue, les deux erreurs sont indiquées. Les notifications
tardives ne remplacent pas le résultat final. Le compteur de transactions
est la différence de WriteCount sur la même instance pendant le traitement.
Il inclut les écritures déjà validées avant interruption et ne mesure ni les
lignes modifiées ni les écritures d’un autre processus. Les transactions de
regroupement sont indiquées séparément. Le texte peut contenir des chemins
personnels. Il ne contient aucun vecteur.

### Comprendre les blocages

Le périmètre compte les occurrences courantes non ignorées sur les photos
disponibles dont la continuité est établie. Les représentations exploitables
sont celles du fournisseur retenu dans ce périmètre. La différence donne
les occurrences sans représentation exploitable. Les liens automatiques
à réexaminer incluent aussi ceux sans vecteur dans les photos sélectionnées.

Les références et les personnes sont évaluées sur le catalogue entier au
début du regroupement. Les humains et les fondateurs admissibles fournissent
les ancrages. Une référence solide est utilisable seulement chez une personne
ayant un ancrage. Les contradictions humaines et les preuves de liens
marquées invalidées sont globales. Ces dernières sont distinctes des
décisions interrompues à la publication.

- Un propriétaire sans occurrence courante non ignorée ne bloque aucune
  création. Les fiches sans aucun lien facial sont hors de ce compteur.
- Une personne avec des occurrences courantes non ignorées peut manquer
  de représentation exploitable ou disposer de vecteurs sans ancrage valide.
  Le classement comme inconnue ne change pas cette règle.
- Une telle personne bloque effectivement une création si une cible
  n’atteint pas le seuil d’admission, si la protection R4b est active et
  si cette personne n’est pas rejetée pour cette cible. Le décompte porte
  sur les personnes distinctes concernées par au moins une décision différée
  traitée sans conflit, y compris lors du rejeu. Une décision peut avoir
  plusieurs causes de blocage. Un veto ne vaut que pour la paire concernée.

### Protocole Windows sur le catalogue existant

1. Ouvrir le catalogue habituel et la fenêtre **Personnes**.
2. Choisir le périmètre voulu. Vérifier le dossier et la racine.
3. Lancer **Regrouper les personnes** avec le fournisseur habituel.
4. Déplier **Dernier compte rendu du catalogue** et vérifier la tentative.
5. Comparer les créations, les rattachements et les ambiguïtés avec
   l’annuaire actualisé et ses filtres.
6. Relever les décisions différées et le nombre d’identités bloquantes.
7. Copier le compte rendu avec Ctrl+A et Ctrl+C dans sa zone de texte.
8. En cas de blocage, déplier **Identités bloquantes**. Examiner localement
   l’identifiant, le nom éventuel, le classement, le nombre d’occurrences,
   les vecteurs exploitables, les références avant contrôle d’ancrage et
   le motif. Ce détail nominatif est distinct du résumé copiable. Il réutilise
   l’instantané, sans nouvelle inférence ni correction des personnes.

Sur deux copies du scénario v10 décrit plus haut, avant et après migration,
les deux campagnes commencent avec 10 occurrences, 9 vecteurs,
3 personnes avec ancrage, 2 références humaines, 1 fondatrice et aucune
solide. Aucun propriétaire sans ancrage, conflit humain, report ni blocage.
Au rejeu, les deux catalogues ont 4 personnes avec ancrage, 2 références
humaines, 2 fondatrices et 1 solide. Aucune preuve de lien marquée invalidée
dans la copie migrée. Le scénario séparé avec une personne inconnue dont
la seule représentation manque produit bien deux décisions différées pour
une seule identité bloquante. Ces observations ne suffisent pas à attribuer
le problème du catalogue Windows à cette protection.

## Réexamen et rapprochements R4c

1. Choisir le périmètre et, si nécessaire, le fournisseur déjà inscrit.
   Les références restent globales. Ces commandes n’ouvrent pas de session SFace.
2. Après une correction, une fusion, une nouvelle représentation ou un
   changement de politique, lancer **Réexaminer les liens**. La progression
   suit les photographies. Un arrêt préserve les transactions terminées.
   Relancer **Regrouper les personnes** pour les visages encore libres.
3. Lancer **Rechercher les rapprochements** pour les doublons potentiels,
   notamment après rétablissement de références indisponibles. Une des
   personnes doit avoir une référence dans la sélection. Les concurrents
   extérieurs restent pris en compte.
4. Comparer les portraits, les statuts, les effectifs et les scores. Ouvrir
   la photo par la galerie si elle est accessible. La validation est
   volontaire et termine cette consultation. Le rapport partageable donne
   les compteurs sans noms ni vecteurs. Les chemins et identifiants
   techniques peuvent rester sensibles.

Contrôle Windows sur une copie de catalogue avec deux personnes proches et
un lien fragile, en Debug puis Release. Déconnecter le NAS, choisir chaque
périmètre, vérifier progression, arrêt et actualisation des badges. Tester
les commandes contextuelles, la fermeture sans modification, le transfert
confirmé et la prévisualisation avec permutation de destination. Rétablir
le NAS pour l’ouverture de la photo. Lancer aussi
`dotnet run --project ImageCatalog.Wpf.WindowsTests -c Release` sur bureau interactif.

### Contrôles supplémentaires de stabilisation

- Sur une copie locale, confirmer deux apparences d’une personne, regrouper
  puis réexaminer. Vérifier le propriétaire, le badge solide et la couleur
  après promotion, puis le rejeu sans écriture.
- Invalider un appui automatique. Vérifier les compteurs, le rouge des
  descendants, les ambiguïtés historiques et le blanc des décisions humaines.
- Provoquer un rejet partiel. Comparer les rapprochements ordinaires et les
  conflits présentés ensuite sans bouton de fusion. Ouvrir les photographies,
  revenir à la galerie puis tester sans NAS.
- Dans une autre instance, modifier un classement, un rejet ou une représentation
  pendant la prévisualisation. La validation et l’inversion de destination doivent
  refuser la proposition périmée. Relancer la recherche pour obtenir une nouvelle
  proposition. Vérifier séparément l’annulation de la boîte de dialogue et l’arrêt
  de campagne, puis la fusion manuelle indépendante.
- Avec la création dérogatoire, comparer les compteurs avant et après retour
  des représentations. Confirmer le fondateur puis contrôler son badge historique.

Pour vérifier le bilan du réexamen, choisir une photo contenant deux visages
dont l’un sert d’appui à l’autre. Provoquer une ambiguïté sur cet appui.
Contrôler le nombre de promotions abandonnées, les invalidations propagées
hors dossier et les couleurs après actualisation. Une suggestion retirée
après recalcul final ne doit ouvrir aucun dialogue. Si le bilan conseille
un autre réexamen, le lancer explicitement et contrôler l’absence d’écriture
une fois les relations stabilisées.

## Synchroniser les personnes dans les XMP

Le ruban **Personnes → Traitements** propose la [synchronisation explicite](synchronisation-identites-xmp.md) dans le périmètre choisi. Pour limiter le traitement à des photos, sélectionner leurs visages ou ouvrir une photo et cocher la limitation à la sélection. La simulation est activée à l’ouverture. Le traitement utilise la progression, l’arrêt et le rapport copiable du catalogue. Le volet privé des conflits expose séparément les valeurs à comparer. Les noms lus dans les métadonnées n’entraînent aucun changement des décisions humaines.

Une nouvelle détection laisse les anciens noms visibles jusqu’à la synchronisation par le propriétaire. Un conflit de géométrie empêche également le retrait d’un nom. Le rapport distingue les absences, les écritures différées et les conflits de provenance. « Conforme » décrit le compagnon par rapport au catalogue et ne certifie pas une nouvelle lecture SHA-256 de l’original.

## Analyse référencée R6b

Le ruban Analyse propose le traitement incrémental, le recalcul forcé, la résolution locale et le contrôle filtrable du dossier. Les commandes reprennent les réglages existants du traitement. Le forçage est ponctuel. La simulation peut solliciter le modèle. Aucun regroupement facial ne découle de ces commandes. Voir le [guide et les mesures](analyse-semantique-referencee.md).

La fenêtre de diagnostic distingue une sélection différente, une série incomplète, une cohérence historique indéterminée et une obsolescence constatée. La colonne locale reste indépendante. Après une publication partielle, stabiliser le dossier, rétablir la sélection et reprendre sans forcer. Un catalogue en attente peut être rattrapé indépendamment.

## Métadonnées et analyse référencée

Le ruban Métadonnées permet de reconstituer des compagnons indépendamment de la reconnaissance. Dans les paramètres, régler séparément les sources du contexte et les droits de modification du titre, de la description, des mots-clés et des champs techniques. Le choix de conserver un texte ne désactive pas sa lecture. Pour ne pas transmettre une source, désactiver son inclusion. Les réglages sont conservés pour les traitements suivants. Voir le [guide des métadonnées](fusion-metadonnees-xmp.md).

Dans l'état des analyses référencées, le bouton **Vérifier aussi les métadonnées originales** lance la lecture documentaire en arrière-plan avec les réglages capturés. Utiliser les filtres Contexte modifié, Non vérifiée, À publier et Inférence. L'option d'adoption des corrections est persistante. La désactiver après le lot si elle n'est souhaitée que ponctuellement. Le diagnostic d'un conflit ne vaut pas autorisation d'écriture.

## Consulter une exception

Cliquer sur le résumé d’erreur de l’analyse ou sur **⚠ Dernière erreur** dans la barre de statut. Au clavier, utiliser Tab puis Entrée. La fenêtre non modale est redimensionnable. Sélectionner une entrée, faire défiler ou sélectionner le texte, utiliser **Copier tous les détails**, puis **Fermer** ou Échap. Les informations et annulations demandées restent distinctes. Un nouveau message de progression n’efface pas le dernier diagnostic. L’entrée sélectionnée reste stable quand une autre erreur survient. Rouvrir la fenêtre pour actualiser la liste.

Les gestionnaires réduisaient parfois une exception à son message ou à sa traduction, ce qui perdait sa pile. FailureHistory conserve les 16 derniers instantanés en mémoire pour le processus, sans retenir le graphe d’exceptions. La capture inclut date locale avec décalage, opération, chemin et phase disponibles, type, message, HResult, source, méthode, piles, Data lisible, branches internes et représentation technique. L’analyse conserve aussi les échecs multiples des travailleurs avant propagation. Le résumé associé à une analyse reste lié à son propre diagnostic. Pour les autres traitements, utiliser le bouton de la dernière erreur et vérifier l’opération dans la liste.

La navigation, les chargements, miniatures, métadonnées, paramètres, opérations XMP, analyses, accès Ollama, détection et traitements du catalogue (indexation, représentations, regroupement, synchronisation) alimentent ce mécanisme aux points où une exception est disponible. Un résultat déjà réduit à une chaîne, une exception remplacée dans une bibliothèque ou un repli volontairement silencieux ne permet pas de retrouver une pile. Les informations restent locales. Le masquage de secrets usuels est limité. Vérifier les chemins, données personnelles et messages de bibliothèques avant de partager une copie, notamment avec un presse-papiers synchronisé.

### Contrôle sur un bureau Windows interactif

```powershell
dotnet run -c Debug --project ImageCatalog.Wpf.WindowsTests
dotnet run -c Release --project ImageCatalog.Wpf.WindowsTests
dotnet run -c Release --project ImageCatalog.Wpf.WindowsTests -- --background
```

Laisser le premier plan aux tests natifs. Le dernier mode utilise les événements WPF sans injection système. Vérifier également une connexion Ollama refusée, ouvrir le détail, relancer une opération et contrôler la stabilité de la sélection, la copie intégrale dans le Bloc-notes et la fermeture par Échap. Annuler ensuite une analyse et vérifier que cette annulation ne remplace pas l’erreur.

## Suivi du traitement

Cliquer sur la progression ou utiliser Tab puis Entrée. La fenêtre non modale présente les tentatives par ordre de départ. Sélectionner une demande pour lire son texte et la réponse progressive. Chaque requête est indépendante. Remonter suspend le suivi automatique. Revenir au dernier échange pour le rétablir. La vue interroge la session toutes les 125 ms tant qu’elle est ouverte. Elle ne relit pas les originaux et affiche les dimensions des aperçus PNG reconnus. Aucune miniature n’est conservée.

La demande apparaît sur fond gris, la réflexion dans un panneau jaune pâle repliable par échange et la réponse sur fond blanc. **Afficher la réflexion dans la conversation** montre ou masque le texte déjà reçu, même pendant une analyse. La fenêtre indique le niveau demandé. Ollama peut appliquer une autre valeur. Le panneau reste absent si le serveur ne transmet aucun fragment de réflexion. La mention de troncature du panneau ne signifie pas que la génération a été interrompue.

Comparer la réponse brute, la validation avec pointeurs TEI et la proposition résolue avant fusion. Une politique éditoriale peut préserver un texte différent sur disque. Les erreurs détaillées restent liées à leur tentative. Voir les [précautions de copie](confidentialite-ollama.md). Un rejeu conforme ou une résolution locale peut laisser la session vide.

| Libellé | Couleur |
|---|---|
| Inactif | Neutre |
| En cours ou finalisation | Bleu |
| Succès à 100 % | Vert |
| Avec avertissements ou résultat partiel | Orange |
| Annulé à la dernière progression | Gris |
| Échec | Rouge |

La simulation est signalée séparément. La navigation conserve le bilan jusqu’au prochain traitement.

### Contrôle sur poste Windows avec modèle local

1. Sur un bureau interactif, lancer `dotnet run -c Release --project ImageCatalog.Wpf.WindowsTests` puis en Debug. Vérifier ouverture, fermeture et réouverture au clavier et à la souris.
2. Préparer sur une copie autorisée un portrait annoté pendant une randonnée sur la Tournette et une seconde photo sans cette personne. Synchroniser les identifiants IPTC et contrôler les régions. Installer `ollama pull qwen3.5:4b`, vérifier le serveur local et choisir ce modèle dans WPF.
3. Forcer une analyse référencée dans chaque mode. Contrôler le nom ou son absence dans la demande, le lieu, les crochets dans la réponse, les URI validées, les faits de synthèse par photo, la révision, le rendu et enfin les champs dc:title et dc:description du XMP. Vérifier l’absence de transfert entre photos et de récitation des EXIF.
4. Fermer puis rouvrir pendant la génération, remonter, copier et suivre deux réponses parallèles. Comparer durée et mémoire du processus sur la même série forcée avec fenêtre ouverte puis fermée après chauffe. Tester interruption du serveur, annulation et refus d’écriture. Rejouer sans forcer et vérifier l’absence de requête. Renommer puis résoudre hors ligne.

### Résultats XMP et finalisation

Déplier **Résultats XMP de la session** pour consulter les champs retenus après fusion référencée. Choisir le chemin complet dans la liste, notamment en résolution locale. Une tentative acceptée sélectionne le résultat correspondant quand il est disponible. L’affichage compare le titre et la description par défaut et les mots-clés avant et après fusion. « Conservé » désigne un champ laissé à la politique éditoriale. Une simulation n’a rien écrit. Un refus ou un échec avant écriture ne fournit pas de résultat publié. La vue décrit l’instant de publication, sans surveiller ensuite les éditions externes.

La finalisation attend la passe d’indexation qui couvre les demandes de métadonnées déjà enregistrées. Une passe de remplacement reprend les attentes en cours. Les changements indépendants ultérieurs n’annulent pas un résultat terminé. Un échec de la passe requise entraîne un avertissement. L’annulation interrompt l’attente et la navigation libère celle de l’ancien dossier.

**Analyser ou reprendre** et **Forcer la réanalyse** incluent les références sans commande supplémentaire. Une détection seule ayant écrit des régions XMP reste en finalisation bleue pendant la passe de métadonnées nécessaire. Un échec de cette passe donne un avertissement orange. La simulation, une détection sans écriture ou la navigation vers un autre dossier dispensent de cette attente. Les erreurs de validation restent consultables par tentative. Le masquage protège les valeurs d’authentification tout en laissant lisible une signature comme `CancellationToken token`.

## Édition manuelle hors ligne

Sur une photographie indexée, utiliser **Modifier les métadonnées…** ou Ctrl+M depuis la vignette. Le [guide R7](edition-manuelle-metadonnees.md) détaille les gestes et la recette Windows. Une zone libre peut entourer une silhouette, y compris sans visage. La liste donne accès aux zones superposées. Les rectangles de détection ont un contour en pointillés dans l’éditeur. Leur identité peut être corrigée si elle est admissible, leur géométrie reste fixe. Le sélecteur interroge les noms et lit les portraits déjà disponibles. Les zones manuelles ne participent ni aux embeddings ni aux regroupements. La visibilité des superpositions de la galerie suit le réglage de régions.
