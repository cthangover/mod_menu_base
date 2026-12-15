using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Cthangover.Core.Bootstrap;
using Cthangover.Core.Events;
using Cthangover.Core.Games;
using Cthangover.Core.Mods;
using Cthangover.Core.Characters;
using Cthangover.Core.Mods.HotReload;
using Cthangover.Core.Utils;
using Godot;

namespace Mods.HotReloadTest
{
    using Cthangover.Core.Mods.Compilation;
    using Contracts = Cthangover.Core.Mods.HotReload.Contracts;
    using Cthangover.Core.Mods.HotReload.Impls.Reload;
    /// <summary>
    /// Hot reload in the running front-end, driven through the real file
    /// watcher. Two probe mods are written into <c>user://mods</c>: a library
    /// returning a version string and an app mod (depending on it) whose
    /// initializer puts a node with that string into <c>/root</c>.
    /// <list type="number">
    /// <item>v1 is loaded by adding the probes to the selection and writing the files.</item>
    /// <item>Editing the library to v2 reloads both probes (the dependent
    /// cascades), the old contexts are collected, the front-end stays.</item>
    /// <item>A compile error in the library is rejected: v2 keeps running.</item>
    /// <item>Fixing it (v3) reloads again.</item>
    /// <item>Editing a character of a data-only probe (no code) is picked up by
    /// the kept characters engine mod: its factory serves the new template.</item>
    /// <item>Body-only changes through the button, mod.reload and the keyboard preserve a live node.</item>
    /// <item>A bad edit preserves the last patch. Mixed changes and new fields replace the patched context.</item>
    /// <item>Dropping the probes from the selection unloads them and their node.</item>
    /// </list>
    /// Reload outcomes are read from <see cref="ModSetReloadedEvent"/>s, since
    /// the watcher may add no-op reloads of its own. Prints
    /// <c>[TEST_RESULT] name=hot_reload</c>.
    /// </summary>
    public partial class HotReloadTestDriverNode : Node
    {
        private int readinessToken = int.MinValue;
        private ulong readinessStarted;
        private ulong readinessFrame;
        public const string Flag = "--itest=hot_reload";

        private const string LibId = "hot_reload_probe_lib";
        private const string AppId = "hot_reload_probe_app";
        private const string DataId = "hot_reload_probe_data";
        private const string ProbeCharacterId = "hot_reload_probe_character";
        private const string ProbeNodeName = "HotReloadProbeNode";
        private const float TimeoutSeconds = 300f;

        private readonly List<string> failures = new();
        private readonly List<ModSetReloadedEvent> reloads = new();
        private int passed;
        private int step;
        private double elapsed;
        private bool done;
        private GameLaunchArgs startSelection;
        private string modsRoot;
        private int confirmedStep = -1;
        private ulong offerSeenAt;
        private ulong originalNode;
        private ulong originalScene;
        private System.Threading.Tasks.Task<System.Text.Json.Nodes.JsonObject> developmentReply;

        public override void _Ready()
        {
            ProcessMode = ProcessModeEnum.Always;
            ModEventBus.Subscribe<ModSetReloadedEvent>(OnReloaded);
            modsRoot = ProjectSettings.GlobalizePath("user://mods");
        }

        public override void _ExitTree()
        {
            ModEventBus.Unsubscribe<ModSetReloadedEvent>(OnReloaded);
        }

        private void OnReloaded(ModSetReloadedEvent e) => reloads.Add(e);

        /// <summary>Advances when observable scene/UI readiness has held for two real frames; the watchdog remains active.</summary>
        public override void _Process(double delta)
        {
            if (done)
                return;

            elapsed += delta;
            if (elapsed > TimeoutSeconds)
            {
                failures.Add($"timeout at step {step} (probe='{ProbeValue()}', reloads={reloads.Count})");
                Finish();
                return;
            }


            try
            {
                ConfirmFileOffer();
                RunStep();
            }
            catch (Exception ex)
            {
                failures.Add($"step {step}: {ex.GetType().Name}: {ex.Message}");
                Finish();
            }
        }

