namespace VideoRepairer.Core;

/// <summary>Reports synchronously on the calling thread, so updates arrive in order (unlike <see cref="Progress{T}"/>).</summary>
public sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}
