using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests;

/// <summary>One call to the chart: the surface method without its "Async",
/// e.g. "SetFollow", and its arguments.</summary>
internal sealed record ChartCall(string Function, IReadOnlyList<object?> Arguments)
{
    /// <summary>The call as text, its arguments as JSON, e.g.
    /// <c>SetAnchor[60.1,24.9,40]</c>, to tell whether a call
    /// repeats an earlier one.</summary>
    public override string ToString() => Function + JsonSerializer.Serialize(Arguments);
}

/// <summary>
/// Makes chart surfaces (<see cref="IMapControlsJs"/> and its siblings) that
/// note every call in <see cref="Calls"/>, oldest first. A call is answered
/// by <see cref="Answers"/>, else by the surface behind it, else with a
/// completed task and the default of its type.
/// </summary>
internal sealed class ChartCallRecorder
{
    private readonly Dictionary<string, Task> _held = [];

    /// <summary>Every call, oldest first. A test may read it while the page
    /// goes on calling: it then sees the calls up to that moment.</summary>
    public ConcurrentQueue<ChartCall> Calls { get; } = [];

    /// <summary>What a function answers, or throws.</summary>
    public Dictionary<string, Func<object?>> Answers { get; } = [];

    /// <summary>Keeps the calls of this function waiting until the returned
    /// source completes; they then go on, or fail with it.</summary>
    public TaskCompletionSource Hold(string function)
    {
        var held = new TaskCompletionSource();
        _held[function] = held.Task;
        return held;
    }

    /// <summary>A recording surface, in front of <paramref name="target"/>
    /// when given.</summary>
    public T Surface<T>(T? target = null) where T : class
    {
        var proxy = DispatchProxy.Create<T, RecordingProxy>();
        var recording = (RecordingProxy)(object)proxy;
        recording.Recorder = this;
        recording.Target = target;
        return proxy;
    }

    /// <summary><paramref name="layers"/> behind recording surfaces.</summary>
    public MapLayers Around(MapLayers layers) => layers with
    {
        View = Surface(layers.View),
        OwnShip = Surface(layers.OwnShip),
        Track = Surface(layers.Track),
        Ais = Surface(layers.Ais),
        Aton = Surface(layers.Aton),
        MarinePoi = Surface(layers.MarinePoi),
        Charts = Surface(layers.Charts),
        Weather = Surface(layers.Weather),
        Waypoints = Surface(layers.Waypoints),
        NotesRegions = Surface(layers.NotesRegions),
        Routes = Surface(layers.Routes),
        Anchor = Surface(layers.Anchor),
        Edit = Surface(layers.Edit),
        Radar = Surface(layers.Radar),
        Style = Surface(layers.Style),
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

    private static object? DefaultAnswer(Type type)
    {
        if (type == typeof(void)) return null;
        if (type == typeof(Task)) return Task.CompletedTask;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var result = type.GetGenericArguments()[0];
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(result)
                .Invoke(null, [result.IsValueType ? Activator.CreateInstance(result) : null]);
        }
        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }

    // DispatchProxy derives from it.
    internal class RecordingProxy : DispatchProxy
    {
        public ChartCallRecorder Recorder { get; set; } = null!;
        public object? Target { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            // Reading a property, or listening to an event, asks the chart for nothing.
            if (method!.IsSpecialName) return Forward();
            string function = method.Name.EndsWith("Async", StringComparison.Ordinal) ? method.Name[..^5] : method.Name;
            Recorder.Calls.Enqueue(new(function, [.. args ?? []]));
            if (Recorder.Answers.TryGetValue(function, out var answer)) return answer();
            return Recorder._held.TryGetValue(function, out var held) ? AfterAsync(held) : Forward();

            object? Forward() => Target is null
                ? DefaultAnswer(method.ReturnType)
                : method.Invoke(Target, BindingFlags.DoNotWrapExceptions, null, args, null);

            async Task AfterAsync(Task release)
            {
                await release;
                await (Task)Forward()!;
            }
        }
    }
}
