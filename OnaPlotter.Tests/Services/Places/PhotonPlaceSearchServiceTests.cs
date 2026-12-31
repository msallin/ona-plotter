using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Services.Places;

namespace OnaPlotter.Tests.Services.Places;

/// <summary>
/// Pins the Photon client: the request's address and what is made of the
/// answer. The failure policy is <c>ResourceHttp</c>'s and tested there.
/// </summary>
public class PhotonPlaceSearchServiceTests
{
    [Test]
    public async Task TryMapFeature_Returns_Result_For_Well_Formed_Feature()
    {
        var feature = new PhotonFeature(
            new PhotonGeometry([13.388860, 52.517037]),  // [lon, lat]
            new PhotonProperties(
                Name: "Berlin",
                City: null,
                State: "Berlin",
                Country: "Germany"));

        var result = PhotonPlaceSearchService.TryMapFeature(feature);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Name).IsEqualTo("Berlin");
        await Assert.That(result.Lat).IsEqualTo(52.517037);
        await Assert.That(result.Lon).IsEqualTo(13.388860);
        await Assert.That(result.Source).IsEqualTo(PlaceSource.Photon);
    }

    [Test]
    public async Task TryMapFeature_Null_When_Coords_Missing_Or_Short()
    {
        var noCoords = new PhotonFeature(
            new PhotonGeometry(null),
            new PhotonProperties(Name: "X", null, null, null));
        await Assert.That(PhotonPlaceSearchService.TryMapFeature(noCoords)).IsNull();

        var oneCoord = new PhotonFeature(
            new PhotonGeometry([12.0]),
            new PhotonProperties(Name: "X", null, null, null));
        await Assert.That(PhotonPlaceSearchService.TryMapFeature(oneCoord)).IsNull();
    }

    [Test]
    public async Task TryMapFeature_Null_When_Name_Missing()
    {
        var noName = new PhotonFeature(
            new PhotonGeometry([1.0, 1.0]),
            new PhotonProperties(Name: null, null, null, null));
        await Assert.That(PhotonPlaceSearchService.TryMapFeature(noName)).IsNull();

        var blankName = new PhotonFeature(
            new PhotonGeometry([1.0, 1.0]),
            new PhotonProperties(Name: "   ", null, null, null));
        await Assert.That(PhotonPlaceSearchService.TryMapFeature(blankName)).IsNull();
    }

    [Test]
    public async Task TryMapFeature_Null_On_Out_Of_Range_Coords()
    {
        // Photon shouldn't ship these but the SK chart-resource path
        // taught us not to trust upstream coordinate sanity.
        var badLat = new PhotonFeature(
            new PhotonGeometry([0.0, 91.0]),
            new PhotonProperties(Name: "ImpossibleNorth", null, null, null));
        await Assert.That(PhotonPlaceSearchService.TryMapFeature(badLat)).IsNull();
    }

    [Test]
    [Arguments("Fowl Cay", "Exuma", null, "Bahamas", "Fowl Cay - Exuma, Bahamas")]
    // the state stands in for a missing city
    [Arguments("Berlin", null, "Berlin", "Germany", "Berlin - Berlin, Germany")]
    [Arguments("Greenland Sea", null, null, "International", "Greenland Sea - International")]
    [Arguments("Cala d'Or", "Santanyi", null, null, "Cala d'Or - Santanyi")]
    public async Task BuildDisplayLabel_JoinsWhatIsThere(
        string name, string? city, string? state, string? country, string expected)
    {
        var props = new PhotonProperties(
            Name: name,
            City: city,
            State: state,
            Country: country);
        await Assert.That(PhotonPlaceSearchService.BuildDisplayLabel(name, props))
            .IsEqualTo(expected);
    }

    [Test]
    public async Task BuildDisplayLabel_Just_Name_When_No_Decorations()
    {
        await Assert.That(PhotonPlaceSearchService.BuildDisplayLabel("Solo", null))
            .IsEqualTo("Solo");
    }

    [Test]
    public async Task SearchAsync_Empty_Query_Returns_Empty()
    {
        // No HTTP call should fire on whitespace input. Using a
        // throw-on-call HttpClient asserts the short-circuit.
        var http = new HttpClient(new ThrowingHandler());
        var svc = new PhotonPlaceSearchService(http, NullLogger<PhotonPlaceSearchService>.Instance);
        var results = await svc.SearchAsync("   ");
        await Assert.That(results.Count).IsEqualTo(0);
    }

    [Test]
    public async Task SearchAsync_AsksForPlacesAndForWhatABoatGoesTo()
    {
        var handler = new RecordingHandler();
        var svc = new PhotonPlaceSearchService(new HttpClient(handler), NullLogger<PhotonPlaceSearchService>.Instance);

        await svc.SearchAsync("Studland Bay");

        await Assert.That(handler.LastRequest!.RequestUri!.AbsoluteUri).IsEqualTo(
            "https://photon.komoot.io/api/?q=Studland%20Bay&limit=10&dedupe&osm_tag=place"
            + "&osm_tag=leisure:marina&osm_tag=natural:bay&osm_tag=natural:cape&osm_tag=landuse:harbour");
    }

    [Test]
    public async Task SearchAsync_Appends_LatLon_When_Position_Available()
    {
        // Position thunk returns the helm's current fix -> URL gets
        // &lat=&lon= so Photon biases results by proximity.
        var handler = new RecordingHandler();
        var http = new HttpClient(handler);
        var svc = new PhotonPlaceSearchService(
            http,
            NullLogger<PhotonPlaceSearchService>.Instance,
            // To about 10 cm.
            selfPosition: () => (52.38790049, 13.0582009));

        await svc.SearchAsync("marina");

        await Assert.That(handler.LastRequest!.RequestUri!.AbsoluteUri).IsEqualTo(
            "https://photon.komoot.io/api/?q=marina&limit=10&dedupe&osm_tag=place"
            + "&osm_tag=leisure:marina&osm_tag=natural:bay&osm_tag=natural:cape&osm_tag=landuse:harbour"
            + "&lat=52.3879&lon=13.058201");
    }

    [Test]
    public async Task SearchAsync_WithoutAUsablePosition_SkipsLatLon()
    {
        // No provider, no position fix yet, or not a number: Photon then ranks
        // globally, and the URL stays valid.
        (string Case, Func<(double Lat, double Lon)?>? SelfPosition)[] providers =
        [
            ("no provider", null),
            ("no fix", () => null),
            ("not a number", () => (double.NaN, 13.0582)),
        ];
        foreach (var (name, selfPosition) in providers)
        {
            var handler = new RecordingHandler();
            var svc = new PhotonPlaceSearchService(
                new HttpClient(handler),
                NullLogger<PhotonPlaceSearchService>.Instance,
                selfPosition: selfPosition);

            await svc.SearchAsync("marina");

            var url = handler.LastRequest!.RequestUri!.AbsoluteUri;
            await Assert.That(url).DoesNotContain("lat=").Because(name);
            await Assert.That(url).DoesNotContain("lon=").Because(name);
        }
    }

    [Test]
    public async Task SearchAsync_MapsTheHitsItCanShow()
    {
        const string body = """
            {"type":"FeatureCollection","features":[
              {"geometry":{"type":"Point","coordinates":[3.0,39.4]},
               "properties":{"name":"Marina de Cala d'Or","city":"Santanyi","country":"Spain","osm_id":1}},
              null,
              {"properties":{"name":"Nowhere"}},
              {"geometry":{"type":"Point","coordinates":[3.0,39.4]}},
              {"geometry":{"type":"Point","coordinates":[3.0,39.4]},"properties":{}}
            ]}
            """;
        var svc = new PhotonPlaceSearchService(
            ApiTestHelpers.JsonClient(_ => body), NullLogger<PhotonPlaceSearchService>.Instance);

        var results = await svc.SearchAsync("marina");

        await Assert.That(results).IsEquivalentTo([new PlaceResult(
            "Marina de Cala d'Or", "Marina de Cala d'Or - Santanyi, Spain", 39.4, 3.0, PlaceSource.Photon)]);
    }

    [Test]
    [Arguments("{}")]
    [Arguments("null")]
    public async Task SearchAsync_AnAnswerWithoutHits_FindsNothing(string body)
    {
        var svc = new PhotonPlaceSearchService(
            ApiTestHelpers.JsonClient(_ => body), NullLogger<PhotonPlaceSearchService>.Instance);

        await Assert.That(await svc.SearchAsync("marina")).IsEmpty();
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => throw new InvalidOperationException("HttpClient should not have been called");
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastRequest = request;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"features\":[]}", System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }
}
