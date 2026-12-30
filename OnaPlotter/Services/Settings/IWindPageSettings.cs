using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Settings;

/// <summary>
/// Narrow surface for the Wind page only.
/// </summary>
public interface IWindPageSettings
{
    /// <summary>The wind of the page's hero readout, chips and history
    /// charts.</summary>
    WindReference WindHeroMode { get; }

    Task SetWindHeroModeAsync(WindReference value);
}
