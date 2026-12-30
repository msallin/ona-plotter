using System.Text.Json;
using OnaPlotter.Utilities;

namespace OnaPlotter.Models;

/// <summary>
/// The active course behind <see cref="NavigationData"/>: next and previous
/// point, the route followed, what the course provider calculated, the
/// arrivals, and whether the server moves the route on by itself.
/// </summary>
internal sealed class CourseState(OwnFix fix, TimeProvider time)
{
    // JSON round-trip + per-plugin recomputation can drift a few µ-deg
    // between deltas for the *same* waypoint. 1e-6 deg ≈ 11 cm - well under
    // any realistic arrival radius and well above round-trip jitter.
    private const double WaypointIdentityEpsilon = 1e-6;

    /// <summary>The longest time to go that means anything, in seconds: 365
    /// days.</summary>
    private const double MaxTimeToGo = 365 * 86_400.0;

    /// <summary>A course that is gone for this long was ended. The replay
    /// after a connect can clear it for a moment before the server sends the
    /// same waypoint again; <see cref="Services.AutoAdvanceService.LiveSettle"/>
    /// allows for the same moment.</summary>
    private static readonly TimeSpan CourseEnded = TimeSpan.FromSeconds(3);

    private readonly RouteStepWatch _routeSteps = new();
    private readonly VesselValue<ServerAutoAdvance?> _serverAutoAdvance = new();

    /// <summary>The waypoint of <see cref="LastArrival"/> can be reached
    /// again.</summary>
    private bool _leftLastArrival;

    /// <summary>An arrival at the next point was told since the course went
    /// there. Unlike <see cref="_leftLastArrival"/> the boat sailing on does
    /// not change it: whoever then moves the route on is late, not at the
    /// waypoint.</summary>
    private bool _toldAtNextPoint;

    /// <summary>The perpendicular was passed when the course was cleared, or
    /// may have been since, the boat being at the waypoint. The server
    /// repeats it after a connect.</summary>
    private bool _perpendicularMayRepeat;

    /// <summary>Within how many metres of its waypoint the boat was at
    /// <see cref="LastArrival"/>, 0 if not known: the circle's radius, or
    /// more where the perpendicular was passed outside it.</summary>
    private double _lastArrivalReach;

    /// <summary>When the course was ended, while there is none.</summary>
    private DateTime? _courseClearedUtc;

    /// <summary>The server reported an arrival before its waypoint was
    /// known.</summary>
    private bool _arrivalLacksWaypoint;

    /// <summary>
    /// Changes whenever the course structure changes (active route, next or
    /// previous point, clear). Lets the REST course seed detect that a delta
    /// moved the course while its GET was in flight, so it can drop the older
    /// snapshot instead of clearing or resurrecting a route.
    /// </summary>
    public int Revision { get; private set; }

    /// <summary>In degrees.</summary>
    public (double Lat, double Lon)? NextPoint { get; private set; }

    /// <summary>In degrees; where the leg starts.</summary>
    public (double Lat, double Lon)? PreviousPoint { get; private set; }

    // What the course provider calculated to the next point: metres, radians,
    // seconds and m/s.
    public double? Distance { get; private set; }
    public double? Bearing { get; set; }
    public double? TimeToGo { get; set => field = TimeToGoOrNull(value); }
    public double? Vmg { get; set; }
    public double? CrossTrackError { get; set; }

    /// <summary>Server-published arrival-circle radius (metres) for the
    /// CURRENT leg. Sourced from <c>navigation.course.arrivalCircle</c>
    /// (SK v2 Course API). Used by the chart's arrival-ring overlay,
    /// the route HUD, and the client-side APPROACH alarm so all three
    /// agree with the radius the server uses to flip
    /// <see cref="ArrivalCircleEntered"/>. Null when the server doesn't
    /// publish the path; there is then no ring, and no APPROACH alarm that
    /// goes by the distance.</summary>
    public double? ArrivalCircleMeters { get; set; }

