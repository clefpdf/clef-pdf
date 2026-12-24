using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace Clef.Pdf.Tests;

/// <summary>
/// Shows changes of the public API in review. After a wanted change: CLEF_UPDATE_API=1 dotnet test --filter PublicApiTests, and commit the file.
/// </summary>
public class PublicApiTests
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    [Test]
    public void IsAsInTheBaseline()
    {
        var actual = List(typeof(PdfWriter).Assembly);
        var file = Path.Combine(AppContext.BaseDirectory, "PublicApi.txt");

#if OLD_LIBRARY
        // The only difference: netstandard2.0 does not have IAsyncDisposable.
        var expected = File.ReadAllText(file).Replace("\r\n", "\n").Replace(" : IAsyncDisposable, ", " : ").Replace("    ValueTask DisposeAsync()\n", "");
#else
        if (Environment.GetEnvironmentVariable("CLEF_UPDATE_API") == "1")
        {
            File.WriteAllText(file, actual);
            File.WriteAllText(Path.Combine(SourceDirectory(), "PublicApi.txt"), actual);
        }

        var expected = File.ReadAllText(file).Replace("\r\n", "\n");
#endif

        Assert.That(actual, Is.EqualTo(expected), "The public API has changed. If that is wanted: CLEF_UPDATE_API=1 writes the baseline.");
    }

    /// <summary>Also the names of other products would be a sign that something of an adapter has come in.</summary>
    [Test]
    public void NamesNoOtherProduct()
    {
        var api = List(typeof(PdfWriter).Assembly);
        Assert.That(api, Does.Not.Contain("Skia").IgnoreCase.And.Not.Contain("Quest").IgnoreCase);
        Assert.That(typeof(PdfWriter).Assembly.GetExportedTypes().Select(x => x.Namespace), Is.All.EqualTo("Clef.Pdf"));
    }

    private static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    private static string List(Assembly assembly)
    {
        var text = new StringBuilder();

        foreach (var type in assembly.GetExportedTypes().OrderBy(x => x.FullName, StringComparer.Ordinal))
        {
            text.Append(Declaration(type)).Append('\n');

            if (type.IsEnum)
            {
                foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Static))
                    text.Append($"    {field.Name} = {Convert.ToInt64(field.GetRawConstantValue())}\n");

                continue;
            }

            var members = type.GetMembers(All).Where(IsVisible).Select(Describe).OfType<string>().OrderBy(x => x, StringComparer.Ordinal);

            foreach (var member in members)
                text.Append("    ").Append(member).Append('\n');
        }

        return text.ToString();
    }

    private static string Declaration(Type type)
    {
        if (typeof(Delegate).IsAssignableFrom(type))
            return $"delegate {Name(type)}";

        var kind = type.IsEnum ? "enum" : type.IsValueType ? "struct" : type.IsInterface ? "interface" : "class";
        var modifiers = type.IsValueType || type.IsInterface ? "" : type.IsAbstract && type.IsSealed ? "static " : type.IsAbstract ? "abstract " : type.IsSealed ? "sealed " : "";

        if (type.IsValueType && !type.IsEnum)
            modifiers = (Has(type, "IsReadOnlyAttribute") ? "readonly " : "") + (Has(type, "IsByRefLikeAttribute") ? "ref " : "");

        var bases = new[] { type.BaseType }.Where(x => x != null && x != typeof(object) && x != typeof(ValueType) && x != typeof(Enum)).Select(x => Name(x!))
            .Concat(type.IsEnum ? [] : type.GetInterfaces().Where(x => x.IsPublic).Select(Name).OrderBy(x => x, StringComparer.Ordinal)).ToArray();
        return $"{modifiers}{kind} {Name(type)}{(bases.Length == 0 ? "" : " : " + string.Join(", ", bases))}";
    }

    private static bool Has(MemberInfo member, string attribute) => member.GetCustomAttributesData().Any(x => x.AttributeType.Name == attribute);

    private static bool IsVisible(MemberInfo member) => member switch
    {
        MethodBase m => m.IsPublic || m.IsFamily || m.IsFamilyOrAssembly,
        FieldInfo f => f.IsPublic || f.IsFamily || f.IsFamilyOrAssembly,
        PropertyInfo p => p.GetAccessors(true).Any(IsVisible),
        EventInfo e => IsVisible(e.AddMethod!),
        _ => false,
    };

    private static string? Describe(MemberInfo member)
    {
        switch (member)
        {
            case ConstructorInfo c when !c.IsStatic:
                return $"new({Parameters(c)})";
            case MethodInfo m when !m.IsSpecialName || m.Name.StartsWith("op_", StringComparison.Ordinal):
                var modifiers = m.IsStatic ? "static " : m.IsAbstract ? "abstract " : m.IsVirtual && !m.IsFinal ? m.GetBaseDefinition() == m ? "virtual " : "override " : "";
                return $"{modifiers}{Name(m.ReturnType)} {m.Name}({Parameters(m)})";
            case PropertyInfo p:
                var accessors = p.GetAccessors(true).Where(IsVisible).ToArray();
                var set = accessors.FirstOrDefault(x => x.ReturnType == typeof(void));
                var init = set != null && set.ReturnParameter.GetRequiredCustomModifiers().Any(x => x.Name == "IsExternalInit");
                var get = accessors.Any(x => x.ReturnType != typeof(void)) ? "get; " : "";
                return $"{(accessors[0].IsStatic ? "static " : "")}{Name(p.PropertyType)} {p.Name} {{ {get}{(set is null ? "" : init ? "init; " : "set; ")}}}";
            case FieldInfo f:
                return $"{(f.IsLiteral ? "const " : f.IsStatic ? "static " : "")}{(f.IsInitOnly ? "readonly " : "")}{Name(f.FieldType)} {f.Name}";
            default:
                return null;
        }
    }

    private static string Parameters(MethodBase method) => string.Join(", ", method.GetParameters().Select(p =>
    {
        var prefix = !p.ParameterType.IsByRef ? "" : p.IsOut ? "out " : Has(p, "IsReadOnlyAttribute") ? "in " : "ref ";
        var value = !p.HasDefaultValue ? "" : p.DefaultValue switch { null => " = default", string s => $" = \"{s}\"", bool b => b ? " = true" : " = false", var x => FormattableString.Invariant($" = {x}") };
        return $"{prefix}{Name(p.ParameterType)} {p.Name}{value}";
    }));

    private static bool Has(ParameterInfo parameter, string attribute) => parameter.GetCustomAttributesData().Any(x => x.AttributeType.Name == attribute);

    private static string Name(Type type)
    {
        if (type.IsByRef)
            return Name(type.GetElementType()!);

        if (type.IsArray)
            return Name(type.GetElementType()!) + "[]";

        if (Nullable.GetUnderlyingType(type) is { } inner)
            return Name(inner) + "?";

        if (type.IsGenericType)
            return $"{type.Name.Split('`')[0]}<{string.Join(", ", type.GetGenericArguments().Select(Name))}>";

        return type.FullName switch
        {
            "System.Void" => "void", "System.Boolean" => "bool", "System.Byte" => "byte", "System.Char" => "char", "System.Int32" => "int", "System.UInt32" => "uint",
            "System.Int64" => "long", "System.Single" => "float", "System.String" => "string", "System.Object" => "object", _ => type.Name,
        };
    }
}
