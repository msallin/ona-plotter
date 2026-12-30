using Microsoft.Extensions.Time.Testing;
using System.Text.Json;
using OnaPlotter.Models;

namespace OnaPlotter.Tests;

public class AisVesselTests
{
    [Test]
    public async Task Constructor_SetsContext()
    {
        var vessel = TestAis.Vessel("vessels.urn:mrn:imo:mmsi:211234567");
        await Assert.That(vessel.Context).IsEqualTo("vessels.urn:mrn:imo:mmsi:211234567");
    }

    [Test]
    [Arguments("vessels.urn:mrn:imo:mmsi:970123456", true)]   // SART
    [Arguments("vessels.urn:mrn:imo:mmsi:972123456", true)]   // AIS-MOB
    [Arguments("vessels.urn:mrn:imo:mmsi:974123456", true)]   // EPIRB
    [Arguments("vessels.urn:mrn:imo:mmsi:211234567", false)]
    [Arguments("radar.r1.12", false)]
    public async Task IsDistressBeacon_FromTheContext(string context, bool expected)
    {
        await Assert.That(TestAis.Vessel(context).IsDistressBeacon).IsEqualTo(expected);
    }

    [Test]
    public async Task IsDistressBeacon_FollowsTheMmsi()
    {
        // A context without the MMSI in it: the mmsi delta decides.
        var vessel = TestAis.Vessel("vessels.urn:mrn:signalk:uuid:c0d79334");
        await Assert.That(vessel.IsDistressBeacon).IsFalse();

        await Assert.That(vessel.Apply("mmsi", JsonSerializer.SerializeToElement("972000001"))).IsTrue();
        await Assert.That(vessel.IsDistressBeacon).IsTrue();

        vessel.Mmsi = "211234567";
        await Assert.That(vessel.IsDistressBeacon).IsFalse();
    }

    [Test]
    public async Task Apply_Position_SetsLatLon()
    {
        var vessel = TestAis.Vessel("vessels.test");
        var json = JsonSerializer.SerializeToElement(new { latitude = 47.39, longitude = 8.54 });
        await Assert.That(vessel.Apply("navigation.position", json)).IsTrue();
        await Assert.That(vessel.Latitude).IsEqualTo(47.39);
        await Assert.That(vessel.Longitude).IsEqualTo(8.54);
    }

    [Test]
    public async Task Apply_Position_MissingFields_ReturnsFalse()
    {
        var vessel = TestAis.Vessel("vessels.test");
        var json = JsonSerializer.SerializeToElement(new { latitude = 47.39 });
        await Assert.That(vessel.Apply("navigation.position", json)).IsFalse();
        await Assert.That(vessel.Latitude).IsNull();
    }

    [Test]
    public async Task Apply_SpeedOverGround_SetsProperty()
    {
        var vessel = TestAis.Vessel("vessels.test");
        var je = JsonSerializer.SerializeToElement(5.0);
        await Assert.That(vessel.Apply("navigation.speedOverGround", je)).IsTrue();
        await Assert.That(vessel.SpeedOverGround).IsEqualTo(5.0);
    }

    [Test]
    public async Task Apply_CourseOverGround_SetsProperty()
    {
        var vessel = TestAis.Vessel("vessels.test");
        var je = JsonSerializer.SerializeToElement(1.5);
        await Assert.That(vessel.Apply("navigation.courseOverGroundTrue", je)).IsTrue();
        await Assert.That(vessel.CourseOverGround).IsEqualTo(1.5);
    }

    [Test]
    public async Task Apply_HeadingTrue_SetsProperty()
    {
        var vessel = TestAis.Vessel("vessels.test");
        var je = JsonSerializer.SerializeToElement(0.78);
        await Assert.That(vessel.Apply("navigation.headingTrue", je)).IsTrue();
        await Assert.That(vessel.Heading).IsEqualTo(0.78);
    }

    [Test]
    public async Task Apply_Name_SetsProperty()
    {
        var vessel = TestAis.Vessel("vessels.test");
        var je = JsonSerializer.SerializeToElement("MV Tester");
        await Assert.That(vessel.Apply("name", je)).IsTrue();
        await Assert.That(vessel.Name).IsEqualTo("MV Tester");
    }

