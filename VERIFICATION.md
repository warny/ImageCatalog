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
