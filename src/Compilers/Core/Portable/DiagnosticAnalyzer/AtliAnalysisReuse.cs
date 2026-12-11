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
using System.Runtime.CompilerServices;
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

        /// <summary>The names of the assemblies a project reference itself references.</summary>
        public Func<string, ImmutableArray<string>> ReferencedAssemblies = static _ => ImmutableArray<string>.Empty;

        /// <summary>The references built from this repository's own projects: assembly name, version id, reference.</summary>
        public ImmutableArray<(string Name, string Mvid, MetadataReference Reference)> ProjectReferences = ImmutableArray<(string, string, MetadataReference)>.Empty;
    }

    /// <summary>
    /// Atli fork. Skips analyzers on the syntax trees whose analysis cannot have changed since an
    /// earlier compile of the same project that reported nothing in them.
    ///
    /// An earlier compile is a baseline: the state file a successful compile wrote. A compile reads
    /// its own previous state and up to three more baselines put beside it, and a tree is reused when
    /// any one of them allows it. Against one baseline a tree is reused when all of these hold:
    /// its text is the same; the baseline reported no diagnostic in it; the options, the analyzers
    /// and the references that are not this repository's projects are the same; no name it mentions
    /// gained, lost or changed a declaration, in this compilation or in a project reference that
    /// changed; and every definition it bound to in the baseline still has the same shape.
    ///
    /// The binder records the definitions each tree binds to as it compiles, so that part of the
    /// state costs no extra binding. A state file holds its compile's tree checksums, one hash per
    /// declared name, each recorded definition's shape, and, for each project reference, the
    /// declarations the reference had under the names this project mentions. It is complete in
    /// itself and is never changed once written, so any compile of the same project can use it,
    /// whichever checkout or machine wrote it.
    /// </summary>
    internal sealed class AtliAnalysisReuse
    {
        /// <summary>The most baselines one compile compares itself with.</summary>
        private const int MaxBaselines = 4;

        /// <summary>
        /// What a compilation keeps for one of its trees: what the binder saw it bind to, from the first
        /// binding on, and whose tree it is, once the compilation has decided what to reuse.
        /// </summary>
        private sealed class TreeState
        {
            public volatile AtliAnalysisReuse? Owner;
            public readonly ConcurrentDictionary<object, byte> Bound = new ConcurrentDictionary<object, byte>();
        }

        /// <summary>
        /// A process can run several compilations at once, as the compiler server does, so nothing is
        /// kept per process: a tree belongs to one compilation and leads to that compilation's state.
        /// </summary>
        private static readonly ConditionalWeakTable<SyntaxTree, TreeState> s_trees = new ConditionalWeakTable<SyntaxTree, TreeState>();

        private static volatile bool s_recording;

        /// <summary>True once a compilation in this process uses analysis reuse: the binder then notes what trees bind to.</summary>
        internal static bool Recording => s_recording;

        /// <summary>
        /// Starts the notes on what each tree binds to. A compilation calls it before anything binds: before
        /// its analyzers start, which bind on their own threads, and before <see cref="Create"/>, which
        /// binds the definitions it looks up again. A binding made earlier would be missing from the record.
        /// </summary>
        internal static void Begin(ImmutableArray<SyntaxTree> trees)
        {
            foreach (var tree in trees)
            {
                s_trees.Remove(tree);
                s_trees.Add(tree, new TreeState());
            }

            s_recording = true;
        }

        /// <summary>Drops the notes of a compilation that takes no part in analysis reuse after all.</summary>
        internal static void Abandon(ImmutableArray<SyntaxTree> trees)
        {
            foreach (var tree in trees)
            {
                s_trees.Remove(tree);
            }
        }

        /// <summary>
        /// The state of the compilation the tree belongs to, when that compilation uses analysis reuse. The
        /// analyzer driver asks once for each tree and keeps the answer, so it must not ask before the
        /// compilation has decided what to reuse: a tree it asked about earlier would run every analyzer,
        /// while the other files of the same type skip theirs, and an analyzer that follows a whole type
        /// would then see half of it. The driver therefore runs nothing before <see cref="Create"/> returns.
        /// </summary>
        internal static AtliAnalysisReuse? For(SyntaxTree tree)
            => s_recording && s_trees.TryGetValue(tree, out var state) ? state.Owner : null;

        /// <summary>True the first time the tree is seen to bind to the definition.</summary>
        internal static bool Record(SyntaxTree tree, object definition)
            => s_trees.TryGetValue(tree, out var state) && state.Bound.TryAdd(definition, 0);

        /// <summary>
        /// Which analyzers a reused tree skips. 1: those with no symbol-start or compilation-end action.
        /// 2: also those that follow a whole type, where every file of the tree's types is reused.
        /// 3: every analyzer, also those that follow a whole namespace or the whole compilation.
        /// </summary>
        internal readonly int Tier;

        private readonly string _directory;
        private readonly string _header;
        private readonly string _globals;
        private readonly ImmutableArray<SyntaxTree> _trees;
        private readonly string[] _checksums;
        private readonly Dictionary<string, ulong> _names;
        private readonly HashSet<SyntaxTree> _reusable;

        /// <summary>The reusable trees whose types have every part reusable: there type-following analyzers are skipped too.</summary>
        private readonly HashSet<SyntaxTree> _reusableWholeTypes;

        /// <summary>The trees on which the analyzer driver did skip analyzers.</summary>
        private readonly ConcurrentDictionary<SyntaxTree, byte> _skipped = new ConcurrentDictionary<SyntaxTree, byte>();

        /// <summary>Every name a tree of this compilation mentions.</summary>
        private readonly HashSet<string> _vocabulary;

        /// <summary>The types this compilation declares, by the name a member's owner is known by.</summary>
        private readonly HashSet<string> _declaredTypes;

        private readonly ReferenceNameSource _referenceNames;

        /// <summary>
        /// Verify mode skips nothing. It compares what full analysis reports in each tree reuse would have
        /// kept with what the baseline that allowed it reported there, and logs every difference.
        /// </summary>
        private readonly bool _verify;

        /// <summary>
        /// Verify mode also hashes everything each tree binds to and compares it with the baseline's. That
        /// measures how exact the reuse rule is; it costs about as much as the compile, and whether reuse
        /// would have been wrong is already answered by the diagnostics.
        /// </summary>
        private readonly bool _verifySemantics;

        /// <summary>Per tree: the baseline entry that allowed its reuse, or else one with the same text.</summary>
        private readonly OldTree?[] _before;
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

        private AtliAnalysisReuse(string directory, int tier, string header, string globals, ImmutableArray<SyntaxTree> trees, string[] checksums, Dictionary<string, ulong> names, HashSet<SyntaxTree> reusable, HashSet<SyntaxTree> reusableWholeTypes,
            HashSet<string> vocabulary, HashSet<string> declaredTypes, ReferenceNameSource referenceNames, bool verify, bool verifySemantics, OldTree?[] before, string? logPath)
        {
            _verify = verify;
            _verifySemantics = verify && verifySemantics;
            _before = before;
            _logPath = logPath;
            _directory = directory;
            Tier = tier;
            _header = header;
            _globals = globals;
            _trees = trees;
            _checksums = checksums;
            _names = names;
            _reusable = reusable;
            _reusableWholeTypes = reusableWholeTypes;
            _vocabulary = vocabulary;
            _declaredTypes = declaredTypes;
            _referenceNames = referenceNames;

            foreach (var tree in trees)
            {
                s_trees.GetValue(tree, static _ => new TreeState()).Owner = this;
            }

            s_recording = true;
        }

        internal bool IsReusable(SyntaxTree tree) => !_verify && _reusable.Contains(tree);

        /// <summary>The analyzer driver skipped analyzers on the tree. The log line of the save counts these trees.</summary>
        internal void NoteSkipped(SyntaxTree tree) => _skipped.TryAdd(tree, 0);

        /// <summary>Whether analyzers that follow a whole type may skip the tree too (tier 2 and up).</summary>
        internal bool IsReusableWithWholeTypes(SyntaxTree tree) => !_verify && _reusableWholeTypes.Contains(tree);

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
        /// <summary>The compile's own previous state first, then the other baselines beside it, by name.</summary>
        private static List<string> Baselines(string directory)
        {
            var paths = new List<string> { Path.Combine(directory, "state") };
            try
            {
                paths.AddRange(Directory.GetFiles(directory, "baseline-*").OrderBy(p => p, StringComparer.Ordinal).Take(MaxBaselines - 1));
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            return paths;
        }

        /// <summary>
        /// Reads the baselines in <paramref name="directory"/> and decides which trees to reuse. A successful
        /// compile then writes its own state there, as the file <c>state</c>.
        /// </summary>
        internal static AtliAnalysisReuse? Create(string directory, int tier, string header, ImmutableArray<SyntaxTree> trees, AtliReuseHost host, string? logPath, bool verify, bool verifySemantics, bool debug, string? namesDirectory)
        {
            var watch = Stopwatch.StartNew();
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

            var factsMs = watch.ElapsedMilliseconds;
            long loadMs = 0;
            long evaluateMs = 0;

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
            var vocabulary = new HashSet<string>(StringComparer.Ordinal);
            var declaredTypes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in facts)
            {
                vocabulary.UnionWith(f!.Identifiers);
                foreach (var type in f.Types)
                {
                    declaredTypes.Add(TypeLabel(type));
                }
            }

            var label = Path.GetFileName(directory);
            var referenceNames = new ReferenceNameSource(namesDirectory);
            var resolved = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            var candidate = new bool[trees.Length];
            var before = new OldTree?[trees.Length];
            var remaining = trees.Length;
            var used = 0;
            Evaluation? first = null;
            foreach (var baseline in Baselines(directory))
            {
                var step = Stopwatch.StartNew();
                if (remaining == 0 || !TryLoad(baseline, out var old))
                {
                    loadMs += step.ElapsedMilliseconds;
                    continue;
                }

                loadMs += step.ElapsedMilliseconds;
                step.Restart();
                used++;
                var evaluation = Evaluate(old, label, header, globals, names, facts, checksums, trees, host, referenceNames, resolved, verify, debug ? logPath : null);
                evaluateMs += step.ElapsedMilliseconds;
                first ??= evaluation;
                for (var i = 0; i < trees.Length; i++)
                {
                    if (evaluation.Same[i] is not { } same)
                    {
                        continue;
                    }

                    if (evaluation.Allowed[i] && !candidate[i])
                    {
                        candidate[i] = true;
                        before[i] = same;
                        remaining--;
                    }
                    else if (before[i] is null)
                    {
                        before[i] = same;
                    }
                }
            }

            // An analyzer that follows a whole type must see all of its parts or none of them. A tree that
            // declares part of a type whose other parts are not all reusable still skips the analyzers that
            // look at one piece of code at a time; only the type-following ones run on it.
            var wholeTypes = (bool[])candidate.Clone();
            if (tier >= 2)
            {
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
                        if (list.Count > 1 && list.Any(i => !wholeTypes[i]) && list.Any(i => wholeTypes[i]))
                        {
                            foreach (var i in list)
                            {
                                wholeTypes[i] = false;
                            }

                            again = true;
                        }
                    }
                }
            }

            var reusable = new HashSet<SyntaxTree>();
            var reusableWholeTypes = new HashSet<SyntaxTree>();
            for (var i = 0; i < trees.Length; i++)
            {
                if (candidate[i])
                {
                    reusable.Add(trees[i]);
                    if (tier >= 2 && wholeTypes[i])
                    {
                        reusableWholeTypes.Add(trees[i]);
                    }
                }
            }

            if (logPath != null)
            {
                try
                {
                    File.AppendAllText(logPath, $"{label}\ttier={tier}{(verify ? (verifySemantics ? " verify semantics" : " verify") : "")}\ttrees={trees.Length}\treused={reusable.Count}\twholeTypes={reusableWholeTypes.Count}\tchangedNames={first?.ChangedNames ?? 0}\tchangedDefinitions={first?.ChangedDefinitions ?? 0}\tchangedReferences={first?.ChangedReferences ?? 0}\tbaselines={used}\tprepareMs={watch.ElapsedMilliseconds}\tfactsMs={factsMs}\tloadMs={loadMs}\tevaluateMs={evaluateMs}\t{(first is null ? "no earlier state" : first.Reason)}\n");
                }
                catch (IOException)
                {
                }
            }

            return new AtliAnalysisReuse(directory, tier, header, globals, trees, checksums, names, reusable, reusableWholeTypes, vocabulary, declaredTypes, referenceNames, verify, verifySemantics, before, logPath);
        }

        /// <summary>What one baseline says about each tree of this compilation.</summary>
        private sealed class Evaluation
        {
            /// <summary>Why the baseline allows nothing, or empty.</summary>
            public string Reason = "";
            public int ChangedNames;
            public int ChangedDefinitions;
            public int ChangedReferences;

            /// <summary>Per tree: the baseline allows its reuse.</summary>
            public readonly bool[] Allowed;

            /// <summary>Per tree: the baseline's entry for it, when the text is the same.</summary>
            public readonly OldTree?[] Same;

            public Evaluation(int trees)
            {
                Allowed = new bool[trees];
                Same = new OldTree?[trees];
            }
        }

        private static Evaluation Evaluate(OldState old, string label, string header, string globals, Dictionary<string, ulong> names, AtliTreeFacts?[] facts, string[] checksums, ImmutableArray<SyntaxTree> trees,
            AtliReuseHost host, ReferenceNameSource referenceNames, ConcurrentDictionary<string, string> resolved, bool verify, string? debugLogPath)
        {
            var result = new Evaluation(trees.Length);
            for (var i = 0; i < trees.Length; i++)
            {
                if (old.Trees.TryGetValue(trees[i].FilePath, out var entry) && entry.Checksum == checksums[i])
                {
                    result.Same[i] = entry;
                }
            }

            if (old.Header != header)
            {
                result.Reason = "options, analyzers or package references changed";
                return result;
            }

            if (old.Globals != globals)
            {
                result.Reason = "global usings or assembly attributes changed";
                return result;
            }

            // A project reference that changed brings the names whose declarations changed in it; one that
            // appeared or went brings every name it declares. The baseline keeps a reference's declarations
            // only under the names its own trees mention, and a tree with the same text mentions no other,
            // so a name it does not keep reads as changed and touches no tree that can be reused.
            var changed = new HashSet<string>(StringComparer.Ordinal);
            var empty = new Dictionary<string, ulong>(StringComparer.Ordinal);
            var current = new HashSet<string>(StringComparer.Ordinal);

            // The assemblies in which a definition's shape can differ from the baseline's.
            var affected = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (referenceName, mvid, reference) in host.ProjectReferences)
            {
                current.Add(referenceName);
                if (old.References.TryGetValue(referenceName, out var known) && known.Mvid == mvid)
                {
                    continue;
                }

                result.ChangedReferences++;
                affected.Add(referenceName);
                AddDifferences(known?.Names ?? empty, referenceNames.Get(mvid, reference, host), changed);
            }

            foreach (var pair in old.References)
            {
                if (!current.Contains(pair.Key))
                {
                    result.ChangedReferences++;
                    affected.Add(pair.Key);
                    AddDifferences(pair.Value.Names, empty, changed);
                }
            }

            var fromReferences = changed.Count;
            AddDifferences(old.Names, names, changed);
            var ownChanged = changed.Count != fromReferences;
            result.ChangedNames = changed.Count;

            // A definition a tree bound to can change shape without any name the tree mentions changing:
            // a type it reaches only through var gains an interface, say. When no declaration changed
            // anywhere, no shape can have.
            //
            // A definition's shape is made of its own assembly and the assemblies that one references, so it
            // can differ only in an assembly that changed or that reaches one that did. This assembly reaches
            // every reference; a reference never reaches this assembly. So after an edit here that touches no
            // reference, only this assembly's definitions are looked up again.
            var changedIds = new HashSet<string>(StringComparer.Ordinal);
            if (affected.Count > 0)
            {
                for (var again = true; again;)
                {
                    again = false;
                    foreach (var (referenceName, _, _) in host.ProjectReferences)
                    {
                        if (!affected.Contains(referenceName) && host.ReferencedAssemblies(referenceName).Any(affected.Contains))
                        {
                            affected.Add(referenceName);
                            again = true;
                        }
                    }
                }
            }

            if (ownChanged || affected.Count > 0)
            {
                affected.Add(host.AssemblyName);
                var definitions = old.Definitions.Where(d => affected.Contains(d.Value.Id.Substring(d.Value.Id.LastIndexOf('|') + 1))).ToArray();
                var gone = new bool[definitions.Length];
                Parallel.For(0, definitions.Length, i => gone[i] = resolved.GetOrAdd(definitions[i].Value.Id, id => host.Resolve(id) is { } shape ? Hash64(shape).ToString("x16") : "") != definitions[i].Value.Shape);
                for (var i = 0; i < definitions.Length; i++)
                {
                    if (gone[i])
                    {
                        changedIds.Add(definitions[i].Key);
                    }
                }

                result.ChangedDefinitions = changedIds.Count;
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
            var hits = new string?[trees.Length];
            for (var i = 0; i < trees.Length; i++)
            {
                if (result.Same[i] is not { } before)
                {
                    continue;
                }

                hits[i] = nameHit(i, before);
                result.Allowed[i] = (before.Clean || verify) && hits[i] is null
                    && (changedIds.Count == 0 || !before.Dependencies.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Any(changedIds.Contains));
            }

            if (debugLogPath != null)
            {
                var byName = new Dictionary<string, int>(StringComparer.Ordinal);
                var byDefinition = new Dictionary<string, int>(StringComparer.Ordinal);
                for (var i = 0; i < trees.Length; i++)
                {
                    if (result.Same[i] is not { } before)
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
                debug.Append("DEBUG-NAMES\t").Append(label).Append('\t').Append(string.Join(" ", byName.OrderByDescending(p => p.Value).Take(25).Select(p => p.Key + "=" + p.Value))).Append('\n');
                debug.Append("DEBUG-DEFINITIONS\t").Append(label).Append('\t').Append(string.Join(" ", byDefinition.OrderByDescending(p => p.Value).Take(25).Select(p => old.Definitions[p.Key].Id + "=" + p.Value))).Append('\n');
                try
                {
                    File.AppendAllText(debugLogPath, debug.ToString());
                }
                catch (IOException)
                {
                }
            }

            return result;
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
        /// <summary>
        /// The names each version of a project reference declares, by the reference's version id. A names
        /// directory keeps them for every compile that uses the same compiler: a file there is named by
        /// what it describes and never changes, so any number of compiles can share the directory.
        /// </summary>
        private sealed class ReferenceNameSource
        {
            private static readonly string s_format = typeof(AtliAnalysisReuse).Assembly.ManifestModule.ModuleVersionId.ToString("N").Substring(0, 12);

            private readonly string? _directory;
            private readonly Dictionary<string, Dictionary<string, ulong>> _known = new Dictionary<string, Dictionary<string, ulong>>(StringComparer.Ordinal);

            public ReferenceNameSource(string? directory)
            {
                _directory = string.IsNullOrEmpty(directory) ? null : Path.Combine(directory, s_format);
            }

            public Dictionary<string, ulong> Get(string mvid, MetadataReference reference, AtliReuseHost host)
            {
                if (_known.TryGetValue(mvid, out var names))
                {
                    return names;
                }

                var file = _directory is null ? null : Path.Combine(_directory, mvid + ".names");
                if (file != null && LoadNames(file) is { } kept)
                {
                    return _known[mvid] = kept;
                }

                var declared = new List<(string Name, string Text)>();
                host.ReferenceNames(reference, declared);
                names = new Dictionary<string, ulong>(StringComparer.Ordinal);
                foreach (var (name, text) in declared)
                {
                    names.TryGetValue(name, out var sum);
                    names[name] = unchecked(sum + Hash64(text));
                }

                if (file != null)
                {
                    var content = new StringBuilder();
                    foreach (var pair in names)
                    {
                        content.Append(pair.Value.ToString("x16")).Append('\t').Append(pair.Key).Append('\n');
                    }

                    WriteAtomically(file, content.ToString());
                }

                return _known[mvid] = names;
            }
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
            string? temp = null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temp, content);
                if (File.Exists(file))
                {
                    File.Delete(file);
                }

                File.Move(temp, file);
                temp = null;
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
            finally
            {
                if (temp != null)
                {
                    try
                    {
                        File.Delete(temp);
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }
            }
        }

        /// <summary>
        /// Whether a reference's declaration under <paramref name="key"/> can matter to a tree of this
        /// compilation: a tree mentions the name, and for a member also involves its type.
        /// </summary>
        private bool Matters(string key, HashSet<string> owners)
        {
            var at = key.IndexOf("::", StringComparison.Ordinal);
            if (at < 0)
            {
                return _vocabulary.Contains(key);
            }

            if (!_vocabulary.Contains(key.Substring(at + 2)))
            {
                return false;
            }

            var owner = key.Substring(0, at);
            return owners.Contains(owner) || _vocabulary.Contains(owner.Substring(owner.LastIndexOf('.') + 1));
        }

        /// <summary>
        /// Records the compile that just succeeded: a tree is clean when nothing was reported in it. Each
        /// tree also keeps what analyzers reported in it, split by whether reuse would skip the analyzer,
        /// and the definitions it bound to.
        /// </summary>
        /// <param name="everyDiagnosticCounts">
        /// True when the compile writes an error log, which also lists what a build never prints: messages
        /// and suppressed diagnostics. Then a tree with any diagnostic is not clean, so none is ever lost.
        /// </param>
        internal void Save(IEnumerable<Diagnostic> diagnostics, ImmutableHashSet<string> reusableIds, ImmutableHashSet<string> analyzerIds, AtliReuseHost host, bool everyDiagnosticCounts)
        {
            var watch = Stopwatch.StartNew();
            var semantics = new string[_trees.Length];
            if (_verifySemantics)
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
                if (!s_trees.TryGetValue(_trees[i], out var state) || state.Bound.IsEmpty)
                {
                    dependencies[i] = involved[i] = "";
                    return;
                }

                var keys = new List<string>(state.Bound.Count);
                var types = new HashSet<string>(StringComparer.Ordinal);
                foreach (var definition in state.Bound.Keys)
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

            var describeMs = watch.ElapsedMilliseconds;
            var dirty = new HashSet<SyntaxTree>();
            var local = new Dictionary<SyntaxTree, List<string>>();
            var other = new Dictionary<SyntaxTree, List<string>>();
            foreach (var diagnostic in diagnostics)
            {
                if (diagnostic.Location.SourceTree is { } tree)
                {
                    // A tree is clean when the build printed nothing for it: no warning and no error. Reusing
                    // it drops only the messages its skipped analyzers would report, which a build does not
                    // print, and a suggestion-level rule that fires in half the files no longer keeps them all
                    // from being reused.
                    if (everyDiagnosticCounts || (!diagnostic.IsSuppressed && diagnostic.Severity >= DiagnosticSeverity.Warning))
                    {
                        dirty.Add(tree);
                    }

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
            text.Append("atli-analysis-reuse 4\n");
            text.Append("H\t").Append(_header).Append('\t').Append(_globals).Append('\n');

            // A reference's declarations are kept under the names that can matter to a tree of this compile.
            var owners = new HashSet<string>(_declaredTypes, StringComparer.Ordinal);
            foreach (var types in involved)
            {
                owners.UnionWith(types.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries));
            }

            foreach (var (name, mvid, reference) in host.ProjectReferences)
            {
                text.Append("R\t").Append(mvid).Append('\t').Append(name).Append('\n');
                foreach (var pair in _referenceNames.Get(mvid, reference, host))
                {
                    if (Matters(pair.Key, owners))
                    {
                        text.Append("X\t").Append(pair.Value.ToString("x16")).Append('\t').Append(pair.Key).Append('\n');
                    }
                }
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
                if (_verifySemantics && _before[i] is { } before && before.Semantics.Length > 0)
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

                if (_verify && _reusable.Contains(tree) && _before[i] is { } old)
                {
                    compared++;
                    if (_verifySemantics && old.Semantics.Length > 0 && old.Semantics != semantics[i])
                    {
                        log.Append("MISMATCH\t").Append(Path.GetFileName(_directory)).Append("\tsemantics\t").Append(tree.FilePath).Append('\n');
                    }

                    if (old.Local != localKeys)
                    {
                        log.Append("MISMATCH\t").Append(Path.GetFileName(_directory)).Append("\tskipped-analyzers\t").Append(tree.FilePath).Append('\t').Append(Difference(old.Local, localKeys)).Append('\n');
                    }

                    if (old.Other != otherKeys)
                    {
                        log.Append("MISMATCH\t").Append(Path.GetFileName(_directory)).Append("\tkept-analyzers\t").Append(tree.FilePath).Append('\t').Append(Difference(old.Other, otherKeys)).Append('\n');
                    }
                }
            }

            try
            {
                if (_verify && _logPath != null)
                {
                    File.AppendAllText(_logPath, log.ToString() + $"VERIFIED\t{Path.GetFileName(_directory)}\tcompared={compared}\tsameText={sameText}\tsameTextSemanticsChanged={sameTextSemanticsChanged}\tanalyzedThoughSemanticsSame={keptThoughSemanticsSame}\tdiagnostics={local.Values.Sum(l => l.Count) + other.Values.Sum(l => l.Count)}\tdefinitions={described.Count}\tunfindable={unfindable}\n");
                }
            }
            catch (IOException)
            {
            }

            var buildMs = watch.ElapsedMilliseconds;
            WriteAtomically(Path.Combine(_directory, "state"), text.ToString());
            try
            {
                if (_logPath != null)
                {
                    File.AppendAllText(_logPath, $"SAVED\t{Path.GetFileName(_directory)}\tsaveMs={watch.ElapsedMilliseconds}\tdescribeMs={describeMs}\tbuildMs={buildMs - describeMs}\tdefinitions={described.Count}\tchars={text.Length}\tskipped={_skipped.Count}\n");
                }
            }
            catch (IOException)
            {
            }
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
            public readonly Dictionary<string, OldReference> References = new Dictionary<string, OldReference>(StringComparer.Ordinal);
            public readonly Dictionary<string, ulong> Names = new Dictionary<string, ulong>(StringComparer.Ordinal);
            public readonly Dictionary<string, (string Shape, string Id)> Definitions = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
            public readonly Dictionary<string, OldTree> Trees = new Dictionary<string, OldTree>(StringComparer.Ordinal);
        }

        /// <summary>One project reference of a baseline: its version, and its declarations under the names the baseline's trees mention.</summary>
        private sealed class OldReference
        {
            public readonly string Mvid;
            public readonly Dictionary<string, ulong> Names = new Dictionary<string, ulong>(StringComparer.Ordinal);

            public OldReference(string mvid)
            {
                Mvid = mvid;
            }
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
            catch (UnauthorizedAccessException)
            {
                return false;
            }

            if (lines.Length < 2 || lines[0] != "atli-analysis-reuse 4")
            {
                return false;
            }

            try
            {
                Parse(lines, state);
            }
            catch (FormatException)
            {
                return false;
            }
            catch (OverflowException)
            {
                return false;
            }

            return state.Header.Length > 0;
        }

        private static void Parse(string[] lines, OldState state)
        {
            OldReference? reference = null;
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
                        state.References[parts[2]] = reference = new OldReference(parts[1]);
                        break;
                    case "X" when parts.Length == 3 && reference != null:
                        reference.Names[parts[2]] = Convert.ToUInt64(parts[1], 16);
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