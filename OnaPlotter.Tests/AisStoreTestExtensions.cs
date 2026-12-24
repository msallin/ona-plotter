using OnaPlotter.Services;

namespace OnaPlotter.Tests;

internal static class AisStoreTestExtensions
{
    /// <summary>The answer to a read sent just now.</summary>
    public static void UpdateBuddies(this AisStore store, IEnumerable<string> contexts) =>
        store.UpdateBuddies(contexts, store.BeginBuddyRead());
}
