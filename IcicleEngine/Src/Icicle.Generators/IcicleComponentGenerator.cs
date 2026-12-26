using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Icicle.Generators;

/// <summary>
/// Incremental source generator emitting <c>ComponentDefinition&lt;TSelf&gt; Definition</c>
/// and zero-boxing XOR-mask-aware <c>ReadRow</c>/<c>WriteRow</c> helpers for <c>[IcicleComponent]</c> partial structs.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class IcicleComponentGenerator : IIncrementalGenerator
{
    private const string ComponentAttrFqn = "Icicle.Core.IcicleComponentAttribute";
    private const string FieldAttrFqn = "Icicle.Core.IcicleFieldAttribute";

    private static readonly DiagnosticDescriptor MustBePartial = new(
        id: "ICICLE001",
        title: "Component struct must be partial",
        messageFormat: "Type '{0}' marked with [IcicleComponent] must be declared partial",
        category: "Icicle.Generators",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor UnsupportedFieldType = new(
        id: "ICICLE002",
        title: "Unsupported component field type",
        messageFormat: "Field '{0}' on [IcicleComponent] '{1}' has unsupported type '{2}'",
        category: "Icicle.Generators",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor NotAField = new(
        id: "ICICLE006",
        title: "Component data outside a field",
        messageFormat: "'{0}' on [IcicleComponent] '{1}' stores data outside a declared field, so the component would lose it: declare a field",
        category: "Icicle.Generators",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor WrongDefault = new(
        id: "ICICLE007",
        title: "Default does not fit the component field",
        messageFormat: "Default of field '{0}' on [IcicleComponent] '{1}' must be {2}",
        category: "Icicle.Generators",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private enum GenFieldKind : byte
    {
        Float,
        Double,
        Int,
        UInt,
        Bool,
        Byte,
        Entity,
        AssetHandle,
        Vector2,
        Vector3,
        Vector4,
        Quaternion,
        Matrix4x4,
    }

    private sealed class FieldModel : IEquatable<FieldModel>
    {
        public readonly string MemberName;
        public readonly string SchemaName;
        public readonly GenFieldKind Kind;
        public readonly int WordOffset;
        public readonly int WordCount;
        public readonly string? DefaultExpr;
        public readonly double Min;
        public readonly double Max;
        public readonly string AssetKind;
        public readonly bool Animatable;
        public readonly bool Rotation;

        public FieldModel(
            string memberName,
            string schemaName,
            GenFieldKind kind,
            int wordOffset,
            int wordCount,
            string? defaultExpr,
            double min,
            double max,
            string assetKind,
            bool animatable,
            bool rotation)
        {
            MemberName = memberName;
            SchemaName = schemaName;
            Kind = kind;
            WordOffset = wordOffset;
            WordCount = wordCount;
            DefaultExpr = defaultExpr;
            Min = min;
            Max = max;
            AssetKind = assetKind;
            Animatable = animatable;
            Rotation = rotation;
        }

        public bool HasDefault => DefaultExpr is not null;

        public bool Equals(FieldModel? other) =>
            other is not null &&
            MemberName == other.MemberName &&
            SchemaName == other.SchemaName &&
            Kind == other.Kind &&
            WordOffset == other.WordOffset &&
            WordCount == other.WordCount &&
            DefaultExpr == other.DefaultExpr &&
            BitConverter.DoubleToInt64Bits(Min) == BitConverter.DoubleToInt64Bits(other.Min) &&
            BitConverter.DoubleToInt64Bits(Max) == BitConverter.DoubleToInt64Bits(other.Max) &&
            AssetKind == other.AssetKind &&
            Animatable == other.Animatable &&
            Rotation == other.Rotation;

        public override bool Equals(object? obj) => Equals(obj as FieldModel);

        public override int GetHashCode()
        {
            unchecked
            {
                var h = StringComparer.Ordinal.GetHashCode(MemberName);
                h = (h * 397) ^ StringComparer.Ordinal.GetHashCode(SchemaName);
                h = (h * 397) ^ (int)Kind;
                h = (h * 397) ^ WordOffset;
                return h;
            }
        }
    }

    private sealed class DiagModel : IEquatable<DiagModel>
    {
        public readonly string Id;
        public readonly string Arg0;
        public readonly string Arg1;
        public readonly string Arg2;

        public DiagModel(string id, string arg0, string arg1 = "", string arg2 = "")
        {
            Id = id;
            Arg0 = arg0;
            Arg1 = arg1;
            Arg2 = arg2;
        }

        public bool Equals(DiagModel? other) =>
            other is not null && Id == other.Id && Arg0 == other.Arg0 && Arg1 == other.Arg1 && Arg2 == other.Arg2;

        public override bool Equals(object? obj) => Equals(obj as DiagModel);
        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Id) ^ StringComparer.Ordinal.GetHashCode(Arg0);
    }

    private sealed class ComponentModel : IEquatable<ComponentModel>
    {
        public readonly string HintName;
        public readonly string Namespace;
        public readonly ImmutableArray<string> EnclosingHeaders;
        public readonly string Accessibility;
        public readonly string TypeName;
        public readonly string ComponentId;
        public readonly int Version;
        public readonly bool Derived;
        public readonly bool SceneInstance;
        public readonly bool Track;
        public readonly bool IsDirectBlittable;
        public readonly ImmutableArray<FieldModel> Fields;
        public readonly ImmutableArray<DiagModel> Diagnostics;

        public ComponentModel(
            string hintName,
            string ns,
            ImmutableArray<string> enclosingHeaders,
            string accessibility,
            string typeName,
            string componentId,
            int version,
            bool derived,
            bool sceneInstance,
            bool track,
            bool isDirectBlittable,
            ImmutableArray<FieldModel> fields,
            ImmutableArray<DiagModel> diagnostics)
        {
            HintName = hintName;
            Namespace = ns;
            EnclosingHeaders = enclosingHeaders;
            Accessibility = accessibility;
            TypeName = typeName;
            ComponentId = componentId;
            Version = version;
            Derived = derived;
            SceneInstance = sceneInstance;
            Track = track;
            IsDirectBlittable = isDirectBlittable;
            Fields = fields;
            Diagnostics = diagnostics;
        }

        public bool Equals(ComponentModel? other)
        {
            if (other is null) return false;
            if (HintName != other.HintName ||
                Namespace != other.Namespace ||
                Accessibility != other.Accessibility ||
                TypeName != other.TypeName ||
                ComponentId != other.ComponentId ||
                Version != other.Version ||
                Derived != other.Derived ||
                SceneInstance != other.SceneInstance ||
                Track != other.Track ||
                IsDirectBlittable != other.IsDirectBlittable ||
                EnclosingHeaders.Length != other.EnclosingHeaders.Length ||
                Fields.Length != other.Fields.Length ||
                Diagnostics.Length != other.Diagnostics.Length)
            {
                return false;
            }
            for (var i = 0; i < EnclosingHeaders.Length; i++)
                if (EnclosingHeaders[i] != other.EnclosingHeaders[i]) return false;
            for (var i = 0; i < Fields.Length; i++)
                if (!Fields[i].Equals(other.Fields[i])) return false;
            for (var i = 0; i < Diagnostics.Length; i++)
                if (!Diagnostics[i].Equals(other.Diagnostics[i])) return false;
            return true;
        }

        public override bool Equals(object? obj) => Equals(obj as ComponentModel);
        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(HintName);
    }

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var components = context.SyntaxProvider.ForAttributeWithMetadataName(
            ComponentAttrFqn,
            predicate: static (node, _) => node is StructDeclarationSyntax,
            transform: static (ctx, _) => Transform(ctx))
            .Where(static m => m is not null)!;

        context.RegisterSourceOutput(components, static (spc, model) => Emit(spc, model!));
    }

    private static ComponentModel? Transform(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol symbol || ctx.TargetNode is not StructDeclarationSyntax decl)
            return null;
        if (ctx.Attributes.Length == 0) return null;

        var attr = ctx.Attributes[0];
        var compId = attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is string s && s.Length > 0
            ? s
            : symbol.ToDisplayString();

        var version = 1;
        var derived = false;
        var sceneInstance = false;
        var track = false;
        foreach (var kv in attr.NamedArguments)
        {
            switch (kv.Key)
            {
                case "Version" when kv.Value.Value is int v: version = v; break;
                case "Derived" when kv.Value.Value is bool b: derived = b; break;
                case "SceneInstance" when kv.Value.Value is bool b: sceneInstance = b; break;
                case "Track" when kv.Value.Value is bool b: track = b; break;
            }
        }

        var diags = ImmutableArray.CreateBuilder<DiagModel>();
        if (!decl.Modifiers.Any(SyntaxKind.PartialKeyword))
        {
            diags.Add(new DiagModel("ICICLE001", symbol.Name));
        }

        var fields = ImmutableArray.CreateBuilder<FieldModel>();
        var wgslEnd = 0;
        var csEnd = 0;
        var csMaxAlign = 1;
        var wgslMaxAlign = 4;
        // The offset calculation below assumes the default sequential CLR layout.
        var directBlittable = !symbol.GetAttributes().Any(static a =>
            a.AttributeClass?.ToDisplayString() == "System.Runtime.InteropServices.StructLayoutAttribute" &&
            (a.ConstructorArguments.Length != 1 ||
             a.ConstructorArguments[0].Value is not (int)System.Runtime.InteropServices.LayoutKind.Sequential ||
             a.NamedArguments.Any(static p => p.Key == "Pack" && p.Value.Value is not 0)));

        foreach (var member in symbol.GetMembers())
        {
            if (member is not IFieldSymbol f || f.IsStatic || f.IsConst)
                continue;
            if (f.IsImplicitlyDeclared)
            {
                diags.Add(new DiagModel("ICICLE006", (f.AssociatedSymbol ?? f).Name, symbol.Name));
                continue;
            }

            if (!TryClassify(f.Type, out var kind, out var wgslAlign, out var wgslSize, out var csAlign, out var csSize, out var blittableKind))
            {
                diags.Add(new DiagModel("ICICLE002", f.Name, symbol.Name, f.Type.ToDisplayString()));
                continue;
            }

            var schemaName = ToCamelCase(f.Name);
            string? defaultExpr = null;
            var min = double.NaN;
            var max = double.NaN;
            var assetKind = "icicle.asset";
            var animatable = false;
            var rotation = false;

            foreach (var fa in f.GetAttributes())
            {
                if (fa.AttributeClass?.ToDisplayString() != FieldAttrFqn) continue;
                foreach (var kv in fa.NamedArguments)
                {
                    switch (kv.Key)
                    {
                        case "Name" when kv.Value.Value is string custom && custom.Length > 0:
                            schemaName = custom;
                            break;
                        case "Default":
                            defaultExpr = FormatDefault(kind, kv.Value);
                            if (defaultExpr is null && !kv.Value.IsNull)
                                diags.Add(new DiagModel("ICICLE007", f.Name, symbol.Name, DefaultForm(kind)));
                            break;
                        case "Min" when kv.Value.Value is double d:
                            min = d;
                            break;
                        case "Max" when kv.Value.Value is double d:
                            max = d;
                            break;
                        case "AssetKind" when kv.Value.Value is string ak && ak.Length > 0:
                            assetKind = ak;
                            break;
                        case "Animatable" when kv.Value.Value is bool a:
                            animatable = a;
                            break;
                        case "Rotation" when kv.Value.Value is bool r:
                            rotation = r;
                            break;
                    }
                }
            }

            var wgslOff = RoundUp(wgslAlign, wgslEnd);
            var csOff = RoundUp(csAlign, csEnd);
            if (!blittableKind || defaultExpr is not null || wgslOff != csOff)
            {
                directBlittable = false;
            }

            fields.Add(new FieldModel(
                f.Name,
                schemaName,
                kind,
                wgslOff / 4,
                wgslSize / 4,
                defaultExpr,
                min,
                max,
                assetKind,
                animatable,
                rotation));

            wgslEnd = wgslOff + wgslSize;
            wgslMaxAlign = Math.Max(wgslMaxAlign, wgslAlign);
            csEnd = csOff + csSize;
            csMaxAlign = Math.Max(csMaxAlign, csAlign);
        }

        if (fields.Count == 0 || RoundUp(wgslMaxAlign, wgslEnd) != RoundUp(csMaxAlign, csEnd))
        {
            directBlittable = false;
        }

        var enclosing = ImmutableArray.CreateBuilder<string>();
        var parent = symbol.ContainingType;
        var parentStack = new Stack<INamedTypeSymbol>();
        while (parent is not null)
        {
            parentStack.Push(parent);
            parent = parent.ContainingType;
        }
        while (parentStack.Count > 0)
        {
            var p = parentStack.Pop();
            var kw = p.IsRecord
                ? (p.IsValueType ? "partial record struct" : "partial record class")
                : (p.IsValueType ? "partial struct" : "partial class");
            enclosing.Add($"{kw} {p.Name}");
        }

        var ns = symbol.ContainingNamespace is { IsGlobalNamespace: false } n ? n.ToDisplayString() : string.Empty;
        var hintRaw = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            .Replace("global::", string.Empty)
            .Replace('<', '_')
            .Replace('>', '_');

        return new ComponentModel(
            hintName: $"{hintRaw}.IcicleComponent.g.cs",
            ns: ns,
            enclosingHeaders: enclosing.ToImmutable(),
            accessibility: SyntaxFacts.GetText(symbol.DeclaredAccessibility),
            typeName: symbol.Name,
            componentId: compId,
            version: version,
            derived: derived,
            sceneInstance: sceneInstance,
            track: track,
            isDirectBlittable: directBlittable,
            fields: fields.ToImmutable(),
            diagnostics: diags.ToImmutable());
    }

    private static bool TryClassify(
        ITypeSymbol type,
        out GenFieldKind kind,
        out int wgslAlign,
        out int wgslSize,
        out int csAlign,
        out int csSize,
        out bool blittableKind)
    {
        switch (type.SpecialType)
        {
            case SpecialType.System_Single:
                kind = GenFieldKind.Float; wgslAlign = 4; wgslSize = 4; csAlign = 4; csSize = 4; blittableKind = true; return true;
            case SpecialType.System_Double:
                kind = GenFieldKind.Double; wgslAlign = 8; wgslSize = 8; csAlign = 8; csSize = 8; blittableKind = true; return true;
            case SpecialType.System_Int32:
                kind = GenFieldKind.Int; wgslAlign = 4; wgslSize = 4; csAlign = 4; csSize = 4; blittableKind = true; return true;
            case SpecialType.System_UInt32:
                kind = GenFieldKind.UInt; wgslAlign = 4; wgslSize = 4; csAlign = 4; csSize = 4; blittableKind = true; return true;
            case SpecialType.System_Boolean:
                kind = GenFieldKind.Bool; wgslAlign = 4; wgslSize = 4; csAlign = 1; csSize = 1; blittableKind = false; return true;
            case SpecialType.System_Byte:
                kind = GenFieldKind.Byte; wgslAlign = 4; wgslSize = 4; csAlign = 1; csSize = 1; blittableKind = false; return true;
        }

        switch (type.ToDisplayString())
        {
            case "Icicle.Core.Entity":
                kind = GenFieldKind.Entity; wgslAlign = 8; wgslSize = 8; csAlign = 8; csSize = 8; blittableKind = true; return true;
            case "Icicle.Core.AssetHandle":
                kind = GenFieldKind.AssetHandle; wgslAlign = 4; wgslSize = 4; csAlign = 4; csSize = 4; blittableKind = true; return true;
            case "System.Numerics.Vector2":
                kind = GenFieldKind.Vector2; wgslAlign = 8; wgslSize = 8; csAlign = 4; csSize = 8; blittableKind = true; return true;
            case "System.Numerics.Vector3":
                kind = GenFieldKind.Vector3; wgslAlign = 16; wgslSize = 12; csAlign = 4; csSize = 12; blittableKind = false; return true;
            case "System.Numerics.Vector4":
                kind = GenFieldKind.Vector4; wgslAlign = 16; wgslSize = 16; csAlign = 4; csSize = 16; blittableKind = true; return true;
            case "System.Numerics.Quaternion":
                kind = GenFieldKind.Quaternion; wgslAlign = 16; wgslSize = 16; csAlign = 4; csSize = 16; blittableKind = true; return true;
            case "System.Numerics.Matrix4x4":
                kind = GenFieldKind.Matrix4x4; wgslAlign = 16; wgslSize = 64; csAlign = 4; csSize = 64; blittableKind = true; return true;
            default:
                kind = default; wgslAlign = 0; wgslSize = 0; csAlign = 0; csSize = 0; blittableKind = false; return false;
        }
    }

    // Null when the value is not of the form DefaultForm names.
    private static string? FormatDefault(GenFieldKind kind, TypedConstant tc)
    {
        if (VectorLength(kind) is { } length)
        {
            if (tc.Kind != TypedConstantKind.Array || tc.IsNull || tc.Values.Length != length || !tc.Values.All(static v => IsNumber(v.Value))) return null;
            return $"new float[] {{ {string.Join(", ", tc.Values.Select(static v => FormatFloat(Convert.ToSingle(v.Value, CultureInfo.InvariantCulture))))} }}";
        }
        if (tc.Kind == TypedConstantKind.Array) return null;
        return kind switch
        {
            GenFieldKind.Float when IsNumber(tc.Value) => FormatFloat(Convert.ToSingle(tc.Value, CultureInfo.InvariantCulture)),
            GenFieldKind.Double when IsNumber(tc.Value) => FormatDouble(Convert.ToDouble(tc.Value, CultureInfo.InvariantCulture)),
            GenFieldKind.Bool when tc.Value is bool b => b ? "true" : "false",
            GenFieldKind.Int => Integer(tc.Value, int.MinValue, int.MaxValue),
            GenFieldKind.Byte => Integer(tc.Value, 0, byte.MaxValue, "u"),
            GenFieldKind.UInt or GenFieldKind.AssetHandle => Integer(tc.Value, 0, uint.MaxValue, "u"),
            GenFieldKind.Entity when Integer(tc.Value, 0, ulong.MaxValue) is { } raw => $"new global::Icicle.Core.Entity({raw}UL)",
            _ => null,
        };
    }

    private static string DefaultForm(GenFieldKind kind) => kind switch
    {
        _ when VectorLength(kind) is { } length => $"an array of {length} numbers",
        GenFieldKind.Float or GenFieldKind.Double => "a number",
        GenFieldKind.Bool => "true or false",
        GenFieldKind.Int => "a whole number in the range of int",
        GenFieldKind.Byte => "a whole number from 0 to 255",
        _ => "a whole number of 0 or more, in the range of the field",
    };

    private static int? VectorLength(GenFieldKind kind) => kind switch
    {
        GenFieldKind.Vector2 => 2,
        GenFieldKind.Vector3 => 3,
        GenFieldKind.Vector4 or GenFieldKind.Quaternion => 4,
        GenFieldKind.Matrix4x4 => 16,
        _ => null,
    };

    private static bool IsNumber(object? value) => value is float or double or byte or sbyte or short or ushort or int or uint or long or ulong;

    private static string? Integer(object? value, decimal min, decimal max, string suffix = "")
    {
        if (!IsNumber(value) || value is float or double) return null;
        var number = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
        return number < min || number > max ? null : number.ToString(CultureInfo.InvariantCulture) + suffix;
    }

    private static string FormatFloat(float f)
    {
        if (float.IsNaN(f)) return "float.NaN";
        if (float.IsPositiveInfinity(f)) return "float.PositiveInfinity";
        if (float.IsNegativeInfinity(f)) return "float.NegativeInfinity";
        return f.ToString("R", CultureInfo.InvariantCulture) + "f";
    }

    private static string FormatDouble(double d)
    {
        if (double.IsNaN(d)) return "double.NaN";
        if (double.IsPositiveInfinity(d)) return "double.PositiveInfinity";
        if (double.IsNegativeInfinity(d)) return "double.NegativeInfinity";
        return d.ToString("R", CultureInfo.InvariantCulture) + "d";
    }

    private static string ToCamelCase(string name)
    {
        if (string.IsNullOrEmpty(name) || !char.IsUpper(name[0])) return name;
        return char.ToLowerInvariant(name[0]) + name.Substring(1);
    }

    private static int RoundUp(int align, int n) => ((n + align - 1) / align) * align;

    private static void Emit(SourceProductionContext spc, ComponentModel model)
    {
        if (model.Diagnostics.Length > 0)
        {
            foreach (var d in model.Diagnostics)
            {
                var desc = d.Id switch
                {
                    "ICICLE001" => MustBePartial,
                    "ICICLE006" => NotAField,
                    "ICICLE007" => WrongDefault,
                    _ => UnsupportedFieldType,
                };
                spc.ReportDiagnostic(Diagnostic.Create(desc, Location.None, d.Arg0, d.Arg1, d.Arg2));
            }
            return;
        }

        var sb = new StringBuilder(1024);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();

        var indent = 0;
        void Indent()
        {
            for (var i = 0; i < indent; i++) sb.Append("    ");
        }

        if (model.Namespace.Length > 0)
        {
            sb.Append("namespace ").Append(model.Namespace).AppendLine(";");
            sb.AppendLine();
        }

        foreach (var header in model.EnclosingHeaders)
        {
            Indent();
            sb.Append(header).AppendLine();
            Indent();
            sb.AppendLine("{");
            indent++;
        }

        Indent();
        if (model.Accessibility.Length > 0) sb.Append(model.Accessibility).Append(' ');
        sb.Append("partial struct ").AppendLine(model.TypeName);
        Indent();
        sb.AppendLine("{");
        indent++;

        // Schema creation.
        Indent();
        if (model.Fields.Length == 0)
        {
            sb.AppendLine("private static readonly global::Icicle.Core.ComponentSchema __icicleSchema = global::Icicle.Core.ComponentSchema.Empty;");
        }
        else
        {
            sb.AppendLine("private static readonly global::Icicle.Core.ComponentSchema __icicleSchema = global::Icicle.Core.ComponentSchema.Create(");
            indent++;
            for (var i = 0; i < model.Fields.Length; i++)
            {
                var f = model.Fields[i];
                Indent();
                sb.Append('(').Append(SymbolDisplay.FormatLiteral(f.SchemaName, true)).Append(", ");
                sb.Append(BaseSchemaExpr(f));
                if (f.Kind == GenFieldKind.Byte && double.IsNaN(f.Min) && double.IsNaN(f.Max))
                {
                    sb.Append(".Bounds(0d, 255d)");
                }
                else if (!double.IsNaN(f.Min) || !double.IsNaN(f.Max))
                {
                    var minArg = !double.IsNaN(f.Min) ? FormatDouble(f.Min) : (f.Kind == GenFieldKind.Byte ? "0d" : "null");
                    var maxArg = !double.IsNaN(f.Max) ? FormatDouble(f.Max) : (f.Kind == GenFieldKind.Byte ? "255d" : "null");
                    sb.Append(".Bounds(").Append(minArg).Append(", ").Append(maxArg).Append(')');
                }
                if (f.DefaultExpr is not null)
                {
                    sb.Append(".Default(").Append(f.DefaultExpr).Append(')');
                }
                if (f.Rotation)
                {
                    sb.Append(".Animatable(asRotation: true)");
                }
                else if (f.Animatable)
                {
                    sb.Append(".Animatable()");
                }
                sb.Append(')');
                sb.AppendLine(i + 1 < model.Fields.Length ? "," : ");");
            }
            indent--;
        }

        // Static cached per-word XOR masks for fields with defaults.
        for (var i = 0; i < model.Fields.Length; i++)
        {
            var f = model.Fields[i];
            if (!f.HasDefault) continue;
            for (var w = 0; w < f.WordCount; w++)
            {
                Indent();
                sb.Append("private static readonly uint __icicleMask_").Append(i).Append('_').Append(w)
                    .Append(" = __icicleSchema.Fields[").Append(i).Append("].Field.Mask is { } __m_").Append(i).Append('_').Append(w)
                    .Append(" ? __m_").Append(i).Append('_').Append(w).Append('[').Append(w).AppendLine("] : 0u;");
            }
        }

        // Definition field.
        sb.AppendLine();
        Indent();
        sb.Append("public static readonly global::Icicle.Core.ComponentDefinition<").Append(model.TypeName).Append("> Definition = ")
            .Append("global::Icicle.Core.ComponentDefinition.Define<").Append(model.TypeName).AppendLine(">(");
        indent++;
        Indent();
        sb.Append(SymbolDisplay.FormatLiteral(model.ComponentId, true)).AppendLine(",");
        Indent();
        sb.AppendLine("__icicleSchema,");
        Indent();
        sb.AppendLine("readRow: ReadRow,");
        Indent();
        sb.AppendLine("writeRow: WriteRow,");
        Indent();
        sb.Append("isDirectBlittable: ").Append(model.IsDirectBlittable ? "true" : "false").AppendLine(",");
        Indent();
        sb.Append("version: ").Append(model.Version.ToString(CultureInfo.InvariantCulture)).AppendLine(",");
        Indent();
        sb.Append("derived: ").Append(model.Derived ? "true" : "false").AppendLine(",");
        Indent();
        sb.Append("sceneInstance: ").Append(model.SceneInstance ? "true" : "false").AppendLine(",");
        Indent();
        sb.Append("track: ").Append(model.Track ? "true" : "false").AppendLine(");");
        indent--;

        // ReadRow.
        sb.AppendLine();
        Indent();
        sb.AppendLine("[global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
        Indent();
        sb.Append("public static ").Append(model.TypeName).AppendLine(" ReadRow(global::System.ReadOnlySpan<uint> words, int baseWord)");
        Indent();
        sb.AppendLine("{");
        indent++;
        Indent();
        sb.Append(model.TypeName).AppendLine(" value = default;");
        for (var i = 0; i < model.Fields.Length; i++)
        {
            EmitReadField(sb, indent, i, model.Fields[i]);
        }
        Indent();
        sb.AppendLine("return value;");
        indent--;
        Indent();
        sb.AppendLine("}");

        // WriteRow.
        sb.AppendLine();
        Indent();
        sb.AppendLine("[global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
        Indent();
        sb.Append("public static void WriteRow(global::System.Span<uint> words, int baseWord, in ").Append(model.TypeName).AppendLine(" value)");
        Indent();
        sb.AppendLine("{");
        indent++;
        for (var i = 0; i < model.Fields.Length; i++)
        {
            EmitWriteField(sb, indent, i, model.Fields[i]);
        }
        indent--;
        Indent();
        sb.AppendLine("}");

        indent--;
        Indent();
        sb.AppendLine("}");

        for (var e = 0; e < model.EnclosingHeaders.Length; e++)
        {
            indent--;
            Indent();
            sb.AppendLine("}");
        }

        spc.AddSource(model.HintName, sb.ToString());
    }

    private static string BaseSchemaExpr(FieldModel f) => f.Kind switch
    {
        GenFieldKind.Float => "global::Icicle.Core.FieldSchema.F32",
        GenFieldKind.Double => "global::Icicle.Core.FieldSchema.F64",
        GenFieldKind.Int => "global::Icicle.Core.FieldSchema.I32",
        GenFieldKind.UInt or GenFieldKind.Byte => "global::Icicle.Core.FieldSchema.U32",
        GenFieldKind.Bool => "global::Icicle.Core.FieldSchema.Bool",
        GenFieldKind.Entity => "global::Icicle.Core.FieldSchema.EntityRef",
        GenFieldKind.AssetHandle => $"global::Icicle.Core.FieldSchema.AssetRef({SymbolDisplay.FormatLiteral(f.AssetKind, true)})",
        GenFieldKind.Vector2 => "global::Icicle.Core.FieldSchema.Vec2f",
        GenFieldKind.Vector3 => "global::Icicle.Core.FieldSchema.Vec3f",
        GenFieldKind.Vector4 or GenFieldKind.Quaternion => "global::Icicle.Core.FieldSchema.Vec4f",
        GenFieldKind.Matrix4x4 => "global::Icicle.Core.FieldSchema.Mat4x4f",
        _ => "global::Icicle.Core.FieldSchema.U32",
    };

    private static string ReadWord(int fieldIdx, FieldModel f, int w)
    {
        var idx = f.WordOffset + w;
        var raw = idx == 0 ? "words[baseWord]" : $"words[baseWord + {idx.ToString(CultureInfo.InvariantCulture)}]";
        return f.HasDefault ? $"({raw} ^ __icicleMask_{fieldIdx}_{w})" : raw;
    }

    private static string ReadFloat(int fieldIdx, FieldModel f, int w) =>
        $"global::System.BitConverter.UInt32BitsToSingle({ReadWord(fieldIdx, f, w)})";

    private static string MaskSuffix(int fieldIdx, FieldModel f, int w) =>
        f.HasDefault ? $" ^ __icicleMask_{fieldIdx}_{w}" : string.Empty;

    private static string WordSlot(FieldModel f, int w)
    {
        var idx = f.WordOffset + w;
        return idx == 0 ? "words[baseWord]" : $"words[baseWord + {idx.ToString(CultureInfo.InvariantCulture)}]";
    }

    private static void EmitIndent(StringBuilder sb, int indent)
    {
        for (var i = 0; i < indent; i++) sb.Append("    ");
    }

    private static void EmitReadField(StringBuilder sb, int indent, int i, FieldModel f)
    {
        EmitIndent(sb, indent);
        sb.Append("value.").Append(f.MemberName).Append(" = ");
        switch (f.Kind)
        {
            case GenFieldKind.Float:
                sb.Append(ReadFloat(i, f, 0)).AppendLine(";");
                break;
            case GenFieldKind.Double:
                sb.Append("global::System.BitConverter.UInt64BitsToDouble(")
                    .Append(ReadWord(i, f, 0)).Append(" | ((ulong)").Append(ReadWord(i, f, 1)).AppendLine(" << 32));");
                break;
            case GenFieldKind.Int:
                sb.Append("unchecked((int)").Append(ReadWord(i, f, 0)).AppendLine(");");
                break;
            case GenFieldKind.UInt:
                sb.Append(ReadWord(i, f, 0)).AppendLine(";");
                break;
            case GenFieldKind.Bool:
                sb.Append(ReadWord(i, f, 0)).AppendLine(" != 0u;");
                break;
            case GenFieldKind.Byte:
                sb.Append("unchecked((byte)").Append(ReadWord(i, f, 0)).AppendLine(");");
                break;
            case GenFieldKind.Entity:
                sb.Append("new global::Icicle.Core.Entity(")
                    .Append(ReadWord(i, f, 0)).Append(" | ((ulong)").Append(ReadWord(i, f, 1)).AppendLine(" << 32));");
                break;
            case GenFieldKind.AssetHandle:
                sb.Append("new global::Icicle.Core.AssetHandle(").Append(ReadWord(i, f, 0)).AppendLine(");");
                break;
            case GenFieldKind.Vector2:
                sb.Append("new global::System.Numerics.Vector2(")
                    .Append(ReadFloat(i, f, 0)).Append(", ").Append(ReadFloat(i, f, 1)).AppendLine(");");
                break;
            case GenFieldKind.Vector3:
                sb.Append("new global::System.Numerics.Vector3(")
                    .Append(ReadFloat(i, f, 0)).Append(", ").Append(ReadFloat(i, f, 1)).Append(", ").Append(ReadFloat(i, f, 2)).AppendLine(");");
                break;
            case GenFieldKind.Vector4:
                sb.Append("new global::System.Numerics.Vector4(")
                    .Append(ReadFloat(i, f, 0)).Append(", ").Append(ReadFloat(i, f, 1)).Append(", ")
                    .Append(ReadFloat(i, f, 2)).Append(", ").Append(ReadFloat(i, f, 3)).AppendLine(");");
                break;
            case GenFieldKind.Quaternion:
                sb.Append("new global::System.Numerics.Quaternion(")
                    .Append(ReadFloat(i, f, 0)).Append(", ").Append(ReadFloat(i, f, 1)).Append(", ")
                    .Append(ReadFloat(i, f, 2)).Append(", ").Append(ReadFloat(i, f, 3)).AppendLine(");");
                break;
            case GenFieldKind.Matrix4x4:
                sb.Append("new global::System.Numerics.Matrix4x4(");
                for (var w = 0; w < 16; w++)
                {
                    if (w > 0) sb.Append(", ");
                    sb.Append(ReadFloat(i, f, w));
                }
                sb.AppendLine(");");
                break;
        }
    }

    private static readonly string[] MatrixMembers =
    {
        "M11", "M12", "M13", "M14",
        "M21", "M22", "M23", "M24",
        "M31", "M32", "M33", "M34",
        "M41", "M42", "M43", "M44",
    };

    private static void EmitWriteFloat(StringBuilder sb, int indent, int i, FieldModel f, int w, string expr)
    {
        EmitIndent(sb, indent);
        sb.Append(WordSlot(f, w)).Append(" = global::Icicle.Core.FieldSchema.FloatToCanonicalBits(")
            .Append(expr).Append(')').Append(MaskSuffix(i, f, w)).AppendLine(";");
    }

    private static void EmitWriteField(StringBuilder sb, int indent, int i, FieldModel f)
    {
        var m = $"value.{f.MemberName}";
        switch (f.Kind)
        {
            case GenFieldKind.Float:
                EmitWriteFloat(sb, indent, i, f, 0, m);
                break;
            case GenFieldKind.Double:
                EmitIndent(sb, indent);
                sb.Append("var __d").Append(i).Append(" = global::Icicle.Core.FieldSchema.DoubleToCanonicalBits(").Append(m).AppendLine(");");
                EmitIndent(sb, indent);
                sb.Append(WordSlot(f, 0)).Append(" = (uint)(__d").Append(i).Append(" & 0xFFFF_FFFFUL)").Append(MaskSuffix(i, f, 0)).AppendLine(";");
                EmitIndent(sb, indent);
                sb.Append(WordSlot(f, 1)).Append(" = (uint)(__d").Append(i).Append(" >> 32)").Append(MaskSuffix(i, f, 1)).AppendLine(";");
                break;
            case GenFieldKind.Int:
                EmitIndent(sb, indent);
                sb.Append(WordSlot(f, 0)).Append(" = unchecked((uint)").Append(m).Append(')').Append(MaskSuffix(i, f, 0)).AppendLine(";");
                break;
            case GenFieldKind.UInt:
                EmitIndent(sb, indent);
                sb.Append(WordSlot(f, 0)).Append(" = ").Append(m).Append(MaskSuffix(i, f, 0)).AppendLine(";");
                break;
            case GenFieldKind.Bool:
                EmitIndent(sb, indent);
                sb.Append(WordSlot(f, 0)).Append(" = (").Append(m).Append(" ? 1u : 0u)").Append(MaskSuffix(i, f, 0)).AppendLine(";");
                break;
            case GenFieldKind.Byte:
                EmitIndent(sb, indent);
                sb.Append(WordSlot(f, 0)).Append(" = (uint)").Append(m).Append(MaskSuffix(i, f, 0)).AppendLine(";");
                break;
            case GenFieldKind.Entity:
                EmitIndent(sb, indent);
                sb.Append(WordSlot(f, 0)).Append(" = (uint)(").Append(m).Append(".Raw & 0xFFFF_FFFFUL)").Append(MaskSuffix(i, f, 0)).AppendLine(";");
                EmitIndent(sb, indent);
                sb.Append(WordSlot(f, 1)).Append(" = (uint)(").Append(m).Append(".Raw >> 32)").Append(MaskSuffix(i, f, 1)).AppendLine(";");
                break;
            case GenFieldKind.AssetHandle:
                EmitIndent(sb, indent);
                sb.Append(WordSlot(f, 0)).Append(" = ").Append(m).Append(".Value").Append(MaskSuffix(i, f, 0)).AppendLine(";");
                break;
            case GenFieldKind.Vector2:
                EmitWriteFloat(sb, indent, i, f, 0, $"{m}.X");
                EmitWriteFloat(sb, indent, i, f, 1, $"{m}.Y");
                break;
            case GenFieldKind.Vector3:
                EmitWriteFloat(sb, indent, i, f, 0, $"{m}.X");
                EmitWriteFloat(sb, indent, i, f, 1, $"{m}.Y");
                EmitWriteFloat(sb, indent, i, f, 2, $"{m}.Z");
                break;
            case GenFieldKind.Vector4:
            case GenFieldKind.Quaternion:
                EmitWriteFloat(sb, indent, i, f, 0, $"{m}.X");
                EmitWriteFloat(sb, indent, i, f, 1, $"{m}.Y");
                EmitWriteFloat(sb, indent, i, f, 2, $"{m}.Z");
                EmitWriteFloat(sb, indent, i, f, 3, $"{m}.W");
                break;
            case GenFieldKind.Matrix4x4:
                for (var w = 0; w < 16; w++)
                {
                    EmitWriteFloat(sb, indent, i, f, w, $"{m}.{MatrixMembers[w]}");
                }
                break;
        }
    }
}
