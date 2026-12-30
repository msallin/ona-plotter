using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components.Shared;
using OnaPlotter.Services;
using OnaPlotter.Services.Settings;

namespace OnaPlotter.Tests.Components;

public sealed class NumberInputTests
{
    private static readonly NumberRange Range = new(10, 2, 60);

    private sealed class Rig : IAsyncDisposable
    {
        private readonly BunitContext _ctx = new();
        public ToastService Toasts { get; } = new(TestClock.New());
        public List<double> Taken { get; } = [];
        public IRenderedComponent<NumberInput> Cut { get; }

        public Rig(double stored = 10, bool whole = false)
        {
            _ctx.Services.AddSingleton<IToastService>(Toasts);
            Cut = _ctx.Render<NumberInput>(p => p
                .Add(c => c.Value, stored)
                .Add(c => c.Range, Range)
                .Add(c => c.Whole, whole)
                .Add(c => c.UnitText, "min")
                .Add(c => c.OnChange, EventCallback.Factory.Create<double>(this, Taken.Add)));
        }

        // The browser shows what was typed before the app hears of it.
        public Task EnterAsync(string typed)
        {
            var input = Cut.Find("input");
            input.SetAttribute("value", typed);
            return input.ChangeAsync(new() { Value = typed });
        }
        public string? Shown => Cut.Find("input").GetAttribute("value");
        public string[] Told => [.. Toasts.Active.Select(t => t.Message)];
        public ValueTask DisposeAsync() => _ctx.DisposeAsync();
    }

    [Test]
    public async Task AnEntryInTheRange_IsTakenAsItIs()
    {
        await using var rig = new Rig();

        await rig.EnterAsync("12.5");

        await Assert.That(rig.Taken).IsEquivalentTo([12.5]);
        await Assert.That(rig.Told).IsEmpty();
    }

    [Test]
    [Arguments("1", 2.0, "Set to 2 min (range 2–60)")]
    [Arguments("900", 60.0, "Set to 60 min (range 2–60)")]
    public async Task AnEntryOutsideTheRange_IsHeldToIt_AndSaid(string typed, double taken, string told)
    {
        await using var rig = new Rig();

        await rig.EnterAsync(typed);

        await Assert.That(rig.Taken).IsEquivalentTo([taken]);
        await Assert.That(rig.Told).IsEquivalentTo([told]);
    }

    [Test]
    public async Task AWholeNumber_IsRounded_AndSaid()
    {
        await using var rig = new Rig(whole: true);

        await rig.EnterAsync("24.5");

        await Assert.That(rig.Taken).IsEquivalentTo([25.0]);
        await Assert.That(rig.Told).IsEquivalentTo(["Set to 25 min (whole numbers, range 2–60)"]);
    }

    [Test]
    [Arguments("")]
    [Arguments("abc")]
    [Arguments("NaN")]
    [Arguments("Infinity")]
    public async Task WhatIsNoNumber_IsNotTaken(string typed)
    {
        await using var rig = new Rig();

        await rig.EnterAsync(typed);

        await Assert.That(rig.Taken).IsEmpty();
        await Assert.That(rig.Shown).IsEqualTo("10");
    }

    [Test]
    public async Task AnEntryPastAStoredLimit_ShowsTheLimitAgain()
    {
        await using var rig = new Rig(stored: 60);

        await rig.EnterAsync("500");

        await Assert.That(rig.Shown).IsEqualTo("60");
    }
}
