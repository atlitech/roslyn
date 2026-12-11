// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Threading;
using Microsoft.CodeAnalysis.CommandLine;
using Microsoft.CodeAnalysis.InternalUtilities;
using Microsoft.CodeAnalysis.PooledObjects;
using Roslyn.Utilities;

namespace Microsoft.CodeAnalysis.CompilerServer
{
    internal class MetadataAndSymbolCache
    {
        // Several Atli projects have over 600 references. Keep the previous capacity available for comparisons.
        private static readonly int s_capacity =
            Environment.GetEnvironmentVariable("ATLI_METADATA_CACHE_SIZE") == "500" ? 500 : 1024;
        private long _hits;
        private long _insertions;
        private long _duplicates;
        private long _loadTicks;
        private readonly ConcurrentLruCache<FileKey, Metadata> _metadataCache =
            new ConcurrentLruCache<FileKey, Metadata>(s_capacity);

        internal string GetProfile()
        {
            // This LRU starts empty and never removes entries except to make room for an insertion.
            var insertions = Interlocked.Read(ref _insertions);
            var evictions = Math.Max(0, insertions - s_capacity);
            var loadUs = (long)(Interlocked.Read(ref _loadTicks) * (1_000_000.0 / Stopwatch.Frequency));
            return $"capacity={s_capacity} hits={Interlocked.Read(ref _hits)} insertions={insertions} evictions={evictions} duplicates={Interlocked.Read(ref _duplicates)} loadUs={loadUs}";
        }

        private ModuleMetadata CreateModuleMetadata(string path, bool prefetchEntireImage)
        {
            // TODO: exception handling?
            var fileStream = FileUtilities.OpenRead(path);

            var options = PEStreamOptions.PrefetchMetadata;
            if (prefetchEntireImage)
            {
                options |= PEStreamOptions.PrefetchEntireImage;
            }

            return ModuleMetadata.CreateFromStream(fileStream, options);
        }

        private ImmutableArray<ModuleMetadata> GetAllModules(ModuleMetadata manifestModule, string assemblyDir)
        {
            ArrayBuilder<ModuleMetadata>? moduleBuilder = null;

            foreach (string moduleName in manifestModule.GetModuleNames())
            {
                if (moduleBuilder == null)
                {
                    moduleBuilder = ArrayBuilder<ModuleMetadata>.GetInstance();
                    moduleBuilder.Add(manifestModule);
                }

                var module = CreateModuleMetadata(PathUtilities.CombineAbsoluteAndRelativePaths(assemblyDir, moduleName)!, prefetchEntireImage: false);
                moduleBuilder.Add(module);
            }

            return (moduleBuilder != null) ? moduleBuilder.ToImmutableAndFree() : ImmutableArray.Create(manifestModule);
        }

        internal Metadata GetMetadata(string fullPath, MetadataReferenceProperties properties)
        {
            // Check if we have an entry in the dictionary.
            FileKey? fileKey = GetUniqueFileKey(fullPath);

            Metadata? metadata;
            if (fileKey.HasValue && _metadataCache.TryGetValue(fileKey.Value, out metadata) && metadata != null)
            {
                if (AtliCompilerProfile.Enabled)
                {
                    Interlocked.Increment(ref _hits);
                }

                return metadata;
            }

            if (properties.Kind == MetadataImageKind.Module)
            {
                var result = CreateModuleMetadata(fullPath, prefetchEntireImage: true);
                //?? never add modules to cache?
                return result;
            }
            else
            {
                Debug.Assert(fileKey.HasValue);
                var started = AtliCompilerProfile.Enabled ? Stopwatch.GetTimestamp() : 0;
                var primaryModule = CreateModuleMetadata(fullPath, prefetchEntireImage: false);

                // Get all the modules, and load them. Create an assembly metadata.
                var allModules = GetAllModules(primaryModule, Path.GetDirectoryName(fullPath)!);
                Metadata result = AssemblyMetadata.Create(allModules);

                var cached = _metadataCache.GetOrAdd(fileKey.Value, result);
                if (AtliCompilerProfile.Enabled)
                {
                    Interlocked.Add(ref _loadTicks, Stopwatch.GetTimestamp() - started);
                    if (ReferenceEquals(cached, result))
                    {
                        Interlocked.Increment(ref _insertions);
                    }
                    else
                    {
                        // A competing load installed the same key between TryGetValue and GetOrAdd.
                        Interlocked.Increment(ref _duplicates);
                    }
                }

                return cached;
            }
        }

        /// <summary>
        /// A unique file key encapsulates a file path, and change date
        /// that can be used as the key to a dictionary.
        /// If a file hasn't changed name or timestamp, we assume
        /// it is unchanged.
        /// 
        /// Returns null if the file doesn't exist or otherwise can't be accessed.
        /// </summary>
        private FileKey? GetUniqueFileKey(string filePath)
        {
            try
            {
                return FileKey.Create(filePath);
            }
            catch (Exception)
            {
                // There are several exceptions that can occur here: NotSupportedException or PathTooLongException
                // for a bad path, UnauthorizedAccessException for access denied, etc. Rather than listing them all,
                // just catch all exceptions.
                return null;
            }
        }
    }

    internal sealed class CachingMetadataReference : PortableExecutableReference
    {
        private static readonly MetadataAndSymbolCache s_mdCache = new MetadataAndSymbolCache();

        internal static string GetProfile() => s_mdCache.GetProfile();

        public new string FilePath { get; }

        public CachingMetadataReference(string fullPath, MetadataReferenceProperties properties)
            : base(properties, fullPath)
        {
            FilePath = fullPath;
        }

        protected override DocumentationProvider CreateDocumentationProvider()
        {
            return DocumentationProvider.Default;
        }

        protected override Metadata GetMetadataImpl()
        {
            return s_mdCache.GetMetadata(FilePath, Properties);
        }

        protected override PortableExecutableReference WithPropertiesImpl(MetadataReferenceProperties properties)
        {
            return new CachingMetadataReference(this.FilePath, properties);
        }
    }
}
