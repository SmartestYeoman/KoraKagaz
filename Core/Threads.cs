using System.Runtime.CompilerServices;

namespace KoraKagaz;

internal static class Threads
{
    /// <summary>First line of every longer tool: from here on it does not run on the thread of the window, whoever calls it. Without it a tool that never waits freezes the app until it is done.</summary>
    internal static ConfiguredTaskAwaitable OffTheWindow() => Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
}
