using System.Globalization;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Ais;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Map.Ais;

/// <summary>
/// Seeded random update streams through <see cref="AisScene"/>: full
/// snapshots, deltas on the right and wrong base, unknown vessels with
/// and without identity, repeated and removed-then-listed contexts, trail
/// replacements, appends and over-long or negative trims, antimeridian
/// positions, malformed entries and removals scattered through deltas and
/// snapshots, and the odd update without its arrays. After every step:
/// <list type="number">
/// <item>while no malformed entry has come since the last accepted full
/// snapshot, the scene equals a fresh scene fed that snapshot and the
/// deltas accepted since (all of which it must accept again): its state
/// depends on the protocol, not on its history of slots, ring wraps or
/// refusals;</item>
/// <item>it equals an independent reference, a direct port of
/// <c>aisLayer.js</c> <c>updateAisTargets</c> and <c>applyTrailUpdate</c>
/// over a dictionary (applied to a copy so a refusal changes nothing)
/// that skips a malformed entry and keeps the vessel's last good state,
/// and refuses exactly what the reference refuses: malformed entries never
/// block the good ones;</item>
/// <item>a layer that mirrors the scene only through
/// <see cref="AisScene.TakeChanges"/> holds what the scene holds: every
/// difference was reported under the right flag, and a slot that was not
/// reported did not change.</item>
/// </list>
/// </summary>
public class AisSceneFuzzTests
{
    private const int Steps = 500;
    private const int Pool = 10;

    private static readonly string[] Contexts =
        [.. Enumerable.Range(0, Pool).Select(i => $"vessels.urn:mrn:imo:mmsi:{211000000 + i}")];

    private static readonly AisVesselStatic[] Identities =
    [
        AisPayloads.Identity("Alma"),
        AisPayloads.Identity("Bodil", radar: true),
        AisPayloads.Identity("SART 1", sart: "SART"),
        AisPayloads.Identity("Alma") with { ShipColor = "#ef4444" },
        AisPayloads.Identity("Alma") with { DisplayName = null },
        AisPayloads.Identity("Cleo", title: "Cleo (V7A)"),
        AisPayloads.Identity("Alma") with { GlyphCategory = "sail" },
        AisPayloads.Identity("Alma") with { Subtitle = "MMSI 211000001 · Sailing" },
    ];

