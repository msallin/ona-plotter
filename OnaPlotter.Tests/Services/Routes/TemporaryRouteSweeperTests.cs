using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Routes;

namespace OnaPlotter.Tests.Services.Routes;

/// <summary>Only copies that this app made are deleted, and never one that is or
/// may be in use, by any plotter.</summary>
public class TemporaryRouteSweeperTests
{
    private readonly CourseServer _server = new() { Boat = (47.05, 8.02) };
    private readonly FakeTimeProvider _time = new(TestClock.FixedUtcNow);

    public TemporaryRouteSweeperTests() => _server.Store("r1", 47.0, 47.1, 47.2, 47.3);

    /// <summary>A copy that this app made of r1 and nobody follows.</summary>
    private void StoreCopy(string id)
    {
        var route = ResourceNormalizer.Route("r1",
            ResourceNormalizer.ReadRoute(JsonSerializer.SerializeToElement(_server.Routes["r1"]))!)!;
        _server.Change(id, TemporaryRouteCopy.Of(route, RouteGeometry.Of(route).Value!.Coords, false, 1, 1, null));
    }

    private async Task PassMinutesAsync(int minutes, params Plotter[] plotters)
    {
        for (int i = 0; i < minutes; i++)
        {
            _time.Advance(TemporaryRouteSweeper.Interval);
            foreach (var plotter in plotters) await plotter.Sweeper.Looking;
        }
    }

    [Test]
    public async Task A_Copy_Nobody_Follows_Goes_After_Ten_Minutes_And_Nothing_Else_Does()
    {
        StoreCopy("copy");
        _server.Store("freeboards", new JsonObject { ["temporary"] = new JsonObject { ["created"] = "2020-01-01T00:00:00.000Z" } }, 47.0, 47.1);
        StoreCopy("renamed elsewhere");
        _server.Routes["renamed elsewhere"]["name"] = "Tonight";
        using var ona = await Plotter.OnAsync(_server, _time);

        await PassMinutesAsync(10, ona);
        await Assert.That(_server.Changes).IsEmpty();

        await PassMinutesAsync(60, ona);
        await Assert.That(_server.Changes).IsEquivalentTo(["DELETE route copy"]);
        await Assert.That(ona.Store.GetRoute("copy")).IsNull();
    }

    /// <summary>Ten whole minutes, also when it was left just before a
    /// look.</summary>
    [Test]
    public async Task The_First_Look_Is_The_Start_Of_The_Ten_Minutes()
    {
        StoreCopy("copy");
        _server.Follow("copy", 1);
        using var ona = await Plotter.OnAsync(_server, _time);
        _time.Advance(TimeSpan.FromSeconds(59));
        _server.Go(((double, double)?)null);
        _time.Advance(TimeSpan.FromSeconds(1));
        await ona.Sweeper.Looking;

        await PassMinutesAsync(9, ona);
        await Assert.That(_server.Routes.Keys).Contains("copy");
        await PassMinutesAsync(1, ona);
        await Assert.That(_server.Routes.Keys).DoesNotContain("copy");
    }

    /// <summary>Two plotters: one ended its route early and follows the copy,
    /// the other clears up. After a Stop there is time for its Undo, whichever
    /// of them offers it.</summary>
    [Test]
    public async Task The_Copy_Of_Another_Plotter_Stays_While_It_Is_Followed_And_For_The_Undo()
    {
        _server.Follow("r1", 1);
        using var ona = await Plotter.OnAsync(_server, _time);
        using var other = await Plotter.OnAsync(_server, _time);
        await ona.EndAtAsync(2);
        string copy = _server.ActiveId!;

        await PassMinutesAsync(120, ona, other);
        await Assert.That(_server.ActiveId).IsEqualTo(copy);
        await Assert.That(_server.Routes.Keys).Contains(copy);

        await ona.Stop.RequestStopAsync();
        await PassMinutesAsync(10, ona, other);
        await Assert.That((await ona.Stop.UndoAsync()).Course.Success).IsTrue();
        await Assert.That(_server.ActiveId).IsEqualTo(copy);

        // For good now: both see it, and one deletes it.
        await ona.Stop.RequestStopAsync();
        await PassMinutesAsync(10, ona, other);
        await Assert.That(_server.Routes.Keys).Contains(copy);
        await PassMinutesAsync(1, ona, other);
        await Assert.That(_server.Routes.Keys).IsEquivalentTo(["r1"]);
    }

    [Test]
    public async Task A_Copy_Followed_For_A_Moment_Between_Two_Looks_Waits_Anew()
    {
        StoreCopy("copy");
        using var ona = await Plotter.OnAsync(_server, _time);
        await PassMinutesAsync(10, ona);
        _server.Follow("copy", 1);
        _server.Go(((double, double)?)null);

        await PassMinutesAsync(10, ona);

        await Assert.That(_server.Routes.Keys).Contains("copy");
    }

