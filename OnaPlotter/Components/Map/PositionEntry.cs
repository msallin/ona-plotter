using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Map;

/// <summary>
/// The position in a dialog, as the helm types or pastes it: the text of its
/// two fields, what they are read as, and why they are not.
/// <para>A field that still has the text it was given stands for the exact
/// position behind that text, not for the rounded one it shows, so opening a
/// dialog or changing the format never moves anything.</para>
/// <para>A field may hold a whole pair, <c>47.6375, -3.5</c>. It then counts
/// for both and the other field shows its half; <see cref="Settle"/> moves
/// the halves to their fields once the helm is done typing.</para>
/// </summary>
public sealed class PositionEntry
{
    private readonly Field _latitude = new(CoordinateAxis.Latitude);
    private readonly Field _longitude = new(CoordinateAxis.Longitude);

    // Where the pair is and what it was read as; null when no field has one.
    private (Field In, double Lat, double Lon)? _pair;

    /// <param name="at">The position to begin with; null leaves the fields
    /// empty.</param>
    /// <param name="format">How to write it.</param>
    public PositionEntry((double Lat, double Lon)? at, CoordinateFormat format)
    {
        Format = format;
        if (at is { } p) Show(p.Lat, p.Lon);
    }

    /// <summary>How positions are written. What the helm types may be in any
    /// notation.</summary>
    public CoordinateFormat Format { get; private set; }

    /// <summary>Goes up with every change of a text: an answer that was asked
    /// for before it comes too late.</summary>
    public int Version { get; private set; }

    /// <summary>The position; null while a field cannot be read.</summary>
    public (double Lat, double Lon)? Value =>
        _pair is { } pair ? (pair.Lat, pair.Lon)
        : _latitude.Value is { } lat && _longitude.Value is { } lon ? (lat, lon)
        : null;

    /// <summary>Why there is no <see cref="Value"/>, in the helm's words; null
    /// when there is one.</summary>
    public string? Reason =>
        Value is not null ? null
        : CoordinateErrors.Reason(_latitude.Value is null ? _latitude.Error : _longitude.Error,
            _latitude.Value is null ? CoordinateAxis.Latitude : CoordinateAxis.Longitude);

    /// <summary>What the field shows.</summary>
    public string Text(CoordinateAxis axis)
    {
        var field = FieldOf(axis);
        if (_pair is not { } pair || pair.In == field) return field.Text;
        return axis == CoordinateAxis.Latitude
            ? CoordinateText.Lat(pair.Lat, Format)
            : CoordinateText.Lon(pair.Lon, Format);
    }

    /// <summary>The field's text cannot be read.</summary>
    public bool IsInvalid(CoordinateAxis axis) => _pair is null && FieldOf(axis).Value is null;

    /// <summary>The one half that was read from a text that a whole position
    /// could be as well: <c>47 38</c> in the latitude field is 47°38', not 47°
    /// north and 38° east. Null for any other text.</summary>
    public CoordinateAxis? ReadAsHalf { get; private set; }

    /// <summary>The helm typed or pasted: the field's whole text now. A pasted
    /// one must have a single reading, for it may be more than the helm took it
    /// for; a typed one goes by the field it is typed in.</summary>
    public void Enter(CoordinateAxis axis, string? text, bool isPasted = false)
    {
        var field = FieldOf(axis);
        if (_pair is { } other && other.In != field) Settle();
        Version++;
        _pair = null;
        ReadAsHalf = null;
        field.Text = text ?? "";
        bool isRead = field.Read();
        if (field.IsAsShown || (!isRead && !CoordinateParser.MayBePair(field.Error))) return;
        if (CoordinateParser.TryParsePair(field.Text, out double lat, out double lon, out var error)) _pair = (field, lat, lon);
        else if (!isRead)
        {
            if (error != CoordinateError.NoPair) field.Error = error;
        }
        else if (error == CoordinateError.Ambiguous)
        {
            if (isPasted) field.RefuseAmbiguous();
            else ReadAsHalf = axis;
        }
    }

