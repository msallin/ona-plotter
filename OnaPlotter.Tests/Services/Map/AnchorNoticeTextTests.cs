using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>What the helm reads of the anchor.</summary>
public class AnchorNoticeTextTests
{
    private const string NoLogin = "permission denied - check your Signal K login role";
    private const string NoPlugin = "anchor plugin v2.0.0+ required (open Signal K admin -> App Store -> Anchor Alarm)";
    private const string Stopped = ". It stopped a change of the anchor's radius or position - check that and set it again";

    public static IEnumerable<(AnchorNotice Notice, ToastLevel Level, string Text)> Notices()
    {
        yield return (new AnchorNotice.Raised(), ToastLevel.Success, "Anchor raised");
        yield return (new AnchorNotice.RaiseUnanswered(IsSetStopped: false), ToastLevel.Error,
            "No answer to the anchor raise - the anchor watch may be gone, waiting to see");
        yield return (new AnchorNotice.RaiseUnanswered(IsSetStopped: true), ToastLevel.Error,
            "No answer to the anchor raise - the anchor watch may be gone, waiting to see" + Stopped);
        yield return (new AnchorNotice.RaiseNotConfirmed(), ToastLevel.Warning,
            "Anchor raise not confirmed by server - still anchored");
        yield return (new AnchorNotice.RaiseInProgress(), ToastLevel.Warning,
            "The anchor is being raised - radius and position are not sent");
        yield return (new AnchorNotice.DropPending(), ToastLevel.Info,
            "Anchor drop sent - waiting for its position from the server");
        yield return (new AnchorNotice.DropInProgress(), ToastLevel.Info, "Anchor drop already in progress");
        yield return (new AnchorNotice.NoFix(), ToastLevel.Error, "No GPS fix - can't drop anchor");
        yield return (new AnchorNotice.Dropped(IsArmed: true), ToastLevel.Success, "Anchor dropped");
        yield return (new AnchorNotice.Dropped(IsArmed: false), ToastLevel.Success,
            "Anchor dropped - back down, then tap Auto or pick a radius");
        yield return (new AnchorNotice.DropUnanswered(IsCourseActive: false), ToastLevel.Warning,
            "No answer to the anchor drop - waiting to see whether it is down");
        yield return (new AnchorNotice.DropUnanswered(IsCourseActive: true), ToastLevel.Warning,
            "No answer to the anchor drop - waiting to see whether it is down. The course is still active");
        yield return (new AnchorNotice.DroppedElsewhere(), ToastLevel.Warning,
            "An anchor is down already, dropped elsewhere - panel closed");
        yield return (new AnchorNotice.DroppedElsewhere(IsCourseActive: true), ToastLevel.Warning,
            "An anchor is down already, dropped elsewhere - panel closed. The course is still active");
        yield return (new AnchorNotice.CourseNotStopped("busy"), ToastLevel.Error,
            "Stop navigation failed: busy - still navigating");
        yield return (new AnchorNotice.CourseNotStopped(null), ToastLevel.Error,
            "Stop navigation failed: server rejected - still navigating");
        yield return (new AnchorNotice.Moved(), ToastLevel.Success, "Anchor moved");
        yield return (new AnchorNotice.Superseded(AnchorSuperseded.SetElsewhere), ToastLevel.Warning,
            "Alarm radius was set elsewhere - panel closed");
        yield return (new AnchorNotice.Superseded(AnchorSuperseded.ClearedElsewhere), ToastLevel.Warning,
            "Alarm radius was cleared elsewhere - panel closed");
        yield return (new AnchorNotice.Superseded(AnchorSuperseded.RaisedElsewhere), ToastLevel.Warning,
            "Anchor was raised elsewhere - panel closed");
        yield return (new AnchorNotice.Superseded(AnchorSuperseded.MovedElsewhere), ToastLevel.Warning,
            "Anchor was moved elsewhere - panel closed");
        yield return (new AnchorNotice.Superseded(AnchorSuperseded.SetElsewhere, IsAnchorMoved: true), ToastLevel.Warning,
            "Anchor moved; alarm radius was set elsewhere - panel closed");
        yield return (new AnchorNotice.AnchorGone(), ToastLevel.Warning,
            "Anchor was raised by another plotter or the server - panel closed");
        yield return (new AnchorNotice.RadiusChanged(80), ToastLevel.Warning, "Alarm radius changed elsewhere to 80 m");
    }

    public static IEnumerable<(AnchorNotice.Failed Notice, string Text)> Failures()
    {
        yield return (new(AnchorCommand.Raise, ApiResult.Fail("x", 401)), "Raise failed: " + NoLogin);
        yield return (new(AnchorCommand.Drop, ApiResult.Fail("x", 403)), "Drop failed: " + NoLogin);
        yield return (new(AnchorCommand.Move, ApiResult.Fail("x", 404)), "Move anchor failed: " + NoPlugin);
        yield return (new(AnchorCommand.SetRadius, ApiResult.Fail("x", 405)), "Set radius failed: " + NoPlugin);
        yield return (new(AnchorCommand.SetRadius, ApiResult.Fail("too large", 400)), "Set radius failed: too large");
        yield return (new(AnchorCommand.Drop, ApiResult.Fail()), "Drop failed: see browser console");
        yield return (new(AnchorCommand.SetRadius, ApiResult.Fail("too large"), IsAnchorMoved: true),
            "Anchor moved, but the alarm radius is NOT set - Set radius failed: too large");
        yield return (new(AnchorCommand.Raise, ApiResult.Fail("busy"), IsSetStopped: true), "Raise failed: busy" + Stopped);
        yield return (new(AnchorCommand.Raise, ApiResult.Fail("busy"), IsAnchorGone: true),
            "Raise failed: busy. The anchor is gone all the same - there is no anchor watch");
        yield return (new(AnchorCommand.Raise, ApiResult.Fail("busy"), IsAnchorReplaced: true),
            "Raise failed: busy. The anchor was replaced elsewhere meanwhile - check the new one and its radius");
    }

    [Test]
    [MethodDataSource(nameof(Notices))]
    public async Task Each_Notice_Has_Its_Words_And_Level(AnchorNotice notice, ToastLevel level, string text) =>
        await Assert.That(AnchorNoticeText.Of(notice, UnitSystem.NauticalMetric)).IsEqualTo((level, text));

    [Test]
    [MethodDataSource(nameof(Failures))]
    public async Task A_Failure_Says_What_Failed_And_What_To_Do(AnchorNotice.Failed notice, string text) =>
        await Assert.That(AnchorNoticeText.Of(notice, UnitSystem.NauticalMetric)).IsEqualTo((ToastLevel.Error, text));

    [Test]
    public async Task A_Radius_Is_Told_In_The_Helms_Unit() =>
        await Assert.That(AnchorNoticeText.Of(new AnchorNotice.RadiusChanged(30), UnitSystem.NauticalImperialUs).Text)
            .IsEqualTo("Alarm radius changed elsewhere to 98 ft");
}
