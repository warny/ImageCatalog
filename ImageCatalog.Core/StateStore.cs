using System.Text.Json;
namespace ImageCatalog.Core;

/// <summary>
/// Stores run state for persisting analysis results between pipeline executions.
/// Handles JSON serialization and thread-safe access to cached photo data.
/// </summary>
public sealed class StateStore(string path) : IDisposable
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    private readonly SemaphoreSlim gate = new(1);
    /// <inheritdoc />
    public void Dispose() => ((IDisposable)gate).Dispose();

    /// <summary>
    /// Loads the run state from a JSON file.
    /// Validates that the loaded configuration matches the expected key.
    /// </summary>
    /// <param name="key">The expected configuration key for validation</param>
    /// <param name="ct">CancellationToken to cancel the operation</param>
    /// <returns>The loaded RunState object</returns>
    /// <exception cref="InvalidDataException">Thrown when the state file is empty or contains invalid data</exception>
    /// <exception cref="InvalidOperationException">Thrown when the configuration key does not match</exception>
    public async Task<RunState> LoadAsync(string key, CancellationToken ct)
    {
        FileStream input;
        try { input = File.OpenRead(path); }
        catch (FileNotFoundException) { return new() { ConfigurationKey = key }; }
        catch (DirectoryNotFoundException) { return new() { ConfigurationKey = key }; }
        await using var opened = input;
        return await ReadAsync(opened, key, ct);
    }

    /// <summary>Reads and validates the JSON object from the opened checkpoint stream.</summary>
    private async Task<RunState> ReadAsync(Stream input, string key, CancellationToken ct)
    {
        RunState state;
        try
        {
            state = await JsonSerializer.DeserializeAsync<RunState>(input, cancellationToken: ct)
                ?? throw new InvalidDataException($"État de reprise vide : {path}");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"État de reprise JSON illisible : {path}", ex);
        }
        if (string.IsNullOrEmpty(state.ConfigurationKey) || state.Photos is null || state.SummaryBatches is null ||
            !Enum.IsDefined(state.Lifecycle) || state.Photos.Values.Any(photo => photo is null))
            throw new InvalidDataException($"État de reprise invalide : {path}");
        if (state.ConfigurationKey != key)
            throw new StateConfigurationMismatchException();
        return state;
    }
    /// <summary>
    /// Saves the run state to a JSON file using atomic write operation.
    /// Writes to a temporary file first, then atomically moves it into place.
    /// </summary>
    /// <param name="state">The RunState object to persist</param>
    /// <param name="ct">CancellationToken to cancel the operation</param>
    public async Task SaveAsync(RunState state, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
            // Serialize and flush the complete document before replacing the previous checkpoint.
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(output, state, WriteOptions, ct);

            ct.ThrowIfCancellationRequested();
            File.Move(temp, path, true);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning("Impossible de supprimer le checkpoint temporaire {0} : {1}", temp, ex.Message);
            }
            finally { gate.Release(); }
        }
    }
}
