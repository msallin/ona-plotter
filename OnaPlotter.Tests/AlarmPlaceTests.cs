using OnaPlotter.Services.Alarms;

namespace OnaPlotter.Tests;

public class AlarmPlaceTests
{
    [Test]
    [Arguments("Highwater", "Engine Room", "Engine Room")]
    [Arguments("", "Engine Room", "Engine Room")]
    [Arguments("Highwater", null, null)]
    [Arguments("Highwater", "", null)]
    // Named already: anywhere, in any case, up to all of the message.
    [Arguments("Highwater ER port", "ER Port", null)]
    [Arguments("Engine room: highwater", "Engine Room", null)]
    [Arguments("ENGINE ROOM", "Engine Room", null)]
    [Arguments("Feu dans la cuisinière", "CUISINIÈRE", null)]
    // Inside a longer word or number it is not named.
    [Arguments("Highwater", "ER", "ER")]
    [Arguments("Ventilation off", "Vent", "Vent")]
    [Arguments("Bilge 12", "Bilge 1", "Bilge 1")]
    [Arguments("Überlauf", "berlauf", "berlauf")]
    [Arguments("Highwater ER", "ER", null)]
    // An edge that is no letter or digit ends no word.
    [Arguments("Bilge pump (Main) on", "(Main)", null)]
    [Arguments("Bilge pump2(Main)on", "(Main)", null)]
    [Arguments("Main bilge pump on", "(Main)", "(Main)")]
    public async Task For_Is_The_Location_Unless_The_Message_Names_It(string message, string? location, string? place)
    {
        await Assert.That(AlarmPlace.For(message, location)).IsEqualTo(place);
    }
}
