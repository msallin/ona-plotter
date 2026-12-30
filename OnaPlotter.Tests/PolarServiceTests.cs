using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using OnaPlotter.Services;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests;

public class PolarServiceTests
{
    private const string SampleCsv =
        "TWA,6,8,10,12\n" +
        "45,4.0,5.0,5.5,5.8\n" +
        "60,4.5,5.5,6.0,6.3\n" +
        "90,5.0,6.0,6.5,6.8\n" +
        "135,4.8,5.8,6.2,6.5";

    private static PolarService NewService(IKeyValueStore? store = null) =>
        new(store ?? new InMemoryKv(), NullLogger<PolarService>.Instance);

    [Test]
    public async Task HasPolar_FalseWhenEmpty()
    {
        var svc = NewService();
        await Assert.That(svc.HasPolar).IsFalse();
    }

    [Test]
    public async Task ImportAsync_ParsesHeaders()
    {
        var svc = NewService();
        await svc.ImportAsync(SampleCsv);

        await Assert.That(svc.HasPolar).IsTrue();
        await Assert.That(svc.TwsValues).IsEquivalentTo(new[] { 6.0, 8.0, 10.0, 12.0 });
        await Assert.That(svc.TwaValues).IsEquivalentTo(new[] { 45.0, 60.0, 90.0, 135.0 });
    }

    [Test]
    [Arguments(60d, 10d, 6.0)] // a table entry
    [Arguments(52.5, 10d, 5.75)] // halfway between 5.5 at 45 and 6.0 at 60
    [Arguments(45d, 6d, 4.0)] // first angle and wind speed
    [Arguments(45d, 12d, 5.8)] // last wind speed
    [Arguments(135d, 8d, 5.8)] // last angle
    [Arguments(45d, 2d, 4.0)] // lighter than the table: its first column
    [Arguments(45d, 30d, 5.8)] // stronger than the table: its last column
    public async Task GetTargetSpeed(double twa, double tws, double expected)
    {
        var svc = NewService();
        await svc.ImportAsync(SampleCsv);

        var v = svc.GetTargetSpeed(twa, tws);
        await Assert.That(v).IsEqualTo(expected);
    }

    [Test]
    public async Task GetTargetSpeed_NegativeTwaTreatedAsAbs()
    {
        var svc = NewService();
        await svc.ImportAsync(SampleCsv);

        // -60 should give the same as +60.
        var pos = svc.GetTargetSpeed(60, 10);
        var neg = svc.GetTargetSpeed(-60, 10);
        await Assert.That(neg).IsEqualTo(pos);
    }

    [Test]
    public async Task GetPolarCurve_ReturnsAllTwaPoints()
    {
        var svc = NewService();
        await svc.ImportAsync(SampleCsv);

        var curve = svc.GetPolarCurve(10);
        await Assert.That(curve.Length).IsEqualTo(4);
        await Assert.That(curve[0].Twa).IsEqualTo(45);
        await Assert.That(curve[0].Speed).IsEqualTo(5.5);
    }

    [Test]
    public async Task ClearAsync_ResetsState()
    {
        var svc = NewService();
        await svc.ImportAsync(SampleCsv);
        await svc.ClearAsync();

        await Assert.That(svc.HasPolar).IsFalse();
    }

    [Test]
    [Arguments("", "no header row")]
    [Arguments("TWA\n45", "Line 1")]
    [Arguments("TWA,6,8", "no data row")]
    [Arguments("TWA,oops\n45,4.0", "Line 1, column 2: 'oops'")]
    [Arguments("TWA,6,6\n45,4,5", "Line 1, column 3: wind speed 6 is there twice")]
    [Arguments("TWA,6\n45,4\nAWA,5", "Line 3, column 1: 'AWA'")]
    [Arguments("TWA,6\n45,4\n45,5", "Line 3: angle 45 is there twice")]
    [Arguments("TWA,6\n200,4", "Line 2: angle 200 is outside 0 to 180")]
    [Arguments("TWA,6,8\n45,4", "Line 2: 2 cells where the header has 3")]
    [Arguments("TWA,6,8\n45,,5", "Line 2, column 2: the cell is empty")]
    [Arguments("TWA,6,8\n45,4,-1", "Line 2, column 3: '-1'")]
    [Arguments("TWA,6\n45,NaN", "Line 2, column 2: 'NaN'")]
    [Arguments("TWA,6\n45,Infinity", "Line 2, column 2: 'Infinity'")]
    // A spreadsheet with decimal commas.
    [Arguments("TWA;6;8;10\n45;5,5;6,2;6,8", "Line 2, column 2: '5,5' is not a number of 0 or more. Decimals need '.'")]
    [Arguments("TWA,6,8\n45,5,5,6,2", "Line 2: 5 cells where the header has 3. Decimals need '.'")]
    // The header's separator holds for every row.
    [Arguments("TWA;6\n45,4", "Line 2: 1 cells where the header has 2")]
    public async Task ImportAsync_RefusesAFaultyFile_AndKeepsTheFormerPolar(string csv, string reason)
    {
        var store = new InMemoryKv();
        var svc = NewService(store);
        await svc.ImportAsync(SampleCsv);

        await Assert.That(() => svc.ImportAsync(csv)).ThrowsExactly<FormatException>()
            .WithMessageContaining(reason);

        await Assert.That(svc.GetTargetSpeed(60, 10)).IsEqualTo(6.0);
        await Assert.That(store.Values[SettingKeys.Polar]).IsEqualTo(SampleCsv);
    }

