using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>The regions of the map in IALA Recommendation R1001: a place in
/// every box, and the neighbours of the other region.</summary>
public class IalaRegionTests
{
    [Test]
    // The Americas.
    [Arguments("New York", 40.5, -74.0, true)]
    [Arguments("San Francisco", 37.8, -122.5, true)]
    [Arguments("Honolulu", 21.3, -157.9, true)]
    [Arguments("Bermuda", 32.4, -64.7, true)]
    [Arguments("St. John's", 47.6, -52.7, true)]
    [Arguments("Panama, Pacific side", 8.9, -79.5, true)]
    [Arguments("Rio de Janeiro", -22.9, -43.2, true)]
    [Arguments("Valparaiso", -33.0, -71.6, true)]
    [Arguments("Galapagos", -0.7, -90.3, true)]
    [Arguments("Easter Island", -27.1, -109.4, true)]
    [Arguments("Stanley", -51.7, -57.8, true)]
    [Arguments("Juneau", 58.3, -134.4, true)]
    [Arguments("St. Lawrence Island", 63.8, -171.7, true)]
    [Arguments("Cape Dyer", 66.6, -61.2, true)]
    [Arguments("Clyde River", 70.5, -68.5, true)]
    [Arguments("Resolute", 74.7, -94.9, true)]
    [Arguments("Attu", 52.9, 173.2, true)]
    [Arguments("Nuuk", 64.2, -51.8, false)]
    [Arguments("Cape Farewell", 59.8, -43.9, false)]
    [Arguments("Upernavik", 72.8, -56.2, false)]
    [Arguments("Qaanaaq", 77.5, -69.3, false)]
    [Arguments("Provideniya", 64.4, -173.2, false)]
    [Arguments("Uelen", 66.2, -169.8, false)]
    [Arguments("Petropavlovsk", 53.0, 158.6, false)]
    [Arguments("Reykjavik", 64.2, -22.0, false)]
    [Arguments("Azores", 38.5, -28.6, false)]
    [Arguments("Cape Verde", 16.9, -25.0, false)]
    [Arguments("Ascension", -7.9, -14.4, false)]
    [Arguments("Papeete", -17.5, -149.6, false)]
    [Arguments("Pago Pago", -14.3, -170.7, false)]
    [Arguments("Pitcairn", -25.1, -130.1, false)]
    // The Philippines.
    [Arguments("Manila", 14.6, 120.9, true)]
    [Arguments("Zamboanga", 6.9, 122.1, true)]
    [Arguments("Kudat", 6.9, 116.8, false)]
    [Arguments("Sandakan", 5.8, 118.1, false)]
    [Arguments("Manado", 1.5, 124.8, false)]
    [Arguments("Guam", 13.5, 144.6, false)]
    // Taiwan and the Ryukyus.
    [Arguments("Kaohsiung", 22.6, 120.3, true)]
    [Arguments("Keelung", 25.2, 121.7, true)]
    [Arguments("Naha", 26.2, 127.7, true)]
    [Arguments("Xiamen", 24.4, 118.1, false)]
    [Arguments("Pingtan", 25.5, 119.8, false)]
    [Arguments("Wenzhou", 28.0, 121.0, false)]
    [Arguments("Shanghai", 31.2, 122.0, false)]
    [Arguments("Hong Kong", 22.3, 114.2, false)]
    // Japan and Korea.
    [Arguments("Tanegashima", 30.7, 131.0, true)]
    [Arguments("Tokyo", 35.5, 139.8, true)]
    [Arguments("Hakodate", 41.8, 140.7, true)]
    [Arguments("Wakkanai", 45.4, 141.7, true)]
    [Arguments("Busan", 35.1, 129.1, true)]
    [Arguments("Incheon", 37.4, 126.5, true)]
    [Arguments("Sokcho", 38.2, 128.6, true)]
    [Arguments("Qingdao", 36.0, 120.3, false)]
    [Arguments("Nampo", 38.7, 125.2, false)]
    [Arguments("Wonsan", 39.2, 127.5, false)]
    [Arguments("Vladivostok", 43.1, 131.9, false)]
    [Arguments("Korsakov", 46.6, 142.8, false)]
    [Arguments("Kunashir", 44.0, 145.8, false)]
    // The edges of a box belong to it: here the Aleutians', which no other touches.
    [Arguments("south edge", 51.0, 175.0, true)]
    [Arguments("north edge", 54.0, 175.0, true)]
    [Arguments("west edge", 52.0, 172.0, true)]
    [Arguments("east edge", 52.0, 180.0, true)]
    // The rest of the world.
    [Arguments("Hamburg", 53.5, 9.9, false)]
    [Arguments("Cape Town", -33.9, 18.4, false)]
    [Arguments("Sydney", -33.9, 151.2, false)]
    [Arguments("Auckland", -36.8, 174.8, false)]
    [Arguments("nowhere", double.NaN, double.NaN, false)]
    public async Task APlace_IsInItsRegion(string place, double lat, double lon, bool isB)
    {
        await Assert.That(IalaRegion.IsB(lat, lon)).IsEqualTo(isB).Because(place);
    }
}
