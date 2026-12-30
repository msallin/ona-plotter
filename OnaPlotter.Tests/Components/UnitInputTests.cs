using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components;
using OnaPlotter.Components.Settings;
using OnaPlotter.Services;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// <see cref="UnitInput"/> over the real settings store: what the helm types is
/// read in the unit beside it, and nothing but an entry of the helm ever
/// changes a stored limit.
/// </summary>
public class UnitInputTests
{
    /// <summary>Every setting that is entered with a unit, as its page has
    /// it.</summary>
    internal sealed record Limit(string Name, string Key, Unit StoredIn, Func<UnitSystem, Unit> Quantity,
        double Step, double Min, double Max, Func<IAppSettings, double> Get, Func<IAppSettings, double, Task> Set,
        bool IsZeroEmpty = false)
    {
        public override string ToString() => Name;
    }

    internal static readonly Limit Depth = new("depth alarm", SettingKeys.DepthAlarmThreshold, Unit.Meters, u => u.Depth,
        0.5, 0, 200, s => s.DepthAlarmThreshold, (s, v) => s.SetDepthAlarmThresholdAsync(v));

    internal static readonly Limit[] Limits =
    [
        Depth,
        new("wind shift minimum", SettingKeys.WindShiftMinTrueWindSpeed, Unit.Knots, u => u.Speed, 0.5, 0, 20,
            s => s.WindShiftMinTrueWindSpeed, (s, v) => s.SetWindShiftMinTrueWindSpeedAsync(v)),
        new("tide margin", SettingKeys.AnchorTideSafetyMargin, Unit.Meters, u => u.Depth, 0.1, 0, 20,
            s => s.AnchorTideSafetyMargin, (s, v) => s.SetAnchorTideSafetyMarginAsync(v)),
        new("anchor margin", SettingKeys.AnchorAutoRadiusSafetyMargin, Unit.Meters, u => u.Length, 0.5, 0, 20,
            s => s.AnchorAutoRadiusSafetyMargin, (s, v) => s.SetAnchorAutoRadiusSafetyMarginAsync(v)),
        new("ring spacing", SettingKeys.DistanceRingsBaseNm, Unit.NauticalMiles, u => u.Distance, 0.1, 0.05, 50,
            s => s.DistanceRingsBaseNm, (s, v) => s.SetDistanceRingsBaseNmAsync(v)),
        new("arrival circle", SettingKeys.ArrivalCircleMeters, Unit.Meters, u => u.Length, 5, 5, 1000,
            s => s.ArrivalCircleMeters, (s, v) => s.SetArrivalCircleMetersAsync(v)),
        new("CPA alarm", SettingKeys.CpaAlarmNm, Unit.NauticalMiles, u => u.Distance, 0.01, 0.01, 20,
            s => s.CpaAlarmNm, (s, v) => s.SetCpaAlarmNmAsync(v)),
        new("CPA warning", SettingKeys.CpaWarnNm, Unit.NauticalMiles, u => u.Distance, 0.01, 0.01, 20,
            s => s.CpaWarnNm, (s, v) => s.SetCpaWarnNmAsync(v)),
        new("chain", SettingKeys.AnchorChainLengthMeters, Unit.Meters, u => u.Length, 5, 0, 300,
            s => s.AnchorChainLengthMeters, (s, v) => s.SetAnchorChainLengthMetersAsync(v), IsZeroEmpty: true),
    ];

    public static IEnumerable<Func<string>> LimitNames() => Limits.Select(l => (Func<string>)(() => l.Name));

    // The page around the field: draws it again with what the store holds.
    private sealed class Page : ComponentBase
    {
        [Inject] public IAppSettings Settings { get; set; } = null!;
        [Parameter] public Limit Limit { get; set; } = null!;

