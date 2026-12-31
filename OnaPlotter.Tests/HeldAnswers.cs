namespace OnaPlotter.Tests;

/// <summary>
/// Holds the requests of a fake until <see cref="SetResult"/>, then answers
/// them one by one on the thread that calls it, as the one thread of the app
/// does. Requests that wait for one shared task resume on pool threads side by
/// side, where the code under test is not made for that.
/// </summary>
internal sealed class HeldAnswers
{
    private readonly List<TaskCompletionSource> _waiting = [];
    private bool _released;

    public Task WaitAsync()
    {
        if (_released) return Task.CompletedTask;
        var answer = new TaskCompletionSource();
        _waiting.Add(answer);
        return answer.Task;
    }

    public void SetResult()
    {
        _released = true;
        foreach (var answer in _waiting) answer.SetResult();
        _waiting.Clear();
    }
}
