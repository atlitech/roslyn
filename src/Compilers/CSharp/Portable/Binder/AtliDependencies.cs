// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.CodeAnalysis.CSharp.Symbols;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Microsoft.CodeAnalysis.CSharp
{
    /// <summary>
    /// Atli fork: notes each declaration a syntax tree binds to, as the binder reports its use. The first
    /// time a tree binds to a member it also notes the member's containing type and the types in its
    /// signature: an operator, a conversion or a constructor the tree never names is looked up on those.
    /// </summary>
    internal static class AtliDependencies
    {
        internal static void Record(SyntaxTree? tree, Symbol? symbol)
        {
            if (!AtliAnalysisReuse.Recording || tree is null || symbol is null)
            {
                return;
            }

            switch (symbol.Kind)
            {
                case SymbolKind.NamedType:
                    AtliAnalysisReuse.Record(tree, symbol.OriginalDefinition);
                    break;
                case SymbolKind.Field:
                case SymbolKind.Method:
                case SymbolKind.Event:
                case SymbolKind.Property:
                    var definition = symbol.OriginalDefinition;
                    if (!AtliAnalysisReuse.Record(tree, definition))
                    {
                        break;
                    }

                    RecordType(tree, definition.ContainingType);
                    switch (definition)
                    {
                        case MethodSymbol method:
                            RecordType(tree, method.ReturnType);
                            foreach (var parameter in method.Parameters)
                            {
                                RecordType(tree, parameter.Type);
                            }

                            break;
                        case PropertySymbol property:
                            RecordType(tree, property.Type);
                            foreach (var parameter in property.Parameters)
                            {
                                RecordType(tree, parameter.Type);
                            }

                            break;
                        case FieldSymbol field:
                            RecordType(tree, field.Type);
                            break;
                        case EventSymbol @event:
                            RecordType(tree, @event.Type);
                            break;
                    }

                    break;
            }
        }

        private static void RecordType(SyntaxTree tree, TypeSymbol? type)
        {
            switch (type)
            {
                case NamedTypeSymbol named:
                    AtliAnalysisReuse.Record(tree, named.OriginalDefinition);
                    foreach (var argument in named.TypeArgumentsWithAnnotationsNoUseSiteDiagnostics)
                    {
                        RecordType(tree, argument.Type);
                    }

                    break;
                case ArrayTypeSymbol array:
                    RecordType(tree, array.ElementType);
                    break;
                case PointerTypeSymbol pointer:
                    RecordType(tree, pointer.PointedAtType);
                    break;
            }
        }
    }
}
