using System;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using navigationshurely.models;

namespace navigationshurely.terminal
{
    public class Profile : StorageFacility, INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        private readonly HashSet<DesignElement> _observedDesigns = new();
        private IReadOnlyList<AnimationRule>? _cachedAnimationRules;
        private string _backgroundImagePath = string.Empty;

        /// <summary>The background selected for this profile, including imported images.</summary>
        public string BackgroundImagePath
        {
            get => _backgroundImagePath;
            set
            {
                string candidate = value?.Trim() ?? string.Empty;
                if (string.Equals(_backgroundImagePath, candidate, StringComparison.OrdinalIgnoreCase))
                    return;
                _backgroundImagePath = candidate;
            }
        }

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

        public IReadOnlyList<DesignElement> Designs => Children.OfType<DesignElement>().ToList();
        public IReadOnlyList<AnimationRule> AnimationRules =>
            _cachedAnimationRules ??= Children.OfType<AnimationRule>().ToArray();

        private void InvalidateAnimationRuleCache() => _cachedAnimationRules = null;

        public DesignElement? FindDesign(string name) => Children
            .OfType<DesignElement>()
            .FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));

        public override void AddData(Data item)
        {
            ArgumentNullException.ThrowIfNull(item);

            if (item is DesignElement incomingDesign)
            {
                DesignElement? nameCollision = FindDesign(incomingDesign.Name);
                if (nameCollision != null && !ReferenceEquals(nameCollision, incomingDesign))
                    throw new InvalidOperationException(
                        $"A design named '{incomingDesign.Name}' already exists in this profile.");
            }

            bool alreadyContained = Children.Contains(item);
            base.AddData(item);

            if (!alreadyContained && item is AnimationRule)
                InvalidateAnimationRuleCache();

            if (!alreadyContained && item is DesignElement design)
            {
                ObserveDesign(design);
                OnPropertyChanged(null);
            }
        }

        public override bool RemoveData(Data item)
        {
            bool isDesign = item is DesignElement;
            if (item is DesignElement designToRemove && _observedDesigns.Remove(designToRemove))
                designToRemove.PropertyChanged -= Design_PropertyChanged;

            bool removed = base.RemoveData(item);
            if (removed && item is AnimationRule)
                InvalidateAnimationRuleCache();
            if (removed && isDesign)
                OnPropertyChanged(null);
            return removed;
        }

        public string AddDesign(DesignElement design)
        {
            ArgumentNullException.ThrowIfNull(design);
            if (FindDesign(design.Name) != null)
                return $"design: '{design.Name}' already exists.";
            try
            {
                AddData(design);
                return string.Empty;
            }
            catch (Exception ex)
            {
                return $"design: {ex.Message}";
            }
        }

        public bool RemoveDesign(string name, out DesignElement? removed)
        {
            removed = FindDesign(name);
            return removed != null && RemoveData(removed);
        }

        public AnimationRule? FindAnimationRule(string target, string trigger) =>
            AnimationRules.FirstOrDefault(rule =>
                string.Equals(rule.Target, target, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(rule.Trigger, trigger, StringComparison.OrdinalIgnoreCase));

        public void SetAnimationRule(AnimationRule rule)
        {
            ArgumentNullException.ThrowIfNull(rule);
            AnimationRule? existing = FindAnimationRule(rule.Target, rule.Trigger);
            if (existing != null) RemoveData(existing);
            AddData(rule);
            OnPropertyChanged(null);
        }

        public bool RemoveAnimationRule(string target, string? trigger = null)
        {
            List<AnimationRule> matches = AnimationRules.Where(rule =>
                string.Equals(rule.Target, target, StringComparison.OrdinalIgnoreCase) &&
                (trigger == null || string.Equals(rule.Trigger, trigger, StringComparison.OrdinalIgnoreCase))).ToList();
            foreach (AnimationRule rule in matches) RemoveData(rule);
            if (matches.Count > 0) OnPropertyChanged(null);
            return matches.Count > 0;
        }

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
                if (child is DesignElement design)
                    design.PropertyChanged -= Design_PropertyChanged;

                base.RemoveData(child);
            }
            _observedDesigns.Clear();
            InvalidateAnimationRuleCache();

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

            foreach (DesignElement design in _observedDesigns)
                design.PropertyChanged -= Design_PropertyChanged;
            _observedDesigns.Clear();
            foreach (DesignElement design in Children.OfType<DesignElement>())
                ObserveDesign(design);
        }

        private void ObserveDesign(DesignElement design)
        {
            if (_observedDesigns.Add(design))
            {
                design.PropertyChanged -= Design_PropertyChanged;
                design.PropertyChanged += Design_PropertyChanged;
            }
        }

        private void Design_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            OnPropertyChanged(null);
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
