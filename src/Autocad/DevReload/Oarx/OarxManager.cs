using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

#if BRICSCAD
using Bricscad.ApplicationServices;
using Bricscad.Internal;
using Teigha.Runtime;
#else
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Internal;
using Autodesk.AutoCAD.Runtime;
#endif

using DevReload.Core;
using DevReload.Diagnostics;
using DevReload.Hud;

using Exception = System.Exception;

namespace DevReload.Oarx
{
    /// <summary>Outcome of one OARX lifecycle operation.</summary>
    public record OarxActionResult(
        string Name,
        bool Success,
        bool Loaded,
        string Message,
        IReadOnlyList<string>? Modules = null,
        string? BuildLog = null);

    /// <summary>One module inside an OARX group, projected for callers outside
    /// the Oarx module.</summary>
    /// <remarks><see cref="TargetPath"/> and <see cref="ModuleFileName"/> are null
    /// until MSBuild has been asked where the module lands. There is no guessed
    /// default — a wrong output directory is the exact wrong-but-plausible failure
    /// this design refuses to have (research F7).</remarks>
    public sealed record OarxModuleInfo(
        string ProjectFilePath,
        string ProjectName,
        string? TargetPath,
        string? ModuleFileName,
        bool Loaded);

    /// <summary>One profile of an OARX group, as configured. Paths are as stored:
    /// module projects relative to <see cref="WorktreePath"/>, companions and the
    /// build folder absolute or relative to it (an empty build folder = the
    /// projects' own output folders).</summary>
    public sealed record OarxProfileInfo(
        string Name,
        string WorktreePath,
        bool FolderExists,
        bool Active,
        IReadOnlyList<string> ProjectFilePaths,
        IReadOnlyList<string> MsBuildProperties,
        string BuildFolder,
        IReadOnlyList<string> PreloadNativeModules,
        IReadOnlyList<string> PreloadManagedAssemblies,
        IReadOnlyList<string> PostloadManagedAssemblies);

    /// <summary>One OARX group's registration and live state.</summary>
    /// <remarks><see cref="Loaded"/> is the state of the group AS A WHOLE. A cycle
    /// that died part-way sets <see cref="PartiallyLoaded"/> instead, which is a
    /// different thing and must not read as loaded.
    /// <para><see cref="Modules"/> and <see cref="LiveProfile"/> describe what is
    /// registered live; <see cref="Profiles"/> and <see cref="ActiveProfile"/> the
    /// configuration as last saved. They differ exactly while
    /// <see cref="ConfigPending"/> — a change staged against a loaded group.</para></remarks>
    public sealed record OarxPluginInfo(
        string Name,
        bool Loaded,
        bool PartiallyLoaded,
        string BuildConfiguration,
        string Solution,
        string ActiveProfile,
        string LiveProfile,
        string LiveWorktreePath,
        bool ConfigPending,
        string? Problem,
        IReadOnlyList<OarxModuleInfo> Modules,
        IReadOnlyList<OarxProfileInfo> Profiles);

    /// <summary>
    /// The OARX plugin lifecycle: registry, build, load, unload, reload.
    /// </summary>
    /// <remarks>
    /// Deliberately a sibling of <see cref="PluginManager"/> rather than an
    /// extension of it. The two lifecycles share a shape (Load / Reload / Unload
    /// / BuildOnly over a named registration) and nothing else:
    ///
    /// <para>The .NET path stream-loads assembly BYTES into a collectible ALC, so
    /// the file is never locked and a build can happen while the old plugin is
    /// still running — build first, then swap, and a failed build costs nothing.</para>
    ///
    /// <para>A native module is MAPPED from its file, so the file is locked for as
    /// long as it is loaded. The order is forced the other way — unload, verify,
    /// build, load — and a failed build therefore leaves the session with nothing
    /// loaded. That is not a defect to hide; it is reported loudly instead.</para>
    /// </remarks>
    internal static class OarxManager
    {
        private const string Platform = "x64";

        private static readonly Dictionary<string, OarxRegistration> _plugins =
            new(StringComparer.OrdinalIgnoreCase);

        public static event Action<string>? Registered;
        public static event Action<string>? Unregistered;
        public static event Action<string>? StateChanged;

        /// <summary>Raised when a sidelined background build finishes (ready to
        /// load, or failed). Arguments: (groupName, success, summary).</summary>
        public static event Action<string, bool, string>? BuildNotified;

        /// <summary>Live/recent off-thread operation status per group, projected onto
        /// the OARX palette card's non-blocking spinner and hover tooltip.</summary>
        public static OperationTracker Activity { get; } = new();

        /// <summary>Metadata for a freshly built OARX group waiting for the user to
        /// save drawings and click Apply &amp; Load.</summary>
        public sealed record ReadyBuildInfo(
            string Summary,
            DateTimeOffset BuiltUtc,
            string? LogPath,
            IReadOnlyList<string> OutputPaths);

        private static readonly ConcurrentDictionary<string, ReadyBuildInfo> _readyBuilds =
            new(StringComparer.OrdinalIgnoreCase);

        public static ReadyBuildInfo? GetReadyBuild(string name) =>
            _readyBuilds.TryGetValue(name, out var info) ? info : null;

        public static void ClearReadyBuild(string name)
        {
            if (_readyBuilds.TryRemove(name, out _))
                StateChanged?.Invoke(name);
        }

        // ── Registry ──────────────────────────────────────────────────

        public static void Add(OarxRegistration reg)
        {
            _plugins[reg.Name] = reg;
            Registered?.Invoke(reg.Name);
        }

        public static bool IsRegistered(string name) => _plugins.ContainsKey(name);

        public static bool IsLoaded(string name) =>
            _plugins.TryGetValue(name, out var reg) && reg.IsLoaded;

        public static IReadOnlyList<string> GetRegisteredNames() => _plugins.Keys.ToList();

        /// <summary>Every registered group with its live state. The single source
        /// of truth for registration + load status, mirroring
        /// <c>PluginManager.ListPluginSnapshots</c>.</summary>
        public static IReadOnlyList<OarxPluginInfo> ListSnapshots() =>
            _plugins.Values.Select(SnapshotOf).ToList();

        private static OarxPluginInfo SnapshotOf(OarxRegistration reg)
        {
            var entry = reg.PendingEntry ?? reg.Source;
            return new(
                Name: reg.Name,
                Loaded: reg.IsLoaded,
                PartiallyLoaded: reg.IsPartiallyLoaded,
                BuildConfiguration: reg.BuildConfiguration,
                Solution: entry.Solution,
                ActiveProfile: entry.ActiveProfile,
                LiveProfile: reg.ProfileName,
                LiveWorktreePath: reg.WorktreePath,
                ConfigPending: reg.PendingEntry != null,
                Problem: reg.Problem,
                Modules: reg.Modules.Select(m => new OarxModuleInfo(
                    ProjectFilePath: m.ProjectFilePath,
                    ProjectName: m.ProjectName,
                    TargetPath: m.TargetPath,
                    ModuleFileName: m.ModuleFileName,
                    Loaded: m.IsLoaded)).ToList(),
                Profiles: entry.Profiles.Select(p => new OarxProfileInfo(
                    Name: p.Name,
                    WorktreePath: p.WorktreePath,
                    FolderExists: p.FolderExists,
                    Active: p.Name.Equals(entry.ActiveProfile, StringComparison.OrdinalIgnoreCase),
                    ProjectFilePaths: p.ProjectFilePaths.ToList(),
                    MsBuildProperties: p.MsBuildProperties.ToList(),
                    BuildFolder: p.BuildFolder,
                    PreloadNativeModules: p.PreloadNativeModules.ToList(),
                    PreloadManagedAssemblies: p.PreloadManagedAssemblies.ToList(),
                    PostloadManagedAssemblies: p.PostloadManagedAssemblies.ToList())).ToList());
        }

        /// <summary>The group's configuration as last saved — the staged entry
        /// while one is pending, otherwise the one the registration was built
        /// from. What the palette card shows.</summary>
        public static OarxPluginEntry? GetEntry(string name) =>
            _plugins.TryGetValue(name, out var reg) ? reg.PendingEntry ?? reg.Source : null;

        /// <summary>A short note for a group with a staged change, or null.</summary>
        public static string? DescribePending(string name)
        {
            if (!_plugins.TryGetValue(name, out var reg) || reg.PendingEntry == null) return null;
            return reg.PendingEntry.ActiveProfile.Equals(reg.ProfileName, StringComparison.OrdinalIgnoreCase)
                ? "config change staged"
                : $"switch to '{reg.PendingEntry.ActiveProfile}' staged";
        }


        internal static bool TryGet(string name, out OarxRegistration reg) =>
            _plugins.TryGetValue(name, out reg!);

        public static bool UnregisterInMemory(string name)
        {
            if (!_plugins.TryGetValue(name, out var reg)) return false;
            // Category A. Reported and collected rather than discarded: a module
            // that fails to unmap keeps its .arx file locked, which is exactly the
            // failure worth knowing about. Rethrown after the registration is
            // cleaned up, so the in-memory state stays consistent either way.
            var failures = new List<Exception>();
            DevReloadDiagnostics.Step(failures, $"{name}: UnloadModules",
                () => UnloadModules(reg, NullReloadProgress.Instance));
            foreach (var (group, cmd, _) in reg.LoaderCommands)
                Utils.RemoveCommand(group, cmd);
            reg.LoaderCommands.Clear();
            _readyBuilds.TryRemove(name, out _);
            _plugins.Remove(name);
            Unregistered?.Invoke(name);
            DevReloadDiagnostics.ThrowIfAny($"OarxManager.UnregisterInMemory({name})", failures);
            return true;
        }

        // ── Config edits ──────────────────────────────────────────────

        /// <summary>True when the live registration was built from an entry
        /// equal to <paramref name="entry"/> — the diff a config resync needs.
        /// Serialize-compare: cheap, and it cannot drift from the entry shape.</summary>
        public static bool MatchesSource(string name, OarxPluginEntry entry) =>
            _plugins.TryGetValue(name, out var reg) &&
            System.Text.Json.JsonSerializer.Serialize(reg.Source) ==
            System.Text.Json.JsonSerializer.Serialize(entry);

