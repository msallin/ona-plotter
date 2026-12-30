using System.Globalization;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services;

/// <summary>
/// A boat's target speed through the water by true wind angle (TWA, degrees)
/// and true wind speed (TWS, knots), read from a CSV file that is taken whole
/// or not at all. Both axes rise; between the figures the speed is interpolated
/// bilinearly, beyond them that of the edge is held.
/// </summary>
public sealed class PolarTable
{
    // No boat points higher than this, or sails deeper for speed made good.
    private const double MinUpwindTwa = 20;
    private const double MaxDownwindTwa = 170;

    private readonly double[,] _speeds;   // [angle, wind speed]

    private PolarTable(double[] tws, double[] twa, double[,] speeds)
    {
        TwsValues = tws;
        TwaValues = twa;
        _speeds = speeds;
    }

    public double[] TwsValues { get; }
    public double[] TwaValues { get; }

    /// <summary>
    /// The first row names the wind speeds, every further one an angle and the
    /// speeds at it:
    /// <code>
    /// TWA;6;8
    /// 45;4.0;5.0
    /// </code>
    /// The header's separator (tab, else semicolon, else comma) holds for the
    /// whole file, so that a decimal comma is never read as two cells. Rows and
    /// columns may come in any order. Empty lines, and empty cells at the end of
    /// a line, are what spreadsheets add.
    /// </summary>
    /// <exception cref="FormatException">The file is faulty; the message names
    /// the line and column.</exception>
    public static PolarTable Parse(string csv)
    {
        char separator = ',';
        string[]? header = null;
        double[] tws = [];
        var rows = new List<(double Twa, double[] Speeds)>();
        var angles = new HashSet<double>();

        string[] lines = csv.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string text = lines[i].TrimEnd('\r');
            if (text.AsSpan().Trim(" \t;,").IsEmpty) continue;
            int line = i + 1;

            if (header is null)
            {
                separator = text.Contains('\t') ? '\t' : text.Contains(';') ? ';' : ',';
                header = Cells(text, separator);
                tws = WindSpeeds(header, line);
                continue;
            }

            string[] cells = Cells(text, separator);
            if (cells.Length != header.Length)
            {
                string hint = separator == ',' && cells.Length > header.Length ? " Decimals need '.', not ','." : "";
                throw new FormatException($"Line {line}: {cells.Length} cells where the header has {header.Length}.{hint}");
            }

            double twa = Number(cells[0], line, 1);
            if (twa > 180) throw new FormatException($"Line {line}: angle {cells[0]} is outside 0 to 180 degrees.");
            if (!angles.Add(twa)) throw new FormatException($"Line {line}: angle {cells[0]} is there twice.");

            var speeds = new double[tws.Length];
            for (int c = 0; c < speeds.Length; c++) speeds[c] = Number(cells[c + 1], line, c + 2);
            rows.Add((twa, speeds));
        }

