using System.Reflection;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>
/// The test double starts as a fresh install does: a component test on it runs
/// with the defaults a helm has.
/// </summary>
public class FakeSettingsDefaultsTests
{
    [Test]
    public async Task EveryProperty_StartsAsInTheApp()
    {
        var app = SettingsServiceFactory.Create(new InMemoryKv());
        await app.InitializeAsync();
        var fake = new FakeSettings();

        var drift = typeof(IAppSettings).GetInterfaces().Append(typeof(IAppSettings))
            .SelectMany(i => i.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            .Select(p => (p.Name, App: Text(p.GetValue(app)), Fake: Text(p.GetValue(fake))))
            .Where(p => p.App != p.Fake)
            .Select(p => $"{p.Name}: the app has {p.App}, the double {p.Fake}")
            .ToArray();

        await Assert.That(drift).IsEmpty();
    }

    private static string Text(object? value) =>
        value is System.Collections.IEnumerable items and not string
            ? string.Join(',', items.Cast<object>())
            : value?.ToString() ?? "null";
}
