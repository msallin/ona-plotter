using System.Reflection;
using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>
/// Reflection-driven pins for the parts of <see cref="AppSettingsService"/>
/// that are easy to break while changing how settings are declared: which
/// setters raise <c>OnSettingsChanged</c>, that the pre-load and post-load
/// defaults agree, and that every persisted key is read at startup.
/// </summary>
public class AppSettingsContractTests
{
    // Setters that persist without raising OnSettingsChanged. Each is
    // deliberate: the Map page owns the live value and applies it itself
    // (follow / layers toggles, server-track options), the value feeds no
    // other subscriber (enabled chart / route ids, stored credentials,
    // map view, the chart-engine boot counter, the vector base map's tile
    // address), or the call is a one-shot
    // flag (charts seeded).
    private static readonly string[] QuietSetters =
    [
        "MarkChartsSeededAsync",
        "MarkManualNightToggleAsync",
        "ClearManualNightOverrideAsync",
        "SetFollowBoatAsync",
        "SetLaylinesVisibleAsync",
        "SetShipLinesVisibleAsync",
        "SetServerTrackVisibleAsync",
        "SetServerTrackDurationAsync",
        "SetServerTrackResolutionAsync",
        "SetServerTrackWithinBoundsAsync",
        "SetEnabledChartsAsync",
        "SetEnabledRoutesAsync",
        "SetStoredUsernameAsync",
        "ClearStoredPasswordAsync",
        "SetVectorBaseTileUrlAsync",
    ];

