namespace OnaPlotter.Utilities;

/// <summary>Which half of a position.</summary>
public enum CoordinateAxis { Latitude, Longitude }

/// <summary>Why <see cref="CoordinateParser"/> refused a text.</summary>
/// <remarks>A new one needs its text in <see cref="CoordinateErrors.Reason"/>.</remarks>
public enum CoordinateError
{
    None,
    Empty,
    TooLong,

    /// <summary>Something that no coordinate has, or in the wrong place.</summary>
    NotUnderstood,

    /// <summary>The mark after a number is not the one of its place:
    /// <c>47'38</c>.</summary>
    WrongMark,
    TooManyParts,
    FractionNotLast,

    /// <summary>More digits than degrees, minutes or seconds have:
    /// <c>4738.25</c>.</summary>
    RunTogether,
    MinutesOver60,
    SecondsOver60,
    OutOfRange,

    /// <summary>A sign against the letter: <c>-47 N</c>, <c>+3 W</c>.</summary>
    HemisphereConflict,

    /// <summary>The letter of the other axis, or two of the same.</summary>
    WrongAxis,

    /// <summary>Only one half of a pair has a letter: the other may have lost
    /// its own.</summary>
    MissingLetter,

    /// <summary>The letter O: east in German and Dutch, west in French,
    /// Spanish, Italian and Portuguese.</summary>
    LetterO,

    /// <summary>More than one way to read it.</summary>
    Ambiguous,

    /// <summary>It is not a latitude and a longitude.</summary>
    NoPair,
}

/// <summary>The reasons in the helm's words.</summary>
public static class CoordinateErrors
{
    /// <summary>One sentence for under the field.</summary>
    /// <param name="error">What was wrong.</param>
    /// <param name="axis">The field it was wrong in.</param>
    public static string Reason(CoordinateError error, CoordinateAxis axis) => error switch
    {
        CoordinateError.None => "",
        CoordinateError.Empty => axis == CoordinateAxis.Latitude ? "Latitude is missing" : "Longitude is missing",
        CoordinateError.TooLong => "Too long for a position",
        CoordinateError.NotUnderstood => axis == CoordinateAxis.Latitude
            ? "Not understood. Write it like 47 38.25 N"
            : "Not understood. Write it like 3 30.5 W",
        CoordinateError.WrongMark => "Use ° for degrees, ' for minutes and \" for seconds, in that order",
        CoordinateError.TooManyParts => "Only degrees, minutes and seconds go here",
        CoordinateError.FractionNotLast => "Only the last number may have decimals",
        CoordinateError.RunTogether => "Put a space between degrees, minutes and seconds",
        CoordinateError.MinutesOver60 => "Minutes must be below 60",
        CoordinateError.SecondsOver60 => "Seconds must be below 60",
        CoordinateError.OutOfRange => "Latitude goes up to 90°, longitude up to 180°",
        CoordinateError.HemisphereConflict => "The sign and the letter contradict each other",
        CoordinateError.WrongAxis => "Use N or S for latitude, E or W for longitude",
        CoordinateError.MissingLetter => "Give both N or S and E or W, or neither",
        CoordinateError.LetterO =>
            "Give E or W: O means east in some languages, west in others",
        CoordinateError.Ambiguous => "Can be read in more than one way. Add N or S and E or W",
        CoordinateError.NoPair => "This is not a latitude and a longitude",
        _ => throw new ArgumentOutOfRangeException(nameof(error), error, null),
    };
}
