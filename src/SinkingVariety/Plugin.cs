using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace SinkingVariety
{
    public enum Scenario
    {
        Random = 0,
        EvenKeel = 1,
        List = 2,
        Capsize = 3,
        Bow = 4,
        Stern = 5,
        BreakInTwo = 6, // richiede il modulo SinkingVariety.BreakInTwo.dll
        Awash = 7,      // 0.4.2: wooden galleys: swamped, she settles to her gunwale and stays there
    }

    [BepInPlugin(Guid, Name, Version)]
    [BepInDependency(AdmGuid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(MpGuid, BepInDependency.DependencyFlags.SoftDependency)]
    public class Plugin : BaseUnityPlugin
    {
        public const string Guid = "com.silvio.seapower.sinkingvariety";
        public const string Name = "Sinking Variety";
        public const string Version = "0.4.2";
        public const string AdmGuid = "com.rgreat.seapower.alternativedamagemodel";
        public const string MpGuid = "com.seapowermultiplayer.plugin";

        internal static Plugin Instance;
        internal static ManualLogSource Log;

        // [General]
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<bool> VerboseLog;
        // [Weights]
        internal static ConfigEntry<float> WEven, WList, WCapsize, WBow, WStern;
        internal static ConfigEntry<bool> UseDamageForChoice;
        // [Tuning]
        internal static ConfigEntry<float> AssistStrength;
        internal static ConfigEntry<float> TimeScale;
        internal static ConfigEntry<float> FloodBias;
        internal static ConfigEntry<float> MaxAssistAccel;
        internal static ConfigEntry<float> ListMin, ListMax, PlungeMin, PlungeMax;
        internal static ConfigEntry<float> FloatAssist, HoldTimeScale, FinalPlungePull, BrokenSternDepth;
        internal static ConfigEntry<bool> SettleEnabled, SinkAtMortalBlow;
        internal static ConfigEntry<float> SettleTimeScale, SettleDepth;
        // [Debug]
        internal static ConfigEntry<Scenario> ForceScenario;
        internal static ConfigEntry<KeyboardShortcut> KeySinkSelected;
        internal static ConfigEntry<KeyboardShortcut> KeyCycleScenario;
        internal static ConfigEntry<bool> ShowOverlay;

        // Anchor Chain carica i mod del Workshop dopo di noi: il controllo va fatto quando serve, non in Awake.
        internal static bool MultiplayerPresent => BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(MpGuid)
                                                   || AccessTools.TypeByName("SeapowerMultiplayer.NetworkManager") != null;
        internal static bool AdmPresent => BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(AdmGuid)
                                           || AccessTools.TypeByName("AlternativeDamageModel.AdmPlugin") != null;

        private string _toast;
        private float _toastUntil;

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            Enabled = Config.Bind("General", "Enabled", true, "Enables the mod. If false, ships sink exactly as in the base game.");
            VerboseLog = Config.Bind("General", "VerboseLog", false, "Also writes the chosen scenario, and the data used to choose it, to the BepInEx log (it is always written to BepInEx/SinkingVariety.log).");

            WEven = Config.Bind("Weights", "EvenKeel", 1f, "Relative weight of the 'even keel' scenario (the original behaviour).");
            WList = Config.Bind("Weights", "List", 3f, "Relative weight of the 'list' scenario: the ship heels over and goes down on her side.");
            WCapsize = Config.Bind("Weights", "Capsize", 2f, "Relative weight of the 'capsize' scenario: the ship turns turtle, floats keel-up for a while, then sinks.");
            WBow = Config.Bind("Weights", "Bow", 3f, "Relative weight of the 'bow first' scenario.");
            WStern = Config.Bind("Weights", "Stern", 2.5f, "Relative weight of the 'stern first' scenario.");
            UseDamageForChoice = Config.Bind("Weights", "UseDamageForChoice", true,
                "If true, the weights are adjusted for where the ship took on water (port/starboard, bow/stern), her current list and trim, and her size. If false, only the weights are used.");

            AssistStrength = Config.Bind("Tuning", "AssistStrength", 1f,
                new ConfigDescription("Strength of the torque that steers the ship towards the attitude of the scenario. 0 = asymmetric flooding and centre of mass only, no steering.", new AcceptableValueRange<float>(0f, 3f)));
            TimeScale = Config.Bind("Tuning", "TimeScale", 1f,
                new ConfigDescription("Duration multiplier (2 = sinkings take twice as long). Large ships are always slower than small ones.", new AcceptableValueRange<float>(0.25f, 4f)));
            FloodBias = Config.Bind("Tuning", "FloodBias", 1f,
                new ConfigDescription("How much the flooding of the side or end that goes under is increased.", new AcceptableValueRange<float>(0f, 3f)));
            MaxAssistAccel = Config.Bind("Tuning", "MaxAssistAccel", 1.5f,
                new ConfigDescription("Maximum steering angular acceleration, rad/s². Raise it if ships stop halfway through a roll.", new AcceptableValueRange<float>(0.05f, 5f)));
            ListMin = Config.Bind("Tuning", "ListAngleMin", 70f, "Minimum final list (degrees) in the 'list' scenario.");
            ListMax = Config.Bind("Tuning", "ListAngleMax", 100f, "Maximum final list (degrees) in the 'list' scenario.");
            PlungeMin = Config.Bind("Tuning", "PlungeAngleMin", 50f, "Minimum final trim angle (degrees) in the bow-first and stern-first scenarios.");
            PlungeMax = Config.Bind("Tuning", "PlungeAngleMax", 80f, "Maximum final trim angle (degrees) in the bow-first and stern-first scenarios.");

            FloatAssist = Config.Bind("Spectacle", "FloatAssist", 1f,
                new ConfigDescription("How strongly a sinking ship is held near the surface while she rolls over, floats keel-up or stands on end, as a fraction of gravity. 0 = the game's buoyancy only (realistic, she goes under sooner).", new AcceptableValueRange<float>(0f, 2f)));
            HoldTimeScale = Config.Bind("Spectacle", "HoldTimeScale", 1f,
                new ConfigDescription("Multiplier for how long she stays afloat in her final attitude (on her side, keel-up, bow or stern in the air) before going down.", new AcceptableValueRange<float>(0f, 4f)));
            FinalPlungePull = Config.Bind("Spectacle", "FinalPlungePull", 0.3f,
                new ConfigDescription("Extra downward pull after the hold, as a fraction of gravity: the final plunge. 0 = the game's sinking speed.", new AcceptableValueRange<float>(0f, 1f)));

            BrokenSternDepth = Config.Bind("Spectacle", "BrokenSternDepth", 0.15f,
                new ConfigDescription("Break in two: how deep the stern section floats while she stands up, as a fraction of her length beyond the half at the broken end. 0 = half her length out of the water, 0.3 = about a fifth.", new AcceptableValueRange<float>(0f, 0.4f)));

            SettleEnabled = Config.Bind("Settling", "Enabled", true,
                "After the killing blow the ship first settles slowly and almost level, as the water spreads through her, and only then rolls over, plunges or breaks in two (when she has lost her stability). false = the chosen ending starts at once, as in versions up to 0.4.0.");
            SettleTimeScale = Config.Bind("Settling", "TimeScale", 1f,
                new ConfigDescription("Length of the settling phase (1 = about 1-2 minutes for a 120 m ship, longer for bigger ships).", new AcceptableValueRange<float>(0.1f, 5f)));
            SettleDepth = Config.Bind("Settling", "Depth", 0.05f,
                new ConfigDescription("How much she settles during that phase, as a fraction of her length (0.05 = her deck nearly awash).", new AcceptableValueRange<float>(0f, 0.12f)));
            SinkAtMortalBlow = Config.Bind("Settling", "SinkAtKillingBlow", true,
                "When the game declares a ship destroyed (kill explosion) but leaves her afloat until the flooding is bad enough, start her sinking at once, with the settling phase. Nothing is changed before the killing blow.");

            ForceScenario = Config.Bind("Debug", "ForceScenario", Scenario.Random, "Forces one scenario for every ship (for testing). Random = normal choice.");
            // Ctrl+J e Ctrl+K non sono usati dal gioco né dai mod installati (Ctrl+Shift+K sì: mappa IA di debug,
            // per questo i modificatori non richiesti devono essere rilasciati). Ctrl/Shift/Alt valgono a destra e a sinistra.
            KeySinkSelected = Config.Bind("Debug", "SinkSelectedHotkey", new KeyboardShortcut(KeyCode.K, KeyCode.LeftControl),
                "Sinks the selected unit at once with the ForceScenario scenario. For testing only; disabled in multiplayer. Press it without Shift or Alt.");
            KeyCycleScenario = Config.Bind("Debug", "CycleScenarioHotkey", new KeyboardShortcut(KeyCode.J, KeyCode.LeftControl),
                "Cycles ForceScenario (Random, EvenKeel, List, Capsize, Bow, Stern and, if the Break in Two module is installed, BreakInTwo).");
            ShowOverlay = Config.Bind("Debug", "ShowOverlay", false, "Shows on screen the scenario, roll and pitch of every ship that is sinking.");

            FileLog.Init(System.IO.Path.Combine(Paths.BepInExRootPath, "SinkingVariety.log"));
            FileLog.Write($"{Name} {Version} started. Keys: sink={KeySinkSelected.Value}, scenario={KeyCycleScenario.Value}, forced={ForceScenario.Value}");

            // Gestore input su un GameObject proprio, persistente tra le scene
            var go = new GameObject("SinkingVariety.Input");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            go.AddComponent<InputRunner>();

            try
            {
                var h = new Harmony(Guid);
                h.PatchAll(typeof(Plugin).Assembly);
                FileLog.Write("Patches applied.");
                Log.LogInfo($"{Name} {Version} loaded.");
            }
            catch (Exception ex)
            {
                Log.LogError("Patches not applied, the mod stays inactive: " + ex);
                FileLog.Write("ERROR patch: " + ex);
            }
        }

        private static bool _inputErrorLogged;
        private static bool _firstUpdateLogged;
        private static int _keyDiagCount;
        private static readonly KeyCode[] AllKeys = (KeyCode[])Enum.GetValues(typeof(KeyCode));

        internal void HandleInput()
        {
            try
            {
                if (!_firstUpdateLogged)
                {
                    _firstUpdateLogged = true;
                    FileLog.Write($"Key handler active. ADM: {AdmPresent}, Multiplayer: {MultiplayerPresent}");
                }
                // Diagnostica: registra le prime combinazioni con Ctrl premute, per capire cosa arriva al gioco
                if (_keyDiagCount < 30 && Input.anyKeyDown &&
                    (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl)))
                {
                    foreach (var kc in AllKeys)
                    {
                        if ((int)kc >= 323) break; // mouse e joystick esclusi
                        if (Input.GetKeyDown(kc) && kc != KeyCode.LeftControl && kc != KeyCode.RightControl)
                        {
                            _keyDiagCount++;
                            FileLog.Write($"Key: Ctrl+{kc}" +
                                          ((Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)) ? " (Shift held)" : "") +
                                          ((Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt)) ? " (Alt held)" : ""));
                        }
                    }
                }
                if (Pressed(KeyCycleScenario.Value))
                {
                    int count = SinkingApi.BreakHandler != null ? 7 : 6;
                    int cur = (int)ForceScenario.Value;
                    if (cur >= count) cur = 0;
                    var next = (Scenario)((cur + 1) % count);
                    ForceScenario.Value = next;
                    Toast("Sinking Variety - forced scenario: " + next);
                }
                if (Pressed(KeySinkSelected.Value))
                {
                    if (MultiplayerPresent && IsMultiplayerSession())
                    {
                        Toast("Sinking Variety - test command disabled in multiplayer");
                        return;
                    }
                    var obj = Singleton<RenderPosition>.Instance?.getSelectedObject();
                    var comp = obj != null ? obj.Compartments : null;
                    if (comp == null || comp._isSinking)
                    {
                        Toast("Sinking Variety - no ship selected (or it is already sinking)");
                        return;
                    }
                    Toast($"Sinking Variety - sinking {obj.getUIDAndName()} ({ForceScenario.Value})");
                    comp.Sink(Compartments.SinkFocus.All);
                }
            }
            catch (Exception ex)
            {
                if (!_inputErrorLogged)
                {
                    _inputErrorLogged = true;
                    Log.LogWarning("Input: " + ex);
                    FileLog.Write("ERROR input: " + ex);
                }
            }
        }

        /// <summary>
        /// Tasto principale premuto in questo frame, modificatori richiesti tenuti (destra o sinistra)
        /// e Ctrl/Shift/Alt non richiesti rilasciati.
        /// </summary>
        private static bool Pressed(KeyboardShortcut k)
        {
            if (k.MainKey == KeyCode.None || !Input.GetKeyDown(k.MainKey)) return false;
            bool wantCtrl = false, wantShift = false, wantAlt = false;
            foreach (var m in k.Modifiers)
            {
                switch (m)
                {
                    case KeyCode.LeftControl: case KeyCode.RightControl: wantCtrl = true; break;
                    case KeyCode.LeftShift: case KeyCode.RightShift: wantShift = true; break;
                    case KeyCode.LeftAlt: case KeyCode.RightAlt: case KeyCode.AltGr: wantAlt = true; break;
                    default: if (!Input.GetKey(m)) return false; break;
                }
            }
            bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            bool alt = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt) || Input.GetKey(KeyCode.AltGr);
            return ctrl == wantCtrl && shift == wantShift && alt == wantAlt;
        }

        private static bool IsMultiplayerSession()
        {
            // Senza dipendere dalle API del mod multiplayer: se è caricato, consideriamo
            // la sessione "multiplayer" solo se esiste un oggetto NetworkManager attivo.
            try
            {
                var t = AccessTools.TypeByName("SeapowerMultiplayer.NetworkManager");
                if (t == null) return false;
                var inst = AccessTools.Property(t, "Instance")?.GetValue(null);
                if (inst == null) return false;
                var conn = AccessTools.Property(t, "IsConnected")?.GetValue(inst);
                return conn is bool b && b;
            }
            catch { return false; }
        }

        internal void Toast(string msg)
        {
            _toast = msg;
            _toastUntil = Time.realtimeSinceStartup + 4f;
            Log.LogInfo(msg);
            FileLog.Write(msg);
        }

        private GUIStyle _style;

        internal void DrawGUI()
        {
            if (_style == null)
            {
                _style = new GUIStyle(GUI.skin.label) { fontSize = 14 };
                _style.normal.textColor = Color.white;
            }
            float y = 60f;
            if (_toast != null && Time.realtimeSinceStartup < _toastUntil)
            {
                GUI.Label(new Rect(20f, y, 900f, 24f), _toast, _style);
                y += 22f;
            }
            if (ShowOverlay.Value)
            {
                foreach (var line in SinkController.OverlayLines())
                {
                    GUI.Label(new Rect(20f, y, 900f, 22f), line, _style);
                    y += 20f;
                }
            }
        }
    }

    /// <summary>
    /// Entry point for Anchor Chain (Steam Workshop install). Anchor Chain only starts classes that implement
    /// IAnchorChainMod, so this adds the BepInEx plugin to the BepInEx manager object, like other Workshop code mods.
    /// A copy in BepInEx/plugins is detected and not loaded twice.
    /// </summary>
    [AnchorChain.ACPlugin(Plugin.Guid, Plugin.Name, Plugin.Version)]
    public class AnchorChainEntry : AnchorChain.IAnchorChainMod
    {
        public void TriggerEntryPoint()
        {
            // The optional Break in Two module references this assembly: make sure it resolves to the copy
            // that Anchor Chain loaded with Assembly.LoadFile.
            var self = typeof(Plugin).Assembly;
            AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
                new System.Reflection.AssemblyName(args.Name).Name == self.GetName().Name ? self : null;

            var mgr = BepInEx.Bootstrap.Chainloader.ManagerObject;
            if (mgr == null)
            {
                UnityEngine.Debug.LogWarning("[Sinking Variety] BepInEx manager object not found; not started.");
                return;
            }
            if (BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(Plugin.Guid) || mgr.GetComponent<Plugin>() != null)
            {
                UnityEngine.Debug.LogWarning("[Sinking Variety] already loaded (a copy is also in BepInEx/plugins); keep only one copy.");
                return;
            }
            mgr.AddComponent<Plugin>();
        }
    }

    /// <summary>Componente separato dal manager di BepInEx: legge i tasti e disegna i messaggi.</summary>
    internal sealed class InputRunner : MonoBehaviour
    {
        private void Update() => Plugin.Instance?.HandleInput();
        private void OnGUI() => Plugin.Instance?.DrawGUI();
    }

    internal static class FileLog
    {
        private static string _path;
        private static readonly object Lock = new object();

        public static void Init(string path)
        {
            _path = path;
            try { System.IO.File.WriteAllText(_path, ""); } catch { _path = null; }
        }

        public static void Write(string msg)
        {
            if (_path == null) return;
            try
            {
                lock (Lock)
                    System.IO.File.AppendAllText(_path, DateTime.Now.ToString("HH:mm:ss") + "  " + msg + System.Environment.NewLine);
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(Compartments), nameof(Compartments.Sink))]
    internal static class Patch_Sink
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static void Prefix(Compartments __instance, out bool __state)
        {
            __state = __instance._isSinking;
        }

        // Gira dopo Alternative Damage Model (che ripristina il baricentro) e dopo il mod
        // multiplayer (che decide se l'affondamento è permesso su questo client).
        [HarmonyPostfix]
        [HarmonyAfter(Plugin.AdmGuid, Plugin.MpGuid)]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(Compartments __instance, bool __state)
        {
            if (!__state && __instance._isSinking)
                SinkController.OnSinkStarted(__instance);
        }
    }

    [HarmonyPatch(typeof(Compartments), nameof(Compartments.OnFixedUpdate))]
    internal static class Patch_OnFixedUpdate
    {
        [HarmonyPostfix]
        [HarmonyAfter(Plugin.AdmGuid)]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(Compartments __instance)
        {
            if (__instance._isSinking)
                SinkController.OnFixedUpdate(__instance);
        }
    }

    /// <summary>
    /// 0.4.0: the killing blow. The game destroys the ship (kill explosion) and may leave her afloat for minutes;
    /// from that moment she starts sinking, with the slow settling phase.
    /// </summary>
    [HarmonyPatch(typeof(Compartments), nameof(Compartments.DestroyByExplosion))]
    internal static class Patch_DestroyByExplosion
    {
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(Compartments __instance)
        {
            try
            {
                if (!Plugin.Enabled.Value || !Plugin.SinkAtMortalBlow.Value || __instance == null || __instance._isSinking) return;
                var ob = __instance._baseObject;
                if (ob == null || !(ob is Vessel) || ob is Submarine) return;
                FileLog.Write($"[Sink] {ob.getUIDAndName()}: destroyed by the killing blow, she starts to sink now");
                __instance.Sink(Compartments.SinkFocus.All);
            }
            catch (System.Exception ex) { FileLog.Write("ERROR DestroyByExplosion: " + ex.Message); }
        }
    }

    [HarmonyPatch(typeof(Compartments), nameof(Compartments.DebugRessurect))]
    internal static class Patch_DebugRessurect
    {
        [HarmonyPostfix]
        private static void Postfix(Compartments __instance) => SinkController.Forget(__instance);
    }
}
