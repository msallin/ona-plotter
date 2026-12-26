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
    /// <summary>The layers' key and value tables have more than
    /// <see cref="DecodeLimits.MaxTableEntries"/> together.</summary>
    TooManyTableEntries,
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
    /// <summary>What is drawn of the tile takes more than
    /// <see cref="DecodeLimits.MaxRecordBytes"/>.</summary>
    TooManyRecords,
}

/// <summary>What a vector tile may hold before it is refused: several times
/// what the heaviest real tiles have, and little enough that a hostile one
/// cannot stall the page or take its memory.</summary>
public static class DecodeLimits
{
    public const int MaxBytes = 8 * 1024 * 1024;
    /// <summary>A nautical chart has a layer for every class of object, some
    /// hundred.</summary>
    public const int MaxLayers = 256;
    /// <summary>Per tile.</summary>
    public const int MaxFeatures = 500_000;
    /// <summary>Keys and values per tile, over all layers: the index keeps
    /// room for as many as it ever had.</summary>
    public const int MaxTableEntries = 262_144;
    /// <summary>Per tile, over the features decoded.</summary>
    public const int MaxPoints = 1_000_000;
    public const int MaxFeaturePoints = 250_000;
    /// <summary>Per polygon, cut at the tile's edge and thinned; one of more
    /// is left out and the tile goes on.</summary>
    public const int MaxPolygonPoints = 50_000;
    /// <summary>The same for a feature of a version 1 layer: without ring
    /// roles all its polygons are filled as one, and real features have up to
    /// 48 000 points.</summary>
    public const int MaxUnsortedPolygonPoints = 100_000;
    /// <summary>Per tile, of what is drawn of it.</summary>
    public const int MaxRecordBytes = 16 * 1024 * 1024;
    public const int MinExtent = 256;
    public const int MaxExtent = 65536;
    public const int MaxVarintBytes = 10;
}
