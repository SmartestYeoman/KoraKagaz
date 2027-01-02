namespace KoraKagaz;

/// <summary>
/// Work on a file can succeed and still leave something of it out: a document with a damaged structure loses its bookmarks, a chart cannot be drawn.
/// The result is given all the same, and what is missing is said here, in words for the user. A log line alone is not telling.
/// </summary>
internal static class LeftOut
{
    private static readonly AsyncLocal<Listener?> s_listener = new();

    /// <summary>Gets what nobody listens for. The app shows it as a note.</summary>
    internal static Action<string>? Told { get; set; }

    internal static void Say(string what)
    {
        AppLogger.Warn("LeftOut", what);
        if (s_listener.Value is { } listener) listener.Add(what); else Told?.Invoke(what);
    }

    /// <summary>Collects what this work, and the work it starts, leaves out, so that it can be said with the file it belongs to.</summary>
    internal static Listener Listen() => s_listener.Value = new Listener(s_listener.Value);

    internal sealed class Listener(Listener? outer) : IDisposable
    {
        private readonly List<string> _said = [];
        internal void Add(string what) { lock (_said) if (!_said.Contains(what)) _said.Add(what); }
        internal string[] Said { get { lock (_said) return [.. _said]; } }
        public void Dispose() => s_listener.Value = outer;
    }
}