        protected override void BuildRenderTree(RenderTreeBuilder b)
        {
            b.OpenComponent<UnitInput>(0);
            b.AddComponentParameter(1, nameof(UnitInput.StoredIn), Limit.StoredIn);
            b.AddComponentParameter(2, nameof(UnitInput.Quantity), Limit.Quantity);
            b.AddComponentParameter(3, nameof(UnitInput.Step), Limit.Step);
            b.AddComponentParameter(4, nameof(UnitInput.Min), Limit.Min);
            b.AddComponentParameter(5, nameof(UnitInput.Max), Limit.Max);
            b.AddComponentParameter(6, nameof(UnitInput.Value), Limit.Get(Settings));
            b.AddComponentParameter(7, nameof(UnitInput.IsZeroEmpty), Limit.IsZeroEmpty);
            b.AddComponentParameter(8, nameof(UnitInput.Label), Limit.Name);
            b.AddComponentParameter(9, nameof(UnitInput.OnChange),
                EventCallback.Factory.Create<double>(this, v => Limit.Set(Settings, v)));
            b.CloseComponent();
        }
    }

    private sealed class Rig : IDisposable
    {
        private readonly BunitContext _ctx = new();
        private readonly Limit _limit;

        public FakeUnitPreferences Units { get; }
        public InMemoryKv Storage { get; } = new();
        public AppSettingsService Settings { get; }
        public IRenderedComponent<Page> Cut { get; }

        public Rig(Limit limit, UnitSystem units, double? stored = null)
        {
            _limit = limit;
            Units = new FakeUnitPreferences(units);
            Settings = SettingsServiceFactory.Create(Storage);
            if (stored is double v) limit.Set(Settings, v).GetAwaiter().GetResult();
            _ctx.Services.AddSingleton<IAppSettings>(Settings);
            // As AddOnaServices has it.
            _ctx.Services.AddCascadingValue(_ => CascadingUnits.Of(Units));
            Cut = _ctx.Render<Page>(p => p.Add(x => x.Limit, limit));
        }

        public AngleSharp.Dom.IElement Input => Cut.Find("input");
        public string Text => Input.GetAttribute("value") ?? "";
        public string Symbol => Cut.Find("span").TextContent.Trim();
        public double Stored => _limit.Get(Settings);
        public string? Written => Storage.Values.GetValueOrDefault(_limit.Key);

        /// <summary>Tap, type and leave, as a browser tells of it.</summary>
        public void Enter(string text)
        {
            Input.Focus();
            Input.Input(text);
            Input.Change(text);
            Input.Blur();
        }

        /// <summary>The settings as the next start of the app reads
        /// them.</summary>
        public async Task<double> AfterReload()
        {
            var next = SettingsServiceFactory.Create(Storage);
            await next.InitializeAsync();
            return _limit.Get(next);
        }

        public void Dispose() => _ctx.Dispose();
    }

    [Test]
    public async Task InItsOwnUnit_TheFieldIsAsStored()
    {
        using var rig = new Rig(Depth, UnitSystem.NauticalMetric, stored: 2.5);
        await Assert.That(rig.Text).IsEqualTo("2.5");
        await Assert.That(rig.Symbol).IsEqualTo("m");
        await Assert.That(rig.Input.GetAttribute("aria-label")).IsEqualTo("depth alarm in meters");

        rig.Enter("3.25");
        await Assert.That(rig.Stored).IsEqualTo(3.25);
    }

    [Test]
    public async Task TypedInFeet_StoredInMetres_AndReadBackAsTyped()
    {
        using var rig = new Rig(Depth, UnitSystem.NauticalImperialUs, stored: 3);
        await Assert.That(rig.Text).IsEqualTo("9.84");
        await Assert.That(rig.Symbol).IsEqualTo("ft");
        await Assert.That(rig.Input.GetAttribute("aria-label")).IsEqualTo("depth alarm in feet");

        rig.Enter("10");

        await Assert.That(rig.Stored).IsEqualTo(3.048).Within(1e-12);
        await Assert.That(await rig.AfterReload()).IsEqualTo(rig.Stored)
            .Because("a limit must not get shallower by being stored");
        await Assert.That(rig.Text).IsEqualTo("10");
    }