    /// <summary>True when the boat has crossed the perpendicular line
    /// through the active-leg's destination waypoint. Published by the
    /// course-provider plugin at
    /// <c>navigation.course.calcValues.perpendicularPassed</c>. Drives
    /// the auto-advance logic: a true edge (false -> true) triggers an
    /// automatic move to the next <c>activeRoute/pointIndex</c> when the
    /// user has auto-advance enabled, matching commercial-chartplotter
    /// behaviour.
    /// Null when the plugin isn't installed or hasn't computed the
    /// value for the current leg yet.</summary>
    public bool? PerpendicularPassed { get; private set; }

    /// <summary>True when the boat is inside the arrival circle of the
    /// active-leg's destination. Published by the course-provider plugin
    /// at <c>navigation.course.calcValues.arrivalCircleEntered</c>.
    /// Same auto-advance trigger as <see cref="PerpendicularPassed"/>;
    /// either event fires the jump to the next waypoint. Arrival-circle
    /// radius is set per-waypoint by the route author.</summary>
    public bool? ArrivalCircleEntered { get; private set; }

    /// <summary>The last waypoint the boat reached, or null. Kept when the
    /// course moves on: with auto-advance that can happen before anyone has
    /// looked at the flags. A waypoint is reached again only after the course
    /// went to another one or was ended for a while, or after the boat has
    /// clearly left it (<see cref="HasLeft"/>): at the edge of the circle the
    /// flags come and go, and after a connect the server repeats them.
    /// Without a distance from the server only the course tells. Entering the
    /// circle after the perpendicular was passed far outside it is an arrival
    /// of its own.
    /// <para>The flags don't name their leg. One that is still true from the
    /// leg before counts once the boat is inside the next waypoint's circle.
    /// If the server never resets them and publishes no circle, or the boat
    /// passes outside it, that arrival is missed.</para>
    /// <para>A server that moves the route on by itself sends the flags only at
    /// the last waypoint. At the others its step to the next leg is the
    /// arrival (<see cref="RouteStepWatch"/>).</para></summary>
    public CourseArrival? LastArrival { get; private set; }

    public string? ActiveRouteHref { get; private set; }
    public string? ActiveRouteName { get; private set; }

    /// <summary>Current leg index (0-based) within the active route. Used
    /// by the HUD to render "WP 3 of 7" progress text.</summary>
    public int? ActiveRoutePointIndex { get; private set; }

    /// <summary>Total waypoints in the active route.</summary>
    public int? ActiveRoutePointTotal { get; private set; }

    /// <summary>True when the active route is followed in reverse
    /// (<c>navigation.course.activeRoute.reverse</c>); null when no route
    /// is active or the server did not say. <see cref="ActiveRoutePointIndex"/>
    /// counts in that direction, so restoring a route needs both.</summary>
    public bool? ActiveRouteReverse { get; private set; }

    /// <summary>Distance remaining on the ENTIRE active route (metres).
    /// SignalK v2 path <c>navigation.course.calcValues.route.distance</c>.
    /// Null when there's no active route or when the SK server's
    /// course-provider plugin isn't installed.</summary>
    public double? ActiveRouteDistanceRemaining { get; set; }

    /// <summary>Time-to-go on the ENTIRE active route (seconds). Analogue of
    /// <see cref="TimeToGo"/> but for the route as a whole.</summary>
    public double? ActiveRouteTimeToGo { get; set => field = TimeToGoOrNull(value); }

    /// <summary>Whether, and when, the server moves the route on by itself.
    /// Null while this server has not told. Kept over a reconnect and when the
    /// course is cleared.</summary>
    public ServerAutoAdvance? ServerAutoAdvance => _serverAutoAdvance.Value;

    /// <summary>Changes when the stream tells <see cref="ServerAutoAdvance"/>,
    /// the server agrees to a change or a connection ends. An answer to a
    /// question asked before that is older than what is held.</summary>
    public int ServerAutoAdvanceRevision { get; private set; }

    /// <summary>The server has the boat inside the arrival circle, and that
    /// can be the circle of the next waypoint.
    /// <see cref="ArrivalCircleEntered"/> names no waypoint: a late one is of
    /// the waypoint before.</summary>
    public bool IsInsideNextCircle => ArrivalCircleEntered == true && !IsFarOutsideCircle();

