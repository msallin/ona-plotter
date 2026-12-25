using System.Globalization;

namespace OnaPlotter.Utilities;

/// <summary>
/// Reads a position the helm typed or pasted, in the notations of plotters,
/// pilot books and map sites. It never guesses: a text that can be read in two
/// ways is refused, as is one with something in it that is not understood.
/// <code>
/// One coordinate                       A pair
/// 47.6375   47,6375   -3.5   +47.5     47.6375, -3.5        47,6375 -3,5
/// 47 38.25 N   N 47-38.25   47:38:15   47°38.25'N 3°30'W    N 47 38 15 W 3 30 0
/// 47°38,25'N   47°38'15"N   47°38'.25N 3°30'W 47°38'N       47.6375N3.5W
///
/// Refused:  47 61 N (minutes)    4738.25 N (run together)    3°30'O (east or west?)
///           47 38 3 30 (47°38' 3°30', or 47° 38°3'30"?)      47,38 as a pair (47.38, or 47 and 38?)
///           47,5 3.5 (47.5° 3.5°, or 47° 5°3.5'?)            47 38-3.5 (47° 38°3.5', or 47°38' -3.5°?)
/// </code>
/// Without letters the latitude comes first. A coordinate without a sign or a
/// letter is north or east.
/// </summary>
/// <remarks>
/// Three steps: the text is cut into <see cref="Token"/>s; the tokens are
/// matched to the shape of a coordinate (<see cref="TryReadShape"/>), at each
/// place where a pair can be divided; the one that fits is checked for its
/// values (<see cref="TryEvaluate"/>). Readings are counted before the values
/// are checked: in <c>47 61 3 30</c> a mistyped minute must not leave
/// 47° 61°3'30" as the only reading. Only what no degree can be, a number over
/// 180 or of four digits, makes a reading impossible: it says that the comma
/// before it is a decimal one, as in <c>52,5163 13,3777</c>.
/// <para>A mark with two roles counts in each of them. A comma between two
/// numbers is a decimal comma or divides the pair; a space divides the pair or
/// the parts of one half; a dash ties two parts together, or is the minus of
/// the second half.</para>
/// </remarks>
public static class CoordinateParser
{
    /// <summary>The longest text looked at, in characters.</summary>
    public const int MaxLength = 100;

    private const int MaxParts = 3;

    // The comma that divides a pair, when it is none of those that could be decimal.
    private const int None = -1;

    /// <summary>Reads one coordinate. A comma between digits is a decimal
    /// comma.</summary>
    public static bool TryParse(ReadOnlySpan<char> text, CoordinateAxis axis, out double degrees, out CoordinateError error)
    {
        degrees = 0;
        if (!TryCheckLength(ref text, out error)) return false;
        if (HasListOfNumbers(text))
        {
            error = CoordinateError.Ambiguous;
            return false;
        }
        Span<Token> tokens = stackalloc Token[MaxLength];
        return TryTokenize(text, dividingComma: None, tokens, out int count, out error)
            && TryReadShape(tokens[..count], out var shape, out error)
            && TryEvaluate(shape, axis, out degrees, out error);
    }

    /// <summary>Whether a text that was refused as one coordinate may be a
    /// pair: it has something no single one has, rather than a wrong
    /// value.</summary>
    public static bool MayBePair(CoordinateError error) => error is
        CoordinateError.NotUnderstood or CoordinateError.WrongMark
        or CoordinateError.TooManyParts or CoordinateError.FractionNotLast;

