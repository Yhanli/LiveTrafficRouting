using System.Globalization;
using Colossal.IO.AssetDatabase;
using Game.Modding;
using Game.Settings;

namespace LiveTrafficRouting
{
    /// <summary>How strongly drivers react to live traffic. Shown as a dropdown. Auto (v1.1) is last so saved values keep their meaning.</summary>
    public enum TrafficAwareness
    {
        Off,
        Relaxed,
        Balanced,
        Eager,
        Custom,
        Auto,
    }

    /// <summary>How long to keep statistics (all cities together).</summary>
    public enum KeepStatistics
    {
        OneMonth,
        ThreeMonths,
        OneYear,
        ThreeYears,
        TenYears,
        Unlimited,
    }

    /// <summary>All slider values of one setup.</summary>
    internal struct Tuning
    {
        public float LiveTrust;          // %
        public float ReactionSpeed;      // %
        public float PenaltyStrength;    // %
        public float AvoidanceLimit;     // times slower
        public float RerouteShare;       // %
        public float RerouteThreshold;   // %
        public float Spread;             // % (v1.1: forecast of where drivers are about to go)
        public float Neighbourhoods;     // % (v1.1: keep through traffic out of local streets)

        public Tuning(float liveTrust, float reactionSpeed, float penaltyStrength, float avoidanceLimit, float rerouteShare,
            float rerouteThreshold, float spread, float neighbourhoods)
        {
            LiveTrust = liveTrust;
            ReactionSpeed = reactionSpeed;
            PenaltyStrength = penaltyStrength;
            AvoidanceLimit = avoidanceLimit;
            RerouteShare = rerouteShare;
            RerouteThreshold = rerouteThreshold;
            Spread = spread;
            Neighbourhoods = neighbourhoods;
        }

        public bool Matches(Tuning b) =>
            LiveTrust == b.LiveTrust && ReactionSpeed == b.ReactionSpeed && PenaltyStrength == b.PenaltyStrength &&
            AvoidanceLimit == b.AvoidanceLimit && RerouteShare == b.RerouteShare && RerouteThreshold == b.RerouteThreshold &&
            Spread == b.Spread && Neighbourhoods == b.Neighbourhoods;
    }

    /// <summary>
    /// Picking a preset fills in the sliders. Changing a slider by hand switches the preset to Custom
    /// (unless the values happen to match the preset). The sliders are greyed out when the mod is Off or on Auto.
    /// </summary>
    [FileLocation(nameof(LiveTrafficRouting))]
    [SettingsUIGroupOrder(TrafficGroup, DebugGroup)]
    [SettingsUIShowGroupName(DebugGroup)]
    internal sealed class LiveTrafficSettings : ModSetting
    {
        internal const string GeneralSection = "General";
        internal const string TrafficGroup = "Traffic";
        internal const string DebugGroup = "Debug";

        // v1 presets, from same-save A/B tests against the mod off (2-3 game days each):
        //  - Relaxed  = the old Balanced: jam warnings -42%, queues and speed unchanged, +8% on local streets.
        //  - Balanced = the old Eager v2: queues -28%, speed +3%, jam warnings -87%, +10% on local streets.
        //  - Eager    = the tested "max" setup: queues -38%, speed +6%, but +33% on local streets.
        // v1.1 adds "spread over detours" and "keep out of neighbourhoods" (first guesses, to be set by A/B tests).
        internal static readonly Tuning kRelaxed = new Tuning(75f, 50f, 100f, 10f, 30f, 30f, 25f, 50f);
        internal static readonly Tuning kBalanced = new Tuning(100f, 80f, 250f, 50f, 75f, 15f, 50f, 50f);
        internal static readonly Tuning kEager = new Tuning(100f, 100f, 1000f, 100f, 100f, 15f, 50f, 75f);

        private bool m_IsLoadingDefaults;
        private TrafficAwareness m_Awareness;
        private Tuning m_Tuning;
        private bool m_LogStatistics;
        private bool m_ShowStatistics;
        private bool m_CargoTripLimit;
        private bool m_CargoShareTrucks;
        private bool m_KeepRunningOnPopups;
        private KeepStatistics m_KeepStatisticsFor;
        // The last preset picked in the dropdown, also while loading. Used to re-apply a preset whose values
        // changed in a mod update (otherwise the old saved slider values would turn it into "Custom").
        private TrafficAwareness m_PickedAwareness;

        internal LiveTrafficSettings(IMod mod) : base(mod)
        {
            SetDefaults();
        }