    [Test]
    [MethodDataSource(nameof(LimitNames))]
    public async Task LookingTouchingLeavingAndSwitchingUnits_NeverChangesALimit(string name)
    {
        var limit = Limits.Single(l => l.Name == name);
        // Between two steps, and a number no unit writes in few digits.
        using var rig = new Rig(limit, UnitSystem.NauticalMetric, stored: limit.Min + 7.123456789 * limit.Step);
        long stored = BitConverter.DoubleToInt64Bits(rig.Stored);
        string? written = rig.Written;
        rig.Storage.Values.Remove(limit.Key);

        for (int round = 0; round < 3; round++)
        {
            foreach (var choice in Enum.GetValues<UnitChoice>())
            {
                rig.Units.Set(choice.Units() ?? UnitSystem.NauticalMetric with { Depth = Unit.Fathoms });
                rig.Input.Focus();
                rig.Input.Blur();
                // Typed over and put back: browsers differ on whether that is a change.
                rig.Enter(rig.Text);
            }
        }

        await Assert.That(rig.Written).IsNull().Because("nothing was entered");
        await Assert.That(BitConverter.DoubleToInt64Bits(rig.Stored)).IsEqualTo(stored);
        rig.Storage.Values[limit.Key] = written!;
        await Assert.That(BitConverter.DoubleToInt64Bits(await rig.AfterReload())).IsEqualTo(stored);
    }

    [Test]
    public async Task UnitsThatArriveWhileTyping_WaitUntilTheFieldIsLeft()
    {
        using var rig = new Rig(Depth, UnitSystem.NauticalMetric, stored: 2);
        rig.Input.Focus();
        rig.Input.Input("3");

        rig.Units.Set(UnitSystem.NauticalImperialUs);
        await Assert.That(rig.Symbol).IsEqualTo("m");

        rig.Input.Change("3");
        await Assert.That(rig.Stored).IsEqualTo(3.0);
        await Assert.That(rig.Symbol).IsEqualTo("m").Because("the helm is still in the field");

        rig.Input.Blur();
        await Assert.That(rig.Symbol).IsEqualTo("ft");
        await Assert.That(rig.Text).IsEqualTo("9.84");
    }

    [Test]
    public async Task UnitsThatArriveBeforeTheFirstKey_WaitToo()
    {
        // The helm read "2 m" and tapped the field: what follows is metres.
        using var rig = new Rig(Depth, UnitSystem.NauticalMetric, stored: 2);
        rig.Input.Focus();
        rig.Units.Set(UnitSystem.NauticalImperialUs);
        await Assert.That(rig.Symbol).IsEqualTo("m");
        rig.Input.Input("4");
        rig.Input.Change("4");
        await Assert.That(rig.Stored).IsEqualTo(4.0);
    }

    [Test]
    public async Task ServerUnitsLostWhileTyping_AreNotReadAsOnasOwn()
    {
        using var rig = new Rig(Depth, UnitSystem.NauticalImperialUs, stored: 3);
        rig.Input.Focus();
        rig.Input.Input("12");
        rig.Units.Set(UnitSystem.NauticalMetric);
        rig.Input.Change("12");
        rig.Input.Blur();
        await Assert.That(rig.Stored).IsEqualTo(Unit.Feet.ToSi(12));
        await Assert.That(rig.Text).IsEqualTo("3.658");
        await Assert.That(rig.Symbol).IsEqualTo("m");
    }

    [Test]
    [Arguments("")]
    [Arguments("abc")]
    [Arguments("-3")]
    [Arguments("NaN")]
    [Arguments("1,500")]
    [Arguments("12 ft")]
    public async Task WhatIsNoClearNumber_IsNotTaken_AndTheFieldShowsTheLimitAgain(string typed)
    {
        using var rig = new Rig(Depth, UnitSystem.NauticalImperialUs, stored: 3);
        rig.Enter(typed);
        await Assert.That(rig.Stored).IsEqualTo(3.0);
        await Assert.That(rig.Text).IsEqualTo("9.84");
    }

