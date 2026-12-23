namespace OnaPlotter.Services.Api;

/// <summary>The ids this app gives the resources it creates. The server takes
/// a UUID that the client chose in a PUT and creates the resource there, or
/// writes over the one that is there: sent twice, there is one. A POST would
/// have it make up a new id each time.</summary>
public static class ResourceId
{
    public static string New() => Guid.NewGuid().ToString();
}