    [Test]
    public async Task Apply_Mmsi_SetsProperty()
    {
        var vessel = TestAis.Vessel("vessels.test");
        var je = JsonSerializer.SerializeToElement("211234567");
        await Assert.That(vessel.Apply("mmsi", je)).IsTrue();
        await Assert.That(vessel.Mmsi).IsEqualTo("211234567");
    }

    [Test]
    public async Task Apply_Callsign_SetsProperty()
    {
        var vessel = TestAis.Vessel("vessels.test");
        var je = JsonSerializer.SerializeToElement("HB9ABC");
        await Assert.That(vessel.Apply("communication.callsignVhf", je)).IsTrue();
        await Assert.That(vessel.Callsign).IsEqualTo("HB9ABC");
    }

    [Test]
    public async Task Apply_ShipType_WithNameProperty()
    {
        var vessel = TestAis.Vessel("vessels.test");
        var je = JsonSerializer.SerializeToElement(new { name = "Cargo" });
        await Assert.That(vessel.Apply("design.aisShipType", je)).IsTrue();
        await Assert.That(vessel.ShipType).IsEqualTo("Cargo");
    }

    // --- design.length / design.beam shape coverage ---
    //
    // The wire-format readers below are load-bearing for the AIS popup +
    // VesselsSection LOA/Beam rendering. Three shapes flow into Apply
    // from the SK servers we run against:
    //   1. design.length as { overall, hull, waterline }  (canonical)
    //   2. design.length as a bare scalar number          (older feeds)
    //   3. design.length.overall as a leaf number         (SK leaf publish)
    // and design.beam as a bare scalar (no sub-keys per SK schema).
    // Each of these is pinned below so a future tweak to the case-block
    // ordering or the JsonElement-vs-double guards goes red here first
    // rather than silently dropping the dimensions row.

    [Test]
    public async Task Apply_DesignLength_ObjectWithOverall_SetsLoa()
    {
        // Canonical SK schema shape. Most signalk-ais-* plugins populate
        // just `overall` (dim A + dim B from AIS Type 5 / Type 24 static
        // messages). A regression that picked up `hull` instead would
        // silently misreport tugs / dredgers where overall != hull.
        var vessel = TestAis.Vessel("vessels.test");
        var je = JsonSerializer.SerializeToElement(new { overall = 32.5 });
        await Assert.That(vessel.Apply("design.length", je)).IsTrue();
        await Assert.That(vessel.LengthOverallMeters).IsEqualTo(32.5);
    }

    [Test]
    public async Task Apply_DesignLength_BareScalar_SetsLoa()
    {
        // Some SK feeds (older signalk-n2k-ais, hand-rolled bridges)
        // flatten design.length to a bare number. Accepting both the
        // structured object AND the bare scalar means the dimensions
        // row surfaces without a per-server config.
        var vessel = TestAis.Vessel("vessels.test");
        var je = JsonSerializer.SerializeToElement(32.5);
        await Assert.That(vessel.Apply("design.length", je)).IsTrue();
        await Assert.That(vessel.LengthOverallMeters).IsEqualTo(32.5);
    }

    [Test]
    public async Task Apply_DesignLength_ObjectWithoutOverall_NoChange()
    {
        // { hull, waterline } without overall: don't pick a "close
        // enough" sub-key. Stay null so the popup's "no LOA" path
        // renders correctly. Crucially also pin no-clobber: if
        // LengthOverallMeters was already set by a prior good delta
        // and a half-formed object follows, the prior value MUST
        // survive (some SK plugins emit interim {} during a re-publish
        // round). Covered together so a single regression fails fast.
        var vessel = TestAis.Vessel("vessels.test");
        var partial = JsonSerializer.SerializeToElement(new { hull = 30.0, waterline = 28.0 });
        await Assert.That(vessel.Apply("design.length", partial)).IsFalse();
        await Assert.That(vessel.LengthOverallMeters).IsNull();

        // Establish a good value, then re-feed the partial: the good
        // value must survive the bad delta.
        var good = JsonSerializer.SerializeToElement(new { overall = 50.0 });
        await Assert.That(vessel.Apply("design.length", good)).IsTrue();
        await Assert.That(vessel.Apply("design.length", partial)).IsFalse();
        await Assert.That(vessel.LengthOverallMeters).IsEqualTo(50.0);
    }

