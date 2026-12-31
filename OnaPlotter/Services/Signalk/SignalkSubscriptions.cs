using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Signalk;

/// <summary>
/// What the app asks the server's stream for, on every connect
/// (<see cref="SignalkClient"/>). A new path is one entry in the list of its
/// tier. The order counts: the server replays its cached values in it.
/// </summary>
internal static class SignalkSubscriptions
{
    /// <summary>
    /// One <c>subscribe</c> message: a context and the paths wanted in it.
    /// Every row is <c>instant</c>, each change as it comes: the pages
    /// throttle their own renders (the chart's RenderThrottle), and
    /// signalk-server knows no other policy but <c>fixed</c>, which would hold
    /// the own position back. A context more is one entry more in
    /// <see cref="Tiers"/>.
    /// </summary>
    internal sealed record SubscriptionTier(string Name, string Context, IReadOnlyList<string> Paths);

    /// <summary>vessels.self: what only own boat has (wind, depth, course,
    /// autopilot, anchor, tide, ...). The nav fields every vessel has
    /// (position / SOG / COG / heading) are not here: <c>vessels.*</c> matches
    /// own boat too, and a path in both would come twice.</summary>
    private static readonly string[] SelfTierPaths =
    [
        SkPaths.Environment.Depth.BelowTransducer,
        // belowKeel is the helm-relevant reading ("metres under the
        // keel") and the clean input for the ANCHOR-TIDE prediction
        // (clearance_at_LW = belowKeel - drop, no draft / transducer
        // offset arithmetic). When the bus publishes it the HUD +
        // tide alarm prefer it; we keep belowTransducer subscribed too
        // so installs that only publish that path keep working.
        SkPaths.Environment.Depth.BelowKeel,
        // Depth from the waterline. Some installs publish only this
        // (transducer offset configured as surface offset); the HUD
        // falls back to it when neither keel nor transducer depth is
        // fresh.
        SkPaths.Environment.Depth.BelowSurface,
        SkPaths.Environment.Wind.AngleApparent,
        SkPaths.Environment.Wind.SpeedApparent,
        SkPaths.Environment.Wind.AngleTrueWater,
        SkPaths.Environment.Wind.SpeedTrue,
        SkPaths.Environment.Wind.DirectionTrue,
        // Mayara radar ARPA targets. Paths arrive as
        // radars.<radarId>.targets.<targetId>.(position|course|speed|...)
        // under context vessels.self; SelfDeltaHandler detects and
        // routes them into AisStore with a synthesised radar.* context.
        "radars.*.targets.*",
        // Active course / route next-WP fields. The Signal K v2 course
        // surface lives at navigation.course.*; the course-provider
        // plugin derives per-leg numbers under
        // navigation.course.calcValues.* (bearing, distance, TTG, VMG,
        // XTE, route totals). v2 is the only surface read; the v1
        // subtrees (navigation.courseGreatCircle.*,
        // navigation.courseRhumbline.*) are neither requested nor read.
        SkPaths.Navigation.Course.ActiveRoute,
        SkPaths.Navigation.Course.ActiveRouteHref,
        SkPaths.Navigation.Course.ActiveRouteName,
        SkPaths.Navigation.Course.ActiveRoutePointIndex,
        SkPaths.Navigation.Course.ActiveRoutePointTotal,
        SkPaths.Navigation.Course.ActiveRouteReverse,
        SkPaths.Navigation.Course.NextPoint,
        SkPaths.Navigation.Course.NextPointPosition,
        // signalk-server sends the parent only, some plugins the position.
        SkPaths.Navigation.Course.PreviousPoint,
        SkPaths.Navigation.Course.PreviousPointPosition,
        // Server's per-leg arrival-circle radius (metres). Drives the
        // chart ring + APPROACH alarm threshold so they agree with the
        // server's arrivalCircleEntered boundary instead of drifting
        // from the helm-configured fallback.
        SkPaths.Navigation.Course.ArrivalCircle,
        SkPaths.Navigation.Course.AutoAdvance,
        // The replay on subscribe comes in this order. The cross-track error
        // before the distance, as in the live stream (RouteStepWatch).
        SkPaths.Navigation.Course.CalcValues.CrossTrackError,
        SkPaths.Navigation.Course.CalcValues.Distance,
        SkPaths.Navigation.Course.CalcValues.BearingTrue,
        SkPaths.Navigation.Course.CalcValues.TimeToGo,
        SkPaths.Navigation.Course.CalcValues.VelocityMadeGood,
        SkPaths.Navigation.Course.CalcValues.RouteDistance,
        SkPaths.Navigation.Course.CalcValues.RouteTimeToGo,
        // Bare-boolean leg-advance fallbacks of the notifications below.
        SkPaths.Navigation.Course.CalcValues.PerpendicularPassed,
        SkPaths.Navigation.Course.CalcValues.ArrivalCircleEntered,
        // Speed through water (paddlewheel / sonic log). Self-only -
        // AIS targets don't publish their own STW. Surfaced in the SOG
        // HUD so the helm sees SOG vs STW side by side and can read
        // current effect (delta along track ≈ current contribution).
        SkPaths.Navigation.SpeedThroughWater,
        // Autopilot state + target heading (true + magnetic) + target
        // AWA (wind mode). We subscribe both heading variants because
        // some AP plugins publish the target on the magnetic path
        // (helm steering by magnetic compass), others on true. The
        // extended HDG HUD surfaces whichever the bus actually carries.
        SkPaths.Steering.Autopilot.State,
        SkPaths.Steering.Autopilot.TargetHeadingTrue,
        SkPaths.Steering.Autopilot.TargetHeadingMagnetic,
        SkPaths.Steering.Autopilot.TargetWindAngleApparent,
        // Rudder angle. Spec path is steering.rudderAngle; some AP
        // plugins publish steering.autopilot.rudderAngle instead, so
        // we subscribe both and let NavigationData prefer the canonical
        // one.
        SkPaths.Steering.RudderAngle,
        SkPaths.Steering.Autopilot.RudderAngle,
        // Tidal current: drift + set, used for the map arrow overlay.
        SkPaths.Environment.Current.SetTrue,
        SkPaths.Environment.Current.Drift,
        // The course provider tells a waypoint passed or reached as a
        // notification: {state, method, message} while it holds, null once
        // cleared. NavigationData makes a flag of each, which moves the
        // route on (AutoAdvanceService). notifications.* brings them again,
        // which changes nothing; here their replay comes with the course's.
        SkPaths.Notifications.PerpendicularPassed,
        SkPaths.Notifications.ArrivalCircleEntered,
        // Anchor alarm plugin (sbender9/signalk-anchoralarm-plugin).
        SkPaths.Navigation.Anchor.Position,
        SkPaths.Navigation.Anchor.MaxRadius,
        SkPaths.Navigation.Anchor.CurrentRadius,
        // Tide height + next extremes (openwatersio/signalk-tides &
        // similar plugins). No-ops when the plugin isn't installed.
        SkPaths.Environment.Tide.HeightNow,
        SkPaths.Environment.Tide.HeightHigh,
        SkPaths.Environment.Tide.HeightLow,
        SkPaths.Environment.Tide.TimeHigh,
        SkPaths.Environment.Tide.TimeLow,
        SkPaths.Environment.Tide.StationName,
        // signalk-tides only: metres to the station it picked by
        // position. Flags a far-off prediction; absent with other plugins.
        SkPaths.Environment.Tide.StationDistance,
        // Solar state string for auto night-mode. Published by
        // signalk-solar / signalk-sun-position: "day" / "dawn" /
        // "dusk" / "night". Servers without such a plugin get a
        // dormant auto toggle.
        SkPaths.Environment.Sun,
        // Vessel design draft. Usually static (in vessel.json) but
        // signalk-load-data updates it per voyage. Feeds the anchor-tide
        // alarm and the Settings draft auto-fill.
        SkPaths.Design.DraftCurrent,
        SkPaths.Design.DraftMaximum,
        // Local magnetic variation. Converts a magnetic-only COG to true
        // for CPA / COLREGS geometry
        // (NavigationData.CourseOverGroundTrueResolved); without it a
        // boat whose GPS publishes only magnetic COG runs collision
        // math off by the local variation.
        SkPaths.Navigation.MagneticVariation,
        // Signal K Collision Alerts plugin: pause flag (0/1) and status
        // heartbeat. Their presence also tells Settings the plugin is
        // installed.
        SkPaths.Navigation.CollisionAlerts.Paused,
        SkPaths.Navigation.CollisionAlerts.Status,
    ];

