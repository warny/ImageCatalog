using System.Diagnostics;
using System.Text.Json;
using ImageCatalog.FaceRecognition;
using ImageCatalog.FaceRecognition.SFace;
using OrtEnv = Microsoft.ML.OnnxRuntime.OrtEnv;

namespace ImageCatalog.Tests;

/// <summary>Reports the offline provider check without including paths or model data.</summary>
internal static class SFaceDiagnostic
{
    /// <summary>Verifies, opens, inspects and closes the configured provider before reporting the outcome.</summary>
    internal static async Task<int> RunAsync(string path)
    {
        var provider = new SFaceProvider(path);
        long initialWorkingSet = Environment.WorkingSet;
        long initialManagedBytes = GC.GetTotalMemory(false);
        var timer = Stopwatch.StartNew();
        var status = ProviderStatus.NotInitialized;
        OperationResult<ModelMetadata>? metadata = null;
        string? runtime = null;
        string closure = "Closed";
        string? error = null;
        double initializationMs;
        try
        {
            status = await provider.InitializeAsync();
            if (status is ProviderStatus.Ready or ProviderStatus.IncompatibleModel or ProviderStatus.IncompatibleSignature)
                runtime = OrtEnv.Instance().GetVersionString();
            if (status == ProviderStatus.Ready)
                metadata = await provider.ReadMetadataAsync();
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name;
        }
        finally
        {
            initializationMs = timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            try { await provider.DisposeAsync(); }
            catch (Exception ex) { closure = ex.GetType().Name; }
        }

        bool? signature = status == ProviderStatus.IncompatibleSignature ? false : metadata?.Value?.IsSFaceCompatible;
        int exitCode = error is not null || closure != "Closed" ? 1 : status switch
        {
            ProviderStatus.Ready when signature == true => 0,
            ProviderStatus.NotConfigured or ProviderStatus.Missing => 2,
            ProviderStatus.IncompatibleModel or ProviderStatus.IncompatibleSignature => 3,
            _ => 1
        };
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Provider = provider.Descriptor.Identity,
            Runtime = runtime,
            Status = status.ToString(),
            Integrity = status switch
            {
                ProviderStatus.Ready or ProviderStatus.IncompatibleModel or ProviderStatus.IncompatibleSignature or
                    ProviderStatus.NativeUnavailable => "Verified",
                ProviderStatus.WrongSize or ProviderStatus.Truncated or ProviderStatus.Changed or
                    ProviderStatus.WrongHash => "Rejected",
                _ => "Unavailable"
            },
            SignatureCompatible = signature,
            MetadataStatus = metadata?.Status.ToString(),
            Metadata = metadata?.Value,
            InitializationMilliseconds = initializationMs,
            ClosureMilliseconds = timer.Elapsed.TotalMilliseconds,
            WorkingSetDeltaBytes = Environment.WorkingSet - initialWorkingSet,
            ManagedHeapDeltaBytes = GC.GetTotalMemory(false) - initialManagedBytes,
            Closure = closure,
            Error = error,
            ExitCode = exitCode
        }));
        return exitCode;
    }
}