        [SettingsUISection(GeneralSection, TrafficGroup)]
        public TrafficAwareness Awareness
        {
            get => m_Awareness;
            set
            {
                m_PickedAwareness = value;
                if (m_Awareness == value) return;
                m_Awareness = value;
                if (TryGetPreset(value, out Tuning preset)) m_Tuning = preset;
                Save();
            }
        }

        [SettingsUISection(GeneralSection, TrafficGroup)]
        [SettingsUISlider(min = 0f, max = 100f, step = 5f, unit = Game.UI.Unit.kPercentage)]
        [SettingsUIDisableByCondition(typeof(LiveTrafficSettings), nameof(SlidersDisabled))]
        public float LiveTrust
        {
            get => m_Tuning.LiveTrust;
            set => SetSlider(ref m_Tuning.LiveTrust, value);
        }

        [SettingsUISection(GeneralSection, TrafficGroup)]
        [SettingsUISlider(min = 10f, max = 100f, step = 5f, unit = Game.UI.Unit.kPercentage)]
        [SettingsUIDisableByCondition(typeof(LiveTrafficSettings), nameof(SlidersDisabled))]
        public float ReactionSpeed
        {
            get => m_Tuning.ReactionSpeed;
            set => SetSlider(ref m_Tuning.ReactionSpeed, value);
        }

        // Multiplies the extra time a jam adds (100% = as measured).
        [SettingsUISection(GeneralSection, TrafficGroup)]
        [SettingsUISlider(min = 25f, max = 1000f, step = 25f, unit = Game.UI.Unit.kPercentage)]
        [SettingsUIDisableByCondition(typeof(LiveTrafficSettings), nameof(SlidersDisabled))]
        public float PenaltyStrength
        {
            get => m_Tuning.PenaltyStrength;
            set => SetSlider(ref m_Tuning.PenaltyStrength, value);
        }

        // How many times slower than normal a jammed road may look (2x-100x). The pathfinder can represent up to
        // 256x (FlowOffset is a byte); beyond ~50x a jammed road is effectively closed to route planning.
        [SettingsUISection(GeneralSection, TrafficGroup)]
        [SettingsUISlider(min = 2f, max = 100f, step = 1f)]
        [SettingsUICustomFormat(fractionDigits = 0, maxValueWithFraction = 0f, separateThousands = false)]
        [SettingsUIDisableByCondition(typeof(LiveTrafficSettings), nameof(SlidersDisabled))]
        public float AvoidanceLimit
        {
            get => m_Tuning.AvoidanceLimit;
            set => SetSlider(ref m_Tuning.AvoidanceLimit, value);
        }

        // Forecast of where drivers are about to go: roads many drivers are heading for look busier before they jam.
        [SettingsUISection(GeneralSection, TrafficGroup)]
        [SettingsUISlider(min = 0f, max = 100f, step = 5f, unit = Game.UI.Unit.kPercentage)]
        [SettingsUIDisableByCondition(typeof(LiveTrafficSettings), nameof(SlidersDisabled))]
        public float Spread
        {
            get => m_Tuning.Spread;
            set => SetSlider(ref m_Tuning.Spread, value);
        }

        // Local streets that get much more traffic than usual look slower, so through traffic stays on main roads.
        [SettingsUISection(GeneralSection, TrafficGroup)]
        [SettingsUISlider(min = 0f, max = 100f, step = 5f, unit = Game.UI.Unit.kPercentage)]
        [SettingsUIDisableByCondition(typeof(LiveTrafficSettings), nameof(SlidersDisabled))]
        public float Neighbourhoods
        {
            get => m_Tuning.Neighbourhoods;
            set => SetSlider(ref m_Tuning.Neighbourhoods, value);
        }

        [SettingsUISection(GeneralSection, TrafficGroup)]
        [SettingsUISlider(min = 0f, max = 100f, step = 5f, unit = Game.UI.Unit.kPercentage)]
        [SettingsUIDisableByCondition(typeof(LiveTrafficSettings), nameof(SlidersDisabled))]
        public float RerouteShare
        {
            get => m_Tuning.RerouteShare;
            set => SetSlider(ref m_Tuning.RerouteShare, value);
        }

        [SettingsUISection(GeneralSection, TrafficGroup)]
        [SettingsUISlider(min = 10f, max = 100f, step = 5f, unit = Game.UI.Unit.kPercentage)]
        [SettingsUIDisableByCondition(typeof(LiveTrafficSettings), nameof(SlidersDisabled))]
        public float RerouteThreshold
        {
            get => m_Tuning.RerouteThreshold;
            set => SetSlider(ref m_Tuning.RerouteThreshold, value);
        }

