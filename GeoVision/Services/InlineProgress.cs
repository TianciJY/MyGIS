namespace GeoVision.Services;

// Adapters should not post an extra dispatcher callback after a task has ended.
internal sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
