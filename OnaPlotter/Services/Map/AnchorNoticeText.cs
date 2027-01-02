using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>The words for an <see cref="AnchorNotice"/>.</summary>
public static class AnchorNoticeText
{
    /// <summary>What the helm reads, and how urgent it is.</summary>
    public static (ToastLevel Level, string Text) Of(AnchorNotice notice, UnitSystem units) => notice switch
    {
        AnchorNotice.Raised => (ToastLevel.Success, "Anchor raised"),
        AnchorNotice.RaiseUnanswered r => (ToastLevel.Error,
            "No answer to the anchor raise - the anchor watch may be gone, waiting to see" + StoppedNote(r.IsSetStopped)),
        AnchorNotice.RaiseNotConfirmed =>
            (ToastLevel.Warning, "Anchor raise not confirmed by server - still anchored"),
        AnchorNotice.Failed { Command: AnchorCommand.SetRadius, IsAnchorMoved: true } f =>
            (ToastLevel.Error, "Anchor moved, but the alarm radius is NOT set - " + Describe(f)),
        AnchorNotice.Failed { IsAnchorGone: true } f =>
            (ToastLevel.Error, Describe(f) + ". The anchor is gone all the same - there is no anchor watch"),
        AnchorNotice.Failed { IsAnchorReplaced: true } f =>
            (ToastLevel.Error, Describe(f) + ". The anchor was replaced elsewhere meanwhile - check the new one and its radius"),
        AnchorNotice.Failed f => (ToastLevel.Error, Describe(f) + StoppedNote(f.IsSetStopped)),
        AnchorNotice.RaiseInProgress =>
            (ToastLevel.Warning, "The anchor is being raised - radius and position are not sent"),
        AnchorNotice.DropPending =>
            (ToastLevel.Info, "Anchor drop sent - waiting for its position from the server"),
        AnchorNotice.DropInProgress => (ToastLevel.Info, "Anchor drop already in progress"),
        AnchorNotice.NoFix => (ToastLevel.Error, "No GPS fix - can't drop anchor"),
        AnchorNotice.Dropped d => (ToastLevel.Success, d.IsArmed
            ? "Anchor dropped"
            : "Anchor dropped - back down, then tap Auto or pick a radius"),
        AnchorNotice.DropUnanswered d => (ToastLevel.Warning,
            "No answer to the anchor drop - waiting to see whether it is down" + CourseNote(d.IsCourseActive)),
        AnchorNotice.DroppedElsewhere d => (ToastLevel.Warning,
            "An anchor is down already, dropped elsewhere - panel closed" + CourseNote(d.IsCourseActive)),
        AnchorNotice.CourseNotStopped c =>
            (ToastLevel.Error, $"Stop navigation failed: {c.Error ?? "server rejected"} - still navigating"),
        AnchorNotice.Moved => (ToastLevel.Success, "Anchor moved"),
        AnchorNotice.Superseded s => (ToastLevel.Warning, Describe(s)),
        AnchorNotice.AnchorGone =>
            (ToastLevel.Warning, "Anchor was raised by another plotter or the server - panel closed"),
        AnchorNotice.RadiusChanged r =>
            (ToastLevel.Warning, $"Alarm radius changed elsewhere to {units.Radius(r.Meters)} {units.Length.Symbol}"),
        _ => throw new ArgumentOutOfRangeException(nameof(notice)),
    };

    private static string CourseNote(bool isActive) => isActive ? ". The course is still active" : "";

    private static string StoppedNote(bool isStopped) => isStopped
        ? ". It stopped a change of the anchor's radius or position - check that and set it again" : "";

    private static string Describe(AnchorNotice.Superseded superseded)
    {
        string what = superseded.Why switch
        {
            AnchorSuperseded.SetElsewhere => "Alarm radius was set elsewhere - panel closed",
            AnchorSuperseded.ClearedElsewhere => "Alarm radius was cleared elsewhere - panel closed",
            AnchorSuperseded.RaisedElsewhere => "Anchor was raised elsewhere - panel closed",
            AnchorSuperseded.MovedElsewhere => "Anchor was moved elsewhere - panel closed",
        };
        return superseded.IsAnchorMoved ? "Anchor moved; " + char.ToLowerInvariant(what[0]) + what[1..] : what;
    }

    // The status tells a login role that may not write, and a missing or old
    // plugin, from the rest.
    private static string Describe(AnchorNotice.Failed failed)
    {
        string verb = failed.Command switch
        {
            AnchorCommand.Raise => "Raise",
            AnchorCommand.Drop => "Drop",
            AnchorCommand.Move => "Move anchor",
            AnchorCommand.SetRadius => "Set radius",
        };
        return failed.Result.StatusCode switch
        {
            401 or 403 => $"{verb} failed: permission denied - check your Signal K login role",
            404 or 405 => $"{verb} failed: anchor plugin v2.0.0+ required (open Signal K admin -> App Store -> Anchor Alarm)",
            _ => $"{verb} failed: {failed.Result.Error ?? "see browser console"}",
        };
    }
}
