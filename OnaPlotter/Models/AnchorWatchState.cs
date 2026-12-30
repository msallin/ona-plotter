using OnaPlotter.Utilities;

namespace OnaPlotter.Models;

/// <summary>
/// The anchor watch behind <see cref="NavigationData"/>: the pin and alarm
/// radius of the anchor plugin, and how far the boat is and was from the pin.
/// <para>Does no locking: <see cref="NavigationData"/> calls every mutator
/// under its lock.</para>
/// </summary>
internal sealed class AnchorWatchState(InstrumentReadings instruments, OwnFix fix, TimeProvider time)
{
    private readonly VesselValue<(double Lat, double Lon)?> _pin = new();
    private readonly VesselValue<double?> _maxRadius = new();

    // Since when a distance from the plugin is due: its last one, a new pin, its
    // arming, or the return of the fix.
    private long _pluginDueSince;

    // Whether the held fix may be measured from the held pin. Not a fix of this
    // connection from a pin of an earlier one: that anchor may have been raised
    // in between, and the server says nothing of an anchor it doesn't have. Nor
    // a new pin from the fix before the connection: that is where the boat was
    // then, or another server's boat. The end of a connection changes nothing,
    // nor does the same pin sent again before a fix.
    private bool _isFixOfPin;
    private bool _isFixOfThisConnection;
    private bool _wasFixLive;

    /// <summary>In degrees; null while no anchor is down.</summary>
    public (double Lat, double Lon)? Pin => _pin.Value;

    /// <summary>The alarm radius in metres; null while the watch is not
    /// armed.</summary>
    public double? MaxRadius
    {
        get => _maxRadius.Value;
        set
        {
            if (value is not null && MaxRadius is null) _pluginDueSince = time.GetTimestamp();
            _maxRadius.Value = value;
        }
    }

    /// <summary>The largest <see cref="Distance"/> observed
    /// since the anchor was dropped this session. Helm reads it as
    /// "we drifted to X m at peak; the alarm threshold is Y m" without
    /// having to remember the highest value they saw scrolling. Reset
    /// to null on <see cref="Clear"/> and on a re-drop.</summary>
    public double? PeakRadius { get; private set; }

    public bool IsActive => Pin is not null;

    /// <summary>
    /// The anchor is armed and the boat is within its alarm radius
    /// (<see cref="Distance"/>). Without a live distance, false.
    /// </summary>
    public bool IsLyingToAnchor => IsActive && Distance <= MaxRadius;

    /// <summary>The anchor plugin's measured distance to the anchor
    /// (<c>navigation.anchor.currentRadius</c>); null unless live.</summary>
    public double? CurrentRadius => instruments.Live(InstrumentChannel.AnchorCurrentRadius);

    /// <summary>Last known <see cref="CurrentRadius"/> while younger
    /// than <see cref="InstrumentFreshness.LostAfter"/>.</summary>
    public double? CurrentRadiusLastKnown => instruments.LastKnown(InstrumentChannel.AnchorCurrentRadius);

    /// <summary>How far the boat is from the anchor now: the plugin's
    /// <see cref="CurrentRadius"/>, or while the plugin is silent the
    /// distance of the own live fix from the pin. Null without either.</summary>
    public double? Distance => CurrentRadius ?? (fix.IsLive ? OwnDistance : null);

    /// <summary><see cref="Distance"/>, or the last known one while
    /// younger than <see cref="InstrumentFreshness.LostAfter"/>: the drag
    /// check rides through a short gap on it and stops on a frozen
    /// one.</summary>
    public double? DistanceLastKnown
    {
        get
        {
            if (Distance is double now) return now;
            double? own = instruments.LastKnown(InstrumentChannel.Position) is not null ? OwnDistance : null;
            // The plugin measures by the same GPS, so its last word is no newer
            // than a fix that was live. One that never was may be the server's
            // cache of a dead source.
            return _wasFixLive ? own ?? CurrentRadiusLastKnown : CurrentRadiusLastKnown ?? own;
        }
    }

