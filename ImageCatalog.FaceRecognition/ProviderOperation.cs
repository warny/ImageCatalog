namespace ImageCatalog.FaceRecognition;

/// <summary>Describes a technical operation independently of the provider's lifecycle and installation state.</summary>
public enum OperationStatus
{
    Success, NotInitialized, Unavailable, Closed, InvalidInput, NativeError, IncompatibleOutput
}

/// <summary>Returns a detached value on success or a technical diagnosis with no sensitive payload.</summary>
/// <remarks>The successful caller owns the value. Providers must copy results that borrow native memory
/// before returning them. Cancellation throws and unexpected exceptions propagate.</remarks>
public sealed class OperationResult<T> where T : class
{
    private OperationResult(OperationStatus status, T? value) => (Status, Value) = (status, value);

    public OperationStatus Status { get; }
    public T? Value { get; }

    /// <summary>Transfers ownership of the detached result to its publisher.</summary>
    public static OperationResult<T> Success(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new(OperationStatus.Success, value);
    }

    /// <summary>Produces a diagnostic without a result or provider-specific error text.</summary>
    public static OperationResult<T> Failure(OperationStatus status)
    {
        if (status is <= OperationStatus.Success or > OperationStatus.IncompatibleOutput)
            throw new ArgumentOutOfRangeException(nameof(status));
        return new(status, null);
    }
}
