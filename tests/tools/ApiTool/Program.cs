// Public API listing and assembly/native-library reference inspection from Roslyn/PE metadata.
//   ApiTool list <assembly.dll> <refDirOrDll>...   print the public API, one entry per line
//   ApiTool references <assembly.dll>...           print the assemblies and native libraries that each file names
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

switch (args.FirstOrDefault())
{
    case "list" when args.Length >= 2:
        foreach (var line in PublicApi(args[1], args.Skip(2)))
            Console.WriteLine(line);
        return 0;

    case "references" when args.Length >= 2:
        foreach (var file in args.Skip(1))
        {
            using var reader = new PEReader(File.OpenRead(file));
            var metadata = reader.GetMetadataReader();
            var libraries = Enumerable.Range(1, metadata.GetTableRowCount(TableIndex.ModuleRef)).Select(i => metadata.GetModuleReference(MetadataTokens.ModuleReferenceHandle(i)));
            foreach (var x in metadata.AssemblyReferences.Select(metadata.GetAssemblyReference))
                Console.WriteLine($"{file}: assembly {metadata.GetString(x.Name)} {x.Version}");
            foreach (var x in libraries)
                Console.WriteLine($"{file}: native library {metadata.GetString(x.Name)}");
        }
        return 0;

    default:
        Console.Error.WriteLine("usage: ApiTool list|references ...");
        return 2;
}

static List<MetadataReference> References(IEnumerable<string> paths) => paths
    .SelectMany(p => Directory.Exists(p) ? Directory.GetFiles(p, "*.dll") : new[] { p })
    .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
    .ToList();

static SortedSet<string> PublicApi(string dll, IEnumerable<string> refs)
{
    var target = MetadataReference.CreateFromFile(dll);
    var compilation = CSharpCompilation.Create("x", references: References(refs).Append(target),
        options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    var assembly = (IAssemblySymbol)compilation.GetAssemblyOrModuleSymbol(target)!;
    return Listing(assembly);
}

static SortedSet<string> Listing(IAssemblySymbol assembly)
{
    var format = new SymbolDisplayFormat(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters | SymbolDisplayGenericsOptions.IncludeTypeConstraints | SymbolDisplayGenericsOptions.IncludeVariance,
        memberOptions: SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeRef
            | SymbolDisplayMemberOptions.IncludeModifiers | SymbolDisplayMemberOptions.IncludeAccessibility | SymbolDisplayMemberOptions.IncludeContainingType
            | SymbolDisplayMemberOptions.IncludeConstantValue | SymbolDisplayMemberOptions.IncludeExplicitInterface,
        delegateStyle: SymbolDisplayDelegateStyle.NameAndSignature,
        extensionMethodStyle: SymbolDisplayExtensionMethodStyle.StaticMethod,
        parameterOptions: SymbolDisplayParameterOptions.IncludeExtensionThis | SymbolDisplayParameterOptions.IncludeParamsRefOut
            | SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeDefaultValue,
        propertyStyle: SymbolDisplayPropertyStyle.NameOnly,
        kindOptions: SymbolDisplayKindOptions.IncludeTypeKeyword | SymbolDisplayKindOptions.IncludeMemberKeyword,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers
            | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    var lines = new SortedSet<string>(StringComparer.Ordinal);
    foreach (var type in Types(assembly.GlobalNamespace).Where(Visible))
        AddType(type);
    return lines;

    static IEnumerable<INamedTypeSymbol> Types(INamespaceOrTypeSymbol root) => root.GetMembers().SelectMany(m => m switch
    {
        INamespaceSymbol n => Types(n),
        INamedTypeSymbol t => Types(t).Prepend(t),
        _ => []
    });

    static bool Visible(ISymbol s)
    {
        for (var c = s; c is not null and not INamespaceSymbol; c = c.ContainingSymbol)
            if (c.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal))
                return false;
        return true;
    }

    void AddType(INamedTypeSymbol t)
    {
        var modifiers = string.Concat(
            t.IsStatic ? "static " : "",
            t is { IsAbstract: true, IsStatic: false, TypeKind: TypeKind.Class } ? "abstract " : "",
            t is { IsSealed: true, IsStatic: false, TypeKind: TypeKind.Class } ? "sealed " : "",
            t.IsRecord ? "class " : "");
        var bases = new[] { t.BaseType }.Where(b => b != null && b.SpecialType == SpecialType.None).Concat(t.Interfaces.Where(Visible))
            .Select(b => b!.ToDisplayString(format).Replace("class ", "").Replace("interface ", "")).ToList();
        var underlying = t.TypeKind == TypeKind.Enum ? $" : {t.EnumUnderlyingType}" : "";
        Add(t, $"T {modifiers}{t.ToDisplayString(format)}{(bases.Count > 0 && t.TypeKind is not (TypeKind.Enum or TypeKind.Delegate) ? " : " + string.Join(", ", bases) : underlying)}");

        if (t.TypeKind == TypeKind.Delegate)
            return;

        foreach (var m in t.GetMembers().Where(Visible))
        {
            if (m is INamedTypeSymbol or IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove })
                continue;
            if (t.TypeKind == TypeKind.Enum && m is not IFieldSymbol)
                continue;
            var accessors = m is IPropertySymbol p
                ? $" [{string.Join(", ", new[] { p.GetMethod, p.SetMethod }.Where(a => a != null && Visible(a)).Select(a => a!.MethodKind == MethodKind.PropertyGet ? "get" : a.IsInitOnly ? "init" : "set"))}]"
                : "";
            Add(m, $"{m.Kind.ToString()[0]} {m.ToDisplayString(format)}{accessors}");
        }
    }

    void Add(ISymbol s, string text)
    {
        foreach (var a in s.GetAttributes().Where(a => a.AttributeClass?.Name is "ObsoleteAttribute" or "FlagsAttribute"))
            text += $" [{a.AttributeClass!.Name}{(a.ConstructorArguments.Length > 0 ? ": " + string.Join(", ", a.ConstructorArguments.Select(x => x.Value)) : "")}]";
        text = text.Replace("\r", "\\r").Replace("\n", "\\n");
        lines.Add(text);
    }
}
