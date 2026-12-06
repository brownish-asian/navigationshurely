using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using navigationshurely.terminal;
using System.Threading.Tasks;

namespace navigationshurely.models
{
    /// <summary>
    /// The user's delta from AliasCatalogue's source-embedded defaults.
    /// CustomMappings adds aliases or replaces a default alias's verse;
    /// RemovedDefaultAliases records intentional removals (tombstones).
    /// </summary>
    public sealed class AliasOverrides
    {
        public Dictionary<string, int> CustomMappings { get; set; } = new(StringComparer.Ordinal);
        public List<string> RemovedDefaultAliases { get; set; } = new();
    }

    public class AppSettings
    {
        public string LastImageFilePath { get; set; }
        public int LastBookNumber { get; set; }
        public int LastChapterNumber { get; set; }
        public int LastVerseNumber { get; set; }
        public int LastTranslationNumber { get; set; }
        public double LastVerseFontSizeAdjustment { get; set; }

        public Layout LastPreferredLayout { get; set; }

        public bool LastOptionsHint { get; set; }

        // Existing settings files remain compatible: VerseReference retains the
        // same BookId/Chapter/VerseNumber JSON fields, while obsolete Verse text
        // and selection fields are safely ignored during deserialisation.
        public Dictionary<int, VerseReference> LastMarks { get; set; }

        // Runtime navigation features controlled from the admin terminal.
        public bool InstantSearchEnabled { get; set; }
        public bool ScrollWheelNavigationEnabled { get; set; }

        // Compact default-catalogue delta. Built-in aliases remain embedded in
        // AliasCatalogue and are never written to settings.json.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public AliasOverrides? AliasOverrides { get; set; }

        // Read-only migration input for pre-8.0 settings. SettingsGuy suppresses
        // this property when writing and clears it only after a successful save.
        // Null means absent; an explicitly empty dictionary is a meaningful legacy
        // state in which the user removed every alias.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, int>? AliasMappings { get; set; }

        // Persist the active profile and the complete virtual terminal filesystem.
        public string ActiveProfileName { get; set; } = "default_profile";
        public FileSystemSnapshot TerminalFileSystem { get; set; } = new();

        // The Windows identity (SID where available) that completed the one-time admin unlock.
        // SettingsGuy stores this file under the current user's LocalAppData,
        // and MainWindow also checks the stored identity so copied settings do not grant
        // admin access to a different Windows account.
        public string AdminVerifiedUserIdentity { get; set; } = string.Empty;

        // The terminal's revocation credential is stored as a salted PBKDF2 hash,
        // never as the original password. Older settings files deserialize these
        // properties as empty strings and remain compatible.
        public string AdminRevocationPasswordHash { get; set; } = string.Empty;
        public string AdminRevocationPasswordSalt { get; set; } = string.Empty;

        // Used for one-time migrations of persisted profile defaults.
        public int SettingsVersion { get; set; }

        public AppSettings()
        {
            LastImageFilePath = "images/dbw59.jpg";
            LastBookNumber = 1;
            LastChapterNumber = 1;
            LastVerseNumber = 1;
            LastTranslationNumber = 1;
            LastVerseFontSizeAdjustment = 0;
            LastMarks = new Dictionary<int, VerseReference>();
            LastPreferredLayout = Layout.Guided;
            LastOptionsHint = true;
        }
    }
}
