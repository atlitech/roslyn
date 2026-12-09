// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Microsoft.CodeAnalysis.CSharp
{
    /// <summary>
    /// Atli fork, verification only: a hash of everything a syntax tree binds to. Each expression gives
    /// its symbol, type, converted type and conversion; each symbol it reaches gives its own shape
    /// (signature, modifiers, attributes, base type and interfaces). An analyzer that looks at one tree
    /// through its semantic model cannot answer differently while this hash is the same.
    /// </summary>
    internal static class AtliCSharpSemanticFingerprint
    {
        private static readonly SymbolDisplayFormat s_format = new SymbolDisplayFormat(
            globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
            typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
            genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters | SymbolDisplayGenericsOptions.IncludeTypeConstraints | SymbolDisplayGenericsOptions.IncludeVariance,
            memberOptions: SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeModifiers | SymbolDisplayMemberOptions.IncludeAccessibility | SymbolDisplayMemberOptions.IncludeExplicitInterface | SymbolDisplayMemberOptions.IncludeRef | SymbolDisplayMemberOptions.IncludeConstantValue,
            delegateStyle: SymbolDisplayDelegateStyle.NameAndSignature,
            extensionMethodStyle: SymbolDisplayExtensionMethodStyle.StaticMethod,
            parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeParamsRefOut | SymbolDisplayParameterOptions.IncludeDefaultValue | SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeOptionalBrackets,
            propertyStyle: SymbolDisplayPropertyStyle.ShowReadWriteDescriptor,
            localOptions: SymbolDisplayLocalOptions.IncludeType | SymbolDisplayLocalOptions.IncludeConstantValue | SymbolDisplayLocalOptions.IncludeRef,
            kindOptions: SymbolDisplayKindOptions.IncludeMemberKeyword | SymbolDisplayKindOptions.IncludeTypeKeyword,
            miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

        /// <summary>
        /// A definition's shape, kept for as long as the definition lives: the compiler server runs many
        /// compilations in one process, and a shape kept for good would keep each of them alive.
        /// </summary>
        private static readonly ConditionalWeakTable<ISymbol, string> s_shapes = new ConditionalWeakTable<ISymbol, string>();

        internal static string Compute(Compilation compilation, SyntaxTree tree, string? dumpPath)
        {
            var model = compilation.GetSemanticModel(tree);
            var text = new StringBuilder();
            foreach (var node in tree.GetRoot().DescendantNodes())
            {
                try
                {
                    switch (node)
                    {
                        case ExpressionSyntax expression:
                            {
                                var symbol = model.GetSymbolInfo(expression).Symbol;
                                var type = model.GetTypeInfo(expression);
                                var conversion = model.GetConversion(expression);
                                if (symbol is null && type.Type is null && type.ConvertedType is null)
                                {
                                    break;
                                }

                                text.Append(node.SpanStart).Append(' ').Append(node.RawKind).Append(' ');
                                text.Append(Shape(symbol)).Append(" : ").Append(Shape(type.Type)).Append(type.Nullability.FlowState).Append(" -> ").Append(Shape(type.ConvertedType));
                                text.Append(' ').Append(conversion.Kind).Append(' ').Append(Shape(conversion.MethodSymbol)).Append('\n');
                                if (expression is AwaitExpressionSyntax awaited)
                                {
                                    var info = model.GetAwaitExpressionInfo(awaited);
                                    text.Append("  await ").Append(Shape(info.GetAwaiterMethod)).Append(' ').Append(Shape(info.GetResultMethod)).Append('\n');
                                }

                                break;
                            }

                        case CommonForEachStatementSyntax loop:
                            {
                                var info = model.GetForEachStatementInfo(loop);
                                text.Append(node.SpanStart).Append(" foreach ").Append(Shape(info.GetEnumeratorMethod)).Append(' ').Append(Shape(info.MoveNextMethod)).Append(' ').Append(Shape(info.CurrentProperty)).Append(' ').Append(Shape(info.DisposeMethod)).Append(' ').Append(Shape(info.ElementType)).Append('\n');
                                break;
                            }

                        case AttributeSyntax or ConstructorInitializerSyntax or PrimaryConstructorBaseTypeSyntax:
                            text.Append(node.SpanStart).Append(" call ").Append(Shape(model.GetSymbolInfo(node).Symbol)).Append('\n');
                            break;

                        case MemberDeclarationSyntax or VariableDeclaratorSyntax or ParameterSyntax or LocalFunctionStatementSyntax or SingleVariableDesignationSyntax or AccessorDeclarationSyntax or TypeParameterSyntax:
                            if (model.GetDeclaredSymbol(node) is { } declared)
                            {
                                text.Append(node.SpanStart).Append(" declares ").Append(Shape(declared)).Append('\n');
                            }

                            break;
                    }
                }
                catch (ArgumentException)
                {
                }
                catch (InvalidOperationException)
                {
                }
            }

            var result = text.ToString();
            if (dumpPath != null)
            {
                System.IO.File.WriteAllText(dumpPath, result);
            }

            return AtliAnalysisReuse.Hash64(result).ToString("x16");
        }

        /// <summary>
        /// The identity of a definition that outlives the compilation, its shape, and for a type the simple
        /// names it can be reached under: its own, its base types' and its interfaces'. Members of an
        /// anonymous type and other definitions without a lasting identity give null.
        /// </summary>
        internal static (string Id, string Shape, string Types)? Describe(ISymbol definition)
        {
            if (definition.ContainingAssembly is null || definition is IMethodSymbol { MethodKind: MethodKind.LocalFunction or MethodKind.AnonymousFunction } ||
                definition is INamedTypeSymbol { IsAnonymousType: true } || definition.ContainingType is { IsAnonymousType: true } || definition.ContainingType is { IsTupleType: true })
            {
                return null;
            }

            var id = definition.GetDocumentationCommentId();
            if (string.IsNullOrEmpty(id))
            {
                return null;
            }

            var types = "";
            if (definition is INamedTypeSymbol type)
            {
                var names = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal) { Label(type) };
                for (var b = type.BaseType; b is not null; b = b.BaseType)
                {
                    names.Add(Label(b));
                }

                foreach (var i in type.AllInterfaces)
                {
                    names.Add(Label(i));
                }

                types = string.Join(",", names);
            }

            return (id + "|" + definition.ContainingAssembly.Name, Shape(definition), types);
        }

        /// <summary>The name a type is known by here: its own, after its containing type's when it is nested.</summary>
        private static string Label(INamedTypeSymbol type)
            => type.ContainingType is null ? type.Name : type.ContainingType.Name + "." + type.Name;

        /// <summary>The shape of the definition an id names in this compilation, or null when it is gone.</summary>
        internal static string? Resolve(Compilation compilation, string id)
        {
            var bar = id.LastIndexOf('|');
            var assembly = id.Substring(bar + 1);
            foreach (var symbol in DocumentationCommentId.GetSymbolsForDeclarationId(id.Substring(0, bar), compilation))
            {
                if (symbol.ContainingAssembly?.Name == assembly)
                {
                    return Shape(symbol.OriginalDefinition);
                }
            }

            return null;
        }

        /// <summary>Every name a referenced assembly declares, each with the shape of the declaration.</summary>
        internal static void AddReferenceNames(IAssemblySymbol assembly, System.Collections.Generic.List<(string Name, string Text)> names)
        {
            var pending = new System.Collections.Generic.Stack<INamespaceOrTypeSymbol>();
            pending.Push(assembly.GlobalNamespace);
            while (pending.Count > 0)
            {
                var container = pending.Pop();
                foreach (var member in container.GetMembers())
                {
                    switch (member)
                    {
                        case INamespaceSymbol ns:
                            pending.Push(ns);
                            break;
                        case INamedTypeSymbol type:
                            // A nested type is found through its containing type. A closed base and the types derived from
                            // it share an assembly, and the base's shape carries the list, so no entry is kept under base names.
                            names.Add((type.ContainingType is null ? type.Name : Label(type.ContainingType) + "::" + type.Name, "T|" + type.ToDisplayString(s_format) + "|" + Shape(type)));
                            pending.Push(type);
                            break;
                        case IMethodSymbol method:
                            // A constructor, an operator or a conversion is found through its type, whose shape lists them.
                            if (method.MethodKind is MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation or MethodKind.Destructor)
                            {
                                var text = "M|" + Shape(method);
                                var simple = method.Name.Substring(method.Name.LastIndexOf('.') + 1);
                                names.Add((Label(method.ContainingType) + "::" + simple, text));
                                if (method.IsExtensionMethod)
                                {
                                    names.Add((simple, text));
                                }
                            }

                            break;
                        case IPropertySymbol property:
                            names.Add((Label(property.ContainingType) + "::" + (property.IsIndexer ? "Item" : property.Name.Substring(property.Name.LastIndexOf('.') + 1)), "M|" + Shape(property)));
                            break;
                        case IFieldSymbol or IEventSymbol:
                            names.Add((Label(member.ContainingType) + "::" + member.Name, "M|" + Shape(member)));
                            break;
                    }
                }
            }
        }

        /// <summary>What an analyzer can learn about a symbol without reading its body.</summary>
        private static string Shape(ISymbol? symbol)
        {
            if (symbol is null)
            {
                return "-";
            }

            if (symbol.Kind is SymbolKind.Local or SymbolKind.Parameter or SymbolKind.RangeVariable or SymbolKind.Label or SymbolKind.TypeParameter or SymbolKind.Discard)
            {
                return symbol.ToDisplayString(s_format);
            }

            // The use keeps its own spelling (type arguments, nullable annotation); the definition's shape is shared.
            return symbol.ToDisplayString(s_format) + s_shapes.GetValue(symbol.OriginalDefinition, static definition =>
            {
                var text = new StringBuilder();
                text.Append(" {").Append(definition.Kind).Append(' ').Append(definition.DeclaredAccessibility);
                if (definition.IsStatic) text.Append(" static");
                if (definition.IsAbstract) text.Append(" abstract");
                if (definition.IsVirtual) text.Append(" virtual");
                if (definition.IsOverride) text.Append(" override");
                if (definition.IsSealed) text.Append(" sealed");
                if (definition.IsExtern) text.Append(" extern");
                text.Append(" in ").Append(definition.ContainingAssembly?.Name);
                foreach (var attribute in definition.GetAttributes().Select(a => a.ToString()).OrderBy(a => a, StringComparer.Ordinal))
                {
                    text.Append(" [").Append(attribute).Append(']');
                }

                if (definition is INamedTypeSymbol type)
                {
                    text.Append(' ').Append(type.TypeKind).Append(" : ").Append(type.BaseType?.ToDisplayString(s_format));
                    foreach (var i in type.AllInterfaces.Select(i => i.ToDisplayString(s_format)).OrderBy(i => i, StringComparer.Ordinal))
                    {
                        text.Append(", ").Append(i);
                    }

                    // The members a using, foreach, await or collection initializer would find.
                    foreach (var name in new[] { "Dispose", "DisposeAsync", "GetEnumerator", "GetAwaiter", "Add", "Deconstruct" })
                    {
                        text.Append(' ').Append(name).Append('=').Append(type.GetMembers(name).Length);
                    }

                    // The members code reaches without naming them: constructors, operators and conversions.
                    foreach (var member in type.GetMembers().OfType<IMethodSymbol>()
                        .Where(m => m.MethodKind is MethodKind.Constructor or MethodKind.UserDefinedOperator or MethodKind.Conversion)
                        .Select(m => m.ToDisplayString(s_format)).OrderBy(m => m, StringComparer.Ordinal))
                    {
                        text.Append(" <").Append(member).Append('>');
                    }
                }
                else if (definition is IMethodSymbol method)
                {
                    // The return type is a dependency of its own, noted when the method is.
                    text.Append(method.IsAsync ? " async" : "").Append(' ').Append(method.MethodKind);
                }

                return text.Append('}').ToString();
            });
        }
    }
}