        private static bool Busy => GameSession.IsSwitching || ModManager.Instance.IsReloading || ModHotReloadService.IsReloadRunning;

        private void ConfirmFileOffer()
        {
            if (step < 1 || step > 12 || confirmedStep == step || Busy) return;
            var layer = ModHotReloadService.Instance?.GetNodeOrNull<CanvasLayer>("ModReloadPrompt");
            if (layer?.Visible != true) return;
            var button = layer.GetNode<Button>("Reload");
            if (!button.Visible || button.Disabled) return;
            var now = global::Godot.Time.GetTicksMsec();
            if (offerSeenAt == 0) offerSeenAt = now;
            if (now - offerSeenAt < 2000) return;
            Check("file change waits for explicit confirmation at step " + step, reloads.Count == 0);
            if (step == 10)
            {
                using var key = new InputEventKey { Keycode = Key.R, CtrlPressed = true, ShiftPressed = true, Pressed = true };
                ModHotReloadService.Instance._UnhandledKeyInput(key);
            }
            else if (step == 7)
            {
                var registry = new Contracts.ModDevelopmentCommandRegistry();
                registry.AddBatch("", new object(), new ModDevelopmentCommand[] { new ModReloadCommand() });
                var request = new System.Text.Json.Nodes.JsonObject
                {
                    ["command"] = "mod.reload", ["mod"] = AppId, ["operation_id"] = Guid.NewGuid().ToString("D"),
                };
                developmentReply = registry.ExecuteAsync(GetTree(), request, new Contracts.ModDevelopmentGateState(false, null),
                    System.Threading.CancellationToken.None);
            }
            else
                button.EmitSignal(BaseButton.SignalName.Pressed);
            confirmedStep = step;
            offerSeenAt = 0;
        }

        // Deferred UI/scene work must finish before the original assertions run.
        private bool WaitForReadyFrames(int token, bool ready, double timeoutSeconds = 30)
        {
            var now = global::Godot.Time.GetTicksMsec();
            if (readinessToken != token)
            {
                readinessToken = token;
                readinessStarted = now;
                readinessFrame = 0;
            }
            if (now - readinessStarted > timeoutSeconds * 1000)
                throw new global::System.TimeoutException($"readiness at step {token}: scene/UI did not become ready");
            if (!ready) { readinessFrame = 0; return false; }
            if (readinessFrame == 0) readinessFrame = global::Godot.Engine.GetProcessFrames();
            return global::Godot.Engine.GetProcessFrames() - readinessFrame >= 2;
        }