    [Test]
    public async Task ADecimalComma_IsNotDropped()
    {
        using var rig = new Rig(Depth, UnitSystem.NauticalImperialUs, stored: 3);
        rig.Enter("10,5");
        await Assert.That(rig.Text).IsEqualTo("10.5");
        await Assert.That(rig.Stored).IsEqualTo(Unit.Feet.ToSi(10.5));
    }

    [Test]
    public async Task TheSettingsOwnRange_IsAppliedInItsOwnUnit_AndShown()
    {
        var circle = Limits.Single(l => l.Name == "arrival circle");
        using var rig = new Rig(circle, UnitSystem.NauticalImperialUs);
        rig.Enter("1");
        await Assert.That(rig.Stored).IsEqualTo(5.0);
        await Assert.That(rig.Text).IsEqualTo("16.4");
        rig.Enter("9999");
        await Assert.That(rig.Stored).IsEqualTo(1000.0);
        await Assert.That(rig.Text).IsEqualTo("3280.84");
    }

    [Test]
    public async Task AnEmptyField_StandsForZero_OnlyWhereItSaysSo()
    {
        var chain = Limits.Single(l => l.Name == "chain");
        using var rig = new Rig(chain, UnitSystem.NauticalImperialUs);
        await Assert.That(rig.Text).IsEqualTo("");
        rig.Enter("150");
        await Assert.That(rig.Stored).IsEqualTo(45.72).Within(1e-12);
        await Assert.That(rig.Text).IsEqualTo("150").Because("whole metres would make it 150.92");
        rig.Enter("");
        await Assert.That(rig.Stored).IsEqualTo(0.0);
    }

    [Test]
    public async Task ArrowKeys_StepInRoundNumbersOfTheUnit_FromWhatWasTyped()
    {
        using var rig = new Rig(Depth, UnitSystem.NauticalImperialUs, stored: 3);
        rig.Input.Focus();
        rig.Input.KeyDown("ArrowUp");
        await Assert.That(rig.Text).IsEqualTo("10");
        rig.Input.KeyDown("ArrowUp");
        await Assert.That(rig.Text).IsEqualTo("12");
        rig.Input.Input("20");
        rig.Input.KeyDown("ArrowDown");
        await Assert.That(rig.Text).IsEqualTo("18");
        rig.Input.KeyDown("Tab");
        await Assert.That(rig.Stored).IsEqualTo(Unit.Feet.ToSi(18)).Within(1e-12);
    }