    [Test]
    public async Task Apply_DesignLengthOverall_LeafPath_SetsLoa()
    {
        // SK servers occasionally publish the canonical leaf path
        // directly rather than the structured parent. Both shapes
        // populate the same field; a future case-fall-through that
        // skipped the leaf would leave LOA null on those servers.
        var vessel = TestAis.Vessel("vessels.test");
        var je = JsonSerializer.SerializeToElement(45.0);
        await Assert.That(vessel.Apply("design.length.overall", je)).IsTrue();
        await Assert.That(vessel.LengthOverallMeters).IsEqualTo(45.0);
    }

    [Test]
    public async Task Apply_DesignBeam_Scalar_SetsBeam()
    {
        // Beam is a bare scalar per SK schema (no sub-keys). The popup
        // shows "LOA / Beam" only when both fields populate, so a dropped
        // beam loses the joint row.
        var vessel = TestAis.Vessel("vessels.test");
        var je = JsonSerializer.SerializeToElement(6.2);
        await Assert.That(vessel.Apply("design.beam", je)).IsTrue();
        await Assert.That(vessel.BeamMeters).IsEqualTo(6.2);
    }

    [Test]
    public async Task Apply_IdentityPayload_NestedDesign_FlattensInto_LoaAndBeam()
    {
        // AIS Type 5 (class A static) commonly arrives as an empty-path
        // identity object carrying a nested design subtree. The
        // FlattenAndApply path must walk INTO design.length (object)
        // and design.beam (scalar) so the helm sees dimensions without
        // waiting for separate per-leaf deltas. Some servers never emit
        // the leaves once the nested object has gone out, so this is
        // the only path through which dimensions reach the UI.
        var vessel = TestAis.Vessel("vessels.test");
        var je = JsonSerializer.SerializeToElement(new
        {
            name = "MV STATIC",
            design = new { length = new { overall = 50.0 }, beam = 8.5 }
        });
        await Assert.That(vessel.Apply("", je)).IsTrue();
        await Assert.That(vessel.Name).IsEqualTo("MV STATIC");
        await Assert.That(vessel.LengthOverallMeters).IsEqualTo(50.0);
        await Assert.That(vessel.BeamMeters).IsEqualTo(8.5);
    }

    [Test]
    public async Task Apply_UnknownPath_ReturnsFalse()
    {
        var vessel = TestAis.Vessel("vessels.test");
        var je = JsonSerializer.SerializeToElement(42.0);
        await Assert.That(vessel.Apply("unknown.path", je)).IsFalse();
    }

    [Test]
    public async Task Apply_AisEvidencePath_AdvancesLastAisSeen()
    {
        // A whitelisted AIS-evidence path (here: SOG, a motion field that
        // only an actual AIS transponder transmits) must advance the
        // staleness clock so the chart treats this vessel as live.
        var vessel = TestAis.Vessel("vessels.test");
        // Backdate to an obviously-stale instant - any forward motion
        // through the whitelist gate must overwrite it.
        var oldInstant = TestClock.FixedUtcNow.AddHours(-1);
        vessel.LastAisSeen = oldInstant;

        var je = JsonSerializer.SerializeToElement(3.0);
        vessel.Apply("navigation.speedOverGround", je);

        await Assert.That(vessel.LastAisSeen).IsGreaterThan(oldInstant);
    }

    [Test]
    public async Task Apply_NonEvidencePath_DoesNotAdvanceLastAisSeen()
    {
        // Some SK plugins keep republishing derived paths (sensors.ais.*,
        // distance-to-self) for ghost vessels long after the underlying
        // transponder went silent. Those paths are NOT AIS evidence and
        // must not refresh LastAisSeen - otherwise the chart would never
        // be allowed to fade them out.
        var vessel = TestAis.Vessel("vessels.test");
        var sentinel = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        vessel.LastAisSeen = sentinel;

        // Path not in the AIS-evidence whitelist. Apply may or may not
        // return true - what matters is the clock stays pinned.
        var je = JsonSerializer.SerializeToElement(123.0);
        vessel.Apply("sensors.ais.class", je);

        await Assert.That(vessel.LastAisSeen).IsEqualTo(sentinel);
    }