    /// <summary>Takes an exact position, such as a shared one.</summary>
    public void Take(double lat, double lon)
    {
        Version++;
        _pair = null;
        ReadAsHalf = null;
        Show(lat, lon);
    }

    /// <summary>Takes a position from the clipboard. Any text that is not a
    /// whole one is put in one field, the longitude's when its letter says so,
    /// and the other field is emptied: a pasted half must not be saved with the
    /// other half of the old position.</summary>
    /// <returns>False, and nothing changed, for a text with nothing in
    /// it.</returns>
    public bool Paste(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        // As much as shows what it is; the parser refuses the rest anyway.
        if (text.Length > CoordinateParser.MaxLength) text = text[..(CoordinateParser.MaxLength + 1)];
        text = text.Trim();
        CoordinateParser.TryParse(text, CoordinateAxis.Latitude, out _, out var error);
        bool isLongitude = error == CoordinateError.WrongAxis;
        _pair = null;
        (isLongitude ? _latitude : _longitude).Clear();
        Enter(isLongitude ? CoordinateAxis.Longitude : CoordinateAxis.Latitude, text, isPasted: true);
        Settle();
        return true;
    }

    /// <summary>Writes what the fields were read as into them, in the
    /// <see cref="Format"/>, the halves of a pair each into its own: for when
    /// the helm is done typing. The position stays, and so does a text that
    /// cannot be read.</summary>
    public void Settle()
    {
        ReadAsHalf = null;
        if (_pair is { } pair)
        {
            _pair = null;
            Show(pair.Lat, pair.Lon);
            return;
        }
        if (_latitude.Value is { } lat) _latitude.Show(lat, Format);
        if (_longitude.Value is { } lon) _longitude.Show(lon, Format);
    }

    /// <summary>Settles in another format.</summary>
    public void SetFormat(CoordinateFormat format)
    {
        Format = format;
        Settle();
    }

    private void Show(double lat, double lon)
    {
        _latitude.Show(lat, Format);
        _longitude.Show(lon, Format);
    }

    private Field FieldOf(CoordinateAxis axis) => axis == CoordinateAxis.Latitude ? _latitude : _longitude;

    private sealed class Field(CoordinateAxis axis)
    {
        // The text written for an exact value, and that value.
        private string _shown = "";
        private double? _exact;

        // A text with two readings that was refused as a paste. It is not accepted a moment later
        // because the same characters are typed.
        private string? _refusedPaste;

        public string Text { get; set; } = "";
        public double? Value { get; private set; }

        /// <summary>Why there is no <see cref="Value"/>.</summary>
        public CoordinateError Error { get; set; } = CoordinateError.Empty;

        public void Show(double value, CoordinateFormat format)
        {
            Text = _shown = axis == CoordinateAxis.Latitude ? CoordinateText.Lat(value, format) : CoordinateText.Lon(value, format);
            Value = _exact = value;
            Error = CoordinateError.None;
        }

        /// <summary>It has the text it was given.</summary>
        public bool IsAsShown => _exact is not null && Text == _shown;

        public void Clear()
        {
            Text = "";
            Value = null;
            Error = CoordinateError.Empty;
        }

        /// <summary>Refuses its pasted text for having two readings, also when
        /// it is entered again.</summary>
        public void RefuseAmbiguous()
        {
            _refusedPaste = Text.Trim();
            Value = null;
            Error = CoordinateError.Ambiguous;
        }

        /// <summary>Reads <see cref="Text"/>.</summary>
        public bool Read()
        {
            if (IsAsShown)
            {
                Value = _exact;
                Error = CoordinateError.None;
                return true;
            }
            if (_refusedPaste is not null && Text.Trim() == _refusedPaste)
            {
                Value = null;
                Error = CoordinateError.Ambiguous;
                return false;
            }
            bool isRead = CoordinateParser.TryParse(Text, axis, out double degrees, out var error);
            Value = isRead ? degrees : null;
            Error = error;
            return isRead;
        }
    }
}
