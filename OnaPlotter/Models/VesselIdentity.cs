namespace OnaPlotter.Models;

/// <summary>Who a vessel says it is, each part null while unknown.</summary>
/// <param name="CallSign">The VHF call sign.</param>
public sealed record VesselIdentity(string? Name, string? Mmsi, string? CallSign);