    [Test]
    public async Task Apply_WithSkTimestamp_UsesWireInstantNotArrivalTime()
    {
        // When the SK update carries a `timestamp` field, the staleness
        // clock must follow the wire instant (when the transponder
        // transmitted) instead of the delta-arrival time. This makes the
        // popup "last update" match what the network actually said.
        var vessel = TestAis.Vessel("vessels.test");
        var wireTs = new DateTime(2026, 5, 17, 11, 42, 13, DateTimeKind.Utc);

        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        vessel.Apply("navigation.position", pos, wireTs);

        await Assert.That(vessel.LastAisSeen).IsEqualTo(wireTs);
    }

    [Test]
    public async Task Apply_OlderSkTimestamp_DoesNotRegressLastAisSeen()
    {
        // SK servers in the wild emit AIS static fields as SEPARATE deltas
        // with independent timestamps. A republish of mmsi can carry an
        // older timestamp than the most recent name; we must not drag the
        // staleness clock backward, otherwise a vessel that's been heard
        // from at T2 would look as stale as one last seen at T0 < T2.
        var vessel = TestAis.Vessel("vessels.test");
        var newer = TestClock.FixedUtcNow.AddHours(-1);
        var older = TestClock.FixedUtcNow.AddHours(-2);

        var name = JsonSerializer.SerializeToElement("MV NEWER");
        vessel.Apply("name", name, newer);
        await Assert.That(vessel.LastAisSeen).IsEqualTo(newer);

        // Older-timestamped mmsi republish: clock must hold at `newer`.
        var mmsi = JsonSerializer.SerializeToElement("211234567");
        vessel.Apply("mmsi", mmsi, older);
        await Assert.That(vessel.LastAisSeen).IsEqualTo(newer);
    }

    [Test]
    public async Task Apply_EmptyStringName_DoesNotOverwriteGoodName()
    {
        // SK servers occasionally republish identity with name="" - empty
        // string, NOT null. A null-only guard lets it through, and Name=""
        // then makes the displayName fallback fire (because
        // IsNullOrEmpty(v.Name) is true), knocking the on-chart label back
        // to the MMSI even though a good name was already known. Whitespace-
        // only deltas are also blocked since they'd render as a visually
        // empty label.
        var vessel = TestAis.Vessel("vessels.test");
        var good = JsonSerializer.SerializeToElement("Salty Breeze");
        vessel.Apply("name", good);
        await Assert.That(vessel.Name).IsEqualTo("Salty Breeze");

        var empty = JsonSerializer.SerializeToElement("");
        vessel.Apply("name", empty);
        await Assert.That(vessel.Name).IsEqualTo("Salty Breeze");

        var blank = JsonSerializer.SerializeToElement("   ");
        vessel.Apply("name", blank);
        await Assert.That(vessel.Name).IsEqualTo("Salty Breeze");
    }

    // --- navigation.closestApproach (Signal K Collision Alerts plugin) ---

    [Test]
    public async Task Apply_ClosestApproach_StoresDistanceTimeAndObservedInstant()
    {
        var vessel = TestAis.Vessel("vessels.test");
        var json = JsonSerializer.SerializeToElement(new { distance = 778.5, timeTo = 360.0 });

        await Assert.That(vessel.Apply("navigation.closestApproach", json, TestClock.FixedUtcNow)).IsTrue();

        await Assert.That(vessel.ServerCpaMetres).IsEqualTo(778.5);
        await Assert.That(vessel.ServerTcpaSeconds).IsEqualTo(360.0);
        await Assert.That(vessel.ServerCpaUpdatedUtc).IsEqualTo(TestClock.FixedUtcNow);
    }