        public static bool HasPendingConfig(string name) =>
            _plugins.TryGetValue(name, out var reg) && reg.PendingEntry != null;

        /// <summary>Stage a changed on-disk entry against a group whose modules
        /// are currently mapped. Applied by the next Load/Reload; the running
        /// registration is never yanked out from under loaded modules.</summary>
        internal static void StagePendingEntry(string name, OarxPluginEntry entry)
        {
            if (!_plugins.TryGetValue(name, out var reg)) return;
            reg.PendingEntry = entry;
            StateChanged?.Invoke(name);
        }

        /// <summary>
        /// Take a freshly saved config entry live.
        /// </summary>
        /// <remarks>
        /// The group's own fields (configuration, prefix) always apply now. What
        /// the active profile resolves to applies now too, UNLESS its module list
        /// changed on a group with mapped modules — a mapped module can't be
        /// swapped under itself — in which case the whole entry is staged and the
        /// next load/reload applies it. Switching profile is exactly such a
        /// change whenever the other profile builds from another folder.
        /// </remarks>
        internal static OarxActionResult ApplyEntry(OarxPluginEntry entry, bool prefixChanged)
        {
            if (!_plugins.TryGetValue(entry.Name, out var reg))
                return new OarxActionResult(entry.Name, true, false,
                    "updated plugins.json (group is not registered live)");

            var fresh = OarxConfigLoader.BuildRegistration(entry);
            bool modulesChanged = !reg.Modules.Select(m => m.ProjectFilePath)
                .SequenceEqual(fresh.Modules.Select(m => m.ProjectFilePath),
                    StringComparer.OrdinalIgnoreCase);

            if (modulesChanged && (reg.IsLoaded || reg.IsPartiallyLoaded))
            {
                PatchGroupFields(reg, entry, prefixChanged);
                reg.PendingEntry = entry;
                StateChanged?.Invoke(entry.Name);
                return new OarxActionResult(entry.Name, true, reg.IsLoaded,
                    "saved — the group is loaded, so the new module set applies at the next " +
                    "load/reload (the current modules stay mapped until then)");
            }

            if (modulesChanged)
            {
                SwapRegistration(reg, entry);
                return new OarxActionResult(entry.Name, true, false, "saved");
            }

            PatchGroupFields(reg, entry, prefixChanged);
            PatchProfileFields(reg, fresh);
            reg.Source = entry;
            reg.PendingEntry = null;
            StateChanged?.Invoke(entry.Name);
            return new OarxActionResult(entry.Name, true, reg.IsLoaded,
                reg.IsLoaded
                    ? "saved — properties apply at the next build, companions at the next load"
                    : "saved");
        }

        private static void PatchGroupFields(
            OarxRegistration reg, OarxPluginEntry entry, bool prefixChanged)
        {
            reg.BuildConfiguration = entry.BuildConfiguration;
            if (!prefixChanged) return;

            foreach (var (group, cmd, _) in reg.LoaderCommands)
                Utils.RemoveCommand(group, cmd);
            reg.LoaderCommands.Clear();
            RegisterLoaderCommands(entry.Name, entry.CommandPrefix ?? entry.Name);
        }

        /// <remarks>
        /// Only reached when the module projects are unchanged, and deliberately
        /// does NOT invalidate the modules' resolved TargetPaths. The dynamic
        /// linker keys a loaded module on its FILE NAME (research F6), so the
        /// group's loaded state stays readable, and the next Load/Reload
        /// re-resolves the paths anyway.
        /// </remarks>
        private static void PatchProfileFields(OarxRegistration reg, OarxRegistration fresh)
        {
            reg.ProfileName = fresh.ProfileName;
            reg.WorktreePath = fresh.WorktreePath;
            reg.SolutionFilePath = fresh.SolutionFilePath;
            reg.Problem = fresh.Problem;
            reg.MsBuildProperties.Clear();
            reg.MsBuildProperties.AddRange(fresh.MsBuildProperties);
            reg.BuildFolder = fresh.BuildFolder;
            reg.PreloadNativeModules.Clear();
            reg.PreloadNativeModules.AddRange(fresh.PreloadNativeModules);
            reg.PreloadManagedAssemblies.Clear();
            reg.PreloadManagedAssemblies.AddRange(fresh.PreloadManagedAssemblies);
            reg.PostloadManagedAssemblies.Clear();
            reg.PostloadManagedAssemblies.AddRange(fresh.PostloadManagedAssemblies);
        }

        /// <summary>Replace a registration wholesale from its entry. Only legal
        /// with nothing mapped — the callers guarantee that.</summary>
        private static OarxRegistration SwapRegistration(
            OarxRegistration reg, OarxPluginEntry entry)
        {
            foreach (var (group, cmd, _) in reg.LoaderCommands)
                Utils.RemoveCommand(group, cmd);
            reg.LoaderCommands.Clear();

            var fresh = OarxConfigLoader.BuildRegistration(entry);
            _plugins[entry.Name] = fresh;
            RegisterLoaderCommands(entry.Name, entry.CommandPrefix ?? entry.Name);
            StateChanged?.Invoke(entry.Name);
            return fresh;
        }

        /// <summary>Apply a staged config entry once the group's modules are
        /// out. Returns the registration the cycle must continue with.</summary>
        private static OarxRegistration ConsumePending(
            OarxRegistration reg, IReloadProgress ui)
        {
            if (reg.PendingEntry == null) return reg;
            ui.Line("applying the config change that was staged while the group was loaded");
            return SwapRegistration(reg, reg.PendingEntry);
        }

        // ── Lifecycle ─────────────────────────────────────────────────

        /// <summary>Load the group as it currently sits on disk, building only
        /// the modules whose output is missing.</summary>
        public static OarxActionResult Load(string name, IReloadProgress? progress = null)
        {
            if (!_plugins.TryGetValue(name, out var reg))
                return new OarxActionResult(name, false, false, "not registered");

            var ui = progress ?? DefaultProgress();
            ui.Begin($"{name}: load", Cycle);

            try
            {
                if (reg.IsLoaded)
                {
                    // The modules may be resident without this group having run —
                    // the dynamic linker keys on FILE NAME, so a demand-loaded
                    // copy from another directory reads as "loaded" here. The
                    // companions are idempotent, so deliver them regardless: a
                    // load command's contract is "the whole stack is up", not
                    // "the native half happened to be".
                    RunPreloads(reg, ui);
                    RunPostloads(reg, ui);
                    ui.Finish("already loaded", true);
                    return Result(reg, true, reg.PendingEntry == null
                        ? "already loaded (companions ensured)"
                        : "already loaded (companions ensured); a staged config " +
                          "change applies at the next reload");
                }

                // A staged config edit applies now — the group is not (fully)
                // loaded, so the module list is free to change. A partial load
                // is emptied first so no old module stays mapped unmanaged.
                if (reg.PendingEntry != null)
                {
                    if (reg.IsPartiallyLoaded)
                    {
                        ui.Step(ReloadStep.Unload);
                        ui.Line("clearing a partially-loaded group");
                        UnloadModules(reg, ui);
                    }
                    reg = ConsumePending(reg, ui);
                }

                ui.Step(ReloadStep.Preflight);
                var resolve = ResolveTargets(reg, ui);
                if (resolve != null) { ui.Finish(resolve, false); return Result(reg, false, resolve); }

                // A partially-loaded group (a previous cycle died mid-way) must be
                // emptied before loading, or the load order is not what it claims.
                if (reg.IsPartiallyLoaded)
                {
                    ui.Step(ReloadStep.Unload);
                    ui.Line("clearing a partially-loaded group");
                    UnloadModules(reg, ui);
                }

                var missing = reg.Modules.Where(m => !File.Exists(m.TargetPath!)).ToList();
                if (missing.Count > 0)
                {
                    ui.Step(ReloadStep.Build);
                    ui.Line($"{missing.Count} module(s) not built yet");
                    var build = BuildModules(reg, ui);
                    if (build != null) { ui.Finish(build.Value.Message, false); return Result(reg, false, build.Value.Message, build.Value.Log); }
                }

                ui.Step(ReloadStep.Load);
                SyncAndLoad(reg, ui);
                ui.Finish("loaded", true);
                return Result(reg, true, "loaded");
            }
            catch (Exception ex)
            {
                ui.Finish(ex.Message, false);
                return Result(reg, false, ex.Message);
            }
        }