    [Test]
    public async Task Without_A_Link_Or_After_A_Sleep_The_Course_Is_Not_Known()
    {
        StoreCopy("copy");
        using var ona = await Plotter.OnAsync(_server, _time);
        await PassMinutesAsync(10, ona);
        ona.Client.Disconnect();
        await PassMinutesAsync(30, ona);
        ona.Client.Connect();
        await PassMinutesAsync(10, ona);
        await Assert.That(_server.Changes).IsEmpty();

        // The tablet sleeps: its timer fires once when it wakes.
        _time.Advance(TimeSpan.Zero);
        _time.AdjustTime(_time.GetUtcNow() + TimeSpan.FromHours(3));
        await PassMinutesAsync(10, ona);
        await Assert.That(_server.Changes).IsEmpty();
    }

    [Test]
    public async Task Once_The_App_Stops_It_Looks_No_More()
    {
        StoreCopy("copy");
        using var ona = await Plotter.OnAsync(_server, _time);
        await PassMinutesAsync(10, ona);

        await ona.Sweeper.StopAsync(CancellationToken.None);
        await PassMinutesAsync(30, ona);

        await Assert.That(_server.Changes).IsEmpty();
    }

    [Test]
    public async Task A_Look_That_Fails_Does_Not_End_The_Looking()
    {
        StoreCopy("copy");
        using var ona = await Plotter.OnAsync(_server, _time);
        bool failed = false;
        _server.Before = name => name is "GET route copy" && !failed && (failed = true)
            ? throw new InvalidOperationException("broken") : null;

        await PassMinutesAsync(11, ona);
        await Assert.That(failed && ona.Sweeper.Looking.IsCompletedSuccessfully).IsTrue();
        await Assert.That(_server.Changes).IsEmpty();

        await PassMinutesAsync(1, ona);
        await Assert.That(_server.Changes).IsEquivalentTo(["DELETE route copy"]);
    }

    [Test]
    public async Task A_Link_Lost_While_The_Server_Is_Asked_Starts_The_Wait_Anew()
    {
        StoreCopy("copy");
        using var ona = await Plotter.OnAsync(_server, _time);
        _server.Before = name =>
        {
            if (name is "GET route copy")
            {
                ona.Client.Disconnect();
                ona.Client.Connect();
            }
            return null;
        };

        await PassMinutesAsync(11, ona);

        await Assert.That(_server.Changes).IsEmpty();
    }

    public enum Doubt { Followed, NoCourse, NoAnswer, Kept }

    /// <summary>The server has the last word: the stream can have missed
    /// something.</summary>
    [Test]
    [Arguments(Doubt.Followed)]
    [Arguments(Doubt.NoCourse)]
    [Arguments(Doubt.NoAnswer)]
    [Arguments(Doubt.Kept)]
    public async Task The_Server_Is_Asked_Before_It_Is_Deleted(Doubt doubt)
    {
        StoreCopy("copy");
        using var ona = await Plotter.OnAsync(_server, _time);
        _server.Before = name => (doubt, name) switch
        {
            (Doubt.Followed, "GET course") => Ok("""{"activeRoute":{"href":"/resources/routes/copy","pointIndex":1}}"""),
            (Doubt.NoCourse, "GET course") => Ok("[]"),
            (Doubt.NoAnswer, "GET course") => throw new HttpRequestException("no link"),
            (Doubt.Kept, "GET route copy") => Ok(_server.Routes["r1"].ToJsonString()),
            _ => null,
        };

        await PassMinutesAsync(30, ona);

        await Assert.That(_server.Changes).IsEmpty();

        static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
    }

    /// <summary>On this plotter or another, while the server is asked for its
    /// course.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Copy_Kept_While_The_Server_Is_Asked_Stays(bool heard)
    {
        StoreCopy("copy");
        using var ona = await Plotter.OnAsync(_server, _time);
        Task? keeping = null;
        var looked = new TaskCompletionSource();
        _server.Before = name =>
        {
            if (name is not "GET course" || keeping is not null) return null;
            if (!heard) _server.Hold = held => held is "PUT route copy" ? looked.Task : Task.CompletedTask;
            keeping = ona.Store.UpdateRouteAsync("copy", RouteChanges.Keep);
            return null;
        };

        await PassMinutesAsync(11, ona);
        // Its request has not reached the server yet when the sweeper is done.
        await Assert.That(keeping!.IsCompleted).IsEqualTo(heard);
        looked.SetResult();
        await keeping;

        await Assert.That(_server.Changes).IsEquivalentTo(["PUT route copy"]);
    }

    /// <summary>The server alone tells that it is followed, and so again that
    /// it no longer is.</summary>
    [Test]
    public async Task A_Copy_The_Server_Says_Is_Followed_Waits_The_Ten_Minutes_Anew()
    {
        StoreCopy("copy");
        using var ona = await Plotter.OnAsync(_server, _time);
        _server.IsStreamBehind = true;
        _server.Follow("copy", 1);
        await PassMinutesAsync(11, ona);
        _server.Go(null);

        await PassMinutesAsync(10, ona);
        await Assert.That(_server.Changes).IsEmpty();

        await PassMinutesAsync(1, ona);
        await Assert.That(_server.Changes).IsEquivalentTo(["DELETE route copy"]);
    }