    private static IEnumerable<MethodInfo> AllSetters() =>
        typeof(AppSettingsService).GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => (m.Name.StartsWith("Set") || m.Name.StartsWith("Mark") || m.Name.StartsWith("Clear"))
                && m.Name.EndsWith("Async"))
            .Where(m => (m.GetParameters().Length <= 1 || IsEnumSwitch(m.GetParameters()))
                && typeof(Task).IsAssignableFrom(m.ReturnType));

    // A switch of one member of an enum, as a layer's type.
    private static bool IsEnumSwitch(ParameterInfo[] parameters) =>
        parameters is [var first, var second] && first.ParameterType.IsEnum && second.ParameterType == typeof(bool);

    // The arguments of each call the golden file pins.
    private static IEnumerable<object[]> Calls(MethodInfo m) => m.GetParameters() switch
    {
        [] => [[]],
        [var only] => Samples(only.ParameterType).Select(sample => new[] { sample }),
        var two => from category in Enum.GetValues(two[0].ParameterType).Cast<object>()
             from enabled in new[] { true, false }
             select new object[] { category, enabled },
    };

    private static object Sample(Type t) =>
        t == typeof(bool) ? true
        : t == typeof(double) ? 12.5
        : t == typeof(int) ? 3
        : t == typeof(MarinePoiCategory) ? MarinePoiCategory.Fuel
        : t == typeof(CrowsNestType) ? CrowsNestType.Marina
        : t == typeof(string) ? "x"
        : t == typeof(IEnumerable<string>) ? new[] { "a" }
        : t == typeof(OnaPlotter.Utilities.CpaSailingArea) ? OnaPlotter.Utilities.CpaSailingArea.Harbour
        : t == typeof(OnaPlotter.Utilities.CoordinateFormat) ? OnaPlotter.Utilities.CoordinateFormat.Dms
        : t == typeof(OnaPlotter.Utilities.WindReference) ? OnaPlotter.Utilities.WindReference.True
        : t == typeof(OnaPlotter.Utilities.UnitChoice) ? OnaPlotter.Utilities.UnitChoice.Metric
        : t == typeof(OnaPlotter.Utilities.ChartThemeChoice) ? OnaPlotter.Utilities.ChartThemeChoice.Dark
        : t == typeof(OnaPlotter.Utilities.Colregs.VesselType) ? OnaPlotter.Utilities.Colregs.VesselType.Power
        : throw new NotSupportedException(t.Name);

    [Test]
    public async Task EverySetter_RaisesOnSettingsChanged_ExceptTheQuietOnes()
    {
        var mismatches = new List<string>();
        foreach (var m in AllSetters())
        {
            var svc = SettingsServiceFactory.Create(new RecordingKv());
            await svc.InitializeAsync();
            int fired = 0;
            svc.OnSettingsChanged += () => fired++;
            object[] args = [.. m.GetParameters().Select(p => Sample(p.ParameterType))];

            await (Task)m.Invoke(svc, args)!;

            bool quiet = QuietSetters.Contains(m.Name);
            if (quiet && fired != 0) mismatches.Add($"{m.Name} should be quiet");
            if (!quiet && fired == 0) mismatches.Add($"{m.Name} should notify");
        }

        await Assert.That(mismatches).IsEmpty();
    }

    [Test]
    public async Task EveryQuietSetterName_IsARealSetter()
    {
        var names = AllSetters().Select(m => m.Name).ToHashSet();
        await Assert.That(QuietSetters.Where(n => !names.Contains(n)).ToArray()).IsEmpty();
    }

    [Test]
    public async Task Defaults_BeforeAndAfterInitialize_Agree()
    {
        var svc = SettingsServiceFactory.Create(new RecordingKv());
        var props = typeof(AppSettingsService).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetIndexParameters().Length == 0
                && (p.PropertyType.IsValueType || p.PropertyType == typeof(string)))
            .ToArray();
        var before = props.ToDictionary(p => p.Name, p => p.GetValue(svc));

        await svc.InitializeAsync();

        var drift = props.Where(p => !Equals(before[p.Name], p.GetValue(svc)))
            .Select(p => $"{p.Name}: {before[p.Name]} -> {p.GetValue(svc)}").ToArray();
        await Assert.That(drift).IsEmpty();
    }

    [Test]
    public async Task Initialize_ReadsEveryPersistedKey()
    {
        var kv = new RecordingKv();
        var svc = SettingsServiceFactory.Create(kv);

        await svc.InitializeAsync();

        var keys = typeof(SettingKeys).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Where(f => !f.Name.StartsWith("Legacy"))
            .Select(f => (f.Name, Key: (string)f.GetRawConstantValue()!))
            .Where(k => !NotOwnedBySettings.Contains(k.Name))
            .ToArray();
        var unread = keys.Where(k => !kv.Reads.Contains(k.Key)).Select(k => k.Name).ToArray();
        await Assert.That(string.Join(", ", unread)).IsEqualTo("");
    }

    [Test]
    public async Task Initialize_ReadsTheSettingsTogether()
    {
        // Each single read is a JS call of its own, over a hundred of them
        // before the app's first page.
        var kv = new ReadTogetherKv
        {
            Data =
            {
                [SettingKeys.Theme] = "dark",
                [SettingKeys.CpaSailingArea] = "offshore",
                [SettingKeys.AisRemoveMinutes] = "45",
                [SettingKeys.EnabledChartIds] = "a\nb",
            },
        };
        var svc = SettingsServiceFactory.Create(kv);

        await svc.InitializeAsync();

        await Assert.That(svc.Theme).IsEqualTo("dark");
        await Assert.That(svc.CpaSailingArea).IsEqualTo(OnaPlotter.Utilities.CpaSailingArea.Offshore);
        await Assert.That(svc.AisRemoveMinutes).IsEqualTo(45.0);
        await Assert.That(svc.EnabledChartIds).IsEquivalentTo(new[] { "a", "b" });
        await Assert.That(kv.SingleReads).IsEmpty();
    }

    private sealed class ReadTogetherKv : IKeyValueStore
    {
        public Dictionary<string, string> Data { get; } = [];
        public List<string> SingleReads { get; } = [];
        public Task<string?> GetAsync(string key, CancellationToken ct = default)
        {
            SingleReads.Add(key);
            return Task.FromResult(Data.GetValueOrDefault(key));
        }
        public Task<string?[]> GetManyAsync(IReadOnlyList<string> keys, CancellationToken ct = default)
            => Task.FromResult(keys.Select(k => Data.GetValueOrDefault(k)).ToArray());
        public Task SetAsync(string key, string value, CancellationToken ct = default)
        { Data[key] = value; return Task.CompletedTask; }
        public Task RemoveAsync(string key, CancellationToken ct = default)
        { Data.Remove(key); return Task.CompletedTask; }
    }

    // SettingKeys entries owned by other services; the settings store never
    // reads them.
    private static readonly HashSet<string> NotOwnedBySettings = new(StringComparer.Ordinal) { "Polar", "Login" };

    private static object[] Samples(Type t) =>
        t == typeof(bool) ? [true, false]
        : t == typeof(double) ? [12.5, -7.3, 99999.9, double.NaN]
        : t == typeof(int) ? [3, -5, 99999]
        : t == typeof(string) ? ["x", "headingMagnetic", ""]
        : t == typeof(IEnumerable<string>) ? [new[] { "a", "b" }]
        : t == typeof(OnaPlotter.Utilities.CpaSailingArea)
            ? Enum.GetValues<OnaPlotter.Utilities.CpaSailingArea>().Cast<object>().Append((OnaPlotter.Utilities.CpaSailingArea)99).ToArray()
        : t == typeof(OnaPlotter.Utilities.CoordinateFormat)
            ? Enum.GetValues<OnaPlotter.Utilities.CoordinateFormat>().Cast<object>().Append((OnaPlotter.Utilities.CoordinateFormat)99).ToArray()
        : t == typeof(OnaPlotter.Utilities.WindReference)
            ? Enum.GetValues<OnaPlotter.Utilities.WindReference>().Cast<object>().Append((OnaPlotter.Utilities.WindReference)99).ToArray()
        : t == typeof(OnaPlotter.Utilities.UnitChoice)
            ? Enum.GetValues<OnaPlotter.Utilities.UnitChoice>().Cast<object>().Append((OnaPlotter.Utilities.UnitChoice)99).ToArray()
        : t == typeof(OnaPlotter.Utilities.ChartThemeChoice)
            ? Enum.GetValues<OnaPlotter.Utilities.ChartThemeChoice>().Cast<object>().Append((OnaPlotter.Utilities.ChartThemeChoice)99).ToArray()
        : t == typeof(OnaPlotter.Utilities.Colregs.VesselType)
            ? Enum.GetValues<OnaPlotter.Utilities.Colregs.VesselType>().Cast<object>().Append((OnaPlotter.Utilities.Colregs.VesselType)99).ToArray()
        : throw new NotSupportedException(t.Name);

    /// <summary>Every persisted (key, stored text) pair each setter writes
    /// for in-range, out-of-range and degenerate inputs.</summary>
    internal static async Task<string> WriteLog()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var m in AllSetters().OrderBy(m => m.Name, StringComparer.Ordinal))
        {
            foreach (var args in Calls(m))
            {
                var kv = new RecordingKv();
                var svc = SettingsServiceFactory.Create(kv);
                await svc.InitializeAsync();
                kv.Writes.Clear();
                await (Task)m.Invoke(svc, args)!;
                sb.Append(m.Name).Append('(')
                    .AppendJoin(", ", args.Select(a => a is IEnumerable<string> e ? string.Join("|", e) : a))
                    .Append(") =>");
                foreach (var w in kv.Writes.OrderBy(w => w.Key, StringComparer.Ordinal))
                    sb.Append(' ').Append(w.Key).Append('=').Append(w.Value).Append(';');
                sb.Append('\n');
            }
        }
        return sb.ToString();
    }

    [Test]
    public async Task Setters_PersistTheSameKeysAndFormats()
    {
        string actual = await WriteLog();
        if (Environment.GetEnvironmentVariable("DUMP_SETTINGS_GOLDEN") is { } path)
            await File.WriteAllTextAsync(path, actual);

        await Assert.That(actual).IsEqualTo(AppSettingsGolden.Text);
    }
}
