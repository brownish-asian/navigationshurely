using navigationshurely.models;
using navigationshurely.terminal;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;

namespace navigationshurely.services
{
    /// <summary>
    /// Turns profile-owned DesignElement models into native WPF elements on
    /// MainCanvas. Rebuilding is intentional: design changes are infrequent,
    /// and a deterministic render avoids stale bindings and orphan visuals.
    /// </summary>
    public sealed class CustomDesignRenderer
    {
        private readonly Canvas _canvas;
        private Profile? _activeProfile;
        private readonly Dictionary<string, FrameworkElement> _rendered =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<FrameworkElement> _renderedSet =
            new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<string, BitmapSource> _imageCache =
            new(StringComparer.OrdinalIgnoreCase);

        public CustomDesignRenderer(Canvas canvas)
        {
            _canvas = canvas ?? throw new ArgumentNullException(nameof(canvas));
        }

        public FrameworkElement? Find(string name) =>
            _rendered.TryGetValue(name, out FrameworkElement? element) ? element : null;

        public IReadOnlyCollection<FrameworkElement> RenderedElements => _rendered.Values;

        public bool IsWithinCustomDesign(DependencyObject? candidate)
        {
            if (_renderedSet.Count == 0)
                return false;

            while (candidate != null)
            {
                if (candidate is FrameworkElement element && _renderedSet.Contains(element))
                    return true;

                candidate = candidate is Visual or Visual3D
                    ? VisualTreeHelper.GetParent(candidate)
                    : LogicalTreeHelper.GetParent(candidate);
            }

            return false;
        }

        public void Refresh(Profile profile)
        {
            ArgumentNullException.ThrowIfNull(profile);
            _activeProfile = profile;

            foreach (FrameworkElement oldElement in _rendered.Values)
                _canvas.Children.Remove(oldElement);
            _rendered.Clear();
            _renderedSet.Clear();
            _imageCache.Clear();

            foreach (DesignElement design in profile.Designs.OrderBy(item => item.ZIndex))
            {
                FrameworkElement visual = CreateVisual(design);
                visual.Width = design.Width;
                visual.Height = design.Height;
                visual.Opacity = design.Opacity;
                Canvas.SetLeft(visual, design.Left);
                Canvas.SetTop(visual, design.Top);
                Panel.SetZIndex(visual, design.ZIndex);
                _canvas.Children.Add(visual);
                _rendered[design.Name] = visual;
                _renderedSet.Add(visual);
            }
        }

