namespace OnaPlotter.Engine.Interop;

/// <summary>
/// One thing a chart has on the page (a listener, a watch, a chip) through a
/// module that may still be loading: attached once the module is there, unless
/// it was disposed by then, and detached once.
/// </summary>
/// <param name="attach">Puts it on the page and answers its id in the module;
/// 0 when the page has no place for it.</param>
/// <param name="detach">Takes the one with this id off the page.</param>
internal sealed class PageAttachment(Func<int> attach, Action<int> detach) : IDisposable
{
    private bool _disposed;

    /// <summary>Its id in the module; 0 while it is not on the page, when
    /// there is nothing to call.</summary>
    public int Id { get; private set; }

    /// <summary>For when the module is loaded. True when it is on the page
    /// now.</summary>
    public bool Attach()
    {
        if (!_disposed) Id = attach();
        return Id != 0;
    }

    public void Dispose()
    {
        _disposed = true;
        int id = Id;
        Id = 0;
        if (id != 0) detach(id);
    }
}
