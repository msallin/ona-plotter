using Microsoft.JSInterop;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests;

public class ModuleImportsTests
{
    private const string Path = "./js/visibility.js";

    [Test]
    public async Task A_Module_That_Failed_Is_Asked_For_Under_A_New_Url()
    {
        var js = new ImportRecordingJsRuntime();
        js.Failing.UnionWith([Path, Path + "#1"]);

        await Assert.That(async () => await js.ImportModuleAsync(Path)).Throws<JSException>();
        await Assert.That(async () => await js.ImportModuleAsync(Path)).Throws<JSException>();
        await js.ImportModuleAsync(Path);
        await js.ImportModuleAsync(Path);

        // Once loaded, everyone gets the URL that loaded.
        await Assert.That(js.Imports).IsEquivalentTo([Path, Path + "#1", Path + "#2", Path + "#2"]);
    }

    [Test]
    public async Task One_Failed_Module_Leaves_The_Others_Their_Url()
    {
        var js = new ImportRecordingJsRuntime();
        js.Failing.Add(Path);

        await Assert.That(async () => await js.ImportModuleAsync(Path)).Throws<JSException>();
        await js.ImportModuleAsync("./js/keyValueStore.js");

        await Assert.That(js.Imports[^1]).IsEqualTo("./js/keyValueStore.js");
    }
}
