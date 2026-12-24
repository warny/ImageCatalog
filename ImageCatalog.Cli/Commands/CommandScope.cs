namespace ImageCatalog.Cli;

/// <summary>Converts Ctrl+C into a cooperative cancellation for the lifetime of one command.</summary>
internal sealed class CommandScope : IDisposable
{
    private readonly CancellationTokenSource source = new();

    /// <summary>Subscribes to the console interruption.</summary>
    public CommandScope() => Console.CancelKeyPress += OnCancel;

    /// <summary>Gets the token observed by the command.</summary>
    public CancellationToken Token => source.Token;

    /// <summary>Indicates whether the user interrupted the command.</summary>
    public bool IsCancelled => source.IsCancellationRequested;

    /// <summary>Recognizes failures limited to one photograph or companion.</summary>
    public static bool IsFileFailure(Exception error) => error is IOException or InvalidDataException
        or UnauthorizedAccessException or System.Xml.XmlException or ImageMagick.MagickException;

    /// <summary>Unsubscribes before releasing the cancellation source.</summary>
    public void Dispose()
    {
        Console.CancelKeyPress -= OnCancel;
        source.Dispose();
    }

    /// <summary>Keeps the process alive until the command reaches a safe boundary.</summary>
    private void OnCancel(object? sender, ConsoleCancelEventArgs args)
    {
        args.Cancel = true;
        source.Cancel();
    }
}
