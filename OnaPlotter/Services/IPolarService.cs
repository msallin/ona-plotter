namespace OnaPlotter.Services;

/// <summary>Boat polar performance table with target-speed lookup.</summary>
public interface IPolarService
{
    bool HasPolar { get; }
    double[] TwsValues { get; }
    double[] TwaValues { get; }

    event Action? OnPolarChanged;

    Task InitializeAsync();

    /// <summary>Stores the file and takes it into use. A faulty one throws a
    /// <see cref="FormatException"/> that says where (<see cref="PolarTable.Parse"/>);
    /// then, as when storing fails, the former polar stays.</summary>
    Task ImportAsync(string csv);
    Task ClearAsync();

    double? GetTargetSpeed(double twaDeg, double twsKn);
    double? GetPerformance(double sogKn, double twaDeg, double twsKn);
    (double Twa, double Speed)[] GetPolarCurve(double twsKn);

    /// <summary>
    /// The TWA of the best speed made good to windward, BSP * cos(TWA), at the
    /// given TWS. Only angles the table covers, between 20 and 90 degrees.
    /// Null if no polar is loaded, or the table has no speed in that range.
    /// </summary>
    OptimalPoint? GetOptimalUpwind(double twsKn);

    /// <summary>
    /// The TWA of the best speed made good to leeward, BSP * |cos(TWA)|, at the
    /// given TWS. Only angles the table covers, between 90 and 170 degrees.
    /// Null if no polar is loaded, or the table has no speed in that range.
    /// </summary>
    OptimalPoint? GetOptimalDownwind(double twsKn);
}

/// <summary>A single "best point" from the polar: absolute TWA,
/// boat speed through water, and the VMG magnitude at that point.</summary>
public readonly record struct OptimalPoint(double TwaDeg, double BspKn, double VmgKn);