        private void RunStep()
        {
            if (!WaitForReadyFrames(step, Boot.IsReady && GetTree().CurrentScene != null && !Busy, 120)) return;
            switch (step)
            {
                case 0:
                    if (!Boot.IsReady)
                        return;
                    // First launch shows the launcher screen; go on like a player.
                    if (GetTree().CurrentScene?.FindChild("LauncherPlay", true, false) is Button launcherPlay)
                    {
                        launcherPlay.EmitSignal(BaseButton.SignalName.Pressed);
                        return;
                    }
                    if (GetTree().CurrentScene?.FindChild("play", true, false) == null)
                        return;
                    Check("hot reload watcher is installed", ModHotReloadService.Instance != null);
                    startSelection = GameLaunchArgs.Current;
                    GameLaunchArgs.SetCurrent(GameLaunchArgs.Parse(startSelection.UserArgs.Concat(new[] { GameLaunchArgs.WithModsPrefix + AppId + "," + DataId })));
                    reloads.Clear();
                    WriteData("probe_v1");
                    WriteProbes("v1");
                    break;

                case 1:
                    if (Busy || ProbeValue() != "v1")
                        return;
                    Check("probes loaded after confirming the watcher offer", AnyApplied(LoadedBoth));
                    Check("data probe's character is served", ProbeCharacterName() == "probe_v1");
                    CheckNoLeaks("v1");
                    reloads.Clear();
                    WriteLib("v2", compiles: true);
                    break;

                case 2:
                    if (Busy || ProbeValue() != "v2")
                        return;
                    Check("editing the library reloads it and its dependent", AnyApplied(UnloadedAndLoadedBoth));
                    Check("the front-end stays loaded", !AnyApplied(UnloadedBaseMenu));
                    CheckNoLeaks("v2");
                    reloads.Clear();
                    WriteLib("v2", compiles: false);
                    break;

                case 3:
                    if (Busy || !reloads.Any(IsRejectedForLib))
                        return;
                    Check("a compile error rejects the reload", true);
                    Check("the previous code keeps running", ProbeValue() == "v2");
                    Check("a rejected reload is visibly reported", ModHotReloadService.Instance.GetNode<Control>("ModReloadPrompt/Failure").IsVisibleInTree());
                    reloads.Clear();
                    WriteLib("v3", compiles: true);
                    break;

                case 4:
                    if (Busy || ProbeValue() != "v3")
                        return;
                    Check("fixing the error reloads again", AnyApplied(LoadedBoth));
                    CheckNoLeaks("v3");
                    reloads.Clear();
                    WriteData("probe_v2");
                    break;

                case 5:
                    if (Busy || !reloads.Any(r => r.Applied))
                        return;
                    Check("editing a data-only mod reaches the kept character factory", ProbeCharacterName() == "probe_v2");
                    reloads.Clear();
                    originalNode = ProbeNode.GetInstanceId();
                    originalScene = GetTree().CurrentScene.GetInstanceId();
                    WriteApp("seed + 2");
                    break;

                case 6:
                    if (confirmedStep != step || Busy) return;
                    CheckPatched(42, "watcher");
                    WriteApp("seed + 3");
                    break;

                case 7:
                    if (developmentReply == null || !developmentReply.IsCompleted || Busy) return;
                    var reply = developmentReply.GetAwaiter().GetResult();
                    Check("mod.reload reports the automatic in-place update", reply["ok"].GetValue<bool>()
                        && reply["result"]["patched_methods"].GetValue<int>() == 1
                        && reply["result"]["unloaded"].AsArray().Count == 0);
                    CheckPatched(43, "mod.reload");
                    WriteApp("seed + missing");
                    break;

                case 8:
                    if (confirmedStep != step || Busy) return;
                    Check("compile failure preserves the patched node", reloads.Any(r => !r.Applied)
                        && ProbeNode.GetInstanceId() == originalNode && ProbeNode.GetMeta("computed").AsInt32() == 43);
                    reloads.Clear();
                    WriteApp("seed + 1");
                    WriteData("probe_v3");
                    break;

                case 9:
                    if (confirmedStep != step || Busy) return;
                    Check("mixed data and source undo replaces patched context despite the original cache key",
                        AnyApplied(r => r.Unloaded.Contains(AppId) && r.Loaded.Contains(AppId))
                        && ProbeNode.GetInstanceId() != originalNode && ProbeNode.GetMeta("computed").AsInt32() == 41
                        && ProbeCharacterName() == "probe_v3");
                    CheckNoLeaks("method update then reload");
                    reloads.Clear();
                    originalNode = ProbeNode.GetInstanceId();
                    originalScene = GetTree().CurrentScene.GetInstanceId();
                    File.WriteAllText(AppPath, ProbeAppSource.Replace("seed + 1", "seed + 3").Replace("return input;", "return input + 4;"));
                    break;

                case 10:
                    if (confirmedStep != step || Busy) return;
                    CheckPatched(47, "Ctrl+Shift+R", 2);
                    File.WriteAllText(AppPath, ProbeAppSource.Replace("private int seed;", "private int seed; private int offset = 5;")
                        .Replace("seed + 1", "seed + offset"));
                    break;

                case 11:
                    if (confirmedStep != step || Busy) return;
                    Check("a new field and body edit require an ordinary reload without a data change",
                        AnyApplied(r => r.Unloaded.Contains(AppId) && r.Loaded.Contains(AppId))
                        && ModManager.Instance.LastReload.PatchedMethods == 0
                        && ProbeNode.GetInstanceId() != originalNode && ProbeNode.GetMeta("computed").AsInt32() == 45);
                    CheckNoLeaks("structural change after a multi-method patch");
                    reloads.Clear();
                    originalNode = ProbeNode.GetInstanceId();
                    Check("invalidate only the disposable probe assembly", ModAssemblyCache.InvalidateCache(AppId));
                    File.WriteAllText(AppPath, ProbeAppSource.Replace("private int seed;", "private int seed; private int offset = 5;")
                        .Replace("seed + 1", "seed + offset + 1"));
                    break;

                case 12:
                    if (confirmedStep != step || Busy) return;
                    Check("a body edit after cache invalidation requires a fresh assembly",
                        AnyApplied(r => r.Unloaded.Contains(AppId) && r.Loaded.Contains(AppId))
                        && ModManager.Instance.LastReload.PatchedMethods == 0
                        && ProbeNode.GetInstanceId() != originalNode && ProbeNode.GetMeta("computed").AsInt32() == 46);
                    CheckNoLeaks("invalidated compilation inputs");
                    reloads.Clear();
                    GameLaunchArgs.SetCurrent(startSelection);
                    StartManualReload();
                    break;

                case 13:
                    if (Busy || ProbeValue() != null || !AnyApplied(UnloadedBoth))
                        return;
                    Check("dropping the probes unloads them and their node", true);
                    CheckNoLeaks("removal");
                    DeleteProbes();
                    Finish();
                    return;
            }

            step++;
        }

