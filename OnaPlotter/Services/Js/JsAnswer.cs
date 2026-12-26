using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.JSInterop;

namespace OnaPlotter.Services.Js;

/// <summary>
/// What comes back from a page function, kept trimmable. JS interop reads a
/// result by reflection, which may find a type of ours cut down, and the trim
/// analyzer does not say so: an object is asked for as a
/// <see cref="JsonElement"/> and read with a generated reader.
/// </summary>
internal static class JsAnswer
{
    /// <summary>What a generic wrapper of <c>InvokeAsync&lt;T&gt;</c> has to
    /// keep of its <c>T</c>, as the framework asks of its own. Only for the
    /// framework's types (<c>bool</c>, <c>string[]</c>); an object of ours goes
    /// through <see cref="ReadObject{T}"/>.</summary>
    public const DynamicallyAccessedMemberTypes ResultMembers =
        DynamicallyAccessedMemberTypes.PublicConstructors
        | DynamicallyAccessedMemberTypes.PublicFields
        | DynamicallyAccessedMemberTypes.PublicProperties;

    /// <summary>The object a function returned; null when it returned none
    /// (<c>null</c>, or nothing at all). An object that cannot be read is a
    /// <see cref="JSException"/>, as from <c>InvokeAsync&lt;T&gt;</c>, so the
    /// caller's guard around the call covers it.</summary>
    public static T? ReadObject<T>(this JsonElement answer, JsonTypeInfo<T> type) where T : class
    {
        if (answer.ValueKind != JsonValueKind.Object) return null;
        try { return answer.Deserialize(type); }
        catch (JsonException ex) { throw new JSException($"Unreadable {typeof(T).Name}: {ex.Message}", ex); }
    }
}
