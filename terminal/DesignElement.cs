using navigationshurely.models;
using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace navigationshurely.terminal
{
    /// <summary>
    /// A user-authored visual that is rendered directly on MainWindow's canvas.
    /// The model contains only serialisable values; WPF visuals are created by
    /// CustomDesignRenderer and never stored in the terminal filesystem.
    /// </summary>
    public sealed class DesignElement : Data, INotifyPropertyChanged
    {
        private DesignKind _kind;
        private double _left = 120;
        private double _top = 120;
        private double _width = 240;
        private double _height = 100;
        private double _fontSize = 24;
        private double _opacity = 1;
        private double _borderThickness = 1;
        private double _cornerRadius = 0;
        private double _shadowBlur = 0;
        private double _shadowDepth = 2;
        private int _zIndex = 10;
        private double _value = 50;
        private string _text = "Your design";
        private string _foreground = "#FFFFFFFF";
        private string _background = "#00000000";
        private string _border = "#FFFFFFFF";
        private string _shadowColor = "#99000000";
        private string _imagePath = string.Empty;
        private bool _includeInBackgroundCycle;

        public event PropertyChangedEventHandler? PropertyChanged;

        public DesignKind Kind { get => _kind; set => SetField(ref _kind, value); }
        public double Left { get => _left; set => SetFinite(ref _left, value, nameof(Left), -100000, 100000); }
        public double Top { get => _top; set => SetFinite(ref _top, value, nameof(Top), -100000, 100000); }
        public double Width { get => _width; set => SetFinite(ref _width, value, nameof(Width), 1, 20000); }
        public double Height { get => _height; set => SetFinite(ref _height, value, nameof(Height), 1, 20000); }
        public double FontSize { get => _fontSize; set => SetFinite(ref _fontSize, value, nameof(FontSize), 1, 500); }
        public double Opacity { get => _opacity; set => SetFinite(ref _opacity, value, nameof(Opacity), 0, 1); }
        public double BorderThickness { get => _borderThickness; set => SetFinite(ref _borderThickness, value, nameof(BorderThickness), 0, 100); }
        public double CornerRadius { get => _cornerRadius; set => SetFinite(ref _cornerRadius, value, nameof(CornerRadius), 0, 500); }
        public double ShadowBlur { get => _shadowBlur; set => SetFinite(ref _shadowBlur, value, nameof(ShadowBlur), 0, 250); }
        public double ShadowDepth { get => _shadowDepth; set => SetFinite(ref _shadowDepth, value, nameof(ShadowDepth), 0, 250); }
        public int ZIndex
        {
            get => _zIndex;
            set
            {
                if (value < -1000 || value > 999)
                    throw new ArgumentOutOfRangeException(nameof(ZIndex), "ZIndex must be between -1000 and 999; 1000 is reserved for the layout editor.");
                SetField(ref _zIndex, value);
            }
        }
        public double Value { get => _value; set => SetFinite(ref _value, value, nameof(Value), 0, 100); }
        public string Text { get => _text; set => SetField(ref _text, value ?? string.Empty); }
        public string Foreground { get => _foreground; set => SetColour(ref _foreground, value, nameof(Foreground)); }
        public string Background { get => _background; set => SetColour(ref _background, value, nameof(Background)); }
        public string Border { get => _border; set => SetColour(ref _border, value, nameof(Border)); }
        public string ShadowColor { get => _shadowColor; set => SetColour(ref _shadowColor, value, nameof(ShadowColor)); }
        public string ImagePath { get => _imagePath; set => SetField(ref _imagePath, value ?? string.Empty); }
        public bool IncludeInBackgroundCycle { get => _includeInBackgroundCycle; set => SetField(ref _includeInBackgroundCycle, value); }

        public DesignElement(string name, DesignKind kind) : base(name)
        {
            _kind = kind;
            _text = name;
            if (kind == DesignKind.Circle)
                _height = _width;
            if (kind == DesignKind.Image)
            {
                _width = 400;
                _height = 250;
                _text = string.Empty;
            }
            if (kind == DesignKind.ScrollView)
                _text = "A scrollable text area. Use design set to change this content.";
        }

        public override string Info =>
            $"Type={Kind}\nLeft={Left}\nTop={Top}\nWidth={Width}\nHeight={Height}\nZIndex={ZIndex}\n" +
            $"Text={Text}\nForeground={Foreground}\nBackground={Background}\nBorder={Border}\n" +
            $"BorderThickness={BorderThickness}\nCornerRadius={CornerRadius}\nFontSize={FontSize}\n" +
            $"Opacity={Opacity}\nShadowColor={ShadowColor}\nShadowBlur={ShadowBlur}\nShadowDepth={ShadowDepth}\n" +
            $"ImagePath={ImagePath}\nIncludeInBackgroundCycle={IncludeInBackgroundCycle}\nValue={Value}";

        public override void Rename(string newName)
        {
            base.Rename(newName);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
        }

        public DesignElement Clone(string newName)
        {
            return new DesignElement(newName, Kind)
            {
                Left = Math.Min(Left + 24, 100000),
                Top = Math.Min(Top + 24, 100000),
                Width = Width,
                Height = Height,
                FontSize = FontSize,
                Opacity = Opacity,
                BorderThickness = BorderThickness,
                CornerRadius = CornerRadius,
                ShadowBlur = ShadowBlur,
                ShadowDepth = ShadowDepth,
                ZIndex = Math.Min(ZIndex + 1, 999),
                Value = Value,
                Text = Text,
                Foreground = Foreground,
                Background = Background,
                Border = Border,
                ShadowColor = ShadowColor,
                ImagePath = ImagePath,
                IncludeInBackgroundCycle = IncludeInBackgroundCycle
            };
        }

        public DesignElementSnapshot ToSnapshot() => new()
        {
            Kind = Kind.ToString(),
            Left = Left,
            Top = Top,
            Width = Width,
            Height = Height,
            FontSize = FontSize,
            Opacity = Opacity,
            BorderThickness = BorderThickness,
            CornerRadius = CornerRadius,
            ShadowBlur = ShadowBlur,
            ShadowDepth = ShadowDepth,
            ZIndex = ZIndex,
            Value = Value,
            Text = Text,
            Foreground = Foreground,
            Background = Background,
            Border = Border,
            ShadowColor = ShadowColor,
            ImagePath = ImagePath,
            IncludeInBackgroundCycle = IncludeInBackgroundCycle
        };

        public static DesignElement FromSnapshot(string name, DesignElementSnapshot snapshot)
        {
            if (!Enum.TryParse(snapshot.Kind, true, out DesignKind kind) ||
                !Enum.IsDefined(typeof(DesignKind), kind))
                throw new InvalidOperationException($"Unknown design type '{snapshot.Kind}'.");

            return new DesignElement(name, kind)
            {
                Left = snapshot.Left,
                Top = snapshot.Top,
                Width = snapshot.Width,
                Height = snapshot.Height,
                FontSize = snapshot.FontSize,
                Opacity = snapshot.Opacity,
                BorderThickness = snapshot.BorderThickness,
                CornerRadius = snapshot.CornerRadius,
                ShadowBlur = snapshot.ShadowBlur,
                ShadowDepth = snapshot.ShadowDepth,
                ZIndex = snapshot.ZIndex,
                Value = snapshot.Value,
                Text = snapshot.Text ?? string.Empty,
                Foreground = snapshot.Foreground ?? "#FFFFFFFF",
                Background = snapshot.Background ?? "#00000000",
                Border = snapshot.Border ?? "#FFFFFFFF",
                ShadowColor = snapshot.ShadowColor ?? "#99000000",
                ImagePath = snapshot.ImagePath ?? string.Empty,
                IncludeInBackgroundCycle = snapshot.IncludeInBackgroundCycle
            };
        }

        private void SetColour(ref string field, string value, string propertyName)
        {
            string candidate = value?.Trim() ?? string.Empty;
            if (candidate.Length == 0)
                throw new ArgumentException($"{propertyName} cannot be empty.");
            string token = candidate.ToLowerInvariant();
            if (token is "accent" or "profile-accent" or "theme-accent" or
                "profile-foreground" or "theme-foreground" or
                "profile-background" or "theme-background" or
                "profile-border" or "theme-border")
            {
                SetField(ref field, candidate);
                return;
            }

            try
            {
                _ = System.Windows.Media.ColorConverter.ConvertFromString(candidate);
            }
            catch (Exception ex)
            {
                throw new FormatException($"'{candidate}' is not a valid WPF colour or profile colour token.", ex);
            }
            SetField(ref field, candidate);
        }

        private void SetFinite(ref double field, double value, string propertyName, double min, double max)
        {
            if (!double.IsFinite(value) || value < min || value > max)
                throw new ArgumentOutOfRangeException(propertyName, $"{propertyName} must be between {min} and {max}.");
            SetField(ref field, value);
        }

        private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (Equals(field, value)) return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