    public static bool IsSameWaypoint((double? Lat, double? Lon) a, (double? Lat, double? Lon) b) =>
        a.Lat is double aLat && a.Lon is double aLon && b.Lat is double bLat && b.Lon is double bLon
        && Math.Abs(aLat - bLat) < WaypointIdentityEpsilon
        && Math.Abs(aLon - bLon) < WaypointIdentityEpsilon;

    /// <summary>Whether a boat <paramref name="distance"/> metres from a
    /// waypoint has clearly left it, having reached it within
    /// <paramref name="reach"/> metres. The margin is for GPS scatter and a
    /// boat that swings or drifts at the edge of the circle.</summary>
    public static bool HasLeft(double distance, double reach) =>
        distance > Math.Max(reach * 1.5, reach + 50);

    /// <summary>The connection ended: the next one may be to another
    /// server.</summary>
    public void EndConnection()
    {
        _serverAutoAdvance.CarryOver();
        ServerAutoAdvanceRevision++;
    }

    /// <summary>Another vessel is own boat from here on, or may be: drops
    /// <see cref="ServerAutoAdvance"/> of an earlier connection.</summary>
    public void ForgetVessel() => _serverAutoAdvance.ForgetCarriedOver();

    /// <summary>Takes the server's distance to the next point. One withdrawn
    /// (null) tells of no arrival and no step of the route.</summary>
    public void ApplyDistance(double? meters)
    {
        Distance = meters;
        if (meters is null) return;
        NoteDistanceForRouteStep();
        NoteLeavingLastArrival(meters.Value);
        NoteArrivalInsideNextCircle(meters.Value);
    }

    public void ApplyPerpendicularPassed(bool value)
    {
        NoteArrivalFlag(isCircle: false, PerpendicularPassed, value, other: ArrivalCircleEntered);
        PerpendicularPassed = value;
    }

    public void ApplyArrivalCircleEntered(bool value)
    {
        NoteArrivalFlag(isCircle: true, ArrivalCircleEntered, value, other: PerpendicularPassed);
        ArrivalCircleEntered = value;
    }

    public void ApplyNextPoint(double latitude, double longitude)
    {
        bool isArrivalKnown = _toldAtNextPoint;
        if (NextPoint is { } before && !IsSameWaypoint(before, (latitude, longitude))) ClearCalculatedToNextPoint();
        NextPoint = (latitude, longitude);
        if (LastArrival is { } last && !IsNextPoint(last)
            || UtcNow() - _courseClearedUtc >= CourseEnded)
        {
            _leftLastArrival = true;
            _toldAtNextPoint = false;
            _perpendicularMayRepeat = false;
        }
        _courseClearedUtc = null;
        NoteArrivalBehind(_routeSteps.NotePoint(latitude, longitude, isArrivalKnown, OwnPlace(), UtcNow()));
        if (_arrivalLacksWaypoint) NoteArrivalOnceKnown();
        Revision++;
    }

    public void ApplyPreviousPoint(double latitude, double longitude)
    {
        PreviousPoint = (latitude, longitude);
        Revision++;
    }

    /// <summary>Clears the previous point. Returns true when it was set
    /// before.</summary>
    public bool ClearPreviousPoint()
    {
        bool had = PreviousPoint is not null;
        PreviousPoint = null;
        Revision++;
        return had;
    }

    /// <summary>Takes the course's <c>activeRoute</c> object, of the stream
    /// or the REST answer:
    /// <code>{"href": "...", "name": "...", "reverse": false, "pointIndex": 0, "pointTotal": 5}</code>
    /// A missing href or name leaves the one held. No reverse means forward,
    /// and a leg or total it does not tell is unknown: neither is ever a value
    /// left from an earlier route or leg. Returns whether anything
    /// changed.</summary>
    public bool ApplyActiveRoute(JsonElement route)
    {
        var before = ActiveRouteState;
        if (route.TextOf("href") is { } href) ApplyActiveRouteHref(href);
        if (route.TextOf("name") is { } name) ApplyActiveRouteName(name);
        // The direction comes before the index, which counts in it.
        ApplyActiveRouteReverse(route.TryGetField("reverse", out var reverse) && reverse.ValueKind == JsonValueKind.True);
        ApplyActiveRoutePointIndex(route.NumberOf("pointIndex") ?? double.NaN);
        ApplyActiveRoutePointTotal(route.NumberOf("pointTotal") ?? double.NaN);
        return ActiveRouteState != before;
    }

