using System;
using System.IO;

using Xunit;

namespace DevReload.Oarx.Tests
{
    public class OarxLiveSlotTests : IDisposable
    {
        private readonly string _root = Path.Combine(
            Path.GetTempPath(), "DevReloadLiveSlotTest_" + Guid.NewGuid().ToString("N"));

        private string BuildDir => Path.Combine(_root, "x64", "DevReload");

        public OarxLiveSlotTests() => Directory.CreateDirectory(BuildDir);

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }

        [Fact]
        public void LiveDirFor_creates_sibling_at_same_directory_depth()
        {
            string liveDir = OarxLiveSlot.LiveDirFor(BuildDir);
            Assert.Equal(Path.GetDirectoryName(BuildDir), Path.GetDirectoryName(liveDir));
            Assert.Equal("DevReload.live", Path.GetFileName(liveDir));

            string target = Path.Combine(BuildDir, "Mod.arx");
            Assert.Equal(Path.Combine(liveDir, "Mod.arx"), OarxLiveSlot.LivePathFor(target));
        }

        [Fact]
        public void MapCompanionPath_remaps_paths_inside_build_dir_and_preserves_external_paths()
        {
            string inside = Path.Combine(BuildDir, "NorsynInterop.dll");
            string external = Path.Combine(_root, "vendor", "SharedLog.dll");

            Assert.Equal(
                Path.Combine(OarxLiveSlot.LiveDirFor(BuildDir), "NorsynInterop.dll"),
                OarxLiveSlot.MapCompanionPath(inside, new[] { BuildDir }));
            Assert.Equal(
                external,
                OarxLiveSlot.MapCompanionPath(external, new[] { BuildDir }));
        }

        [Fact]
        public void SyncDirectory_copies_runtime_files_and_assets_while_skipping_intermediates()
        {
            // Runtime files + nested assets
            File.WriteAllText(Path.Combine(BuildDir, "Mod.dbx"), "dbx-v1");
            File.WriteAllText(Path.Combine(BuildDir, "Mod.arx"), "arx-v1");
            File.WriteAllText(Path.Combine(BuildDir, "Helper.dll"), "helper-v1");
            File.WriteAllText(Path.Combine(BuildDir, "Mod.pdb"), "pdb-v1");
            Directory.CreateDirectory(Path.Combine(BuildDir, "Assets"));
            File.WriteAllText(Path.Combine(BuildDir, "Assets", "config.json"), "{}");

            // Compiler/linker intermediates that must NOT enter .live
            File.WriteAllText(Path.Combine(BuildDir, "Mod.lib"), "lib");
            File.WriteAllText(Path.Combine(BuildDir, "Mod.exp"), "exp");
            File.WriteAllText(Path.Combine(BuildDir, "Mod.ilk"), "ilk");
            Directory.CreateDirectory(Path.Combine(BuildDir, "obj", "Dbx"));
            File.WriteAllText(Path.Combine(BuildDir, "obj", "Dbx", "Pipe.obj"), "obj");
            Directory.CreateDirectory(Path.Combine(BuildDir, "Core.tlog"));
            File.WriteAllText(Path.Combine(BuildDir, "Core.tlog", "cl.read.1.tlog"), "tlog");

            var first = OarxLiveSlot.SyncDirectory(BuildDir, new[] { "Mod.dbx", "Mod.arx" });
            string liveDir = OarxLiveSlot.LiveDirFor(BuildDir);

            Assert.Equal(5, first.CopiedFiles);
            Assert.Equal(0, first.SkippedUnchanged);
            Assert.True(File.Exists(Path.Combine(liveDir, "Mod.dbx")));
            Assert.True(File.Exists(Path.Combine(liveDir, "Mod.arx")));
            Assert.True(File.Exists(Path.Combine(liveDir, "Helper.dll")));
            Assert.True(File.Exists(Path.Combine(liveDir, "Mod.pdb")));
            Assert.True(File.Exists(Path.Combine(liveDir, "Assets", "config.json")));

            Assert.False(File.Exists(Path.Combine(liveDir, "Mod.lib")));
            Assert.False(File.Exists(Path.Combine(liveDir, "Mod.exp")));
            Assert.False(File.Exists(Path.Combine(liveDir, "Mod.ilk")));
            Assert.False(Directory.Exists(Path.Combine(liveDir, "obj")));
            Assert.False(Directory.Exists(Path.Combine(liveDir, "Core.tlog")));

            // Second sync with only Mod.arx modified copies 1 file and skips 4 unchanged.
            File.WriteAllText(Path.Combine(BuildDir, "Mod.arx"), "arx-v2-longer");
            var second = OarxLiveSlot.SyncDirectory(BuildDir, new[] { "Mod.dbx", "Mod.arx" });
            Assert.Equal(1, second.CopiedFiles);
            Assert.Equal(4, second.SkippedUnchanged);
            Assert.Equal("arx-v2-longer", File.ReadAllText(Path.Combine(liveDir, "Mod.arx")));

            // Deleted asset is pruned from .live.
            File.Delete(Path.Combine(BuildDir, "Assets", "config.json"));
            OarxLiveSlot.SyncDirectory(BuildDir, new[] { "Mod.dbx", "Mod.arx" });
            Assert.False(File.Exists(Path.Combine(liveDir, "Assets", "config.json")));
            Assert.False(Directory.Exists(Path.Combine(liveDir, "Assets")));
        }

        [Fact]
        public void SyncDirectory_skips_locked_pinned_companion_but_throws_if_required_module_is_locked()
        {
            string modSrc = Path.Combine(BuildDir, "Mod.dbx");
            string compSrc = Path.Combine(BuildDir, "PinnedCompanion.dll");
            File.WriteAllText(modSrc, "v1");
            File.WriteAllText(compSrc, "v1");

            OarxLiveSlot.SyncDirectory(BuildDir, new[] { "Mod.dbx" });

            string liveDir = OarxLiveSlot.LiveDirFor(BuildDir);
            string liveMod = Path.Combine(liveDir, "Mod.dbx");
            string liveComp = Path.Combine(liveDir, "PinnedCompanion.dll");

            // Update both in build dir; hold an exclusive lock on the pinned companion in .live.
            File.WriteAllText(modSrc, "v2-mod");
            File.WriteAllText(compSrc, "v2-comp");
            using (new FileStream(liveComp, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var sync = OarxLiveSlot.SyncDirectory(BuildDir, new[] { "Mod.dbx" });
                Assert.Equal(1, sync.CopiedFiles);
                Assert.Equal(new[] { "PinnedCompanion.dll" }, sync.SkippedLockedCompanions);
                Assert.Equal("v2-mod", File.ReadAllText(liveMod));
            }

            // Now hold a lock on the required module in .live — SyncDirectory must throw.
            File.WriteAllText(modSrc, "v3-mod");
            using (new FileStream(liveMod, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Throws<IOException>(() =>
                    OarxLiveSlot.SyncDirectory(BuildDir, new[] { "Mod.dbx" }));
            }
        }
    }
}
