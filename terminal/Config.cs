using navigationshurely.models;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;

namespace navigationshurely.terminal
{
    public class Config : Data, INotifyPropertyChanged
    {
        private double _top;
        private double _left;
        private int _size;

        // NaN represents WPF's default Auto sizing.
        private double _width = double.NaN;
        private double _height = double.NaN;

        private double _fontSize = 12;
        private double _contentScale = 1;

        private Visibility _visibility = Visibility.Visible;
        private System.Windows.TextAlignment _textAlignment =
            System.Windows.TextAlignment.Left;

        // Colours are stored as frozen solid brushes so they can be bound
        // directly to WPF controls and safely represented in the .config file.
        private Brush _foreground = Brushes.White;
        private Brush _background = Brushes.Transparent;
        private Brush _borderBrush = Brushes.Transparent;
        private Brush _accent = Brushes.White;

        public event PropertyChangedEventHandler? PropertyChanged;

        public Controls Identifier { get; }

        public double Top
        {
            get => _top;
            set
            {
                ValidateFiniteNumber(nameof(Top), value);
                SetField(ref _top, value);
            }
        }

        public double Left
        {
            get => _left;
            set
            {
                ValidateFiniteNumber(nameof(Left), value);
                SetField(ref _left, value);
            }
        }

        public double Width
        {
            get => _width;
            set
            {
                ValidateDimension(nameof(Width), value);
                SetField(ref _width, value);
            }
        }

        public double Height
        {
            get => _height;
            set
            {
                ValidateDimension(nameof(Height), value);
                SetField(ref _height, value);
            }
        }

        public double FontSize
        {
            get => _fontSize;
            set
            {
                ValidateFiniteNumber(nameof(FontSize), value);

                if (value <= 0)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(FontSize),
                        "FontSize must be greater than zero.");
                }

