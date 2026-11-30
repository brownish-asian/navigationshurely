using System.Collections.Generic;

namespace navigationshurely.terminal
{
    /// <summary>Serializable representation of the in-memory terminal filesystem.</summary>
    public sealed class FileSystemSnapshot
    {
        public List<FileSystemEntrySnapshot> Entries { get; set; } = new();
        public string ActiveProfileName { get; set; } = "default_profile";
        public string WorkingDirectoryPath { get; set; } = string.Empty;
    }

    public sealed class FileSystemEntrySnapshot
    {
        // Values are: directory, profile, text, config, design, or animation.
        public string Kind { get; set; } = string.Empty;
        // Directories use their Name; files use their complete Title/filename.
        public string Name { get; set; } = string.Empty;
        public string Content { get; set; } = string.Empty;
        public string ConfigIdentifier { get; set; } = string.Empty;
        public string ProfileBackgroundImagePath { get; set; } = string.Empty;
        public List<FileSystemEntrySnapshot> Children { get; set; } = new();
        public DesignElementSnapshot? Design { get; set; }
        public AnimationRuleSnapshot? Animation { get; set; }
    }

    public sealed class DesignElementSnapshot
    {
        public string Kind { get; set; } = "Text";
        public double Left { get; set; } = 120;
        public double Top { get; set; } = 120;
        public double Width { get; set; } = 240;
        public double Height { get; set; } = 100;
        public double FontSize { get; set; } = 24;
        public double Opacity { get; set; } = 1;
        public double BorderThickness { get; set; } = 1;
        public double CornerRadius { get; set; }
        public double ShadowBlur { get; set; }
        public double ShadowDepth { get; set; } = 2;
        public int ZIndex { get; set; } = 10;
        public double Value { get; set; } = 50;
        public string Text { get; set; } = string.Empty;
        public string Foreground { get; set; } = "#FFFFFFFF";
        public string Background { get; set; } = "#00000000";
        public string Border { get; set; } = "#FFFFFFFF";
        public string ShadowColor { get; set; } = "#99000000";
        public string ImagePath { get; set; } = string.Empty;
        public bool IncludeInBackgroundCycle { get; set; }
    }

    public sealed class AnimationRuleSnapshot
    {
        public string Target { get; set; } = string.Empty;
        public string Trigger { get; set; } = "all";
        public string Effect { get; set; } = "fade";
        public int DurationMs { get; set; } = 350;
    }
}
