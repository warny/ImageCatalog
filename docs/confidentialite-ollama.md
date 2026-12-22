# Confidentialité et échanges Ollama

Vérifiez l’adresse du serveur avant de lancer une analyse. Un serveur Ollama distant reçoit l’aperçu et le texte du prompt. Le mode à alias de l’analyse référencée est actif par défaut hors boucle locale. L’option nominative transmet aussi les noms exacts de la photographie au serveur en analyse et en révision. Les synthèses utilisent les alias collectifs. Cette politique couvre aussi les commandes ordinaires de la CLI et de WPF. Aucune liste nominative SQLite séparée ne contourne le mode à alias.

Une projection à alias ne garantit pas l’anonymat. L’image, la consigne saisie, les indices de classement, les textes libres et les réponses peuvent identifier une personne. La résolution locale et le nom du fichier affichés dans la fenêtre peuvent révéler davantage que la demande HTTP. Les politiques de conservation du serveur sont indépendantes de l’application.

La fenêtre WPF lit la session en mémoire. Les 64 dernières tentatives sont consultables, avec une limite de 65 536 caractères par champ de texte affiché et une indication des retraits. La fermeture de la fenêtre conserve la session. Effacer l’historique ou lancer un nouveau traitement le remplace. Une nouvelle tentative peut apparaître après effacement. Aucun en-tête HTTP ni image Base64 n’est collecté par cet historique. Le masquage de motifs de secrets usuels ne peut pas protéger tout texte arbitraire. Ne saisissez pas de secrets. Vérifiez également les chemins et détails d’exception avant de partager un diagnostic.

La réflexion peut aussi contenir des données personnelles. Le texte reçu reste consultable en mémoire, même masqué, dans la limite de 32 768 caractères par tentative. Les boutons de copie de l’échange et de la session l’excluent. En CLI, `--show-thinking` écrit ce texte sur stderr. Une redirection ou un outil de journalisation externe peut donc le conserver.

Aucun export automatique des conversations ni télémétrie. Le presse-papiers est une copie volontaire hors du contrôle d’ImageCatalog. Les résultats, erreurs et sauvegardes de traitement conservent leurs propres règles. Le compagnon peut contenir des noms publics, des liens et du texte résolu.

## Choix initial et migration

En l’absence de choix, seuls localhost et les adresses IP de boucle locale HTTP(S) sans information utilisateur activent la projection nominative. Aucun test DNS ou réseau. Un serveur privé, un alias DNS ou une adresse inconnue reçoit les alias seuls. Une boucle locale peut elle-même relayer les données ailleurs. Vérifiez le service avant utilisation. Les clients référencés CLI et WPF refusent les redirections HTTP automatiques.

Une ancienne préférence absente ou nulle sélectionne la règle automatique. Une ancienne valeur false sérialisée est indiscernable d’un refus volontaire. Elle reste donc désactivée. Une ancienne valeur true vaut pour l’adresse enregistrée. WPF affiche le mode et réévalue l’autorisation quand on change l’adresse. Pour autoriser un serveur distant, cochez l’option après sa saisie. Le CLI applique la même règle automatique sauf si l’on précise une des options exclusives `--aliases-only` et `--send-reference-names`. Seul le mode effectif entre dans le profil avec les paramètres de génération.

La fenêtre peut afficher les chemins complets et les noms locaux du résultat même si Ollama n’a reçu que les alias. En plus des tentatives, elle garde au plus 64 résultats de publication en mémoire, chacun limité à 65 536 caractères affichés.
