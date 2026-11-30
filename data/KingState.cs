using navigationshurely.terminal;
using navigationshurely.services;
using System.Linq;
using System.Collections.Generic;
using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;

namespace navigationshurely.data
{
    public class KingState : INotifyPropertyChanged
    {
        private readonly Librarian _librarian;
        private Profile? _observedProfile;
        private readonly HashSet<Config> _observedConfigs = new();

        public DiagnosticsService? Diagnostics { get; set; }

        public event PropertyChangedEventHandler? PropertyChanged;
        public event Action<Config, string?>? ConfigurationChanged;

        private Visibility _testControlsVisibility =
            Visibility.Collapsed;

        public Profile ActiveProfile => _librarian.CurrentProfile;

        public Visibility TestControlsVisibility
        {
            get => _testControlsVisibility;
            set
            {
                if (_testControlsVisibility == value)
                    return;

                _testControlsVisibility = value;
                OnPropertyChanged();
            }
        }

        public string DiagnosticsSnapshot() =>
            $"ActiveProfile={ActiveProfile.Name}; TestControlsVisibility={TestControlsVisibility}; " +
            $"ObservedConfigCount={_observedConfigs.Count}";

        public KingState(Librarian librarian)
        {
            _librarian = librarian ??
                throw new ArgumentNullException(nameof(librarian));

            ObserveActiveProfile(_librarian.CurrentProfile);
            _librarian.PropertyChanged += Librarian_PropertyChanged;
        }

        private void Librarian_PropertyChanged(
            object? sender,
            PropertyChangedEventArgs e)
        {
            Diagnostics?.Record(nameof(KingState), "PROPERTY",
                $"Librarian.PropertyChanged: {e.PropertyName ?? "<all>"}",
                $"ActiveProfile={_librarian.CurrentProfile.Name}");

            if (string.IsNullOrEmpty(e.PropertyName) ||
                e.PropertyName == nameof(Librarian.CurrentProfile))
            {
                ObserveActiveProfile(_librarian.CurrentProfile);
                OnPropertyChanged(nameof(ActiveProfile));
            }
        }

        private void ObserveActiveProfile(Profile profile)
        {
            if (ReferenceEquals(_observedProfile, profile))
                return;

            if (_observedProfile != null)
                _observedProfile.PropertyChanged -= ActiveProfile_PropertyChanged;

            foreach (Config config in _observedConfigs)
                config.PropertyChanged -= Config_PropertyChanged;
            _observedConfigs.Clear();

            _observedProfile = profile;
            _observedProfile.PropertyChanged += ActiveProfile_PropertyChanged;
            ObserveProfileConfigurations();
        }

        private void ObserveProfileConfigurations()
        {
            foreach (Config config in _observedProfile?.Children.OfType<Config>() ?? Enumerable.Empty<Config>())
            {
                if (_observedConfigs.Add(config))
                    config.PropertyChanged += Config_PropertyChanged;
            }
        }

        private void Config_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (sender is Config config)
            {
                Diagnostics?.Record(nameof(KingState), "CONFIGURATION",
                    $"{config.Identifier}.{e.PropertyName ?? "<all>"} changed.",
                    $"Left={config.Left}; Top={config.Top}; Width={config.Width}; Height={config.Height}; " +
                    $"FontSize={config.FontSize}; ContentScale={config.ContentScale}; Visibility={config.Visibility}; " +
                    $"Foreground={config.Foreground}; Background={config.Background}; Border={config.BorderBrush}; Accent={config.Accent}");
                ConfigurationChanged?.Invoke(config, e.PropertyName);
            }
        }

        private void ActiveProfile_PropertyChanged(
            object? sender,
            PropertyChangedEventArgs e)
        {
            // Config colour changes bubble through Profile. ResetToDefaults
            // also replaces its Config objects while retaining the Profile;
            // rewire to the current children so later geometry changes are seen.
            foreach (Config config in _observedConfigs)
                config.PropertyChanged -= Config_PropertyChanged;
            _observedConfigs.Clear();
            ObserveProfileConfigurations();

            Diagnostics?.Record(nameof(KingState), "PROFILE",
                $"Active profile '{_observedProfile?.Name}' notified: {e.PropertyName ?? "<all>"}");
            OnPropertyChanged(nameof(ActiveProfile));
        }

        protected virtual void OnPropertyChanged(
            [CallerMemberName] string? propertyName = null)
        {
            Diagnostics?.Record(nameof(KingState), "PROPERTY",
                $"PropertyChanged: {propertyName ?? "<all>"}", DiagnosticsSnapshot());
            PropertyChanged?.Invoke(
                this,
                new PropertyChangedEventArgs(propertyName));
        }
    }
}