    public void ApplyActiveRouteHref(string? href)
    {
        if (ActiveRouteHref is not null && ActiveRouteHref != href)
        {
            // All of the route before. The next one's follow, and it may have
            // none.
            ClearActiveRouteIdentity();
            _routeSteps.ForgetStep();
        }
        ActiveRouteHref = href;
        Revision++;
    }

    /// <summary>A blank name is none: the readers have words of their own for a
    /// route without one.</summary>
    public void ApplyActiveRouteName(string? name)
    {
        ActiveRouteName = string.IsNullOrWhiteSpace(name) ? null : name;
        Revision++;
    }

    public void ApplyActiveRouteReverse(bool reverse)
    {
        if (ActiveRouteReverse is not null && ActiveRouteReverse != reverse)
        {
            ClearRouteTotals();
            _routeSteps.ForgetStep();
        }
        ActiveRouteReverse = reverse;
        Revision++;
    }

    public void ApplyActiveRoutePointIndex(double value)
    {
        int? index = WholeOrNull(value);
        if (ActiveRoutePointIndex is not null && ActiveRoutePointIndex != index) ClearRouteTotals();
        ActiveRoutePointIndex = index;
        NoteArrivalBehind(_routeSteps.NoteIndex(ActiveRouteHref, ActiveRouteReverse, index, UtcNow()));
        Revision++;
    }

    public void ApplyActiveRoutePointTotal(double value)
    {
        ActiveRoutePointTotal = WholeOrNull(value);
        Revision++;
    }

    /// <summary>
    /// Clears the active-route identity and route totals while keeping
    /// the next point: the server switched from a route to a single
    /// go-to waypoint. Returns true when anything was set before.
    /// </summary>
    public bool ClearActiveRoute()
    {
        bool had = ActiveRouteState != default
            || ActiveRouteDistanceRemaining is not null || ActiveRouteTimeToGo is not null;
        ClearActiveRouteIdentity();
        _routeSteps.Forget();
        Revision++;
        return had;
    }

    /// <summary>
    /// Resets all course/route fields when a route is deactivated.
    /// </summary>
    public void Clear()
    {
        ClearActiveRouteIdentity();
        _routeSteps.Forget();
        NextPoint = null;
        PreviousPoint = null;
        ClearCalculatedToNextPoint();
        _perpendicularMayRepeat = (PerpendicularPassed ?? _perpendicularMayRepeat) || !_leftLastArrival;
        PerpendicularPassed = null;
        ArrivalCircleEntered = null;
        _arrivalLacksWaypoint = false;
        _courseClearedUtc ??= UtcNow();
        ArrivalCircleMeters = null;
        Revision++;
    }

    /// <summary>Takes <see cref="ServerAutoAdvance"/> from the stream.</summary>
    public void ApplyServerAutoAdvance(ServerAutoAdvance told)
    {
        _serverAutoAdvance.Value = told;
        ServerAutoAdvanceRevision++;
    }

    /// <summary>Takes <see cref="ServerAutoAdvance"/> as this plotter just set
    /// it on the server, unless the stream told another value meanwhile. A
    /// question asked before is older from here on.</summary>
    /// <param name="accepted">What the server agreed to.</param>
    /// <param name="revisionBefore"><see cref="ServerAutoAdvanceRevision"/>
    /// when it was sent.</param>
    public void AcceptServerAutoAdvance(ServerAutoAdvance accepted, int revisionBefore)
    {
        if (ServerAutoAdvanceRevision == revisionBefore) ApplyServerAutoAdvance(accepted);
    }

