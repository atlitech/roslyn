// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace Microsoft.CodeAnalysis.Diagnostics
{
    /// <summary>
    /// What one syntax tree declares and mentions, as its language reads it.
    /// </summary>
    internal sealed class AtliTreeFacts
    {
        /// <summary>Every name the tree mentions, plus the names its syntax looks up without writing them.</summary>
        public readonly HashSet<string> Identifiers = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>Every declaration: the name other code finds it by, and its text without bodies.</summary>
        public readonly List<(string Name, string Text)> Declarations = new List<(string, string)>();

        /// <summary>The types the tree declares a part of.</summary>
        public readonly List<string> Types = new List<string>();

        /// <summary>The simple names of the closed types the tree declares: each lists the types derived from it.</summary>
        public readonly List<string> ClosedTypes = new List<string>();

        /// <summary>Text that applies to the whole compilation: global usings and assembly attributes.</summary>
        public string Globals = "";
    }

    /// <summary>
    /// What the language tells analysis reuse about one compilation.
    /// </summary>
    internal sealed class AtliReuseHost
    {
        public Func<SyntaxTree, AtliTreeFacts?> Facts = static _ => null;

        /// <summary>Verification only: a hash of everything a tree binds to.</summary>
        public Func<SyntaxTree, string> Semantics = static _ => "";

        /// <summary>A recorded definition's lasting identity, its shape, and for a type the simple names it can be reached under.</summary>
        public Func<object, (string Id, string Shape, string Types)?> Describe = static _ => null;

        /// <summary>The assembly being compiled.</summary>
        public string AssemblyName = "";

        /// <summary>The shape of the definition an identity names now, or null when it is gone.</summary>
        public Func<string, string?> Resolve = static _ => null;

        /// <summary>Every name a referenced assembly declares, each with the shape of the declaration.</summary>
        public Action<MetadataReference, List<(string Name, string Text)>> ReferenceNames = static (_, _) => { };

        /// <summary>The references built from this repository's own projects: assembly name, version id, reference.</summary>
        public ImmutableArray<(string Name, string Mvid, MetadataReference Reference)> ProjectReferences = ImmutableArray<(string, string, MetadataReference)>.Empty;
    }

    /// <summary>
    /// Atli fork. Skips analyzers on the syntax trees whose analysis cannot have changed since an
    /// earlier compile of the same project that reported nothing in them.
    ///
    /// A tree is reused when all of these hold:
    /// its text is the same; the earlier compile reported no diagnostic in it; the options, the
    /// analyzers and the references that are not this repository's projects are the same; no name it
    /// mentions gained, lost or changed a declaration, in this compilation or in a project reference
    /// that changed; and every definition it bound to last time still has the same shape.
    ///
    /// The binder records the definitions each tree binds to as it compiles, so that part of the
    /// state costs no extra binding. The state file holds the earlier compile's tree checksums, one
    /// hash per declared name, and each recorded definition's shape. The names a project reference
    /// declares are kept once per version of the reference, beside the state files.
    /// </summary>
    internal sealed class AtliAnalysisReuse
    {
        /// <summary>The compiler process runs one compilation.</summary>
        internal static AtliAnalysisReuse? Current;

        /// <summary>True while the binder should note what each tree binds to.</summary>
        internal static volatile bool Recording;

        private static readonly ConcurrentDictionary<SyntaxTree, ConcurrentDictionary<object, byte>> s_dependencies = new ConcurrentDictionary<SyntaxTree, ConcurrentDictionary<object, byte>>();

        /// <summary>True the first time the tree is seen to bind to the definition.</summary>
        internal static bool Record(SyntaxTree tree, object definition)
            => s_dependencies.GetOrAdd(tree, static _ => new ConcurrentDictionary<object, byte>()).TryAdd(definition, 0);

        /// <summary>1: analyzers with no symbol-start or compilation-end action. 2: also symbol-start. 3: every analyzer.</summary>
        internal readonly int Tier;

        private readonly string _path;
        private readonly string _header;
        private readonly string _globals;
        private readonly ImmutableArray<SyntaxTree> _trees;
        private readonly string[] _checksums;
        private readonly Dictionary<string, ulong> _names;
        private readonly HashSet<SyntaxTree> _reusable;

        /// <summary>
        /// Verify mode skips nothing. It compares what full analysis reports in each tree reuse would have
        /// kept with what the earlier compile reported there, and logs every difference.
        /// </summary>
        private readonly bool _verify;
        private readonly Dictionary<string, OldTree> _oldTrees;
        private readonly string? _logPath;

        private readonly struct OldTree
        {
            public readonly string Checksum;
            public readonly bool Clean;
            public readonly string Local;
            public readonly string Other;
            public readonly string Semantics;
            public readonly string Dependencies;
            public readonly string Types;

            public OldTree(string checksum, bool clean, string local, string other, string semantics, string dependencies, string types)
            {
                Types = types;
                Checksum = checksum;
                Clean = clean;
                Local = local;
                Other = other;
                Semantics = semantics;
                Dependencies = dependencies;
            }
        }

        private AtliAnalysisReuse(string path, int tier, string header, string globals, ImmutableArray<SyntaxTree> trees, string[] checksums, Dictionary<string, ulong> names, HashSet<SyntaxTree> reusable,
            bool verify, Dictionary<string, OldTree> oldTrees, string? logPath)
        {
            _verify = verify;
            _oldTrees = oldTrees;
            _logPath = logPath;
            _path = path;
            Tier = tier;
            _header = header;
            _globals = globals;
            _trees = trees;
            _checksums = checksums;
            _names = names;
            _reusable = reusable;
        }

        internal bool IsReusable(SyntaxTree tree) => !_verify && _reusable.Contains(tree);

        /// <summary>
        /// The name a type is known by here: its simple name, after its containing type's when it is nested.
        /// A type key is the namespace and type names with their arity, nested types after a slash.
        /// </summary>
        internal static string TypeLabel(string typeKey)
        {
            static string simple(string segment)
            {
                segment = segment.Substring(0, segment.LastIndexOf('`'));
                return segment.Substring(segment.LastIndexOf('.') + 1);
            }

            var slash = typeKey.LastIndexOf('/');
            if (slash < 0)
            {
                return simple(typeKey);
            }

            var outer = typeKey.Substring(0, slash);
            return simple(outer.Substring(outer.LastIndexOf('/') + 1)) + "." + simple(typeKey.Substring(slash + 1));
        }

        private static string ReferenceNamesPath(string statePath, string mvid)
            => Path.Combine(Path.GetDirectoryName(statePath)!, "references", mvid + ".names");

        internal static AtliAnalysisReuse? Create(string path, int tier, string header, ImmutableArray<SyntaxTree> trees, AtliReuseHost host, string? logPath, bool verify)
        {
            var watch = Stopwatch.StartNew();
            Recording = true;
            var facts = new AtliTreeFacts?[trees.Length];
            var checksums = new string[trees.Length];
            Parallel.For(0, trees.Length, i =>
            {
                facts[i] = host.Facts(trees[i]);
                checksums[i] = Hex(trees[i].GetText().GetChecksum().ToArray());
            });

            if (facts.Any(f => f is null))
            {
                return null;
            }

            var closed = new HashSet<string>(facts.SelectMany(f => f!.ClosedTypes), StringComparer.Ordinal);
            var names = new Dictionary<string, ulong>(StringComparer.Ordinal);
            var counted = new HashSet<(string, ulong)>();
            var globalParts = new List<string>();
            foreach (var f in facts)
            {
                foreach (var (name, text) in f!.Declarations)
                {
                    // An entry under a base type's name matters only when that base is closed.
                    if (text.StartsWith("B|", StringComparison.Ordinal) && !closed.Contains(name))
                    {
                        continue;
                    }

                    // The same declaration text again is another part of a partial type: one more part with the
                    // same header changes nothing about the type.
                    var hash = Hash64(text);
                    if (!counted.Add((name, hash)))
                    {
                        continue;
                    }

                    names.TryGetValue(name, out var sum);
                    names[name] = unchecked(sum + hash);
                }

                if (f.Globals.Length > 0)
                {
                    globalParts.Add(f.Globals);
                }
            }

            globalParts.Sort(StringComparer.Ordinal);
            var globals = Hash64(string.Join("\n", globalParts)).ToString("x16");

            var reusable = new HashSet<SyntaxTree>();
            var changedNames = 0;
            var changedDefinitions = 0;
            var changedReferences = 0;
            var reason = "no earlier state";
            if (TryLoad(path, out var old))
            {
                reason = "";
                if (old.Header != header)
                {
                    reason = "options, analyzers or package references changed";
                }
                else if (old.Globals != globals)
                {
                    reason = "global usings or assembly attributes changed";
                }

                var changed = new HashSet<string>(StringComparer.Ordinal);
                if (reason.Length == 0)
                {
                    // A project reference that changed brings the names whose declarations changed in it; one that
                    // appeared or went brings every name it declares.
                    var empty = new Dictionary<string, ulong>(StringComparer.Ordinal);
                    var current = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var (name, mvid, reference) in host.ProjectReferences)
                    {
                        current.Add(name);
                        if (old.References.TryGetValue(name, out var oldMvid) && oldMvid == mvid)
                        {
                            continue;
                        }

                        changedReferences++;
                        var before = oldMvid is null ? empty : LoadNames(ReferenceNamesPath(path, oldMvid));
                        if (before is null)
                        {
                            reason = "a project reference changed and its earlier names are not recorded";
                            break;
                        }

                        AddDifferences(before, ReferenceNames(path, mvid, reference, host), changed);
                    }

                    foreach (var pair in old.References)
                    {
                        if (reason.Length == 0 && !current.Contains(pair.Key))
                        {
                            changedReferences++;
                            if (LoadNames(ReferenceNamesPath(path, pair.Value)) is { } before)
                            {
                                AddDifferences(before, empty, changed);
                            }
                            else
                            {
                                reason = "a project reference went and its names are not recorded";
                            }
                        }
                    }
                }

                if (reason.Length == 0)
                {
                    AddDifferences(old.Names, names, changed);
                    changedNames = changed.Count;

                    // A definition a tree bound to can change shape without any name the tree mentions changing:
                    // a type it reaches only through var gains an interface, say. When no declaration changed
                    // anywhere, no shape can have.
                    var changedIds = new HashSet<string>(StringComparer.Ordinal);
                    if (changedNames > 0 || changedReferences > 0)
                    {
                        var definitions = old.Definitions.ToArray();
                        var gone = new bool[definitions.Length];
                        Parallel.For(0, definitions.Length, i => gone[i] = !(host.Resolve(definitions[i].Value.Id) is { } shape && Hash64(shape).ToString("x16") == definitions[i].Value.Shape));
                        for (var i = 0; i < definitions.Length; i++)
                        {
                            if (gone[i])
                            {
                                changedIds.Add(definitions[i].Key);
                            }
                        }

                        changedDefinitions = changedIds.Count;
                    }

                    // A changed type, delegate or extension method counts for every tree that mentions its name. A
                    // changed member counts only for a tree that also involves the member's type: one it names,
                    // declares, or bound to last time, directly or as a base type or interface.
                    var changedPlain = new HashSet<string>(StringComparer.Ordinal);
                    var changedMembers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                    foreach (var key in changed)
                    {
                        var at = key.IndexOf("::", StringComparison.Ordinal);
                        if (at < 0)
                        {
                            changedPlain.Add(key);
                            continue;
                        }

                        var member = key.Substring(at + 2);
                        if (!changedMembers.TryGetValue(member, out var owners))
                        {
                            changedMembers[member] = owners = new List<string>();
                        }

                        owners.Add(key.Substring(0, at));
                    }

                    string? nameHit(int i, OldTree before)
                    {
                        var identifiers = facts[i]!.Identifiers;
                        foreach (var name in identifiers)
                        {
                            if (changedPlain.Contains(name))
                            {
                                return name;
                            }
                        }

                        if (changedMembers.Count == 0)
                        {
                            return null;
                        }

                        HashSet<string>? involved = null;
                        foreach (var name in identifiers)
                        {
                            if (!changedMembers.TryGetValue(name, out var owners))
                            {
                                continue;
                            }

                            if (involved is null)
                            {
                                involved = new HashSet<string>(before.Types.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
                                foreach (var type in facts[i]!.Types)
                                {
                                    involved.Add(TypeLabel(type));
                                }
                            }

                            foreach (var owner in owners)
                            {
                                // A file that names the type involves it, whatever the type is nested in.
                                if (involved.Contains(owner) || identifiers.Contains(owner.Substring(owner.LastIndexOf('.') + 1)))
                                {
                                    return owner + "::" + name;
                                }
                            }
                        }

                        return null;
                    }

                    var candidate = new bool[trees.Length];
                    var hits = new string?[trees.Length];
                    for (var i = 0; i < trees.Length; i++)
                    {
                        if (!old.Trees.TryGetValue(trees[i].FilePath, out var before) || before.Checksum != checksums[i])
                        {
                            continue;
                        }

                        hits[i] = nameHit(i, before);
                        candidate[i] = (before.Clean || verify) && hits[i] is null
                            && (changedIds.Count == 0 || !before.Dependencies.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Any(changedIds.Contains));
                    }

                    if (tier >= 2)
                    {
                        // An analyzer that follows a whole type must see all of its parts or none of them.
                        var parts = new Dictionary<string, List<int>>(StringComparer.Ordinal);
                        for (var i = 0; i < trees.Length; i++)
                        {
                            foreach (var type in facts[i]!.Types)
                            {
                                if (!parts.TryGetValue(type, out var list))
                                {
                                    parts[type] = list = new List<int>();
                                }

                                list.Add(i);
                            }
                        }

                        for (var again = true; again;)
                        {
                            again = false;
                            foreach (var list in parts.Values)
                            {
                                if (list.Count > 1 && list.Any(i => !candidate[i]) && list.Any(i => candidate[i]))
                                {
                                    foreach (var i in list)
                                    {
                                        candidate[i] = false;
                                    }

                                    again = true;
                                }
                            }
                        }
                    }

                    for (var i = 0; i < trees.Length; i++)
                    {
                        if (candidate[i])
                        {
                            reusable.Add(trees[i]);
                        }
                    }

                    if (logPath != null && Environment.GetEnvironmentVariable("ATLI_ANALYSIS_REUSE_DEBUG") == "1")
                    {
                        var byName = new Dictionary<string, int>(StringComparer.Ordinal);
                        var byDefinition = new Dictionary<string, int>(StringComparer.Ordinal);
                        for (var i = 0; i < trees.Length; i++)
                        {
                            if (!old.Trees.TryGetValue(trees[i].FilePath, out var before) || before.Checksum != checksums[i])
                            {
                                continue;
                            }

                            if (hits[i] is { } hit)
                            {
                                byName[hit] = byName.TryGetValue(hit, out var n) ? n + 1 : 1;
                            }

                            foreach (var key in before.Dependencies.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                            {
                                if (changedIds.Contains(key))
                                {
                                    byDefinition[key] = byDefinition.TryGetValue(key, out var n) ? n + 1 : 1;
                                }
                            }
                        }

                        var debug = new StringBuilder();
                        debug.Append("DEBUG-NAMES\t").Append(Path.GetFileName(path)).Append('\t').Append(string.Join(" ", byName.OrderByDescending(p => p.Value).Take(25).Select(p => p.Key + "=" + p.Value))).Append('\n');
                        debug.Append("DEBUG-DEFINITIONS\t").Append(Path.GetFileName(path)).Append('\t').Append(string.Join(" ", byDefinition.OrderByDescending(p => p.Value).Take(25).Select(p => old.Definitions[p.Key].Id + "=" + p.Value))).Append('\n');
                        try
                        {
                            File.AppendAllText(logPath, debug.ToString());
                        }
                        catch (IOException)
                        {
                        }
                    }
                }
            }

            if (logPath != null)
            {
                try
                {
                    File.AppendAllText(logPath, $"{Path.GetFileName(path)}\ttier={tier}{(verify ? " verify" : "")}\ttrees={trees.Length}\treused={reusable.Count}\tchangedNames={changedNames}\tchangedDefinitions={changedDefinitions}\tchangedReferences={changedReferences}\tprepareMs={watch.ElapsedMilliseconds}\t{reason}\n");
                }
                catch (IOException)
                {
                }
            }

            return new AtliAnalysisReuse(path, tier, header, globals, trees, checksums, names, reusable, verify, old?.Trees ?? new Dictionary<string, OldTree>(StringComparer.Ordinal), logPath);
        }

        private static void AddDifferences(Dictionary<string, ulong> before, Dictionary<string, ulong> after, HashSet<string> changed)
        {
            foreach (var pair in after)
            {
                if (!before.TryGetValue(pair.Key, out var old) || old != pair.Value)
                {
                    changed.Add(pair.Key);
                }
            }

            foreach (var name in before.Keys)
            {
                if (!after.ContainsKey(name))
                {
                    changed.Add(name);
                }
            }
        }

        /// <summary>The names one version of a project reference declares, read from beside the state files or computed and kept there.</summary>
        private static Dictionary<string, ulong> ReferenceNames(string statePath, string mvid, MetadataReference reference, AtliReuseHost host)
        {
            var file = ReferenceNamesPath(statePath, mvid);
            if (LoadNames(file) is { } known)
            {
                return known;
            }

            var declared = new List<(string Name, string Text)>();
            host.ReferenceNames(reference, declared);
            var names = new Dictionary<string, ulong>(StringComparer.Ordinal);
            foreach (var (name, text) in declared)
            {
                names.TryGetValue(name, out var sum);
                names[name] = unchecked(sum + Hash64(text));
            }

            var content = new StringBuilder();
            foreach (var pair in names)
            {
                content.Append(pair.Value.ToString("x16")).Append('\t').Append(pair.Key).Append('\n');
            }

            WriteAtomically(file, content.ToString());
            return names;
        }

        private static Dictionary<string, ulong>? LoadNames(string file)
        {
            try
            {
                if (!File.Exists(file))
                {
                    return null;
                }

                var names = new Dictionary<string, ulong>(StringComparer.Ordinal);
                foreach (var line in File.ReadAllLines(file))
                {
                    var tab = line.IndexOf('\t');
                    if (tab == 16)
                    {
                        names[line.Substring(17)] = Convert.ToUInt64(line.Substring(0, 16), 16);
                    }
                }

                return names;
            }
            catch (IOException)
            {
                return null;
            }
        }

        private static void WriteAtomically(string file, string content)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temp, content);
                if (File.Exists(file))
                {
                    File.Delete(file);
                }

                File.Move(temp, file);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        /// <summary>
        /// Records the compile that just succeeded: a tree is clean when nothing was reported in it. Each
        /// tree also keeps what analyzers reported in it, split by whether reuse would skip the analyzer,
        /// and the definitions it bound to.
        /// </summary>
        internal void Save(IEnumerable<Diagnostic> diagnostics, ImmutableHashSet<string> reusableIds, ImmutableHashSet<string> analyzerIds, AtliReuseHost host)
        {
            var semantics = new string[_trees.Length];
            if (_verify)
            {
                Parallel.For(0, _trees.Length, i => semantics[i] = host.Semantics(_trees[i]));
            }

            // What each tree bound to, by a hash of the definition's identity.
            // Only this repository's own assemblies can change while the rest of the state holds, and only a
            // definition that can be found again by its identity can be compared next time.
            var projects = new HashSet<string>(host.ProjectReferences.Select(r => r.Name), StringComparer.Ordinal) { host.AssemblyName };
            var unfindable = 0;
            var described = new ConcurrentDictionary<object, (string Key, string Id, string Shape, string Types)?>();
            var dependencies = new string[_trees.Length];
            var involved = new string[_trees.Length];
            Parallel.For(0, _trees.Length, i =>
            {
                if (!s_dependencies.TryGetValue(_trees[i], out var bound))
                {
                    dependencies[i] = involved[i] = "";
                    return;
                }

                var keys = new List<string>(bound.Count);
                var types = new HashSet<string>(StringComparer.Ordinal);
                foreach (var definition in bound.Keys)
                {
                    var entry = described.GetOrAdd(definition, d =>
                    {
                        if (host.Describe(d) is not { } found)
                        {
                            return null;
                        }

                        if (!projects.Contains(found.Id.Substring(found.Id.LastIndexOf('|') + 1)))
                        {
                            // A package or framework definition: its names still say which types the tree involves.
                            return ("", found.Id, "", found.Types);
                        }

                        if (host.Resolve(found.Id) != found.Shape)
                        {
                            System.Threading.Interlocked.Increment(ref unfindable);
                            return ("", found.Id, "", found.Types);
                        }

                        return (Hash64(found.Id).ToString("x16"), found.Id, Hash64(found.Shape).ToString("x16"), found.Types);
                    });
                    if (entry is { } known)
                    {
                        if (known.Key.Length > 0)
                        {
                            keys.Add(known.Key);
                        }

                        if (known.Types.Length > 0)
                        {
                            types.UnionWith(known.Types.Split(','));
                        }
                    }
                }

                keys.Sort(StringComparer.Ordinal);
                dependencies[i] = string.Join(",", keys.Distinct());
                involved[i] = string.Join(",", types);
            });

            var dirty = new HashSet<SyntaxTree>();
            var local = new Dictionary<SyntaxTree, List<string>>();
            var other = new Dictionary<SyntaxTree, List<string>>();
            foreach (var diagnostic in diagnostics)
            {
                if (diagnostic.Location.SourceTree is { } tree)
                {
                    dirty.Add(tree);
                    if (analyzerIds.Contains(diagnostic.Id))
                    {
                        var map = reusableIds.Contains(diagnostic.Id) ? local : other;
                        if (!map.TryGetValue(tree, out var list))
                        {
                            map[tree] = list = new List<string>();
                        }

                        list.Add(diagnostic.Id + "@" + diagnostic.Location.SourceSpan.Start + "+" + diagnostic.Location.SourceSpan.Length);
                    }
                }
            }

            static string Keys(Dictionary<SyntaxTree, List<string>> map, SyntaxTree tree)
            {
                if (!map.TryGetValue(tree, out var list))
                {
                    return "";
                }

                list.Sort(StringComparer.Ordinal);
                return string.Join(",", list);
            }

            var text = new StringBuilder();
            var log = new StringBuilder();
            var compared = 0;
            var sameText = 0;
            var sameTextSemanticsChanged = 0;
            var keptThoughSemanticsSame = 0;
            text.Append("atli-analysis-reuse 3\n");
            text.Append("H\t").Append(_header).Append('\t').Append(_globals).Append('\n');
            foreach (var (name, mvid, reference) in host.ProjectReferences)
            {
                text.Append("R\t").Append(mvid).Append('\t').Append(name).Append('\n');
                ReferenceNames(_path, mvid, reference, host);
            }

            foreach (var pair in _names)
            {
                text.Append("N\t").Append(pair.Value.ToString("x16")).Append('\t').Append(pair.Key).Append('\n');
            }

            foreach (var entry in described.Values.Where(e => e.HasValue && e.Value.Key.Length > 0).Select(e => e!.Value).GroupBy(e => e.Key).Select(g => g.First()))
            {
                text.Append("S\t").Append(entry.Key).Append('\t').Append(entry.Shape).Append('\t').Append(entry.Id).Append('\n');
            }

            for (var i = 0; i < _trees.Length; i++)
            {
                var tree = _trees[i];
                var localKeys = Keys(local, tree);
                var otherKeys = Keys(other, tree);
                text.Append("T\t").Append(_checksums[i]).Append('\t').Append(dirty.Contains(tree) ? '0' : '1').Append('\t').Append(tree.FilePath).Append('\t').Append(localKeys).Append('\t').Append(otherKeys).Append('\t').Append(semantics[i] ?? "").Append('\t').Append(dependencies[i]).Append('\t').Append(involved[i]).Append('\n');
                if (_verify && _oldTrees.TryGetValue(tree.FilePath, out var before) && before.Checksum == _checksums[i] && before.Semantics.Length > 0)
                {
                    sameText++;
                    var changed = before.Semantics != semantics[i];
                    if (changed)
                    {
                        sameTextSemanticsChanged++;
                    }
                    else if (!_reusable.Contains(tree))
                    {
                        keptThoughSemanticsSame++;
                    }
                }

                if (_verify && _reusable.Contains(tree) && _oldTrees.TryGetValue(tree.FilePath, out var old))
                {
                    compared++;
                    if (old.Semantics.Length > 0 && old.Semantics != semantics[i])
                    {
                        log.Append("MISMATCH\t").Append(Path.GetFileName(_path)).Append("\tsemantics\t").Append(tree.FilePath).Append('\n');
                    }

                    if (old.Local != localKeys)
                    {
                        log.Append("MISMATCH\t").Append(Path.GetFileName(_path)).Append("\tskipped-analyzers\t").Append(tree.FilePath).Append('\t').Append(Difference(old.Local, localKeys)).Append('\n');
                    }

                    if (old.Other != otherKeys)
                    {
                        log.Append("MISMATCH\t").Append(Path.GetFileName(_path)).Append("\tkept-analyzers\t").Append(tree.FilePath).Append('\t').Append(Difference(old.Other, otherKeys)).Append('\n');
                    }
                }
            }

            try
            {
                if (_verify && _logPath != null)
                {
                    File.AppendAllText(_logPath, log.ToString() + $"VERIFIED\t{Path.GetFileName(_path)}\tcompared={compared}\tsameText={sameText}\tsameTextSemanticsChanged={sameTextSemanticsChanged}\tanalyzedThoughSemanticsSame={keptThoughSemanticsSame}\tdiagnostics={local.Values.Sum(l => l.Count) + other.Values.Sum(l => l.Count)}\tdefinitions={described.Count}\tunfindable={unfindable}\n");
                }
            }
            catch (IOException)
            {
            }

            WriteAtomically(_path, text.ToString());
        }

        private static string Difference(string before, string after)
        {
            var a = new HashSet<string>(before.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
            var b = new HashSet<string>(after.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
            var gone = a.Where(x => !b.Contains(x)).Take(6).Select(x => "-" + x);
            var came = b.Where(x => !a.Contains(x)).Take(6).Select(x => "+" + x);
            return string.Join(" ", gone.Concat(came));
        }

        private sealed class OldState
        {
            public string Header = "";
            public string Globals = "";
            public readonly Dictionary<string, string> References = new Dictionary<string, string>(StringComparer.Ordinal);
            public readonly Dictionary<string, ulong> Names = new Dictionary<string, ulong>(StringComparer.Ordinal);
            public readonly Dictionary<string, (string Shape, string Id)> Definitions = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
            public readonly Dictionary<string, OldTree> Trees = new Dictionary<string, OldTree>(StringComparer.Ordinal);
        }

        private static bool TryLoad(string path, out OldState state)
        {
            state = new OldState();
            string[] lines;
            try
            {
                if (!File.Exists(path))
                {
                    return false;
                }

                lines = File.ReadAllLines(path);
            }
            catch (IOException)
            {
                return false;
            }

            if (lines.Length < 2 || lines[0] != "atli-analysis-reuse 3")
            {
                return false;
            }

            foreach (var line in lines)
            {
                var parts = line.Split('\t');
                switch (parts[0])
                {
                    case "H" when parts.Length == 3:
                        state.Header = parts[1];
                        state.Globals = parts[2];
                        break;
                    case "R" when parts.Length == 3:
                        state.References[parts[2]] = parts[1];
                        break;
                    case "N" when parts.Length == 3:
                        state.Names[parts[2]] = Convert.ToUInt64(parts[1], 16);
                        break;
                    case "S" when parts.Length == 4:
                        state.Definitions[parts[1]] = (parts[2], parts[3]);
                        break;
                    case "T" when parts.Length == 9:
                        // A path listed twice names no single tree.
                        state.Trees[parts[3]] = state.Trees.ContainsKey(parts[3]) ? new OldTree("", false, "", "", "", "", "") : new OldTree(parts[1], parts[2] == "1", parts[4], parts[5], parts[6], parts[7], parts[8]);
                        break;
                }
            }

            return state.Header.Length > 0;
        }

        internal static ulong Hash64(string text)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToUInt64(sha.ComputeHash(Encoding.UTF8.GetBytes(text)), 0);
        }

        internal static string HashFile(string path)
        {
            try
            {
                using var sha = SHA256.Create();
                using var stream = File.OpenRead(path);
                return Hex(sha.ComputeHash(stream));
            }
            catch (IOException)
            {
                return "unreadable";
            }
        }

        private static string Hex(byte[] bytes)
        {
            var text = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes)
            {
                text.Append(b.ToString("x2"));
            }

            return text.ToString();
        }
    }
}
