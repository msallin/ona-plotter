using OnaPlotter.Services.Mob;

namespace OnaPlotter.Tests.Services.Mob;

/// <summary>
/// Random runs of raising and cancelling MOBs, here and on another plotter,
/// while the stream and the requests drop and return, together or apart,
/// requests fail, wait or lose their answer, storage fails, the page reloads
/// and the server restarts. Some servers only have the MOB endpoint, some
/// clear nothing, some pages have storage that hangs or a part that fails at
/// every alarm. Two plugins raise at one path, a named one or
/// <c>notifications.mob</c>, and the list has the MOBs of other vessels. A
/// MOB nobody cancelled shows at every step, one cancelled here or of
/// another vessel does not, and once the link works the server, the alarms and the
/// chart pins agree. ONA_FUZZ_SEEDS sets the number of runs.
/// </summary>
public class MobServiceFuzzTests
{
    private static readonly int Runs =
        int.TryParse(Environment.GetEnvironmentVariable("ONA_FUZZ_SEEDS"), out int runs) && runs > 0 ? runs : 200;
    private const int StepsPerRun = 60;
    private static readonly string[] Verbs = ["POST", "DELETE", "LIST", "PIN", "REPIN", "UNPIN", "GETPIN", "STATE"];
    private static readonly int?[] FailureStatuses = [null, 401, 500, 503];

    private sealed class Mob(string message, bool ownWithFix)
    {
        public string Message { get; } = message;
        public bool OwnWithFix { get; } = ownWithFix;
        /// <summary>Raised here, or has been shown here.</summary>
        public bool Known { get; set; }
        public bool CancelledHere { get; set; }
        public bool Cancelled { get; set; }
        /// <summary>The server forgot it in a restart.</summary>
        public bool Forgotten { get; set; }
        /// <summary>The plugin that raised it, which alone can clear
        /// it.</summary>
        public string? Plugin { get; init; }
        public bool FromPlugin => Plugin is not null;
        public bool EndedByPlugin { get; set; }
        /// <summary>May show or not: raised or cleared elsewhere, which the
        /// server forgot before the helm heard of it, or one the server did
        /// not let be cleared here that a reload or, at a plugin's path, the
        /// link brought back, or a plugin's that was followed by its
        /// next.</summary>
        public bool Open { get; set; }
    }

    [Test]
    public async Task Every_Mob_Ends_Up_On_The_Server_And_On_The_Helm_As_It_Was_Left()
    {
        for (int seed = 1; seed <= Runs; seed++)
        {
            var steps = new List<string>();
            string? problem;
            try { problem = Run(new Random(seed), steps); }
            catch (Exception ex) { problem = ex.ToString(); }
            if (problem is not null)
                Assert.Fail($"seed {seed}: {problem}\n{string.Join("\n", steps)}");
        }
        await Task.CompletedTask;
    }

    private static string? Run(Random random, List<string> steps)
    {
        using var boat = new MobBoat
        {
            MobEndpointOnly = random.Next(4) == 0,
            ClearsNothing = random.Next(10) == 0,
            SubscriberThrows = random.Next(8) == 0,
            PluginTail = random.Next(2) == 0 ? MobBoat.Bare : "beacon",
            LateHello = random.Next(4) == 0,
        };
        boat.Disk.Hanging = random.Next(10) == 0;
        steps.Add($"plugins at {boat.PluginTail}, late hello {boat.LateHello}, MOB endpoint only {boat.MobEndpointOnly}, clears nothing {boat.ClearsNothing}, subscriber throws {boat.SubscriberThrows}, storage hangs {boat.Disk.Hanging}");
        var mobs = new List<Mob>();
        var calls = new List<Task>();
        if (random.Next(2) == 0) boat.Connect();

        for (int i = 0; i < StepsPerRun; i++)
        {
            steps.Add(Step(boat, mobs, calls, random));
            if (CheckHelm(boat, mobs) is { } wrong) return wrong;
        }

        if (!boat.LinkUp) LinkChanged(boat, mobs);
        boat.Settle();
        steps.Add("settle");
        if (calls.Find(c => !c.IsCompletedSuccessfully) is { } call) return $"a call did not finish: {call.Exception}";
        if (boat.RanOffThread) return "a request was sent beside the test, on another thread";
        return CheckHelm(boat, mobs) ?? CheckSettled(boat, mobs);
    }