    /// <summary>Takes <see cref="ServerAutoAdvance"/> from a REST answer unless
    /// something newer is known.</summary>
    /// <param name="answer">Null when the server answered without it. What an earlier
    /// connection told is then forgotten, as this may be another version of the
    /// server; what this one told stays.</param>
    /// <param name="revisionBefore"><see cref="ServerAutoAdvanceRevision"/>
    /// when the server was asked.</param>
    /// <returns>Whether it changed.</returns>
    public bool SeedServerAutoAdvance(ServerAutoAdvance? answer, int revisionBefore)
    {
        if (ServerAutoAdvanceRevision != revisionBefore) return false;
        var before = ServerAutoAdvance;
        // An equal one is taken too: it is this connection's now.
        if (answer is null) _serverAutoAdvance.ForgetCarriedOver();
        else _serverAutoAdvance.Value = answer;
        return ServerAutoAdvance != before;
    }

    private DateTime UtcNow() => time.GetUtcNow().UtcDateTime;

    private (string?, string?, bool?, int?, int?) ActiveRouteState =>
        (ActiveRouteHref, ActiveRouteName, ActiveRouteReverse, ActiveRoutePointIndex, ActiveRoutePointTotal);

    /// <summary>A time to go, or null for one that means nothing. The course
    /// provider divides by a speed that may be almost zero, and an arrival
    /// after the year 9999 is no date.</summary>
    private static double? TimeToGoOrNull(double? seconds) => seconds is >= 0 and <= MaxTimeToGo ? seconds : null;

    // Round, not truncate: a plugin's 2.999999 is leg 3. The finite check
    // stops NaN from becoming leg 0.
    private static int? WholeOrNull(double value) => double.IsFinite(value) ? (int)Math.Round(value) : null;

    /// <summary>Forgets which route is followed, and its totals.</summary>
    private void ClearActiveRouteIdentity()
    {
        ActiveRouteHref = null;
        ActiveRouteName = null;
        ActiveRoutePointIndex = null;
        ActiveRoutePointTotal = null;
        ActiveRouteReverse = null;
        ClearRouteTotals();
    }

    /// <summary>Forgets the route's totals: they are of the route, direction
    /// or leg before.</summary>
    private void ClearRouteTotals()
    {
        ActiveRouteDistanceRemaining = null;
        ActiveRouteTimeToGo = null;
    }

    /// <summary>What the server calculated to one waypoint is wrong for
    /// another; the values for that one follow with its next
    /// calculation.</summary>
    private void ClearCalculatedToNextPoint()
    {
        Distance = null;
        Bearing = null;
        TimeToGo = null;
        Vmg = null;
        CrossTrackError = null;
    }

    /// <summary>Looks at one arrival flag before it is stored: the first of
    /// the two that becomes true is an arrival.</summary>
    private void NoteArrivalFlag(bool isCircle, bool? before, bool value, bool? other)
    {
        if (!value)
        {
            if (other != true) _arrivalLacksWaypoint = false;
            return;
        }
        if (before == true) return;
        // The perpendicular can stay passed while the boat comes back into
        // the circle. At another waypoint it may be of the leg before; there
        // the distance decides.
        if (other == true && !(isCircle && IsLastArrivalNextPoint())) return;
        if (!IsLastArrivalAgain(isCircle, wasUnknown: before is null)) NoteArrival(isCircle);
    }

    private bool IsLastArrivalNextPoint() => LastArrival is { } last && IsNextPoint(last);

    /// <summary>Whether a flag at the next point tells of
    /// <see cref="LastArrival"/> once more. The circle counts anew once the
    /// boat had left. The perpendicular stays passed however far the boat
    /// goes on, so one from before a connect comes again.</summary>
    private bool IsLastArrivalAgain(bool insideCircle, bool wasUnknown) =>
        IsLastArrivalNextPoint()
        && (insideCircle
            ? !_leftLastArrival && !WasLastArrivalFarOutsideCircle()
            : !_leftLastArrival || (wasUnknown && _perpendicularMayRepeat));