    [Test]
    [Arguments("TWA,12,10,8,6\n135,6.5,6.2,5.8,4.8\n90,6.8,6.5,6.0,5.0\n60,6.3,6.0,5.5,4.5\n45,5.8,5.5,5.0,4.0")]
    // As spreadsheets save it: tabs or semicolons, empty columns and lines at the end, CRLF.
    [Arguments("\t6\t8\t10\t12\t\r\n45\t4.0\t5.0\t5.5\t5.8\t\r\n60\t4.5\t5.5\t6.0\t6.3\r\n90\t5.0\t6.0\t6.5\t6.8\r\n135\t4.8\t5.8\t6.2\t6.5\r\n\t\t\t\t\r\n")]
    [Arguments(";;;;\nTWA;6;8;10;12;;\n45;4.0;5.0;5.5;5.8;;\n60;4.5;5.5;6.0;6.3\n90;5.0;6.0;6.5;6.8\n135;4.8;5.8;6.2;6.5\n;;;;\n")]
    public async Task ImportAsync_ReadsTheSameTable_HoweverItIsLaidOut(string csv)
    {
        var svc = NewService();
        await svc.ImportAsync(csv);

        await Assert.That(svc.TwsValues).IsEquivalentTo(new[] { 6.0, 8.0, 10.0, 12.0 }, CollectionOrdering.Matching);
        await Assert.That(svc.TwaValues).IsEquivalentTo(new[] { 45.0, 60.0, 90.0, 135.0 }, CollectionOrdering.Matching);
        await Assert.That(svc.GetTargetSpeed(60, 10)).IsEqualTo(6.0);
        await Assert.That(svc.GetTargetSpeed(135, 6)).IsEqualTo(4.8);
    }

    [Test]
    public async Task ImportAsync_ThatCannotBeStored_KeepsTheFormerPolar()
    {
        var store = new FullKv();
        store.Values[SettingKeys.Polar] = SampleCsv;
        var svc = NewService(store);
        await svc.InitializeAsync();

        await Assert.That(() => svc.ImportAsync("TWA,6\n45,9")).ThrowsExactly<JSException>();

        await Assert.That(svc.GetTargetSpeed(45, 6)).IsEqualTo(4.0);
    }

    [Test]
    public async Task ClearAsync_ThatCannotBeStored_KeepsThePolar()
    {
        var svc = NewService(new KeepingKv());
        await svc.ImportAsync(SampleCsv);

        await Assert.That(svc.ClearAsync).ThrowsExactly<JSException>();

        await Assert.That(svc.HasPolar).IsTrue();
    }

    [Test]
    public async Task InitializeAsync_StartsEmpty_OnAStoredFileThatIsRefused()
    {
        var store = new InMemoryKv();
        store.Values[SettingKeys.Polar] = "TWA,6\n45,";
        var svc = NewService(store);

        await svc.InitializeAsync();

        await Assert.That(svc.HasPolar).IsFalse();
    }

    [Test]
    public async Task InitializeAsync_WhileLoading_ReturnsOnceThePolarIsThere()
    {
        var store = new SlowKv();
        var svc = NewService(store);

        var first = svc.InitializeAsync();
        var second = svc.InitializeAsync();
        await Assert.That(second.IsCompleted).IsFalse();
        store.Answer.SetResult(SampleCsv);
        await second.WaitAsync(TimeSpan.FromSeconds(5));
        await first;

        await Assert.That(svc.HasPolar).IsTrue();
    }

    [Test]
    public async Task InitializeAsync_LoadsFromStorage()
    {
        var store = new InMemoryKv();
        await store.SetAsync(SettingKeys.Polar, SampleCsv);

        var svc = NewService(store);
        await svc.InitializeAsync();

        await Assert.That(svc.HasPolar).IsTrue();
    }

    // --- Optimal VMG --------------------------------------------

    [Test]
    public async Task GetOptimalUpwind_NoPolar_ReturnsNull()
    {
        await Assert.That(NewService().GetOptimalUpwind(10)).IsNull();
    }

