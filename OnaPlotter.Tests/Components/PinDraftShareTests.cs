using OnaPlotter.Components.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>What a share taken into the dialog of a waypoint leaves under its
/// description.</summary>
public class PinDraftShareTests
{
    // A text shared on by the one who got it has its line of the sender already.
    [Test]
    public async Task A_Description_That_Names_Its_Sender_Already_Does_Not_Get_The_Line_Twice()
    {
        var draft = PinDraft.NewWaypoint(47, 8, CoordinateFormat.Ddm);

        draft.Take(new SharedPin("Buoy", "Green\r\nFrom Ann", 47, 8, "From Ann"));

        await Assert.That(draft.Description).IsEqualTo("Green\r\nFrom Ann");
    }

    [Test]
    public async Task The_Senders_Line_Is_The_Whole_Description_When_There_Is_No_Other()
    {
        var draft = PinDraft.NewWaypoint(47, 8, CoordinateFormat.Ddm);

        draft.Take(new SharedPin("Buoy", null, 47, 8, "From Ann"));

        await Assert.That(draft.Description).IsEqualTo("From Ann");
    }
}