        private FrameworkElement CreateVisual(DesignElement design)
        {
            Brush foreground = MakeBrush(design.Foreground);
            Brush background = MakeBrush(design.Background);
            Brush border = MakeBrush(design.Border);
            CornerRadius radius = new(design.CornerRadius);
            FrameworkElement visual;

            switch (design.Kind)
            {
                case DesignKind.Rectangle:
                    visual = new Border
                    {
                        Background = background,
                        BorderBrush = border,
                        BorderThickness = new Thickness(design.BorderThickness),
                        CornerRadius = radius,
                        Child = MakeText(design, foreground)
                    };
                    break;

                case DesignKind.Circle:
                    visual = new Ellipse
                    {
                        Fill = background,
                        Stroke = border,
                        StrokeThickness = design.BorderThickness
                    };
                    break;

                case DesignKind.Triangle:
                    visual = new Polygon
                    {
                        Fill = background,
                        Stroke = border,
                        StrokeThickness = design.BorderThickness,
                        Points = new PointCollection
                        {
                            new Point(design.Width / 2, 0),
                            new Point(design.Width, design.Height),
                            new Point(0, design.Height)
                        }
                    };
                    break;

                case DesignKind.Diamond:
                    visual = new Polygon
                    {
                        Fill = background,
                        Stroke = border,
                        StrokeThickness = design.BorderThickness,
                        Points = new PointCollection
                        {
                            new Point(design.Width / 2, 0),
                            new Point(design.Width, design.Height / 2),
                            new Point(design.Width / 2, design.Height),
                            new Point(0, design.Height / 2)
                        }
                    };
                    break;

                case DesignKind.Line:
                    visual = new Line
                    {
                        X1 = 0,
                        Y1 = 0,
                        X2 = design.Width,
                        Y2 = design.Height,
                        Stroke = border,
                        StrokeThickness = Math.Max(1, design.BorderThickness),
                        SnapsToDevicePixels = true
                    };
                    break;

                case DesignKind.Text:
                    visual = new Border
                    {
                        Background = background,
                        BorderBrush = border,
                        BorderThickness = new Thickness(design.BorderThickness),
                        CornerRadius = radius,
                        Child = new TextBlock
                        {
                            Text = design.Text,
                            Foreground = foreground,
                            FontFamily = new FontFamily("Segoe UI"),
                            FontSize = design.FontSize,
                            TextWrapping = TextWrapping.Wrap,
                            VerticalAlignment = VerticalAlignment.Center,
                            Margin = new Thickness(4)
                        }
                    };
                    break;

                case DesignKind.Border:
                    visual = new Border
                    {
                        Background = background,
                        BorderBrush = border,
                        BorderThickness = new Thickness(design.BorderThickness),
                        CornerRadius = radius,
                        Padding = new Thickness(8),
                        Child = MakeText(design, foreground)
                    };
                    break;

                case DesignKind.ScrollView:
                    visual = new Border
                    {
                        Background = background,
                        BorderBrush = border,
                        BorderThickness = new Thickness(design.BorderThickness),
                        CornerRadius = radius,
                        ClipToBounds = true,
                        Child = new ScrollViewer
                        {
                            Background = Brushes.Transparent,
                            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                            Content = new TextBlock
                            {
                                Text = design.Text,
                                Foreground = foreground,
                                FontSize = design.FontSize,
                                TextWrapping = TextWrapping.Wrap,
                                Margin = new Thickness(8)
                            }
                        }
                    };
                    break;

                case DesignKind.Image:
                    visual = CreateImage(design, background, border, radius);
                    break;

                case DesignKind.Button:
                    visual = new Button
                    {
                        Content = design.Text,
                        Foreground = foreground,
                        Background = background,
                        BorderBrush = border,
                        BorderThickness = new Thickness(design.BorderThickness),
                        FontSize = design.FontSize,
                        Padding = new Thickness(8),
                        HorizontalContentAlignment = HorizontalAlignment.Center,
                        VerticalContentAlignment = VerticalAlignment.Center
                    };
                    break;

                case DesignKind.TextBox:
                    visual = new TextBox
                    {
                        Text = design.Text,
                        Foreground = foreground,
                        Background = background,
                        BorderBrush = border,
                        BorderThickness = new Thickness(design.BorderThickness),
                        FontSize = design.FontSize,
                        Padding = new Thickness(6),
                        TextWrapping = TextWrapping.Wrap,
                        AcceptsReturn = true
                    };
                    break;

                case DesignKind.CheckBox:
                    visual = new CheckBox
                    {
                        Content = design.Text,
                        Foreground = foreground,
                        Background = background,
                        FontSize = design.FontSize,
                        VerticalContentAlignment = VerticalAlignment.Center
                    };
                    break;

                case DesignKind.RadioButton:
                    visual = new RadioButton
                    {
                        Content = design.Text,
                        Foreground = foreground,
                        Background = background,
                        FontSize = design.FontSize,
                        VerticalContentAlignment = VerticalAlignment.Center
                    };
                    break;

                case DesignKind.Label:
                    visual = new Label
                    {
                        Content = design.Text,
                        Foreground = foreground,
                        Background = background,
                        FontSize = design.FontSize,
                        Padding = new Thickness(4),
                        VerticalContentAlignment = VerticalAlignment.Center
                    };
                    break;

                case DesignKind.ListBox:
                    visual = new ListBox
                    {
                        ItemsSource = ParseItems(design.Text),
                        Foreground = foreground,
                        Background = background,
                        BorderBrush = border,
                        BorderThickness = new Thickness(design.BorderThickness),
                        FontSize = design.FontSize
                    };
                    break;

                case DesignKind.ComboBox:
                    {
                        ComboBox comboBox = new()
                        {
                            ItemsSource = ParseItems(design.Text),
                            Foreground = foreground,
                            Background = background,
                            BorderBrush = border,
                            BorderThickness = new Thickness(design.BorderThickness),
                            FontSize = design.FontSize
                        };
                        if (comboBox.Items.Count > 0)
                            comboBox.SelectedIndex = 0;
                        visual = comboBox;
                        break;
                    }

                case DesignKind.GroupBox:
                    visual = new GroupBox
                    {
                        Header = design.Name,
                        Foreground = foreground,
                        Background = background,
                        BorderBrush = border,
                        FontSize = design.FontSize,
                        Content = new TextBlock
                        {
                            Text = design.Text,
                            Foreground = foreground,
                            TextWrapping = TextWrapping.Wrap,
                            Margin = new Thickness(8)
                        }
                    };
                    break;

                case DesignKind.ProgressBar:
                    visual = new ProgressBar
                    {
                        Minimum = 0,
                        Maximum = 100,
                        Value = design.Value,
                        Foreground = foreground,
                        Background = background
                    };
                    break;

                case DesignKind.Slider:
                    visual = new Slider
                    {
                        Minimum = 0,
                        Maximum = 100,
                        Value = design.Value,
                        Foreground = foreground,
                        Background = background
                    };
                    break;

                case DesignKind.Panel:
                    visual = new Border
                    {
                        Background = background,
                        BorderBrush = border,
                        BorderThickness = new Thickness(design.BorderThickness),
                        CornerRadius = radius,
                        Padding = new Thickness(8),
                        Child = new StackPanel
                        {
                            Children = { MakeText(design, foreground) }
                        }
                    };
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(design.Kind));
            }

