using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using OnaPlotter.Engine;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// The engine's layering, enforced: no type in <c>OnaPlotter.Engine.*</c>
/// may reference the app above it (Services, Components, Models), ASP.NET
/// Core or JS interop (<c>Microsoft.JSInterop</c>, and the
/// <c>[JSImport]</c>/<c>[JSExport]</c> namespace), except the three
/// namespaces whose job is to meet the app: <c>.Layers</c> (layers drawing
/// app data), <c>.Facades</c> (the engine behind the app's interfaces) and
/// <c>.Interop</c> (the browser).
/// <para>A reference is any use the compiled code makes of a type: base
/// types, interfaces, generic constraints, fields, properties, events,
/// signatures, attributes (on every member and parameter, with their
/// <c>typeof</c> arguments), locals and every type, method or field a
/// method body names (its IL), compiler-made closure and state-machine
/// types included. A token the scan cannot resolve fails it, so it is never
/// blind by accident.</para>
/// <para>Constants are inlined by the compiler, so a second test reads the
/// sources: no <c>using</c> or qualified name of a forbidden namespace in a
/// non-exempt engine file.</para>
/// </summary>
public class EngineLayeringTests
{
    private const string EngineNamespace = "OnaPlotter.Engine";

    private static readonly string[] ExemptNamespaces =
        ["OnaPlotter.Engine.Layers", "OnaPlotter.Engine.Facades", "OnaPlotter.Engine.Interop"];

    private static readonly string[] Forbidden =
    [
        "OnaPlotter.Services", "OnaPlotter.Components", "OnaPlotter.Models", "Microsoft.AspNetCore", "Microsoft.JSInterop",
        "System.Runtime.InteropServices.JavaScript",
    ];

    [Test]
    public async Task Engine_References_No_App_Layer_Above_It()
    {
        var violations = Violations().Select(v => $"{v.From} -> {v.To}").Distinct().Order().ToList();
        await Assert.That(violations).IsEmpty().Because(string.Join(Environment.NewLine, violations));
    }

    [Test]
    public async Task Engine_Sources_Name_No_App_Layer_Above_It()
    {
        // using directives and qualified names, comments and literals left
        // out: what the compiler inlines (a const) leaves no IL reference.
        var offenders = SourceReferences(exempt: false).Where(r => IsForbidden(r.Used)).Select(r => $"{r.File}: {r.Used}").ToList();
        await Assert.That(offenders).IsEmpty().Because(string.Join(Environment.NewLine, offenders));
        // Not a blind scan: it sees what the exempt namespaces import.
        await Assert.That(SourceReferences(exempt: true).Any(r => r.Used == "OnaPlotter.Services.Map")).IsTrue();
    }

    [Test]
    public async Task The_Scan_Sees_References_Wherever_The_Compiler_Puts_Them()
    {
        // The detector itself: a type that names Services only in a method
        // body (a call, a closure), in an attribute's typeof, on a parameter
        // or in a generic constraint is caught, so a clean result above is
        // not a blind scanner.
        var closures = typeof(ScanProbe<>).GetNestedTypes(BindingFlags.NonPublic);
        await Assert.That(closures.Length).IsGreaterThan(0);
        var refs = ReferencedTypes(typeof(ScanProbe<>)).Concat(closures.SelectMany(ReferencedTypes)).Select(t => t.FullName).ToHashSet();
        await Assert.That(refs).Contains(typeof(OnaPlotter.Services.HandledErrorLogging).FullName);
        await Assert.That(refs).Contains(typeof(OnaPlotter.Services.Map.TickFailureReporter).FullName);
        await Assert.That(refs).Contains(typeof(OnaPlotter.Services.ToastService).FullName);
        await Assert.That(refs).Contains(typeof(OnaPlotter.Services.IToastService).FullName);
        await Assert.That(refs).Contains(typeof(OnaPlotter.Services.Js.MapEngineFactory).FullName);
    }

    [Test]
    public async Task The_Source_Scan_Skips_Literals_But_Not_Code()
    {
        // A quote inside a char literal, a verbatim or a raw string must not
        // swallow the code after it.
        const string code = "var q = '\"'; var v = @\"a\"\"b\"; var r = \"\"\"\n x \"\"\"; OnaPlotter.Services.X.Y();";
        await Assert.That(Qualified.Matches(Literals.Replace(code, " ")).Select(m => m.Value)).IsEquivalentTo(["OnaPlotter.Services.X.Y"]);
        await Assert.That(Qualified.Matches(Literals.Replace("// OnaPlotter.Services.X\n\"OnaPlotter.Models.Y\"", " ")).Count).IsEqualTo(0);
    }