        /// <summary>
        /// The dev loop: unload the whole group, prove every output is writable,
        /// rebuild, load again.
        /// </summary>
        public static OarxActionResult Reload(
            string name, IReloadProgress? progress = null,
            ModifiedDrawings modifiedDrawings = ModifiedDrawings.Refuse)
        {
            if (!_plugins.TryGetValue(name, out var reg))
                return new OarxActionResult(name, false, false, "not registered");

            var ui = progress ?? DefaultProgress();
            ui.Begin($"{name}: reload", Cycle);

            var timer = new PhaseTimer();
            OarxDrawingCycle? drawings = null;
            // Reopened once, on every way out: before the verdict when the cycle
            // completes, from the finally on an early return or a throw.
            void Reopen()
            {
                if (drawings == null) return;
                var swReopen = timer.StartPhase();
                drawings.Reopen(ui);
                drawings = null;
                timer.Record("reopen", swReopen);
            }

            try
            {
                var swPre = timer.StartPhase();
                ui.Step(ReloadStep.Preflight);
                // If a pending config change is staged and existing modules already
                // have resolved paths, skip re-querying MSBuild for the old modules
                // that are about to be unloaded anyway.
                if (reg.PendingEntry == null || reg.Modules.Any(m => m.TargetPath == null))
                {
                    var resolve = ResolveTargets(reg, ui);
                    if (resolve != null) { ui.Finish(resolve, false); return Result(reg, false, resolve); }
                }
                WarnAboutOtherHosts(ui);
                timer.Record("preflight", swPre);

                var swUnload = timer.StartPhase();
                // BricsCAD will not unload a module under its live objects, so the
                // drawings come out first and go back in after the load. A no-op on
                // AutoCAD (OarxDrawingCycle).
                drawings = OarxDrawingCycle.Close(modifiedDrawings, ui, out string? refusal);
                if (drawings == null)
                {
                    ui.Finish("unsaved drawings", false);
                    return Result(reg, false, refusal!);
                }

                ui.Step(ReloadStep.Unload);
                UnloadModules(reg, ui);

                // With the OLD module set out, a staged config edit can land.
                // The new module list needs its own target resolution before
                // the writability check below can speak about it.
                if (reg.PendingEntry != null)
                {
                    reg = ConsumePending(reg, ui);
                    var reResolve = ResolveTargets(reg, ui);
                    if (reResolve != null) { ui.Finish(reResolve, false); return Result(reg, false, reResolve); }
                }

                // The unload said it succeeded. This is where that is checked
                // against the only authority that matters — whether the linker
                // could actually rewrite the file.
                ui.Step(ReloadStep.Verify);
                var locked = reg.Modules
                    .Where(m => !OarxModuleHost.IsFileWritable(m.TargetPath!))
                    .ToList();
                if (locked.Count > 0)
                {
                    string why = string.Join(" ",
                        locked.Select(m => OarxModuleHost.DescribeStillLocked(m.TargetPath!)));
                    string msg =
                        "ABORTED after unload — the build would fail with LNK1168. " + why +
                        " Nothing was rebuilt; the modules are UNLOADED.";
                    ui.Line(msg);
                    ui.Finish("still locked after unload", false);
                    return Result(reg, false, msg);
                }
                ui.Line("all module files are writable");
                timer.Record("unload", swUnload);

                var swBuild = timer.StartPhase();
                ui.Step(ReloadStep.Build);
                var build = BuildModules(reg, ui);
                timer.Record("build", swBuild);
                if (build != null)
                {
                    string msg = build.Value.Message +
                        " The modules remain UNLOADED — a native module is mapped from its " +
                        "file, so it had to be unloaded before the linker could rewrite it.";
                    ui.Finish("build failed", false);
                    return Result(reg, false, msg, build.Value.Log);
                }

                var swLoad = timer.StartPhase();
                ui.Step(ReloadStep.Load);
                SyncAndLoad(reg, ui);
                timer.Record("load", swLoad);
                Reopen();
                string summary = timer.Format("reloaded");
                ui.Finish(summary, true);
                DevReloadDiagnostics.Info($"OARX {reg.Name}: {summary}");
                return Result(reg, true, summary);
            }
            catch (Exception ex)
            {
                ui.Finish(ex.Message, false);
                return Result(reg, false, ex.Message);
            }
            finally
            {
                // On a failed cycle the group is unloaded, so the drawings reopen
                // with stand-ins for its objects; the next reload closes them again.
                Reopen();
            }
        }

        public static OarxActionResult Unload(
            string name, IReloadProgress? progress = null,
            ModifiedDrawings modifiedDrawings = ModifiedDrawings.Refuse)
        {
            if (!_plugins.TryGetValue(name, out var reg))
                return new OarxActionResult(name, false, false, "not registered");

            var ui = progress ?? DefaultProgress();
            try
            {
                if (!reg.IsLoaded && !reg.IsPartiallyLoaded)
                    return Result(reg, true, "not loaded");

                ui.Begin($"{name}: unload", Cycle);

                // BricsCAD: the drawings holding the module's objects must close
                // first (OarxDrawingCycle). They are NOT reopened: with the module
                // gone they would only show stand-ins, which a later load would not
                // turn back.
                var drawings = OarxDrawingCycle.Close(modifiedDrawings, ui, out string? refusal);
                if (drawings == null)
                {
                    ui.Finish("unsaved drawings", false);
                    return Result(reg, false, refusal!);
                }

                ui.Step(ReloadStep.Unload);
                UnloadModules(reg, ui);
                ui.Finish("unloaded", true);
                string closed = drawings.Closed.Count == 0
                    ? string.Empty
                    : " Closed, and not reopened: " + string.Join(", ", drawings.Closed) + ".";
                return Result(reg, true, "unloaded." + closed);
            }
            catch (Exception ex)
            {
                ui.Finish(ex.Message, false);
                return Result(reg, false, ex.Message);
            }
        }

        /// <summary>Build without loading. Only possible while the group is
        /// unloaded — the outputs are locked otherwise.</summary>
        public static OarxActionResult BuildOnly(string name, IReloadProgress? progress = null)
        {
            if (!_plugins.TryGetValue(name, out var reg))
                return new OarxActionResult(name, false, false, "not registered");

            var ui = progress ?? DefaultProgress();
            ui.Begin($"{name}: build", Cycle);
            try
            {
                ui.Step(ReloadStep.Preflight);
                var resolve = ResolveTargets(reg, ui);
                if (resolve != null) { ui.Finish(resolve, false); return Result(reg, false, resolve); }

                if (reg.Modules.Any(m => m.IsLoaded))
                {
                    const string msg =
                        "cannot build while the group is loaded — a native module's file is " +
                        "locked while it is mapped. Unload it first, or use Reload.";
                    ui.Finish("loaded; build refused", false);
                    return Result(reg, false, msg);
                }

                ui.Step(ReloadStep.Build);
                var build = BuildModules(reg, ui);
                if (build != null) { ui.Finish("build failed", false); return Result(reg, false, build.Value.Message, build.Value.Log); }

                ui.Finish("built", true);
                return Result(reg, true, "built (not loaded)");
            }
            catch (Exception ex)
            {
                ui.Finish(ex.Message, false);
                return Result(reg, false, ex.Message);
            }
        }

        public static OarxActionResult UnloadAll()
        {
            int n = 0;
            // Category A. One group failing to unmap must not stop the others
            // from being unmapped, but it must not vanish either — a still-mapped
            // .arx keeps its file locked for whatever runs next.
            var failures = new List<Exception>();
            foreach (var reg in _plugins.Values)
            {
                if (!reg.Modules.Any(m => m.IsLoaded)) continue;
                int before = failures.Count;
                DevReloadDiagnostics.Step(failures, $"{reg.Name}: UnloadModules",
                    () => UnloadModules(reg, NullReloadProgress.Instance));
                // Only count groups that actually came out.
                if (failures.Count == before) n++;
            }
            DevReloadDiagnostics.ThrowIfAny("OarxManager.UnloadAll", failures);
            return new OarxActionResult("*", true, false, $"unloaded {n} OARX group(s)");
        }

        // ── Off-thread (non-blocking) lifecycle ───────────────────────

        private sealed record OarxTargetQuerySpec(
            string Name,
            string ProfileName,
            string WorktreePath,
            string SolutionDirectory,
            string BuildConfiguration,
            string? BuildFolder,
            string? Problem,
            IReadOnlyList<string> EffectiveProperties,
            IReadOnlyList<(string ProjectFilePath, string ProjectName, string? ExistingTargetPath)> Modules);

        private sealed record OarxBuildInputs(
            string Name,
            string BuildConfiguration,
            string SolutionDirectory,
            string? BuildFolder,
            IReadOnlyList<string> EffectiveProperties,
            IReadOnlyList<string> ProjectFilePaths,
            IReadOnlyList<string> TargetPaths);

        private static OarxTargetQuerySpec SnapshotQuerySpec(OarxRegistration reg) =>
            new(
                Name: reg.Name,
                ProfileName: reg.ProfileName,
                WorktreePath: reg.WorktreePath,
                SolutionDirectory: reg.SolutionDirectory,
                BuildConfiguration: reg.BuildConfiguration,
                BuildFolder: reg.BuildFolder,
                Problem: reg.Problem,
                EffectiveProperties: reg.EffectiveMsBuildProperties.ToList(),
                Modules: reg.Modules.Select(m => (m.ProjectFilePath, m.ProjectName, m.TargetPath)).ToList());

        /// <summary>Resolve every module's TargetPath in parallel off the main thread.
        /// Pure filesystem + MSBuild evaluation — touches no CAD APIs.</summary>
        private static (string[]? Targets, string? Error) ResolveTargetsOffThread(
            OarxTargetQuerySpec spec, Action<string>? onLine)
        {
            if (spec.Problem != null)
                return (null, spec.Problem);
            if (!Directory.Exists(spec.WorktreePath))
                return (null,
                    $"profile '{spec.ProfileName}': worktree folder not found: {spec.WorktreePath}. " +
                    "Activate another profile, or remove this one in the profiles window.");
            if (spec.Modules.Count == 0)
                return (null, $"'{spec.Name}' has no modules registered.");
            if (!Directory.Exists(spec.SolutionDirectory))
                return (null, $"solution directory does not exist: {spec.SolutionDirectory}");

            foreach (var (proj, _, _) in spec.Modules)
                if (!File.Exists(proj))
                    return (null, $"project file not found: {proj}");

            var projectPaths = spec.Modules.Select(m => m.ProjectFilePath).ToList();
            string?[] resolved = BuildService.QueryMsBuildPropertyBatch(
                projectPaths, "TargetPath", spec.BuildConfiguration, Platform,
                spec.SolutionDirectory, spec.EffectiveProperties);

            var targets = new string[spec.Modules.Count];
            for (int i = 0; i < spec.Modules.Count; i++)
            {
                string? target = resolved[i];
                string projName = spec.Modules[i].ProjectName;
                if (string.IsNullOrEmpty(target))
                    return (null,
                        $"MSBuild could not resolve TargetPath for '{projName}' " +
                        $"({spec.BuildConfiguration}|{Platform}). " +
                        "Check the configuration exists and the project evaluates.");

                string? outside = OarxBuildFolder.CheckInside(spec.BuildFolder, projName, target!);
                if (outside != null) return (null, outside);

                // Validate extension (.arx / .dbx / .crx).
                _ = OarxModule.KindOf(target!);
                targets[i] = target!;
                onLine?.Invoke($"{projName} -> {Path.GetFileName(target!)}");
            }
            return (targets, null);
        }

