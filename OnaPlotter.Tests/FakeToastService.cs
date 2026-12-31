using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>
/// Recording <see cref="IToastService"/>: every toast lands in
/// <see cref="Shown"/> as (level, message) so tests can assert on what
/// the helm would have seen. Nothing expires.
/// </summary>
internal sealed class FakeToastService : IToastService
{
    private readonly object _lock = new();

    public List<(ToastLevel Level, string Message)> Shown { get; } = [];

    public IReadOnlyList<Toast> Active => [];

    public event Action? OnChanged;

    /// <summary>The pinned messages nothing dismissed yet, by id.</summary>
    public Dictionary<Guid, string> StillPinned { get; } = [];

    /// <summary>What the buttons of the pinned cards do, oldest first.</summary>
    public List<Func<Task>> Actions { get; } = [];

    /// <summary>What those buttons read.</summary>
    public List<string> ActionLabels { get; } = [];

    /// <summary>Messages shown at <see cref="ToastLevel.Warning"/>.</summary>
    public List<string> Warnings
    {
        get { lock (_lock) return Shown.Where(t => t.Level == ToastLevel.Warning).Select(t => t.Message).ToList(); }
    }

    public void Show(string message, ToastLevel level = ToastLevel.Info, int durationSec = 4) => Record(message, level);
    public void Success(string message) => Record(message, ToastLevel.Success);
    public void Warning(string message) => Record(message, ToastLevel.Warning);
    public void Error(string message) => Record(message, ToastLevel.Error);
    public void Info(string message) => Record(message, ToastLevel.Info);

    public Guid ShowAction(string message, string actionLabel, Func<Task> action,
        ToastLevel level = ToastLevel.Info, int durationSec = 6)
    {
        Record(message, level);
        return Guid.NewGuid();
    }

    public Guid Pinned(string message, ToastLevel level = ToastLevel.Info)
    {
        var id = Guid.NewGuid();
        lock (_lock) StillPinned.Add(id, message);
        Record(message, level);
        return id;
    }

    public Guid PinnedAction(string message, string actionLabel, Func<Task> action,
        ToastLevel level = ToastLevel.Info)
    {
        lock (_lock)
        {
            Actions.Add(action);
            ActionLabels.Add(actionLabel);
        }
        Record(message, level);
        return Guid.NewGuid();
    }

    public void LogException(Exception ex, string action) => Record($"{action} failed", ToastLevel.Error);

    public void Dismiss(Guid id)
    {
        lock (_lock) StillPinned.Remove(id);
    }

    private void Record(string message, ToastLevel level)
    {
        lock (_lock) Shown.Add((level, message));
        OnChanged?.Invoke();
    }
}