    // Comments, raw strings, verbatim strings (with "" escapes), regular
    // strings and char literals, in that order of precedence.
    private static readonly Regex Literals = new(
        @"//[^\n]*|/\*.*?\*/|""""""[\s\S]*?""""""|@""(?:[^""]|"""")*""|\$?""(?:[^""\\\n]|\\.)*""|'(?:[^'\\\n]|\\.)+'",
        RegexOptions.Singleline);

    private static readonly Regex Qualified = new(
        @"\b(OnaPlotter\.(?:Services|Components|Models)(?:\.\w+)*|Microsoft\.(?:AspNetCore|JSInterop)(?:\.\w+)*"
        + @"|System\.Runtime\.InteropServices\.JavaScript(?:\.\w+)*)");

    // (file, a namespace or type it names) for every engine source of an
    // exempt namespace, or of the others.
    private static IEnumerable<(string File, string Used)> SourceReferences(bool exempt)
    {
        string root = Path.Combine(RenderPartsTests.RepoRoot(), "OnaPlotter", "Engine");
        foreach (var path in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            string code = Literals.Replace(File.ReadAllText(path), " ");
            var ns = Regex.Match(code, @"^namespace ([\w.]+);", RegexOptions.Multiline).Groups[1].Value;
            if (ExemptNamespaces.Any(e => InNamespace(ns, e)) != exempt) continue;
            foreach (Match m in Qualified.Matches(code))
                yield return (Path.GetRelativePath(root, path), m.Value);
        }
    }

    private static bool IsForbidden(string name) =>
        Forbidden.Any(f => name == f || name.StartsWith(f + ".", StringComparison.Ordinal));

    private static bool InNamespace(string ns, string of) => ns == of || ns.StartsWith(of + ".", StringComparison.Ordinal);

    private static IEnumerable<(Type From, Type To)> Violations()
    {
        var engine = typeof(MapCamera).Assembly.GetTypes()
            .Where(t => InNamespace(t.Namespace ?? "", EngineNamespace) && !ExemptNamespaces.Any(e => InNamespace(t.Namespace ?? "", e)));
        foreach (var type in engine)
        {
            foreach (var used in ReferencedTypes(type))
            {
                // Arrays, by-refs and constructed generics are reported
                // through their parts, which the scan adds on their own.
                if (used.HasElementType || used.IsConstructedGenericType || used.IsGenericParameter) continue;
                if (IsForbidden(used.FullName ?? used.Name)) yield return (type, used);
            }
        }
    }

    // --- Reference collection ------------------------------------------------------

    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
        | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(o => o.Value);

    private static HashSet<Type> ReferencedTypes(Type type)
    {
        var found = new HashSet<Type>();
        void Add(Type? t)
        {
            if (t is null || !found.Add(t)) return;
            if (t.HasElementType) Add(t.GetElementType());
            if (t.IsGenericType && !t.IsGenericTypeDefinition)
            {
                Add(t.GetGenericTypeDefinition());
                foreach (var a in t.GetGenericArguments()) Add(a);
            }
            if (t.IsGenericParameter)
                foreach (var c in t.GetGenericParameterConstraints()) Add(c);
        }
        void Value(object? value)
        {
            switch (value)
            {
                case Type t: Add(t); break;
                case IEnumerable<CustomAttributeTypedArgument> items:
                    foreach (var item in items) Value(item.Value);
                    break;
            }
        }
        void Attributes(IEnumerable<CustomAttributeData> attributes)
        {
            foreach (var a in attributes)
            {
                Add(a.AttributeType);
                foreach (var arg in a.ConstructorArguments) Value(arg.Value);
                foreach (var arg in a.NamedArguments) Value(arg.TypedValue.Value);
            }
        }
        void Generics(Type[] parameters)
        {
            foreach (var g in parameters)
            {
                foreach (var c in g.GetGenericParameterConstraints()) Add(c);
                Attributes(g.CustomAttributes);
            }
        }

        Add(type.BaseType);
        foreach (var i in type.GetInterfaces()) Add(i);
        Attributes(type.CustomAttributes);
        if (type.IsGenericTypeDefinition) Generics(type.GetGenericArguments());
        foreach (var f in type.GetFields(All))
        {
            Add(f.FieldType);
            Attributes(f.CustomAttributes);
        }
        foreach (var p in type.GetProperties(All))
        {
            Add(p.PropertyType);
            Attributes(p.CustomAttributes);
        }
        foreach (var e in type.GetEvents(All))
        {
            Add(e.EventHandlerType);
            Attributes(e.CustomAttributes);
        }
        foreach (var m in type.GetMethods(All).Cast<MethodBase>().Concat(type.GetConstructors(All)))
        {
            if (m is MethodInfo mi)
            {
                Add(mi.ReturnType);
                Attributes(mi.ReturnParameter.CustomAttributes);
                if (mi.IsGenericMethodDefinition) Generics(mi.GetGenericArguments());
            }
            foreach (var p in m.GetParameters())
            {
                Add(p.ParameterType);
                Attributes(p.CustomAttributes);
            }
            Attributes(m.CustomAttributes);
            var body = m.GetMethodBody();
            if (body is null) continue;
            foreach (var l in body.LocalVariables) Add(l.LocalType);
            foreach (var used in TypesInIl(m, body.GetILAsByteArray() ?? [])) Add(used);
        }
        found.Remove(type);
        return found;
    }

