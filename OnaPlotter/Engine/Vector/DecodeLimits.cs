namespace OnaPlotter.Engine.Vector;

/// <summary>Why a vector tile did not decode. A failure is a value, so a
/// server sending damaged tiles costs no exception per tile.</summary>
public enum DecodeFailure : byte
{
    None,
    /// <summary>More than <see cref="DecodeLimits.MaxBytes"/>.</summary>
    TooLarge,
    /// <summary>A value runs past its message, or a varint past
    /// <see cref="DecodeLimits.MaxVarintBytes"/>.</summary>
    Truncated,
    /// <summary>Wire type 4, 6 or 7, or a known field sent with a type it
    /// does not have.</summary>
    BadWireType,
    /// <summary>A protobuf group (wire type 3): the format has none, and
    /// they nest without bound.</summary>
    TooDeep,
    TooManyLayers,
    TooManyFeatures,
    /// <summary>The tile's features have more than
    /// <see cref="DecodeLimits.MaxPoints"/> together.</summary>
    TooManyPoints,
    /// <summary>One feature has more than
    /// <see cref="DecodeLimits.MaxFeaturePoints"/>.</summary>
    FeatureTooLarge,
    /// <summary>A layer's extent is outside
    /// <see cref="DecodeLimits.MinExtent"/>..<see cref="DecodeLimits.MaxExtent"/>.</summary>
    BadExtent,
    /// <summary>A layer's version is neither 1 nor 2.</summary>
    BadVersion,
    /// <summary>A feature's tags are odd in number or point past the
    /// layer's tables.</summary>
    BadTags,
    /// <summary>A feature's drawing commands are not those of its
    /// type.</summary>
    BadGeometry,
}

/// <summary>What a vector tile may hold before it is refused: far more than
/// any real tile, and little enough that a hostile one cannot stall the page
/// or take its memory.</summary>
public static class DecodeLimits
{
    public const int MaxBytes = 8 * 1024 * 1024;
    public const int MaxLayers = 64;
    /// <summary>Per tile.</summary>
    public const int MaxFeatures = 500_000;
    /// <summary>Per tile, over the features decoded.</summary>
    public const int MaxPoints = 4_000_000;
    public const int MaxFeaturePoints = 1_000_000;
    public const int MinExtent = 256;
    public const int MaxExtent = 65536;
    public const int MaxVarintBytes = 10;
}
