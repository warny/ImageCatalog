# ImageCatalog.Ollama

Analyse visuelle, synthèse et révision par un modèle d’IA. L’accès au modèle passe par `IChatClient`, l’interface standard de Microsoft (`Microsoft.Extensions.AI.Abstractions`).

## Composants

| Classe | Rôle |
| --- | --- |
| `ChatReferenceModel` | Consignes, reprises et validation des réponses. Ne dépend que de `IChatClient`. |
| `ChatAnswer` | Réunit les fragments d’une réponse, dans la limite de 65 536 caractères |
| `OllamaChatClient` | Implémente `IChatClient` pour `/api/chat` |
| `OllamaResponseReader` | Décode le flux d’Ollama : 4 Mio au plus, 512 Kio par ligne |
| `OllamaClient` | Assemble `ChatReferenceModel` et `OllamaChatClient` |
| `IModelCatalog`, `OllamaModelCatalog` | Liste des modèles et niveaux de réflexion, absents de l’interface standard |
| `OllamaPrompts` | Consignes modifiables par l’utilisateur |
| `Thinking` | Conversion du niveau de réflexion |
| `Conversation` | Historique borné des échanges, affiché par l’application Windows |

## Reprises

Deux mécanismes se combinent :

- **réseau** : jusqu’à trois essais pour une erreur sans statut HTTP, 429 ou 5xx, en respectant `Retry-After` dans la limite de 30 secondes ;
- **contenu** : jusqu’à trois essais quand la réponse est invalide.

Une réponse tronquée est redemandée si la réflexion est désactivée. Sinon, l’analyse s’arrête et l’erreur indique les budgets.

## Options transmises

| Option standard | Valeur |
| --- | --- |
| `ModelId` | Modèle de la phase |
| `Temperature` | 0 |
| `ResponseFormat` | JSON |
| `MaxOutputTokens` | Limite de réponse, absente si elle vaut -1 |
| `Reasoning.Effort` | Pour `false`, `low`, `medium` et `high` |
| `AdditionalProperties["think"]` | Pour `true` et les niveaux propres à un modèle |

La fenêtre de contexte (`num_ctx`) est un réglage d’`OllamaChatClient`.

## Changer de fournisseur

Construire `ChatReferenceModel` avec un autre `IChatClient` aux deux points d’assemblage : `Options.CreateClient` (CLI) et `AnalysisRunner.AnalyzeAsync` (Windows). Le fournisseur doit accepter les images et produire du JSON.

À prévoir :

- les reprises réseau ne reconnaissent que `HttpRequestException` ;
- le délai par tentative relève du client fourni ;
- la fenêtre des paramètres a besoin d’une implémentation de `IModelCatalog` ;
- certains messages nomment encore Ollama.