    private static string Step(MobBoat boat, List<Mob> mobs, List<Task> calls, Random random)
    {
        switch (random.Next(30))
        {
            case 0 or 1:
            {
                bool fix = random.Next(4) > 0;
                var mob = new Mob($"own{mobs.Count}", fix) { Known = true };
                mobs.Add(mob);
                calls.Add(boat.Service.RaiseAsync(mob.Message, fix ? 54.5 : null, fix ? 10.2 : null));
                return $"raise {mob.Message}";
            }
            case 2:
            {
                var mob = new Mob($"other{mobs.Count}", false);
                mobs.Add(mob);
                boat.RaiseElsewhere(mob.Message);
                return $"raised elsewhere {mob.Message}";
            }
            case 3 or 4:
            {
                var shown = boat.Store.Active.Where(n => n.Path.StartsWith("notifications.mob", StringComparison.Ordinal))
                    .OrderBy(n => n.Message).ToArray();
                if (shown.Length == 0) return "-";
                var entry = shown[random.Next(shown.Length)];
                CancelHere(boat, mobs, [entry.Message]);
                calls.Add(boat.Service.ClearAsync(MobPath.KeyOf(entry.Path)));
                return $"clear {entry.Message}";
            }
            case 5 when random.Next(2) == 0:
                CancelHere(boat, mobs, boat.ShownMobs);
                calls.Add(boat.Service.ClearAllAsync());
                return "clear all";
            case 6:
            {
                // Where the server clears nothing, only the plugin ends its own.
                var active = boat.ServerMobs.Where(m => !boat.ClearsNothing || m.Tail == boat.PluginTail).ToArray();
                if (active.Length == 0) return "-";
                var (id, message) = active[random.Next(active.Length)];
                var mob = mobs.Find(m => m.Message == message)!;
                mob.Cancelled = true;
                mob.EndedByPlugin = mob.FromPlugin;
                boat.ClearElsewhere(id, mob.Plugin);
                return $"cleared elsewhere {message}";
            }
            case 7 or 8:
                LinkChanged(boat, mobs);
                boat.Drop(r => Answer(boat, r, random));
                return "link down";
            case 9 or 10 or 11:
                boat.Connect();
                LinkChanged(boat, mobs);
                return "link up";
            case 12:
                boat.HoldRequests = !boat.HoldRequests;
                return $"hold requests {boat.HoldRequests}";
            case 13 or 14 or 15:
            {
                if (boat.InFlight.Count == 0) return "-";
                var request = boat.InFlight[random.Next(boat.InFlight.Count)];
                var outcome = Answer(boat, request, random);
                request.Complete(outcome);
                return $"answer {request.Verb} {request.Id} {outcome}";
            }
            case 16:
            {
                var verb = Verbs[random.Next(Verbs.Length)];
                if (!boat.FailingVerbs.Remove(verb)) boat.FailingVerbs.Add(verb);
                boat.FailureStatus = FailureStatuses[random.Next(FailureStatuses.Length)];
                return $"toggle failing {verb}, status {boat.FailureStatus}";
            }
            case 17:
                boat.Disk.Failing = !boat.Disk.Failing;
                return $"storage failing {boat.Disk.Failing}";
            case 18:
                if (boat.Disk.Slow) boat.Disk.ReleaseAll();
                else boat.Disk.Slow = true;
                return $"storage slow {boat.Disk.Slow}";
            case 19:
                boat.Disk.ReleaseAll();
                // What was never written cannot come back.
                if (!boat.Disk.UpToDate) return "storage slow False";
                boat.Reload(r => CanLoseAnswer(boat, r) && random.Next(2) == 0);
                foreach (var mob in mobs) mob.Open |= mob.CancelledHere && (mob.FromPlugin || boat.ClearsNothing);
                return "reload";
            case 20:
                boat.RepeatStream();
                return "stream repeats";
            case 21:
                boat.DeliverStream();
                return "stream";
            case 22:
                boat.DeliverNext();
                return "one delta";
            case 23 when random.Next(3) == 0:
                LinkChanged(boat, mobs);
                boat.RestartServer();
                foreach (var mob in mobs)
                {
                    mob.Forgotten = true;
                    mob.Open |= !mob.Known || mob.EndedByPlugin || mob is { Cancelled: true, CancelledHere: false };
                }
                return "server restarts";
            case 24:
            {
                // It takes the place of the plugin's last one, ended or not.
                var plugin = random.Next(2) == 0 ? "beacon" : "tag";
                foreach (var last in mobs.Where(m => m.Plugin == plugin)) last.Open = last.Cancelled = last.EndedByPlugin = true;
                var mob = new Mob($"plugin{mobs.Count}", false) { Plugin = plugin };
                mobs.Add(mob);
                boat.RaiseFromPlugin(mob.Message, plugin);
                return $"raised by the plugin {plugin} {mob.Message}";
            }
            case 25:
                if (boat.HttpUp) boat.DropHttp(r => Answer(boat, r, random));
                else boat.RestoreHttp();
                return $"requests get through {boat.HttpUp}";
            case 28:
                boat.RaiseOnOtherVessel("other vessel");
                return "raised on another vessel";
            case 27:
                boat.RequestsThrow = !boat.RequestsThrow && random.Next(3) == 0;
                return $"requests throw {boat.RequestsThrow}";
            case 26:
                LinkChanged(boat, mobs);
                boat.DropStream();
                return "stream down";
            default:
                var wait = TimeSpan.FromSeconds(random.Next(1, 40));
                boat.Clock.Advance(wait);
                return $"wait {wait}";
        }
    }

    /// <summary>Told before the stream goes, with what is still on it: the
    /// helm may be left with the plugin's last MOB.</summary>
    private static void LinkChanged(MobBoat boat, List<Mob> mobs)
    {
        foreach (var mob in mobs) mob.Open |= mob.FromPlugin && (mob.CancelledHere || boat.StreamBacklog > 0);
    }