    /// <summary>vessels.* (which matches self too) and sar.* (distress
    /// beacons, <see cref="AisSart.TrackedContext"/>): the nav
    /// fields own boat has too, and AIS-only data (name, MMSI, callsign, ship
    /// type, ...).</summary>
    private static readonly string[] AisTierPaths =
    [
        SkPaths.Navigation.Position,
        SkPaths.Navigation.SpeedOverGround,
        SkPaths.Navigation.CourseOverGroundTrue,
        SkPaths.Navigation.CourseOverGroundMagnetic,
        SkPaths.Navigation.HeadingTrue,
        SkPaths.Navigation.HeadingMagnetic,
        SkPaths.Name,
        SkPaths.Mmsi,
        SkPaths.Communication.CallsignVhf,
        SkPaths.Design.AisShipType,
        // AIS Type 5 / Type 24 static carries vessel dimensions
        // (length-overall = dim A + dim B, beam = dim C + dim D).
        // signalk-ais-* plugins publish these under design.length /
        // design.beam. Optional - many recreational targets never
        // broadcast static (Type 24 isn't mandatory for class B), so
        // these stay null for that majority. Popup hides the row
        // when null rather than showing "--".
        SkPaths.Design.Length,
        SkPaths.Design.Beam,
        // sbender9/signalk-buddylist-plugin: a buddy was added or removed.
        // It never sets the flag (AisVessel.Apply); the plugin's list does.
        SkPaths.Buddy,
        // AIS navigational status, as Signal K spells it ("moored",
        // "restricted manouverability", "aground", ...). Feeds
        // MooredVesselTracker.
        SkPaths.Navigation.State,
        // Signal K Collision Alerts plugin: each target's closest
        // approach, published on the target's own context. Tells the CPA
        // rule which targets the plugin is judging (CollisionAlertSource).
        SkPaths.Navigation.ClosestApproach,
    ];