        private Node ProbeNode => GetTree().Root.GetNode(ProbeNodeName);

        private string AppPath => Path.Combine(modsRoot, AppId, "src", "ProbeApp.cs");

        private void WriteApp(string expression)
            => File.WriteAllText(AppPath, ProbeAppSource.Replace("seed + 1", expression));

        private void CheckPatched(int expected, string route, int count = 1)
        {
            var result = ModManager.Instance.LastReload;
            Check(route + " updated exactly " + count + " method(s)", result.PatchedMod == AppId && result.PatchedMethods == count
                && result.Plan.Unload.Count == 0 && result.Plan.Keep.Contains(AppId) && reloads.Count == 0);
            Check(route + " preserves scene, node and field while changing the next call",
                GetTree().CurrentScene.GetInstanceId() == originalScene && ProbeNode.GetInstanceId() == originalNode
                && ProbeNode.GetMeta("computed").AsInt32() == expected);
        }

        private static async void StartManualReload() => await ModHotReloadService.ReloadNowAsync();

        private string ProbeValue()
        {
            var node = GetTree().Root.GetNodeOrNull(ProbeNodeName);
            return node != null && IsInstanceValid(node) && node.HasMeta("value") ? node.GetMeta("value").AsString() : null;
        }

        private bool AnyApplied(Func<ModSetReloadedEvent, bool> predicate)
        {
            foreach (var reload in reloads)
            {
                if (reload.Applied && predicate(reload))
                    return true;
            }
            return false;
        }

        private static bool LoadedBoth(ModSetReloadedEvent e) => e.Loaded.Contains(LibId) && e.Loaded.Contains(AppId);

        private static bool UnloadedBoth(ModSetReloadedEvent e) => e.Unloaded.Contains(LibId) && e.Unloaded.Contains(AppId);

        private static bool UnloadedAndLoadedBoth(ModSetReloadedEvent e) => UnloadedBoth(e) && LoadedBoth(e);

        private static bool UnloadedBaseMenu(ModSetReloadedEvent e) => e.Unloaded.Contains("menu_base");

        private static bool IsRejectedForLib(ModSetReloadedEvent e) => !e.Applied && e.Errors.Any(IsLibError);

        private static bool IsLibError(string error) => error.Contains(LibId);

        private void CheckNoLeaks(string stage)
        {
            var leaked = new List<string>();
            foreach (var reload in reloads)
                leaked.AddRange(reload.Leaked);
            Check($"every released context collected ({stage})", leaked.Count == 0);
            if (leaked.Count > 0)
                GameLogger.Log("TEST", $"HotReloadTest: leaked: {string.Join(", ", leaked)}", LogLevel.Error);
        }

        private static string ProbeCharacterName() => CharacterTemplateRegistry.Get(ProbeCharacterId)?.Name;

