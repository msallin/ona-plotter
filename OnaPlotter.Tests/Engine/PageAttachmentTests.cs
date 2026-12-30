using OnaPlotter.Engine.Interop;

namespace OnaPlotter.Tests.Engine;

/// <summary>What a chart has on the page: there from the module's arrival to
/// the chart's end, whichever comes first.</summary>
public class PageAttachmentTests
{
    private readonly List<string> _calls = [];

    private PageAttachment NewAttachment(int id = 7) => new(() =>
    {
        _calls.Add("attach");
        return id;
    }, i => _calls.Add($"detach {i}"));

    [Test]
    public async Task It_Is_Attached_Once_The_Module_Is_There_And_Detached_Once()
    {
        var attachment = NewAttachment();
        await Assert.That(attachment.Id).IsEqualTo(0);

        await Assert.That(attachment.Attach()).IsTrue();
        await Assert.That(attachment.Id).IsEqualTo(7);
        attachment.Dispose();
        attachment.Dispose();

        await Assert.That(attachment.Id).IsEqualTo(0);
        await Assert.That(string.Join(", ", _calls)).IsEqualTo("attach, detach 7");
    }

    [Test]
    public async Task Disposed_Before_The_Module_Is_There_It_Never_Gets_On_The_Page()
    {
        var attachment = NewAttachment();
        attachment.Dispose();

        await Assert.That(attachment.Attach()).IsFalse();
        await Assert.That(_calls).IsEmpty();
    }

    [Test]
    public async Task Without_A_Place_On_The_Page_There_Is_Nothing_To_Detach()
    {
        var attachment = NewAttachment(id: 0);

        await Assert.That(attachment.Attach()).IsFalse();
        attachment.Dispose();

        await Assert.That(string.Join(", ", _calls)).IsEqualTo("attach");
    }
}