    /// <summary>vessels.self. The notifications.* wildcard catches
    /// every server-side notification (signalk-anchoralarm-plugin,
    /// signalk-mob-notifier, depth alarms, custom plugin alerts) so they
    /// can be surfaced in our alarm banner. Self-context only - expand
    /// to AIS-context notifications (server alerts about a specific
    /// vessel) when a real plugin produces them.</summary>
    private static readonly string[] ServerNotificationsTierPaths =
    [
        "notifications.*",
    ];

    /// <summary>vessels.self radar power, range and antenna offset, relayed onto the
    /// stream by the mayara plugin as
    /// <c>radars.&lt;id&gt;.controls.&lt;control&gt;</c> (the number under
    /// <c>value</c>: power 0..4, the others in metres). Only these controls,
    /// because the plotter reads nothing else live and mayara publishes many
    /// more. mayara publishes a control only when it changes,
    /// so a steady radar is silent here; the server's replay
    /// of cached values on subscribe is what tells the manager the stream
    /// follows a radar (<c>RadarStateStore.Covers</c>). Routed by
    /// <c>RadarControlDeltaHandler</c> into <c>RadarStateStore</c>.</summary>
    private static readonly string[] RadarControlsTierPaths =
    [
        "radars.*.controls.power",
        "radars.*.controls.range",
        "radars.*.controls.antennaForward",
        "radars.*.controls.antennaStarboard",
    ];

