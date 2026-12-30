using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System.Collections.Immutable;
using System.Text;

namespace MinimalKafka.Generators;

/// <summary>
/// Intercepts <c>MapTopic(string, Delegate)</c> call sites whose handler is a lambda or method group and
/// emits compile-time parameter binding, so no reflection or <c>DynamicInvoke</c> is needed at runtime.
/// Call sites that cannot be handled keep using the reflection-based runtime adapter.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class MapTopicInterceptorGenerator : IIncrementalGenerator
{
    private const string AttributesNamespace = "MinimalKafka.Attributes.";
    private const string Binder = "global::MinimalKafka.Runtime.HandlerBinder";

    private static readonly SymbolDisplayFormat _typeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    /// <summary>Registers syntax and source output pipelines.</summary>
    /// <param name="context">Generator initialization context.</param>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var sites = context.SyntaxProvider
            .CreateSyntaxProvider(
                predicate: static (node, _) => node is InvocationExpressionSyntax
                {
                    Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "MapTopic" },
                    ArgumentList.Arguments.Count: 2,
                },
                transform: static (ctx, ct) => GetSite(ctx, ct))
            .Where(static site => site.HasValue)
            .Select(static (site, _) => site!.Value)
            .Collect();

        context.RegisterSourceOutput(sites, static (spc, all) => Emit(spc, all));
    }

    private static (int Version, string Data, string Body)? GetSite(GeneratorSyntaxContext context, CancellationToken ct)
    {
        var invocation = (InvocationExpressionSyntax)context.Node;
        var arguments = invocation.ArgumentList.Arguments;
        if (arguments.Any(static a => !a.RefKindKeyword.IsKind(SyntaxKind.None)))
        {
            return null;
        }

        var model = context.SemanticModel;
        if (model.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol target || !IsMapTopic(target))
        {
            return null;
        }

        var handlerArgument = arguments.FirstOrDefault(static a => a.NameColon?.Name.Identifier.ValueText == "handler")
            ?? (arguments[1].NameColon is null ? arguments[1] : null);
        if (handlerArgument is null)
        {
            return null;
        }

        var handlerExpression = handlerArgument.Expression;
        while (handlerExpression is ParenthesizedExpressionSyntax parenthesized)
        {
            handlerExpression = parenthesized.Expression;
        }

        ITypeSymbol? delegateType = null;
        if (handlerExpression is CastExpressionSyntax cast)
        {
            delegateType = model.GetTypeInfo(cast.Type, ct).Type;
            if (delegateType is not INamedTypeSymbol { TypeKind: TypeKind.Delegate }
                || !IsUsableType(model.Compilation, delegateType))
            {
                return null;
            }

            handlerExpression = cast.Expression;
            while (handlerExpression is ParenthesizedExpressionSyntax parenthesized)
            {
                handlerExpression = parenthesized.Expression;
            }
        }

        if (handlerExpression is not (AnonymousFunctionExpressionSyntax or IdentifierNameSyntax or MemberAccessExpressionSyntax))
        {
            return null;
        }

        var handlerInfo = model.GetSymbolInfo(handlerExpression, ct);
        var handlerSymbol = handlerInfo.Symbol ?? (handlerInfo.CandidateSymbols.Length == 1 ? handlerInfo.CandidateSymbols[0] : null);
        if (handlerSymbol is not IMethodSymbol handler)
        {
            return null;
        }

        if (handlerExpression is IdentifierNameSyntax or MemberAccessExpressionSyntax
            && IsDynamicallyDispatched(handler))
        {
            return null;
        }

        if (delegateType is INamedTypeSymbol { DelegateInvokeMethod: { } invoke }
            && (!SymbolEqualityComparer.Default.Equals(invoke.ReturnType, handler.ReturnType)
                || invoke.Parameters.Length != handler.Parameters.Length
                || invoke.Parameters.Where((p, i) =>
                    p.RefKind != handler.Parameters[i].RefKind
                    || !SymbolEqualityComparer.Default.Equals(p.Type, handler.Parameters[i].Type)).Any()))
        {
            return null;
        }

        var body = BuildBody(model.Compilation, handler, delegateType);
        if (body is null)
        {
            return null;
        }

#pragma warning disable RSEXPERIMENTAL002
        var location = model.GetInterceptableLocation(invocation, ct);
#pragma warning restore RSEXPERIMENTAL002
        return location is null ? null : (location.Version, location.Data, body);
    }

    private static bool IsDynamicallyDispatched(IMethodSymbol method) =>
        method.ContainingType.TypeKind == TypeKind.Interface
        || (!method.IsStatic && (method.IsVirtual || method.IsAbstract || method.IsOverride));

    private static bool IsMapTopic(IMethodSymbol method)
    {
        if (method.Name != "MapTopic")
        {
            return false;
        }

        for (var type = method.ContainingType; type is not null; type = type.ContainingType)
        {
            if (type.Name == "KafkaConsumerApplicationBuilderExtensions" && type.ContainingNamespace.ToDisplayString() == "MinimalKafka")
            {
                return true;
            }
        }

        return false;
    }

    private static string? BuildBody(Compilation compilation, IMethodSymbol handler, ITypeSymbol? delegateType)
    {
        if (handler.IsGenericMethod || handler.IsExtensionMethod || handler.Parameters.Length > 16)
        {
            return null;
        }

        var returnsVoid = handler.ReturnsVoid;
        if (!returnsVoid && handler.ReturnType.ToDisplayString() != "System.Threading.Tasks.Task")
        {
            return null;
        }

        if (handler.Parameters.Any(static p => p.RefKind != RefKind.None || p.HasExplicitDefaultValue || p.IsParams))
        {
            return null;
        }

        if (handler.Parameters.Any(p => !IsUsableType(compilation, p.Type)))
        {
            return null;
        }

        var parameters = handler.Parameters;
        var hasExplicitKey = parameters.Any(static p => HasAttribute(p, "FromKeyAttribute"));
        var hasExplicitValue = parameters.Any(static p => HasAttribute(p, "FromValueAttribute"));
        var implicitKeyAssigned = false;
        var implicitValueAssigned = false;

        var code = new StringBuilder();
        var names = new List<string>();

        for (var index = 0; index < parameters.Length; index++)
        {
            var parameter = parameters[index];
            var type = parameter.Type;
            var typeName = type.ToDisplayString(_typeFormat);
            var parameterName = Literal(parameter.Name);
            string expression;

            if (SymbolEqualityComparer.Default.Equals(type, compilation.GetTypeByMetadataName("MinimalKafka.KafkaContext")))
            {
                expression = "context";
            }
            else if (type.ToDisplayString() == "System.Threading.CancellationToken")
            {
                expression = "context.CancellationToken";
            }
            else
            {
                var service = HasAttribute(parameter, "FromServicesAttribute");
                var key = HasAttribute(parameter, "FromKeyAttribute");
                var value = HasAttribute(parameter, "FromValueAttribute");
                var header = GetAttribute(parameter, "FromHeaderAttribute");
                var count = (service ? 1 : 0) + (key ? 1 : 0) + (value ? 1 : 0) + (header is null ? 0 : 1);
                if (count > 1)
                {
                    return null;
                }

                if (header is null && count == 0)
                {
                    if (!hasExplicitKey && !implicitKeyAssigned && string.Equals(parameter.Name, "key", StringComparison.OrdinalIgnoreCase))
                    {
                        key = true;
                        implicitKeyAssigned = true;
                    }
                    else if (!hasExplicitValue && !implicitValueAssigned && string.Equals(parameter.Name, "value", StringComparison.OrdinalIgnoreCase))
                    {
                        value = true;
                        implicitValueAssigned = true;
                    }
                }

                if (header is not null)
                {
                    var headerName = header.NamedArguments.FirstOrDefault(static a => a.Key == "Name").Value.Value as string;
                    if (string.IsNullOrWhiteSpace(headerName))
                    {
                        return null;
                    }

                    var headerExpression = BuildHeader(type, Literal(headerName!), parameterName);
                    if (headerExpression is null)
                    {
                        return null;
                    }

                    expression = headerExpression;
                }
                else if (key)
                {
                    expression = $"await {Binder}.BindKeyAsync<{typeName}>(context, {parameterName}).ConfigureAwait(false)";
                }
                else if (value)
                {
                    expression = $"await {Binder}.BindValueAsync<{typeName}>(context, {parameterName}).ConfigureAwait(false)";
                }
                else
                {
                    expression = $"{Binder}.BindService<{typeName}>(context, {parameterName})";
                }
            }

            code.Append("    var a").Append(index).Append(" = ").Append(expression).AppendLine(";");
            names.Add("a" + index);
        }

        var delegateTypeName = delegateType?.ToDisplayString(_typeFormat) ?? "global::" + BuildDelegateType(parameters, returnsVoid);
        var call = $"handler({string.Join(", ", names)})";
        var invoke = returnsVoid
            ? $"    {call};"
            : $"    await {call}.ConfigureAwait(false);";

        return $"var handler = ({delegateTypeName})d;\n"
            + "return builder.MapConsumer(topic, async context =>\n{\n"
            + code
            + invoke
            + "\n});";
    }

    private static string BuildDelegateType(ImmutableArray<IParameterSymbol> parameters, bool returnsVoid)
    {
        var args = parameters.Select(static p => p.Type.ToDisplayString(_typeFormat)).ToList();
        if (returnsVoid)
        {
            return args.Count == 0 ? "System.Action" : $"System.Action<{string.Join(", ", args)}>";
        }

        args.Add("global::System.Threading.Tasks.Task");
        return $"System.Func<{string.Join(", ", args)}>";
    }

    private static string? BuildHeader(ITypeSymbol type, string headerName, string parameterName)
    {
        var typeName = type.ToDisplayString(_typeFormat);
        if (type.SpecialType == SpecialType.System_String)
        {
            return $"{Binder}.BindHeader(context, {headerName}, {parameterName}, true)";
        }

        var nullable = type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };
        var underlying = nullable ? ((INamedTypeSymbol)type).TypeArguments[0] : type;
        if (!underlying.IsValueType)
        {
            return null;
        }

        var underlyingName = underlying.ToDisplayString(_typeFormat);
        if (underlying.TypeKind == TypeKind.Enum)
        {
            return nullable
                ? $"{Binder}.BindNullableEnumHeader<{underlyingName}>(context, {headerName})"
                : $"{Binder}.BindEnumHeader<{typeName}>(context, {headerName}, {parameterName})";
        }

        var parsable = underlying.AllInterfaces.Any(static i =>
            i.Name == "IParsable" && i.ContainingNamespace.ToDisplayString() == "System");
        if (!parsable)
        {
            return null;
        }

        return nullable
            ? $"{Binder}.BindNullableParsableHeader<{underlyingName}>(context, {headerName})"
            : $"{Binder}.BindParsableHeader<{typeName}>(context, {headerName}, {parameterName})";
    }

    private static bool IsUsableType(Compilation compilation, ITypeSymbol type)
    {
        switch (type)
        {
            case ITypeParameterSymbol:
            case IErrorTypeSymbol:
            case IPointerTypeSymbol:
            case IFunctionPointerTypeSymbol:
            case IDynamicTypeSymbol:
                return false;
            case IArrayTypeSymbol array:
                return IsUsableType(compilation, array.ElementType);
            case INamedTypeSymbol named:
                if (named.IsAnonymousType || named.IsRefLikeType || !compilation.IsSymbolAccessibleWithin(named, compilation.Assembly))
                {
                    return false;
                }

                return (named.ContainingType is null || IsUsableType(compilation, named.ContainingType))
                    && named.TypeArguments.All(a => IsUsableType(compilation, a));
            default:
                return true;
        }
    }

    private static bool HasAttribute(IParameterSymbol parameter, string name) => GetAttribute(parameter, name) is not null;

    private static AttributeData? GetAttribute(IParameterSymbol parameter, string name) =>
        parameter.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == AttributesNamespace + name);

    private static string Literal(string value) => SymbolDisplay.FormatLiteral(value, quote: true);

    private static void Emit(SourceProductionContext context, ImmutableArray<(int Version, string Data, string Body)> sites)
    {
        if (sites.IsDefaultOrEmpty)
        {
            return;
        }

        var groups = sites
            .GroupBy(static s => s.Body)
            .OrderBy(static g => g.Key, StringComparer.Ordinal);

        var source = new StringBuilder();
        source.AppendLine("// <auto-generated/>");
        source.AppendLine("#nullable enable");
        source.AppendLine("#pragma warning disable CS1998");
        source.AppendLine();
        source.AppendLine("namespace System.Runtime.CompilerServices");
        source.AppendLine("{");
        source.AppendLine("    [global::System.AttributeUsage(global::System.AttributeTargets.Method, AllowMultiple = true)]");
        source.AppendLine("    internal sealed class InterceptsLocationAttribute : global::System.Attribute");
        source.AppendLine("    {");
        source.AppendLine("        public InterceptsLocationAttribute(int version, string data)");
        source.AppendLine("        {");
        source.AppendLine("        }");
        source.AppendLine("    }");
        source.AppendLine("}");
        source.AppendLine();
        source.AppendLine("namespace MinimalKafka.Generated");
        source.AppendLine("{");
        source.AppendLine("    internal static class MapTopicInterceptors");
        source.AppendLine("    {");

        var number = 0;
        foreach (var group in groups)
        {
            foreach (var site in group.Distinct().OrderBy(static s => s.Data, StringComparer.Ordinal))
            {
                source.Append("        [global::System.Runtime.CompilerServices.InterceptsLocation(")
                    .Append(site.Version).Append(", ").Append(Literal(site.Data)).AppendLine(")]");
            }

            source.AppendLine($"        internal static global::MinimalKafka.TopicBuilder MapTopic_{number++}<T>(this T builder, string topic, global::System.Delegate d)");
            source.AppendLine("            where T : global::Microsoft.AspNetCore.Builder.IApplicationBuilder");
            source.AppendLine("        {");
            foreach (var line in group.Key.Split('\n'))
            {
                var text = line.TrimEnd('\r');
                source.AppendLine(text.Length == 0 ? text : "        " + text);
            }

            source.AppendLine("        }");
            source.AppendLine();
        }

        source.AppendLine("    }");
        source.AppendLine("}");

        context.AddSource("MapTopicInterceptors.g.cs", SourceText.From(source.ToString(), Encoding.UTF8));
    }
}