    /// <summary>The sample on the Settings page: rows from 32 to 150 degrees.</summary>
    private const string SettingsSampleCsv =
        "TWA,5,10,15\n" +
        "32,3.2,5.4,6.2\n" +
        "45,4.1,6.3,7.0\n" +
        "60,4.6,6.8,7.4\n" +
        "90,4.4,6.5,7.2\n" +
        "120,3.8,5.9,6.7\n" +
        "150,3.1,5.0,5.9";

    [Test]
    // Best upwind angles stay at or above the first row, downwind ones at or below the last.
    [Arguments(SettingsSampleCsv, 10d, true, 35d, 5.608, 4.594)]
    [Arguments(SettingsSampleCsv, 10d, false, 150d, 5.0, 4.330)]
    [Arguments(SettingsSampleCsv, 15d, true, 32d, 6.2, 5.258)]
    [Arguments(SettingsSampleCsv, 15d, false, 150d, 5.9, 5.110)]
    [Arguments(SampleCsv, 10d, true, 45d, 5.5, 3.889)]
    [Arguments(SampleCsv, 10d, false, 135d, 6.2, 4.384)]
    [Arguments(SampleCsv, 0d, true, 45d, 4.0, 2.828)] // lighter than the table: its first column
    // A first row between two whole degrees is tried itself.
    [Arguments("TWA,10\n42.7,6.0\n60,6.1\n90,6.2", 10d, true, 42.7, 6.0, 4.410)]
    // No angle under 20 or over 170, whatever the table says.
    [Arguments("TWA,10\n0,6.0\n180,6.0", 10d, true, 20d, 6.0, 5.638)]
    [Arguments("TWA,10\n0,6.0\n180,6.0", 10d, false, 170d, 6.0, 5.909)]
    public async Task GetOptimal(string csv, double tws, bool upwind, double twa, double bsp, double vmg)
    {
        var svc = NewService();
        await svc.ImportAsync(csv);

        var opt = (upwind ? svc.GetOptimalUpwind(tws) : svc.GetOptimalDownwind(tws))!.Value;

        await Assert.That(opt.TwaDeg).IsEqualTo(twa);
        await Assert.That(opt.BspKn).IsEqualTo(bsp).Within(0.001);
        await Assert.That(opt.VmgKn).IsEqualTo(vmg).Within(0.001);
    }

    [Test]
    [Arguments("TWA,10\n45,5.0\n90,6.0", false)] // nothing past a beam reach
    [Arguments("TWA,10\n90,6.0\n135,5.0", true)] // nothing forward of it
    [Arguments("TWA,10\n45,0\n60,0", true)] // no speed
    public async Task GetOptimal_NullWhereTheTableHasNoFigures(string csv, bool upwind)
    {
        var svc = NewService();
        await svc.ImportAsync(csv);

        await Assert.That(upwind ? svc.GetOptimalUpwind(10) : svc.GetOptimalDownwind(10)).IsNull();
    }

    private sealed class KeepingKv : InMemoryKv
    {
        public override Task RemoveAsync(string key, CancellationToken ct = default) =>
            throw new JSException("SecurityError");
    }

    private sealed class SlowKv : InMemoryKv
    {
        public TaskCompletionSource<string?> Answer { get; } = new();

        public override Task<string?> GetAsync(string key, CancellationToken ct = default) => Answer.Task;
    }

    [Test]
    public async Task WithoutAPolar_ThereIsNoAxis_NoCurveAndNoTarget()
    {
        var svc = NewService();

        await Assert.That(svc.TwsValues).IsEmpty();
        await Assert.That(svc.TwaValues).IsEmpty();
        await Assert.That(svc.GetPolarCurve(10)).IsEmpty();
        await Assert.That(svc.GetTargetSpeed(60, 10)).IsNull();
        await Assert.That(svc.GetOptimalUpwind(10)).IsNull();
        await Assert.That(svc.GetOptimalDownwind(10)).IsNull();
    }

    private sealed class NoStorage : IKeyValueStore
    {
        public Task<string?> GetAsync(string key, CancellationToken cancellationToken = default) => Task.FromException<string?>(new JSException("storage disabled"));
        public Task SetAsync(string key, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveAsync(string key, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [Test]
    public async Task ABrowserThatKeepsNothing_StartsWithoutAPolar()
    {
        var svc = NewService(new NoStorage());

        await svc.InitializeAsync();

        await Assert.That(svc.HasPolar).IsFalse();
    }

    [Test]
    public async Task ALineOfBlanksThatIsNoneToTrim_IsRefusedByItsNumber()
    {
        var svc = NewService();

        await Assert.That(async () => await svc.ImportAsync("TWA,6\n\u00a0\n45,4"))
            .Throws<FormatException>().WithMessageContaining("Line 2: 0 cells");
    }
}
