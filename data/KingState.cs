using navigationshurely.terminal;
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

        public event PropertyChangedEventHandler? PropertyChanged;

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

            _observedProfile = profile;
            _observedProfile.PropertyChanged += ActiveProfile_PropertyChanged;
        }

        private void ActiveProfile_PropertyChanged(
            object? sender,
            PropertyChangedEventArgs e)
        {
            // Targeted profile resets recreate its Config children without
            // replacing the Profile object. Bubble that structural change so
            // MainWindow can refresh the selected editor configuration too.
            OnPropertyChanged(nameof(ActiveProfile));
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
