// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Microsoft.CodeAnalysis.CSharp
{
    /// <summary>
    /// Atli fork: what a C# syntax tree declares and mentions, read from syntax alone.
    /// </summary>
    internal static class AtliCSharpTreeFacts
    {
        internal static AtliTreeFacts Compute(SyntaxTree tree)
        {
            var facts = new AtliTreeFacts();
            var root = (CompilationUnitSyntax)tree.GetRoot();

            foreach (var token in root.DescendantTokens())
            {
                if (token.IsKind(SyntaxKind.IdentifierToken))
                {
                    facts.Identifiers.Add(token.ValueText);
                }
            }

            // Names the language looks up without the code writing them. Constructors, operators and conversions
            // are found through a type, and the definitions the tree bound to cover those.
            foreach (var node in root.DescendantNodes())
            {
                switch (node)
                {
                    case AttributeSyntax attribute:
                        facts.Identifiers.Add(attribute.Name.GetLastToken().ValueText + "Attribute");
                        break;
                    case CommonForEachStatementSyntax:
                        AddAll(facts, "GetEnumerator", "MoveNext", "Current", "GetAsyncEnumerator", "MoveNextAsync", "Dispose", "DisposeAsync");
                        break;
                    case AwaitExpressionSyntax:
                        AddAll(facts, "GetAwaiter", "GetResult", "IsCompleted");
                        break;
                    case UsingStatementSyntax:
                    case LocalDeclarationStatementSyntax { UsingKeyword.RawKind: not 0 }:
                        AddAll(facts, "Dispose", "DisposeAsync");
                        break;
                    case InitializerExpressionSyntax:
                    case CollectionExpressionSyntax:
                        AddAll(facts, "Add", "Item");
                        break;
                    case ElementAccessExpressionSyntax:
                    case ElementBindingExpressionSyntax:
                    case ImplicitElementAccessSyntax:
                        facts.Identifiers.Add("Item");
                        break;
                    case ParenthesizedVariableDesignationSyntax:
                    case PositionalPatternClauseSyntax:
                    case TupleExpressionSyntax:
                        facts.Identifiers.Add("Deconstruct");
                        break;
                }
            }

            var globals = new StringBuilder();
            foreach (var u in root.Usings)
            {
                if (u.GlobalKeyword.RawKind != 0)
                {
                    globals.Append(Text(u, null)).Append('\n');
                }
            }

            foreach (var list in root.AttributeLists)
            {
                globals.Append(Text(list, null)).Append('\n');
            }

            facts.Globals = globals.ToString();
            Walk(root.Members, "", null, "", facts);
            return facts;
        }

        private static void AddAll(AtliTreeFacts facts, params string[] names)
        {
            foreach (var name in names)
            {
                facts.Identifiers.Add(name);
            }
        }

        private static void Walk(SyntaxList<MemberDeclarationSyntax> members, string ns, string? typeKey, string extension, AtliTreeFacts facts)
        {
            foreach (var member in members)
            {
                switch (member)
                {
                    case BaseNamespaceDeclarationSyntax nsd:
                        Walk(nsd.Members, ns + nsd.Name + ".", null, "", facts);
                        break;

                    case EnumDeclarationSyntax e:
                        {
                            var key = (typeKey is null ? ns : typeKey + "/") + e.Identifier.ValueText + "`0";
                            facts.Types.Add(key);
                            facts.Declarations.Add((typeKey is null ? e.Identifier.ValueText : Scoped(typeKey, e.Identifier.ValueText), "T|" + key + "|" + Header(e, e.OpenBraceToken)));
                            // An enum member's value can come from its position.
                            for (var i = 0; i < e.Members.Count; i++)
                            {
                                facts.Declarations.Add((Scoped(key, e.Members[i].Identifier.ValueText), "E|" + key + "|" + i + "|" + Text(e.Members[i], null)));
                            }

                            break;
                        }

                    case DelegateDeclarationSyntax d:
                        {
                            var key = (typeKey is null ? ns : typeKey + "/") + d.Identifier.ValueText + "`" + (d.TypeParameterList?.Parameters.Count ?? 0);
                            facts.Types.Add(key);
                            facts.Declarations.Add((typeKey is null ? d.Identifier.ValueText : Scoped(typeKey, d.Identifier.ValueText), "T|" + key + "|" + Text(d, null)));
                            break;
                        }

                    case ExtensionBlockDeclarationSyntax x:
                        // The members of an extension block compile into the enclosing static class.
                        Walk(x.Members, ns, typeKey, Header(x, x.OpenBraceToken), facts);
                        break;

                    case TypeDeclarationSyntax t:
                        {
                            var name = t.Identifier.ValueText;
                            var key = (typeKey is null ? ns : typeKey + "/") + name + "`" + (t.TypeParameterList?.Parameters.Count ?? 0);
                            var header = Header(t, t.OpenBraceToken);
                            var mark = facts.Declarations.Count;
                            facts.Types.Add(key);
                            facts.Declarations.Add((typeKey is null ? name : Scoped(typeKey, name), "T|" + key + "|" + header));
                            if (t.Modifiers.Any(static m => m.Text == "closed"))
                            {
                                facts.ClosedTypes.Add(name);
                            }

                            // A closed type lists the types derived from it, so a type that appears, goes or changes its
                            // base list changes its closed bases. The reuse module keeps these entries for closed bases only.
                            if (t.BaseList is not null)
                            {
                                foreach (var token in t.BaseList.DescendantTokens())
                                {
                                    if (token.IsKind(SyntaxKind.IdentifierToken))
                                    {
                                        facts.Declarations.Add((token.ValueText, "B|" + key));
                                    }
                                }
                            }

                            Walk(t.Members, ns, key, "", facts);

                            // No other file can see a file-local type or anything in it.
                            if (t.Modifiers.Any(SyntaxKind.FileKeyword))
                            {
                                facts.Declarations.RemoveRange(mark, facts.Declarations.Count - mark);
                            }

                            break;
                        }

                    case BaseMethodDeclarationSyntax m when typeKey is not null:
                        {
                            var bodies = new List<TextSpan>(2);
                            if (m.Body is not null)
                            {
                                bodies.Add(m.Body.Span);
                            }

                            if (m.ExpressionBody is not null)
                            {
                                bodies.Add(m.ExpressionBody.Span);
                            }

                            var text = "M|" + typeKey + "|" + m.Kind() + "|" + extension + "|" + Text(m, bodies);
                            switch (m)
                            {
                                case MethodDeclarationSyntax method:
                                    facts.Declarations.Add((Scoped(typeKey, method.Identifier.ValueText), text));
                                    // An extension method is found by its name alone, on any receiver it accepts.
                                    if (extension.Length > 0 || (method.ParameterList.Parameters.Count > 0 && method.ParameterList.Parameters[0].Modifiers.Any(SyntaxKind.ThisKeyword)))
                                    {
                                        facts.Declarations.Add((method.Identifier.ValueText, text));
                                    }

                                    break;
                                case DestructorDeclarationSyntax:
                                    facts.Declarations.Add((Scoped(typeKey, "Finalize"), text));
                                    break;
                            }

                            // A constructor, an operator or a conversion is found through its type, whose shape lists them.
                            break;
                        }

                    case BasePropertyDeclarationSyntax p when typeKey is not null:
                        {
                            var bodies = new List<TextSpan>(2);
                            if (p.AccessorList is not null)
                            {
                                foreach (var accessor in p.AccessorList.Accessors)
                                {
                                    if (accessor.Body is not null)
                                    {
                                        bodies.Add(accessor.Body.Span);
                                    }

                                    if (accessor.ExpressionBody is not null)
                                    {
                                        bodies.Add(accessor.ExpressionBody.Span);
                                    }
                                }
                            }

                            if (p is PropertyDeclarationSyntax { ExpressionBody: { } propertyBody })
                            {
                                bodies.Add(propertyBody.Span);
                            }

                            if (p is IndexerDeclarationSyntax { ExpressionBody: { } indexerBody })
                            {
                                bodies.Add(indexerBody.Span);
                            }

                            var name = p switch
                            {
                                PropertyDeclarationSyntax property => property.Identifier.ValueText,
                                EventDeclarationSyntax @event => @event.Identifier.ValueText,
                                _ => "Item",
                            };
                            facts.Declarations.Add((Scoped(typeKey, name), "M|" + typeKey + "|" + p.Kind() + "|" + extension + "|" + Text(p, bodies)));
                            if (extension.Length > 0)
                            {
                                facts.Declarations.Add((name, "M|" + typeKey + "|" + p.Kind() + "|" + extension + "|" + Text(p, bodies)));
                            }
                            break;
                        }

                    case BaseFieldDeclarationSyntax f when typeKey is not null:
                        {
                            var text = "F|" + typeKey + "|" + Text(f, null);
                            foreach (var variable in f.Declaration.Variables)
                            {
                                facts.Declarations.Add((Scoped(typeKey, variable.Identifier.ValueText), text));
                            }

                            break;
                        }
                }
            }
        }

        /// <summary>The name a member is found by: its type's simple name, then its own.</summary>
        private static string Scoped(string typeKey, string name)
            => AtliAnalysisReuse.TypeLabel(typeKey) + "::" + name;

        /// <summary>A declaration up to its opening brace: attributes, modifiers, name, parameters and bases.</summary>
        private static string Header(SyntaxNode node, SyntaxToken openBrace)
        {
            var text = new StringBuilder();
            foreach (var token in node.DescendantTokens())
            {
                if (openBrace.RawKind != 0 && token.SpanStart >= openBrace.SpanStart)
                {
                    break;
                }

                text.Append(token.Text).Append(' ');
            }

            return text.ToString();
        }

        /// <summary>The tokens of a declaration, without the spans that hold its bodies.</summary>
        private static string Text(SyntaxNode node, List<TextSpan>? without)
        {
            var text = new StringBuilder();
            foreach (var token in node.DescendantTokens())
            {
                if (without is not null && without.Any(static (span, token) => span.Contains(token.Span), token))
                {
                    continue;
                }

                text.Append(token.Text).Append(' ');
            }

            return text.ToString();
        }
    }
}