    [Test]
    public async Task Apply_ClosestApproachNull_ClearsEverything()
    {
        // The plugin publishes null when the target diverges, leaves range
        // or vanishes; the target is then the local CPA rule's again.
        var vessel = TestAis.Vessel("vessels.test");
        vessel.Apply("navigation.closestApproach",
            JsonSerializer.SerializeToElement(new { distance = 100.0, timeTo = 60.0 }), TestClock.FixedUtcNow);

        await Assert.That(vessel.Apply("navigation.closestApproach", DeltaValue.Null)).IsTrue();

        await Assert.That(vessel.ServerCpaMetres).IsNull();
        await Assert.That(vessel.ServerTcpaSeconds).IsNull();
        await Assert.That(vessel.ServerCpaUpdatedUtc).IsNull();
        // A second null changes nothing.
        await Assert.That(vessel.Apply("navigation.closestApproach", DeltaValue.Null)).IsFalse();
    }

    [Test]
    public async Task Apply_ClosestApproachMalformed_KeepsPreviousValue()
    {
        var vessel = TestAis.Vessel("vessels.test");
        vessel.Apply("navigation.closestApproach",
            JsonSerializer.SerializeToElement(new { distance = 100.0, timeTo = 60.0 }), TestClock.FixedUtcNow);

        await Assert.That(vessel.Apply("navigation.closestApproach",
            JsonSerializer.SerializeToElement(new { distance = 5.0 }))).IsFalse();
        await Assert.That(vessel.Apply("navigation.closestApproach",
            JsonSerializer.SerializeToElement(new { distance = "5", timeTo = 1.0 }))).IsFalse();
        await Assert.That(vessel.Apply("navigation.closestApproach", 42.0)).IsFalse();

        await Assert.That(vessel.ServerCpaMetres).IsEqualTo(100.0);
        await Assert.That(vessel.ServerCpaUpdatedUtc).IsEqualTo(TestClock.FixedUtcNow);
    }

    [Test]
    public async Task Apply_ClosestApproach_IsNotAisEvidence()
    {
        // The plugin keeps judging a target for minutes after its
        // transponder goes quiet; that must not keep a dead target alive.
        var vessel = TestAis.Vessel("vessels.test");
        var before = vessel.LastAisSeen;

        vessel.Apply("navigation.closestApproach",
            JsonSerializer.SerializeToElement(new { distance = 100.0, timeTo = 60.0 }), TestClock.FixedUtcNow);

        await Assert.That(vessel.LastAisSeen).IsEqualTo(before);
    }

    [Test]
    public async Task Apply_ClosestApproach_RecordsTheRefreshGap_IgnoresOlderReplays()
    {
        var vessel = TestAis.Vessel("vessels.test", AnHourOn());
        var report = JsonSerializer.SerializeToElement(new { distance = 100.0, timeTo = 60.0 });
        vessel.Apply("navigation.closestApproach", report, TestClock.FixedUtcNow);
        await Assert.That(vessel.ServerCpaRefreshGap).IsNull();

        vessel.Apply("navigation.closestApproach", report, TestClock.FixedUtcNow.AddSeconds(60));
        await Assert.That(vessel.ServerCpaRefreshGap).IsEqualTo(TimeSpan.FromSeconds(60));

        // A cached older value replayed on resubscribe: no clock rewind.
        await Assert.That(vessel.Apply("navigation.closestApproach", report, TestClock.FixedUtcNow)).IsFalse();
        await Assert.That(vessel.ServerCpaUpdatedUtc).IsEqualTo(TestClock.FixedUtcNow.AddSeconds(60));

        vessel.ClearServerCpa();
        await Assert.That(vessel.ServerCpaRefreshGap).IsNull();
    }

    [Test]
    public async Task Apply_ClosestApproach_RefreshGapIsTheShortestRecent()
    {
        // One report held up 95 s doesn't make the plugin look slow.
        var vessel = TestAis.Vessel("vessels.test");
        var report = JsonSerializer.SerializeToElement(new { distance = 100.0, timeTo = 60.0 });
        foreach (int s in new[] { 0, 10, 105, 115 })
            vessel.Apply("navigation.closestApproach", report, TestClock.FixedUtcNow.AddSeconds(s));
        await Assert.That(vessel.ServerCpaRefreshGap).IsEqualTo(TimeSpan.FromSeconds(10));
    }

    // Past the times the values are stamped with: one held ahead of the clock
    // reads as left from a clock since set back.
    private static FakeTimeProvider AnHourOn() => new(new DateTimeOffset(TestClock.FixedUtcNow.AddHours(1)));