    /// <summary>Reads a latitude and a longitude, in either order when they
    /// have their letters.</summary>
    public static bool TryParsePair(ReadOnlySpan<char> text, out double lat, out double lon, out CoordinateError error)
    {
        lat = lon = 0;
        if (!TryCheckLength(ref text, out error)) return false;

        // Every comma that could be decimal is one, or one of them divides the
        // pair: "47,5 3,5", "47.5,3.5". Where several ways fit, all count.
        if (HasListOfNumbers(text))
        {
            error = CoordinateError.Ambiguous;
            return false;
        }
        var readings = new PairReadings();
        readings.Add(text, None);
        for (int i = 0; i < text.Length; i++)
            if (MayBeDecimalComma(text, i)) readings.Add(text, i);

        if (readings.Error is not CoordinateError.None)
        {
            error = readings.Error;
            return false;
        }
        var (first, second) = (readings.First, readings.Second);
        if (first.Letter is 'E' or 'W') (first, second) = (second, first);
        return TryEvaluate(first, CoordinateAxis.Latitude, out lat, out error)
            && TryEvaluate(second, CoordinateAxis.Longitude, out lon, out error);
    }

    /// <summary>The ways found to read a text as a pair.</summary>
    private struct PairReadings
    {
        private int _count;

        // Ways to divide it where nothing but a mark stands: 47°38'|3 of
        // "47°38'3 30". They speak against another one, but not for themselves.
        private int _unseparated;

        // The whole text is one coordinate as well.
        private bool _isAlsoOne;

        // The text could be cut into tokens in some way; if not, why.
        private bool _isTokenized;
        private CoordinateError _tokenError;

        // What was wrong with a half, if that says more than "no pair".
        private CoordinateError _flaw;

        public Shape First { get; private set; }
        public Shape Second { get; private set; }

        /// <summary>Why there is not exactly one.</summary>
        public readonly CoordinateError Error =>
            !_isTokenized ? _tokenError
            : _count + (_isAlsoOne ? 1 : 0) > 1 ? CoordinateError.Ambiguous
            : !_isAlsoOne && _unseparated > 0 ? CoordinateError.Ambiguous
            : _count == 1 ? CoordinateError.None
            : _isAlsoOne || _flaw == CoordinateError.None ? CoordinateError.NoPair
            : _flaw;

        /// <summary>Adds the readings with one comma, or none, taken as what
        /// divides the pair.</summary>
        public void Add(ReadOnlySpan<char> text, int dividingComma)
        {
            Span<Token> buffer = stackalloc Token[MaxLength];
            if (!TryTokenize(text, dividingComma, buffer, out int count, out var error))
            {
                _tokenError = error;
                return;
            }
            _isTokenized = true;
            ReadOnlySpan<Token> tokens = buffer[..count];
            _isAlsoOne |= TryReadShape(tokens, out _, out _);
            int separator = None;
            for (int i = 0; i < count; i++)
            {
                if (tokens[i].Kind != TokenKind.Separator) continue;
                if (separator != None) return;
                separator = i;
            }
            if (separator != None)
            {
                if (Divide(tokens[..separator], tokens[(separator + 1)..], isOnlyWay: true)) _count++;
                return;
            }
            for (int i = 1; i < count; i++)
            {
                var start = tokens[i].Start;
                if (start == HalfStart.No || !Divide(tokens[..i], tokens[i..], isOnlyWay: false)) continue;
                _count += start switch
                {
                    // The dash may as well stand between the halves, so the
                    // second one is not known to be negative.
                    HalfStart.AfterDash => 2,
                    HalfStart.Yes => 1,
                    _ => 0,
                };
                if (start == HalfStart.AfterMark) _unseparated++;
            }
        }

        private bool Divide(ReadOnlySpan<Token> left, ReadOnlySpan<Token> right, bool isOnlyWay)
        {
            if (!TryReadShape(left, out var first, out var flaw) || !TryReadShape(right, out var second, out flaw))
            {
                if (isOnlyWay || flaw is CoordinateError.RunTogether or CoordinateError.OutOfRange) _flaw = flaw;
                return false;
            }
            if (first.Letter == default != (second.Letter == default))
            {
                _flaw = CoordinateError.MissingLetter;
                return false;
            }
            (First, Second) = (first, second);
            return true;
        }
    }

    // --- Text to tokens -------------------------------------------------

