namespace OnaPlotter.Models;

/// <summary>
/// A value that belongs to one vessel or its server and has no age of its own
/// (the draft, the variation, the tide station): it stays until another one
/// comes. A reconnect to the same server keeps it. What tells the vessels
/// apart can come after the new server's first values, so each value knows
/// whether it came on this connection, and only an older one is forgotten.
/// </summary>
/// <typeparam name="T">A type whose default means "not known".</typeparam>
internal sealed class VesselValue<T> : IVesselValue
{
    private T _value = default!;

    public T Value
    {
        get => _value;
        set
        {
            _value = value;
            IsCarriedOver = false;
        }
    }

    /// <inheritdoc/>
    public bool IsCarriedOver { get; private set; }

    /// <inheritdoc/>
    public void CarryOver() => IsCarriedOver = true;

    /// <inheritdoc/>
    public void ForgetCarriedOver()
    {
        if (IsCarriedOver) Value = default!;
    }
}

/// <summary>A <see cref="VesselValue{T}"/> of any type.</summary>
internal interface IVesselValue
{
    /// <summary>It came on an earlier connection.</summary>
    bool IsCarriedOver { get; }

    /// <summary>The connection ended.</summary>
    void CarryOver();

    /// <summary>Another vessel is own boat from here on, or may be: drops a
    /// value from an earlier connection, keeps one from this.</summary>
    void ForgetCarriedOver();
}
