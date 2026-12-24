using ImageCatalog.Core;

namespace ImageCatalog.Ollama;

/// <summary>Assembles the photo analysis with the Ollama implementation of the standard chat interface.</summary>
public sealed class OllamaClient(HttpClient http, string model, int contextWindow = 16384, Conversation? history = null, bool sendNames = false,
    int generationLimit = AnalysisDefaults.GenerationLimit, OllamaPrompts? prompts = null,
    string think = "false", Action<string>? thinkingDiagnostic = null)
    : ChatReferenceModel(new OllamaChatClient(http, contextWindow, model), model, contextWindow, history, sendNames,
        generationLimit, prompts, think, thinkingDiagnostic);
