using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>An <see cref="AppSettingsService"/> over a test's storage, for a
/// fixture that doesn't care what it logs.</summary>
internal static class SettingsServiceFactory
{
    public static AppSettingsService Create(IKeyValueStore store) =>
        new(store, NullLogger<AppSettingsService>.Instance);
}