    /// <summary>The anchor is armed and its plugin has said nothing for
    /// <see cref="InstrumentFreshness.LostAfter"/> in which it could have: this
    /// plotter measures by itself (<see cref="Distance"/>), but the
    /// server's own anchor alarm may be dead. Without a live fix the plugin has
    /// nothing to measure either, so only the time since the fix came back
    /// counts.</summary>
    public bool IsPluginSilent =>
        IsActive && MaxRadius is not null && CurrentRadius is null && Distance is not null
        && time.GetElapsedTime(_pluginDueSince) >= InstrumentFreshness.LostAfter;

    private double? OwnDistance =>
        _isFixOfPin && Pin is { } pin && fix.Position is { } own
            ? GeoMath.HaversineMeters(own.Lat, own.Lon, pin.Lat, pin.Lon)
            : null;

    /// <summary>The connection ended: the next one may be to another
    /// boat's server.</summary>
    public void EndConnection()
    {
        _pin.CarryOver();
        _maxRadius.CarryOver();
        _isFixOfThisConnection = false;
    }

    /// <summary>Drops the anchor watch of an earlier connection. Returns
    /// whether one that stood is over.</summary>
    public bool ForgetLastAnchor()
    {
        // Over too when the next boat's pin came first: the last radius
        // made it look armed.
        bool isWatchOver = IsActive
            && (_pin.IsCarriedOver || (MaxRadius is not null && _maxRadius.IsCarriedOver));
        if (IsActive && _pin.IsCarriedOver) ForgetDistances();
        _pin.ForgetCarriedOver();
        _maxRadius.ForgetCarriedOver();
        return isWatchOver;
    }

    /// <summary>Takes the pin of the plugin.</summary>
    public void ApplyPin(double latitude, double longitude)
    {
        // Re-drop without a Clear in between (plugin upgrade, two clients
        // racing the drop, "move anchor" workflow): the previous-spot peak
        // would otherwise persist into the new location and the HUD would
        // show "Peak 35 m" while the boat is currently swinging at 5 m.
        bool isReDrop = Pin is { } before && !AnchorIdentity.IsSamePin(before.Lat, before.Lon, latitude, longitude);
        bool isNewPin = !IsActive || isReDrop;
        if (isNewPin) _pluginDueSince = time.GetTimestamp();
        if (_isFixOfThisConnection) _isFixOfPin = true;
        else if (isNewPin) _isFixOfPin = false;
        _pin.Value = (latitude, longitude);
        if (isReDrop) ForgetDistances();
    }

    public void Clear()
    {
        _pin.Value = null;
        _maxRadius.Value = null;
        ForgetDistances();
    }

    /// <summary>The plugin measured <see cref="CurrentRadius"/>. Live
    /// readings only: a cached replay is no measurement.</summary>
    public void NotePluginDistance(double meters)
    {
        _pluginDueSince = time.GetTimestamp();
        NoteDistance(meters);
    }

    /// <summary>Looks at a fix just stored.</summary>
    /// <param name="isLive">The fix is live, not from the server's
    /// cache.</param>
    /// <param name="wasLive">The one before it still was.</param>
    public void NoteFix(bool isLive, bool wasLive)
    {
        if (isLive && !wasLive) _pluginDueSince = time.GetTimestamp();
        _isFixOfThisConnection = true;
        _isFixOfPin = !_pin.IsCarriedOver;
        _wasFixLive = isLive;
        if (CurrentRadius is null && Distance is double distance) NoteDistance(distance);
    }

    private void NoteDistance(double meters)
    {
        if (PeakRadius is not double peak || meters > peak) PeakRadius = meters;
    }

    // How far the boat got from one anchor says nothing about the next.
    private void ForgetDistances()
    {
        PeakRadius = null;
        instruments.Forget(InstrumentChannel.AnchorCurrentRadius);
    }
}
