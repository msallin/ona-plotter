using System.Reflection;
using Microsoft.JSInterop;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// The Map page's <see cref="IMapPageCallbacks"/> (contract §10): every
/// member is the page's <c>[JSInvokable]</c> of the same name, so the GL
/// chart and the Leaflet chart reach one body. A callback added to the
/// interface without one, or bound to another method, fails here.
/// </summary>
public class MapPageCallbacksTests
{
    [Test]
    public async Task Every_Callback_Is_The_Pages_JSInvokable_Of_That_Name()
    {
        var page = typeof(OnaPlotter.Components.Pages.Map);
        await Assert.That(typeof(IMapPageCallbacks).IsAssignableFrom(page)).IsTrue();

        var map = page.GetInterfaceMap(typeof(IMapPageCallbacks));
        await Assert.That(map.InterfaceMethods.Length).IsGreaterThan(0);
        for (int i = 0; i < map.InterfaceMethods.Length; i++)
        {
            MethodInfo callback = map.InterfaceMethods[i], target = map.TargetMethods[i];
            await Assert.That(target.Name).IsEqualTo(callback.Name);
            await Assert.That(target.IsPublic).IsTrue();
            var invokable = target.GetCustomAttribute<JSInvokableAttribute>();
            await Assert.That(invokable).IsNotNull();
            // Leaflet calls it by the method's own name.
            await Assert.That(invokable!.Identifier).IsNull();
        }
    }

    [Test]
    public async Task Every_JSInvokable_Of_The_Page_Is_A_Callback()
    {
        var invokables = typeof(OnaPlotter.Components.Pages.Map)
            .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttribute<JSInvokableAttribute>() is not null)
            .Select(m => m.Name)
            .Order()
            .ToArray();
        var callbacks = typeof(IMapPageCallbacks).GetMethods().Select(m => m.Name).Order().ToArray();

        await Assert.That(invokables).IsEquivalentTo(callbacks, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }
}