            if (design.ShadowBlur > 0)
            {
                visual.Effect = new DropShadowEffect
                {
                    Color = MakeColor(design.ShadowColor),
                    BlurRadius = design.ShadowBlur,
                    ShadowDepth = design.ShadowDepth,
                    Opacity = 0.85
                };
            }

            visual.SnapsToDevicePixels = true;
            return visual;
        }

        private FrameworkElement CreateImage(
            DesignElement design,
            Brush background,
            Brush border,
            CornerRadius radius)
        {
            if (string.IsNullOrWhiteSpace(design.ImagePath) || !File.Exists(design.ImagePath))
            {
                return new Border
                {
                    Background = background,
                    BorderBrush = border,
                    BorderThickness = new Thickness(design.BorderThickness),
                    CornerRadius = radius,
                    Child = new TextBlock
                    {
                        Text = $"Missing image\n{design.Name}",
                        Foreground = MakeBrush(design.Foreground),
                        TextAlignment = TextAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
            }

            try
            {
                if (!_imageCache.TryGetValue(design.ImagePath, out BitmapSource? source))
                {
                    BitmapImage decoded = new();
                    decoded.BeginInit();
                    decoded.CacheOption = BitmapCacheOption.OnLoad;
                    decoded.UriSource = new global::System.Uri(System.IO.Path.GetFullPath(design.ImagePath));
                    decoded.EndInit();
                    decoded.Freeze();
                    source = decoded;
                    _imageCache[design.ImagePath] = source;
                }

                return new Border
                {
                    Background = background,
                    BorderBrush = border,
                    BorderThickness = new Thickness(design.BorderThickness),
                    CornerRadius = radius,
                    ClipToBounds = true,
                    Child = new Image
                    {
                        Source = source,
                        Stretch = Stretch.UniformToFill
                    }
                };
            }
            catch
            {
                return new Border
                {
                    Background = background,
                    BorderBrush = border,
                    BorderThickness = new Thickness(design.BorderThickness),
                    CornerRadius = radius,
                    Child = new TextBlock
                    {
                        Text = $"Unable to load image\n{design.Name}",
                        Foreground = MakeBrush(design.Foreground),
                        TextAlignment = TextAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
            }
        }

        private static string[] ParseItems(string value) => value
            .Split(new[] { '|', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        private static TextBlock MakeText(DesignElement design, Brush foreground) => new()
        {
            Text = design.Text,
            Foreground = foreground,
            FontSize = design.FontSize,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(8)
        };

        private Color MakeColor(string value)
        {
            Brush? profileBrush = ResolveProfileBrush(value);
            if (profileBrush is SolidColorBrush solidProfileBrush)
                return solidProfileBrush.Color;

            object? converted = System.Windows.Media.ColorConverter.ConvertFromString(value);
            if (converted is not Color color)
                throw new FormatException($"'{value}' is not a valid colour.");
            return color;
        }

        private Brush MakeBrush(string value)
        {
            Brush? profileBrush = ResolveProfileBrush(value);
            if (profileBrush != null)
                return profileBrush;

            SolidColorBrush brush = new(MakeColor(value));
            brush.Freeze();
            return brush;
        }

        private Brush? ResolveProfileBrush(string value)
        {
            if (_activeProfile == null)
                return null;

            return value.Trim().ToLowerInvariant() switch
            {
                "accent" or "profile-accent" or "theme-accent" => _activeProfile.GuidedHudConfig.Accent,
                "profile-foreground" or "theme-foreground" => _activeProfile.GuidedHudConfig.Foreground,
                "profile-background" or "theme-background" => _activeProfile.GuidedHudConfig.Background,
                "profile-border" or "theme-border" => _activeProfile.GuidedHudConfig.BorderBrush,
                _ => null
            };
        }
    }
}
