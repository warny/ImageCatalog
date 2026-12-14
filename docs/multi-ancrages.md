# R4c — Comparaison et consolidation

## Audit et responsabilités

Référence R4b, `e11c65b830bfd44a0f1b7314a79eedd2f9174dc0`. La sélection
par premier UUID écartait des apparences documentées. Le maximum brut
favorise les grands groupes. Une égalité textuelle avec la seule politique
courante aurait écarté les anciens liens solides. La projection des
ambiguïtés imposait la version 2. Enfin le regroupement ne revisitait
pas les liens attribués et un propriétaire sans racine pouvait bloquer
toute création.

- `FaceSimilaritySnapshot` fournit les représentations techniques courantes
  d’un fournisseur. `CatalogGrouping` capture dans la même lecture les
  propriétaires, rejets redirigés et l’époque. Il valide les preuves,
  compare puis publie. Le nom, le statut inconnu et le portrait de fiche
  n’interviennent pas dans le classement.
- `PersonGroupingPolicy` garde les paramètres CLI et WPF, avec rejet des
  champs JSON inconnus. La version d’algorithme est externe au fichier.
  `CatalogConsultation` et la lecture d’ambiguïté exposent les observations
  enregistrées. Voir le [contrat v2/v3](catalogue-sqlite.md#contrat-r4c-des-preuves-et-des-transactions).
- `CatalogReevaluation` et `CatalogConsolidation` utilisent les mêmes
  références, sans fichier photo, réseau, modèle ni matrice de distances.
  `CatalogRecognitionWorkflow` et la CLI les appellent directement.
  `PeopleWindow` réemploie la galerie et les transactions de `CatalogLifecycle`
  et de fusion. Ni le journal ni le nettoyage physique ne dépendent d’une
  nouvelle table. Menus contextuels et sélections ordinaires restent séparés.

## Décision pour un visage libre

Pour chaque personne non rejetée disposant d’une racine, R est le maximum
sur les ancrages et les références solides valides. A est le maximum parmi
les confirmations humaines admissibles, sinon parmi les fondateurs
compatibles. Une confirmation contradictoire ne participe pas. Les
fondateurs restent dans R mais ne peuvent supplanter les humains dans A.
Aucun lien fragile ne participe. Le fournisseur, la génération, la détection,
l’orientation, le contenu, la disponibilité, les versions et propriétaires
des références positives et concurrentes sont vérifiés. Une racine
fondatrice peut retrouver une représentation compatible après recalcul.
Les rejets ne valent que pour la paire visage et identité résolue.

1. Classer les personnes distinctes par R décroissant. L’UUID départage
   seulement les égalités de référence. Une égalité entre personnes
   admissibles entraîne une abstention même avec une marge minimale nulle.
2. Si R maximal est inférieur à 0,35 ou sans candidat, créer un fondateur.
   Par défaut, différer si une personne non rejetée ayant un visage courant
   non ignoré manque d’ancrage, y compris si elle n’a aucun vecteur.
   Les propriétaires uniquement historiques ne bloquent pas. L’option
   `AllowNewPeopleWithoutReferences=true` autorise une création ordinaire
   signalée, sans statut provisoire ni classement inconnu. Relancer la
   recherche de rapprochements après récupération des représentations.
3. Si A du premier est inférieur à 0,35 ou si R1 − R2 est inférieur à 0,02,
   laisser une ambiguïté. Un concurrent sous le seuil reste dans la marge.
   Une référence solide isolée ne peut contourner la garde d’ancrage.
4. Admettre le premier dans les autres cas. Le lien est solide si R et A
   atteignent 0,40, fragile sinon. Ces valeurs sont les défauts. La couleur
   utilise les scores et seuils historiques. Ni la confiance YuNet, ni la
   taille de région, ni la résolution du portrait ne mesurent la fiabilité
   de l’identité. Aucune pondération d’alignement n’est calibrée.

La campagne parcourt les photos et occurrences dans un ordre stable.
Une nouvelle racine ou référence solide peut servir aux suivantes. Changer
l’ordre d’arrivée de nouveaux visages peut donc changer les groupes, même
si permuter des ancrages préexistants de scores distincts ne change pas A.

## Réexamen et rapprochements

Après enrichissement, changement de modèle, de représentation, de seuils
ou de relations, le réexamen est explicite et limité aux photos choisies.
Il n’existe pas de file persistante de tâches. Les confirmations humaines
restent protégées. Les cibles indisponibles attendent le retour de leurs
vecteurs. Le regroupement ordinaire réexamine les reports et ambiguïtés.

### Stabilisation du réexamen

Dans le scénario de divergence, A possède R=0,68 et A=0,45, B possède
R=A=0,52. Les racines seules classent B devant A. Les références
indépendantes maintiennent A. La variante conservatrice retenue utilise
ces références quand le graphe les valide et se réduit aux racines lorsqu’il
ne subsiste aucune référence solide indépendante. Si les appuis manquent,
le lien est signalé, sans transfert. Un index inverse construit une fois
par campagne couvre aussi les concurrents v2 et v3. La fermeture issue
de chaque cible exclut celle-ci et ses descendants. Les arêtes des preuves
remplacées sont actualisées. Les photos comportant un lien solide passent avant les photos de liens
fragiles seuls, pour éviter de s’appuyer sur un lien retiré plus tard.
Les décisions d’une même photo restent atomiques. Ce parcours ne recherche
pas de point fixe global. Une évolution des appuis peut justifier une nouvelle
campagne, notamment après promotion. Les promotions ne deviennent pas des références
pendant la même campagne. Les racines humaines interrompent la propagation.

La réévaluation peut employer un nouveau fournisseur si ses représentations
sont disponibles. Elle vise le propriétaire courant, y compris pour un
fondateur absorbé. Une fusion n’est pas une confirmation individuelle.
Seule une nouvelle décision solide indépendante au bénéfice du propriétaire
courant autorise une promotion ou une revalidation. L’identifiant du lien
reste stable. Un lien solide valide peut aussi être renforcé si tout
l’appui déterminant, concurrent compris, devient humain et que la preuve
précédente dépendait d’au moins un lien automatique. Un gain numérique
isolé ne suffit pas. Le compteur Promoted inclut ces réécritures.
Une incompatibilité retire immédiatement la preuve et sa descendance
automatique des références utilisables, y compris hors périmètre, dans
la même transaction. Les scores et candidatures historiques sont conservés.
Les changements de propriétaire proposés nécessitent une confirmation.

La consolidation compare d’abord les paires d’ancrages prioritaires, y
compris les concurrents hors périmètre. Elle calcule le maximum brut sur
les autres références uniquement pour les propositions retenues. Le score
brut maximal est informatif. Le choix exige une paire directe d’ancrages
prioritaires atteignant le seuil fiable et une préférence réciproque avec
marge de chaque côté parmi les paires admises. Une égalité interdit la
suggestion. Le nombre de paires solides décrit les appuis, sans les traiter
comme indépendants. Les rejets excluent les comparaisons concernées et
sont signalés pour la paire d’identités si d’autres appuis subsistent.
Les paires contradictoires disposant encore d’appuis sont classées dans
une liste réciproque séparée, affichée après les propositions ordinaires
sans bouton de fusion. Elles ne peuvent masquer un rapprochement admissible.
Une paire sans appui autorisé disparaît. Les résultats ne forment aucune fermeture transitive. Les comparaisons
sont quadratiques dans le pire cas, avec seulement les deux premiers
niveaux par personne en mémoire. La validation reprend la prévisualisation
de fusion. Les suggestions ne sont ni persistées ni rejetées définitivement.

## Comparaison quantitative

`python tools/compare-grouping.py` reproduit 13 profils de scores fixés,
9 cibles connues et 4 nouvelles. Les colonnes VP et FP comptent les liens
corrects et erronés. VN désigne une création nouvelle justifiée, FN une
création en doublon. Les abstentions sont comptées séparément. Les taux
portent sur les 13 profils. Aucun report pour référence indisponible dans
ces profils. Le test SQLite dédié obtient deux reports par défaut puis
deux créations signalées sur autorisation explicite.

| Stratégie | VP | FP | VN | FN | Ambiguïtés | Créations | Corrects / erronés / abstentions (%) |
|---|---:|---:|---:|---:|---:|---:|---|
| A · R et premier ancrage | 3 | 0 | 2 | 0 | 8 | 2 | 23,1 / 0 / 61,5 |
| B · R et meilleur ancrage | 5 | 0 | 2 | 0 | 6 | 2 | 38,5 / 0 / 46,2 |
| C · A | 7 | 1 | 3 | 0 | 2 | 3 | 53,8 / 7,7 / 15,4 |
| D · min(R,A) | 7 | 1 | 3 | 0 | 2 | 3 | 53,8 / 7,7 / 15,4 |
| E · deuxième ancrage si disponible | 4 | 1 | 3 | 3 | 2 | 6 | 30,8 / 7,7 / 15,4 |

B résout deux apparences auparavant écartées. C et D coïncident puisque
A ≤ R. Dans deux profils de vérités opposées, R=0,82 et A=0,12 pour la
première personne contre R=0,75 et A=0,72 pour la seconde. C, D et E
choisissent la seconde à tort une fois. B s’abstient deux fois. E pénalise
aussi les apparences rares. Le test de trois identités anonymes attend
une suggestion directe correcte et zéro incorrecte. Le test de correction
attend un transfert proposé et aucun transfert automatique. Ces exemples
ne constituent pas des estimations de précision.

Sur 1 000 tirages de vecteurs unitaires indépendants en dimension 128,
le maximum moyen passe de 0,004 à 0,050, 0,101, 0,134 puis 0,189 pour
1, 2, 5, 10 et 40 références. La garde et la marge limitent la propagation
mais ne corrigent pas ce biais statistique. Le petit corpus V1c du
propriétaire (12 occurrences, 8 personnes, minimum intra 0,375132,
maximum inter 0,349451) ne permet aucune calibration. Sur deux copies
identiques d’un catalogue annoté, réserver des apparences de test, figer
ordre, seuils et confirmations, comparer les liens à la vérité terrain,
examiner chaque nouveau faux positif et noter séparément les suggestions.
Aucune mesure R4c sur photos personnelles n’est revendiquée.

## Mesures locales

Linux x64, .NET 10 Release, temps en ms arrondis, une exécution par taille,
sans correction du démarrage ni de la charge concurrente. État de mesure
R4b puis R4c avant durcissement final des contrôles de preuve.
`ImageCatalog.Tests --person-grouping-benchmark` groupe N−5 vecteurs
identiques en dimension 128, ajoute cinq visages puis rejoue. Cette première mesure du réexamen
comparait N−1 liens à un fondateur. Le réexamen stabilisé compare aussi les références indépendantes. Le test distinct
`--consolidation-benchmark` répartit N confirmations entre 20 personnes,
avec égalités partout et donc zéro suggestion. Les allocations sont
cumulées sur le processus et ne mesurent pas la mémoire résidente.

| N | Initial R4b / R4c | Lecture R4c | Décision | Publication | Cosinus | Mo alloués R4b / R4c | Transactions | +5 | Rejeu | Validation au rejeu | Réexamen |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 100 | 552 / 582 | 25 | 35 | 457 | 4465 | 3.6 / 3.705624 | 95 | 60.9 | 11.5 | 0.6 | 17.1 |
| 500 | 1685 / 1530 | 12 | 103 | 1409 | 122265 | 18.1 / 18.100672 | 495 | 49.1 | 37.5 | 2.7 | 72.8 |
| 1000 | 3400 / 3068 | 20 | 325 | 2715 | 494515 | 41.1 / 41.250184 | 995 | 116.5 | 111.8 | 4.6 | 80.5 |
| 2500 | 8968 / 8847 | 19 | 1756 | 7055 | 3111265 | 150.5 / 151.090392 | 2495 | 103.1 | 119.5 | 4.7 | 88.3 |
| 5000 | 21325 / 19981 | 35 | 6718 | 13201 | 12472515 | 450.0 / 451.166424 | 4995 | 205.1 | 175.4 | 13.6 | 195.4 |

| N | Consolidation (ms) | Cosinus | Mo alloués |
|---|---:|---:|---:|
| 100 | 331.8 | 4750 | 0.57 |
| 500 | 205.5 | 118750 | 1.36 |
| 1000 | 595.6 | 475000 | 2.65 |
| 2500 | 1965.1 | 2968750 | 6.50 |
| 5000 | 6544.6 | 11875000 | 12.94 |

Chaque ajout a validé cinq transactions. Aucun rejeu, réexamen de liens déjà solides ou rapprochement n’a écrit. Les temps de décision regroupent cosinus et sélection. La lecture inclut la capture relationnelle. Les variations entre exécutions ne démontrent pas un gain de vitesse.

## Cohérence du lot de réexamen

Le graphe des preuves **admissibles** est acyclique au départ. Le contrôle
itératif exclut les cycles historiques. Les promotions ne sont jamais
ajoutées à l’ensemble des références de la campagne. Une cible qui était
fragile, invalide ou transférée ne peut donc pas servir de référence à une
autre promotion du lot. Une cible déjà utilisable comme référence solide
ne peut changer de preuve que pour un appui entièrement humain, concurrent
compris. Ces arêtes aboutissent à des racines sans dépendance automatique.
Les références retirées restent exclues jusqu’à la fin de la campagne,
même en cas de revalidation ultérieure. Avec l’exclusion de la cible et de
ses descendants, aucune des nouvelles arêtes ne peut fermer un cycle.
Cette propriété concerne les preuves utilisables, les preuves historiques
invalides restant consultables.

Le moteur prépare les changements d’une photo dans le graphe en mémoire.
Si la fermeture des invalidations atteint une promotion préparée, il retire
cette promotion, remet ses anciennes arêtes puis recalcule la fermeture.
Une preuve antérieure indépendante reste intacte. Une preuve antérieure
dépendante est invalidée avec ses scores historiques. Les décisions
restantes et leurs effets sur les descendants sont publiés ensemble.
Un conflit d’époque interrompt la campagne et écarte les suggestions.

Après des écritures, si des transferts ont été proposés, une seule nouvelle
lecture cohérente reprend les références admissibles du catalogue final.
Elle doit retrouver l’époque attendue, le catalogue, le fournisseur et sa
génération. Seules les cibles proposées sont recomparées, avec les concurrents
et les exclusions du graphe actualisé. Le moteur retire toute proposition
dont le gagnant change ou qui devient ambiguë. Il actualise les scores et
l’ancrage des autres. Une nouvelle destination attend une autre campagne.
La confirmation humaine contrôle encore l’époque dans la transaction.

### Lecture du compte rendu

- `Promoted` compte les preuves renforcées et encore actives en fin de passage.
- `Flagged` compte les invalidations directes. `Propagated` compte les visages
  distincts atteints par propagation, dont `OutsideScope` hors sélection.
  Une invalidation propagée peut être suivie d’une revalidation. Ces nombres
  décrivent des événements et ne s’additionnent pas en un stock de liens.
- `Abandoned` compte les promotions préparées et écartées dans leur lot.
- `MayNeedAnotherReview` signale prudemment une interruption, un abandon,
  une propagation ou une modification des appuis avec plusieurs cibles.
  L’ordre des photos ne garantit pas un tri topologique. Un concurrent
  retiré plus tard ou un nouvel appui peuvent modifier le prochain classement
  sans rendre invalide une preuve antérieure indépendante. L’indicateur
  n’annonce ni corruption ni écriture certaine. Aucun passage automatique
  supplémentaire n’est lancé.
