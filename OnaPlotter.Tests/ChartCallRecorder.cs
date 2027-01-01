using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests;

/// <summary>One call to the chart: the method, e.g. "SetFollow", and its
/// arguments.</summary>
internal sealed record ChartCall(string Function, IReadOnlyList<object?> Arguments)
{
    /// <summary>The call as text, its arguments as JSON, e.g.
    /// <c>SetAnchor[60.1,24.9,40]</c>, to tell whether a call
    /// repeats an earlier one.</summary>
    public override string ToString() => Function + JsonSerializer.Serialize(Arguments);
}

/// <summary>
/// Makes chart layers (<see cref="MapLayers"/>) that
/// note every call in <see cref="Calls"/>, oldest first. A call is answered
/// by <see cref="Answers"/>, else by the layer behind it.
/// </summary>
internal sealed class ChartCallRecorder
{
    /// <summary>Every call, oldest first. A test may read it while the page
    /// goes on calling: it then sees the calls up to that moment.</summary>
    public ConcurrentQueue<ChartCall> Calls { get; } = [];

    /// <summary>What a function answers, or throws.</summary>
    public Dictionary<string, Func<object?>> Answers { get; } = [];

    /// <summary><paramref name="layers"/> behind recording ones.</summary>
    public MapLayers Around(MapLayers layers) => layers with
    {
        View = Recording(layers.View),
        RangeScale = Recording(layers.RangeScale),
        OwnShip = Recording(layers.OwnShip),
        Track = Recording(layers.Track),
        Ais = Recording(layers.Ais),
        Aton = Recording(layers.Aton),
        MarinePoi = Recording(layers.MarinePoi),
        CrowsNest = Recording(layers.CrowsNest),
        Charts = Recording(layers.Charts),
        RainRadar = Recording(layers.RainRadar),
        Wind = Recording(layers.Wind),
        Current = Recording(layers.Current),
        Waypoints = Recording(layers.Waypoints),
        NotesRegions = Recording(layers.NotesRegions),
        Routes = Recording(layers.Routes),
        Anchor = Recording(layers.Anchor),
        Edit = Recording(layers.Edit),
        Radar = Recording(layers.Radar),
        Style = Recording(layers.Style),
    };

    /// <summary>The calls made by <paramref name="action"/> alone, as text;
    /// <see cref="Calls"/> is empty after it.</summary>
    public async Task<string[]> CallsOf(Func<Task> action)
    {
        Calls.Clear();
        await action();
        string[] calls = [.. Calls.Select(c => c.ToString())];
        Calls.Clear();
        return calls;
    }

    /// <summary>How often <paramref name="function"/> was called.</summary>
    public int Count(string function) => Calls.Count(c => c.Function == function);

    private T Recording<T>(T target) where T : class
    {
        var proxy = DispatchProxy.Create<T, RecordingProxy>();
        var recording = (RecordingProxy)(object)proxy;
        recording.Recorder = this;
        recording.Target = target;
        return proxy;
    }

    // DispatchProxy derives from it.
    internal class RecordingProxy : DispatchProxy
    {
        public ChartCallRecorder Recorder { get; set; } = null!;
        public object Target { get; set; } = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            // Reading a property, or listening to an event, asks the chart for nothing.
            if (!method!.IsSpecialName)
            {
                Recorder.Calls.Enqueue(new(method.Name, [.. (args ?? []).Select(Snapshot)]));
                if (Recorder.Answers.TryGetValue(method.Name, out var answer)) return answer();
            }
            return method.Invoke(Target, BindingFlags.DoNotWrapExceptions, null, args, null);
        }

        // A forecast refills one list for every push: what a call was made
        // with must not change with the next one.
        private static object? Snapshot(object? argument) =>
            argument is IReadOnlyList<FlowSymbol> symbols ? symbols.ToArray() : argument;
    }
}