    [Test]
    public async Task A_Delete_The_Server_Fails_Is_Tried_Again_At_The_Next_Look()
    {
        StoreCopy("copy");
        using var ona = await Plotter.OnAsync(_server, _time);
        bool failed = false;
        _server.Before = name => name.StartsWith("DELETE") && !failed && (failed = true)
            ? new(HttpStatusCode.InternalServerError) : null;

        await PassMinutesAsync(11, ona);
        await Assert.That(_server.Changes).IsEmpty();
        await PassMinutesAsync(1, ona);

        await Assert.That(_server.Changes).IsEquivalentTo(["DELETE route copy"]);
    }

    /// <summary>Each would cost a request a minute.</summary>
    [Test]
    public async Task Neither_An_Ordinary_Route_Nor_The_Followed_Copy_Is_Asked_About()
    {
        StoreCopy("copy");
        _server.Follow("copy", 1);
        using var ona = await Plotter.OnAsync(_server, _time);
        List<string> asked = [];
        _server.Before = name =>
        {
            asked.Add(name);
            return null;
        };

        await PassMinutesAsync(30, ona);

        await Assert.That(asked).IsEmpty();
    }

    [Test]
    public async Task A_Login_Without_Write_Access_Asks_Once_Per_Connection()
    {
        StoreCopy("copy");
        using var ona = await Plotter.OnAsync(_server, _time);
        int asked = 0;
        _server.Before = name =>
        {
            if (!name.StartsWith("DELETE")) return null;
            asked++;
            return new(HttpStatusCode.Forbidden);
        };

        await PassMinutesAsync(60, ona);
        await Assert.That(asked).IsEqualTo(1);

        ona.Client.Disconnect();
        ona.Client.Connect();
        await PassMinutesAsync(11, ona);
        await Assert.That(asked).IsEqualTo(2);
    }

    /// <summary>Somebody renames it while it waits, unheard by this
    /// plotter.</summary>
    [Test]
    public async Task A_Copy_Renamed_In_Another_App_Is_Not_Deleted()
    {
        StoreCopy("copy");
        using var ona = await Plotter.OnAsync(_server, _time);
        await PassMinutesAsync(5, ona);
        _server.Routes["copy"]["name"] = "Tonight";

        await PassMinutesAsync(30, ona);

        await Assert.That(_server.Changes).IsEmpty();
    }

    /// <summary>What the helm keeps, edits or copies is theirs from then
    /// on.</summary>
    [Test]
    [Arguments("keep")]
    [Arguments("rename")]
    [Arguments("edit")]
    public async Task A_Copy_The_Helm_Took_Over_Is_An_Ordinary_Route(string how)
    {
        StoreCopy("copy");
        using var ona = await Plotter.OnAsync(_server, _time);
        double[][] was = [[47.0, 8.0], [47.1, 8.0]];
        var saved = await ona.Store.UpdateRouteAsync("copy", how switch
        {
            "keep" => RouteChanges.Keep,
            "rename" => new(null, null, [], "Mine"),
            _ => new([.. was, [47.2, 8.0]], null, [was]),
        });
        await Assert.That(saved.Success).IsTrue();
        await Assert.That(_server.Routes["copy"]["feature"]!["properties"]!.AsObject().Select(p => p.Key))
            .DoesNotContain("onaPlotter");

        await PassMinutesAsync(30, ona);
        await Assert.That(_server.Routes.Keys).Contains("copy");
    }

    [Test]
    public async Task A_Copy_Of_A_Temporary_Route_The_Helm_Saves_Is_No_Temporary_Route()
    {
        StoreCopy("copy");
        // Freeboard deletes what carries its own mark.
        var both = _server.Routes["copy"].DeepClone();
        both["feature"]!["properties"]!["temporary"] = new JsonObject();
        _server.Change("copy", both);
        using var ona = await Plotter.OnAsync(_server, _time);

        await ona.Store.CreateRouteAsync("mine", "Mine", [[47.0, 8.0], [47.1, 8.0]], copyOf: ona.Store.GetRoute("copy"));

        await Assert.That(_server.Routes["mine"]["feature"]!["properties"]!.AsObject().Select(p => p.Key))
            .DoesNotContain(k => k is "temporary" or "onaPlotter");
    }

    /// <summary>Freeboard would delete it a day later, with the helm's
    /// work.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Temporary_Route_Of_Freeboards_The_Helm_Edits_Is_An_Ordinary_One(bool rename)
    {
        _server.Store("freeboards", new JsonObject { ["temporary"] = new JsonObject(), ["color"] = "red" }, 47.0, 47.1);
        using var ona = await Plotter.OnAsync(_server, _time);
        double[][] was = [[47.0, 8.0], [47.1, 8.0]];

        await ona.Store.UpdateRouteAsync("freeboards", rename
            ? new(null, null, [], "Mine")
            : new([.. was, [47.2, 8.0]], null, [was]));

        await Assert.That(_server.Routes["freeboards"]["feature"]!["properties"]!.AsObject().Select(p => p.Key))
            .DoesNotContain("temporary").And.Contains("color");
    }
}