    [Test]
    public async Task ArrowKeysOfTheBrowsersOwn_DoNotStep()
    {
        using var rig = new Rig(Depth, UnitSystem.NauticalMetric, stored: 3);
        rig.Input.Focus();
        rig.Input.KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "ArrowUp", ShiftKey = true });
        await Assert.That(rig.Stored).IsEqualTo(3.0).Because("this selects");
    }

    [Test]
    public async Task AScreenReader_IsToldTheValueAndItsLimits_InTheUnitShown()
    {
        using var rig = new Rig(Limits.Single(l => l.Name == "arrival circle"), UnitSystem.NauticalImperialUs, stored: 50);
        await Assert.That(rig.Input.GetAttribute("role")).IsEqualTo("spinbutton");
        await Assert.That(Told()).IsEqualTo("164.04 of 16.4 to 3280.84");

        rig.Input.Focus();
        rig.Input.KeyDown("ArrowUp");
        await Assert.That(Told()).IsEqualTo("180 of 16.4 to 3280.84");
        rig.Input.Input("150,5");
        await Assert.That(Told()).IsEqualTo("150.5 of 16.4 to 3280.84");
        rig.Input.Input("");
        await Assert.That(Told()).IsEqualTo(" of 16.4 to 3280.84");
        rig.Input.Blur();

        rig.Units.Set(UnitSystem.NauticalMetric);
        await Assert.That(Told()).IsEqualTo("54.864 of 5 to 1000");

        string Told() => $"{rig.Input.GetAttribute("aria-valuenow")} of {rig.Input.GetAttribute("aria-valuemin")} to {rig.Input.GetAttribute("aria-valuemax")}";
    }

    private static readonly UnitSystem[] AllUnits =
    [
        .. Enum.GetValues<UnitChoice>().Select(c => c.Units()).OfType<UnitSystem>(),
        UnitSystem.NauticalMetric with { Depth = Unit.Fathoms, Speed = Unit.MetersPerSecond },
    ];

    [Test]
    public async Task WhateverTheHelmAndTheServerDo_AnEntryIsReadInTheUnitBesideIt_AndNothingElseIsStored()
    {
        int seeds = int.TryParse(Environment.GetEnvironmentVariable("ONA_FUZZ_SEEDS"), out int n) ? n : 60;
        string[] texts = ["1", "2.5", "10,5", "33", "0.75", "120", "", "x", "-1", "1,500"];
        for (int seed = 0; seed < seeds; seed++)
        {
            var rng = new Random(seed);
            var limit = Limits[seed % Limits.Length];
            string because = $"seed {seed}, {limit.Name}";
            using var rig = new Rig(limit, AllUnits[rng.Next(AllUnits.Length)], limit.Min + rng.NextDouble() * limit.Max / 4);
            // What a browser would have in the field, and what it had when it
            // last told of a change.
            string field = rig.Text, told = field;
            bool held = false;
            for (int step = 0; step < 40; step++)
            {
                double before = rig.Stored;
                string beside = rig.Symbol;
                double? entry = null;
                switch (rng.Next(5))
                {
                    case 0:
                        rig.Units.Set(AllUnits[rng.Next(AllUnits.Length)]);
                        if (!held) told = field = rig.Text;
                        break;
                    case 1:
                        rig.Input.Focus();
                        held = true;
                        break;
                    case 2:
                        field = texts[rng.Next(texts.Length)];
                        rig.Input.Input(field);
                        held = true;
                        break;
                    case 3:
                        Leave(change: true, blur: false);
                        break;
                    default:
                        Leave(change: field != told, blur: true);
                        held = false;
                        break;
                }

                if (entry is double v)
                    await Assert.That(rig.Stored == v || rig.Stored == before && Math.Abs(v - before) <= 0.01 * limit.StoredIn.FromSi(1))
                        .IsTrue().Because($"{because}: {entry} was entered, {rig.Stored} is stored");
                else
                    await Assert.That(rig.Stored).IsEqualTo(before).Because(because);
                await Assert.That(rig.Symbol).IsEqualTo(held ? beside : limit.Quantity(rig.Units.Current).Symbol).Because(because);

                void Leave(bool change, bool blur)
                {
                    if (change)
                    {
                        if (field != told) entry = AsStored(rig, limit, field, beside);
                        rig.Input.Change(field);
                    }
                    if (blur) rig.Input.Blur();
                    told = field = rig.Text;
                }
            }
        }
    }

    // What an entry comes to in the store, read by the symbol on screen alone;
    // null for one that is refused.
    private static double? AsStored(Rig rig, Limit limit, string text, string symbol)
    {
        double value = 0;
        if (!(text.Length == 0 && limit.IsZeroEmpty) && (!NumberText.TryParse(text, out value) || value < 0)) return null;
        var unit = AllUnits.Select(limit.Quantity).First(u => u.Symbol == symbol);
        // The setting's own limits are its setter's.
        var copy = new InMemoryKv();
        foreach (var (key, stored) in rig.Storage.Values) copy.Values[key] = stored;
        var settings = SettingsServiceFactory.Create(copy);
        settings.InitializeAsync().GetAwaiter().GetResult();
        limit.Set(settings, unit.To(limit.StoredIn, value)).GetAwaiter().GetResult();
        return limit.Get(settings);
    }
}