    private enum TokenKind : byte { Number, Letter, Sign, Separator }

    /// <summary>Whether the second half of a pair may start with a token.</summary>
    private enum HalfStart : byte
    {
        /// <summary>It is tied to what is before it: the 38 of
        /// <c>47:38</c> and <c>-38</c>.</summary>
        No,

        /// <summary>There is a space, a letter or a separator before it, or it
        /// is a letter or a sign itself.</summary>
        Yes,

        /// <summary>Only a mark is before it, which most likely ties it:
        /// <c>47°38</c>.</summary>
        AfterMark,

        /// <summary>The dash before it ties it, or is its minus:
        /// <c>47-38</c>.</summary>
        AfterDash,
    }

    /// <summary>A piece of the text. Input <c>"N 47°38,25'"</c>: the letter N,
    /// the number 47 with the mark °, the number 38.25 with the mark '.</summary>
    /// <param name="Kind">What it is.</param>
    /// <param name="Symbol">The letter in upper case, or '+' or '-'.</param>
    /// <param name="Value">The number.</param>
    /// <param name="WholeDigits">Its digits before the decimals.</param>
    /// <param name="HasFraction">It has decimals.</param>
    /// <param name="Mark">'°', '\'' or '"' after it, or default.</param>
    /// <param name="Start">Whether the second half of a pair may start with
    /// it.</param>
    private readonly record struct Token(TokenKind Kind, char Symbol, double Value, int WholeDigits, bool HasFraction,
        char Mark, HalfStart Start);