                SetField(ref _fontSize, value);
            }
        }

        /// <summary>
        /// Uniform scale applied to composite content such as list templates.
        /// Baseline typography remains in XAML; the profile stores only this factor.
        /// </summary>
        public double ContentScale
        {
            get => _contentScale;
            set
            {
                ValidateFiniteNumber(nameof(ContentScale), value);

                if (value <= 0)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(ContentScale),
                        "ContentScale must be greater than zero.");
                }

                SetField(ref _contentScale, value);
            }
        }

        public Visibility Visibility
        {
            get => _visibility;
            set
            {
                if (!Enum.IsDefined(
                    typeof(Visibility),
                    value))
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(Visibility));
                }

                SetField(ref _visibility, value);
            }
        }

        /// <summary>
        /// Alignment of text inside a control. The title box defaults to Left,
        /// but profiles can choose Center, Right or Justify when repositioned.
        /// </summary>
        public System.Windows.TextAlignment TextAlignment
        {
            get => _textAlignment;
            set
            {
                if (!Enum.IsDefined(
                    typeof(System.Windows.TextAlignment),
                    value))
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(TextAlignment));
                }

                SetField(ref _textAlignment, value);
            }
        }

        public Brush Foreground
        {
            get => _foreground;
            set => SetField(
                ref _foreground,
                PrepareBrush(value, nameof(Foreground)));
        }

        public Brush Background
        {
            get => _background;
            set => SetField(
                ref _background,
                PrepareBrush(value, nameof(Background)));
        }

        public Brush BorderBrush
        {
            get => _borderBrush;
            set => SetField(
                ref _borderBrush,
                PrepareBrush(value, nameof(BorderBrush)));
        }

        /// <summary>
        /// Secondary/highlight colour used by list shortcuts and active UI states.
        /// </summary>
        public Brush Accent
        {
            get => _accent;
            set => SetField(
                ref _accent,
                PrepareBrush(value, nameof(Accent)));
        }

        // Retained for compatibility with the previous Config format.
        public int Size
        {
            get => _size;
            set => SetField(ref _size, value);
        }

        public Config(Controls id) : base(id.ToString())
        {
            Identifier = id;
            _title = id + ".config";

            // Defaults taken from MainWindow.xaml.
            switch (id)
            {
                case Controls.TitleBox:
                    _left = 96;
                    _top = 90;
                    _fontSize = 70;
                    _foreground = Brushes.White;
                    break;

                case Controls.TranslationBox:
                    _left = 96;
                    _top = 162;
                    _fontSize = 40;
                    _foreground = ParseBrush("#FFEEFF36", nameof(Foreground));
                    break;

                case Controls.FrequencyBox:
                    _left = 1540;
                    _top = 990;
                    _width = 340;
                    _fontSize = 17;
                    _foreground = ParseBrush("#FF9FCBDF", nameof(Foreground));
                    break;

                case Controls.AliasBox:
                    _left = 0;
                    _top = 1030;
                    _width = 1920;
                    _fontSize = 17;
                    _foreground = ParseBrush("#FF54C8FF", nameof(Foreground));
                    break;

                case Controls.ModeBox:
                    _left = 1580;
                    _top = 1022;
                    _width = 300;
                    _fontSize = 24;
                    _foreground = Brushes.White;
                    break;

                case Controls.VerseBox:
                    _left = 96;
                    _top = 230;
                    _width = 1728;
                    _height = 800;
                    _foreground = Brushes.White;
                    break;

                case Controls.GuidedHud:
                    _left = 1480;
                    _top = 990;
                    _width = 400;
                    _height = 90;
                    _foreground = Brushes.Black;
                    _background = ParseBrush("#55071320", nameof(Background));
                    _borderBrush = ParseBrush("#68788C", nameof(BorderBrush));
                    _accent = ParseBrush("#E5B94F", nameof(Accent));
                    break;

                case Controls.RightList:
                    _left = 1830;
                    _top = 173;
                    _width = 90;
                    _height = 827;
                    _foreground = ParseBrush("#F1F5F9", nameof(Foreground));
                    _background = ParseBrush("#B30B0F16", nameof(Background));
                    _borderBrush = Brushes.Transparent;
                    _accent = ParseBrush("#FFEEFF36", nameof(Accent));
                    break;

                case Controls.BottomList:
                    _left = 30;
                    _top = 946;
                    // The original Border has Auto width and a 50-unit
                    // maximum-height ListView. The viewport supplies a small
                    // minimum width so it remains selectable while hidden.
                    // 58 units covers the ListView maximum plus Border chrome.
                    _width = double.NaN;
                    _height = 58;
                    _foreground = ParseBrush("#F1F5F9", nameof(Foreground));
                    _background = ParseBrush("#B30B0F16", nameof(Background));
                    _borderBrush = Brushes.Transparent;
                    _accent = ParseBrush("#FFEEFF36", nameof(Accent));
                    break;

                case Controls.GuidedSearchBox:
                    // The Guided Search field is a distinct panel above the bottom list.
                    // Its palette is deliberately muted so it reads as a search surface
                    // without competing with the verse text or the navigation accents.
                    _left = 30;
                    _top = 870;
                    _width = 350;
                    _height = 62;
                    _fontSize = 18;
                    _textAlignment = System.Windows.TextAlignment.Left;
                    _foreground = ParseBrush("#FFF3F6FA", nameof(Foreground));
                    _background = ParseBrush("#D915202B", nameof(Background));
                    _borderBrush = ParseBrush("#806C8798", nameof(BorderBrush));
                    _accent = ParseBrush("#FF83AEB5", nameof(Accent));
                    break;

                case Controls.BufferBox:
                    _foreground = ParseBrush("#182126", nameof(Foreground));
                    _background = Brushes.Transparent;
                    _borderBrush = ParseBrush("#20FFFFFF", nameof(BorderBrush));
                    _accent = ParseBrush("#E5B94F", nameof(Accent));
                    break;

                case Controls.Terminal:
                    _foreground = Brushes.White;
                    _background = ParseBrush("#2E2E2E", nameof(Background));
                    _borderBrush = ParseBrush("#6B6B6A", nameof(BorderBrush));
                    _accent = ParseBrush("#FF54C8FF", nameof(Accent));
                    break;

                case Controls.EnterBox:
                    _foreground = Brushes.White;
                    _background = Brushes.Transparent;
                    _borderBrush = Brushes.Transparent;
                    _accent = Brushes.White;
                    break;
            }
        }

        public override void Rename(string newName)
        {
            SetFileName(newName);
        }

        public override string Info
        {
            get
            {
                return
                    $"Control={Identifier}\n" +
                    $"Top={FormatNumber(Top)}\n" +
                    $"Left={FormatNumber(Left)}\n" +
                    $"Width={FormatDimension(Width)}\n" +
                    $"Height={FormatDimension(Height)}\n" +
                    $"FontSize={FormatNumber(FontSize)}\n" +
                    $"ContentScale={FormatNumber(ContentScale)}\n" +
                    $"Visibility={Visibility}\n" +
                    $"TextAlignment={TextAlignment}\n" +
                    $"Foreground={FormatBrush(Foreground)}\n" +
                    $"Background={FormatBrush(Background)}\n" +
                    $"BorderBrush={FormatBrush(BorderBrush)}\n" +
                    $"Accent={FormatBrush(Accent)}\n" +
                    $"Size={Size}";
            }
        }

        // ----------------------------------------------------
        // POSITION UPDATES
        // ----------------------------------------------------

        public void SetPosition(double? left, double? top)
        {
            if (!left.HasValue && !top.HasValue)
            {
                throw new ArgumentException(
                    "At least one coordinate must be supplied.");
            }

            // Validate every supplied coordinate before changing either.
            if (left.HasValue)
                ValidateFiniteNumber(nameof(Left), left.Value);

            if (top.HasValue)
                ValidateFiniteNumber(nameof(Top), top.Value);

            // Unspecified coordinates remain unchanged.
            if (left.HasValue)
                Left = left.Value;

            if (top.HasValue)
                Top = top.Value;
        }

        /// <summary>
        /// Commits a complete edited rectangle. Every supplied value is
        /// validated before any property is changed, so an invalid drag cannot
        /// leave half of a rectangle updated.
        /// </summary>
        public void SetLayout(
            double left,
            double top,
            double width,
            double height,
            double? fontSize = null,
            double? contentScale = null)
        {
            ValidateFiniteNumber(nameof(Left), left);
            ValidateFiniteNumber(nameof(Top), top);
            ValidateDimension(nameof(Width), width);
            ValidateDimension(nameof(Height), height);

            if (fontSize.HasValue)
            {
                ValidateFiniteNumber(nameof(FontSize), fontSize.Value);
                if (fontSize.Value <= 0)
                    throw new ArgumentOutOfRangeException(nameof(fontSize));
            }

            if (contentScale.HasValue)
            {
                ValidateFiniteNumber(nameof(ContentScale), contentScale.Value);
                if (contentScale.Value <= 0)
                    throw new ArgumentOutOfRangeException(nameof(contentScale));
            }

            Left = left;
            Top = top;
            Width = width;
            Height = height;

            if (fontSize.HasValue)
                FontSize = fontSize.Value;

            if (contentScale.HasValue)
                ContentScale = contentScale.Value;
        }

        // ----------------------------------------------------
        // CONFIGURATION FILE
        // ----------------------------------------------------

        public void ChangeInfo(string info)
        {
            ArgumentNullException.ThrowIfNull(info);

            double newTop = Top;
            double newLeft = Left;
            double newWidth = Width;
            double newHeight = Height;
            double newFontSize = FontSize;
            double newContentScale = ContentScale;

            Visibility newVisibility = Visibility;
            System.Windows.TextAlignment newTextAlignment = TextAlignment;
            Brush newForeground = Foreground;
            Brush newBackground = Background;
            Brush newBorderBrush = BorderBrush;
            Brush newAccent = Accent;
            int newSize = Size;

            if (string.IsNullOrWhiteSpace(info))
            {
                Config defaults = new Config(Identifier);

                Top = defaults.Top;
                Left = defaults.Left;
                Width = defaults.Width;
                Height = defaults.Height;
                FontSize = defaults.FontSize;
                ContentScale = defaults.ContentScale;
                Visibility = defaults.Visibility;
                TextAlignment = defaults.TextAlignment;
                Foreground = defaults.Foreground;
                Background = defaults.Background;
                BorderBrush = defaults.BorderBrush;
                Accent = defaults.Accent;
                Size = defaults.Size;

                return;
            }

            string[] lines = info
                .Replace("\r\n", "\n")
                .Split('\n');

            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();

                if (string.IsNullOrWhiteSpace(line) ||
                    line.StartsWith("#"))
                {
                    continue;
                }

                int separator = line.IndexOf('=');

                if (separator <= 0)
                {
                    throw new FormatException(
                        $"Invalid configuration line: {line}");
                }

                string key = line[..separator].Trim();
                string value = line[(separator + 1)..].Trim();

                switch (key.ToLowerInvariant())
                {
                    case "control":
                        if (!string.Equals(
                            value,
                            Identifier.ToString(),
                            StringComparison.OrdinalIgnoreCase))
                        {
                            throw new FormatException(
                                "A configuration cannot be assigned to another control.");
                        }

                        break;

                    case "top":
                        newTop = ParseFiniteDouble(key, value);
                        break;

                    case "left":
                        newLeft = ParseFiniteDouble(key, value);
                        break;

                    case "width":
                        newWidth = ParseDimension(key, value);
                        break;

                    case "height":
                        newHeight = ParseDimension(key, value);
                        break;

                    case "fontsize":
                        newFontSize = ParsePositiveDouble(key, value);
                        break;

                    case "contentscale":
                        newContentScale = ParsePositiveDouble(key, value);
                        break;

                    case "visibility":
                        newVisibility = ParseVisibility(value);
                        break;

                    case "textalignment":
                    case "textalign":
                        newTextAlignment = ParseTextAlignment(value);
                        break;

                    case "foreground":
                        newForeground = ParseBrush(value, key);
                        break;

                    case "background":
                        newBackground = ParseBrush(value, key);
                        break;

                    case "border":
                    case "borderbrush":
                        newBorderBrush = ParseBrush(value, key);
                        break;

                    case "accent":
                        newAccent = ParseBrush(value, key);
                        break;

                    // Legacy property.
                    case "size":
                        newSize = ParseInteger(key, value);
                        break;

                    default:
                        throw new FormatException(
                            $"Unknown configuration property: {key}");
                }
            }

            // All input has been validated. Now commit the changes.
            Top = newTop;
            Left = newLeft;
            Width = newWidth;
            Height = newHeight;
            FontSize = newFontSize;
            ContentScale = newContentScale;
            Visibility = newVisibility;
            TextAlignment = newTextAlignment;
            Foreground = newForeground;
            Background = newBackground;
            BorderBrush = newBorderBrush;
            Accent = newAccent;
            Size = newSize;
        }

        /// <summary>
        /// Changes one or more colours as a single validated operation.
        /// Every supplied value is parsed before any property is committed.
        /// </summary>
        public void SetColours(
            string? foreground = null,
            string? background = null,
            string? borderBrush = null,
            string? accent = null)
        {
            if (foreground == null && background == null &&
                borderBrush == null && accent == null)
            {
                throw new ArgumentException(
                    "At least one colour must be supplied.");
            }

            Brush? parsedForeground = foreground == null
                ? null
                : ParseBrush(foreground, nameof(Foreground));

            Brush? parsedBackground = background == null
                ? null
                : ParseBrush(background, nameof(Background));

            Brush? parsedBorderBrush = borderBrush == null
                ? null
                : ParseBrush(borderBrush, nameof(BorderBrush));

            Brush? parsedAccent = accent == null
                ? null
                : ParseBrush(accent, nameof(Accent));

            if (parsedForeground != null)
                Foreground = parsedForeground;

            if (parsedBackground != null)
                Background = parsedBackground;

            if (parsedBorderBrush != null)
                BorderBrush = parsedBorderBrush;

            if (parsedAccent != null)
                Accent = parsedAccent;
        }

        public void SetValue(string property, string value)
        {
            ArgumentNullException.ThrowIfNull(property);
            ArgumentNullException.ThrowIfNull(value);

            switch (property.ToLowerInvariant())
            {
                case "top":
                    Top = ParseFiniteDouble(property, value);
                    break;

                case "left":
                    Left = ParseFiniteDouble(property, value);
                    break;

                case "width":
                    Width = ParseDimension(property, value);
                    break;

                case "height":
                    Height = ParseDimension(property, value);
                    break;

                case "fontsize":
                    FontSize = ParsePositiveDouble(property, value);
                    break;

                case "contentscale":
                    ContentScale = ParsePositiveDouble(property, value);
                    break;

                case "visibility":
                    Visibility = ParseVisibility(value);
                    break;

                case "textalignment":
                case "textalign":
                    TextAlignment = ParseTextAlignment(value);
                    break;

                case "foreground":
                    Foreground = ParseBrush(value, property);
                    break;

                case "background":
                    Background = ParseBrush(value, property);
                    break;

                case "border":
                case "borderbrush":
                    BorderBrush = ParseBrush(value, property);
                    break;

                case "accent":
                    Accent = ParseBrush(value, property);
                    break;

                case "size":
                    Size = ParseInteger(property, value);
                    break;

                default:
                    throw new ArgumentException(
                        $"Unknown configuration property: {property}");
            }
        }

        // ----------------------------------------------------
        // PROPERTY CHANGE NOTIFICATION
        // ----------------------------------------------------

        private bool SetField<T>(
            ref T field,
            T value,
            [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
                return false;

            field = value;

            OnPropertyChanged(propertyName);

            return true;
        }

        protected virtual void OnPropertyChanged(
            [CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(
                this,
                new PropertyChangedEventArgs(propertyName));
        }

        // ----------------------------------------------------
        // VALIDATION AND FORMATTING
        // ----------------------------------------------------

        private static Brush ParseBrush(string value, string property)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new FormatException(
                    $"{property} must contain a colour name or hexadecimal colour.");
            }

            try
            {
                object? converted = new BrushConverter().ConvertFromString(
                    null,
                    CultureInfo.InvariantCulture,
                    value.Trim());

                if (converted is SolidColorBrush solid)
                    return PrepareBrush(solid, property);
            }
            catch (Exception ex) when (
                ex is FormatException ||
                ex is NotSupportedException ||
                ex is ArgumentException)
            {
                throw new FormatException(
                    $"{property} must be a valid solid colour, such as '#FF54C8FF' or 'CornflowerBlue'.",
                    ex);
            }

            throw new FormatException(
                $"{property} must be a valid solid colour, such as '#FF54C8FF' or 'CornflowerBlue'.");
        }

        private static Brush PrepareBrush(Brush value, string property)
        {
            ArgumentNullException.ThrowIfNull(value);

            if (value is not SolidColorBrush solid)
            {
                throw new ArgumentException(
                    $"{property} must be a solid colour brush.",
                    property);
            }

            if (solid.IsFrozen)
                return solid;

            SolidColorBrush frozenCopy = solid.Clone();

            if (frozenCopy.CanFreeze)
                frozenCopy.Freeze();

            return frozenCopy;
        }

        private static string FormatBrush(Brush brush)
        {
            return brush is SolidColorBrush solid
                ? solid.Color.ToString()
                : throw new InvalidOperationException(
                    "Only solid colour brushes can be saved in a Config file.");
        }

        private static void ValidateFiniteNumber(
            string property,
            double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                throw new ArgumentOutOfRangeException(
                    property,
                    $"{property} must contain a finite number.");
            }
        }

        private static void ValidateDimension(
            string property,
            double value)
        {
            // NaN represents WPF Auto sizing.
            if (double.IsNaN(value))
                return;

            if (double.IsInfinity(value) || value < 0)
            {
                throw new ArgumentOutOfRangeException(
                    property,
                    $"{property} must be Auto or a non-negative number.");
            }
        }

        private static double ParseFiniteDouble(
            string property,
            string value)
        {
            if (!double.TryParse(
                value,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out double result) ||
                double.IsNaN(result) ||
                double.IsInfinity(result))
            {
                throw new FormatException(
                    $"{property} must contain a valid finite number.");
            }

            return result;
        }

        private static double ParsePositiveDouble(
            string property,
            string value)
        {
            double result = ParseFiniteDouble(property, value);

            if (result <= 0)
            {
                throw new FormatException(
                    $"{property} must be greater than zero.");
            }

            return result;
        }

        private static double ParseDimension(
            string property,
            string value)
        {
            if (string.Equals(
                value,
                "Auto",
                StringComparison.OrdinalIgnoreCase))
            {
                return double.NaN;
            }

            double result = ParseFiniteDouble(property, value);

            if (result < 0)
            {
                throw new FormatException(
                    $"{property} must be Auto or a non-negative number.");
            }

            return result;
        }

        private static Visibility ParseVisibility(string value)
        {
            if (!Enum.TryParse(
                value,
                true,
                out Visibility result) ||
                !Enum.IsDefined(typeof(Visibility), result))
            {
                throw new FormatException(
                    "Visibility must be Visible, Hidden or Collapsed.");
            }

            return result;
        }

        private static System.Windows.TextAlignment ParseTextAlignment(
            string value)
        {
            if (!Enum.TryParse(
                value,
                ignoreCase: true,
                out System.Windows.TextAlignment result) ||
                !Enum.IsDefined(
                    typeof(System.Windows.TextAlignment),
                    result))
            {
                throw new FormatException(
                    "TextAlignment must be Left, Center, Right or Justify.");
            }

            return result;
        }

        private static int ParseInteger(
            string property,
            string value)
        {
            if (!int.TryParse(
                value,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int result))
            {
                throw new FormatException(
                    $"{property} must contain a valid integer.");
            }

            return result;
        }

        private static string FormatNumber(double value)
        {
            return value.ToString(
                "R",
                CultureInfo.InvariantCulture);
        }

        private static string FormatDimension(double value)
        {
            return double.IsNaN(value)
                ? "Auto"
                : FormatNumber(value);
        }
    }
}