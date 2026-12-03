using CommandLine;
using ImageCatalog.Cli;
using ImageCatalog.Core;
using ImageCatalog.Formats;
using ImageCatalog.Ollama;

return await Parser.Default.ParseArguments<Options>(args).MapResult(
    Run,
    errors => Task.FromResult(errors.All(error => error is HelpRequestedError or VersionRequestedError) ? 0 : 1));

/// <summary>
/// Application entry point for the Image Catalog CLI tool.
/// Orchestrates image catalog generation and state management.
/// </summary>
static async Task<int> Run(Options o)
{
    using var stop = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
    Console.CancelKeyPress += cancel;
    try
    {
        var thumbnails = ThumbnailProvidersConfiguration.Current;

        // Ensure the source directory exists
        if (!Directory.Exists(o.Directory)) throw new DirectoryNotFoundException(o.Directory);

        var url = AnalysisDefaults.ValidateEndpoint(o.Url, o.Naming, o.Timeout, o.ContextWindow);

        var files = ImageSelection.Enumerate(o.Directory, stop.Token, o.Recursive,
            o.IncludeExtensions, o.ExcludeExtensions, o.IncludePattern, o.ExcludePattern, thumbnails);

        // Log count of retained images
        Console.WriteLine($"Images retenues : {files.Length}");

        // Exit if no files matched the criteria
        if (files.Length == 0) return 0;

        // Create ImageFileFactory with naming strategy for sidecar management
        var factory = new ImageFileFactory(new XmpSidecarWriter(o.Naming == "append"));

        var key = RunConfigurationKey.Create(o.Directory, o.Model, url, o.Instruction, o.ContextBatchChars,
            o.ContextWindow, o.Naming, o.IncludeExtensions, o.ExcludeExtensions, o.IncludePattern, o.ExcludePattern, o.Recursive);

        var extensions = ImageSelection.ExtensionsForStateValidation;
        var statePath = StateSession.Resolve(o.State, o.Directory, extensions);
        using var session = await StateSession.OpenActiveAsync(statePath, key, o.Force, factory, files, extensions, stop.Token);

        // Create HttpClient for Ollama API communication with configured timeout
        using var http = new HttpClient { BaseAddress = url, Timeout = TimeSpan.FromSeconds(o.Timeout) };

        // Initialize CatalogPipeline with factory, Ollama client, and console logger
        var pipeline = new CatalogPipeline(factory, new OllamaClient(http, o.Model, o.ContextWindow), Console.WriteLine);

        // Execute the main catalog processing pipeline
        if (session.State.Photos.Count > 0) Console.WriteLine($"Reprise du traitement précédent : {session.Path}");
        var outcome = await session.ExecuteAsync(pipeline, files,
            new(o.Readers, o.AiWorkers, o.QueueCapacity, o.ContextBatchChars, o.Instruction), o.DryRun, stop.Token);
        if (outcome.CleanupWarning is { } warning) Console.Error.WriteLine(warning);
        if (outcome.StateDeleted) Console.WriteLine("État de reprise supprimé.");

        // Log completion message (original images remain unmodified)
        Console.WriteLine("Terminé. Les fichiers images originaux sont inchangés.");
        return 0;
    }

    // Handle graceful cancellation while preserving state
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { 
        Console.Error.WriteLine("Interrompu ; état de reprise conservé."); 
        return 130; 
    }

    // Handle unexpected errors and log them to stderr
    catch (Exception ex) { 
        Console.Error.WriteLine(ex.ToString()); 
        return 1; 
    }

    // Remove cancel event handler in finally block
    finally { 
        Console.CancelKeyPress -= cancel; 
    }
}