        if (header is null) throw new FormatException("The file has no header row.");
        if (rows.Count == 0) throw new FormatException("The file has no data row.");
        return Sorted(tws, rows);
    }

    private static string[] Cells(string line, char separator)
    {
        string[] cells = line.Split(separator, StringSplitOptions.TrimEntries);
        int count = cells.Length;
        while (count > 0 && cells[count - 1].Length == 0) count--;
        return cells[..count];
    }

    // The header's first cell only labels the angle column.
    private static double[] WindSpeeds(string[] header, int line)
    {
        if (header.Length < 2)
            throw new FormatException($"Line {line}: the header needs a wind speed beside the angle column.");

        var tws = new double[header.Length - 1];
        var seen = new HashSet<double>();
        for (int i = 0; i < tws.Length; i++)
        {
            tws[i] = Number(header[i + 1], line, i + 2);
            if (!seen.Add(tws[i]))
                throw new FormatException($"Line {line}, column {i + 2}: wind speed {header[i + 1]} is there twice.");
        }
        return tws;
    }

    private static double Number(string cell, int line, int column)
    {
        if (double.TryParse(cell, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            && double.IsFinite(value) && value >= 0)
        {
            return value;
        }
        string fault = cell.Length == 0 ? "the cell is empty" : $"'{cell}' is not a number of 0 or more";
        string hint = cell.Contains(',') ? " Decimals need '.', not ','." : "";
        throw new FormatException($"Line {line}, column {column}: {fault}.{hint}");
    }

    private static PolarTable Sorted(double[] tws, List<(double Twa, double[] Speeds)> rows)
    {
        rows.Sort((a, b) => a.Twa.CompareTo(b.Twa));
        var columns = new int[tws.Length];
        for (int c = 0; c < columns.Length; c++) columns[c] = c;
        Array.Sort(tws, columns);

        var twa = new double[rows.Count];
        var speeds = new double[twa.Length, tws.Length];
        for (int r = 0; r < twa.Length; r++)
        {
            twa[r] = rows[r].Twa;
            for (int c = 0; c < tws.Length; c++) speeds[r, c] = rows[r].Speeds[columns[c]];
        }
        return new PolarTable(tws, twa, speeds);
    }

    /// <summary>Target speed in knots; either tack's angle.</summary>
    public double Speed(double twaDeg, double twsKn)
    {
        double absTwa = Math.Abs(twaDeg);
        if (absTwa > 180) absTwa = 360 - absTwa;

        var (twaLo, twaHi, twaFrac) = Bracket(TwaValues, absTwa);
        var (twsLo, twsHi, twsFrac) = Bracket(TwsValues, twsKn);

        double s00 = _speeds[twaLo, twsLo];
        double s01 = _speeds[twaLo, twsHi];
        double s10 = _speeds[twaHi, twsLo];
        double s11 = _speeds[twaHi, twsHi];

        double top = s00 + (s01 - s00) * twsFrac;
        double bot = s10 + (s11 - s10) * twsFrac;
        return top + (bot - top) * twaFrac;
    }

    /// <inheritdoc cref="IPolarService.GetOptimalUpwind"/>
    public OptimalPoint? OptimalUpwind(double twsKn) =>
        Optimal(twsKn, Math.Max(MinUpwindTwa, TwaValues[0]), Math.Min(90, TwaValues[^1]));

    /// <inheritdoc cref="IPolarService.GetOptimalDownwind"/>
    public OptimalPoint? OptimalDownwind(double twsKn) =>
        Optimal(twsKn, Math.Max(90, TwaValues[0]), Math.Min(MaxDownwindTwa, TwaValues[^1]));

    /// <summary>
    /// The angle from <paramref name="from"/> to <paramref name="to"/> with the
    /// best speed made good, BSP * |cos(TWA)|, trying both ends and every whole
    /// degree between: the peak rarely sits on a row. The ends come from the
    /// table's own rows, as the speed held beyond them would win at the limit
    /// of any wider search. Null when the table covers no such range, or has no
    /// speed in it.
    /// </summary>
    private OptimalPoint? Optimal(double twsKn, double from, double to)
    {
        if (from >= to) return null;
        OptimalPoint? best = null;
        for (double t = from; ; t = Math.Min(to, Math.Floor(t) + 1))
        {
            double bsp = Speed(t, twsKn);
            double vmg = bsp * Math.Abs(Math.Cos(t * GeoMath.DegToRad));
            if (bsp > 0 && (best is null || vmg > best.Value.VmgKn)) best = new OptimalPoint(t, bsp, vmg);
            if (t >= to) return best;
        }
    }

    // Finds bracketing indices + interpolation fraction. Clamps to edges if out-of-range.
    private static (int lo, int hi, double frac) Bracket(double[] axis, double v)
    {
        if (v <= axis[0]) return (0, 0, 0);
        for (int i = 1; i < axis.Length; i++)
        {
            if (v < axis[i]) return (i - 1, i, (v - axis[i - 1]) / (axis[i] - axis[i - 1]));
        }
        return (axis.Length - 1, axis.Length - 1, 0);
    }
}
