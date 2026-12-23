namespace TheEcho.Local;

public readonly record struct IpcCallResult(bool Ok, string? Error = null)
{
    public static IpcCallResult Success => new(true);

    public static IpcCallResult Failure(string error) => new(false, error);
}

public readonly record struct IpcValueResult<T>(bool Ok, T? Value, string? Error = null)
{
    public static IpcValueResult<T> Success(T value) => new(true, value);

    public static IpcValueResult<T> Failure(string error) => new(false, default, error);
}
