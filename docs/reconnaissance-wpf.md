# Reconnaissance faciale dans WPF

L’intégration R4b bis part de `34bc0085f6cee38b1bab4c0d498b534e6cafd1b1`.
L’audit a relevé un cycle d’annulation commun à l’indexation et à la
fermeture principale, un regroupement jusque-là lié à la durée de vie de
la fenêtre Personnes, et une lecture des personnes protégée par génération.
L’intégration réutilise la connexion active, le mécanisme d’arrêt,
l’indexeur YuNet, le fournisseur CPU SFace, la reconnaissance incrémentale
et le regroupement. Le schéma reste en SQLite v10.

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

Si plusieurs fournisseurs de représentations sont inscrits dans le
catalogue, le regroupement seul demande de sélectionner le fournisseur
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
