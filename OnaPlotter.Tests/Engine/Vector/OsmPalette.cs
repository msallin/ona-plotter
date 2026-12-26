using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary>The colours of <see cref="OsmBaseStyle"/>'s palettes by
/// name.</summary>
internal static class OsmPalette
{
    extension(StylePalette palette)
    {
        public Rgba Land => palette[(byte)OsmColor.Land];
        public Rgba Water => palette[(byte)OsmColor.Water];
        public Rgba Coast => palette[(byte)OsmColor.Coast];
        public Rgba Ice => palette[(byte)OsmColor.Ice];
        public Rgba Sand => palette[(byte)OsmColor.Sand];
        public Rgba Wetland => palette[(byte)OsmColor.Wetland];
        public Rgba BuiltUp => palette[(byte)OsmColor.BuiltUp];
        public Rgba RoadMajor => palette[(byte)OsmColor.RoadMajor];
        public Rgba RoadMinor => palette[(byte)OsmColor.RoadMinor];
        public Rgba Ferry => palette[(byte)OsmColor.Ferry];
        public Rgba Reserve => palette[(byte)OsmColor.Reserve];
    }
}
