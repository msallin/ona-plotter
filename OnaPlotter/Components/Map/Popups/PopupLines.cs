using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace OnaPlotter.Components.Map.Popups;

/// <summary>A free-text description with its line breaks kept, as the Leaflet
/// popups' <c>esc(description).replace(/\n/g, '&lt;br/&gt;')</c>: each line as
/// text (never markup), a <c>&lt;br&gt;</c> between lines.</summary>
public static class PopupLines
{
    public static RenderFragment Render(string text) => builder => Write(builder, text);

    private static void Write(RenderTreeBuilder builder, string text)
    {
        int seq = 0;
        int start = 0;
        while (true)
        {
            int nl = text.IndexOf('\n', start);
            builder.AddContent(seq, nl < 0 ? text[start..] : text[start..nl]);
            if (nl < 0) return;
            builder.AddMarkupContent(seq + 1, "<br/>");
            start = nl + 1;
        }
    }
}