        /// <summary>
        /// Build an OARX group completely off-thread into its persistent build
        /// folder while CAD keeps drawings open and runs out of the frozen
        /// <c>.live</c> folder. When finished, marks the group Ready to Load and
        /// notifies the user so they can save their drawing and swap in ~2 seconds.
        /// </summary>
        public static async Task<OarxActionResult> StageBuildAsync(
            string name, CancellationToken ct = default)
        {
            if (!Activity.TryBegin(name, "Build", "Resolving outputs...", out var op))
                return new OarxActionResult(
                    name, false, IsLoaded(name), $"'{name}' already has an operation in progress.");

            using var linked = CadMainThread.LinkShutdown(ct);
            var token = linked.Token;
            var timer = new PhaseTimer();

            try
            {
                // Phase 1 (Main thread — instant): snapshot what will be built (pending profile if staged).
                var snap = await CadMainThread.RunWhenIdleAsync(() =>
                {
                    if (!_plugins.TryGetValue(name, out var reg))
                        return ((OarxTargetQuerySpec?)null, false);
                    var buildReg = reg.PendingEntry != null
                        ? OarxConfigLoader.BuildRegistration(reg.PendingEntry)
                        : reg;
                    return (SnapshotQuerySpec(buildReg), true);
                }, token).ConfigureAwait(false);

                if (!snap.Item2 || snap.Item1 == null)
                {
                    op.Complete(false, "not registered");
                    return new OarxActionResult(name, false, false, "not registered");
                }

                var spec = snap.Item1;

                // Phase 2 (Off-thread): resolve TargetPaths in parallel.
                var swPre = timer.StartPhase();
                var (targets, resolveErr) = await Task.Run(
                    () => ResolveTargetsOffThread(spec, op.AddLine), token).ConfigureAwait(false);
                timer.Record("preflight", swPre);

                if (resolveErr != null || targets == null)
                {
                    string err = resolveErr ?? "failed to resolve outputs";
                    op.Complete(false, err);
                    CadMainThread.PostEditorMessage($"\n[OARX] {name}: {err}");
                    BuildNotified?.Invoke(name, false, err);
                    return new OarxActionResult(name, false, IsLoaded(name), err);
                }

                // CAD loads from the sibling .live copy, so the build folder is
                // normally completely unlocked. If a target in the build folder IS
                // locked (e.g., loaded directly from the build folder outside DevReload,
                // or held by another host), say so clearly before compiling.
                var locked = targets.Where(t => !OarxModuleHost.IsFileWritable(t)).ToList();
                if (locked.Count > 0)
                {
                    string why = string.Join(" ", locked.Select(OarxModuleHost.DescribeStillLocked));
                    string err =
                        $"Build folder is locked ({why}) Unload once so DevReload can load from " +
                        $"{OarxLiveSlot.LiveSuffix}, or close the other host holding the build folder.";
                    op.Complete(false, err);
                    CadMainThread.PostEditorMessage($"\n[OARX] {name}: {err}");
                    BuildNotified?.Invoke(name, false, err);
                    return new OarxActionResult(name, false, IsLoaded(name), err);
                }

                // Phase 3 (Off-thread — long compile): CAD stays 100% free on its frozen .live copy!
                op.SetPhase("Building...");
                var swBuild = timer.StartPhase();
                var projectPaths = spec.Modules.Select(m => m.ProjectFilePath).ToList();
                GroupBuildResult buildResult = await Task.Run(() =>
                    BuildService.BuildProjects(
                        projectPaths, spec.BuildConfiguration, Platform,
                        progress: null, solutionDir: spec.SolutionDirectory,
                        runner: new StreamingBuildProcessRunner(op.AddLine, token),
                        extraProperties: spec.EffectiveProperties,
                        preResolvedTargetPaths: targets),
                    token).ConfigureAwait(false);
                timer.Record("build", swBuild);

                string? logPath = BuildService.WriteBuildLog(
                    spec.Name,
                    buildResult.Log,
                    $"OARX {spec.Name} background build ({spec.BuildConfiguration}|{Platform}) — {(buildResult.Success ? "SUCCEEDED" : "FAILED")} in {swBuild.Elapsed.TotalSeconds:0.0}s");

                if (!buildResult.Success)
                {
                    string where = buildResult.FailedProjects.Count > 0
                        ? string.Join(", ", buildResult.FailedProjects.Select(p => $"'{p}'"))
                        : $"group '{spec.Name}'";
                    string headline = timer.Format($"build FAILED in {where} ({buildResult.Errors} error(s))");
                    op.Complete(false, FormatFailureTooltipSummary(headline, buildResult.Log), logPath);
                    DevReloadDiagnostics.Info($"OARX {spec.Name}: {headline}" + (logPath != null ? $" (log: {logPath})" : ""));
                    CadMainThread.PostEditorMessage($"\n[OARX] {spec.Name}: {headline} (existing modules remain loaded).");
                    BuildNotified?.Invoke(spec.Name, false, headline);
                    return new OarxActionResult(name, false, IsLoaded(name), headline, null, buildResult.Log);
                }

                // Validate outputs inside BuildFolder.
                var outputs = new List<string>(targets.Length);
                for (int i = 0; i < projectPaths.Count; i++)
                {
                    string projName = Path.GetFileNameWithoutExtension(projectPaths[i]);
                    string? output = buildResult.OutputPaths[i];
                    if (output == null)
                    {
                        string msg = $"the build succeeded but MSBuild reported no output for '{projName}'.";
                        op.Complete(false, msg, logPath);
                        BuildNotified?.Invoke(spec.Name, false, msg);
                        return new OarxActionResult(name, false, IsLoaded(name), msg, null, buildResult.Log);
                    }
                    string? outside = OarxBuildFolder.CheckInside(spec.BuildFolder, projName, output);
                    if (outside != null)
                    {
                        op.Complete(false, outside, logPath);
                        BuildNotified?.Invoke(spec.Name, false, outside);
                        return new OarxActionResult(name, false, IsLoaded(name), outside, null, buildResult.Log);
                    }
                    outputs.Add(output);
                }

                string summary = timer.Format("built");
                _readyBuilds[name] = new ReadyBuildInfo(summary, DateTimeOffset.UtcNow, logPath, outputs);
                op.Complete(true, $"Ready to load — {summary}", logPath);
                DevReloadDiagnostics.Info($"OARX {spec.Name}: READY TO LOAD ({summary})" + (logPath != null ? $" (log: {logPath})" : ""));
                CadMainThread.PostEditorMessage(
                    $"\n[OARX] {spec.Name}: READY TO LOAD ({summary}) — save your drawing and click 'Apply & Load' in DevReload.");
                StateChanged?.Invoke(name);
                BuildNotified?.Invoke(spec.Name, true, summary);
                return new OarxActionResult(name, true, IsLoaded(name), $"ready to load ({summary})",
                    spec.Modules.Select(m => m.ProjectName).ToList());
            }
            catch (OperationCanceledException)
            {
                op.Complete(false, "cancelled");
                CadMainThread.PostEditorMessage($"\n[OARX] {name}: build cancelled.");
                return new OarxActionResult(name, false, IsLoaded(name), "cancelled");
            }
            catch (Exception ex)
            {
                DevReloadDiagnostics.Report($"OarxManager.StageBuildAsync({name})", ex);
                op.Complete(false, ex.Message);
                CadMainThread.PostEditorMessage($"\n[OARX] {name}: FAILED — {ex.Message}");
                BuildNotified?.Invoke(name, false, ex.Message);
                return new OarxActionResult(name, false, IsLoaded(name), ex.Message);
            }
            finally
            {
                op.Dispose();
            }
        }

