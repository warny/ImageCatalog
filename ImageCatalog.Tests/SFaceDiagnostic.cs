using System.Diagnostics;
using System.Text.Json;
using ImageCatalog.FaceRecognition;
using ImageCatalog.FaceRecognition.SFace;
using OrtEnv = Microsoft.ML.OnnxRuntime.OrtEnv;

namespace ImageCatalog.Tests;

/// <summary>Reports the offline provider check without including paths or model data.</summary>
internal static class SFaceDiagnostic
{
    /// <summary>Runs a fresh provider for each report so retries cannot report observations from another attempt.</summary>
    internal static async Task<int> RunAsync(string path, bool warnings = false, TextWriter? output = null,
        ProviderDescriptor? descriptor = null)
    {
        var attempt = new SFaceLoadReport();
        var provider = new SFaceProvider(path, null, warnings, descriptor ?? SFaceProvider.ModelDescriptor, attempt);
        long initialWorkingSet = Environment.WorkingSet;
        long initialManagedBytes = GC.GetTotalMemory(false);
        var timer = Stopwatch.StartNew();
        var status = ProviderStatus.NotInitialized;
        string? runtime = null;
        string? closeError = null;
        string? error = null;
        double initializationMs;
        double closureMs;
        try
        {
            status = await provider.InitializeAsync();
            if (attempt.SessionOpened || status == ProviderStatus.IncompatibleModel)
                runtime = OrtEnv.Instance().GetVersionString();
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name;
        }
        finally
        {
            initializationMs = timer.Elapsed.TotalMilliseconds;
            var closeTimer = Stopwatch.StartNew();
            try { await provider.DisposeAsync(); }
            catch (Exception ex) { closeError = ex.GetType().Name; }
            closureMs = closeTimer.Elapsed.TotalMilliseconds;
        }

        bool? signature = attempt.SignatureErrors is { } reasons ? reasons.Count == 0 : null;
        bool closureFailed = closeError is not null || attempt.RejectedSessionCloseError is not null;
        int exitCode = error is not null || closureFailed ? 1 : status switch
        {
            ProviderStatus.Ready when signature == true => 0,
            ProviderStatus.NotConfigured or ProviderStatus.Missing => 2,
            ProviderStatus.IncompatibleModel or ProviderStatus.IncompatibleSignature => 3,
            _ => 1
        };
        await (output ?? Console.Out).WriteLineAsync(JsonSerializer.Serialize(new
        {
            Provider = provider.Descriptor.Identity,
            Runtime = runtime,
            LogSeverity = warnings ? "Warning" : "Error",
            Status = status.ToString(),
            Integrity = attempt.Verification switch
            {
                ProviderStatus.Ready => "Verified",
                ProviderStatus.WrongSize or ProviderStatus.Truncated or ProviderStatus.Changed or
                    ProviderStatus.WrongHash => "Rejected",
                _ => "Unavailable"
            },
            SessionOpened = attempt.SessionOpened,
            SessionAccepted = status == ProviderStatus.Ready,
            SignatureCompatible = signature,
            ExpectedSignature = ModelMetadata.ExpectedSignature,
            SignatureErrors = attempt.SignatureErrors,
            MetadataStatus = attempt.Metadata is null ? null : "Success",
            Metadata = attempt.Metadata is { } observed ? new { observed.Inputs, observed.Outputs, observed.IsSFaceCompatible } : null,
            OverridableInitializerCount = attempt.Metadata?.OverridableInitializers.Count,
            InitializationMilliseconds = initializationMs,
            ModelVerificationMilliseconds = attempt.Duration("ModelVerification"),
            SessionOptionsMilliseconds = attempt.Duration("SessionOptions"),
            SessionOptionsClosureMilliseconds = attempt.Duration("SessionOptionsClosure"),
            SessionCreationMilliseconds = attempt.Duration("SessionCreation"),
            MetadataInspectionMilliseconds = attempt.Duration("MetadataInspection"),
            SignatureValidationMilliseconds = attempt.Duration("SignatureValidation"),
            RejectedSessionClosureMilliseconds = attempt.Duration("RejectedSessionClosure"),
            ClosureMilliseconds = closureMs,
            TotalMilliseconds = timer.Elapsed.TotalMilliseconds,
            WorkingSetDeltaBytes = Environment.WorkingSet - initialWorkingSet,
            ManagedHeapDeltaBytes = GC.GetTotalMemory(false) - initialManagedBytes,
            Closure = closureFailed ? "Failed" : "Closed",
            CloseError = closeError,
            attempt.RejectedSessionCloseError,
            attempt.FailedPhase,
            Error = error,
            ExitCode = exitCode
        }));
        return exitCode;
    }
}
