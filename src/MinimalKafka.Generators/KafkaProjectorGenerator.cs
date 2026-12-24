using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;

namespace MinimalKafka.Generators;

/// <summary>
/// Generates <c>IAggregateProjector&lt;TKey, TState&gt;</c> implementations for classes marked with
/// <c>AggregateProjectorAttribute&lt;TKey, TState&gt;</c>.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class KafkaProjectorGenerator : IIncrementalGenerator
{
    private static readonly string _projectorTemplate = LoadTemplate("AggregateProjector");
    private static readonly string _applyTemplate = LoadTemplate("AggregateProjectorApply");
    private static readonly string _caseTemplate = LoadTemplate("AggregateProjectorCase").TrimEnd('\r', '\n');

    private static readonly DiagnosticDescriptor _typeMustBePartial = new(
        id: "MKP001",
        title: "Kafka projector type must be partial",
        messageFormat: "Type '{0}' is marked with KafkaProjector but is not declared partial",
        category: "MinimalKafka.Generators",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor _noValidHandlers = new(
        id: "MKP002",
        title: "No valid Apply handlers found",
        messageFormat: "Type '{0}' is marked with KafkaProjector but does not contain any valid Apply handlers with signature 'ApplyResults<TState> Apply(TState current, TEvent @event)' or 'ApplyResults<TState> Apply(TKey key, TState current, TEvent @event)', optionally including one KafkaContext parameter",
        category: "MinimalKafka.Generators",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor _inconsistentStateType = new(
        id: "MKP003",
        title: "Inconsistent projector state type",
        messageFormat: "Type '{0}' contains Apply handlers whose state type does not match the attribute state type '{1}'",
        category: "MinimalKafka.Generators",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor _duplicateEventHandler = new(
        id: "MKP004",
        title: "Duplicate event handler",
        messageFormat: "Type '{0}' contains multiple Apply handlers for event type name '{1}'",
        category: "MinimalKafka.Generators",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor _genericProjectorNotSupported = new(
        id: "MKP005",
        title: "Generic projector types are not supported",
        messageFormat: "Type '{0}' is generic and Kafka projector source generation currently supports only non-generic classes",
        category: "MinimalKafka.Generators",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor _nestedProjectorNotSupported = new(
        id: "MKP006",
        title: "Nested projector types are not supported",
        messageFormat: "Type '{0}' is nested and Kafka projector source generation currently supports only top-level classes",
        category: "MinimalKafka.Generators",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor _multipleProjectorAttributes = new(
        id: "MKP007",
        title: "Multiple projector attributes are not supported",
        messageFormat: "Type '{0}' must have exactly one AggregateProjector attribute",
        category: "MinimalKafka.Generators",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor _invalidHandlerKey = new(
        id: "MKP008",
        title: "Invalid projector handler key type",
        messageFormat: "Type '{0}' has an Apply handler whose key type does not match the projector key type",
        category: "MinimalKafka.Generators",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private sealed class Candidate(INamedTypeSymbol typeSymbol, ImmutableArray<AttributeData> attributes, Location? location)
    {
        public INamedTypeSymbol TypeSymbol { get; } = typeSymbol;

        public ImmutableArray<AttributeData> Attributes { get; } = attributes;

        public Location? Location { get; } = location;
    }

    /// <summary>
    /// Registers syntax and source output pipelines.
    /// </summary>
    /// <param name="context">Generator initialization context.</param>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var candidates = context.SyntaxProvider
            .CreateSyntaxProvider(
                predicate: static (node, _) => node is ClassDeclarationSyntax { AttributeLists.Count: > 0 },
                transform: static (ctx, ct) => GetCandidate(ctx, ct))
            .Where(static candidate => candidate is not null)
            .Select(static (candidate, _) => candidate!);

        context.RegisterSourceOutput(candidates, static (spc, candidate) => Execute(spc, candidate));
    }

    private static Candidate? GetCandidate(GeneratorSyntaxContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (context.Node is not ClassDeclarationSyntax classDeclaration)
        {
            return null;
        }

        if (context.SemanticModel.GetDeclaredSymbol(classDeclaration, cancellationToken) is not INamedTypeSymbol typeSymbol)
        {
            return null;
        }

        var attributes = typeSymbol.GetAttributes()
            .Where(attribute => IsKafkaProjectorAttribute(attribute.AttributeClass))
            .ToImmutableArray();
        if (attributes.IsEmpty || attributes[0].ApplicationSyntaxReference is not { } reference ||
            !reference.GetSyntax(cancellationToken).AncestorsAndSelf().Any(node => node == classDeclaration))
        {
            return null;
        }

        return new Candidate(typeSymbol, attributes, classDeclaration.Identifier.GetLocation());
    }

    private static bool IsKafkaProjectorAttribute(INamedTypeSymbol? attributeType)
    {
        return attributeType is { MetadataName: "AggregateProjectorAttribute`2" } &&
            attributeType.ContainingNamespace.ToDisplayString() == "MinimalKafka.Stream.Aggregate";
    }

    private static void Execute(SourceProductionContext context, Candidate candidate)
    {
        var type = candidate.TypeSymbol;
        var location = candidate.Location ?? type.Locations.FirstOrDefault();

        if (type.TypeParameters.Length > 0)
        {
            context.ReportDiagnostic(Diagnostic.Create(_genericProjectorNotSupported, location, type.Name));
            return;
        }

        if (type.ContainingType is not null)
        {
            context.ReportDiagnostic(Diagnostic.Create(_nestedProjectorNotSupported, location, type.Name));
            return;
        }

        if (!IsPartial(type))
        {
            context.ReportDiagnostic(Diagnostic.Create(_typeMustBePartial, location, type.Name));
            return;
        }

        if (candidate.Attributes.Length != 1)
        {
            context.ReportDiagnostic(Diagnostic.Create(_multipleProjectorAttributes, location, type.Name));
            return;
        }

        var typeArguments = candidate.Attributes[0].AttributeClass!.TypeArguments;
        var keyType = typeArguments[0];
        var stateType = typeArguments[1];
        var handlers = type.GetMembers()
            .OfType<IMethodSymbol>()
            .Where(static method => method is { Name: "Apply", MethodKind: MethodKind.Ordinary, IsGenericMethod: false })
            .Where(static method => method.Parameters.All(static parameter => parameter.RefKind == RefKind.None))
            .Where(static method => !method.ReturnsVoid && !method.ReturnsByRef && !method.ReturnsByRefReadonly)
            .Where(static method =>
            {
                var parameters = GetApplyParameters(method);
                return parameters.Length is 2 or 3 && IsApplyResultsOf(method.ReturnType, parameters[parameters.Length - 2].Type);
            })
            .ToImmutableArray();

        if (handlers.Any(method =>
        {
            var parameters = GetApplyParameters(method);
            return parameters.Length == 3 && !SymbolEqualityComparer.Default.Equals(parameters[0].Type, keyType);
        }))
        {
            context.ReportDiagnostic(Diagnostic.Create(_invalidHandlerKey, location, type.Name));
            return;
        }

        if (handlers.IsDefaultOrEmpty)
        {
            context.ReportDiagnostic(Diagnostic.Create(_noValidHandlers, location, type.Name));
            return;
        }

        if (handlers.Any(method => !SymbolEqualityComparer.Default.Equals(GetApplyParameters(method)[GetApplyParameters(method).Length - 2].Type, stateType)))
        {
            context.ReportDiagnostic(Diagnostic.Create(_inconsistentStateType, location, type.Name, stateType.ToDisplayString()));
            return;
        }

        var duplicateEventType = handlers
            .GroupBy(method => GetApplyParameters(method)[GetApplyParameters(method).Length - 1].Type.MetadataName, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .FirstOrDefault();

        if (duplicateEventType is not null)
        {
            context.ReportDiagnostic(Diagnostic.Create(_duplicateEventHandler, location, type.Name, duplicateEventType));
            return;
        }

        var source = GenerateSource(type, keyType, stateType, handlers);
        context.AddSource(GetHintName(type), SourceText.From(source, Encoding.UTF8));
    }

    private static string GenerateSource(INamedTypeSymbol type, ITypeSymbol keyType, ITypeSymbol stateType, ImmutableArray<IMethodSymbol> handlers)
    {
        var namespaceDeclaration = type.ContainingNamespace.IsGlobalNamespace
            ? string.Empty
            : $"namespace {type.ContainingNamespace.ToDisplayString()};\n\n";
        string RenderApply()
        {
            var caseLines = handlers
                .OrderBy(static method =>
                {
                    var parameters = GetApplyParameters(method);
                    return parameters[parameters.Length - 1].Type.MetadataName;
                }, StringComparer.Ordinal)
                .Select(method =>
                {
                    var applyParameters = GetApplyParameters(method);
                    var eventType = applyParameters[applyParameters.Length - 1].Type;
                    var requiresKey = applyParameters.Length == 3;
                    var currentParameterIndex = applyParameters.Length - 2;
                    var handlerParameterIndex = 0;
                    var arguments = method.Parameters.Select(parameter =>
                    {
                        if (IsKafkaContext(parameter.Type))
                        {
                            return "context";
                        }

                        var parameterIndex = handlerParameterIndex++;
                        if (requiresKey && parameterIndex == 0)
                        {
                            return "key";
                        }

                        if (parameterIndex == currentParameterIndex)
                        {
                            return BuildCurrentArgument(parameter);
                        }

                        return $"await context.Deserialize<{eventType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>(cancellationToken).ConfigureAwait(false)";
                    });
                    var expression = $"Apply({string.Join(", ", arguments)})";
                    return RenderTemplate(_caseTemplate, new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["EventName"] = SymbolDisplay.FormatLiteral(eventType.MetadataName, quote: true),
                        ["Expression"] = expression
                    });
                });
            return RenderTemplate(_applyTemplate, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["KeyParameter"] = $"{keyType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)} key, ",
                ["StateType"] = stateType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                ["NullableState"] = stateType.IsValueType ? string.Empty : "?",
                ["DisplayName"] = type.Name,
                ["Cases"] = string.Join("\n", caseLines)
            });
        }

        return RenderTemplate(_projectorTemplate, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Namespace"] = namespaceDeclaration,
            ["Accessibility"] = GetAccessibility(type.DeclaredAccessibility),
            ["ClassName"] = EscapeIdentifier(type.Name),
            ["DisplayName"] = type.Name,
            ["KeyType"] = keyType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            ["MappingMethod"] =
                $"\tstatic global::MinimalKafka.TopicBuilder global::MinimalKafka.Stream.Aggregate.IAggregateProjectorMapping.MapProjector(global::Microsoft.AspNetCore.Builder.IApplicationBuilder builder, global::System.Action<global::MinimalKafka.Stream.Aggregate.AggregateProcessorOptions>? config) =>\n\t\tglobal::MinimalKafka.Stream.Aggregate.AggregateExtensions.MapProjector<{keyType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}, {stateType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}, {type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>(builder, config);\n\n",
            ["ProcessMethod"] =
                $"\tpublic global::System.Threading.Tasks.Task ProcessAsync(global::MinimalKafka.KafkaContext context, {keyType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)} key, global::MinimalKafka.Stream.Aggregate.AggregateProcessorOptions options, global::System.Threading.CancellationToken cancellationToken) =>\n\t\tglobal::Microsoft.Extensions.DependencyInjection.ActivatorUtilities.CreateInstance<global::MinimalKafka.Stream.Aggregate.AggregateProcessor<{keyType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}, {stateType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>>(context.RequestServices, options, this).ProcessAsync(context, key, cancellationToken);\n\n",
            ["StateType"] = stateType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            ["ApplyMethods"] = RenderApply()
        });
    }

    private static string LoadTemplate(string name)
    {
        var resourceName = $"MinimalKafka.Generators.Templates.{name}";
        using var stream = typeof(KafkaProjectorGenerator).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Generator template resource '{resourceName}' was not found.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string RenderTemplate(string template, IReadOnlyDictionary<string, string> values)
    {
        return Regex.Replace(template, @"\{\{([A-Za-z]+)\}\}", match =>
            values.TryGetValue(match.Groups[1].Value, out var value)
                ? value
                : throw new InvalidOperationException($"Unknown generator template placeholder '{match.Value}'."),
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }

    private static ImmutableArray<IParameterSymbol> GetApplyParameters(IMethodSymbol method)
    {
        if (method.Parameters.Count(static parameter => IsKafkaContext(parameter.Type)) > 1)
        {
            return [];
        }

        var parameters = method.Parameters
            .Where(static parameter => !IsKafkaContext(parameter.Type))
            .ToImmutableArray();
        return parameters.Length is 2 or 3 ? parameters : [];
    }

    private static bool IsKafkaContext(ITypeSymbol type)
    {
        return type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::MinimalKafka.KafkaContext";
    }

    private static bool IsApplyResultsOf(ITypeSymbol returnType, ITypeSymbol stateType)
    {
        return returnType is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } named &&
            named.ConstructedFrom.ToDisplayString() == "MinimalKafka.Stream.Aggregate.ApplyResults<TState>" &&
            SymbolEqualityComparer.Default.Equals(named.TypeArguments[0], stateType);
    }

    private static string BuildCurrentArgument(IParameterSymbol parameter)
    {
        if (parameter.Type.IsValueType)
        {
            return "current";
        }

        return parameter.NullableAnnotation == NullableAnnotation.Annotated ? "current" : "current!";
    }

    private static string EscapeIdentifier(string identifier)
    {
        return SyntaxFacts.GetKeywordKind(identifier) != SyntaxKind.None ||
            SyntaxFacts.GetContextualKeywordKind(identifier) != SyntaxKind.None
            ? $"@{identifier}"
            : identifier;
    }

    private static bool IsPartial(INamedTypeSymbol type)
    {
        return type.DeclaringSyntaxReferences
            .Select(reference => reference.GetSyntax())
            .OfType<ClassDeclarationSyntax>()
            .Any(static syntax => syntax.Modifiers.Any(static modifier => modifier.IsKind(SyntaxKind.PartialKeyword)));
    }

    private static string GetAccessibility(Accessibility accessibility)
    {
        return accessibility switch
        {
            Accessibility.Public => "public",
            Accessibility.Internal => "internal",
            Accessibility.Private => "private",
            Accessibility.Protected => "protected",
            Accessibility.ProtectedOrInternal => "protected internal",
            Accessibility.ProtectedAndInternal => "private protected",
            _ => "internal"
        };
    }

    private static string GetHintName(INamedTypeSymbol type)
    {
        return type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            .Replace("global::", string.Empty)
            .Replace("@", string.Empty)
            .Replace('<', '_')
            .Replace('>', '_')
            + ".KafkaProjector.g.cs";
    }
}
