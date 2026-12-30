using OnaPlotter.Models;

namespace OnaPlotter.Services.Signalk;

/// <summary>
/// Mirrors the helm's true-vs-magnetic heading / COG preference from
/// settings onto <see cref="NavigationData"/>, which resolves
/// <c>Heading</c> / <c>CourseOverGround</c> from the cached raw values,
/// and nudges listeners when the preference flips so HUDs re-derive
/// without waiting for the next delta.
/// </summary>
internal sealed class HeadingPreferenceSync : IDisposable
{
    private readonly IAppSettings _settings;
    private readonly NavigationData _data;
    private readonly Action _onChanged;

    public HeadingPreferenceSync(IAppSettings settings, NavigationData data, Action onChanged)
    {
        _settings = settings;
        _data = data;
        _onChanged = onChanged;
        Apply();
        settings.OnSettingsChanged += OnSettingsChanged;
    }

    // Raised for any setting; only a flip of these two may cascade through
    // every HUD and alarm rule.
    private void OnSettingsChanged()
    {
        if (_settings.PreferMagneticHeading == _data.PreferMagneticHeading
            && _settings.PreferMagneticCourse == _data.PreferMagneticCourse)
        {
            return;
        }
        Apply();
        _onChanged();
    }

    private void Apply()
    {
        _data.PreferMagneticHeading = _settings.PreferMagneticHeading;
        _data.PreferMagneticCourse = _settings.PreferMagneticCourse;
    }

    public void Dispose() => _settings.OnSettingsChanged -= OnSettingsChanged;
}
