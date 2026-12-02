using System.Text.Json;
namespace ImageCatalog.Core;

/// <summary>
/// Stores run state for persisting analysis results between pipeline executions.
/// Handles JSON serialization and thread-safe access to cached photo data.
/// </summary>
public sealed class StateStore(string path) : IDisposable
{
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
        if (!File.Exists(path)) return new() { ConfigurationKey = key };
        await using var input = File.OpenRead(path);
        var state = await JsonSerializer.DeserializeAsync<RunState>(input, cancellationToken: ct)
            ?? throw new InvalidDataException("État de reprise vide.");
        if (state.ConfigurationKey != key)
            throw new InvalidOperationException("Configuration différente : choisir un nouveau --state ou supprimer l'ancien état.");
        return state;
    }
    /// <summary>
    /// Saves the run state to a JSON file using atomic write operation.
    /// Writes to a temporary file first, then atomically moves it into place.
    /// </summary>
    /// <param name="state">The RunState object to persist</param>
    /// <param name="ct">CancellationToken to cancel the operation</param>
    /// <exception cref="Exception">Thrown when saving fails after multiple retry attempts</exception>
    public async Task SaveAsync(RunState state, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
            await using (var output = File.Create(temp))
                await JsonSerializer.SerializeAsync(output, state, new JsonSerializerOptions { WriteIndented = true }, ct);

            int tries = 3;
            while (tries > 0)
            {
                try
                {
                    File.Move(temp, path, true);
                    break;
                }
                catch (Exception ex)
                {
                    Console.Write($"Move {temp} ==> {path} KO");
                    Console.WriteLine($"[{ex.GetType().Name}] {ex.Source} :  {ex.Message}");
                    Console.WriteLine(ex.StackTrace);
                    tries--;
                    if (tries == 0) throw;
                }
            }
        }
        finally { if (File.Exists(temp)) File.Delete(temp); gate.Release(); }
    }
}