    [Test]
    [Arguments(1)]
    [Arguments(42)]
    [Arguments(0x5EA)]
    [Arguments(0xA15)]
    [Arguments(20261220)]
    [Arguments(int.MaxValue)]
    public async Task RandomStreams_KeepTheSceneEqualToItsProtocolState(int seed)
    {
        // The checks run synchronously and fail through Require: thousands
        // of awaited assertions per stream would cost more than the scene.
        var rng = new Random(seed);
        var scene = AisPayloads.NewScene();
        var reference = new Reference();
        var mirror = new Dictionary<int, Mirrored>();
        var log = new List<AisUpdatePayload>();
        bool logClean = false;
        int seq = 0;
        var counts = new Dictionary<string, int>();
        void Count(string what) => counts[what] = counts.GetValueOrDefault(what) + 1;

        for (int step = 0; step < Steps; step++)
        {
            string where = $"seed {seed}, step {step}";
            var update = NextUpdate(rng, reference, ++seq);

            if (update.Vessels is null)
            {
                var before = Capture(scene);
                bool threw = false;
                try
                {
                    scene.Apply(update);
                }
                catch (ArgumentException)
                {
                    threw = true;
                }
                Require(threw, $"{where}: an update without its arrays did not throw");
                Require(scene.HeldSeq == AisScene.NoSequence, $"{where}: kept its sequence after an update without its arrays");
                RequireSame(Capture(scene), before, $"{where}: an update without its arrays changed the scene");
                reference.Drop();
                Count("structural");
            }
            else
            {
                long malformedBefore = scene.MalformedEntries;
                var expected = reference.Apply(update, out int skipped);
                var result = scene.Apply(update);
                Require(result == expected, $"{where}: {result}, the reference says {expected}");
                Require(scene.HeldSeq == reference.HeldSeq, $"{where}: holds {scene.HeldSeq}, the reference {reference.HeldSeq}");
                long counted = scene.MalformedEntries - malformedBefore;
                Require(counted == skipped,
                    $"{where}: counted {counted} malformed entries, the reference skipped {skipped}");
                Count(result == AisUpdateResult.Accepted ? (update.IsFull ? "full" : "delta") : result.ToString());
                if (result == AisUpdateResult.Accepted)
                {
                    if (skipped > 0) Count("malformed");
                    if (update.IsFull)
                    {
                        log.Clear();
                        logClean = true;
                    }
                    log.Add(update);
                    if (skipped > 0) logClean = false;
                }
            }

            var state = Capture(scene);

            // 1. Equal to the state rebuilt from the protocol, while that
            // protocol state is what the scene shows (a skipped entry keeps
            // the vessel's state from before the snapshot).
            if (logClean && log.Count > 0 && log[0].IsFull)
            {
                var rebuilt = AisPayloads.NewScene();
                foreach (var accepted in log)
                {
                    Require(rebuilt.Apply(accepted) == AisUpdateResult.Accepted, $"{where}: the rebuild refused seq {accepted.Seq}");
                }
                RequireSame(state, Capture(rebuilt), $"{where}: differs from the rebuilt protocol state");
            }

            // 2. Equal to the reference renderer.
            RequireSame(state, reference.Expected(), $"{where}: differs from the reference");

            // 3. A layer fed only the change log holds the same picture.
            if (rng.NextDouble() < 0.6) CheckMirror(scene, mirror, where);
        }

        CheckMirror(scene, mirror, $"seed {seed}, end");
        // The stream must have exercised every path, or the invariants
        // above prove little.
        foreach (var path in new[] { "full", "delta", nameof(AisUpdateResult.StaleBase), nameof(AisUpdateResult.UnknownVessel), "malformed" })
        {
            await Assert.That(counts.GetValueOrDefault(path)).IsGreaterThan(5).Because($"seed {seed}: {path} path");
        }
        await Assert.That(counts.GetValueOrDefault("structural")).IsGreaterThan(0).Because($"seed {seed}: structural path");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>Fails unless both hold the same vessels in the same state;
    /// the message lists both in full.</summary>
    private static void RequireSame(SortedDictionary<string, VesselState> actual,
        SortedDictionary<string, VesselState> expected, string message)
    {
        bool same = actual.Count == expected.Count
            && actual.All(kv => expected.TryGetValue(kv.Key, out var e) && Same(kv.Value, e));
        if (!same) throw new InvalidOperationException($"{message}\nactual:\n{Describe(actual)}\nexpected:\n{Describe(expected)}");
    }

    // Every field by value, the identity and payload records by reference.
    private static bool Same(VesselState a, VesselState b) =>
        Differences(a, b) == AisSceneChange.None && ReferenceEquals(a.Static, b.Static);

    // --- the stream ------------------------------------------------------

    private static AisUpdatePayload NextUpdate(Random rng, Reference reference, int seq)
    {
        double roll = rng.NextDouble();
        // An update without its arrays, rarely.
        if (roll > 0.99) return new AisUpdatePayload(seq, reference.HeldSeq, AisPayloads.NowUtc, null!, []);
        // After a refusal the controller answers with a snapshot; the
        // stream does so too, most of the time.
        bool lost = reference.HeldSeq == AisScene.NoSequence;
        if (roll < (lost ? 0.6 : 0.15))
        {
            // A full snapshot as the controller sends it: identity and the
            // whole trail on every entry, now and then a repeated context.
            int n = rng.Next(0, 7);
            var vessels = new AisVesselPayload[n];
            for (int i = 0; i < n; i++)
            {
                vessels[i] = Spoil(rng, RandomVessel(rng, Contexts[rng.Next(Pool)]) with
                {
                    Static = Identities[rng.Next(Identities.Length)],
                    Trail = RandomTrail(rng, rng.Next(0, 24)),
                });
            }
            return new AisUpdatePayload(seq, AisUpdatePayload.FullSnapshot, AisPayloads.NowUtc, vessels, []);
        }

        // A delta on a stale base now and then. Base -1 would make it a
        // snapshot, which the controller only sends whole (identity and
        // trail on every entry), so a delta never carries it.
        int baseSeq = roll < 0.22 ? reference.HeldSeq - 1 - rng.Next(3) : reference.HeldSeq;
        if (baseSeq == AisUpdatePayload.FullSnapshot) baseSeq = -2;
        int count = rng.Next(0, 6);
        var entries = new AisVesselPayload[count];
        for (int i = 0; i < count; i++)
        {
            string context = Contexts[rng.Next(Pool)];
            var v = RandomVessel(rng, context);
            // Mostly the identity a new vessel needs; sometimes forgotten,
            // which the scene must refuse; sometimes resent or changed.
            bool held = reference.Holds(context);
            if ((!held && rng.NextDouble() < 0.93) || (held && rng.NextDouble() < 0.2))
                v = v with { Static = Identities[rng.Next(Identities.Length)] };
            double trail = rng.NextDouble();
            if (trail < 0.08) v = v with { Trail = RandomTrail(rng, rng.Next(0, 24)) };
            else if (trail < 0.8)
            {
                v = v with
                {
                    TrailAppend = rng.NextDouble() < 0.7 ? RandomTrail(rng, rng.Next(0, 6), odd: rng.NextDouble() < 0.1) : null,
                    TrailTrim = rng.NextDouble() < 0.05 ? -rng.Next(1, 3) : rng.Next(0, 8),
                };
            }
            entries[i] = Spoil(rng, v);
        }
        var removed = new string[rng.NextDouble() < 0.3 ? rng.Next(1, 3) : 0];
        for (int i = 0; i < removed.Length; i++) removed[i] = rng.NextDouble() < 0.05 ? null! : Contexts[rng.Next(Pool)];
        return new AisUpdatePayload(seq, baseSeq, AisPayloads.NowUtc, entries, removed);
    }

    /// <summary>One entry in twenty-five made unusable in one of the ways a
    /// sender bug could: no entry, no context, an undefined enum, an unknown
    /// band, a non-finite position or a non-finite trail point.</summary>
    private static AisVesselPayload Spoil(Random rng, AisVesselPayload v)
    {
        if (rng.NextDouble() >= 0.04) return v;
        return rng.Next(8) switch
        {
            0 => null!,
            1 => v with { Context = null! },
            2 => v with { MarkerTone = (AisTone)42 },
            3 => v with { CpaOverlay = (AisCpaOverlay)9 },
            4 => v with { CpaThreat = "imminent" },
            5 => v with { Lat = double.NaN },
            6 => v with { Lon = double.NegativeInfinity },
            _ => v with { Trail = null, TrailAppend = [54, double.NaN] },
        };
    }

    /// <summary>The reference's own test for an entry the scene must skip
    /// (given a context): written out, not shared with the scene.</summary>
    private static bool Unusable(AisVesselPayload v)
    {
        if (!Enum.IsDefined(v.MarkerTone) || !Enum.IsDefined(v.VectorTone) || !Enum.IsDefined(v.CpaOverlay)) return true;
        if (v.CpaThreat is not ("none" or "warn" or "alarm")) return true;
        if (!double.IsFinite(v.Lat) || !double.IsFinite(v.Lon)) return true;
        var trail = v.Trail ?? v.TrailAppend;
        return trail is not null && trail.Take(trail.Length / 2 * 2).Any(x => !double.IsFinite(x));
    }

    private static AisVesselPayload RandomVessel(Random rng, string context)
    {
        // Around the antimeridian one time in five.
        double lon = rng.NextDouble() < 0.2 ? (rng.NextDouble() < 0.5 ? 179.99 : -179.99) + rng.NextDouble() * 0.005
            : 10 + rng.NextDouble();
        double lat = 54 + rng.NextDouble() * 0.5;
        var overlay = (AisCpaOverlay)rng.Next(3);
        // Now and then an extra the scene cannot draw, which it leaves out
        // for that vessel only.
        bool odd = rng.NextDouble() < 0.05;
        var v = new AisVesselPayload
        {
            Context = context,
            Lat = Math.Round(lat, 3),
            Lon = Math.Round(lon, 3),
            RotationRad = rng.NextDouble() < 0.2 ? null : odd ? double.NaN : Math.Round(rng.NextDouble() * 6, 1),
            MarkerTone = (AisTone)rng.Next(4),
            VectorTone = (AisTone)rng.Next(4),
            Pulse = rng.NextDouble() < 0.2,
            Opacity = rng.NextDouble() < 0.5 ? null : odd ? "1.5"
                : (rng.Next(25, 101) / 100.0).ToString("F2", CultureInfo.InvariantCulture),
            Label = rng.NextDouble() < 0.7 ? AisLabel.Declutter : AisLabel.Hidden,
            VectorEndLat = rng.NextDouble() < 0.6 ? lat + 0.01 : null,
            VectorEndLon = rng.NextDouble() < 0.6 ? (odd ? double.NaN : lon + 0.01) : null,
            // The band is the controller's and need not match the overlay
            // (a plugin alarm without an own fix has none).
            CpaThreat = rng.Next(3) switch { 0 => "none", 1 => "warn", _ => "alarm" },
            CpaOverlay = overlay,
            SogKn = rng.Next(0, 3),
        };
        if (rng.NextDouble() < 0.1) v = v with { CpaNm = rng.Next(0, 3) / 10.0 };
        if (overlay == AisCpaOverlay.None) return v;
        // Few distinct values, so a point often repeats while another
        // field changes.
        return v with
        {
            CpaNm = rng.NextDouble() < 0.9 ? rng.Next(0, 3) / 10.0 : null,
            TcpaMin = rng.Next(1, 4),
            CpaPointLat = odd ? null : 54 + rng.Next(3) * 0.01,
            CpaPointLon = 11 + rng.Next(3) * 0.01,
            OwnCpaPointLat = rng.NextDouble() < 0.7 ? 54.1 + rng.Next(3) * 0.01 : null,
            OwnCpaPointLon = rng.NextDouble() < 0.9 ? 11.1 + rng.Next(3) * 0.01 : null,
        };
    }

    private static double[] RandomTrail(Random rng, int points, bool odd = false)
    {
        var flat = new double[points * 2 + (odd ? 1 : 0)];
        for (int i = 0; i < flat.Length; i++) flat[i] = Math.Round(i % 2 == 0 ? 54 + rng.NextDouble() : 10 + rng.NextDouble(), 2);
        return flat;
    }

    // --- the reference renderer --------------------------------------------

    /// <summary>
    /// <c>updateAisTargets</c> and <c>applyTrailUpdate</c> over a
    /// dictionary, applied to a copy that replaces the held state only
    /// when the update is accepted.
    /// </summary>
    private sealed class Reference
    {
        private Dictionary<string, Held> _held = new(StringComparer.Ordinal);

        public int HeldSeq { get; private set; } = AisScene.NoSequence;

        public bool Holds(string context) => _held.ContainsKey(context);

        public void Drop() => HeldSeq = AisScene.NoSequence;

        /// <param name="skipped">Entries and removals skipped as malformed.</param>
        public AisUpdateResult Apply(AisUpdatePayload update, out int skipped)
        {
            skipped = 0;
            if (update.BaseSeq != AisUpdatePayload.FullSnapshot && update.BaseSeq != HeldSeq)
            {
                HeldSeq = AisScene.NoSequence;
                return AisUpdateResult.StaleBase;
            }
            var next = _held.ToDictionary(kv => kv.Key, kv => kv.Value.Copy(), StringComparer.Ordinal);
            if (update.IsFull)
            {
                // Every entry that names a vessel lists it, skipped or not.
                var listed = update.Vessels.Where(v => v?.Context is not null).Select(v => v.Context).ToHashSet(StringComparer.Ordinal);
                foreach (var context in next.Keys.Where(c => !listed.Contains(c)).ToList()) next.Remove(context);
            }
            foreach (var context in update.Removed)
            {
                if (context is null) skipped++;
                else next.Remove(context);
            }
            var spoiled = new HashSet<string>(StringComparer.Ordinal);
            foreach (var v in update.Vessels)
            {
                if (v?.Context is null)
                {
                    skipped++;
                    continue;
                }
                bool known = next.TryGetValue(v.Context, out var held);
                if (!known && v.Static is null)
                {
                    // Refused; a skipped entry that would have created the
                    // vessel is the cause, and counts.
                    skipped = spoiled.Contains(v.Context) ? 1 : 0;
                    HeldSeq = AisScene.NoSequence;
                    return AisUpdateResult.UnknownVessel;
                }
                if (Unusable(v))
                {
                    skipped++;
                    spoiled.Add(v.Context);
                    continue;
                }
                if (!known)
                {
                    held = new Held();
                    next[v.Context] = held;
                }
                if (held is null) throw new InvalidOperationException("unreachable: a known vessel has its record");
                if (v.Static is not null) held.Static = v.Static;
                held.Payload = v;
                if (v.Trail is not null)
                {
                    held.Trail = Pairs(v.Trail);
                    held.First = 0;
                }
                else
                {
                    if (v.TrailTrim > 0)
                    {
                        int n = Math.Min(v.TrailTrim, held.Trail.Count);
                        held.Trail.RemoveRange(0, n);
                        held.First += n;
                    }
                    if (v.TrailAppend is not null) held.Trail.AddRange(Pairs(v.TrailAppend));
                }
            }
            _held = next;
            // Anything skipped is lost to the delta stream: resync.
            HeldSeq = skipped > 0 ? AisScene.NoSequence : update.Seq;
            return AisUpdateResult.Accepted;
        }

        private static List<(double Lat, double Lon)> Pairs(double[] flat)
        {
            var list = new List<(double, double)>();
            for (int i = 0; i + 1 < flat.Length; i += 2) list.Add((flat[i], flat[i + 1]));
            return list;
        }

        /// <summary>What the scene must hold, derived from the payloads.</summary>
        public SortedDictionary<string, VesselState> Expected()
        {
            var state = new SortedDictionary<string, VesselState>(StringComparer.Ordinal);
            foreach (var (context, held) in _held)
            {
                var p = held.Payload;
                static bool Usable(double? a, double? b) => a is double x && b is double y && double.IsFinite(x) && double.IsFinite(y);
                bool vector = Usable(p.VectorEndLat, p.VectorEndLon);
                bool cpa = p.CpaOverlay != AisCpaOverlay.None && Usable(p.CpaPointLat, p.CpaPointLon);
                bool own = cpa && Usable(p.OwnCpaPointLat, p.OwnCpaPointLon);
                float opacity = p.Opacity is null ? 1f : float.Parse(p.Opacity, CultureInfo.InvariantCulture);
                state[context] = new VesselState(
                    Projection.ToWorld(p.Lat, p.Lon),
                    p.RotationRad is double r && double.IsFinite(r) ? r : double.NaN,
                    p.MarkerTone, p.VectorTone, p.Pulse,
                    opacity is >= 0f and <= 1f ? opacity : 1f,
                    p.Label,
                    vector, vector ? Projection.ToWorld(p.VectorEndLat!.Value, p.VectorEndLon!.Value) : default,
                    p.CpaThreat switch { "warn" => AisCpaBand.Warn, "alarm" => AisCpaBand.Alarm, _ => AisCpaBand.None },
                    cpa ? p.CpaOverlay : AisCpaOverlay.None,
                    cpa ? Projection.ToWorld(p.CpaPointLat!.Value, p.CpaPointLon!.Value) : default,
                    own, own ? Projection.ToWorld(p.OwnCpaPointLat!.Value, p.OwnCpaPointLon!.Value) : default,
                    held.Static, p,
                    held.First, [.. held.Trail.Select(t => Projection.ToWorld(t.Lat, t.Lon))]);
            }
            return state;
        }

        private sealed class Held
        {
            public AisVesselStatic Static = null!;
            public AisVesselPayload Payload = null!;
            public List<(double Lat, double Lon)> Trail = [];
            public long First;

            public Held Copy() => new() { Static = Static, Payload = Payload, Trail = [.. Trail], First = First };
        }
    }

    // --- scene state -----------------------------------------------------

    /// <summary>Everything the scene holds for one vessel.</summary>
    private sealed record VesselState(
        WorldPoint Position, double Rotation, AisTone MarkerTone, AisTone VectorTone, bool Pulse, float Opacity,
        AisLabel Label, bool HasVector, WorldPoint VectorEnd, AisCpaBand Band, AisCpaOverlay Overlay, WorldPoint CpaPoint,
        bool HasOwnCpaPoint, WorldPoint OwnCpaPoint, AisVesselStatic Static, AisVesselPayload Payload,
        long TrailFirst, WorldPoint[] Trail);

    private static VesselState StateOf(AisScene scene, int slot) => new(
        scene.Positions[slot], scene.Rotations[slot], scene.MarkerTones[slot], scene.VectorTones[slot],
        scene.Pulses[slot], scene.Opacities[slot], scene.Labels[slot], scene.HasVector[slot],
        scene.VectorEnds[slot], scene.CpaBands[slot], scene.CpaOverlays[slot], scene.CpaPoints[slot], scene.HasOwnCpaPoint[slot],
        scene.OwnCpaPoints[slot], scene.Static(slot), scene.Payload(slot),
        scene.Trail(slot).First, AisPayloads.Points(scene.Trail(slot)));

    private static SortedDictionary<string, VesselState> Capture(AisScene scene)
    {
        var state = new SortedDictionary<string, VesselState>(StringComparer.Ordinal);
        for (int slot = 0; slot < scene.SlotCount; slot++)
        {
            if (scene.IsLive(slot)) state.Add(scene.Context(slot), StateOf(scene, slot));
        }
        return state;
    }

    /// <summary>One line per vessel, comparable as text: values by value,
    /// the identity and payload records by reference.</summary>
    private static string Describe(SortedDictionary<string, VesselState> state) =>
        string.Join("\n", state.Select(kv => $"{kv.Key}: {Describe(kv.Value)}"));

    private static string Describe(VesselState s) => string.Create(CultureInfo.InvariantCulture,
        $"pos {s.Position} rot {s.Rotation:R} tones {s.MarkerTone}/{s.VectorTone} pulse {s.Pulse} op {s.Opacity:R} "
        + $"label {s.Label} vec {s.HasVector}:{s.VectorEnd} cpa {s.Band}/{s.Overlay}:{s.CpaPoint} own {s.HasOwnCpaPoint}:{s.OwnCpaPoint} "
        + $"static #{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(s.Static)} "
        + $"payload #{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(s.Payload)} "
        + $"trail {s.TrailFirst}:[{string.Join(" ", s.Trail)}]");

    // --- the change-log mirror ---------------------------------------------

    private sealed record Mirrored(string Context, int Generation, VesselState State);

    private static void CheckMirror(AisScene scene, Dictionary<int, Mirrored> mirror, string where)
    {
        var (changed, removed) = AisPayloads.Take(scene);
        foreach (var removal in removed)
        {
            Require(mirror.TryGetValue(removal.Slot, out var known) && known.Context == removal.Context,
                $"{where}: removal of {removal.Context} at {removal.Slot} the layer never saw");
            mirror.Remove(removal.Slot);
        }
        var reported = new HashSet<int>();
        foreach (var change in changed)
        {
            Require(reported.Add(change.Slot), $"{where}: slot {change.Slot} listed twice");
            Require(scene.IsLive(change.Slot), $"{where}: change on free slot {change.Slot}");
            var now = StateOf(scene, change.Slot);
            if (change.What.Has(AisSceneChange.Added))
            {
                Require(!mirror.ContainsKey(change.Slot), $"{where}: added over a held slot {change.Slot}");
                Require(change.What == AisSceneChangeExtensions.Everything, $"{where}: added with {change.What}");
                Require(change.TrailChangedFrom == 0, $"{where}: added with trail from {change.TrailChangedFrom}");
            }
            else
            {
                Require(mirror.TryGetValue(change.Slot, out var known)
                    && known.Generation == scene.Generation(change.Slot)
                    && known.Context == scene.Context(change.Slot), $"{where}: change on slot {change.Slot} the layer does not hold");
                var differs = Differences(known!.State, now);
                Require((change.What & differs) == differs,
                    $"{where}: {scene.Context(change.Slot)} changed {differs} but reported {change.What}");
                Require(TrailKeptBefore(known.State, now, change.TrailChangedFrom),
                    $"{where}: {scene.Context(change.Slot)} trail changed before {change.TrailChangedFrom}");
            }
            mirror[change.Slot] = new Mirrored(scene.Context(change.Slot), scene.Generation(change.Slot), now);
        }

        int live = 0;
        for (int slot = 0; slot < scene.SlotCount; slot++)
        {
            if (!scene.IsLive(slot)) continue;
            live++;
            Require(mirror.TryGetValue(slot, out var known)
                && known.Generation == scene.Generation(slot) && known.Context == scene.Context(slot),
                $"{where}: the layer missed slot {slot}");
            if (!reported.Contains(slot))
            {
                var differs = Differences(known!.State, StateOf(scene, slot));
                Require(differs == AisSceneChange.None, $"{where}: unreported {differs} on {scene.Context(slot)}");
            }
        }
        Require(mirror.Count == live, $"{where}: the layer holds vessels that left");
    }

    private static AisSceneChange Differences(VesselState a, VesselState b)
    {
        var d = AisSceneChange.None;
        if (a.Position != b.Position || !a.Rotation.Equals(b.Rotation) || a.HasVector != b.HasVector || a.VectorEnd != b.VectorEnd)
            d |= AisSceneChange.Position;
        if (a.MarkerTone != b.MarkerTone || a.VectorTone != b.VectorTone || a.Pulse != b.Pulse || a.Opacity != b.Opacity
            || a.Static.ShipColor != b.Static.ShipColor || a.Static.SartCategory != b.Static.SartCategory
            || a.Static.Mmsi != b.Static.Mmsi
            || a.Static.Radar != b.Static.Radar || a.Static.GlyphCategory != b.Static.GlyphCategory)
            d |= AisSceneChange.Appearance;
        if (a.Label != b.Label || a.Static.DisplayName != b.Static.DisplayName) d |= AisSceneChange.Label;
        // The figures are chip text, so they count while an overlay is drawn.
        bool chip = a.Overlay != AisCpaOverlay.None || b.Overlay != AisCpaOverlay.None;
        if (a.Band != b.Band || a.Overlay != b.Overlay || a.CpaPoint != b.CpaPoint || a.HasOwnCpaPoint != b.HasOwnCpaPoint
            || a.OwnCpaPoint != b.OwnCpaPoint || a.Static.Title != b.Static.Title
            || (chip && (a.Payload.CpaNm != b.Payload.CpaNm || a.Payload.TcpaMin != b.Payload.TcpaMin)))
            d |= AisSceneChange.Cpa;
        if (a.TrailFirst != b.TrailFirst || !a.Trail.SequenceEqual(b.Trail)) d |= AisSceneChange.Trail;
        if (!ReferenceEquals(a.Payload, b.Payload)) d |= AisSceneChange.Payload;
        return d;
    }

    /// <summary>Every point the trail now holds numbered below
    /// <paramref name="from"/> was held before, as the same point: a layer
    /// that skips those records misses nothing.</summary>
    private static bool TrailKeptBefore(VesselState before, VesselState after, long from)
    {
        long end = Math.Min(from, after.TrailFirst + after.Trail.Length);
        for (long n = after.TrailFirst; n < end; n++)
        {
            long i = n - before.TrailFirst;
            if (i < 0 || i >= before.Trail.Length || before.Trail[i] != after.Trail[n - after.TrailFirst]) return false;
        }
        return true;
    }
}
