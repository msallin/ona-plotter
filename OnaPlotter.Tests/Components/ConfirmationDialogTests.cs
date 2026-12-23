using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components.Shared;
using OnaPlotter.Services;

namespace OnaPlotter.Tests.Components;

public class ConfirmationDialogTests
{
    [Test]
    public async Task A_Question_Goes_With_The_Page_That_Asked_It()
    {
        using var ctx = new Bunit.BunitContext();
        var confirmations = new ConfirmationService();
        ctx.Services.AddSingleton<IConfirmationService>(confirmations);
        var navigation = ctx.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("map");
        ctx.Render<ConfirmationDialog>();
        var asked = confirmations.ChooseAsync("Restore?", ["Restore", "Discard"]);

        // The page's own query leaves it open.
        navigation.NavigateTo("map?focus=route:r1");
        await Assert.That(confirmations.IsPending).IsTrue();

        navigation.NavigateTo("resources");
        await Assert.That(await asked).IsNull();
        await Assert.That(confirmations.IsPending).IsFalse();
    }
}