    /// <summary>atons.*: aids to navigation (AIS type 21). Anything under
    /// the path tree (name, position, atonType, virtual, communication)
    /// lands in <see cref="AtonStore"/>. So does what comes
    /// under shore.basestations.*, AIS base stations. signalk-server
    /// replays no cached values for that context, as its cache lists
    /// contexts of two segments: a station shows with its next report, sent
    /// every 10 s.</summary>
    private static readonly string[] AtonsTierPaths =
    [
        "*",
    ];

    /// <summary>resources.{routes,waypoints,notes,regions,charts}.* with no
    /// vessel context. The signalk-server's resources API broadcasts
    /// PUT/POST/DELETE on these paths automatically (see
    /// <c>buildDeltaMsg</c> in <c>signalk-server/packages/server-api/
    /// src/resourcesapi.ts</c>); subscribing here lets a remote plotter
    /// edit a route on plotter A and have the change reach plotter B
    /// without REST polling. Value field carries the full resource
    /// document on create / update; <c>null</c> on delete. Routed via
    /// <see cref="SignalkClient.OnResourceDelta"/> to <c>ResourceStore</c> which
    /// owns the in-memory cache + typed change events. The charts, which their
    /// plugin sends and not the server, go to <c>ChartCatalog</c>.
    /// <para>The subpaths are listed explicitly (instead of a single
    /// <c>resources.*</c> wildcard) so another
    /// resource type isn't accidentally pulled into the helm-
    /// route + waypoint + note + region working set, where it'd add
    /// dead code paths in the resource dispatch.</para></summary>
    private static readonly string[] ResourcesTierPaths =
    [
        "resources.routes.*",
        "resources.waypoints.*",
        "resources.notes.*",
        "resources.regions.*",
        "resources.charts.*",
    ];

    /// <summary>
    /// The shipped-with-app subscription set. Reconnect iterates this
    /// in order and issues one <c>subscribe</c> per entry. Each tier
    /// is independent: dropping one (toggling AIS off, say) is a
    /// matter of filtering this list.
    /// </summary>
    internal static readonly SubscriptionTier[] Tiers =
    [
        new("Self", "vessels.self", SelfTierPaths),
        new("Ais", "vessels.*", AisTierPaths),
        new("Sar", "sar.*", AisTierPaths),
        new("ServerNotifications", "vessels.self", ServerNotificationsTierPaths),
        new("RadarControls", "vessels.self", RadarControlsTierPaths),
        new("Atons", "atons.*", AtonsTierPaths),
        new("BaseStations", "shore.basestations.*", AtonsTierPaths),
        // Resources have no vessel context; the SK server emits
        // delta updates with context = "vessels.self" by default
        // when a resource is PUT/POST/DELETE'd. Subscribing under
        // "*" matches that default and any future server that
        // emits without a context.
        new("Resources", "*", ResourcesTierPaths),
    ];

    /// <summary>Flattened view: every path subscribed for vessels.self.
    /// The raw stream page shows these at first.</summary>
    internal static IReadOnlyList<string> SelfPaths { get; } =
        Tiers.Where(t => t.Context == "vessels.self")
             .SelectMany(t => t.Paths)
             .Distinct(StringComparer.Ordinal)
             .ToArray();

    /// <summary>What the raw stream page can show: every path own boat's
    /// values come on, <see cref="SelfPaths"/> first and then those that
    /// <c>vessels.*</c> brings of it too. The page filters what
    /// arrives and asks the server for nothing: there is no taking a single
    /// path back, as signalk-server ends the whole connection for any
    /// unsubscribe but that of everything.</summary>
    internal static IReadOnlyList<string> OwnBoatPaths { get; } = [.. SelfPaths, .. AisTierPaths];
}