        /// <summary>
        /// Swap in a freshly compiled build that was staged by <see cref="StageBuildAsync"/>:
        /// close drawings (refusing cleanly if any are unsaved, preserving ready state),
        /// unload old modules, incrementally sync changed runtime files into <c>.live</c>,
        /// load from <c>.live</c>, and reopen drawings — typically ~1–3 seconds with zero
        /// compilation.
        /// </summary>
        public static async Task<OarxActionResult> ApplyReadyBuildAsync(
            string name,
            ModifiedDrawings modifiedDrawings = ModifiedDrawings.Refuse,
            CancellationToken ct = default)
        {
            if (!_readyBuilds.TryGetValue(name, out var ready))
                return new OarxActionResult(name, false, IsLoaded(name), "no staged build ready to load");

            if (!Activity.TryBegin(name, "Apply", "Waiting for CAD idle...", out var op))
                return new OarxActionResult(
                    name, false, IsLoaded(name), $"'{name}' already has an operation in progress.");

            using var linked = CadMainThread.LinkShutdown(ct);
            var timer = new PhaseTimer();
            var progress = new ActivityProgressAdapter(op);

            try
            {
                return await CadMainThread.RunWhenIdleAsync(() =>
                {
                    if (!_plugins.TryGetValue(name, out var reg))
                    {
                        op.Complete(false, "not registered");
                        return new OarxActionResult(name, false, false, "not registered");
                    }

                    OarxDrawingCycle? drawings = null;
                    void Reopen()
                    {
                        if (drawings == null) return;
                        op.SetPhase("Reopening drawings...");
                        var swReopen = timer.StartPhase();
                        var toReopen = drawings;
                        drawings = null;
                        toReopen.Reopen(progress);
                        timer.Record("reopen", swReopen);
                    }

                    try
                    {
                        var swUnload = timer.StartPhase();
                        if (reg.IsLoaded || reg.IsPartiallyLoaded)
                        {
                            op.SetPhase("Closing drawings & unloading...");
                            drawings = OarxDrawingCycle.Close(modifiedDrawings, progress, out string? refusal);
                            if (drawings == null)
                            {
                                // Keep _readyBuilds[name] intact so the user can Ctrl+S
                                // and click Apply & Load again without rebuilding!
                                op.Complete(false, refusal!);
                                WriteEditor($"\n[OARX] {name}: {refusal}");
                                return Result(reg, false, refusal!);
                            }
                            UnloadModules(reg, progress);
                        }

                        if (reg.PendingEntry != null)
                            reg = ConsumePending(reg, progress);
                        timer.Record("unload", swUnload);

                        op.SetPhase("Syncing & loading new build...");
                        var swLoad = timer.StartPhase();
                        for (int i = 0; i < reg.Modules.Count && i < ready.OutputPaths.Count; i++)
                            reg.Modules[i].TargetPath = ready.OutputPaths[i];

                        SyncAndLoad(reg, progress);
                        timer.Record("load", swLoad);

                        Reopen();

                        _readyBuilds.TryRemove(name, out _);
                        string summary = timer.Format("loaded new build");
                        WriteEditor($"\n[OARX] {reg.Name}: {summary}");
                        DevReloadDiagnostics.Info($"OARX {reg.Name}: {summary}");
                        op.Complete(true, summary, ready.LogPath);
                        return Result(reg, true, summary);
                    }
                    catch (Exception ex)
                    {
                        Reopen();
                        DevReloadDiagnostics.Report($"OarxManager.ApplyReadyBuildAsync({name})", ex);
                        op.Complete(false, ex.Message, ready.LogPath);
                        WriteEditor($"\n[OARX] {name}: FAILED — {ex.Message}");
                        return Result(reg, false, ex.Message);
                    }
                }, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                op.Complete(false, "cancelled");
                return new OarxActionResult(name, false, IsLoaded(name), "cancelled");
            }
            finally
            {
                op.Dispose();
            }
        }

        /// <summary>
        /// Non-blocking full OARX reload (used by MCP <c>oarx_reload</c>, CLI commands,
        /// and unloaded UI Reload): when the build folder is writable (the normal case
        /// because CAD runs out of <c>.live</c>), compiles off-thread BEFORE closing
        /// drawings or unloading modules, so a failed build leaves drawings open and
        /// old modules untouched and CAD only pauses for the ~2 s unload/sync/load/reopen
        /// swap. Falls back to unload-then-build if the build folder is currently locked.
        /// </summary>
        public static async Task<OarxActionResult> ReloadAsync(
            string name,
            ModifiedDrawings modifiedDrawings = ModifiedDrawings.Refuse,
            CancellationToken ct = default)
        {
            if (!Activity.TryBegin(name, "Reload", "Resolving outputs...", out var op))
                return new OarxActionResult(
                    name, false, false, $"'{name}' already has an operation in progress.");

            using var linked = CadMainThread.LinkShutdown(ct);
            var token = linked.Token;
            var timer = new PhaseTimer();
            OarxDrawingCycle? drawings = null;
            var progress = new ActivityProgressAdapter(op);

            async Task ReopenOnMainThreadAsync()
            {
                if (drawings == null || CadMainThread.ShutdownToken.IsCancellationRequested)
                    return;
                var toReopen = drawings;
                drawings = null;
                op.SetPhase("Reopening drawings...");
                var swReopen = timer.StartPhase();
                await CadMainThread.RunWhenIdleAsync(() => toReopen.Reopen(progress), CancellationToken.None)
                    .ConfigureAwait(false);
                timer.Record("reopen", swReopen);
            }

            try
            {
                // Phase 1 (Main thread — instant): snapshot current & optional pending config.
                var snap = await CadMainThread.RunWhenIdleAsync(() =>
                {
                    if (!_plugins.TryGetValue(name, out var reg))
                        return ((OarxTargetQuerySpec?)null, (OarxTargetQuerySpec?)null, false);
                    var current = SnapshotQuerySpec(reg);
                    OarxTargetQuerySpec? pending = null;
                    if (reg.PendingEntry != null)
                        pending = SnapshotQuerySpec(OarxConfigLoader.BuildRegistration(reg.PendingEntry));
                    return (current, pending, true);
                }, token).ConfigureAwait(false);

                if (!snap.Item3 || snap.Item1 == null)
                {
                    op.Complete(false, "not registered");
                    return new OarxActionResult(name, false, false, "not registered");
                }

                // Phase 2 (Off-thread): resolve TargetPaths in parallel.
                var swPre = timer.StartPhase();
                string[]? currentTargets = null;
                string[]? pendingTargets = null;

                var preflightErr = await Task.Run(() =>
                {
                    var curSpec = snap.Item1;
                    var pendSpec = snap.Item2;

                    if (pendSpec == null || curSpec.Modules.Any(m => m.ExistingTargetPath == null))
                    {
                        var (targets, err) = ResolveTargetsOffThread(curSpec, op.AddLine);
                        if (err != null) return err;
                        currentTargets = targets;
                    }
                    else
                    {
                        currentTargets = curSpec.Modules.Select(m => m.ExistingTargetPath!).ToArray();
                    }

                    if (pendSpec != null)
                    {
                        var (targets, err) = ResolveTargetsOffThread(pendSpec, op.AddLine);
                        if (err != null) return err;
                        pendingTargets = targets;
                    }
                    return (string?)null;
                }, token).ConfigureAwait(false);

                timer.Record("preflight", swPre);

                if (preflightErr != null)
                {
                    op.Complete(false, preflightErr);
                    CadMainThread.PostEditorMessage($"\n[OARX] {name}: {preflightErr}");
                    return await CadMainThread.RunWhenIdleAsync(() =>
                        _plugins.TryGetValue(name, out var r)
                            ? Result(r, false, preflightErr)
                            : new OarxActionResult(name, false, false, preflightErr), CancellationToken.None)
                        .ConfigureAwait(false);
                }

                // Because CAD runs out of .live, the build folder is normally completely
                // writable while drawings stay open. Build BEFORE unloading whenever it is!
                var targetSpec = snap.Item2 ?? snap.Item1;
                var buildTargets = pendingTargets ?? currentTargets!;
                bool buildBeforeUnload = buildTargets.All(OarxModuleHost.IsFileWritable);

                if (buildBeforeUnload)
                {
                    op.SetPhase("Building...");
                    CadMainThread.PostEditorMessage($"\n[OARX] {name}: building in background...");

                    var swBuild = timer.StartPhase();
                    var projectPaths = targetSpec.Modules.Select(m => m.ProjectFilePath).ToList();
                    GroupBuildResult buildResult = await Task.Run(() =>
                        BuildService.BuildProjects(
                            projectPaths, targetSpec.BuildConfiguration, Platform,
                            progress: null, solutionDir: targetSpec.SolutionDirectory,
                            runner: new StreamingBuildProcessRunner(op.AddLine, token),
                            extraProperties: targetSpec.EffectiveProperties,
                            preResolvedTargetPaths: buildTargets),
                        token).ConfigureAwait(false);
                    timer.Record("build", swBuild);

                    string? logPath = BuildService.WriteBuildLog(
                        targetSpec.Name,
                        buildResult.Log,
                        $"OARX {targetSpec.Name} ({targetSpec.BuildConfiguration}|{Platform}) — {(buildResult.Success ? "SUCCEEDED" : "FAILED")} in {swBuild.Elapsed.TotalSeconds:0.0}s");

                    if (!buildResult.Success)
                    {
                        string where = buildResult.FailedProjects.Count > 0
                            ? string.Join(", ", buildResult.FailedProjects.Select(p => $"'{p}'"))
                            : $"group '{targetSpec.Name}'";
                        string headline = timer.Format($"build FAILED in {where} ({buildResult.Errors} error(s))");
                        string fullMsg = headline + " — nothing was closed or unloaded.";
                        op.Complete(false, FormatFailureTooltipSummary(headline, buildResult.Log), logPath);
                        DevReloadDiagnostics.Info($"OARX {targetSpec.Name}: {headline}" + (logPath != null ? $" (log: {logPath})" : ""));
                        CadMainThread.PostEditorMessage($"\n[OARX] {targetSpec.Name}: {fullMsg}");
                        return await CadMainThread.RunWhenIdleAsync(() =>
                            _plugins.TryGetValue(name, out var r)
                                ? Result(r, false, fullMsg, buildResult.Log)
                                : new OarxActionResult(name, false, false, fullMsg, null, buildResult.Log),
                            CancellationToken.None).ConfigureAwait(false);
                    }

                    // Validate outputs inside BuildFolder before touching drawings.
                    for (int i = 0; i < projectPaths.Count; i++)
                    {
                        string projName = Path.GetFileNameWithoutExtension(projectPaths[i]);
                        string? output = buildResult.OutputPaths[i];
                        if (output == null)
                        {
                            string msg = $"the build succeeded but MSBuild reported no output for '{projName}'.";
                            op.Complete(false, msg, logPath);
                            return new OarxActionResult(name, false, IsLoaded(name), msg, null, buildResult.Log);
                        }
                        string? outside = OarxBuildFolder.CheckInside(targetSpec.BuildFolder, projName, output);
                        if (outside != null)
                        {
                            op.Complete(false, outside, logPath);
                            return new OarxActionResult(name, false, IsLoaded(name), outside, null, buildResult.Log);
                        }
                    }

                    // Build succeeded! Now perform the fast (~2 s) close -> unload -> sync .live -> load -> reopen swap.
                    op.SetPhase("Waiting for CAD idle...");
                    return await CadMainThread.RunWhenIdleAsync(() =>
                    {
                        if (!_plugins.TryGetValue(name, out var reg))
                            return new OarxActionResult(name, false, false, "unregistered while building");

                        if (currentTargets != null && currentTargets.Length == reg.Modules.Count)
                        {
                            for (int i = 0; i < reg.Modules.Count; i++)
                                reg.Modules[i].TargetPath = currentTargets[i];
                        }

                        var swUnload = timer.StartPhase();
                        if (reg.IsLoaded || reg.IsPartiallyLoaded)
                        {
                            op.SetPhase("Closing drawings & unloading...");
                            drawings = OarxDrawingCycle.Close(modifiedDrawings, progress, out string? refusal);
                            if (drawings == null)
                            {
                                // Keep the freshly compiled outputs ready to apply once the user saves!
                                string readySummary = timer.Format("built");
                                _readyBuilds[name] = new ReadyBuildInfo(
                                    readySummary, DateTimeOffset.UtcNow, logPath,
                                    buildResult.OutputPaths.OfType<string>().ToList());
                                op.Complete(false, refusal!, logPath);
                                WriteEditor($"\n[OARX] {name}: {refusal} (new build is ready — save and apply without rebuilding).");
                                return Result(reg, false, refusal!);
                            }
                            UnloadModules(reg, progress);
                        }

                        if (reg.PendingEntry != null)
                            reg = ConsumePending(reg, progress);
                        timer.Record("unload", swUnload);

                        op.SetPhase("Syncing & loading modules...");
                        var swLoad = timer.StartPhase();
                        for (int i = 0; i < reg.Modules.Count && i < buildResult.OutputPaths.Count; i++)
                            if (buildResult.OutputPaths[i] != null)
                                reg.Modules[i].TargetPath = buildResult.OutputPaths[i];

                        SyncAndLoad(reg, progress);
                        timer.Record("load", swLoad);

                        if (drawings != null)
                        {
                            op.SetPhase("Reopening drawings...");
                            var swReopen = timer.StartPhase();
                            var toReopen = drawings;
                            drawings = null;
                            toReopen.Reopen(progress);
                            timer.Record("reopen", swReopen);
                        }

                        _readyBuilds.TryRemove(name, out _);
                        string summary = timer.Format("reloaded");
                        WriteEditor($"\n[OARX] {reg.Name}: {summary}");
                        DevReloadDiagnostics.Info($"OARX {reg.Name}: {summary}" + (logPath != null ? $" (log: {logPath})" : ""));
                        op.Complete(true, summary, logPath);
                        return Result(reg, true, summary);
                    }, CancellationToken.None).ConfigureAwait(false);
                }

                // Fallback when the build folder itself is locked (e.g., first reload after
                // a module was loaded directly from the build folder): unload first, then build
                // off-thread, then sync into .live so all future builds are non-blocking.
                op.SetPhase("Waiting for CAD idle...");
                var swUnloadFallback = timer.StartPhase();
                var prep = await CadMainThread.RunWhenIdleAsync<(OarxBuildInputs? Inputs, OarxActionResult? EarlyResult)>(() =>
                {
                    if (!_plugins.TryGetValue(name, out var reg))
                        return (null, new OarxActionResult(name, false, false, "not registered"));

                    op.SetPhase("Closing drawings & unloading...");
                    if (currentTargets != null && currentTargets.Length == reg.Modules.Count)
                    {
                        for (int i = 0; i < reg.Modules.Count; i++)
                            reg.Modules[i].TargetPath = currentTargets[i];
                    }

                    WarnAboutOtherHosts(progress);

                    drawings = OarxDrawingCycle.Close(modifiedDrawings, progress, out string? refusal);
                    if (drawings == null)
                        return (null, Result(reg, false, refusal!));

                    UnloadModules(reg, progress);

                    if (reg.PendingEntry != null)
                    {
                        reg = ConsumePending(reg, progress);
                        if (pendingTargets != null && pendingTargets.Length == reg.Modules.Count)
                        {
                            for (int i = 0; i < reg.Modules.Count; i++)
                                reg.Modules[i].TargetPath = pendingTargets[i];
                        }
                        else
                        {
                            var reResolve = ResolveTargets(reg, progress);
                            if (reResolve != null)
                                return (null, Result(reg, false, reResolve));
                        }
                    }

                    var locked = reg.Modules
                        .Where(m => !OarxModuleHost.IsFileWritable(m.TargetPath!))
                        .ToList();
                    if (locked.Count > 0)
                    {
                        string why = string.Join(" ",
                            locked.Select(m => OarxModuleHost.DescribeStillLocked(m.TargetPath!)));
                        string msg =
                            "ABORTED after unload — the build would fail with LNK1168. " + why +
                            " Nothing was rebuilt; the modules are UNLOADED.";
                        progress.Line(msg);
                        return (null, Result(reg, false, msg));
                    }

                    op.AddLine("all module files are writable");
                    WriteEditor($"\n[OARX] {reg.Name}: building in background...");

                    return (new OarxBuildInputs(
                        Name: reg.Name,
                        BuildConfiguration: reg.BuildConfiguration,
                        SolutionDirectory: reg.SolutionDirectory,
                        BuildFolder: reg.BuildFolder,
                        EffectiveProperties: reg.EffectiveMsBuildProperties.ToList(),
                        ProjectFilePaths: reg.Modules.Select(m => m.ProjectFilePath).ToList(),
                        TargetPaths: reg.Modules.Select(m => m.TargetPath!).ToList()), null);
                }, token).ConfigureAwait(false);
                timer.Record("unload", swUnloadFallback);

                if (prep.EarlyResult != null || prep.Inputs == null)
                {
                    await ReopenOnMainThreadAsync().ConfigureAwait(false);
                    var res = prep.EarlyResult ?? new OarxActionResult(name, false, false, "reload aborted");
                    op.Complete(false, res.Message);
                    CadMainThread.PostEditorMessage($"\n[OARX] {name}: {res.Message}");
                    return res;
                }

                var inputs = prep.Inputs;
                op.SetPhase("Building...");
                var swBuildFb = timer.StartPhase();
                GroupBuildResult fbResult = await Task.Run(() =>
                    BuildService.BuildProjects(
                        inputs.ProjectFilePaths,
                        inputs.BuildConfiguration,
                        Platform,
                        progress: null,
                        solutionDir: inputs.SolutionDirectory,
                        runner: new StreamingBuildProcessRunner(op.AddLine, token),
                        extraProperties: inputs.EffectiveProperties,
                        preResolvedTargetPaths: inputs.TargetPaths),
                    token).ConfigureAwait(false);
                timer.Record("build", swBuildFb);

                string? fbLogPath = BuildService.WriteBuildLog(
                    inputs.Name,
                    fbResult.Log,
                    $"OARX {inputs.Name} ({inputs.BuildConfiguration}|{Platform}) — {(fbResult.Success ? "SUCCEEDED" : "FAILED")} in {swBuildFb.Elapsed.TotalSeconds:0.0}s");

                if (!fbResult.Success)
                {
                    await ReopenOnMainThreadAsync().ConfigureAwait(false);
                    string where = fbResult.FailedProjects.Count > 0
                        ? string.Join(", ", fbResult.FailedProjects.Select(p => $"'{p}'"))
                        : $"group '{inputs.Name}'";
                    string headline = timer.Format($"build FAILED in {where} ({fbResult.Errors} error(s))");
                    string fullMsg = headline +
                        ". The modules remain UNLOADED — a native module is mapped from its " +
                        "file, so it had to be unloaded before the linker could rewrite it.";
                    op.Complete(false, FormatFailureTooltipSummary(headline, fbResult.Log), fbLogPath);
                    DevReloadDiagnostics.Info($"OARX {inputs.Name}: {headline}" + (fbLogPath != null ? $" (log: {fbLogPath})" : ""));
                    CadMainThread.PostEditorMessage($"\n[OARX] {inputs.Name}: {headline}");
                    return await CadMainThread.RunWhenIdleAsync(() =>
                        _plugins.TryGetValue(name, out var r)
                            ? Result(r, false, fullMsg, fbResult.Log)
                            : new OarxActionResult(name, false, false, fullMsg, null, fbResult.Log),
                        CancellationToken.None).ConfigureAwait(false);
                }

                op.SetPhase("Waiting for CAD idle...");
                return await CadMainThread.RunWhenIdleAsync(() =>
                {
                    if (!_plugins.TryGetValue(name, out var reg))
                        return new OarxActionResult(name, false, false, "unregistered while building");

                    op.SetPhase("Syncing & loading modules...");
                    var swLoad = timer.StartPhase();
                    for (int i = 0; i < reg.Modules.Count && i < fbResult.OutputPaths.Count; i++)
                        if (fbResult.OutputPaths[i] != null)
                            reg.Modules[i].TargetPath = fbResult.OutputPaths[i];

                    SyncAndLoad(reg, progress);
                    timer.Record("load", swLoad);

                    if (drawings != null)
                    {
                        op.SetPhase("Reopening drawings...");
                        var swReopen = timer.StartPhase();
                        var toReopen = drawings;
                        drawings = null;
                        toReopen.Reopen(progress);
                        timer.Record("reopen", swReopen);
                    }

                    _readyBuilds.TryRemove(name, out _);
                    string summary = timer.Format("reloaded");
                    WriteEditor($"\n[OARX] {reg.Name}: {summary}");
                    DevReloadDiagnostics.Info($"OARX {reg.Name}: {summary}" + (fbLogPath != null ? $" (log: {fbLogPath})" : ""));
                    op.Complete(true, summary, fbLogPath);
                    return Result(reg, true, summary);
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await ReopenOnMainThreadAsync().ConfigureAwait(false);
                op.Complete(false, "cancelled");
                CadMainThread.PostEditorMessage($"\n[OARX] {name}: reload cancelled.");
                return new OarxActionResult(name, false, false, "cancelled");
            }
            catch (Exception ex)
            {
                DevReloadDiagnostics.Report($"OarxManager.ReloadAsync({name})", ex);
                await ReopenOnMainThreadAsync().ConfigureAwait(false);
                op.Complete(false, ex.Message);
                CadMainThread.PostEditorMessage($"\n[OARX] {name}: FAILED — {ex.Message}");
                return await CadMainThread.RunWhenIdleAsync(() =>
                    _plugins.TryGetValue(name, out var r)
                        ? Result(r, false, ex.Message)
                        : new OarxActionResult(name, false, false, ex.Message),
                    CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                op.Dispose();
            }
        }

        /// <summary>Non-blocking OARX BuildOnly: runs off-thread (works whether loaded
        /// or unloaded via <see cref="StageBuildAsync"/>).</summary>
        public static Task<OarxActionResult> BuildOnlyAsync(
            string name, CancellationToken ct = default) =>
            StageBuildAsync(name, ct);

        /// <summary>Non-blocking OARX Load: resolves targets and builds any missing
        /// modules off-thread, then loads on CAD's main thread.</summary>
        public static async Task<OarxActionResult> LoadAsync(
            string name, CancellationToken ct = default)
        {
            if (!Activity.TryBegin(name, "Load", "Checking state...", out var op))
                return new OarxActionResult(
                    name, false, false, $"'{name}' already has an operation in progress.");

            using var linked = CadMainThread.LinkShutdown(ct);
            var token = linked.Token;
            var timer = new PhaseTimer();
            var progress = new ActivityProgressAdapter(op);

            try
            {
                var init = await CadMainThread.RunWhenIdleAsync<(OarxTargetQuerySpec? Spec, OarxActionResult? EarlyResult)>(() =>
                {
                    if (!_plugins.TryGetValue(name, out var reg))
                        return (null, new OarxActionResult(name, false, false, "not registered"));

                    if (reg.IsLoaded)
                    {
                        RunPreloads(reg, progress);
                        RunPostloads(reg, progress);
                        string msg = reg.PendingEntry == null
                            ? "already loaded (companions ensured)"
                            : "already loaded (companions ensured); a staged config " +
                              "change applies at the next reload";
                        return (null, Result(reg, true, msg));
                    }

                    if (reg.PendingEntry != null)
                    {
                        if (reg.IsPartiallyLoaded)
                            UnloadModules(reg, progress);
                        reg = ConsumePending(reg, progress);
                    }

                    return (SnapshotQuerySpec(reg), null);
                }, token).ConfigureAwait(false);

                if (init.EarlyResult != null || init.Spec == null)
                {
                    var early = init.EarlyResult ?? new OarxActionResult(name, false, false, "not registered");
                    op.Complete(early.Success, early.Message);
                    return early;
                }

                var spec = init.Spec;
                op.SetPhase("Resolving outputs...");
                var swPre = timer.StartPhase();
                var (targets, resolveErr) = await Task.Run(
                    () => ResolveTargetsOffThread(spec, op.AddLine), token).ConfigureAwait(false);
                timer.Record("preflight", swPre);

                if (resolveErr != null || targets == null)
                {
                    op.Complete(false, resolveErr ?? "failed to resolve outputs");
                    CadMainThread.PostEditorMessage($"\n[OARX] {name}: {resolveErr}");
                    return new OarxActionResult(name, false, false, resolveErr ?? "failed to resolve outputs");
                }

                string? logPath = null;
                int missingCount = targets.Count(t => !File.Exists(t));
                if (missingCount > 0)
                {
                    // Clear any partially-loaded state before building.
                    await CadMainThread.RunWhenIdleAsync(() =>
                    {
                        if (_plugins.TryGetValue(name, out var r))
                        {
                            for (int i = 0; i < r.Modules.Count && i < targets.Length; i++)
                                r.Modules[i].TargetPath = targets[i];
                            if (r.IsPartiallyLoaded) UnloadModules(r, progress);
                        }
                    }, token).ConfigureAwait(false);

                    op.SetPhase($"Building {missingCount} missing module(s)...");
                    var swBuild = timer.StartPhase();
                    var projectPaths = spec.Modules.Select(m => m.ProjectFilePath).ToList();
                    GroupBuildResult buildResult = await Task.Run(() =>
                        BuildService.BuildProjects(
                            projectPaths, spec.BuildConfiguration, Platform,
                            progress: null, solutionDir: spec.SolutionDirectory,
                            runner: new StreamingBuildProcessRunner(op.AddLine, token),
                            extraProperties: spec.EffectiveProperties,
                            preResolvedTargetPaths: targets),
                        token).ConfigureAwait(false);
                    timer.Record("build", swBuild);

                    logPath = BuildService.WriteBuildLog(
                        spec.Name,
                        buildResult.Log,
                        $"OARX {spec.Name} load-build ({spec.BuildConfiguration}|{Platform}) — {(buildResult.Success ? "SUCCEEDED" : "FAILED")} in {swBuild.Elapsed.TotalSeconds:0.0}s");

                    if (!buildResult.Success)
                    {
                        string where = buildResult.FailedProjects.Count > 0
                            ? string.Join(", ", buildResult.FailedProjects.Select(p => $"'{p}'"))
                            : $"group '{spec.Name}'";
                        string headline = timer.Format($"build FAILED in {where} ({buildResult.Errors} error(s))");
                        op.Complete(false, FormatFailureTooltipSummary(headline, buildResult.Log), logPath);
                        CadMainThread.PostEditorMessage($"\n[OARX] {spec.Name}: {headline}");
                        return new OarxActionResult(name, false, false, headline, null, buildResult.Log);
                    }
                }

                op.SetPhase("Waiting for CAD idle...");
                return await CadMainThread.RunWhenIdleAsync(() =>
                {
                    if (!_plugins.TryGetValue(name, out var reg))
                        return new OarxActionResult(name, false, false, "unregistered while loading");

                    op.SetPhase("Loading modules...");
                    var swLoad = timer.StartPhase();
                    for (int i = 0; i < reg.Modules.Count && i < targets.Length; i++)
                        reg.Modules[i].TargetPath = targets[i];
                    if (reg.IsPartiallyLoaded)
                        UnloadModules(reg, progress);

                    SyncAndLoad(reg, progress);
                    timer.Record("load", swLoad);

                    string summary = timer.Format("loaded");
                    WriteEditor($"\n[OARX] {reg.Name}: {summary}");
                    DevReloadDiagnostics.Info($"OARX {reg.Name}: {summary}");
                    op.Complete(true, summary, logPath);
                    return Result(reg, true, summary);
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                op.Complete(false, "cancelled");
                return new OarxActionResult(name, false, false, "cancelled");
            }
            catch (Exception ex)
            {
                DevReloadDiagnostics.Report($"OarxManager.LoadAsync({name})", ex);
                op.Complete(false, ex.Message);
                CadMainThread.PostEditorMessage($"\n[OARX] {name}: FAILED — {ex.Message}");
                return await CadMainThread.RunWhenIdleAsync(() =>
                    _plugins.TryGetValue(name, out var r)
                        ? Result(r, false, ex.Message)
                        : new OarxActionResult(name, false, false, ex.Message),
                    CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                op.Dispose();
            }
        }

        private static string FormatFailureTooltipSummary(string headline, string? log)
        {
            if (string.IsNullOrWhiteSpace(log)) return headline;
            var errLines = log.Split('\n')
                .Where(BuildService.IsErrorLine)
                .Select(OperationTracker.TidyBuildLine)
                .Where(l => l.Length > 0)
                .Take(4)
                .ToList();
            return errLines.Count == 0
                ? headline
                : headline + "\n" + string.Join("\n", errLines.Select(l => "  " + l));
        }

        private static void WriteEditor(string text)
        {
            try { Application.DocumentManager.MdiActiveDocument?.Editor?.WriteMessage(text); }
            catch { /* best effort */ }
        }

        private sealed class ActivityProgressAdapter : IReloadProgress
        {
            private readonly OperationTracker.OperationHandle _op;
            public ActivityProgressAdapter(OperationTracker.OperationHandle op) => _op = op;
            public void Begin(string title, ReloadCycle cycle) { }
            public void Step(ReloadStep step) { }
            public void Line(string text) => _op.AddLine(text);
            public void Finish(string verdict, bool ok) { }
        }

        // ── Steps ─────────────────────────────────────────────────────

        /// <summary>Ask MSBuild where each module lands (in parallel). Returns null on
        /// success, or the reason it could not be resolved — never a guessed path.</summary>
        private static string? ResolveTargets(OarxRegistration reg, IReloadProgress ui)
        {
            var (targets, err) = ResolveTargetsOffThread(SnapshotQuerySpec(reg), ui.Line);
            if (err != null || targets == null) return err ?? "failed to resolve outputs";

            for (int i = 0; i < reg.Modules.Count; i++)
            {
                reg.Modules[i].TargetPath = targets[i];
                _ = reg.Modules[i].Kind; // throws OarxModuleException if the extension is not ObjectARX
            }
            return null;
        }

        /// <summary>
        /// Sync each module's build output directory into its frozen sibling
        /// <c>.live</c> folder, then run preloads, load modules from <c>.live</c>,
        /// and run postloads. Keeps the build folder completely unlocked for
        /// background builds while CAD runs.
        /// </summary>
        private static void SyncAndLoad(OarxRegistration reg, IReloadProgress ui)
        {
            var byDir = reg.Modules
                .Where(m => !string.IsNullOrEmpty(m.TargetPath))
                .GroupBy(m => Path.GetDirectoryName(Path.GetFullPath(m.TargetPath!))!,
                         StringComparer.OrdinalIgnoreCase)
                .ToList();

            var buildOutDirs = byDir.Select(g => g.Key).ToList();

            foreach (var group in byDir)
            {
                var required = group.Select(m => Path.GetFileName(m.TargetPath!)).ToList();
                var sync = OarxLiveSlot.SyncDirectory(group.Key, required);
                ui.Line($"synced {sync.CopiedFiles} file(s) to {Path.GetFileName(OarxLiveSlot.LiveDirFor(group.Key))} ({sync.SkippedUnchanged} unchanged)");
                foreach (string skipped in sync.SkippedLockedCompanions)
                    ui.Line($"kept pinned companion '{skipped}' in {OarxLiveSlot.LiveSuffix}");
            }

            RunPreloads(reg, ui, buildOutDirs);
            LoadModules(reg, ui);
            RunPostloads(reg, ui, buildOutDirs);
        }

        private static IReadOnlyList<string> ResolvedBuildOutDirs(OarxRegistration reg) =>
            reg.Modules
                .Select(m => m.TargetPath)
                .Where(p => !string.IsNullOrEmpty(p))
                .Select(p => Path.GetDirectoryName(Path.GetFullPath(p!))!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

        /// <summary>Companions that come BEFORE the modules: full-path native pins
        /// (so base-name references bind to the canonical copies) and managed
        /// assemblies that must be running while a module initialises (a trace UI
        /// listening for a dbx's load-time logs).</summary>
        private static void RunPreloads(
            OarxRegistration reg, IReloadProgress ui, IReadOnlyList<string>? buildOutDirs = null)
        {
            var dirs = buildOutDirs ?? ResolvedBuildOutDirs(reg);
            foreach (var p in reg.PreloadNativeModules)
                OarxCompanionHost.PinNative(OarxLiveSlot.MapCompanionPath(p, dirs), ui);
            foreach (var p in reg.PreloadManagedAssemblies)
                OarxCompanionHost.LoadManaged(OarxLiveSlot.MapCompanionPath(p, dirs), ui);
        }

        /// <summary>Companions that come AFTER the modules: managed assemblies
        /// that import from a module and must not be the thing that maps it
        /// (a mixed-mode interop over the group's dbx).</summary>
        private static void RunPostloads(
            OarxRegistration reg, IReloadProgress ui, IReadOnlyList<string>? buildOutDirs = null)
        {
            var dirs = buildOutDirs ?? ResolvedBuildOutDirs(reg);
            foreach (var p in reg.PostloadManagedAssemblies)
                OarxCompanionHost.LoadManaged(OarxLiveSlot.MapCompanionPath(p, dirs), ui);
        }

        private static void LoadModules(OarxRegistration reg, IReloadProgress ui)
        {
            foreach (var m in reg.Modules)
            {
                string livePath = OarxLiveSlot.LivePathFor(m.TargetPath!);
                OarxModuleHost.Load(livePath);
                ui.Line($"loaded {m.ModuleFileName} (from {OarxLiveSlot.LiveSuffix})");
            }
            StateChanged?.Invoke(reg.Name);
        }

        /// <summary>Unload in REVERSE declaration order: the .arx that uses the
        /// .dbx's classes must go first. Stops at the first module that stays in
        /// and throws its refusal; the modules before it in load order are left
        /// alone. The group's state is the linker's, so a retry continues from
        /// whatever is still loaded.</summary>
        private static void UnloadModules(OarxRegistration reg, IReloadProgress ui)
        {
            var order = Enumerable.Reverse(reg.Modules)
                .Select(m => m.ModuleFileName)
                .OfType<string>()
                .ToList();
            var run = OarxModuleHost.Unload(order);
            foreach (string m in run.Unloaded)
                ui.Line($"unloaded {m}");
            StateChanged?.Invoke(reg.Name);
            if (OarxModuleHost.DescribeRefusal(run) is string refusal)
                throw new OarxModuleException(refusal);
        }

        private static (string Message, string? Log)? BuildModules(
            OarxRegistration reg, IReloadProgress ui)
        {
            // ONE msbuild run over every module, with -m: modules that do not
            // reference each other (a dbx and the arx that binds it by name)
            // compile side by side, and a shared static lib builds once. A
            // per-module loop would make each module wait for the previous link.
            ui.Line($"building {string.Join(", ", reg.Modules.Select(m => m.ProjectName))} " +
                    $"({reg.BuildConfiguration}|{Platform})");

            // Pass pre-resolved TargetPaths so BuildProjects skips re-spawning
            // MSBuild -getProperty:TargetPath for every module we just queried.
            IReadOnlyList<string>? preResolved = reg.Modules.All(m => !string.IsNullOrEmpty(m.TargetPath))
                ? reg.Modules.Select(m => m.TargetPath!).ToList()
                : null;

            // The HUD's own sink already streams every build line, so the
            // BuildService progress callback is left null here — routing it
            // through ui.Line as well would report each line twice.
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = BuildService.BuildProjects(
                reg.Modules.Select(m => m.ProjectFilePath).ToList(),
                reg.BuildConfiguration, Platform, null, reg.SolutionDirectory,
                new PumpedBuildRunner(ui), reg.EffectiveMsBuildProperties,
                preResolvedTargetPaths: preResolved);
            sw.Stop();

            BuildService.WriteBuildLog(
                reg.Name,
                result.Log,
                $"OARX {reg.Name} ({reg.BuildConfiguration}|{Platform}) — {(result.Success ? "SUCCEEDED" : "FAILED")} in {sw.Elapsed.TotalSeconds:0.0}s");

            if (!result.Success)
            {
                string where = result.FailedProjects.Count > 0
                    ? string.Join(", ", result.FailedProjects.Select(p => $"'{p}'"))
                    : $"group '{reg.Name}'";
                return ($"build FAILED in {where} ({result.Errors} error(s)).", result.Log);
            }

            for (int i = 0; i < reg.Modules.Count; i++)
            {
                var m = reg.Modules[i];
                string? output = result.OutputPaths[i];
                if (output == null)
                    return ($"the build succeeded but MSBuild reported no output for '{m.ProjectName}'.",
                            result.Log);
                string? outside = OarxBuildFolder.CheckInside(reg.BuildFolder, m.ProjectName, output);
                if (outside != null) return (outside, result.Log);
                m.TargetPath = output;
            }
            return null;
        }

        // F8: the writability probe is process-global, so a second AutoCAD holding
        // the same modules blocks the build. Cheap to check, and it turns a
        // baffling post-unload abort into an obvious one.
        private static void WarnAboutOtherHosts(IReloadProgress ui)
        {
            try
            {
                var others = OarxModuleHost.OtherHostProcesses();
                if (others.Count > 0)
                    ui.Line($"NOTE: another {OarxModuleHost.HostName} is running (pid {string.Join(", ", others)}). " +
                            "If it has these modules loaded, the rebuild will be blocked.");
            }
            catch (Exception ex)
            {
                // Category B — report, do not rethrow. This only prints an advisory
                // note before a build; failing to enumerate processes must not stop
                // the build the user actually asked for.
                DevReloadDiagnostics.Report("OarxManager: sibling-AutoCAD probe", ex);
            }
        }

        // ── Settings ──────────────────────────────────────────────────

        // No UpdateBuildConfiguration / UpdateActiveWorktree here, on purpose.
        // Both used to exist for the palette while the MCP surface wrote the same
        // fields through OarxConfigLoader.UpdatePlugin — two write paths to one
        // field, which is how the worktree ended up reachable from the palette and
        // not from the tool. Every caller goes through UpdatePlugin now.

        /// <summary>Module file names in load order, for display. Falls back to
        /// the project name for modules MSBuild has not been asked about yet —
        /// this is a label, not a path, so there is nothing to get wrong.</summary>
        public static IReadOnlyList<string> DescribeModules(string name) =>
            _plugins.TryGetValue(name, out var reg)
                ? reg.Modules.Select(m => m.ModuleFileName ?? m.ProjectName).ToList()
                : Array.Empty<string>();

        // ── Loader commands ───────────────────────────────────────────

        // BricsCAD: {PREFIX}DEV/UNLOAD close the drawings around the unload
        // (OarxDrawingCycle), and a document-context command cannot close its
        // own document. Session runs it in application context.
#if BRICSCAD
        private const CommandFlags LoaderCommandFlags = CommandFlags.Modal | CommandFlags.Session;
#else
        private const CommandFlags LoaderCommandFlags = CommandFlags.Modal;
#endif

        public static void RegisterLoaderCommands(string name, string prefix)
        {
            if (!_plugins.TryGetValue(name, out var reg)) return;
            prefix = prefix.ToUpperInvariant();
            const string group = "DEVRELOAD";

            void Add(string suffix, Action action)
            {
                string cmd = prefix + suffix;
                CommandCallback cb = () => action();
                Utils.AddCommand(group, cmd, cmd, LoaderCommandFlags, cb);
                reg.LoaderCommands.Add((group, cmd, cb));
            }

            Add("LOAD", () => FireAndForget(LoadAsync(name), $"{name}: LOAD"));
            Add("DEV", () => FireAndForget(ReloadAsync(name), $"{name}: DEV"));
            Add("UNLOAD", () => Unload(name));
        }

        private static void FireAndForget(Task task, string context)
        {
            _ = task.ContinueWith(
                t => DevReloadDiagnostics.Report(context, t.Exception!.GetBaseException()),
                TaskContinuationOptions.OnlyOnFaulted);
        }

        // ── Helpers ───────────────────────────────────────────────────

        private static OarxActionResult Result(
            OarxRegistration reg, bool success, string message, string? log = null)
        {
            StateChanged?.Invoke(reg.Name);
            return new OarxActionResult(
                reg.Name, success, reg.IsLoaded, message,
                reg.Modules.Select(m => m.ModuleFileName ?? m.ProjectName).ToList(),
                log);
        }

        /// <summary>
        /// The sink a cycle reports to when the caller does not supply one: the
        /// transient HUD for the person watching it happen, and the command line
        /// for the record they can scroll back to.
        /// </summary>
        /// <remarks>
        /// No editor means no drawing, and both sinks need one — that is the MCP /
        /// startup path, which reads the returned <see cref="OarxActionResult"/>
        /// instead of watching.
        /// </remarks>
        /// <summary>
        /// The OARX cycle, in the order it runs. Unload comes BEFORE build because
        /// a loaded native module locks its own file: the linker cannot write over
        /// an .arx that is still mapped. That ordering is why a failed build leaves
        /// the group unloaded (research F14).
        /// </summary>
        private static readonly ReloadCycle Cycle = new(
            (ReloadStep.Preflight, "resolving module outputs"),
            (ReloadStep.Unload,    "unloading modules"),
            (ReloadStep.Verify,    "checking the files are writable"),
            (ReloadStep.Build,     "building"),
            (ReloadStep.Load,      "loading modules"));

        private static IReloadProgress DefaultProgress()
        {
            if (Application.DocumentManager.MdiActiveDocument == null)
                return NullReloadProgress.Instance;

            // The ACTIVE editor at each write, never one captured here: on BricsCAD
            // the cycle closes the drawing it started in (OarxDrawingCycle).
            static void Write(string msg) =>
                Application.DocumentManager.MdiActiveDocument?.Editor.WriteMessage("\n" + msg);
            return new CompositeReloadProgress(
                new ReloadHud(warn => Write("[OARX] " + warn)),
                new EditorReloadProgress(Write, "OARX"));
        }
    }
}
