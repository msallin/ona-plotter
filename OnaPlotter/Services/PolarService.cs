using Microsoft.JSInterop;

namespace OnaPlotter.Services;

/// <summary>
/// The helm's <see cref="PolarTable"/>, kept as its CSV file in
/// <see cref="IKeyValueStore"/>.
/// </summary>
public sealed class PolarService : IPolarService
{
    private const string StorageKey = SettingKeys.Polar;

    private readonly IKeyValueStore _store;
    private readonly ILogger<PolarService> _logger;

    private PolarTable? _table;
    private Task? _loading;

    public bool HasPolar => _table is not null;
    public double[] TwsValues => _table?.TwsValues ?? [];
    public double[] TwaValues => _table?.TwaValues ?? [];

    public event Action? OnPolarChanged;

    public PolarService(IKeyValueStore store, ILogger<PolarService> logger)
    {
        _store = store;
        _logger = logger;
    }

    // Every caller awaits the one load, so none goes on before the polar is there.
    public Task InitializeAsync() => _loading ??= LoadAsync();

    private async Task LoadAsync()
    {
        try
        {
            var csv = await _store.GetAsync(StorageKey);
            if (!string.IsNullOrEmpty(csv)) _table = PolarTable.Parse(csv);
        }
        catch (JSException)
        {
            // Storage unavailable - start empty. Not an error.
        }
        catch (FormatException ex)
        {
            // Pages await this as they open: a faulty file must not fail them.
            _logger.LogHandledError("OnaPlotter: the stored polar is refused, import it again", ex);
        }
    }

    // The store first: what can't be kept is not taken into use either.
    public async Task ImportAsync(string csv)
    {
        var table = PolarTable.Parse(csv);
        await _store.SetAsync(StorageKey, csv);
        _table = table;
        OnPolarChanged?.Invoke();
    }

    public async Task ClearAsync()
    {
        await _store.RemoveAsync(StorageKey);
        _table = null;
        OnPolarChanged?.Invoke();
    }

    public double? GetTargetSpeed(double twaDeg, double twsKn) => _table?.Speed(twaDeg, twsKn);

    public double? GetPerformance(double sogKn, double twaDeg, double twsKn)
    {
        var target = GetTargetSpeed(twaDeg, twsKn);
        if (target is null || target <= 0) return null;
        return sogKn / target.Value;
    }

    public (double Twa, double Speed)[] GetPolarCurve(double twsKn)
    {
        if (_table is not { } table) return [];
        var angles = table.TwaValues;
        var result = new (double, double)[angles.Length];
        for (int i = 0; i < angles.Length; i++)
            result[i] = (angles[i], table.Speed(angles[i], twsKn));
        return result;
    }

    public OptimalPoint? GetOptimalUpwind(double twsKn) => _table?.OptimalUpwind(twsKn);
    public OptimalPoint? GetOptimalDownwind(double twsKn) => _table?.OptimalDownwind(twsKn);
}
