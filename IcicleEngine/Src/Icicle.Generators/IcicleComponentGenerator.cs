using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Icicle.Generators;

/// <summary>
/// Makes a Component, Resource, Message or the input of a player of a partial struct with <c>[IcicleComponent]</c>,
/// <c>[IcicleResource]</c>, <c>[IcicleMessage]</c> or <c>[IcicleInput]</c>: its schema, its <c>Definition</c>, and the methods between
/// its fields and the words of a row.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class IcicleComponentGenerator : IIncrementalGenerator
{
    private const string Core = "global::Icicle.Core.";
    private const string FieldAttribute = "Icicle.Core.IcicleFieldAttribute";

    private static readonly DiagnosticDescriptor MustBePartial = Error("ICICLE001", "Struct must be partial", "'{0}' has to be declared partial, so that its Definition can be added to it");
    private static readonly DiagnosticDescriptor UnsupportedFieldType = Error("ICICLE002", "Unsupported field type", "Field '{0}' of '{1}' has type '{2}', which a schema cannot hold");
    private static readonly DiagnosticDescriptor NotAField = Error("ICICLE006", "Data outside a field", "'{0}' of '{1}' keeps data outside a declared field, so it would be lost: declare a field");
    private static readonly DiagnosticDescriptor WrongEnum = Error("ICICLE007", "Enum is not numbered from 0", "Field '{0}' of '{1}' has the enum '{2}', whose members have to be numbered 0, 1, 2 and on, or be marked [Flags]");

    private static readonly DiagnosticDescriptor WrongShape = Error("ICICLE008", "Not a plain struct", "'{0}' {1}");

    private static readonly DiagnosticDescriptor WrongOption = Error("ICICLE009", "Option does not fit", "'{0}' {1}");

    /// <summary>The bytes that the input of one player may take in a tick; the relay takes no more either.</summary>
    private const int MostInput = 32;

    private static readonly DiagnosticDescriptor WrongInput = Error("ICICLE011", "Not fit to be sent", "'{0}' {1}");

    private static DiagnosticDescriptor Error(string id, string title, string message) =>
        new(id, title, message, "Icicle.Generators", DiagnosticSeverity.Error, isEnabledByDefault: true);

    private enum Kind : byte
    {
        Float,
        Double,
        Int,
        UInt,
        Bool,
        Byte,
        Enum,
        Flags,
        Entity,
        AssetHandle,
        Vector2,
        Vector3,
        Vector4,
        Quaternion,
        Matrix4x4,
        Text,
    }

    private enum Entry
    {
        Component,
        Resource,
        Message,
        Input,
    }

    /// <summary>Where the engine has what <paramref name="entry"/> becomes.</summary>
    private static string SpaceOf(Entry entry) => entry == Entry.Input ? "global::Icicle.Net." : Core;

    /// <summary>What a type takes in the words of a schema, and in the struct itself.</summary>
    private readonly struct Shape
    {
        public readonly Kind Kind;
        public readonly int Align;
        public readonly int Size;
        public readonly int StructAlign;
        public readonly bool Blittable;

        public Shape(Kind kind, int align, int size, int structAlign, bool blittable = true)
        {
            Kind = kind;
            Align = align;
            Size = size;
            StructAlign = structAlign;
            Blittable = blittable;
        }
    }

    private sealed class Field
    {
        public string Member = "";
        public string Name = "";
        public string Type = "";
        public Kind Kind;
        public int Index;
        public int Offset;
        public int Words;

        /// <summary>Of an inline array: how many elements, and the words from one to the next. 0 for a single value.</summary>
        public int Length;
        public int Step;
        public bool HasDefault;

        /// <summary>Whether the schema holds the bool as the number 0 or 1.</summary>
        public bool AsNumber;

        /// <summary>Of an enum: the name of each value. Of flags: each name with its bit, as C# writes it.</summary>
        public string[] Names = [];
        public string Schema = "";
    }

    /// <summary>What one struct becomes. Its text is its identity, so an edit elsewhere produces nothing new.</summary>
    private sealed class Output : IEquatable<Output>
    {
        public readonly string HintName;
        public readonly string Source;
        public readonly ImmutableArray<(DiagnosticDescriptor Rule, string Path, TextSpan Span, LinePositionSpan Lines, string Args)> Problems;

        public Output(string hintName, string source, ImmutableArray<(DiagnosticDescriptor, string, TextSpan, LinePositionSpan, string)> problems)
        {
            HintName = hintName;
            Source = source;
            Problems = problems;
        }

        public bool Equals(Output? other) => other is not null && HintName == other.HintName && Source == other.Source && Problems.SequenceEqual(other.Problems);
        public override bool Equals(object? obj) => Equals(obj as Output);
        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(HintName);
    }

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        Register(context, "Icicle.Core.IcicleComponentAttribute", Entry.Component);
        Register(context, "Icicle.Core.IcicleResourceAttribute", Entry.Resource);
        Register(context, "Icicle.Core.IcicleMessageAttribute", Entry.Message);
        Register(context, "Icicle.Net.IcicleInputAttribute", Entry.Input);
    }

    private static void Register(IncrementalGeneratorInitializationContext context, string attribute, Entry entry) =>
        context.RegisterSourceOutput(
            context.SyntaxProvider.ForAttributeWithMetadataName(attribute, static (node, _) => node is StructDeclarationSyntax || node.IsKind(SyntaxKind.RecordStructDeclaration), (found, _) => Transform(found, entry)),
            static (output, result) =>
            {
                foreach (var (rule, path, span, lines, args) in result.Problems)
                    output.ReportDiagnostic(Diagnostic.Create(rule, Location.Create(path, span, lines), args.Split('\n')));
                if (result.Problems.IsEmpty) output.AddSource(result.HintName, result.Source);
            });

    private static Output Transform(GeneratorAttributeSyntaxContext found, Entry entry)
    {
        var symbol = (INamedTypeSymbol)found.TargetSymbol;
        var problems = ImmutableArray.CreateBuilder<(DiagnosticDescriptor, string, TextSpan, LinePositionSpan, string)>();
        void Report(DiagnosticDescriptor rule, ISymbol at, params string[] args)
        {
            var location = at.Locations.FirstOrDefault(static l => l.IsInSource) ?? found.TargetNode.GetLocation();
            problems.Add((rule, location.SourceTree?.FilePath ?? "", location.SourceSpan, location.GetLineSpan().Span, string.Join("\n", args)));
        }

        var hint = $"{symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", "").Replace("@", "").Replace('<', '_').Replace('>', '_')}.Icicle{entry}.g.cs";
        if (!((TypeDeclarationSyntax)found.TargetNode).Modifiers.Any(SyntaxKind.PartialKeyword)) Report(MustBePartial, symbol, symbol.Name);
        if (ProblemOf(symbol) is { } shapeless)
        {
            Report(WrongShape, symbol, symbol.Name, shapeless);
            return new Output(hint, "", problems.ToImmutable());
        }

        foreach (var required in found.Attributes[0].NamedArguments.Where(static a => a.Key == "Requires" && !a.Value.IsNull).SelectMany(static a => a.Value.Values).Select(static v => v.Value as ITypeSymbol))
        {
            if (required is null || !IsComponent(required)) Report(WrongOption, symbol, symbol.Name, $"requires '{required?.ToDisplayString() ?? "null"}', which is no Component");
        }

        List<Field> fields = [];
        var own = symbol.InstanceConstructors.Where(static c => !c.IsImplicitlyDeclared).Select(static c => c.DeclaringSyntaxReferences[0].GetSyntax()).OfType<ConstructorDeclarationSyntax>().ToArray();
        var ownDefaults = own.Any(static c => c.ParameterList.Parameters.Count == 0);
        var (end, structEnd, align, structAlign) = (0, 0, 4, 1);
        // The offsets below assume the default sequential layout of the CLR.
        var direct = !symbol.GetAttributes().Any(static a =>
            a.AttributeClass?.ToDisplayString() == "System.Runtime.InteropServices.StructLayoutAttribute" &&
            (a.ConstructorArguments.Length != 1 ||
             a.ConstructorArguments[0].Value is not (int)System.Runtime.InteropServices.LayoutKind.Sequential ||
             a.NamedArguments.Any(static p => p.Key == "Pack" && p.Value.Value is not 0)));
        foreach (var member in symbol.GetMembers())
        {
            if (member is not IFieldSymbol declared || declared.IsStatic || declared.IsConst) continue;
            if (declared.IsImplicitlyDeclared)
            {
                Report(NotAField, declared.AssociatedSymbol ?? declared, (declared.AssociatedSymbol ?? declared).Name, symbol.Name);
                continue;
            }

            if (declared.IsReadOnly || declared.IsRequired)
            {
                Report(WrongShape, declared, declared.Name, declared.IsReadOnly ? $"of '{symbol.Name}' is readonly, so it could not be read back" : $"of '{symbol.Name}' is required, so there could be no default: leave 'required' out");
                continue;
            }

            var (type, length) = (declared.Type, 0);
            // Only these are texts: other bytes would end at the first 0.
            var text = type.ContainingNamespace?.ToDisplayString() == "Icicle.Core" && type.Name.StartsWith("FixedString", StringComparison.Ordinal);
            if (InlineArrayLength(type) is { } count) (type, length) = (type.GetMembers().OfType<IFieldSymbol>().First(static f => !f.IsStatic).Type, count);
            if (ShapeOf(type) is not { } shape)
            {
                Report(UnsupportedFieldType, declared, declared.Name, symbol.Name, declared.Type.ToDisplayString());
                continue;
            }
            string[] names = [];
            if (shape.Kind == Kind.Enum)
            {
                var members = type.GetMembers().OfType<IFieldSymbol>().Where(static f => f.HasConstantValue).ToArray();
                names = [.. members.Select(static f => CamelCase(f.Name))];
                if (names.Length == 0 || members.Where((f, i) => Convert.ToDecimal(f.ConstantValue, CultureInfo.InvariantCulture) != i).Any())
                {
                    Report(WrongEnum, declared, declared.Name, symbol.Name, type.ToDisplayString());
                    continue;
                }
            }
            if (shape.Kind == Kind.Flags)
            {
                // A sum of others, or a second name, is no switch of its own.
                names = [.. type.GetMembers().OfType<IFieldSymbol>().Where(static f => f.HasConstantValue)
                    .Select(static f => (f.Name, Bit: unchecked((uint)Convert.ToInt64(f.ConstantValue, CultureInfo.InvariantCulture))))
                    .Where(static f => f.Bit != 0 && (f.Bit & (f.Bit - 1)) == 0)
                    .GroupBy(static f => f.Bit).Select(static f => $"({Literal(CamelCase(f.First().Name))}, {f.Key}u)")];
            }
            if (length > 0) shape = text ? new(Kind.Text, 4, length, 1, blittable: false) : new(shape.Kind, shape.Align, shape.Size, shape.StructAlign, blittable: false);

            var field = new Field
            {
                Member = Escaped(declared.Name),
                Type = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                Kind = shape.Kind,
                Index = fields.Count,
                Words = shape.Size / 4,
                Length = shape.Kind == Kind.Text ? 0 : length,
                Step = RoundUp(shape.Align, shape.Size) / 4,
                HasDefault = ownDefaults || declared.DeclaringSyntaxReferences.Any(static r => r.GetSyntax() is VariableDeclaratorSyntax { Initializer: not null }),
                Names = names,
            };
            var size = field.Length > 0 ? field.Length * field.Step * 4 : shape.Size;
            var at = RoundUp(shape.Align, end);
            var structAt = RoundUp(shape.StructAlign, structEnd);
            direct &= shape.Blittable && !field.HasDefault && at == structAt;
            field.Offset = at / 4;
            Describe(field, declared, shape.Size);
            fields.Add(field);
            if (ProblemOf(field, declared, shape.Size, entry, found.SemanticModel.Compilation) is { } unfit) Report(WrongOption, declared, declared.Name, $"of '{symbol.Name}' {unfit}");
            // A zeroed Entity is the first one of a World. The constructor written here sets None, those of the author do not.
            if (field.Kind == Kind.Entity && declared.DeclaringSyntaxReferences.Any(static r => r.GetSyntax() is VariableDeclaratorSyntax { Initializer: null }) &&
                own.FirstOrDefault(c => !c.Initializer.IsKind(SyntaxKind.ThisConstructorInitializer) && !c.DescendantNodes().OfType<IdentifierNameSyntax>().Any(name => name.Identifier.ValueText == declared.Name)) is { } leaves)
            {
                Report(WrongShape, declared, declared.Name, leaves.ParameterList.Parameters.Count == 0
                    ? $"of '{symbol.Name}' is left at 0 by the constructor, which is the first Entity of the World: set it to Entity.None there"
                    : $"of '{symbol.Name}' is left at 0 by a constructor, which is the first Entity of the World: write ': this()' after its parameters");
            }
            (end, align) = (at + size, Math.Max(align, shape.Align));
            (structEnd, structAlign) = (structAt + shape.Size, Math.Max(structAlign, shape.StructAlign));
        }
        direct &= fields.Count > 0 && RoundUp(align, end) == RoundUp(structAlign, structEnd);
        if (entry == Entry.Input && RoundUp(align, end) is > MostInput and var bytes)
            Report(WrongInput, symbol, symbol.Name, $"takes {bytes} bytes, and what a player does in a tick may take {MostInput}: send what is held and where one looks, and work out the rest in the Systems");

        return new Output(hint, Emit(symbol, found.Attributes[0], entry, fields, direct), problems.ToImmutable());
    }

    /// <summary>Why no part of <paramref name="symbol"/> can be written in another file, or no value of it made; null when both can.</summary>
    private static string? ProblemOf(INamedTypeSymbol symbol)
    {
        for (var type = symbol; type is not null; type = type.ContainingType)
        {
            if (type.IsGenericType) return "is generic or stands in a generic type, and each Component, Resource and Message is one type";
            if (type.IsFileLocal) return "is a file type, to which nothing can be added from outside its file";
            if (type.TypeKind == TypeKind.Interface) return "stands in an interface: put it in a class, or on its own";
        }
        return symbol.DeclaringSyntaxReferences.Any(static r => r.GetSyntax() is TypeDeclarationSyntax { ParameterList: not null })
            ? "has parameters after its name: declare each field, and a constructor inside when you want one"
            : null;
    }

    private static bool IsComponent(ITypeSymbol type) =>
        type.GetAttributes().Any(static a => a.AttributeClass?.ToDisplayString() == "Icicle.Core.IcicleComponentAttribute") ||
        type.AllInterfaces.Any(static i => i.Name == "IComponent" && i.ContainingNamespace.ToDisplayString() == "Icicle.Core");

    /// <summary>What the schema would refuse about an option or the initial text of the field; null when all of it fits.</summary>
    private static string? ProblemOf(Field field, IFieldSymbol declared, int size, Entry entry, Compilation compilation)
    {
        var given = Options(declared);
        bool Is(string key) => given.TryGetValue(key, out var value) && value.Value is true;
        var parts = field.Length > 0 && field.Kind == Kind.Float ? field.Length : field.Length > 0 ? 0 : field.Kind switch { Kind.Vector3 => 3, Kind.Vector4 or Kind.Quaternion => 4, _ => 0 };
        if (Is("Color") && parts is not (3 or 4)) return "is no Vector3 or Vector4, so it cannot be a color";
        if (Is("Rotation") && (parts != 4 || field.Length > 0)) return "is no Quaternion, so it cannot be a rotation";
        if (entry == Entry.Input && field.Kind == Kind.AssetHandle) return "is an AssetHandle, which is another number at each player: send which of the choices it is, and look the Asset up in the World";
        if (Is("Required") && (entry != Entry.Message || field.Kind != Kind.AssetHandle || field.Length > 0)) return "is Required, which only the Asset of a Message can be";
        if (given.TryGetValue("Slider", out var slider) && slider is { Kind: TypedConstantKind.Array, IsNull: false, Values.Length: not (2 or 3) })
            return $"has a Slider of {slider.Values.Length} numbers, which takes the least, the greatest and, when it has one, the step";
        if (field.Kind != Kind.Text) return null;
        foreach (var text in declared.DeclaringSyntaxReferences.Select(static r => r.GetSyntax()).OfType<VariableDeclaratorSyntax>().Where(static v => v.Initializer is not null))
        {
            if (compilation.GetSemanticModel(text.SyntaxTree).GetConstantValue(text.Initializer!.Value).Value is string initial && Encoding.UTF8.GetByteCount(initial) is var bytes && bytes > size)
                return $"has a text of {bytes} bytes, which is longer than its {size}";
        }
        return null;
    }

    private static Dictionary<string, TypedConstant> Options(IFieldSymbol declared) =>
        declared.GetAttributes().Where(static a => a.AttributeClass?.ToDisplayString() == FieldAttribute)
            .SelectMany(static a => a.NamedArguments).ToDictionary(static p => p.Key, static p => p.Value);

    private static string Escaped(string name) => SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None ? name : "@" + name;

    private static int? InlineArrayLength(ITypeSymbol type) =>
        type.GetAttributes().FirstOrDefault(static a => a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.InlineArrayAttribute") is { } attribute
            ? (int?)attribute.ConstructorArguments[0].Value
            : null;

    private static Shape? ShapeOf(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying })
        {
            var flags = type.GetAttributes().Any(static a => a.AttributeClass?.ToDisplayString() == "System.FlagsAttribute");
            return underlying.SpecialType switch
            {
                SpecialType.System_Int32 or SpecialType.System_UInt32 => new(flags ? Kind.Flags : Kind.Enum, 4, 4, 4),
                SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_UInt16 => new(flags ? Kind.Flags : Kind.Enum, 4, 4, 1, blittable: false),
                _ => null,
            };
        }
        return type.SpecialType switch
        {
            SpecialType.System_Single => new(Kind.Float, 4, 4, 4),
            SpecialType.System_Double => new(Kind.Double, 8, 8, 8),
            SpecialType.System_Int32 => new(Kind.Int, 4, 4, 4),
            SpecialType.System_UInt32 => new(Kind.UInt, 4, 4, 4),
            SpecialType.System_Boolean => new(Kind.Bool, 4, 4, 1, blittable: false),
            SpecialType.System_Byte => new(Kind.Byte, 4, 4, 1, blittable: false),
            _ => type.ToDisplayString() switch
            {
                "Icicle.Core.Entity" => new(Kind.Entity, 8, 8, 8),
                "Icicle.Core.AssetHandle" => new(Kind.AssetHandle, 4, 4, 4),
                "System.Numerics.Vector2" => new(Kind.Vector2, 8, 8, 4),
                "System.Numerics.Vector3" => new(Kind.Vector3, 16, 12, 4, blittable: false),
                "System.Numerics.Vector4" => new(Kind.Vector4, 16, 16, 4),
                "System.Numerics.Quaternion" => new(Kind.Quaternion, 16, 16, 4),
                "System.Numerics.Matrix4x4" => new(Kind.Matrix4x4, 16, 64, 4),
                _ => null,
            },
        };
    }

    /// <summary>Works out the name of the field and the expression of its schema.</summary>
    private static void Describe(Field field, IFieldSymbol declared, int size)
    {
        field.Name = CamelCase(declared.Name);
        var given = Options(declared);
        T? Of<T>(string key) where T : class => given.TryGetValue(key, out var value) && value.Kind != TypedConstantKind.Array ? value.Value as T : null;
        bool Is(string key) => given.TryGetValue(key, out var value) && value.Value is true;
        string? Number(string key) => given.TryGetValue(key, out var value) && value.Value is double number && !double.IsNaN(number) ? Literal(number) : null;

        if (Of<string>("Name") is { Length: > 0 } name) field.Name = name;
        field.AsNumber = field.Kind == Kind.Bool && Is("AsNumber");
        var kind = Of<string>("AssetKind");
        var schema = Core + "FieldSchema." + field.Kind switch
        {
            Kind.Float => "F32",
            Kind.Double => "F64",
            Kind.Int => "I32",
            Kind.Flags when field.Names.Length > 0 => $"FlagsOf({string.Join(", ", field.Names)})",
            Kind.UInt or Kind.Byte or Kind.Flags => "U32",
            Kind.Bool => field.AsNumber ? "U32" : "Bool",
            Kind.Enum => $"EnumOf(__icicleNames_{field.Index})",
            Kind.Entity => "EntityRef",
            Kind.AssetHandle => $"AssetRef({Literal(kind is { Length: > 0 } ? kind : "icicle.asset")}{(Is("Required") ? ", required: true" : "")})",
            Kind.Vector2 => "Vec2f",
            Kind.Vector3 => "Vec3f",
            Kind.Vector4 or Kind.Quaternion => "Vec4f",
            Kind.Matrix4x4 => "Mat4x4f",
            _ => kind is { Length: > 0 } ? $"LazyAssetRef({Literal(kind)}, {size})" : $"FixedString({size})",
        };
        if (field.Length > 0) schema = $"{Core}FieldSchema.Array({schema}, {field.Length})";
        var (min, max) = (Number("Min"), Number("Max"));
        if (field.AsNumber) (min, max) = ("0d", "1d");
        if (field.Kind == Kind.Byte) (min, max) = (min ?? "0d", max ?? "255d");
        if (min is not null || max is not null) schema += $".Bounds({min ?? "null"}, {max ?? "null"})";
        if (given.TryGetValue("Slider", out var slider) && slider.Kind == TypedConstantKind.Array && !slider.IsNull)
            schema += $".Slider({string.Join(", ", slider.Values.Select(static v => Literal((double)v.Value!)))})";
        if (Is("Color")) schema += Is("Premultiplied") ? ".Color(premultiplied: true)" : ".Color()";
        if (Of<string>("Unit") is { } unit) schema += $".Unit({Literal(unit)})";
        if (Of<string>("RegistryKind") is { } registry) schema += $".EntryOf({Literal(registry)})";
        if (Of<string>("Label") is { } label) schema += $".Label({Literal(label)})";
        schema += Description(declared.DeclaringSyntaxReferences.Select(static r => r.GetSyntax().FirstAncestorOrSelf<MemberDeclarationSyntax>()));
        if (field.HasDefault)
        {
            var value = "__icicleDefaults." + field.Member;
            schema += field.Length == 0
                ? $".Default({Boxed(field, value)})"
                : $".Default(new object[] {{ {string.Join(", ", Enumerable.Range(0, field.Length).Select(i => Boxed(field, $"{value}[{i}]")))} }})";
        }
        if (Is("Rotation")) schema += ".Animatable(asRotation: true)";
        else if (Is("Discrete")) schema += ".Animatable(discrete: true)";
        else if (Is("Animatable")) schema += ".Animatable()";
        field.Schema = schema;
    }

    /// <summary>The call that gives a schema the text of the <c>summary</c> above a declaration.</summary>
    private static string Description(IEnumerable<SyntaxNode?> declarations)
    {
        // Without an XML file as output the compiler takes "///" for plain comments, so the lines are read here.
        foreach (var declaration in declarations)
        {
            var lines = declaration!.GetLeadingTrivia().ToFullString().Split('\n').Select(static line => line.Trim()).Where(static line => line.StartsWith("///", StringComparison.Ordinal));
            XElement? summary;
            try
            {
                summary = XElement.Parse($"<doc>{string.Join("\n", lines.Select(static line => line.Substring(3)))}</doc>").Element("summary");
            }
            catch (System.Xml.XmlException)
            {
                continue; // The compiler reports it, once it writes the XML file.
            }
            if (summary is null) continue;
            foreach (var reference in summary.Descendants().Where(static e => e.IsEmpty).ToArray())
                if ((reference.Attribute("cref") ?? reference.Attribute("name") ?? reference.Attribute("langword"))?.Value is { } target)
                    reference.Value = target.Split('(')[0].Split('.').Last().Replace('{', '<').Replace('}', '>');
            var text = string.Join(" ", summary.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (text.Length > 0) return $".Describe({Core}ComponentSchema.KeepsDescriptions ? {Literal(text)} : null)";
        }
        return "";
    }

    /// <summary>The value as the schema takes it.</summary>
    private static string Boxed(Field field, string value) => field.Kind switch
    {
        Kind.Bool when field.AsNumber => $"({value} ? 1u : 0u)",
        Kind.Byte or Kind.Flags => $"unchecked((uint){value})",
        Kind.Enum => $"{Core}FieldSchema.EnumName(__icicleNames_{field.Index}, unchecked((uint){value}))",
        Kind.AssetHandle => value + ".Value",
        Kind.Text => value + ".ToString()",
        Kind.Vector2 or Kind.Vector3 or Kind.Vector4 or Kind.Quaternion or Kind.Matrix4x4 => $"new float[] {{ {string.Join(", ", Parts(field.Kind).Select(p => $"{value}.{p}"))} }}",
        _ => value,
    };

    private static string[] Parts(Kind kind) => kind switch
    {
        Kind.Vector2 => ["X", "Y"],
        Kind.Vector3 => ["X", "Y", "Z"],
        Kind.Matrix4x4 => ["M11", "M12", "M13", "M14", "M21", "M22", "M23", "M24", "M31", "M32", "M33", "M34", "M41", "M42", "M43", "M44"],
        _ => ["X", "Y", "Z", "W"],
    };

    private static string Emit(INamedTypeSymbol symbol, AttributeData attribute, Entry entry, List<Field> fields, bool direct)
    {
        var description = Description(symbol.DeclaringSyntaxReferences.Select(static r => r.GetSyntax()));
        var type = Escaped(symbol.Name);
        var id = attribute.ConstructorArguments.Length > 0 && attribute.ConstructorArguments[0].Value is string { Length: > 0 } given ? given : symbol.ToDisplayString();
        var options = new StringBuilder();
        foreach (var option in attribute.NamedArguments)
        {
            var name = char.ToLowerInvariant(option.Key[0]) + option.Key.Substring(1);
            if (option.Value.Kind == TypedConstantKind.Array)
                options.Append($", {name}: [{string.Join(", ", option.Value.Values.Select(static v => ((ITypeSymbol)v.Value!).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + ".Definition"))}]");
            else
                options.Append($", {name}: {option.Value.ToCSharpString()}");
        }
        if (entry == Entry.Component) options.Append(direct ? ", isDirectBlittable: true" : ", isDirectBlittable: false");

        var text = new StringBuilder("// <auto-generated/>\n#nullable enable\n#pragma warning disable CS1591\n\n");
        if (symbol.ContainingNamespace is { IsGlobalNamespace: false } space) text.Append($"namespace {space.ToDisplayString()};\n\n");
        var outer = new Stack<INamedTypeSymbol>();
        for (var parent = symbol.ContainingType; parent is not null; parent = parent.ContainingType) outer.Push(parent);
        foreach (var parent in outer) text.Append($"partial {(parent.IsRecord ? "record " : "")}{(parent.IsValueType ? "struct" : "class")} {Escaped(parent.Name)}\n{{\n");

        text.Append($"partial {(symbol.IsRecord ? "record " : "")}struct {type} : {SpaceOf(entry)}I{entry}<{type}>\n{{\n");
        var defaults = fields.Any(static f => f.HasDefault);
        // A zeroed Entity is the first one of a World, so a field nobody set has to say None.
        var none = string.Concat(fields.Where(static f => f.Kind == Kind.Entity && !f.HasDefault).Select(static f => f.Length == 0
            ? $" {f.Member} = {Core}Entity.None;"
            : string.Concat(Enumerable.Range(0, f.Length).Select(i => $" {f.Member}[{i}] = {Core}Entity.None;"))));
        if ((defaults || none.Length > 0) && !symbol.InstanceConstructors.Any(static c => c.Parameters.Length == 0 && !c.IsImplicitlyDeclared))
            text.Append($"    /// <summary>With the initial value of every field that has one, and no Entity in the others.</summary>\n    public {type}() {{{none} }}\n\n");
        // In a class of its own, so that it is there when an initializer in the struct, such as that of a System, asks for the Definition.
        text.Append("    private static class __Icicle\n    {\n");
        if (defaults) text.Append($"    private static readonly {type} __icicleDefaults = new {type}();\n");
        foreach (var field in fields.Where(static f => f.Kind == Kind.Enum))
            text.Append($"    public static readonly string[] __icicleNames_{field.Index} = [{string.Join(", ", field.Names.Select(Literal))}];\n");
        text.Append($"    private static readonly {Core}ComponentSchema __icicleSchema = {(fields.Count == 0 ? Core + "ComponentSchema.Empty" : $"{Core}ComponentSchema.Of({Literal(id)}, static (ref string? at) =>\n        [\n        {string.Join(",\n        ", fields.Select(static f => $"(at = {Literal(f.Name)}, {f.Schema})"))}])")}{description};\n");
        foreach (var field in fields.Where(static f => f.HasDefault))
        {
            var mask = $"__icicleSchema.Fields[{field.Index}].Field.Mask!";
            if (field.Length > 0 || field.Kind == Kind.Text) text.Append($"    public static readonly uint[] __icicleMask_{field.Index} = {mask};\n");
            else for (var word = 0; word < field.Words; word++) text.Append($"    public static readonly uint __icicleMask_{field.Index}_{word} = {mask}[{word}];\n");
        }

        text.Append($"    public static readonly {SpaceOf(entry)}{entry}Definition<{type}> Definition = {SpaceOf(entry)}{entry}Definition.Define<{type}>({Literal(id)}, __icicleSchema, readRow: ReadRow, writeRow: WriteRow{options});\n    }}\n");
        text.Append($"\n    /// <summary>What an App registers.</summary>\n    public static {SpaceOf(entry)}{entry}Definition<{type}> Definition => __Icicle.Definition;\n");
        if (entry == Entry.Component)
            text.Append($"\n    public static implicit operator {Core}ComponentInit(in {type} value) => Definition.Init(in value);\n");

        const string inline = "    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]\n";
        text.Append($"\n{inline}    public static {type} ReadRow(global::System.ReadOnlySpan<uint> words, int baseWord)\n    {{\n        {type} value = default;\n");
        foreach (var field in fields) text.Append(Read(field));
        text.Append($"        return value;\n    }}\n\n{inline}    public static void WriteRow(global::System.Span<uint> words, int baseWord, in {type} value)\n    {{\n");
        // Before anything is written, so that a refused value leaves the row as it was.
        foreach (var field in fields.Where(static f => f.Kind == Kind.Enum))
        {
            var (at, indent) = field.Length > 0 ? ($"value.{field.Member}[i]", $"        for (var i = 0; i < {field.Length}; i++)\n    ") : ($"value.{field.Member}", "");
            text.Append($"{indent}        if (unchecked((uint){at}) >= {field.Names.Length}u) throw {Core}FieldSchema.Unnamed({Literal(id)}, {Literal(field.Name)}, __Icicle.__icicleNames_{field.Index}, (long){at});\n");
        }
        foreach (var field in fields) text.Append(Write(field));
        text.Append("    }\n}\n");
        foreach (var _ in outer) text.Append("}\n");
        return text.ToString();
    }

    private static string Slot(Field field, int word) =>
        field.Length > 0 ? $"words[baseWord + {field.Offset + word} + i * {field.Step}]" : $"words[baseWord + {field.Offset + word}]";

    /// <summary>The bits a word is masked with, so that a field left alone reads as its default.</summary>
    private static string Mask(Field field, int word) =>
        !field.HasDefault ? "" : field.Length > 0 ? $" ^ __Icicle.__icicleMask_{field.Index}[i * {field.Step} + {word}]" : $" ^ __Icicle.__icicleMask_{field.Index}_{word}";

    private static string Read(Field field)
    {
        string Word(int word) => $"({Slot(field, word)}{Mask(field, word)})";
        string Float(int word) => $"global::System.BitConverter.UInt32BitsToSingle({Word(word)})";
        var text = $"global::System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>((global::System.Span<byte>)value.{field.Member})";
        if (field.Kind == Kind.Text)
            return $"        for (var i = 0; i < {field.Words}; i++) {text}[i] = words[baseWord + {field.Offset} + i]{(field.HasDefault ? $" ^ __Icicle.__icicleMask_{field.Index}[i]" : "")};\n";
        var value = field.Kind switch
        {
            Kind.Float => Float(0),
            Kind.Double => $"global::System.BitConverter.UInt64BitsToDouble({Word(0)} | ((ulong){Word(1)} << 32))",
            Kind.Int => $"unchecked((int){Word(0)})",
            Kind.UInt => Word(0),
            Kind.Bool => $"{Word(0)} != 0u",
            Kind.Byte or Kind.Enum or Kind.Flags => $"unchecked(({field.Type}){Word(0)})",
            Kind.Entity => $"new {Core}Entity({Word(0)} | ((ulong){Word(1)} << 32))",
            Kind.AssetHandle => $"new {Core}AssetHandle({Word(0)})",
            _ => $"new global::System.Numerics.{field.Kind}({string.Join(", ", Enumerable.Range(0, field.Words).Select(Float))})",
        };
        return field.Length > 0
            ? $"        for (var i = 0; i < {field.Length}; i++) value.{field.Member}[i] = {value};\n"
            : $"        value.{field.Member} = {value};\n";
    }

    private static string Write(Field field)
    {
        var value = field.Length > 0 ? $"value.{field.Member}[i]" : $"value.{field.Member}";
        var text = $"global::System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>((global::System.ReadOnlySpan<byte>)value.{field.Member})";
        if (field.Kind == Kind.Text)
            return $"        for (var i = 0; i < {field.Words}; i++) words[baseWord + {field.Offset} + i] = {text}[i]{(field.HasDefault ? $" ^ __Icicle.__icicleMask_{field.Index}[i]" : "")};\n";
        string[] bits = field.Kind switch
        {
            Kind.Float => [Bits(value)],
            Kind.Double => [$"unchecked((uint){Core}FieldSchema.DoubleToCanonicalBits({value}))", $"(uint)({Core}FieldSchema.DoubleToCanonicalBits({value}) >> 32)"],
            Kind.Bool => [$"({value} ? 1u : 0u)"],
            Kind.UInt => [value],
            Kind.Entity => [$"unchecked((uint){value}.Raw)", $"(uint)({value}.Raw >> 32)"],
            Kind.AssetHandle => [value + ".Value"],
            Kind.Int or Kind.Byte or Kind.Enum or Kind.Flags => [$"unchecked((uint){value})"],
            _ => [.. Parts(field.Kind).Select(p => Bits($"{value}.{p}"))],
        };
        var body = string.Concat(bits.Select((bit, word) => $"{Slot(field, word)} = {bit}{Mask(field, word)}; "));
        return field.Length > 0 ? $"        for (var i = 0; i < {field.Length}; i++) {{ {body}}}\n" : $"        {body.TrimEnd()}\n";
    }

    private static string Bits(string number) => $"{Core}FieldSchema.FloatToCanonicalBits({number})";

    private static string Literal(string text) => SymbolDisplay.FormatLiteral(text, true);

    private static string Literal(double number) =>
        double.IsPositiveInfinity(number) ? "double.PositiveInfinity" : double.IsNegativeInfinity(number) ? "double.NegativeInfinity" : number.ToString("R", CultureInfo.InvariantCulture) + "d";

    private static string CamelCase(string name) => name.Length == 0 || !char.IsUpper(name[0]) ? name : char.ToLowerInvariant(name[0]) + name.Substring(1);

    private static int RoundUp(int align, int n) => ((n + align - 1) / align) * align;
}
