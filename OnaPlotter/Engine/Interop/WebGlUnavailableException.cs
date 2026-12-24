namespace OnaPlotter.Engine.Interop;

/// <summary>
/// The renderer's module loaded, but the browser gives it no WebGL2 context
/// that fits: none at all, a depth buffer that is too shallow, or shader
/// programs that do not build.
/// </summary>
public sealed class WebGlUnavailableException(Exception inner)
    : Exception("The browser gives the chart no fitting WebGL2 context: " + inner?.Message, inner);