        // Cargo trip limit (CargoTripLimitSystem): keep cargo stations' own truck-trip queues under the game's
        // "closed to exports" limit. On by default (2026-12-06); only works while the mod is on.
        [SettingsUISection(GeneralSection, TrafficGroup)]
        public bool CargoTripLimit
        {
            get => m_CargoTripLimit;
            set
            {
                if (m_CargoTripLimit == value) return;
                m_CargoTripLimit = value;
                Save();
            }
        }

        // Gradual truck sharing between cargo stations (CargoSharingSystem). On by default (2026-12-06, with the trip limit); only works while the mod is on.
        // (An older on/off "Spread trucks over cargo stations" option made things worse and was removed, 2026-12-02.)
        [SettingsUISection(GeneralSection, TrafficGroup)]
        public bool CargoShareTrucks
        {
            get => m_CargoShareTrucks;
            set
            {
                if (m_CargoShareTrucks == value) return;
                m_CargoShareTrucks = value;
                Save();
            }
        }

        [SettingsUISection(GeneralSection, DebugGroup)]
        public bool ShowStatistics
        {
            get => m_ShowStatistics;
            set
            {
                if (m_ShowStatistics == value) return;
                m_ShowStatistics = value;
                Save();
            }
        }

        // Statistics panel placement, set from the panel itself (not shown in Options). Pinned: Esc doesn't close it.
        // Position in screen pixels of the panel's top-left corner; "" = the default spot under the top-left buttons.
        private bool m_PanelPinned;
        private string m_PanelPosition = "";

        [SettingsUIHidden]
        public bool PanelPinned
        {
            get => m_PanelPinned;
            set
            {
                if (m_PanelPinned == value) return;
                m_PanelPinned = value;
                Save();
            }
        }

        [SettingsUIHidden]
        public string PanelPosition
        {
            get => m_PanelPosition;
            set
            {
                value = value ?? "";
                if (m_PanelPosition == value) return;
                m_PanelPosition = value;
                Save();
            }
        }

        // Milestone ("city upgrade") popups pause the game, which stops a statistics test. Only shown with the panel on.
        [SettingsUISection(GeneralSection, DebugGroup)]
        [SettingsUIHideByCondition(typeof(LiveTrafficSettings), nameof(IsStatisticsOff))]
        public bool KeepRunningOnPopups
        {
            get => m_KeepRunningOnPopups;
            set
            {
                if (m_KeepRunningOnPopups == value) return;
                m_KeepRunningOnPopups = value;
                Save();
            }
        }

        public bool IsStatisticsOff() => !m_ShowStatistics;

        [SettingsUISection(GeneralSection, DebugGroup)]
        [SettingsUIHideByCondition(typeof(LiveTrafficSettings), nameof(IsStatisticsOff))]
        [SettingsUIWarning(typeof(LiveTrafficSettings), nameof(IsKeepingVeryLong))]
        public KeepStatistics KeepStatisticsFor
        {
            get => m_KeepStatisticsFor;
            set
            {
                if (m_KeepStatisticsFor == value) return;
                m_KeepStatisticsFor = value;
                Save();
            }
        }

        /// <summary>Shows the warning icon: the files can get large and slow down loading.</summary>
        public bool IsKeepingVeryLong() => m_KeepStatisticsFor == KeepStatistics.TenYears || m_KeepStatisticsFor == KeepStatistics.Unlimited;

        /// <summary>Game hours to keep (one row per game hour).</summary>
        internal int KeepHours()
        {
            switch (m_KeepStatisticsFor)
            {
                case KeepStatistics.OneMonth: return 30 * 24;
                case KeepStatistics.ThreeMonths: return 90 * 24;
                case KeepStatistics.ThreeYears: return 3 * 365 * 24;
                case KeepStatistics.TenYears: return 10 * 365 * 24;
                case KeepStatistics.Unlimited: return int.MaxValue;
                default: return 365 * 24;
            }
        }


        [SettingsUISection(GeneralSection, DebugGroup)]
        public bool LogStatistics
        {
            get => m_LogStatistics;
            set
            {
                if (m_LogStatistics == value) return;
                m_LogStatistics = value;
                Save();
            }
        }

        [SettingsUISection(GeneralSection, DebugGroup)]
        [SettingsUIButton]
        public bool ResetSettings
        {
            set
            {
                SetDefaults();
                ApplyAndSave();
            }
        }

        public bool IsOff() => m_Awareness == TrafficAwareness.Off;

        /// <summary>The sliders do nothing when the mod is off, and Auto picks its own values.</summary>
        public bool SlidersDisabled() => m_Awareness == TrafficAwareness.Off || m_Awareness == TrafficAwareness.Auto;

