using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DevReload.Oarx
{
    /// <summary>
    /// Separates the persistent MSBuild output folder (<c>buildOutDir</c>) from
    /// the frozen runtime folder (<c>&lt;buildOutDir&gt;.live</c>) that CAD maps
    /// modules from.
    /// </summary>
    /// <remarks>
    /// MSBuild always compiles incrementally into <c>buildOutDir</c> (keeping
    /// <c>IntDir</c>, <c>.obj</c>, <c>.pch</c>, and post-build scripts untouched),
    /// while CAD runs out of the sibling <c>.live</c> copy at the exact same
    /// directory depth (preserving any <c>..\..</c> relative asset lookups).
    ///
    /// <para>Because CAD never maps files from <c>buildOutDir</c>, background
    /// builds never collide with locked <c>.dbx</c>/<c>.arx</c>/<c>.dll</c> files,
    /// delay-loaded DLLs, or on-demand assets. When the user saves their drawing
    /// and triggers load/apply, old modules unload (unlocking <c>.live</c>), only
    /// changed runtime files sync from <c>buildOutDir</c> into <c>.live</c>, and
    /// CAD loads from <c>.live</c>.</para>
    /// </remarks>
    internal static class OarxLiveSlot
    {
        public const string LiveSuffix = ".live";

        // Compiler/linker intermediates that live in build/IntDir folders and
        // are never needed at runtime inside .live.
        private static readonly HashSet<string> SkippedExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".obj", ".pch", ".ipch", ".idb", ".ipdb", ".iobj", ".ilk",
            ".tlog", ".lib", ".exp", ".lastbuildstate", ".unsuccessfulbuild",
            ".recipe", ".log", ".bsc", ".sbr", ".res", ".metagen",
        };

        // Directory names that hold build intermediates or VCS metadata.
        private static readonly HashSet<string> SkippedDirNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "obj", "int", "intermediate", ".git", ".vs", "_devreload_old",
        };

        public sealed record SyncSummary(
            int CopiedFiles,
            int SkippedUnchanged,
            IReadOnlyList<string> SkippedLockedCompanions);

        /// <summary>Sibling live directory at the exact same depth as <paramref name="buildOutDir"/>.</summary>
        public static string LiveDirFor(string buildOutDir)
        {
            string trimmed = Path.GetFullPath(buildOutDir).TrimEnd('\\', '/');
            return trimmed + LiveSuffix;
        }

        /// <summary>Path inside <c>.live</c> corresponding to a module's MSBuild <c>TargetPath</c>.</summary>
        public static string LivePathFor(string targetPath)
        {
            string full = Path.GetFullPath(targetPath);
            string dir = Path.GetDirectoryName(full)!;
            return Path.Combine(LiveDirFor(dir), Path.GetFileName(full));
        }

        /// <summary>
        /// If <paramref name="companionPath"/> sits inside one of <paramref name="buildOutDirs"/>,
        /// remap it to the matching path inside that folder's <c>.live</c> copy so
        /// pinned companions do not lock <c>buildOutDir</c> during future builds.
        /// Paths outside all <paramref name="buildOutDirs"/> are returned unchanged.
        /// </summary>
        public static string MapCompanionPath(
            string companionPath, IEnumerable<string> buildOutDirs)
        {
            if (string.IsNullOrWhiteSpace(companionPath)) return companionPath;
            string full = Path.GetFullPath(companionPath);

            foreach (string rawDir in buildOutDirs)
            {
                if (string.IsNullOrWhiteSpace(rawDir)) continue;
                string dir = Path.GetFullPath(rawDir).TrimEnd('\\', '/');
                string prefix = dir + Path.DirectorySeparatorChar;
                if (full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    string rel = full.Substring(prefix.Length);
                    return Path.Combine(LiveDirFor(dir), rel);
                }
            }
            return companionPath;
        }

        /// <summary>
        /// Incrementally sync runtime files from <paramref name="buildOutDir"/> into
        /// its sibling <c>.live</c> folder, skipping compiler intermediates and
        /// unchanged files.
        /// </summary>
        /// <param name="requiredFileNames">
        /// File names (the group's <c>.dbx</c>/<c>.arx</c>/<c>.crx</c> modules)
        /// that MUST be synced; if any of these is locked in <c>.live</c>, this
        /// throws <see cref="IOException"/>. Other files already present and locked
        /// in <c>.live</c> (such as pinned companions that never unload) are skipped
        /// and reported in <see cref="SyncSummary.SkippedLockedCompanions"/>.
        /// </param>
        public static SyncSummary SyncDirectory(
            string buildOutDir,
            IEnumerable<string> requiredFileNames)
        {
            string srcRoot = Path.GetFullPath(buildOutDir).TrimEnd('\\', '/');
            string dstRoot = LiveDirFor(srcRoot);
            Directory.CreateDirectory(dstRoot);

            var required = new HashSet<string>(requiredFileNames, StringComparer.OrdinalIgnoreCase);
            var expectedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var lockedSkipped = new List<string>();
            int copied = 0;
            int unchanged = 0;

            CopyTree(srcRoot, dstRoot, isRoot: true);
            PruneStaleFiles(dstRoot);

            return new SyncSummary(copied, unchanged, lockedSkipped);

            void CopyTree(string srcDir, string dstDir, bool isRoot)
            {
                bool dstCreated = isRoot;

                foreach (string srcFile in Directory.EnumerateFiles(srcDir))
                {
                    string ext = Path.GetExtension(srcFile);
                    if (SkippedExtensions.Contains(ext))
                        continue;

                    string fileName = Path.GetFileName(srcFile);
                    string dstFile = Path.Combine(dstDir, fileName);
                    expectedFiles.Add(dstFile);

                    var srcInfo = new FileInfo(srcFile);
                    if (File.Exists(dstFile))
                    {
                        var dstInfo = new FileInfo(dstFile);
                        if (dstInfo.Length == srcInfo.Length &&
                            dstInfo.LastWriteTimeUtc == srcInfo.LastWriteTimeUtc)
                        {
                            unchanged++;
                            continue;
                        }
                    }

                    if (!dstCreated)
                    {
                        Directory.CreateDirectory(dstDir);
                        dstCreated = true;
                    }

                    try
                    {
                        File.Copy(srcFile, dstFile, overwrite: true);
                        File.SetLastWriteTimeUtc(dstFile, srcInfo.LastWriteTimeUtc);
                        copied++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        bool isRequired = isRoot && required.Contains(fileName);
                        if (isRequired || !File.Exists(dstFile))
                            throw;

                        // Pinned companion DLL in .live that stays mapped for the session.
                        lockedSkipped.Add(fileName);
                    }
                }

                foreach (string subSrc in Directory.EnumerateDirectories(srcDir))
                {
                    string name = Path.GetFileName(subSrc);
                    if (ShouldSkipDirectory(name))
                        continue;

                    CopyTree(subSrc, Path.Combine(dstDir, name), isRoot: false);
                }
            }

            void PruneStaleFiles(string dir)
            {
                if (!Directory.Exists(dir)) return;
                foreach (string file in Directory.EnumerateFiles(dir))
                {
                    if (!expectedFiles.Contains(file))
                    {
                        try { File.Delete(file); }
                        catch { /* locked pinned file — leave until next session */ }
                    }
                }
                foreach (string sub in Directory.EnumerateDirectories(dir))
                {
                    PruneStaleFiles(sub);
                    try
                    {
                        if (!Directory.EnumerateFileSystemEntries(sub).Any())
                            Directory.Delete(sub);
                    }
                    catch { /* best effort */ }
                }
            }
        }

        internal static bool ShouldSkipDirectory(string dirName) =>
            SkippedDirNames.Contains(dirName) ||
            dirName.EndsWith(".tlog", StringComparison.OrdinalIgnoreCase) ||
            dirName.EndsWith(LiveSuffix, StringComparison.OrdinalIgnoreCase);
    }
}
