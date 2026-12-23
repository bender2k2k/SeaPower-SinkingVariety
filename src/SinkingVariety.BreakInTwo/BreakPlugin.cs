using System;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using SeaPower;

namespace SinkingVariety.BreakInTwo
{
    /// <summary>
    /// Modulo opzionale di Sinking Variety: aggiunge lo scenario "la nave si spezza in due".
    /// Per pubblicare senza questa funzione basta non distribuire SinkingVariety.BreakInTwo.dll.
    /// </summary>
    [BepInPlugin(Guid, Name, Version)]
    [BepInDependency(SinkingVariety.Plugin.Guid, BepInDependency.DependencyFlags.HardDependency)]
    public class BreakPlugin : BaseUnityPlugin
    {
        public const string Guid = "com.silvio.seapower.sinkingvariety.breakintwo";
        public const string Name = "Sinking Variety - Break in Two";
        public const string Version = "0.4.1";

        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<float> PTorpedoCritical, PMagazine, PKeelTorpedo, PKeelOther, PCriticalOther, PRecentInternal, PFlooding;
        internal static ConfigEntry<float> MinDisplacement;
        internal static ConfigEntry<float> MaxDisplacement;
        internal static ConfigEntry<float> Ragged;
        internal static ConfigEntry<bool> Caps;
        internal static ConfigEntry<bool> Effects;
        internal static ConfigEntry<float> Separation;
        internal static ConfigEntry<float> AftSpeedLoss;
        internal static ConfigEntry<float> ImmMagazine, ImmUnderwater;

        private void Awake()
        {
            Enabled = Config.Bind("BreakInTwo", "Enabled", true, "Enables the 'breaks in two' scenario. If false the module stays loaded but the scenario is never chosen.");
            const string sec = "Probabilities";
            const string range = " (0 = never, 1 = always)";
            PTorpedoCritical = Config.Bind(sec, "TorpedoCritical", 0.8f,
                new ConfigDescription("Chance of breaking in two when the ship is sunk outright by a critical underwater hit: torpedo, mine, depth charge." + range, new AcceptableValueRange<float>(0f, 1f)));
            PMagazine = Config.Bind(sec, "MagazineExplosion", 0.75f,
                new ConfigDescription("Chance when she sinks because of an internal explosion (magazines, launchers, fuel), either at once or because it broke her structure." + range, new AcceptableValueRange<float>(0f, 1f)));
            PKeelTorpedo = Config.Bind(sec, "KeelBrokenUnderwater", 0.7f,
                new ConfigDescription("Chance when the hull's structural strength was exhausted by an underwater weapon and she sinks later." + range, new AcceptableValueRange<float>(0f, 1f)));
            PKeelOther = Config.Bind(sec, "KeelBrokenOther", 0.35f,
                new ConfigDescription("Chance when the structural strength was exhausted by missiles, bombs or shells." + range, new AcceptableValueRange<float>(0f, 1f)));
            PCriticalOther = Config.Bind(sec, "CriticalOther", 0.25f,
                new ConfigDescription("Chance when she is sunk outright by a critical hit from a missile, bomb or shell." + range, new AcceptableValueRange<float>(0f, 1f)));
            PRecentInternal = Config.Bind(sec, "RecentInternalExplosion", 0.4f,
                new ConfigDescription("Chance when there was an internal explosion on board in the last 3 minutes, but she sinks from flooding." + range, new AcceptableValueRange<float>(0f, 1f)));
            PFlooding = Config.Bind(sec, "ProgressiveFlooding", 0.05f,
                new ConfigDescription("Base chance when she sinks from progressive flooding only. The actual value ranges from half to one and a half times this, depending on how much water is amidships." + range, new AcceptableValueRange<float>(0f, 1f)));
            MinDisplacement = Config.Bind("BreakInTwo", "MinDisplacement", 500f, "Minimum displacement (t) for a ship to break in two; smaller craft never do.");
            MaxDisplacement = Config.Bind("BreakInTwo", "MaxDisplacement", 100000f, "Maximum displacement (t) for a ship to break in two.");
            Ragged = Config.Bind("BreakInTwo", "RaggedEdge", 0.025f,
                new ConfigDescription("Raggedness of the fracture, as a fraction of the ship's length (0 = clean cut).", new AcceptableValueRange<float>(0f, 0.08f)));
            Caps = Config.Bind("BreakInTwo", "DarkSectionCaps", true, "Closes both broken ends with a dark surface, so the empty inside of the hull model is not visible.");
            Effects = Config.Bind("BreakInTwo", "Effects", true, "Explosion, fire, bubbles and oil at the break.");
            Separation = Config.Bind("BreakInTwo", "SeparationSpeed", 1.5f,
                new ConfigDescription("Forward push (m/s) given to the bow section when the ship breaks; it fades out in 6-12 s. The bow section keeps the ship's way in any case.", new AcceptableValueRange<float>(0f, 8f)));
            AftSpeedLoss = Config.Bind("BreakInTwo", "AftSpeedLoss", 0.3f,
                new ConfigDescription("Fraction of speed lost by the stern section (the original ship) when she breaks: 0 = none, 0.3 = loses 30%.", new AcceptableValueRange<float>(0f, 1f)));

            ImmMagazine = Config.Bind("Timing", "ImmediateMagazineExplosion", 1f,
                new ConfigDescription("When a magazine or other internal explosion breaks her, chance that she breaks at once and goes down fast (Hood, Invincible) instead of breaking late, when she is nearly gone." + range, new AcceptableValueRange<float>(0f, 1f)));
            ImmUnderwater = Config.Bind("Timing", "ImmediateUnderwaterCritical", 0.3f,
                new ConfigDescription("When a critical torpedo, mine or depth charge hit breaks her, chance that the whipping of the keel breaks her at once instead of late." + range, new AcceptableValueRange<float>(0f, 1f)));

            if (SinkingApi.ApiVersion < 1)
            {
                Logger.LogError("Sinking Variety is too old for this module.");
                return;
            }
            if (SinkingApi.ApiVersion < 5)
            {
                Logger.LogError("Sinking Variety is too old for this module (API 5 required).");
                return;
            }
            try
            {
                new Harmony(Guid).PatchAll(typeof(BreakPlugin).Assembly);
                if (!HitTracker.Ok) SinkingApi.Log("[Break] Blastzone fields not found: the cause of sinking is unknown, only ProgressiveFlooding is used");
            }
            catch (Exception ex) { SinkingApi.Log("ERROR [Break] hit tracking patch: " + ex); }

            SinkingApi.BreakChance = c => Get(c).Chance;
            SinkingApi.BreakReason = c => Get(c).Why;
            SinkingApi.BreakImmediateChance = c => Get(c).Immediate;
            SinkingApi.BreakCut = (c, def) => Get(c).CutZ;
            SinkingApi.BreakHandler = Breaker.Break;
            SinkingApi.BreakPrecursor = Breaker.Precursor;
            SinkingApi.Log($"{Name} {Version} registered.");
            Logger.LogInfo($"{Name} {Version} registered.");
        }

