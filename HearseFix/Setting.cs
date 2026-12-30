using System.Collections.Generic;
using Colossal;
using Colossal.IO.AssetDatabase;
using Game.Modding;
using Game.Settings;

namespace HearseFix
{
    [FileLocation("ModsSettings/" + nameof(HearseFix) + "/" + nameof(HearseFix))]
    [SettingsUIGroupOrder(kScanGroup, kFixGroup)]
    [SettingsUIShowGroupName(kScanGroup, kFixGroup)]
    public class Setting : ModSetting
    {
        public const string kSection = "Main";
        public const string kScanGroup = "Scan";
        public const string kFixGroup = "Fix";
        public const int kDefaultWaitMonths = 3;

        public Setting(IMod mod) : base(mod) { }

        // Greys out the fix controls when the game version isn't the one this build was tested on.
        public bool FixDisabled() => !Mod.VersionSupported;

        [SettingsUIButton]
        [SettingsUISection(kSection, kScanGroup)]
        public bool Scan { set { HearseFixSystem.Request(HearseFixSystem.HearseAction.Scan); } }

        [SettingsUISection(kSection, kScanGroup)]
        public string LastResult => HearseFixSystem.LastSummary;

        [SettingsUIButton]
        [SettingsUIConfirmation]
        [SettingsUISection(kSection, kFixGroup)]
        [SettingsUIDisableByCondition(typeof(Setting), nameof(FixDisabled))]
        public bool FixNow { set { HearseFixSystem.Request(HearseFixSystem.HearseAction.Fix); } }

        [SettingsUISection(kSection, kFixGroup)]
        [SettingsUIDisableByCondition(typeof(Setting), nameof(FixDisabled))]
        public bool AutoFix { get; set; } = true;

        /// <summary>In-game months (days on the clock) a body must wait before the fix may remove it.</summary>
        [SettingsUISection(kSection, kFixGroup)]
        [SettingsUISlider(min = 1, max = 6, step = 1, unit = "integer")]
        [SettingsUIDisableByCondition(typeof(Setting), nameof(FixDisabled))]
        public int WaitMonths { get; set; } = kDefaultWaitMonths;

        /// <summary>The automatic run uses the button's rule: any body past the wait, whatever the reason. Off by default.</summary>
        [SettingsUISection(kSection, kFixGroup)]
        [SettingsUIDisableByCondition(typeof(Setting), nameof(FixDisabled))]
        public bool AutoAnyReason { get; set; }

        public override void SetDefaults()
        {
            AutoFix = true;
            WaitMonths = kDefaultWaitMonths;
            AutoAnyReason = false;
        }
    }

    public class LocaleEN : IDictionarySource
    {
        private readonly Setting m_Setting;
        public LocaleEN(Setting setting) { m_Setting = setting; }

        public IEnumerable<KeyValuePair<string, string>> ReadEntries(IList<IDictionaryEntryError> errors, Dictionary<string, int> indexCounts)
        {
            return new Dictionary<string, string>
            {
                { m_Setting.GetSettingsLocaleID(), "Hearse Fix" },
                { m_Setting.GetOptionTabLocaleID(Setting.kSection), "Main" },
                { m_Setting.GetOptionGroupLocaleID(Setting.kScanGroup), "Diagnose" },
                { m_Setting.GetOptionGroupLocaleID(Setting.kFixGroup), "Fix" },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.Scan)), "Scan dead cims waiting for a hearse" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.Scan)),
                    "Lists every dead cim waiting for a hearse, by building: which ones are stuck because of the game, and how many more the button below would remove. Full details go to the HearseFix log. Runs when the game is unpaused." },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.LastResult)), "Last result" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.LastResult)), "Summary of the last scan or fix. Reopen options to refresh." },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.FixNow)), "Remove long-waiting dead now" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.FixNow)),
                    "Removes every dead cim that has waited at least the months set in Wait before removing for a hearse, without one ever being sent, whatever the reason: a game bug, but also no cemetery, full cemeteries, district limits or traffic. Bodies that died more recently aren't touched yet, so clicking it right away may remove nothing. The automatic option below only removes bodies that are stuck because of the game." },
                { m_Setting.GetOptionWarningLocaleID(nameof(Setting.FixNow)), "Remove every dead cim that has waited longer than the time set in Wait before removing, whatever the reason? This includes dead the game would collect once you fix your cemeteries, districts or traffic. Save a backup first." },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.AutoFix)), "Remove stuck dead automatically" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.AutoFix)),
                    "Every ~3 in-game hours, removes only dead cims stuck because of the game: bodies that have waited the months set in Wait before removing with no hearse ever sent, the last day or so of it while a cemetery or crematorium that may serve them had free hearses, and bodies with no location at all. Dead waiting because of no cemetery, full cemeteries, district limits or traffic are left alone." },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.AutoAnyReason)), "Automatic: skip the extra check" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.AutoAnyReason)),
                    "Off by default. When on, the automatic option doesn't wait for its extra check after you load a city: shortly after loading, and every ~3 in-game hours after that, it removes every dead cim that has waited longer than Wait before removing, as long as a cemetery or crematorium that may serve it can send a hearse right now. Without a working cemetery for them (none built, full, all hearses out, or limited to other districts), the dead still stay. Handy for short play sessions in a city with its deathcare in order." },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.WaitMonths)), "Wait before removing (in-game months)" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.WaitMonths)),
                    "How long a dead cim must have waited for a hearse, with none ever sent, before the button or the automatic option may remove it. The game keeps trying to send one all that time, less and less often. Lower is faster; higher gives the game, and you, more time. A full cemetery shows itself quickly anyway: hundreds of hearse icons." },
            };
        }

        public void Unload() { }
    }
}
