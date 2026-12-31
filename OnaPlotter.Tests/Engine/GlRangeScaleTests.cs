using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using OnaPlotter.Engine.Interop;

namespace OnaPlotter.Tests.Engine;

/// <summary>The range-scale chip on the page, whose module may come after the
/// first readings.</summary>
[SupportedOSPlatform("browser")]
public class GlRangeScaleTests
{
    private readonly HeldModules _modules = new();
    private readonly RecordingLogger<GlRangeScaleTests> _log = new();
    private readonly List<string> _calls = [];

    private string Calls => string.Join(", ", _calls);

    private GlRangeScale NewChip(int mounted = 4) => new("mapDiv", _log, _modules.Loader, new(
        Mount: element =>
        {
            _calls.Add($"mount {element}");
            return mounted;
        },
        Update: (id, label, width, zoom) => _calls.Add($"update {id} {label} {width} {zoom}"),
        Show: id => _calls.Add($"show {id}"),
        Linger: (id, ms) => _calls.Add($"linger {id} {ms}"),
        SetHidden: (id, hidden) => _calls.Add($"hidden {id} {hidden}"),
        Unmount: id => _calls.Add($"unmount {id}")));

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Chip_That_Mounts_Late_Shows_The_Last_Reading_And_Stays_Hidden_If_It_Was(bool hidden)
    {
        var chip = NewChip();
        chip.Update("1 nm", 80, 12);
        chip.Update("0.5 nm", 90, 13);
        chip.SetHidden(true);
        chip.SetHidden(hidden);
        chip.Show();
        chip.Linger(700);
        await Assert.That(_calls).IsEmpty();

        _modules.Arrive();

        await Assert.That(Calls).IsEqualTo("mount mapDiv, update 4 0.5 nm 90 13" + (hidden ? ", hidden 4 True" : ""));
    }

    [Test]
    public async Task A_Mounted_Chip_Follows_Each_Call_Until_It_Is_Disposed()
    {
        _modules.Arrive();
        var chip = NewChip();
        // No reading yet: an empty one.
        await Assert.That(Calls).IsEqualTo("mount mapDiv, update 4  0 0");
        _calls.Clear();

        chip.Update("0.5 nm", 90, 13);
        chip.Show();
        chip.Linger(700);
        chip.SetHidden(true);
        chip.Dispose();
        chip.Show();

        await Assert.That(Calls).IsEqualTo("update 4 0.5 nm 90 13, show 4, linger 4 700, hidden 4 True, unmount 4");
    }

    [Test]
    public async Task Without_The_Maps_Element_There_Is_No_Chip_And_The_Log_Says_So()
    {
        var chip = NewChip(mounted: 0);
        _modules.Arrive();
        chip.Show();

        await Assert.That(Calls).IsEqualTo("mount mapDiv");
        await Assert.That(_log.Entries.Single().Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(_log.Entries[0].Message).Contains("#mapDiv");
    }
}