        // Il plugin base chiede probabilità, motivo e taglio in sequenza nello stesso istante: si valuta una volta sola
        private static Compartments _lastC;
        private static float _lastFrame = -1f;
        private static HitTracker.Verdict _last;

        internal static HitTracker.Verdict Get(Compartments c)
        {
            if (c == _lastC && UnityEngine.Time.frameCount == (int)_lastFrame) return _last;
            var v = new HitTracker.Verdict { Chance = 0f, CutZ = float.NaN, Why = "module disabled" };
            if (Enabled.Value)
            {
                float d = c._displacement;
                if (d < MinDisplacement.Value || d > MaxDisplacement.Value)
                    v.Why = $"displacement {d:0} t outside the limits";
                else
                    v = HitTracker.Judge(c);
            }
            _lastC = c; _lastFrame = UnityEngine.Time.frameCount; _last = v;
            return v;
        }
    }

    /// <summary>
    /// Entry point for Anchor Chain (Steam Workshop install). Loaded after Sinking Variety, and skipped by
    /// Anchor Chain if Sinking Variety is missing.
    /// </summary>
    [AnchorChain.ACPlugin(BreakPlugin.Guid, BreakPlugin.Name, BreakPlugin.Version, null, new[] { SinkingVariety.Plugin.Guid })]
    public class AnchorChainEntry : AnchorChain.IAnchorChainMod
    {
        public void TriggerEntryPoint()
        {
            var mgr = BepInEx.Bootstrap.Chainloader.ManagerObject;
            if (mgr == null)
            {
                UnityEngine.Debug.LogWarning("[Sinking Variety - Break in Two] BepInEx manager object not found; not started.");
                return;
            }
            if (BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(BreakPlugin.Guid) || mgr.GetComponent<BreakPlugin>() != null)
            {
                UnityEngine.Debug.LogWarning("[Sinking Variety - Break in Two] already loaded (a copy is also in BepInEx/plugins); keep only one copy.");
                return;
            }
            mgr.AddComponent<BreakPlugin>();
        }
    }
}
