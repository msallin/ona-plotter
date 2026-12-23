namespace OnaPlotter.Tests.Engine.Editing;

/// <summary>Shared fixtures for the edit-session tests.</summary>
internal static class EditTestRoutes
{
    /// <summary>
    /// <paramref name="n"/> <c>[lat, lon]</c> rows along the 60th parallel,
    /// about 70 m apart, eastward from 23.4 E: the route the
    /// <c>routeEditLayer.test.js</c> oracle uses.
    /// </summary>
    public static double[][] Along(int n)
    {
        var rows = new double[n][];
        for (int i = 0; i < n; i++) rows[i] = [60.0, 23.4 + i * 0.00125];
        return rows;
    }

    /// <summary>Rows flattened to lat, lon, lat, lon, ... for exact,
    /// order-sensitive comparison.</summary>
    public static double[] Flat(double[][] rows) => rows.SelectMany(r => r).ToArray();
}
