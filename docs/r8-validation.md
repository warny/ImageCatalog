# Stabilisation de la recherche

## Référence avant intervention

La branche 119ce92 descend directement de 287e3d0 (#35 à #37). Le [run 51867347422](https://github.com/warny/ImageCatalog/actions/runs/51867347422) réussit sous Windows avec compilation, tests moteur et portables. Il ne lance pas les fenêtres natives. Les signalements du README WindowsTests sont antérieurs à R8. Le code de Reveal est identique sur main et garde un indice à travers UpdateLayout. Le lanceur interrompt les groupes au premier échec.

La galerie ne conserve qu’une tuile et RunPhotoAsync force une seule photo ou consolide. La table PhotographFacts v12 permet des projections JSON supplémentaires. HasAnalysis seul ne prouve aucune compatibilité. InspectSeriesAsync distingue le rendu local, les dépendances documentaires et la portée collective. CampaignIdentity et ReferenceCampaign restent responsables de la réutilisation effective lors du traitement. SemanticProjectionGuard contrôle les associations au moment de publier.

Une série commune multi-racines exige de dissocier le répertoire du checkpoint, le contexte de résolution des alias et la sauvegarde automatique de la consigne dans AnalysisViewModel. Utiliser le premier dossier de la sélection risquerait de remplacer sa consigne. Le traitement ordinaire doit conserver une campagne par dossier.