        internal bool IsAuto => m_Awareness == TrafficAwareness.Auto;

        /// <summary>The values in use right now: the sliders, or Auto's current setup.</summary>
        private Tuning Active => IsAuto ? AutoTuner.Current : m_Tuning;

        /// <summary>Describes the active setup, for statistics runs: a run = one setup.</summary>
        internal string RunLabel()
        {
            if (m_Awareness == TrafficAwareness.Off) return "Native (mod off)";
            // Auto changes its values every game hour: it is one run, the hour's values go in their own column.
            string cargo = (m_CargoTripLimit ? " + cargo trip limit" : "") + (m_CargoShareTrucks ? " + truck sharing" : "");
            if (IsAuto) return "Auto (self-tuning)" + cargo;
            return Describe(m_Awareness.ToString(), m_Tuning) + cargo;
        }

        internal static string Describe(string name, Tuning t)
        {
            return string.Format(CultureInfo.InvariantCulture,
                "{0}: live {1:0}%, react {2:0}%, penalty {3:0}%, cap {4:0}x, nav {5:0}%, re-route at +{6:0}%, spread {7:0}%, neighbourhoods {8:0}%",
                name, t.LiveTrust, t.ReactionSpeed, t.PenaltyStrength, t.AvoidanceLimit, t.RerouteShare, t.RerouteThreshold, t.Spread, t.Neighbourhoods);
        }

        /// <summary>
        /// After loading: if a preset was picked, use its current values. A mod update can change a preset's values;
        /// the saved slider values are the old ones and would otherwise switch the dropdown to Custom.
        /// </summary>
        internal void ReapplyPickedPreset()
        {
            if (!TryGetPreset(m_PickedAwareness, out Tuning preset)) return;
            if (m_Awareness == m_PickedAwareness && m_Tuning.Matches(preset)) return;
            m_Awareness = m_PickedAwareness;
            m_Tuning = preset;
            Save();
        }

        internal bool IsActive => m_Awareness != TrafficAwareness.Off;

        /// <summary>Route-cost tuning used by the traffic system.</summary>
        internal void GetTuning(out float liveTrust, out float reactionSpeed, out float maxSlowdownFactor, out float penaltyStrength)
        {
            Tuning t = Active;
            penaltyStrength = t.PenaltyStrength / 100f;
            liveTrust = t.LiveTrust / 100f;
            reactionSpeed = t.ReactionSpeed / 100f;
            maxSlowdownFactor = t.AvoidanceLimit;
        }

        /// <summary>Forecast tuning: spread over detours and keep out of neighbourhoods, both 0-1.</summary>
        internal void GetForecastTuning(out float spread, out float neighbourhoods)
        {
            Tuning t = Active;
            spread = t.Spread / 100f;
            neighbourhoods = t.Neighbourhoods / 100f;
        }

        /// <summary>Mid-trip re-routing: share of drivers with live navigation, and how much slower the way ahead must get.</summary>
        internal void GetRerouteTuning(out float share, out float threshold)
        {
            Tuning t = Active;
            share = t.RerouteShare / 100f;
            threshold = t.RerouteThreshold / 100f;
        }

        public override void SetDefaults()
        {
            m_IsLoadingDefaults = true;
            m_Awareness = TrafficAwareness.Balanced;
            m_Tuning = kBalanced;
            m_LogStatistics = false;
            m_ShowStatistics = false;
            m_CargoTripLimit = true;
            m_CargoShareTrucks = true;
            m_KeepRunningOnPopups = true;
            m_KeepStatisticsFor = KeepStatistics.OneYear;
            m_PickedAwareness = TrafficAwareness.Balanced;
            m_IsLoadingDefaults = false;
        }

        private static bool TryGetPreset(TrafficAwareness awareness, out Tuning tuning)
        {
            switch (awareness)
            {
                case TrafficAwareness.Relaxed: tuning = kRelaxed; return true;
                case TrafficAwareness.Balanced: tuning = kBalanced; return true;
                case TrafficAwareness.Eager: tuning = kEager; return true;
                default: tuning = default; return false;
            }
        }

        private void SetSlider(ref float field, float value)
        {
            if (field == value) return;
            field = value;
            // Hand-tuned values no longer match the preset: show Custom. (Matching values keep the preset,
            // which also makes loading a saved file safe whatever order the properties are read in.)
            if (TryGetPreset(m_Awareness, out Tuning preset) && !m_Tuning.Matches(preset))
            {
                m_Awareness = TrafficAwareness.Custom;
            }
            Save();
        }

        private void Save()
        {
            if (!m_IsLoadingDefaults) ApplyAndSave();
        }
    }
}
