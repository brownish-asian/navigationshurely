using navigationshurely.models;
using System;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;

namespace navigationshurely.terminal
{
    public class Profile : StorageFacility, INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        public Profile(string name) : this(name, true)
        {
        }

        internal Profile(
            string name,
            bool initialiseConfigurations)
            : base(name)
        {
            if (!initialiseConfigurations)
                return;

            CreateDefaultConfigurations();
        }

        public Config GetControlConfig(Controls control)
        {
            if (!Enum.IsDefined(typeof(Controls), control))
            {
                throw new ArgumentOutOfRangeException(nameof(control));
            }

            return AskForConfig(control.ToString())
                ?? throw new InvalidOperationException(
                    $"Profile '{Name}' has no configuration for '{control}'.");
        }

        public Config TitleBoxConfig => GetControlConfig(Controls.TitleBox);
        public Config TranslationBoxConfig => GetControlConfig(Controls.TranslationBox);
        public Config FrequencyBoxConfig => GetControlConfig(Controls.FrequencyBox);
        public Config AliasBoxConfig => GetControlConfig(Controls.AliasBox);
        public Config ModeBoxConfig => GetControlConfig(Controls.ModeBox);
        public Config VerseBoxConfig => GetControlConfig(Controls.VerseBox);
        public Config GuidedHudConfig => GetControlConfig(Controls.GuidedHud);
        public Config RightListConfig => GetControlConfig(Controls.RightList);
        public Config BottomListConfig => GetControlConfig(Controls.BottomList);
        public Config EnterBoxConfig => GetControlConfig(Controls.EnterBox);
        public Config GuidedSearchBoxConfig => GetControlConfig(Controls.GuidedSearchBox);
        public Config BufferBoxConfig => GetControlConfig(Controls.BufferBox);
        public Config TerminalConfig => GetControlConfig(Controls.Terminal);

        /// <summary>
        /// Restores this profile to its factory state. The Profile instance is
        /// deliberately retained so references to the active profile remain
        /// valid; all user-created files/directories and old configs are removed.
        /// </summary>
        public void ResetToDefaults()
        {
            foreach (Data child in Children.ToList())
            {
                if (child is Config config)
                    config.PropertyChanged -= Config_PropertyChanged;

                RemoveData(child);
            }

            CreateDefaultConfigurations();

            // The profile object itself remains the same, but each Config file
            // has been recreated. A null property name tells WPF that all of
            // the config getters above need to be resolved again.
            OnPropertyChanged(null);
        }

        private void CreateDefaultConfigurations()
        {
            foreach (Controls control in Enum.GetValues(typeof(Controls)))
            {
                var config = new Config(control);
                config.PropertyChanged += Config_PropertyChanged;
                AddData(config);
            }
        }

        internal void AttachConfigObservers()
        {
            foreach (Config config in Children.OfType<Config>())
            {
                config.PropertyChanged -= Config_PropertyChanged;
                config.PropertyChanged += Config_PropertyChanged;
            }
        }

        private void Config_PropertyChanged(
            object? sender,
            PropertyChangedEventArgs e)
        {
            // Config bindings update their own properties directly. Bubble
            // colour changes as an ActiveProfile notification as well, so the
            // state-driven highlights in MainWindow can re-apply the new accent.
            if (e.PropertyName is nameof(Config.Foreground) or
                nameof(Config.Background) or
                nameof(Config.BorderBrush) or
                nameof(Config.Accent))
            {
                OnPropertyChanged(null);
            }
        }

        protected virtual void OnPropertyChanged(
            [CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(
                this,
                new PropertyChangedEventArgs(propertyName));
        }
    }
}
