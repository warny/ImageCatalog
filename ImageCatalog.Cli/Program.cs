using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.IO.Enumeration;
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
        // Ensure the source directory exists
        if (!Directory.Exists(o.Directory)) throw new DirectoryNotFoundException(o.Directory);

        // Validate naming strategy (must be "stem" or "append")
        if (o.Naming is not ("stem" or "append")) throw new ArgumentException("--sidecar-naming : stem ou append.");

        // Validate timeout and context window settings
        if (o.Timeout < 1 || o.ContextWindow < 2048) throw new ArgumentException("Délai ou fenêtre de contexte invalide.");

        // Validate Ollama URL scheme (must be HTTP or HTTPS)
        if (!Uri.TryCreate(o.Url.TrimEnd('/') + "/", UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
            throw new ArgumentException("URL Ollama HTTP(S) requise.");

        // Helper functions for extension parsing
        string[] Split(string value) => value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        HashSet<string> Extensions(string value) => Split(value).Select(x => "." + x.TrimStart('*', '.')).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Parse extension filters
        var include = Extensions(o.IncludeExtensions);
        var exclude = Extensions(o.ExcludeExtensions);

        // Define supported image extensions
        var supported = Extensions("jpg;jpeg;png;gif;bmp");

        // Validate extension filter constraints
        if (include.Count == 0 || !include.IsSubsetOf(supported)) throw new ArgumentException("Extensions acceptées : jpg, jpeg, png, gif, bmp.");

        // Initialize regex pattern for filename exclusion
        var regex = string.IsNullOrEmpty(o.ExcludePattern) ? null : new Regex(o.ExcludePattern, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

        // Parse filename inclusion patterns
        var patterns = Split(o.IncludePattern);

        // Enumerate image files matching all criteria (extension filters, filename patterns, regex exclusion)
        var files = Directory.EnumerateFiles(Path.GetFullPath(o.Directory), "*", o.Recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
            .Where(p => include.Contains(Path.GetExtension(p)) && !exclude.Contains(Path.GetExtension(p)))
            .Where(p => patterns.Length == 0 || patterns.Any(x => FileSystemName.MatchesSimpleExpression(x, Path.GetFileName(p), true)))
            .Where(p => regex is null || !regex.IsMatch(Path.GetFileName(p))).Order(StringComparer.Ordinal).ToArray();

        // Log count of retained images
        Console.WriteLine($"Images retenues : {files.Length}");

        // Exit if no files matched the criteria
        if (files.Length == 0) return 0;

        // Create ImageFileFactory with naming strategy for sidecar management
        var factory = new ImageFileFactory(new XmpSidecarWriter(o.Naming == "append"));

        // Compute state file path and validate it doesn't conflict with any image or its XMP sidecar
        var statePath = Path.GetFullPath(o.State, o.Directory);
        if (files.Concat(files.Select(factory.SidecarPath)).Contains(statePath, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("--state ne doit désigner ni une image ni son XMP.");

        // Create directory for lock file and state store
        Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);

        // Acquire exclusive lock file for distributed access coordination
        await using var runLock = new FileStream(statePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        // Serialize command-line options into a versioned key format
        var keyData = JsonSerializer.Serialize(new { Version = 1, Directory = Path.GetFullPath(o.Directory), o.Model, Url = url.AbsoluteUri,
            o.Instruction, o.ContextBatchChars, o.ContextWindow, o.Naming, o.IncludeExtensions, o.ExcludeExtensions, o.IncludePattern, o.ExcludePattern, o.Recursive });

        // Generate SHA256 hash of serialized options to derive the lock key
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyData)));

        // Initialize state store and load existing run state from the key
        var store = new StateStore(statePath);
        var state = await store.LoadAsync(key, stop.Token);

        // Create HttpClient for Ollama API communication with configured timeout
        using var http = new HttpClient { BaseAddress = url, Timeout = TimeSpan.FromSeconds(o.Timeout) };

        // Initialize CatalogPipeline with factory, Ollama client, and console logger
        var pipeline = new CatalogPipeline(factory, new OllamaClient(http, o.Model, o.ContextWindow), Console.WriteLine);

        // Execute the main catalog processing pipeline
        await pipeline.RunAsync(files, new(o.Readers, o.AiWorkers, o.QueueCapacity, o.ContextBatchChars, o.Instruction), store, state, o.DryRun, stop.Token);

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