    private static MobBoat.Outcome Answer(MobBoat boat, MobBoat.Request request, Random random) => random.Next(4) switch
    {
        0 => MobBoat.Outcome.Fail,
        1 => CanLoseAnswer(boat, request) ? MobBoat.Outcome.AnswerLost : MobBoat.Outcome.Fail,
        _ => MobBoat.Outcome.Ok,
    };

    /// <summary>A raise that landed without the page learning its path is
    /// out of reach where the server names it. The HTTP client gives up well
    /// before a request may still land.</summary>
    private static bool CanLoseAnswer(MobBoat boat, MobBoat.Request request) =>
        request.Verb != "POST"
        || (!boat.MobEndpointOnly && boat.Clock.GetUtcNow() - request.SentAt < MobService.PostLandBound);

    private static void CancelHere(MobBoat boat, List<Mob> mobs, IEnumerable<string?> messages)
    {
        foreach (var message in messages.ToArray())
        {
            var mob = mobs.Find(m => m.Message == message)!;
            mob.Cancelled = mob.CancelledHere = true;
            // The end of the plugin's last one may still be on the stream,
            // and ends this cancel too.
            mob.Open |= mob.FromPlugin && boat.StreamBacklog > 0;
        }
    }

    private static string? CheckHelm(MobBoat boat, List<Mob> mobs)
    {
        var shown = boat.ShownMobs.ToHashSet();
        if (shown.Contains("other vessel")) return "another vessel's MOB shows";
        foreach (var mob in mobs)
        {
            bool shows = shown.Contains(mob.Message);
            mob.Known |= shows;
            if (mob.Open) continue;
            // The list may be ahead of the stream, which then still brings the
            // plugin's last MOB before this one.
            if (mob.FromPlugin && boat.StreamBacklog > 0) continue;
            if (mob.Known && !mob.Cancelled && !shows) return $"{mob.Message} does not show";
            // What ends it comes with the link.
            if (mob.EndedByPlugin && !boat.LinkUp) continue;
            // Where the server names the path, the echo of a raise cannot be
            // told from another plotter's MOB until the answer is here.
            if (mob.CancelledHere && shows
                && !(boat.MobEndpointOnly && boat.InFlight.Exists(r => r.Verb == "POST" && r.Id == mob.Message))) return $"{mob.Message} shows again";
        }
        return null;
    }

    private static string? CheckSettled(MobBoat boat, List<Mob> mobs)
    {
        static string List(IEnumerable<string> messages) => string.Join(",", messages.Order());
        Mob Of(string? message) => mobs.Find(m => m.Message == message)!;

        // Cleared elsewhere while the page did not know whether its raise had
        // landed, and raised again as the server did not tell: up, unless the
        // page heard of the clear in time. Either way for the whole boat.
        foreach (var again in mobs.Where(m => m is { Cancelled: true, CancelledHere: false, Open: false }
            && boat.WasRaisedAfterClear(m.Message) && boat.WasLeftInTheDark(m.Message)))
        {
            if (boat.ShownMobs.Contains(again.Message) != boat.ServerMobs.Any(m => m.Message == again.Message))
                return $"{again.Message} is up on the server or at the helm, not both";
            again.Forgotten = again.Open = true;
        }

        // What the server did not let be cleared is there, unless it never
        // got it.
        if (boat.ClearsNothing)
            foreach (var mob in mobs) mob.Forgotten |= mob is { CancelledHere: true, FromPlugin: false };

        // A cancelled plugin MOB stays on the server; a forgotten one is
        // there if its raise was repeated.
        var expected = List(mobs.Where(m => !m.Forgotten && (m.FromPlugin ? !m.EndedByPlugin : !m.Cancelled)).Select(m => m.Message));
        var server = List(boat.ServerMobs.Select(m => m.Message).Where(m => !Of(m).Forgotten));
        if (server != expected) return $"server has [{server}], expected [{expected}]";
        if (boat.ServerMobs.FirstOrDefault(m => Of(m.Message) is { Cancelled: true, FromPlugin: false, Open: false } mob
            && !(boat.ClearsNothing && mob.CancelledHere)).Message is { } left)
            return $"server still has {left}";
        expected = List(mobs.Where(m => m is { Cancelled: false, Open: false }).Select(m => m.Message));
        var shown = List(boat.ShownMobs.Where(m => !Of(m).Open));
        if (shown != expected) return $"helm sees [{shown}], expected [{expected}]";

        // A pin names the path its MOB was raised at.
        var pinned = List(mobs.Where(m => m is { Cancelled: false, OwnWithFix: true }).Select(m => m.Message));
        var pins = List(boat.ServerPins.Where(p => p.IsMobActive).Select(p => boat.RaisedAt(p.MobAlarmId) ?? "?").Where(m => m == "?" || !Of(m).Open));
        return pins == pinned ? null : $"active pins for [{pins}], expected [{pinned}]";
    }
}
