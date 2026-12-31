using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace OnaPlotter.Components.Map.Popups;

/// <summary>A free-text description with its line breaks kept: each line as
/// text (never markup), a <c>&lt;br&gt;</c> between lines.</summary>
public static class PopupLines
{
    public static RenderFragment Render(string text) => builder => Write(builder, text);

    private static void Write(RenderTreeBuilder builder, string text)
    {
        int start = 0;
        while (true)
        {
            int nl = text.IndexOf('\n', start);
            builder.AddContent(0, nl < 0 ? text[start..] : text[start..nl]);
            if (nl < 0) return;
            builder.AddMarkupContent(1, "<br/>");
            start = nl + 1;
        }
    }
}
