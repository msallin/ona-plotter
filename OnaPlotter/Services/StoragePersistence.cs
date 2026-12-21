namespace OnaPlotter.Services;

/// <summary>
/// Whether the browser keeps this origin's storage when the device runs
/// short of space (<c>navigator.storage.persist()</c>). Best-effort storage
/// may be evicted, and with it the build cache the app boots from offline.
/// </summary>
public enum StoragePersistence
{
    /// <summary>Not asked yet.</summary>
    Unknown,
    /// <summary>The browser keeps the storage.</summary>
    Persistent,
    /// <summary>The browser declined: it may evict the storage.</summary>
    BestEffort,
    /// <summary>The browser has no such API.</summary>
    Unsupported,
}
