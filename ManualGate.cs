namespace NetworkLens;

internal sealed class ManualGate : IDisposable
{
    private static int occupied;
    private bool released;

    private ManualGate() { }

    public static ManualGate? TryEnter() =>
        Interlocked.CompareExchange(ref occupied, 1, 0) == 0 ? new ManualGate() : null;

    public void Dispose()
    {
        if (released) return;
        released = true;
        Volatile.Write(ref occupied, 0);
    }
}
