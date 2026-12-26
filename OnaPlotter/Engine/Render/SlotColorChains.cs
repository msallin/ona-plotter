namespace OnaPlotter.Engine.Render;

/// <summary>
/// Each scene slot's colour chain as the renderer uploads it
/// (<c>glColorMatrix.js</c>): <see cref="ColorMatrixLayout.MaxStages"/> mat4,
/// column-major, then as many vec4 offsets, a shorter chain padded with
/// identity stages; the count of stages the shader runs (up to the last that
/// is not the identity, 0 for a chain that is off); and a stamp that names the
/// values.
///
/// <para><b>Stamps.</b> A set with the values another slot holds takes that
/// slot's stamp, other values a new one (0 for the identity). The renderer
/// uploads a chain to a program only when the program's stamp differs, so the
/// slots that share one night chain upload it once.</para>
///
/// <para>Allocates nothing after construction.</para>
/// </summary>
internal sealed class SlotColorChains
{
    private const int Stages = ColorMatrixLayout.MaxStages;
    private const int Mat4 = 16;
    private const int Offsets = Stages * Mat4;

    /// <summary>The floats of one slot's uniforms.</summary>
    public const int UniformLength = Stages * (Mat4 + 4);

    /// <summary>The scene's slots.</summary>
    public static readonly int SlotCount = Enum.GetValues<SceneSlot>().Length;

    private readonly float[] _uniforms = new float[SlotCount * UniformLength];
    private readonly float[] _scratch = new float[UniformLength];
    private readonly int[] _stamps = new int[SlotCount];
    private int _lastStamp;

    /// <exception cref="ArgumentException">No such slot, or not one to
    /// <see cref="ColorMatrixLayout.MaxStages"/> whole stages.</exception>
    public static void Validate(SceneSlot slot, ReadOnlySpan<float> chain)
    {
        if ((uint)slot >= (uint)SlotCount) throw new ArgumentException($"no scene slot {(int)slot}", nameof(slot));
        if (!ColorMatrixLayout.IsChainLength(chain.Length))
            throw new ArgumentException($"a slot colour chain is 1 to {Stages} stages of {ColorMatrixLayout.Length} floats, not {chain.Length} floats", nameof(chain));
    }

    /// <summary>Takes <paramref name="slot"/>'s chain
    /// (<see cref="ColorMatrixLayout"/>'s layout) and returns its uniforms,
    /// valid until the slot is set again.</summary>
    /// <exception cref="ArgumentException">See <see cref="Validate"/>.</exception>
    public ReadOnlySpan<float> Set(SceneSlot slot, ReadOnlySpan<float> chain, out int stages, out int stamp)
    {
        Validate(slot, chain);
        int s = (int)slot;

        var identity = ColorMatrixLayout.Identity;
        stages = 0;
        for (int stage = 0; stage < Stages; stage++)
        {
            int at = stage * ColorMatrixLayout.Length;
            var m = at < chain.Length ? chain.Slice(at, ColorMatrixLayout.Length) : identity;
            // Element by element: -0 is 0.
            for (int i = 0; i < m.Length; i++)
            {
                if (m[i] != identity[i]) stages = stage + 1;
            }
            for (int row = 0; row < ColorMatrixLayout.Rows; row++)
            {
                for (int col = 0; col < 4; col++) _scratch[stage * Mat4 + col * 4 + row] = m[row * ColorMatrixLayout.Columns + col];
                _scratch[Offsets + stage * 4 + row] = m[row * ColorMatrixLayout.Columns + 4];
            }
        }

        stamp = 0;
        if (stages > 0)
        {
            for (int other = 0; other < SlotCount && stamp == 0; other++)
            {
                if (_stamps[other] != 0 && Uniforms(other).SequenceEqual(_scratch)) stamp = _stamps[other];
            }
            if (stamp == 0) stamp = ++_lastStamp;
        }
        _scratch.CopyTo(Uniforms(s));
        _stamps[s] = stamp;
        return Uniforms(s);
    }

    private Span<float> Uniforms(int slot) => _uniforms.AsSpan(slot * UniformLength, UniformLength);
}
