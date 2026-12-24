using Microsoft.JSInterop;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests;

public class ModuleImportsTests
{
    private const string Path = "./js/visibility.js";

    [Test]
    public async Task A_Module_That_Failed_Is_Asked_For_Under_A_New_Url()
    {
        var imports = new Imports();
        var js = new ImportJsRuntime(imports);
        imports.Failing.UnionWith([Path, Path + "#1"]);

        await Assert.That(async () => await js.ImportModuleAsync(Path)).Throws<JSException>();
        await Assert.That(async () => await js.ImportModuleAsync(Path)).Throws<JSException>();
        await js.ImportModuleAsync(Path);
        await js.ImportModuleAsync(Path);

        // Once loaded, everyone gets the URL that loaded.
        await Assert.That(imports.Asked).IsEquivalentTo([Path, Path + "#1", Path + "#2", Path + "#2"]);
    }

    [Test]
    public async Task One_Failed_Module_Leaves_The_Others_Their_Url()
    {
        var imports = new Imports();
        var js = new ImportJsRuntime(imports);
        imports.Failing.Add(Path);

        await Assert.That(async () => await js.ImportModuleAsync(Path)).Throws<JSException>();
        await js.ImportModuleAsync("./js/keyValueStore.js");

        await Assert.That(imports.Asked[^1]).IsEqualTo("./js/keyValueStore.js");
    }

    /// <summary>Notes the paths asked for and refuses the
    /// <see cref="Failing"/> ones (kept off the interop type for the
    /// BL0016 analyzer).</summary>
    private sealed class Imports
    {
        public List<string> Asked { get; } = [];
        public HashSet<string> Failing { get; } = [];

        public ValueTask<TValue> Answer<TValue>(string identifier, object?[]? args)
        {
            if (identifier != "import") throw new InvalidOperationException(identifier);
            string path = (string)args![0]!;
            Asked.Add(path);
            return Failing.Contains(path)
                ? ValueTask.FromException<TValue>(new JSException($"import failed: {path}"))
                : ValueTask.FromResult<TValue>(default!);
        }
    }

    private sealed class ImportJsRuntime(Imports imports) : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => imports.Answer<TValue>(identifier, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => imports.Answer<TValue>(identifier, args);
    }
}