    /// <summary>The perpendicular was passed far outside the
    /// circle.</summary>
    private bool WasLastArrivalFarOutsideCircle() =>
        ArrivalCircleMeters is { } circle && HasLeft(_lastArrivalReach, circle);

    private void NoteLeavingLastArrival(double distance)
    {
        // The distance can be of the leg before, or come before the circle.
        if (IsInsideNextCircle || (ArrivalCircleMeters is null && _lastArrivalReach == 0)) return;
        if (IsLastArrivalNextPoint()
            && HasLeft(distance, Math.Max(ArrivalCircleMeters ?? 0, _lastArrivalReach)))
            _leftLastArrival = true;
    }

    /// <summary>A flag that is true when the course moves on may be of the
    /// leg before. The distance to the new waypoint tells whether the boat
    /// is there as well.</summary>
    private void NoteArrivalInsideNextCircle(double distance)
    {
        if ((PerpendicularPassed == true || ArrivalCircleEntered == true)
            && distance <= ArrivalCircleMeters
            && ArrivalCircleMeters > 0
            && !IsLastArrivalAgain(insideCircle: true, wasUnknown: false))
            NoteArrival(insideCircle: true);
    }

    /// <summary>By the boat's own position. False as well while one of the
    /// positions or the circle is not known.</summary>
    private bool IsFarOutsideCircle() =>
        ArrivalCircleMeters is { } circle && fix.Position is { } own && NextPoint is { } next
        && HasLeft(GeoMath.HaversineMeters(own.Lat, own.Lon, next.Lat, next.Lon), circle);

    /// <summary>The waypoint of an arrival reported before it. After a
    /// connect the flags can come first; the waypoint then tells the replay
    /// of a known arrival from a new one.</summary>
    private void NoteArrivalOnceKnown()
    {
        bool insideCircle = ArrivalCircleEntered == true;
        if (IsLastArrivalAgain(insideCircle, wasUnknown: true)) _arrivalLacksWaypoint = false;
        else NoteArrival(insideCircle);
    }

    private bool IsNextPoint(CourseArrival arrival) =>
        NextPoint is { } next && IsSameWaypoint((arrival.Latitude, arrival.Longitude), next);

    private void NoteArrival(bool insideCircle)
    {
        _arrivalLacksWaypoint = NextPoint is null;
        if (NextPoint is not { } next) return;
        if (insideCircle && IsFarOutsideCircle()) return;
        LastArrival = new(next.Lat, next.Lon, UtcNow(), _routeSteps.IndexOfPoint(UtcNow()));
        _lastArrivalReach = insideCircle
            ? ArrivalCircleMeters ?? Distance ?? 0
            : Math.Max(ArrivalCircleMeters ?? 0, Distance ?? 0);
        _leftLastArrival = false;
        _toldAtNextPoint = true;
        _perpendicularMayRepeat = false;
    }

    /// <summary>The boat's place for <see cref="_routeSteps"/>.</summary>
    private RouteStepWatch.Sighting OwnPlace()
    {
        var own = fix.IsLive ? fix.Position : null;
        return new(own?.Lat, own?.Lon, ArrivalCircleMeters);
    }

    private void NoteDistanceForRouteStep()
    {
        if (ServerAutoAdvance is { AdvancesRoutes: true })
            NoteArrivalBehind(_routeSteps.NoteDistance(
                OwnPlace() with { Distance = Distance, CrossTrack = CrossTrackError }, UtcNow()));
    }

    /// <summary>The server moved the route on from a waypoint the boat had
    /// reached. On a server that does not do so it was the helm or a plotter,
    /// after a flag that told the arrival.</summary>
    private void NoteArrivalBehind(RouteStepWatch.Reached? behind)
    {
        if (behind is not { } reached || ServerAutoAdvance is not { AdvancesRoutes: true }) return;
        LastArrival = new(reached.Latitude, reached.Longitude, UtcNow(), reached.Index);
        _lastArrivalReach = ArrivalCircleMeters ?? 0;
        // The course is at another waypoint already.
        _leftLastArrival = true;
        _toldAtNextPoint = false;
        _perpendicularMayRepeat = false;
    }
}