    // Every type a method body names through a metadata token: the type of
    // a newobj, cast, box or ldtoken, and the declaring and signature types
    // of every method and field it calls or touches. A token that does not
    // resolve throws: a scan that silently skips one could miss a reference.
    private static IEnumerable<Type> TypesInIl(MethodBase method, byte[] il)
    {
        var module = method.Module;
        var typeArgs = method.DeclaringType is { IsGenericType: true } d ? d.GetGenericArguments() : null;
        var methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
        int i = 0;
        while (i < il.Length)
        {
            short value = il[i] == 0xFE ? (short)(0xFE00 | il[i + 1]) : il[i];
            i += il[i] == 0xFE ? 2 : 1;
            var op = OpCodesByValue[value];
            switch (op.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar: i += 1; break;
                case OperandType.InlineVar: i += 2; break;
                case OperandType.InlineI8:
                case OperandType.InlineR: i += 8; break;
                case OperandType.InlineSwitch: i += 4 + 4 * BitConverter.ToInt32(il, i); break;
                case OperandType.InlineType:
                case OperandType.InlineTok:
                case OperandType.InlineMethod:
                case OperandType.InlineField:
                {
                    int token = BitConverter.ToInt32(il, i);
                    i += 4;
                    MemberInfo member;
                    try { member = module.ResolveMember(token, typeArgs, methodArgs)!; }
                    catch (ArgumentException ex)
                    {
                        throw new InvalidOperationException(
                            $"token 0x{token:X8} in {method.DeclaringType}.{method.Name} does not resolve", ex);
                    }
                    switch (member)
                    {
                        case Type t: yield return t; break;
                        case FieldInfo f:
                            if (f.DeclaringType is { } fd) yield return fd;
                            yield return f.FieldType;
                            break;
                        case MethodBase m:
                            if (m.DeclaringType is { } md) yield return md;
                            if (m is MethodInfo mi)
                            {
                                yield return mi.ReturnType;
                                if (mi.IsGenericMethod) foreach (var a in mi.GetGenericArguments()) yield return a;
                            }
                            foreach (var p in m.GetParameters()) yield return p.ParameterType;
                            break;
                    }
                    break;
                }
                default: i += 4; break;
            }
        }
    }
}

// Names Services only where the compiler hides it: a method body and a
// closure, an attribute's typeof, a parameter's attribute and a generic
// constraint. For The_Scan_Sees_References_Wherever_The_Compiler_Puts_Them.
[AttributeUsage(AttributeTargets.All)]
file sealed class ProbeAttribute(Type type) : Attribute
{
    public Type Type { get; } = type;
}

[Probe(typeof(OnaPlotter.Services.ToastService))]
file sealed class ScanProbe<T> where T : OnaPlotter.Services.IToastService
{
    public string Probe(Microsoft.Extensions.Logging.ILogger logger, [Probe(typeof(OnaPlotter.Services.Js.MapEngineFactory))] int x)
    {
        Func<string> late = () => typeof(OnaPlotter.Services.Map.TickFailureReporter).Name + x;
        OnaPlotter.Services.HandledErrorLogging.LogHandledError(logger, "probe");
        return late();
    }
}