        private void WriteData(string name)
        {
            var data = Path.Combine(modsRoot, DataId);
            Directory.CreateDirectory(Path.Combine(data, "characters"));
            File.WriteAllText(Path.Combine(data, "manifest.json"),
                "{ \"id\": \"" + DataId + "\", \"name\": \"Hot reload probe data\", \"version\": \"0.1.0\", \"author\": \"test\", " +
                "\"depends\": [\"characters_base>=0.1.0\"] }");
            File.WriteAllText(Path.Combine(data, "characters", "probe.json"),
                "{ \"Kind\": \"character\", \"Items\": [ { \"Id\": \"" + ProbeCharacterId + "\", \"Name\": \"" + name + "\", \"Health\": 1 } ] }");
        }

        private void WriteProbes(string version)
        {
            var app = Path.Combine(modsRoot, AppId);
            Directory.CreateDirectory(Path.Combine(app, "src"));
            File.WriteAllText(Path.Combine(app, "manifest.json"),
                "{ \"id\": \"" + AppId + "\", \"name\": \"Hot reload probe app\", \"version\": \"0.1.0\", \"author\": \"test\", " +
                "\"sources\": [\"src/*.cs\"], \"depends\": [\"" + LibId + ">=0.1.0\"] }");
            File.WriteAllText(Path.Combine(app, "src", "ProbeApp.cs"), ProbeAppSource);
            WriteLib(version, compiles: true);
        }

        private void WriteLib(string version, bool compiles)
        {
            var lib = Path.Combine(modsRoot, LibId);
            Directory.CreateDirectory(Path.Combine(lib, "src"));
            File.WriteAllText(Path.Combine(lib, "manifest.json"),
                "{ \"id\": \"" + LibId + "\", \"name\": \"Hot reload probe library\", \"version\": \"0.1.0\", \"author\": \"test\", \"sources\": [\"src/*.cs\"] }");
            var body = compiles ? "\"" + version + "\";" : "\"" + version + "\"";
            File.WriteAllText(Path.Combine(lib, "src", "ProbeLib.cs"),
                "namespace HotReloadProbe\n{\n    public static class ProbeLib\n    {\n        public static string Value() => " + body + "\n    }\n}\n");
        }

        private void DeleteProbes()
        {
            foreach (var id in new[] { LibId, AppId, DataId })
            {
                var dir = Path.Combine(modsRoot, id);
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
        }

        private const string ProbeAppSource = @"using Godot;

namespace HotReloadProbeApp
{
    public partial class ProbeNode : Node
    {
        private int seed;
        public override void _Ready() { seed = 40; }
        private int Compute() => seed + 1;
        private static int Adjust(int input) { return input; }
        public override void _Process(double delta) { SetMeta(""computed"", Adjust(Compute())); }
    }

    public class ProbeAppInitializer : Cthangover.Core.Mods.IModInitializer
    {
        public void OnModLoaded(string modId) { }

        public void OnModResourcesReady()
        {
            var root = (Godot.Engine.GetMainLoop() as SceneTree)?.Root;
            if (root == null)
                return;
            root.GetNodeOrNull(""HotReloadProbeNode"")?.Free();
            var node = new ProbeNode { Name = ""HotReloadProbeNode"" };
            node.SetMeta(""value"", HotReloadProbe.ProbeLib.Value());
            root.AddChild(node);
        }
    }
}
";

        private void Check(string name, bool ok)
        {
            if (ok)
            {
                passed++;
                GameLogger.Log("TEST", $"HotReloadTest: [OK] {name}");
            }
            else
            {
                failures.Add(name);
                GameLogger.Log("TEST", $"HotReloadTest: [FAIL] {name}", LogLevel.Error);
            }
        }

        private void Finish()
        {
            if (done)
                return;
            done = true;
            foreach (var failure in failures)
                GameLogger.Log("TEST", $"HotReloadTest: failed: {failure}");
            GameLogger.Log("TEST", $"[TEST_RESULT] name=hot_reload passed={passed} failed={failures.Count}");
            Cthangover.Core.Bootstrap.ApplicationExit.Quit(GetTree(), failures.Count == 0 ? 0 : 1);
        }
    }
}
