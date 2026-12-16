using System.Text.Json;
namespace ImageCatalog.Core;

/// <summary>
/// Stores run state for persisting analysis results between pipeline executions.
/// Handles JSON serialization and thread-safe access to cached photo data.
/// </summary>
public sealed class StateStore : IDisposable
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    private readonly SemaphoreSlim gate = new(1);
    internal int Saves { get; private set; }
    internal double SaveMilliseconds { get; private set; }
    internal long Bytes, MaxBytes;
    internal double SerializationMs, WriteMs, LockMs;

    /// <summary>Times logical JSON writes without copying or retaining the complete document.</summary>
    private sealed class MeteredFile(string name) : FileStream(name, FileMode.CreateNew, FileAccess.Write, FileShare.None)
    {
        internal double Milliseconds;

        /// <inheritdoc />
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            await base.WriteAsync(buffer, cancellationToken);
            Milliseconds += System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
    }

    private readonly string path;
    private readonly Action<string, string, bool> move;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;

    /// <summary>Creates a checkpoint store using the operating system's atomic move.</summary>
    public StateStore(string path) : this(path, File.Move, Task.Delay) { }

    /// <summary>Allows deterministic tests of the replacement and retry delay.</summary>
    internal StateStore(string path, Action<string, string, bool> move, Func<TimeSpan, CancellationToken, Task> delay)
    {
        this.path = path;
        this.move = move;
        this.delay = delay;
    }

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
        long waiting = System.Diagnostics.Stopwatch.GetTimestamp();
        await gate.WaitAsync(ct);
        LockMs += System.Diagnostics.Stopwatch.GetElapsedTime(waiting).TotalMilliseconds;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
            // Serialize and flush the complete document before replacing the previous checkpoint.
            await using (var output = new MeteredFile(temp))
            {
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                await JsonSerializer.SerializeAsync(output, state, WriteOptions, ct);
                SerializationMs += System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds - output.Milliseconds;
                WriteMs += output.Milliseconds;
                Bytes += output.Position;
                MaxBytes = Math.Max(MaxBytes, output.Position);
            }

            await MoveWithRetryAsync(temp, ct);
            Saves++;
            SaveMilliseconds += System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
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

    /// <summary>Retries only the atomic replacement, using the same serialized checkpoint on every attempt.</summary>
    private async Task MoveWithRetryAsync(string temp, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                move(temp, path, true);
                return;
            }
            catch (Exception ex) when (attempt < 4 && ex is (IOException or UnauthorizedAccessException))
            {
                await delay(TimeSpan.FromMilliseconds(100), ct);
            }
        }
    }
}