    private static object? Held(AisVessel v, string path) => path switch
    {
        "navigation.position" or "position" => v.Latitude,
        "navigation.headingTrue" => v.Heading,
        "navigation.courseOverGroundTrue" or "course" => v.CourseOverGround,
        "navigation.speedOverGround" or "speed" => v.SpeedOverGround,
        "navigation.state" => v.NavigationState,
        "navigation.closestApproach" => v.ServerCpaMetres,
        _ => throw new ArgumentOutOfRangeException(nameof(path)),
    };

    [Test]
    [Arguments("navigation.position", """{"latitude":1,"longitude":2}""", """{"latitude":3,"longitude":4}""")]
    [Arguments("position", """{"latitude":1,"longitude":2}""", """{"latitude":3,"longitude":4}""")]
    [Arguments("navigation.headingTrue", "1.5", "2.5")]
    [Arguments("navigation.courseOverGroundTrue", "1.5", "2.5")]
    [Arguments("course", "1.5", "2.5")]
    [Arguments("navigation.speedOverGround", "1.5", "2.5")]
    [Arguments("speed", "1.5", "2.5")]
    [Arguments("navigation.state", "\"moored\"", "\"sailing\"")]
    [Arguments("navigation.closestApproach", """{"distance":50,"timeTo":60}""", """{"distance":90,"timeTo":60}""")]
    public async Task Apply_OlderValue_DoesNotReplaceANewerOne(string path, string older, string newer)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(TestClock.FixedUtcNow));
        var v = TestAis.Vessel("vessels.test", clock);
        DeltaValue oldValue = JsonDocument.Parse(older).RootElement, newValue = JsonDocument.Parse(newer).RootElement;
        v.Apply(path, oldValue, TestClock.FixedUtcNow);
        var first = Held(v, path);

        await Assert.That(v.Apply(path, newValue, TestClock.FixedUtcNow)).IsTrue(); // same instant: the later one counts
        var second = Held(v, path);
        await Assert.That(second).IsNotEqualTo(first);

        await Assert.That(v.Apply(path, oldValue, TestClock.FixedUtcNow.AddSeconds(-1))).IsFalse();
        await Assert.That(Held(v, path)).IsEqualTo(second);

        // The client's clock was set back by an hour: new values still count.
        clock.AdjustTime(clock.GetUtcNow().AddHours(-1));
        await Assert.That(v.Apply(path, oldValue)).IsTrue();
        await Assert.That(Held(v, path)).IsEqualTo(first);
    }

    [Test]
    [Arguments("navigation.headingTrue", "1.5")]
    [Arguments("navigation.courseOverGroundTrue", "1.5")]
    [Arguments("navigation.speedOverGround", "1.5")]
    [Arguments("navigation.closestApproach", """{"distance":50,"timeTo":60}""")]
    public async Task Apply_Null_ClearsOnlyWhatIsNotNewer_AndStaysCleared(string path, string json)
    {
        var v = TestAis.Vessel("vessels.test", AnHourOn());
        DeltaValue value = JsonDocument.Parse(json).RootElement;
        v.Apply(path, value, TestClock.FixedUtcNow);

        await Assert.That(v.Apply(path, DeltaValue.Null, TestClock.FixedUtcNow.AddSeconds(-1))).IsFalse();
        await Assert.That(Held(v, path)).IsNotNull();

        await Assert.That(v.Apply(path, DeltaValue.Null, TestClock.FixedUtcNow.AddSeconds(1))).IsTrue();
        await Assert.That(Held(v, path)).IsNull();

        await Assert.That(v.Apply(path, value, TestClock.FixedUtcNow)).IsFalse();
        await Assert.That(Held(v, path)).IsNull();
    }

    // --- Odd payloads of a misbehaving source ---

    [Test]
    public async Task EmptyPath_IdentityWithNullName_DoesNotOverwriteExistingName()
    {
        // Rare but observed: SK server sends an identity snapshot with
        // name=null alongside a fresh mmsi. Don't clobber the name we
        // already have; null is "no data", not "name is empty".
        var v = TestAis.Vessel("vessels.urn:mrn:imo:mmsi:111");
        v.Apply("name", JsonSerializer.SerializeToElement("SALTY BREEZE"));
        v.Apply("", JsonSerializer.SerializeToElement(new { name = (string?)null, mmsi = "111" }));
        await Assert.That(v.Name).IsEqualTo("SALTY BREEZE");
    }

    [Test]
    public async Task EmptyPath_DeepNestedObject_ReachesTheApplySwitch()
    {
        // Future / unusual AIS payloads may nest more than one level.
        var v = TestAis.Vessel("vessels.urn:mrn:imo:mmsi:222");
        var nested = JsonSerializer.SerializeToElement(new
        {
            design = new
            {
                aisShipType = new { name = "Sailing", id = 36 }
            }
        });
        v.Apply("", nested);
        // design.aisShipType maps to an object in Apply; it stores
        // "name" key as the ship type. Accept either the name or id
        // depending on which branch of Apply hit.
        await Assert.That(v.ShipType).IsNotNull();
    }

    // Each of them read as another identity object would double the work.
    [Test]
    public async Task EmptyPath_ObjectsNestedUnderEmptyNames_AreLeftOut_AndTheNameCounts()
    {
        const int depth = 40;
        string nested = string.Concat(Enumerable.Repeat("{\"\":", depth)) + "{}" + new string('}', depth);
        var v = TestAis.Vessel("vessels.urn:mrn:imo:mmsi:222");

        v.Apply("", JsonDocument.Parse($$"""{"":{{nested}},"name":"ALMA"}""").RootElement);

        await Assert.That(v.Name).IsEqualTo("ALMA");
    }

    [Test]
    public async Task EmptyPath_ANameThatIsNoText_CostsNoneOfTheOthers()
    {
        var v = TestAis.Vessel("vessels.urn:mrn:imo:mmsi:222");

        v.Apply("", JsonElement.Parse("""{"\ud800":1,"name":"ALMA"}"""));

        await Assert.That(v.Name).IsEqualTo("ALMA");
    }

    [Test]
    public async Task EmptyPath_MalformedObjectWithNonObjectChildren_DoesNotThrow()
    {
        // A badly-written plugin could emit { name: "X", communication: 42 }.
        // The flatten must treat the non-object value as a leaf and try
        // Apply("communication", 42), which returns false; it must NOT
        // crash.
        var v = TestAis.Vessel("vessels.urn:mrn:imo:mmsi:333");
        var malformed = JsonSerializer.SerializeToElement(new { name = "GHOST", communication = 42 });
        var ok = v.Apply("", malformed);
        await Assert.That(v.Name).IsEqualTo("GHOST");
        await Assert.That(ok).IsTrue(); // name was applied
    }

    [Test]
    public async Task EmptyPath_EmptyObject_IsNoOp()
    {
        // Defensive: an SK server emitting { path: "", value: {} } is
        // unusual but shouldn't cause a crash or state change.
        var v = TestAis.Vessel("vessels.urn:mrn:imo:mmsi:444");
        var ok = v.Apply("", JsonSerializer.SerializeToElement(new { }));
        await Assert.That(ok).IsFalse();
    }

    [Test]
    public async Task EmptyPath_ArrayValue_Ignored()
    {
        // { path: "", value: [...] } isn't in the SK spec for vessel
        // identity but plugins have been known to bend the spec. Arrays
        // aren't objects; we shouldn't try to iterate them as identity
        // properties. Returns false (nothing applied) without throwing.
        var v = TestAis.Vessel("vessels.urn:mrn:imo:mmsi:555");
        var ok = v.Apply("", JsonSerializer.SerializeToElement(new[] { 1, 2, 3 }));
        await Assert.That(ok).IsFalse();
    }

    [Test]
    public async Task Position_FractionalCloseToZero_StillApplied()
    {
        // A freshly-booted AIS transmitter can emit (0, 0) while the
        // GPS is still acquiring. The code shouldn't filter on value
        // magnitude - (0, 0) is legitimate if rare. The downstream
        // marker will render in the Gulf of Guinea, which is the right
        // visual cue for the sailor that the AIS source is broken.
        var v = TestAis.Vessel("vessels.urn:mrn:imo:mmsi:666");
        v.Apply("navigation.position", JsonSerializer.SerializeToElement(new { latitude = 0.0, longitude = 0.0 }));
        await Assert.That(v.Latitude).IsEqualTo(0.0);
        await Assert.That(v.Longitude).IsEqualTo(0.0);
    }

    [Test]
    public async Task Name_WithExoticUnicode_RoundTripsClean()
    {
        // Vessel names in the wild include emoji, non-BMP chars, and
        // Hebrew. Make sure the apply path doesn't mangle them via
        // surrogate-pair splitting.
        var v = TestAis.Vessel("vessels.urn:mrn:imo:mmsi:888");
        v.Apply("name", JsonSerializer.SerializeToElement("\u06E9\u0926\u06E9 SeaGlider \uD83D\uDEA2"));
        await Assert.That(v.Name).Contains("\uD83D\uDEA2");
    }

    [Test]
    public async Task RepeatedApply_SameValue_StillReturnsTrue()
    {
        // Low-value note: Apply returns true even when the value didn't
        // change. AisStore doesn't rely on "changed-only" semantics; its
        // version advances regardless. Pin the contract.
        var v = TestAis.Vessel("vessels.urn:mrn:imo:mmsi:999");
        var ok1 = v.Apply("name", JsonSerializer.SerializeToElement("X"));
        var ok2 = v.Apply("name", JsonSerializer.SerializeToElement("X"));
        await Assert.That(ok1).IsTrue();
        await Assert.That(ok2).IsTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments("true")]
    public async Task Buddy_WireSide_TrueDelta_IsDropped(object sent)
    {
        // Spoof gate: a wire-side `buddy: true` delta lets any AIS
        // context claim friend-status and exempt itself from the CPA
        // klaxon (the AIS transmitter is uniquely positioned to forge
        // its own deltas; SK trusts the MMSI it receives). Apply must
        // return false (no recognised side-effect, no version bump)
        // and IsBuddy must stay false.
        var v = TestAis.Vessel("vessels.urn:mrn:imo:mmsi:131");
        var ret = v.Apply("buddy", JsonSerializer.SerializeToElement(sent));
        await Assert.That(ret).IsFalse()
            .Because("buddy delta is dropped silently - no version bump");
        await Assert.That(v.IsBuddy).IsFalse();
    }

    [Test]
    public async Task Buddy_WireSide_FalseDelta_IsDropped_DoesNotResetRestSeededFlag()
    {
        // The inverse spoof: an AIS context that's currently flagged
        // as buddy via the REST seed could be wire-side reset by a
        // `buddy: false` delta, kicking it off the buddy list. Same
        // gate dropping that path keeps the REST-seeded state
        // authoritative.
        var v = TestAis.Vessel("vessels.urn:mrn:imo:mmsi:131").With(v => v.IsBuddy = true);
        var ret = v.Apply("buddy", JsonSerializer.SerializeToElement(false));
        await Assert.That(ret).IsFalse();
        await Assert.That(v.IsBuddy).IsTrue();
    }

    [Test]
    [Arguments("navigation.state", "\"moored\"", "true")]
    [Arguments("mmsi", "\"211234567\"", "\" \"")]
    [Arguments("communication.callsignVhf", "\"DA1234\"", "\"\"")]
    [Arguments("design.aisShipType", "\"Sailing\"", "36")]
    [Arguments("design.aisShipType", "\"Sailing\"", """{"id":36}""")]
    [Arguments("design.length", "12.5", """{"maximum":12.5}""")]
    [Arguments("design.length.overall", "12.5", "\"long\"")]
    [Arguments("design.beam", "4.1", "true")]
    public async Task AValueThatCannotBeRead_LeavesTheOneHeld(string path, string good, string unusable)
    {
        var v = TestAis.Vessel("radar.1.7");
        var nothing = Told();

        await Assert.That(v.Apply(path, JsonDocument.Parse(good).RootElement)).IsTrue();
        var held = Told();
        await Assert.That(held).IsNotEqualTo(nothing);

        await Assert.That(v.Apply(path, JsonDocument.Parse(unusable).RootElement)).IsFalse();
        await Assert.That(Told()).IsEqualTo(held);

        (string?, string?, string?, string?, double?, double?) Told() =>
            (v.NavigationState, v.Mmsi, v.Callsign, v.ShipType, v.LengthOverallMeters, v.BeamMeters);
    }
}