    private static bool TryTokenize(ReadOnlySpan<char> text, int dividingComma, Span<Token> tokens, out int count,
        out CoordinateError error)
    {
        count = 0;
        error = CoordinateError.NotUnderstood;
        var next = HalfStart.Yes;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c))
            {
                next = HalfStart.Yes;
                i++;
            }
            else if (char.IsAsciiDigit(c))
            {
                int start = i;
                while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
                int whole = i - start;
                bool hasFraction = i < text.Length && (IsPoint(text[i]) || (text[i] == ',' && i != dividingComma))
                    && IsDigitAt(text, i + 1);
                var fraction = hasFraction ? ReadFraction(text, ref i) : default;
                tokens[count++] = new Token(TokenKind.Number, default, ToNumber(text.Slice(start, whole), fraction), whole,
                    hasFraction, default, next);
                next = HalfStart.AfterMark;
            }
            else if (MarkOf(text, i, out int markLength) is var mark and not default(char))
            {
                if (count == 0 || tokens[count - 1] is not { Kind: TokenKind.Number, Mark: default(char) } marked)
                {
                    error = CoordinateError.WrongMark;
                    return false;
                }
                i += markLength;
                // Pilot books set the mark before the decimals: 47°38'.25 N, 47°38',25 N.
                if (!marked.HasFraction && i < text.Length && (IsPoint(text[i]) || (text[i] == ',' && i != dividingComma))
                    && IsDigitAt(text, i + 1))
                    marked = marked with { Value = marked.Value + ToNumber("0", ReadFraction(text, ref i)), HasFraction = true };
                tokens[count - 1] = marked with { Mark = mark };
                next = HalfStart.AfterMark;
            }
            else if (char.IsAsciiLetter(c))
            {
                if (i + 1 < text.Length && char.IsLetter(text[i + 1])) return false;
                char letter = char.ToUpperInvariant(c);
                if (letter == 'O') error = CoordinateError.LetterO;
                if (letter is not ('N' or 'S' or 'E' or 'W')) return false;
                tokens[count++] = new Token(TokenKind.Letter, letter, 0, 0, false, default, HalfStart.Yes);
                next = HalfStart.Yes;
                i++;
            }
            else if (c is ',' or ';' or '/')
            {
                // A number has one decimal comma.
                if (i != dividingComma && MayBeDecimalComma(text, i)) return false;
                tokens[count++] = new Token(TokenKind.Separator, default, 0, 0, false, default, HalfStart.No);
                next = HalfStart.Yes;
                i++;
            }
            else if (c is '+' or ':' || IsDash(c))
            {
                // A sign, or between two numbers what ties them: 47-38.25, 47:38:15.
                if (!IsDigitAt(text, i + 1)) return false;
                if (next == HalfStart.Yes)
                {
                    if (c == ':') return false;
                    tokens[count++] = new Token(TokenKind.Sign, c == '+' ? '+' : '-', 0, 0, false, default, HalfStart.Yes);
                    next = HalfStart.No;
                }
                else if (c == '+' || tokens[count - 1].Kind != TokenKind.Number) return false;
                else next = c == ':' ? HalfStart.No : HalfStart.AfterDash;
                i++;
            }
            else return false;
        }
        error = CoordinateError.None;
        return true;
    }

    private static bool IsDigitAt(ReadOnlySpan<char> text, int i) => i < text.Length && char.IsAsciiDigit(text[i]);

    // The decimals after the point at i: ".25" gives "25".
    private static ReadOnlySpan<char> ReadFraction(ReadOnlySpan<char> text, ref int i)
    {
        int start = ++i;
        while (IsDigitAt(text, i)) i++;
        return text[start..i];
    }

    private static double ToNumber(ReadOnlySpan<char> whole, ReadOnlySpan<char> fraction)
    {
        Span<char> number = stackalloc char[whole.Length + 1 + fraction.Length];
        whole.CopyTo(number);
        number[whole.Length] = '.';
        fraction.CopyTo(number[(whole.Length + 1)..]);
        return double.Parse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
    }

    // British pilot books print the middle dot.
    private static bool IsPoint(char c) => c is '.' or '·';

    // Hyphen-minus, hyphen, non-breaking hyphen, en dash, minus sign.
    private static bool IsDash(char c) => c is '-' or '‐' or '‑' or '–' or '−';

    // The mark at i as one of '°', '\'' and '"'; default for none. Two minute
    // marks are a second mark.
    private static char MarkOf(ReadOnlySpan<char> text, int i, out int length)
    {
        length = 1;
        switch (text[i])
        {
            // The degree sign, the masculine ordinal and the ring above.
            case '°' or 'º' or '˚':
                return '°';
            case '"' or '″' or '“' or '”':
                return '"';
            case var c when IsMinuteMark(c):
                if (i + 1 >= text.Length || !IsMinuteMark(text[i + 1])) return '\'';
                length = 2;
                return '"';
            default:
                return default;
        }
    }

    private static bool IsMinuteMark(char c) => c is '\'' or '′' or '‘' or '’' or '´' or '`';

    // A comma with a digit after it and a digit or a mark before it.
    private static bool MayBeDecimalComma(ReadOnlySpan<char> text, int i) =>
        text[i] == ',' && i > 0 && IsDigitAt(text, i + 1)
        && (char.IsAsciiDigit(text[i - 1]) || MarkOf(text, i - 1, out _) != default);

    // Numbers in a row with only commas between them: "47,6375,3,5",
    // "47,38,3,30". What each comma is, is anyone's guess.
    private static bool HasListOfNumbers(ReadOnlySpan<char> text)
    {
        int digits = 0;
        bool isAfterComma = false;
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsAsciiDigit(text[i])) digits++;
            else if (MayBeDecimalComma(text, i))
            {
                if (isAfterComma && digits > 0) return true;
                isAfterComma = true;
                digits = 0;
            }
            else isAfterComma = false;
        }
        return false;
    }

    private static bool TryCheckLength(ref ReadOnlySpan<char> text, out CoordinateError error)
    {
        text = text.Trim();
        error = text.IsEmpty ? CoordinateError.Empty
            : text.Length > MaxLength ? CoordinateError.TooLong
            : CoordinateError.None;
        return error == CoordinateError.None;
    }

    // --- Tokens to a coordinate -----------------------------------------

    /// <summary>One coordinate as written, its values not checked yet.</summary>
    /// <param name="Letter">N, S, E or W, or default.</param>
    /// <param name="Sign">'+' or '-', or default.</param>
    /// <param name="Degrees">The first number.</param>
    /// <param name="Minutes">The second, 0 without one.</param>
    /// <param name="Seconds">The third, 0 without one.</param>
    /// <param name="IsRunTogether">The minutes or seconds have three digits.</param>
    private readonly record struct Shape(char Letter, char Sign, double Degrees, double Minutes, double Seconds,
        bool IsRunTogether);

    // [letter] [sign] number {number} [letter], with one letter at most.
    private static bool TryReadShape(ReadOnlySpan<Token> tokens, out Shape shape, out CoordinateError error)
    {
        shape = default;
        error = CoordinateError.NotUnderstood;
        char letter = default, sign = default;
        if (!tokens.IsEmpty && tokens[0].Kind == TokenKind.Letter)
        {
            letter = tokens[0].Symbol;
            tokens = tokens[1..];
        }
        else if (!tokens.IsEmpty && tokens[^1].Kind == TokenKind.Letter)
        {
            letter = tokens[^1].Symbol;
            tokens = tokens[..^1];
        }
        if (!tokens.IsEmpty && tokens[0].Kind == TokenKind.Sign)
        {
            sign = tokens[0].Symbol;
            tokens = tokens[1..];
        }
        if (tokens.IsEmpty) return false;
        foreach (var token in tokens)
            if (token.Kind != TokenKind.Number) return false;

        if (tokens.Length > MaxParts)
        {
            error = CoordinateError.TooManyParts;
            return false;
        }
        Span<double> parts = stackalloc double[MaxParts];
        parts.Clear();
        bool isRunTogether = false;
        for (int i = 0; i < tokens.Length; i++)
        {
            var part = tokens[i];
            if (part.Mark != default && part.Mark != "°'\""[i]) error = CoordinateError.WrongMark;
            else if (part.HasFraction && i < tokens.Length - 1) error = CoordinateError.FractionNotLast;
            else if (part.WholeDigits > 3) error = CoordinateError.RunTogether;
            else if (i == 0 && part.Value > 180) error = CoordinateError.OutOfRange;
            else
            {
                parts[i] = part.Value;
                isRunTogether |= i > 0 && part.WholeDigits > 2;
                continue;
            }
            return false;
        }
        shape = new Shape(letter, sign, parts[0], parts[1], parts[2], isRunTogether);
        error = CoordinateError.None;
        return true;
    }

    private static bool TryEvaluate(in Shape shape, CoordinateAxis axis, out double degrees, out CoordinateError error)
    {
        bool isLatitude = axis == CoordinateAxis.Latitude;
        double value = shape.Degrees + shape.Minutes / 60 + shape.Seconds / 3600;
        bool isNegative = shape.Sign == '-' || shape.Letter is 'S' or 'W';
        error = shape switch
        {
            { Letter: 'E' or 'W' } when isLatitude => CoordinateError.WrongAxis,
            { Letter: 'N' or 'S' } when !isLatitude => CoordinateError.WrongAxis,
            { Letter: 'N' or 'E', Sign: '-' } or { Letter: 'S' or 'W', Sign: '+' } => CoordinateError.HemisphereConflict,
            { IsRunTogether: true } => CoordinateError.RunTogether,
            { Minutes: >= 60 } => CoordinateError.MinutesOver60,
            { Seconds: >= 60 } => CoordinateError.SecondsOver60,
            _ when value > (isLatitude ? 90 : 180) => CoordinateError.OutOfRange,
            _ => CoordinateError.None,
        };
        // No negative zero for "0 S".
        degrees = error != CoordinateError.None ? 0 : isNegative && value != 0 ? -value : value;
        return error == CoordinateError.None;
    }
}
