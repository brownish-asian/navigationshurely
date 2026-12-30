using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BibleApp.Data;
using navigationshurely.models;
using navigationshurely.Services;
using navigationshurely.services;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using System.Security.Principal;
using navigationshurely.data;
using navigationshurely.terminal;

namespace navigationshurely
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    ///
    /// This class coordinates the WPF controls with InputHandler and
    /// BibleNavigator. Command parsing and Bible navigation remain in their
    /// existing classes; this window is responsible for presenting their state.
    /// </summary>
    public partial class MainWindow : Window
    {
        // =========================================================
        // CONSTANTS AND FIXED RESOURCES
        // =========================================================

        // Automatic sizing keeps the verse inside its normal display area.
        // The user's adjustment is applied after that fit calculation, so it
        // survives verse changes and window resizes.
        private const double MaxVerseFontSize = 90;
        private const double MinVerseFontSize = 30;
        private const double MaxManualVerseFontSize = 150;
        private const double VerseFontSizeStep = 2;

        private static readonly string[] BuiltInBackgrounds =
        {
            "images/dbw59.jpg",
            "images/dbw02.jpg",
            "images/dbw04.jpg",
            "images/dbw08.jpg",
            "images/dbw16.jpg",
            "images/dbw17.jpg"
        };

        private Brush normalBackgroundColor =>
            librarian.CurrentProfile.GuidedHudConfig.Background;

        private Brush normalBorderBrush =>
            librarian.CurrentProfile.GuidedHudConfig.BorderBrush;

        private readonly Brush transparentBrush;

        private Brush activeBorderBrush =>
            librarian.CurrentProfile.GuidedHudConfig.Accent;

        // Reuse brushes for command colours instead of allocating one on
        // every key press. WPF brushes are frozen before being cached.
        private readonly Dictionary<Color, Brush> commandBrushes = new();

        // =========================================================
        // APP STATE
        // =========================================================

        private readonly InputHandler inputHandler;
        private readonly BibleDatabase _database;
        private readonly TranslationCommandService translationCommandService;
        private readonly DiagnosticsService _diagnostics;
        private readonly BibleNavigator navigator;
        private readonly BibleSearchCoordinator _searchCoordinator;
        private readonly AliasCatalogue _aliasCatalog;

        private readonly Librarian librarian =
            new Librarian("/home");

        private readonly KingState kingState;
        private readonly ShiftManager shiftManager;
        private readonly LayoutEditor layoutEditor;
        private readonly CustomDesignRenderer customDesignRenderer;
        private Profile? _renderedProfile;

        // The admin terminal remains alive while its visual is hidden for free-move.
        private AdminWindow? activeAdminWindow;
        private bool suppressAdminTerminalRefocusAfterHelp;

        // =========================================================
        // CHAPTER / VERSE COMMAND OPTIONS
        // =========================================================

        private readonly List<MovementEnderOptionItem> movementEnderOptions = new()
        {
            new MovementEnderOptionItem
            {
                Character = ' ',
                Shortcut = "SPACE",
                Meaning = " - absolute"
            },

            new MovementEnderOptionItem
            {
                Character = 'j',
                Shortcut = "j",
                Meaning = " - down"
            },

            new MovementEnderOptionItem
            {
                Character = 'k',
                Shortcut = "k",
                Meaning = " - up"
            }
        };

        private readonly string currentWindowsUserIdentity;

        private AppSettings plumber = null!;
        private AdminSecurityService adminSecurityService = null!;
        private string backgroundImagePath = "images/dbw59.jpg";
        private Layout layout = Layout.Classic;

        private bool globalUiVisible = true;
        private bool searchUiRequestedVisible;
        private bool instantSearchEnabled;
        private bool scrollWheelNavigationEnabled;
        private bool _isSchedulingInstantSearch;
        private string? _lastInstantSearchDraft;

        // Navigation hints are enabled by default to preserve the existing startup behaviour.
        // Search results, search filters and marked verses do not depend on this setting.
        private bool optionsVisible;
        private bool marksVisible;
        private bool enterVisible;
        private bool settingsSaved;

        // Avoid refreshing the main verse controls when a command has not
        // changed the current verse or translation.
        private int lastDisplayedBook = -1;
        private int lastDisplayedChapter = -1;
        private int lastDisplayedVerse = -1;
        private int lastDisplayedTranslation = -1;

        // The Guided layout needs a short, unique book code. Build those codes
        // once per translation instead of rebuilding all 66 names per key.
        private readonly Dictionary<int, string[]> guidedBookCodes = new();

        private int lastGuidedBook = -1;
        private int lastGuidedChapter = -1;
        private int lastGuidedVerse = -1;
        private int lastGuidedTranslation = -1;

        private double lastMeasuredVerseWidth = -1;
        private double lastMeasuredVerseHeight = -1;
        private double verseFontSizeAdjustment;

        // Track animation generations so interrupted animations cannot
        // accidentally hide controls that have since become visible.
        private readonly Dictionary<UIElement, int> visibilityAnimationVersions = new();

        private readonly Dictionary<UIElement, Visibility> visibilityAnimationTargets = new();

        // The Guided Search panel uses a short, isolated transform animation.
        private int guidedSearchAnimationVersion;
        private bool guidedSearchAnimationRunning;

        // Suggestion models are immutable presentation data. Reuse them while
        // the same prefix/parser option set is active instead of replacing the
        // ListView source and rebuilding item containers on every keystroke.
        private readonly Dictionary<(string Prefix, int TranslationId), List<BookAliasSuggestionItem>> _bookSuggestionCache = new();
        private readonly Dictionary<List<KeyValuePair<char, int>>, List<MovementQuantifierOptionItem>> _movementSuggestionCache =
            new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<(string Prefix, int TranslationId), List<AliasSuggestion>> _aliasSuggestionCache = new();

        // =========================================================
        // CONSTRUCTION AND LIFECYCLE
        // =========================================================

        public MainWindow()
        {
            InitializeComponent();
            _diagnostics = new DiagnosticsService(Dispatcher);
            testLogItems.ItemsSource = _diagnostics.Entries;
            testKeyboardItems.ItemsSource = _diagnostics.KeyboardHistory;
            testDiagnosticsRetention.Text = _diagnostics.RetentionDescription;
            _diagnostics.Entries.CollectionChanged += (_, _) => RefreshDiagnosticsDisplay();
            _diagnostics.KeyboardHistory.CollectionChanged += (_, _) =>
                testKeyboardScrollViewer.ScrollToEnd();
            currentWindowsUserIdentity = GetCurrentWindowsUserIdentity();

            SettingsGuy settingsGuy = new SettingsGuy();
            plumber = settingsGuy.loAd();
            plumber.LastMarks ??= new Dictionary<int, VerseReference>();

            // New settings store only the delta from the aliases embedded in
            // AliasCatalogue.cs. Convert a legacy 7.9 complete snapshot once;
            // an explicitly empty legacy map means every built-in was removed.
            if (plumber.AliasOverrides == null && plumber.AliasMappings != null)
            {
                plumber.AliasOverrides = AliasCatalogue.ConvertLegacyMappings(
                    plumber.AliasMappings);
                _aliasCatalog = new AliasCatalogue(plumber.AliasOverrides);

                try
                {
                    // The save omits the old full dictionary and clears it in
                    // memory only after the atomic replacement succeeds. A
                    // failed write leaves the old file migratable next launch.
                    settingsGuy.saVe(plumber);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"Alias settings migration was deferred: {ex}");
                }
            }
            else
            {
                // The compact format is authoritative when both versions are
                // present (for example, after a hand-edited partial migration).
                _aliasCatalog = new AliasCatalogue(plumber.AliasOverrides);

                if (plumber.AliasMappings != null)
                {
                    try
                    {
                        settingsGuy.saVe(plumber);
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine(
                            $"Legacy alias property cleanup was deferred: {ex}");
                    }
                }
            }
            instantSearchEnabled = plumber.InstantSearchEnabled;
            scrollWheelNavigationEnabled = plumber.ScrollWheelNavigationEnabled;
            adminSecurityService = new AdminSecurityService(
                plumber,
                currentWindowsUserIdentity,
                PersistSettingsSnapshot);
            verseFontSizeAdjustment = NormalizeVerseFontSizeAdjustment(
                plumber.LastVerseFontSizeAdjustment);

            librarian.Diagnostics = _diagnostics;

            try
            {
                librarian.RestoreFileSystem(plumber.TerminalFileSystem);

                // Keep the explicit setting as a compatibility fallback for
                // settings files written before the filesystem snapshot existed.
                if (!string.IsNullOrWhiteSpace(plumber.ActiveProfileName))
                    librarian.SelectProfile(plumber.ActiveProfileName);
            }
            catch (Exception ex)
            {
                // A malformed terminal snapshot must not prevent the Bible
                // application from starting. The librarian keeps its defaults
                // because restoration builds the replacement tree off to the side.
                MessageBox.Show(
                    $"The saved terminal filesystem could not be restored.\n\n{ex.Message}",
                    "Terminal settings",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }

            // Version 7.3 changes the default Guided HUD buffer text to black.
            // Migrate old default-white values once, while preserving custom palettes.
            if (plumber.SettingsVersion < 73)
            {
                librarian.MigrateGuidedHudTextToBlack();
                plumber.SettingsVersion = 73;
            }

            Profile initialProfile = librarian.CurrentProfile;
            string initialBackground = initialProfile.BackgroundImagePath;
            bool initialIsBuiltin = BuiltInBackgrounds.Contains(initialBackground, StringComparer.OrdinalIgnoreCase);
            bool initialIsProfileImage = initialProfile.Designs.Any(design =>
                design.Kind == DesignKind.Image &&
                string.Equals(design.ImagePath, initialBackground, StringComparison.OrdinalIgnoreCase));

            bool initialIsStoredAsset =
                DesignAssetStore.IsStoredAsset(initialBackground);

            if (string.IsNullOrWhiteSpace(initialBackground) || !File.Exists(initialBackground) ||
                (!initialIsBuiltin && !initialIsProfileImage && !initialIsStoredAsset))
            {
                string lastImage = plumber.LastImageFilePath;

                bool lastImageIsBuiltin =
                    BuiltInBackgrounds.Contains(lastImage, StringComparer.OrdinalIgnoreCase);

                bool lastImageIsProfileImage = initialProfile.Designs.Any(design =>
                    design.Kind == DesignKind.Image &&
                    string.Equals(design.ImagePath, lastImage, StringComparison.OrdinalIgnoreCase));

                bool lastImageIsStoredAsset =
                    DesignAssetStore.IsStoredAsset(lastImage);

                initialBackground =
                    !string.IsNullOrWhiteSpace(lastImage) &&
                    File.Exists(lastImage) &&
                    (lastImageIsBuiltin || lastImageIsProfileImage || lastImageIsStoredAsset)
                        ? lastImage
                        : BuiltInBackgrounds[0];
            }

            initialProfile.BackgroundImagePath = initialBackground;

            kingState = new KingState(librarian)
            {
                Diagnostics = _diagnostics
            };
            DataContext = kingState;
            customDesignRenderer = new CustomDesignRenderer(MainCanvas);
            customDesignRenderer.Refresh(librarian.CurrentProfile);
            _renderedProfile = librarian.CurrentProfile;

            shiftManager = new ShiftManager(librarian)
            {
                Diagnostics = _diagnostics
            };
            layoutEditor = new LayoutEditor(
                MainCanvas,
                layoutEditorOverlay,
                layoutSelectionOutline,
                layoutEditorStatus,
                guidedHudEditSurface,
                new KeyValuePair<LayoutResizeHandle, Rectangle>[]
                {
                    new(LayoutResizeHandle.NorthWest, layoutHandleNorthWest),
                    new(LayoutResizeHandle.North, layoutHandleNorth),
                    new(LayoutResizeHandle.NorthEast, layoutHandleNorthEast),
                    new(LayoutResizeHandle.East, layoutHandleEast),
                    new(LayoutResizeHandle.SouthEast, layoutHandleSouthEast),
                    new(LayoutResizeHandle.South, layoutHandleSouth),
                    new(LayoutResizeHandle.SouthWest, layoutHandleSouthWest),
                    new(LayoutResizeHandle.West, layoutHandleWest)
                },
                shiftManager)
            {
                Diagnostics = _diagnostics
            };

            layoutEditor.RegisterRegion(Controls.TitleBox, titleBox);
            layoutEditor.RegisterRegion(Controls.TranslationBox, translationBox);
            layoutEditor.RegisterRegion(Controls.FrequencyBox, frequencyBox);
            layoutEditor.RegisterRegion(Controls.AliasBox, aliasBox);
            layoutEditor.RegisterRegion(Controls.ModeBox, modeBox);
            layoutEditor.RegisterRegion(Controls.VerseBox, verseContainer);
            layoutEditor.RegisterRegion(Controls.GuidedHud, guidedHudRegion);
            layoutEditor.RegisterRegion(Controls.GuidedSearchBox, searchBorder);
            layoutEditor.RegisterRegion(Controls.RightList, rightListViewport);
            layoutEditor.RegisterRegion(Controls.BottomList, bottomListViewport);
            layoutEditor.RegisterEditSurface(Controls.TitleBox, titleBoxEditSurface);
            layoutEditor.RegisterEditSurface(Controls.TranslationBox, translationBoxEditSurface);
            layoutEditor.RegisterEditSurface(Controls.FrequencyBox, frequencyBoxEditSurface);
            layoutEditor.RegisterEditSurface(Controls.AliasBox, aliasBoxEditSurface);
            layoutEditor.RegisterEditSurface(Controls.ModeBox, modeBoxEditSurface);
            layoutEditor.SelectionChanged += _ =>
            {
                if (_diagnostics.IsCollecting)
                    RecordControlSnapshots();
            };
            layoutEditor.EditModeChanged += _ =>
            {
                if (_diagnostics.IsCollecting)
                    RecordControlSnapshots();
            };

            kingState.PropertyChanged += KingState_PropertyChanged;
            kingState.ConfigurationChanged += KingState_ConfigurationChanged;

            backgroundImagePath = librarian.CurrentProfile.BackgroundImagePath;
            try
            {
                SetBackgroundImage(backgroundImagePath, updateProfile: false);
            }
            catch
            {
                backgroundImagePath = BuiltInBackgrounds[0];
                SetBackgroundImage(backgroundImagePath, updateProfile: false);
                librarian.CurrentProfile.BackgroundImagePath = backgroundImagePath;
            }

            // Remove imported files left behind by older background-import runs,
            // but retain every image still referenced by any profile or design.
            DesignAssetStore.CleanupUnusedAssets(librarian.Children.OfType<Profile>());

            optionsVisible = plumber.LastOptionsHint;

            transparentBrush = CreateFrozenBrush(
                Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF));

            inputHandler = new InputHandler(_aliasCatalog);
            inputHandler.AttachDiagnostics(_diagnostics);
            _database = BibleDatabase.Master(plumber.LastTranslationNumber);
            _database.Diagnostics = _diagnostics;
            _searchCoordinator = new BibleSearchCoordinator(PublishSearchResultFromWorker);
            translationCommandService = new TranslationCommandService(_database);
            translationCommandService.ActiveTranslationChanged += RefreshAfterAdminTranslationChange;
            navigator = new BibleNavigator(
                _database,
                plumber.LastMarks,
                plumber.LastBookNumber,
                plumber.LastChapterNumber,
                plumber.LastVerseNumber,
                _aliasCatalog)
            {
                Diagnostics = _diagnostics
            };

            ConnectNavigatorEvents();
            ConnectInputEvents();

            layout = plumber.LastPreferredLayout;

            PreviewKeyDown += MainWindow_PreviewKeyDown;
            PreviewMouseWheel += MainWindow_PreviewMouseWheel;
            Activated += MainWindow_Activated;
            Loaded += MainWindow_Loaded;
        }

        public sealed class BookAliasSuggestionItem
        {
            public string Alias { get; set; } = string.Empty;
            public string BookTitle { get; set; } = string.Empty;
            public int BookId { get; set; }
        }

        public sealed class MovementQuantifierOptionItem
        {
            public char Character { get; set; }
            public string Shortcut { get; set; } = string.Empty;
            public string QuantityText { get; set; } = string.Empty;
        }

        public sealed class MovementEnderOptionItem
        {
            public char Character { get; set; }

            public string Shortcut { get; set; } = string.Empty;

            public string Meaning { get; set; } = string.Empty;
        }

        private void ConnectNavigatorEvents()
        {
            navigator.HelpRequested += OpenHelpWindow;
            navigator.CopyVerseText += CopyVerse;
            navigator.CopyVerseName += CopyTitle;
            navigator.CopyBothTitleAndText += CopyAll;
            navigator.DisplaySearchResults += DisplaySearch;
            navigator.SearchRequested += QueueSearch;
            navigator.FiltersHaveChanged += DisplayFilters;
            navigator.ChangeBackgroundPlease += ChangeBackgroundImage;
            navigator.InterfaceChange += SwitchLayouts;
            navigator.SearchUiVisibilityChanged += SetGlobalUiVisibility;
            navigator.UserScrolledSomewhere += ScrollRightList;
        }

        private void ConnectInputEvents()
        {
            // ExitApplication is an instance event in the supplied InputHandler.
            inputHandler.ExitApplication += CloseApplication;
            inputHandler.SearchUiVisibilityChanged += SetSearchUiRequestedVisibility;
            inputHandler.ShowMarks += ShowMarks;
            inputHandler.PressEnterVisibilityChanged += SetPressEnterVisibility;
            inputHandler.ToggleOptions += ToggleOptions;
            inputHandler.AdminSession += AdminSesh;
        }

        private void ToggleOptions()
        {
            // InputHandler raises this while ProcessKey is running. The normal
            // key path calls InterfaceUpdate immediately afterwards, so this
            // handler only changes state and avoids refreshing the lists twice.
            optionsVisible = !optionsVisible;
        }

        private void KingState_PropertyChanged(
            object? sender,
            PropertyChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.PropertyName) ||
                e.PropertyName == nameof(KingState.ActiveProfile))
            {
                _diagnostics.Record(nameof(MainWindow), "PROFILE", "Active profile changed.",
                    kingState.DiagnosticsSnapshot());
                layoutEditor.RefreshSelection();
                Profile activeProfile = librarian.CurrentProfile;
                bool profileChanged = !ReferenceEquals(_renderedProfile, activeProfile);
                customDesignRenderer.Refresh(activeProfile);
                _renderedProfile = activeProfile;

                if (profileChanged)
                {
                    string nextBackground = activeProfile.BackgroundImagePath;
                    bool isBuiltin = BuiltInBackgrounds.Contains(nextBackground, StringComparer.OrdinalIgnoreCase);
                    bool isProfileImage = activeProfile.Designs.Any(design =>
                        design.Kind == DesignKind.Image &&
                        string.Equals(design.ImagePath, nextBackground, StringComparison.OrdinalIgnoreCase));
                    bool isStoredAsset = DesignAssetStore.IsStoredAsset(nextBackground);
                    if (string.IsNullOrWhiteSpace(nextBackground) || !File.Exists(nextBackground) ||
                        (!isBuiltin && !isProfileImage && !isStoredAsset))
                        nextBackground = BuiltInBackgrounds[0];
                    SetBackgroundImage(nextBackground);
                }
                else if (System.IO.Path.IsPathRooted(backgroundImagePath) &&
                         !DesignAssetStore.IsStoredAsset(backgroundImagePath) &&
                         !activeProfile.Designs.Any(design =>
                             design.Kind == DesignKind.Image &&
                             string.Equals(design.ImagePath, backgroundImagePath, StringComparison.OrdinalIgnoreCase)))
                {
                    SetBackgroundImage(BuiltInBackgrounds[0]);
                }
                lastMeasuredVerseWidth = -1;
                lastMeasuredVerseHeight = -1;
                AdjustVerseFontSize(force: true);
                InterfaceUpdate(commandWasProcessedByNavigator: false);
                SetGuidedSearchBoxVisibility();
                QueueControlSnapshot();
            }
        }

        private void KingState_ConfigurationChanged(Config config, string? propertyName)
        {
            QueueControlSnapshot();
        }

        private void QueueControlSnapshot()
        {
            if (!_diagnostics.IsCollecting || _controlSnapshotQueued)
                return;

            _controlSnapshotQueued = true;
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
            {
                _controlSnapshotQueued = false;
                if (!_diagnostics.IsCollecting)
                    return;

                // InterfaceUpdate has already applied the active profile's
                // brushes/visibility before this idle-priority snapshot runs.
                RecordActiveHighlight();
                RecordControlSnapshots();
                QueueTestBoundsRefresh();
            }));
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {

            UpdateVerseDisplay(force: true);

            if (layout == Layout.Classic)
                ShowClassicLayout(Visibility.Visible);
            else
                ShowGuidedLayout(Visibility.Visible);

            InterfaceUpdate(commandWasProcessedByNavigator: false);
        }

        protected override void OnClosed(EventArgs e)
        {
            PrepareToClose();
            _searchCoordinator.Dispose();
            base.OnClosed(e);
        }

        private void CloseApplication()
        {
            Application.Current?.Shutdown();
        }

        private void PrepareToClose()
        {

            // Ctrl+Q calls this before Shutdown, and OnClosed calls it again.
            // Save once, using the navigator's current verse rather than a UI
            // field that might not have been populated yet.
            if (settingsSaved)
                return;

            PersistSettingsSnapshot();
            settingsSaved = true;
        }

        /// <summary>
        /// Recomputes the compact alias delta only after a successful user alias
        /// mutation, then persists the ordinary settings snapshot.
        /// </summary>
        private void PersistAliasCatalogueChange()
        {
            // Alias suggestion models are cached by prefix. A successful
            // catalogue mutation invalidates those models before the next UI
            // refresh so the right-hand list never shows stale aliases.
            _aliasSuggestionCache.Clear();
            plumber.AliasOverrides = _aliasCatalog.ExportOverrides(plumber.AliasOverrides);
            plumber.AliasMappings = null;
            PersistSettingsSnapshot();
        }

        /// <summary>
        /// Refreshes and writes the settings snapshot. This is also used at
        /// the moment admin verification succeeds so a crash immediately
        /// afterwards cannot discard the user's one-time verification.
        /// </summary>
        private void PersistSettingsSnapshot()
        {
            Verse currentVerse = navigator.CurrentVerse;

            plumber.LastTranslationNumber = _database.TranslationNumber();
            plumber.LastMarks = navigator.BookMarks();
            plumber.LastBookNumber = currentVerse.BookId;
            plumber.LastChapterNumber = currentVerse.Chapter;
            plumber.LastVerseNumber = currentVerse.VerseNumber;
            plumber.LastVerseFontSizeAdjustment =
                NormalizeVerseFontSizeAdjustment(verseFontSizeAdjustment);
            plumber.LastImageFilePath = backgroundImagePath;
            plumber.LastPreferredLayout = layout;
            plumber.LastOptionsHint = optionsVisible;
            plumber.InstantSearchEnabled = instantSearchEnabled;
            plumber.ScrollWheelNavigationEnabled = scrollWheelNavigationEnabled;
            plumber.ActiveProfileName = librarian.CurrentProfile.Name;
            plumber.TerminalFileSystem = librarian.ExportFileSystem();

            SettingsGuy settingsGuy = new SettingsGuy();
            settingsGuy.saVe(plumber);
        }

        // =========================================================
        // EVENT-DRIVEN INPUT
        // =========================================================

        private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            _diagnostics.RecordKey("MainWindow", e);

            // Ctrl+Q is the application's global exit shortcut. Keep it
            // available while freemove owns keyboard input as well.
            if (e.Key == Key.Q &&
                (Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                e.Handled = true;
                CloseApplication();
                return;
            }

            // Ctrl+Alt+L toggles the diagnostic console.
            // The shortcut is reserved even for unverified users,
            // but it does nothing unless the current Windows account
            // has completed the one-time admin verification.
            if (TryHandleTestConsoleShortcut(e))
            {
                e.Handled = true;
                return;
            }

            // The admin terminal is modeless so the owner can be used during
            // freemove. If the owner receives a key while the terminal is
            // visible in normal admin mode, return input to the admin session
            // instead of passing it to Bible navigation.
            AdminWindow? terminal = activeAdminWindow;
            if (!layoutEditor.IsEnabled &&
                terminal != null &&
                terminal.IsVisible &&
                terminal.WindowState != WindowState.Minimized)
            {
                e.Handled = true;
                terminal.FocusCommandLine();
                return;
            }

            // Free-move can only be entered through the admin terminal's
            // elevated `freemove` command. Escape is the sole editor exit path.
            if (layoutEditor.IsEnabled && e.Key == Key.Escape)
            {
                layoutEditor.SetEditMode(false);
                e.Handled = true;

                activeAdminWindow?.RestoreFromFreeMove();
                return;
            }

            // Layout editing owns keyboard input until it is exited. In
            // particular, do not pass editor keystrokes into Bible navigation
            // or the terminal command parser.
            if (layoutEditor.IsEnabled)
            {
                // Keep the standard Windows close shortcut available while
                // the editor temporarily owns application keyboard input.
                if (e.Key == Key.System && e.SystemKey == Key.F4)
                    return;

                e.Handled = true;
                return;
            }

            // Ctrl+Alt+T is the familiar Linux desktop terminal shortcut.
            // It is intentionally available only to the Windows account that
            // completed the one-time in-app admin verification.
            if (TryHandleAdminTerminalShortcut(e))
            {
                e.Handled = true;
                return;
            }

            // Let custom TextBox, Slider, Button and CheckBox controls receive
            // their own keyboard interaction instead of treating those keys
            // as Bible-navigation input.
            if (customDesignRenderer.IsWithinCustomDesign(Keyboard.FocusedElement as DependencyObject))
                return;

            // Global verse zoom shortcuts are intercepted before the parser.
            // They therefore work in every mode, including partial aliases,
            // filters, query editing and absolute-path input.
            if (TryHandleVerseFontShortcut(e))
            {
                e.Handled = true;
                return;
            }

            EntireCommandStatus status = inputHandler.ProcessKey(e.Key);
            HandleInputResult(status);
            e.Handled = true;
        }

        /// <summary>
        /// Keeps the admin session in control whenever the owner is activated
        /// outside free-move, including an accidental Alt+Tab to MainWindow.
        /// </summary>
        private void MainWindow_Activated(object? sender, EventArgs e)
        {
            // Closing the modal Help window is an explicit request to return
            // keyboard focus to MainWindow, even when an admin terminal instance
            // happens to remain open in the background.
            if (suppressAdminTerminalRefocusAfterHelp)
            {
                suppressAdminTerminalRefocusAfterHelp = false;
                return;
            }

            AdminWindow? terminal = activeAdminWindow;
            if (layoutEditor.IsEnabled || terminal == null ||
                terminal.WindowState == WindowState.Minimized)
                return;

            // Defer until the activation event has completed. The terminal may
            // be in the middle of being shown or closed at this point.
            Dispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() =>
                {
                    if (!layoutEditor.IsEnabled &&
                        ReferenceEquals(activeAdminWindow, terminal) &&
                        terminal.IsVisible)
                    {
                        terminal.FocusCommandLine();
                    }
                }));
        }

        private bool TryHandleAdminTerminalShortcut(KeyEventArgs e)
        {
            if (!IsAdminVerifiedForCurrentUser)
                return false;

            ModifierKeys modifiers = Keyboard.Modifiers;
            if (modifiers != (ModifierKeys.Control | ModifierKeys.Alt))
                return false;

            Key pressedKey = e.Key == Key.System
                ? e.SystemKey
                : e.Key;

            if (pressedKey != Key.T)
                return false;

            ShowAdminTerminal();
            return true;
        }



        private bool TryHandleTestConsoleShortcut(KeyEventArgs e)
        {
            if (layoutEditor.IsEnabled)
                return false;

            ModifierKeys modifiers = Keyboard.Modifiers;

            if (modifiers != (ModifierKeys.Control | ModifierKeys.Alt))
                return false;

            Key pressedKey = e.Key == Key.System
                ? e.SystemKey
                : e.Key;

            if (pressedKey != Key.L)
                return false;

            // Authentication is checked every time the shortcut is used.
            if (!IsAdminVerifiedForCurrentUser)
            {
                _diagnostics.Record(
                    nameof(MainWindow),
                    "SECURITY",
                    "Rejected Ctrl+Alt+L: current Windows account is not admin-verified.");

                return true;
            }

            ToggleTestConsoleFromShortcut();

            return true;
        }

        private void CloseTestConsole()
        {
            _diagnostics.Record(
                nameof(MainWindow),
                "TEST MODE",
                "Test console closed.");

            kingState.TestControlsVisibility = Visibility.Collapsed;

            // Remove the visual diagnostic outlines.
            testBoundsOverlay.Children.Clear();

            _diagnostics.StopSession();

            Dispatcher.BeginInvoke(
                DispatcherPriority.Input,
                new Action(() =>
                {
                    if (!IsVisible)
                        return;

                    Activate();
                    MainCanvas.Focus();
                    Keyboard.Focus(MainCanvas);
                }));
        }

        private void ToggleTestConsoleFromShortcut()
        {
            if (!IsAdminVerifiedForCurrentUser || layoutEditor.IsEnabled)
                return;

            if (kingState.TestControlsVisibility == Visibility.Visible)
            {
                CloseTestConsole();
            }
            else
            {
                AdminWindow_TestModeRequested();
            }
        }

        private bool IsAdminVerifiedForCurrentUser =>
            !string.IsNullOrWhiteSpace(plumber.AdminVerifiedUserIdentity) &&
            string.Equals(
                plumber.AdminVerifiedUserIdentity,
                currentWindowsUserIdentity,
                StringComparison.Ordinal);

        private static string GetCurrentWindowsUserIdentity()
        {
            try
            {
                using WindowsIdentity identity = WindowsIdentity.GetCurrent();
                string? userSid = identity.User?.Value;
                if (!string.IsNullOrWhiteSpace(userSid))
                    return userSid;

                // Keep a distinct account name if Windows exposes the name but
                // not the SID. Prefix it with the local machine to avoid treating
                // identically named accounts on different machines as one user.
                if (!string.IsNullOrWhiteSpace(identity.Name))
                    return $"{Environment.MachineName}\\{identity.Name}";
            }
            catch
            {
                // Fall through to the machine/user fallback when the token SID
                // cannot be read. A shared constant here would accidentally
                // treat every Windows account as the same admin identity.
            }

            return $"{Environment.MachineName}\\{Environment.UserDomainName}\\{Environment.UserName}";
        }


        // =========================================================
        // TEST MODE VISUAL BOUNDS
        // =========================================================

        private void QueueTestBoundsRefresh()
        {
            if (kingState.TestControlsVisibility != Visibility.Visible ||
                _testBoundsRefreshQueued)
            {
                return;
            }

            _testBoundsRefreshQueued = true;

            Dispatcher.BeginInvoke(
                DispatcherPriority.ContextIdle,
                new Action(() =>
                {
                    _testBoundsRefreshQueued = false;

                    if (kingState.TestControlsVisibility != Visibility.Visible)
                    {
                        testBoundsOverlay.Children.Clear();
                        return;
                    }

                    RefreshTestBoundsOverlay();
                }));
        }


        private void RefreshTestBoundsOverlay()
        {
            testBoundsOverlay.Children.Clear();

            DrawTestBoundsForChildren(MainCanvas);
        }


        private void DrawTestBoundsForChildren(DependencyObject parent)
        {
            int childCount = VisualTreeHelper.GetChildrenCount(parent);

            for (int i = 0; i < childCount; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);

                // Do not draw outlines around the diagnostics console
                // or the layout editor's own selection surfaces.
                if (ReferenceEquals(child, testBoundsOverlay) ||
                    ReferenceEquals(child, testControlsPanel) ||
                    ReferenceEquals(child, layoutEditorOverlay))
                {
                    continue;
                }

                if (child is FrameworkElement element &&
                    element.IsVisible &&
                    element.ActualWidth > 2 &&
                    element.ActualHeight > 2 &&
                    (
                        element is Border ||
                        element is TextBlock ||
                        element is Control ||
                        element is Panel ||
                        element is Image ||
                        element is Shape
                    ))
                {
                    try
                    {
                        GeneralTransform transform =
                            element.TransformToAncestor(MainCanvas);

                        Rect bounds = transform.TransformBounds(
                            new Rect(
                                0,
                                0,
                                element.ActualWidth,
                                element.ActualHeight));

                        if (bounds.Width > 2 && bounds.Height > 2)
                        {
                            Rectangle outline = new Rectangle
                            {
                                Width = bounds.Width,
                                Height = bounds.Height,

                                Stroke = GetTestBoundsBrush(element),

                                StrokeThickness = 1.5,

                                Fill = Brushes.Transparent,

                                IsHitTestVisible = false,

                                SnapsToDevicePixels = true
                            };

                            Canvas.SetLeft(outline, bounds.Left);
                            Canvas.SetTop(outline, bounds.Top);

                            testBoundsOverlay.Children.Add(outline);
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        // Ignore elements that cannot be transformed
                        // into MainCanvas coordinates.
                    }
                }

                // Continue recursively through the visual tree.
                DrawTestBoundsForChildren(child);
            }
        }


        private static Brush GetTestBoundsBrush(FrameworkElement element)
        {
            if (element is Border)
                return Brushes.DeepSkyBlue;

            if (element is TextBlock)
                return Brushes.Orange;

            if (element is Control)
                return Brushes.LimeGreen;

            if (element is Panel)
                return Brushes.Magenta;

            return Brushes.Yellow;
        }


        private void TestPanelExit_Click(object sender, RoutedEventArgs e)
        {
            CloseTestConsole();

            // This is a genuine WPF button-click event,
            // so setting Handled is perfectly valid.
            e.Handled = true;
        }

        private void TestKeyboardToggle_Click(object sender, RoutedEventArgs e)
        {
            bool show = testKeyboardPanel.Visibility != Visibility.Visible;
            testKeyboardPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            testKeyboardToggleButton.Content = show ? "HIDE KEYS" : "KEYS";
            if (show)
                testKeyboardScrollViewer.ScrollToEnd();
            e.Handled = true;
        }

        private void RefreshDiagnosticsDisplay()
        {
            testLogEmptyState.Visibility = _diagnostics.Entries.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            testLogScrollViewer.ScrollToEnd();
        }

        private bool TryHandleVerseFontShortcut(KeyEventArgs e)
        {
            ModifierKeys modifiers = Keyboard.Modifiers;

            bool controlHeld = (modifiers & ModifierKeys.Control) != 0;
            bool shiftHeld = (modifiers & ModifierKeys.Shift) != 0;

            if (!controlHeld)
                return false;

            // Ctrl+Shift+> / Ctrl+Shift+< on the main keyboard.
            if (shiftHeld && e.Key == Key.OemPeriod)
            {
                ChangeVerseFontSize(VerseFontSizeStep);
                return true;
            }

            if (shiftHeld && e.Key == Key.OemComma)
            {
                ChangeVerseFontSize(-VerseFontSizeStep);
                return true;
            }

            // Also support Ctrl+Numpad+/- and Ctrl+=/- as convenient aliases.
            switch (e.Key)
            {
                case Key.Add:
                case Key.OemPlus:
                    ChangeVerseFontSize(VerseFontSizeStep);
                    return true;

                case Key.Subtract:
                case Key.OemMinus:
                    ChangeVerseFontSize(-VerseFontSizeStep);
                    return true;

                default:
                    return false;
            }
        }

        private void ChangeVerseFontSize(double adjustment)
        {
            verseFontSizeAdjustment = NormalizeVerseFontSizeAdjustment(
                verseFontSizeAdjustment + adjustment);

            // Force a fresh fit calculation so the manual adjustment is
            // immediately reflected, even when the window size is unchanged.
            AdjustVerseFontSize(force: true);
        }

        private static double NormalizeVerseFontSizeAdjustment(double adjustment)
        {
            // Old settings files do not contain this value, and malformed or
            // non-finite values must never reach WPF's FontSize property.
            if (!double.IsFinite(adjustment))
                return 0;

            return Math.Clamp(
                adjustment,
                MinVerseFontSize - MaxVerseFontSize,
                MaxManualVerseFontSize - MinVerseFontSize);
        }

        // Processes a character originating from a clickable UI option.
        // This deliberately uses the same parser as ordinary keyboard input.
        private void ProcessInputCharacter(char character)
        {
            EntireCommandStatus status = inputHandler.ProcessCharacter(character);

            HandleInputResult(status);
        }


        // Shared processing pipeline for keyboard and mouse input.
        private void HandleInputResult(EntireCommandStatus status)
        {
            long searchGenerationAtInputStart = _searchCoordinator.LatestGeneration;

            if (_diagnostics.IsCollecting)
            {
                _diagnostics.Record(nameof(MainWindow), "INPUT RESULT", status.ToString(),
                    inputHandler.DiagnosticsSnapshot());
            }

            if (status == EntireCommandStatus.Valid)
            {
                Command? command = inputHandler.GetCommand();

                if (command != null)
                {
                    if (_diagnostics.IsCollecting)
                    {
                        _diagnostics.Record(nameof(MainWindow), "NAVIGATION COMMAND",
                            $"Mode={command.Mode}; Direction={command.Direction}; Quantity={command.Quantity}; SearchText=\"{command.SearchText}\"");
                    }
                    navigator.ProcessCommand(command);
                    ApplyNavigationAnimations(command.Mode);

                    // A completed filter token can emit a lightweight request
                    // refresh command. Follow it with the full live query when
                    // instant-search is enabled, just as we do for typed query text.
                    RunInstantSearchIfNeeded();
                    InterfaceUpdate(commandWasProcessedByNavigator: true);

                    UpdateVerseDisplay();
                    InvalidateSearchIfModeExited(searchGenerationAtInputStart);

                    return;
                }
            }

            RunInstantSearchIfNeeded();
            InterfaceUpdate(commandWasProcessedByNavigator: false);
            InvalidateSearchIfModeExited(searchGenerationAtInputStart);
        }

        private void InvalidateSearchIfModeExited(long generationAtInputStart)
        {
            if (inputHandler.getState() is not (State.Query or State.Filter or State.Choice) &&
                _searchCoordinator.LatestGeneration == generationAtInputStart)
            {
                _searchCoordinator.Invalidate();
            }
        }

        private void AdminSesh()
        {
            // Once verified, this Windows account keeps admin access. The
            // first successful unlock still requires the exact sudo -i query
            // and the Exodus 28:17 / English-KJV context checked by the parser
            // and BibleNavigator respectively.
            if (IsAdminVerifiedForCurrentUser)
            {
                ShowAdminTerminal();
                return;
            }

            if (navigator.IsAdminUnlockContextValid())
            {
                plumber.AdminVerifiedUserIdentity = currentWindowsUserIdentity;
                PersistSettingsSnapshot();
                ShowAdminTerminal();
                return;
            }

            // An unsuccessful first-time unlock remains an ordinary search.
            Command? attemptedCommand = inputHandler.GetCommand();
            if (attemptedCommand != null)
            {
                navigator.ProcessCommand(attemptedCommand);
                ApplyNavigationAnimations(attemptedCommand.Mode);
            }
        }

        private void GuidedModeBox_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (layout != Layout.Guided || sender is not FrameworkElement element)
                return;

            State? target = element.Tag?.ToString() switch
            {
                "B" => State.B,
                "C" => State.C,
                "V" => State.V,
                "S" => State.S,
                _ => null
            };

            if (target == null)
                return;

            // The semicolon label can be clicked while a command is being
            // entered; re-selecting S should not clear that in-progress input.
            // Keep the existing B/C/V click behavior unchanged.
            if (target.Value != State.S || inputHandler.getState() != State.S)
            {
                inputHandler.SelectNavigationMode(target.Value);

                // Refresh only the interface. No BibleNavigator command is needed.
                InterfaceUpdate(commandWasProcessedByNavigator: false);
            }

            e.Handled = true;
        }

        private void GuidedSearchBox_MouseEnter(object sender, MouseEventArgs e)
        {
            if (layout != Layout.Guided ||
                searchBorder.Visibility != Visibility.Visible ||
                guidedSearchAnimationRunning)
            {
                return;
            }

            // A small upward nudge replays the same easing on hover without
            // moving the Search panel out of the screen or affecting parsing.
            AnimateGuidedSearchEntrance(fromScreen: false);
        }

        private void AnimateGuidedSearchEntrance(bool fromScreen)
        {
            if (searchBorder.RenderTransform is not TranslateTransform transform)
            {
                transform = new TranslateTransform();
                searchBorder.RenderTransform = transform;
            }

            int version = ++guidedSearchAnimationVersion;
            guidedSearchAnimationRunning = true;

            double startOffset = fromScreen
                ? Math.Max(searchBorder.ActualHeight + 12.0, 44.0)
                : 14.0;

            transform.BeginAnimation(TranslateTransform.YProperty, null);
            searchBorder.BeginAnimation(UIElement.OpacityProperty, null);

            transform.Y = startOffset;
            searchBorder.Opacity = 0.0;

            TimeSpan middleTime = TimeSpan.FromMilliseconds(125);
            TimeSpan endTime = TimeSpan.FromMilliseconds(250);

            DoubleAnimationUsingKeyFrames slide = new();
            slide.KeyFrames.Add(new EasingDoubleKeyFrame(
                startOffset,
                KeyTime.FromTimeSpan(TimeSpan.Zero)));
            slide.KeyFrames.Add(new EasingDoubleKeyFrame(
                startOffset * 0.18,
                KeyTime.FromTimeSpan(middleTime))
            {
                EasingFunction = new QuadraticEase
                {
                    EasingMode = EasingMode.EaseIn
                }
            });
            slide.KeyFrames.Add(new EasingDoubleKeyFrame(
                0.0,
                KeyTime.FromTimeSpan(endTime))
            {
                EasingFunction = new QuadraticEase
                {
                    EasingMode = EasingMode.EaseOut
                }
            });

            DoubleAnimationUsingKeyFrames fade = new();
            fade.KeyFrames.Add(new EasingDoubleKeyFrame(
                0.0,
                KeyTime.FromTimeSpan(TimeSpan.Zero)));
            fade.KeyFrames.Add(new EasingDoubleKeyFrame(
                1.0,
                KeyTime.FromTimeSpan(endTime))
            {
                EasingFunction = new QuadraticEase
                {
                    EasingMode = EasingMode.EaseOut
                }
            });

            slide.Completed += (animationSender, animationArgs) =>
            {
                if (version != guidedSearchAnimationVersion)
                    return;

                transform.BeginAnimation(TranslateTransform.YProperty, null);
                transform.Y = 0.0;
                searchBorder.BeginAnimation(UIElement.OpacityProperty, null);
                searchBorder.Opacity = 1.0;
                guidedSearchAnimationRunning = false;
            };

            transform.BeginAnimation(
                TranslateTransform.YProperty,
                slide,
                HandoffBehavior.SnapshotAndReplace);
            searchBorder.BeginAnimation(
                UIElement.OpacityProperty,
                fade,
                HandoffBehavior.SnapshotAndReplace);
        }

        private void ResetGuidedSearchAnimation()
        {
            // Only stop the custom entrance while it is actually running.
            // SetAnimatedVisibility also animates Opacity; cancelling that
            // shared property when no custom animation is active would leave
            // a partially hidden Search panel stranded on screen.
            if (!guidedSearchAnimationRunning)
                return;

            // Invalidates any completion callback still queued by this run.
            guidedSearchAnimationVersion++;
            guidedSearchAnimationRunning = false;

            if (searchBorder.RenderTransform is TranslateTransform transform)
            {
                transform.BeginAnimation(TranslateTransform.YProperty, null);
                transform.Y = 0.0;
            }

            searchBorder.BeginAnimation(UIElement.OpacityProperty, null);
            searchBorder.Opacity = 1.0;
        }

        private void ShowAdminTerminal()
        {
            // Keep a single terminal instance so its history, transcript and
            // Vim session survive temporarily entering free-move mode.
            if (activeAdminWindow != null)
            {
                bool isOpening =
                    !activeAdminWindow.IsVisible ||
                    activeAdminWindow.WindowState == WindowState.Minimized;

                if (!activeAdminWindow.IsVisible)
                    activeAdminWindow.Show();

                if (activeAdminWindow.WindowState == WindowState.Minimized)
                    activeAdminWindow.WindowState = WindowState.Normal;

                if (isOpening)
                    activeAdminWindow.ShowStartupMessage();

                activeAdminWindow.Activate();
                activeAdminWindow.FocusCommandLine();
                return;
            }

            AdminWindow adminWindow = new AdminWindow(
                kingState,
                librarian,
                adminSecurityService,
                _diagnostics,
                () => IsAdminVerifiedForCurrentUser,
                args => translationCommandService.Execute(args),
                (args, progress) => translationCommandService.ExecuteAsync(args, progress))
            {
                Owner = this
            };

            adminWindow.ConfigureTerminalFeatures(
                instantSearchEnabled,
                scrollWheelNavigationEnabled);
            adminWindow.ConfigureBibleAliases(
                () => navigator.VerseEncodedNumber(),
                FormatBibleReference,
                alias => _aliasCatalog.TryResolve(alias, out int reference)
                    ? reference
                    : null,
                reference => _aliasCatalog.FindAlias(reference),
                (alias, reference) =>
                {
                    // Capture both sides of the one-to-one mapping so a failed
                    // disk save cannot leave the live catalogue changed while
                    // settings.json still contains the previous state.
                    AliasOverrides? previousOverrides = plumber.AliasOverrides;
                    bool aliasPreviouslyExisted =
                        _aliasCatalog.TryResolve(alias, out int previousAliasVerse);
                    string? previousTargetAlias = _aliasCatalog.FindAlias(reference);

                    if (!_aliasCatalog.SetAlias(alias, reference))
                        throw new InvalidOperationException("The alias could not be saved.");

                    try
                    {
                        PersistAliasCatalogueChange();
                    }
                    catch
                    {
                        _aliasCatalog.RemoveAlias(alias);
                        if (aliasPreviouslyExisted)
                            _aliasCatalog.SetAlias(alias, previousAliasVerse);
                        if (!string.IsNullOrWhiteSpace(previousTargetAlias) &&
                            !string.Equals(previousTargetAlias, alias, StringComparison.Ordinal))
                        {
                            _aliasCatalog.SetAlias(previousTargetAlias, reference);
                        }
                        plumber.AliasOverrides = previousOverrides;
                        throw;
                    }

                    UpdateAliasSuggestions();
                    ApplyRightListVisibility();
                },
                alias =>
                {
                    AliasOverrides? previousOverrides = plumber.AliasOverrides;
                    if (!_aliasCatalog.TryResolve(alias, out int previousVerse) ||
                        !_aliasCatalog.RemoveAlias(alias))
                    {
                        throw new InvalidOperationException("The alias no longer exists.");
                    }

                    try
                    {
                        PersistAliasCatalogueChange();
                    }
                    catch
                    {
                        _aliasCatalog.SetAlias(alias, previousVerse);
                        plumber.AliasOverrides = previousOverrides;
                        throw;
                    }

                    UpdateAliasSuggestions();
                    ApplyRightListVisibility();
                });

            adminWindow.InstantSearchChanged += SetInstantSearchEnabled;
            adminWindow.ScrollWheelNavigationChanged += SetScrollWheelNavigationEnabled;

            activeAdminWindow = adminWindow;

            adminWindow.FreeMoveRequested += AdminWindow_FreeMoveRequested;
            adminWindow.FreeMoveTerminalHidden += AdminWindow_FreeMoveTerminalHidden;
            adminWindow.TestModeRequested += AdminWindow_TestModeRequested;
            adminWindow.ImagePasteRequested += PasteImageFromClipboard;
            adminWindow.SetBackgroundRequested += path => SetBackgroundImage(path);
            adminWindow.Closed += AdminWindow_Closed;

            // The terminal is modeless so the owner remains available during
            // free-move. No transparent overlay is placed over the main window.
            adminWindow.Show();
            adminWindow.ShowStartupMessage();
            adminWindow.FocusCommandLine();

            inputHandler.ExitSearchMode();
        }

        private string FormatBibleReference(int encodedReference)
        {
            int bookId = encodedReference / 1_000_000;
            int chapter = (encodedReference / 1_000) % 1_000;
            int verseNumber = encodedReference % 1_000;
            return $"{Verse.GetBookTitle(bookId, _database.TranslationNumber())} {chapter}:{verseNumber}";
        }

        private void SetInstantSearchEnabled(bool enabled)
        {
            instantSearchEnabled = enabled;
            plumber.InstantSearchEnabled = enabled;
            _lastInstantSearchDraft = null;
            _searchCoordinator.Invalidate();
            PersistSettingsSnapshot();

            if (enabled)
            {
                RunInstantSearchIfNeeded();
                InterfaceUpdate(commandWasProcessedByNavigator: true);
            }
        }

        private void SetScrollWheelNavigationEnabled(bool enabled)
        {
            scrollWheelNavigationEnabled = enabled;
            plumber.ScrollWheelNavigationEnabled = enabled;
            PersistSettingsSnapshot();
        }

        private void RunInstantSearchIfNeeded()
        {
            State state = inputHandler.getState();
            if (state is not (State.Query or State.Filter))
                return;

            if (!inputHandler.CanRunSearchImmediately)
            {
                // A cleared or unfinished draft supersedes any search that was
                // still running for the previous complete draft.
                _searchCoordinator.Invalidate();
                return;
            }

            string draft = inputHandler.CurrentSearchDraft;
            if (!instantSearchEnabled)
            {
                // With live search disabled, an edited draft must still make
                // any result for the previously submitted draft obsolete.
                if (!string.Equals(draft, _lastInstantSearchDraft, StringComparison.Ordinal))
                    _searchCoordinator.Invalidate();
                return;
            }

            if (string.IsNullOrWhiteSpace(draft) ||
                string.Equals(draft, _lastInstantSearchDraft, StringComparison.Ordinal))
            {
                return;
            }

            try
            {
                _isSchedulingInstantSearch = true;
                navigator.ProcessCommand(new Command
                {
                    Mode = State.Query,
                    Quantity = 0,
                    Direction = Direct.Absolute,
                    SearchText = draft
                });
                inputHandler.MarkInstantSearchCompleted();
                _lastInstantSearchDraft = draft;
            }
            catch (Exception ex)
            {
                _diagnostics.Record(nameof(MainWindow), "INSTANT SEARCH",
                    "The live search draft could not be processed.", ex.ToString());
            }
            finally
            {
                _isSchedulingInstantSearch = false;
            }
        }

        private void QueueSearch(
            SearchRequest request,
            string searchQuery,
            string databasePath,
            int displayTranslationId,
            long databaseVersion)
        {
            if (_isSchedulingInstantSearch)
            {
                // Short-only terms cannot use the trigram index and fall back
                // to the translation-wide exact SQL scan. Give those live
                // drafts a longer quiet period without suppressing valid hits.
                TimeSpan delay = BibleSearchCoordinator.HasIndexedTerm(request.SearchText)
                    ? TimeSpan.FromMilliseconds(160)
                    : TimeSpan.FromMilliseconds(320);

                _searchCoordinator.ScheduleDebounced(
                    request,
                    searchQuery,
                    databasePath,
                    displayTranslationId,
                    databaseVersion,
                    delay);
                inputHandler.SetSearchResultsAvailable(false);
                return;
            }

            // Explicit Enter/refresh requests bypass the live-search debounce.
            _searchCoordinator.ScheduleImmediate(
                request,
                searchQuery,
                databasePath,
                displayTranslationId,
                databaseVersion);
            inputHandler.SetSearchResultsAvailable(false);

            if (inputHandler.getState() is State.Query or State.Filter)
                _lastInstantSearchDraft = inputHandler.CurrentSearchDraft;
        }

        private void PublishSearchResultFromWorker(BibleSearchWorkResult result)
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                return;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                // Check again after dispatch: another key may have queued a
                // newer search while this result was waiting for the UI thread.
                if (result.Generation != _searchCoordinator.LatestGeneration ||
                    result.DatabaseVersion != _database.SearchDataVersion ||
                    result.DisplayTranslationId != _database.TranslationNumber())
                {
                    return;
                }

                if (result.Error != null)
                {
                    _diagnostics.Record(nameof(MainWindow), "BACKGROUND SEARCH",
                        "The search worker could not complete the current request.",
                        result.Error.ToString());
                    return;
                }

                navigator.CompleteSearch(
                    result.SearchQuery,
                    result.Results ?? new List<Verse>());
            }));
        }

        private void MainWindow_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (!scrollWheelNavigationEnabled ||
                layoutEditor.IsEnabled ||
                kingState.TestControlsVisibility == Visibility.Visible ||
                IsWithinListOrScrollViewer(e.OriginalSource as DependencyObject))
            {
                return;
            }

            State state = inputHandler.getState();
            if (state is not (State.B or State.C or State.V))
                return;

            int steps = Math.Max(1, Math.Abs(e.Delta) / 120);
            navigator.ProcessCommand(new Command
            {
                Mode = state,
                Direction = e.Delta > 0 ? Direct.Up : Direct.Down,
                Quantity = steps
            });

            ApplyNavigationAnimations(state);
            InterfaceUpdate(commandWasProcessedByNavigator: true);
            UpdateVerseDisplay();
            e.Handled = true;
        }

        private static bool IsWithinListOrScrollViewer(DependencyObject? element)
        {
            while (element != null)
            {
                if (element is ListBox || element is ScrollViewer)
                    return true;

                DependencyObject? parent = null;
                try
                {
                    parent = VisualTreeHelper.GetParent(element);
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
                {
                    // Non-visual ContentElements are followed through the logical tree.
                }

                element = parent ?? LogicalTreeHelper.GetParent(element);
            }

            return false;
        }

        private void RefreshAfterAdminTranslationChange()
        {
            navigator.RefreshCurrentVerseForTranslation();

            lastDisplayedBook = -1;
            lastDisplayedChapter = -1;
            lastDisplayedVerse = -1;
            lastDisplayedTranslation = -1;
            lastGuidedBook = -1;
            lastGuidedChapter = -1;
            lastGuidedVerse = -1;
            lastGuidedTranslation = -1;

            UpdateVerseDisplay(force: true);
            InterfaceUpdate(commandWasProcessedByNavigator: false);
            PersistSettingsSnapshot();
        }

        private void AdminWindow_TestModeRequested()
        {
            _diagnostics.StartSession();

            AdminWindow? terminal = activeAdminWindow;
            terminal?.HideForTestMode();
            kingState.TestControlsVisibility = Visibility.Visible;
            QueueTestBoundsRefresh();
            _diagnostics.Record(nameof(MainWindow), "TEST MODE",
                "Diagnostics console activated; keyboard control returned to MainWindow.",
                "The modeless terminal is hidden, not closed, preserving its transcript, history and Vim session.");

            RecordDiagnosticsSnapshots();

            // Hiding the owned terminal and activating its owner can trigger
            // WPF activation events. Defer focus until those transitions finish.
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (!IsVisible || (terminal != null && terminal.IsVisible))
                    return;

                Activate();
                MainCanvas.Focus();
                Keyboard.Focus(MainCanvas);
            }));
        }

        private void AdminWindow_FreeMoveRequested()
        {
            if (activeAdminWindow == null || layoutEditor.IsEnabled)
                return;

            // Prepare the editor before the terminal slides away.
            layoutEditor.SetEditMode(true);
            activeAdminWindow.AnimateOutForFreeMove();
        }

        private void AdminWindow_FreeMoveTerminalHidden()
        {
            if (!layoutEditor.IsEnabled)
                return;

            // Focus on the next dispatcher input pass, after the owned window's
            // Hide() and activation hand-off have finished.
            Dispatcher.BeginInvoke(
                DispatcherPriority.Input,
                new Action(() =>
                {
                    if (!layoutEditor.IsEnabled || !IsVisible)
                        return;

                    Activate();
                    MainCanvas.Focus();
                    Keyboard.Focus(MainCanvas);
                }));
        }

        private void AdminWindow_Closed(object? sender, EventArgs e)
        {
            if (ReferenceEquals(sender, activeAdminWindow))
                activeAdminWindow = null;

            if (layoutEditor.IsEnabled)
                layoutEditor.SetEditMode(false);

            inputHandler.ExitSearchMode();

            // Explicitly hand keyboard focus back after WPF has completed the
            // owned-window close/activation transition.
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (!IsVisible || activeAdminWindow != null)
                    return;

                Activate();
                MainCanvas.Focus();
                Keyboard.Focus(MainCanvas);
            }));
        }


        private void RecordDiagnosticsSnapshots()
        {
            _diagnostics.Record(nameof(MainWindow), "SNAPSHOT", "MainWindow state",
                $"Layout={layout}; GlobalUiVisible={globalUiVisible}; SearchUiRequestedVisible={searchUiRequestedVisible}; " +
                $"MarksVisible={marksVisible}; EnterVisible={enterVisible}; OptionsVisible={optionsVisible}; " +
                $"AdminTerminalVisible={activeAdminWindow?.IsVisible ?? false}; TestPanelVisibility={kingState.TestControlsVisibility}; " +
                $"LayoutEditorEnabled={layoutEditor.IsEnabled}; SelectedControl={layoutEditor.SelectedControl?.ToString() ?? "<none>"}; " +
                $"Window={ActualWidth:0.##}x{ActualHeight:0.##}");
            _diagnostics.Record(nameof(InputHandler), "SNAPSHOT", "Navigation input/parser state",
                inputHandler.DiagnosticsSnapshot());
            _diagnostics.Record(nameof(BibleNavigator), "SNAPSHOT", "Navigation state",
                navigator.DiagnosticsSnapshot());
            _diagnostics.Record(nameof(BibleDatabase), "SNAPSHOT", "Database state",
                _database.DiagnosticsSnapshot());
            _diagnostics.Record(nameof(Librarian), "SNAPSHOT", "Virtual filesystem/profile state",
                librarian.DiagnosticsSnapshot());
            _diagnostics.Record(nameof(KingState), "SNAPSHOT", "Observable application state",
                kingState.DiagnosticsSnapshot());
            _diagnostics.Record(nameof(LayoutEditor), "SNAPSHOT", "Registered layout regions",
                $"Enabled={layoutEditor.IsEnabled}; Selected={layoutEditor.SelectedControl?.ToString() ?? "<none>"}; " +
                $"Registered={string.Join(", ", layoutEditor.RegisteredControls)}; " +
                $"Unregistered={string.Join(", ", Enum.GetValues(typeof(Controls)).Cast<Controls>().Where(c => !layoutEditor.IsRegionRegistered(c)))}");
            if (activeAdminWindow != null)
                _diagnostics.Record(nameof(AdminWindow), "SNAPSHOT", "Terminal and processor state",
                    activeAdminWindow.DiagnosticsSnapshot());

            RecordActiveHighlight(force: true);
            RecordControlSnapshots(force: true);
        }

        private readonly Dictionary<Controls, string> _lastControlSnapshots = new();

        private void RecordControlSnapshots(bool force = false)
        {
            // Diagnostics are opt-in. Do not inspect controls, resolve profile
            // configs, walk layout state, or allocate snapshot strings otherwise.
            if (!_diagnostics.IsCollecting)
                return;

            foreach (Controls control in Enum.GetValues(typeof(Controls)))
            {
                Config config;
                try
                {
                    config = kingState.ActiveProfile.GetControlConfig(control);
                }
                catch (Exception ex)
                {
                    _diagnostics.Record(nameof(MainWindow), "CONTROL CONFIG ERROR",
                        $"Could not inspect {control} configuration.", ex.Message);
                    continue;
                }

                FrameworkElement? element = GetControlElement(control);
                FrameworkElement? styledElement = GetControlStyleElement(control) ?? element;
                string actualSize = element == null
                    ? "<not mapped>"
                    : $"{element.ActualWidth:0.##}x{element.ActualHeight:0.##}";
                string actualPosition = element switch
                {
                    Window window => $"Window=({window.Left:0.##},{window.Top:0.##})",
                    null => "<not mapped>",
                    _ => $"Canvas=({Canvas.GetLeft(element):0.##},{Canvas.GetTop(element):0.##})"
                };
                string font = styledElement switch
                {
                    TextBlock text => text.FontSize.ToString("0.##"),
                    Control controlElement => controlElement.FontSize.ToString("0.##"),
                    _ => "n/a"
                };
                string foreground = styledElement switch
                {
                    TextBlock text => BrushText(text.Foreground),
                    Control controlElement => BrushText(controlElement.Foreground),
                    _ => "n/a"
                };
                string background = styledElement switch
                {
                    Border borderr => BrushText(borderr.Background),
                    Panel panel => BrushText(panel.Background),
                    TextBlock text => BrushText(text.Background),
                    Control controlElement => BrushText(controlElement.Background),
                    _ => "n/a"
                };
                string border = styledElement is Border borderElement
                    ? BrushText(borderElement.BorderBrush)
                    : "n/a";
                bool highlighted = IsControlHighlighted(control, _lastHighlightTarget);

                string snapshot =
                    $"{control}: configured=({config.Left:0.##},{config.Top:0.##},{FormatDimension(config.Width)},{FormatDimension(config.Height)}); " +
                    $"actual={actualSize} {actualPosition}; actualFont={font}; configuredFont={config.FontSize:0.##}; contentScale={config.ContentScale:0.##}; " +
                    $"configuredVisibility={config.Visibility}; actualVisibility={element?.Visibility.ToString() ?? "<not mapped>"}; " +
                    $"registeredForLayout={layoutEditor.IsRegionRegistered(control)}; selected={layoutEditor.SelectedControl == control}; highlighted={highlighted}; " +
                    $"configuredColours=[foreground={BrushText(config.Foreground)}, background={BrushText(config.Background)}, border={BrushText(config.BorderBrush)}, accent={BrushText(config.Accent)}]; " +
                    $"actualColours=[foreground={foreground}, background={background}, border={border}]";

                if (force || !_lastControlSnapshots.TryGetValue(control, out string? previous) ||
                    !string.Equals(previous, snapshot, StringComparison.Ordinal))
                {
                    _diagnostics.Record(nameof(MainWindow), "CONTROL", snapshot);
                    _lastControlSnapshots[control] = snapshot;
                }
            }
        }

        private FrameworkElement? GetControlElement(Controls control) => control switch
        {
            Controls.TitleBox => titleBox,
            Controls.TranslationBox => translationBox,
            Controls.VerseBox => verseContainer,
            Controls.AliasBox => aliasBox,
            Controls.FrequencyBox => frequencyBox,
            Controls.EnterBox => refreshSearchBox,
            Controls.BottomList => bottomListViewport,
            Controls.RightList => rightListViewport,
            Controls.GuidedHud => guidedHudRegion,
            Controls.GuidedSearchBox => searchBorder,
            Controls.ModeBox => modeBox,
            Controls.BufferBox => bufferBoxBorder,
            Controls.Terminal => activeAdminWindow,
            _ => null
        };

        private FrameworkElement? GetControlStyleElement(Controls control) => control switch
        {
            Controls.VerseBox => verseBox,
            Controls.RightList => rightListBorder,
            Controls.BottomList => bottomListBorder,
            Controls.GuidedHud => guidedHudRegion,
            Controls.GuidedSearchBox => searchBorder,
            Controls.BufferBox => bufferBoxBorder,
            _ => GetControlElement(control)
        };

        private bool IsControlHighlighted(Controls control, string? target)
        {
            bool isTarget = target switch
            {
                "bottomListBorder" => control == Controls.BottomList,
                "rightListBorder" => control == Controls.RightList,
                "bufferBoxBorder" => control == Controls.BufferBox,
                "searchBorder" => control == Controls.GuidedSearchBox,
                "semicolonCommandBorder" => control == Controls.GuidedHud,
                "bBorder" or "cBorder" or "vBorder" => control == Controls.GuidedHud,
                _ => false
            };

            return isTarget && IsHighlightVisible(target!);
        }

        private bool IsHighlightVisible(string target) => target switch
        {
            "bottomListBorder" => bottomListBorder.IsVisible,
            "rightListBorder" => rightListBorder.IsVisible,
            "bufferBoxBorder" => bufferBoxBorder.IsVisible,
            "searchBorder" => searchBorder.IsVisible,
            "semicolonCommandBorder" => semicolonCommandBorder.IsVisible,
            "bBorder" => bBorder.IsVisible,
            "cBorder" => cBorder.IsVisible,
            "vBorder" => vBorder.IsVisible,
            _ => false
        };

        private Brush? GetActualHighlightBrush(string target) => target switch
        {
            "bottomListBorder" => bottomListBorder.BorderBrush,
            "rightListBorder" => rightListBorder.BorderBrush,
            "bufferBoxBorder" => bufferBoxBorder.BorderBrush,
            "searchBorder" => searchBorder.BorderBrush,
            "semicolonCommandBorder" => semicolonCommandBorder.BorderBrush,
            "bBorder" => bBorder.BorderBrush,
            "cBorder" => cBorder.BorderBrush,
            "vBorder" => vBorder.BorderBrush,
            _ => null
        };

        private static string BrushText(Brush? brush) => brush?.ToString() ?? "<none>";

        private static string FormatDimension(double value) =>
            double.IsNaN(value) ? "Auto" : value.ToString("0.##");

        private string? _lastHighlightDescription;
        private string? _lastHighlightTarget;
        private bool _controlSnapshotQueued;
        private bool _testBoundsRefreshQueued;

        private void RecordActiveHighlight(bool force = false)
        {
            if (!_diagnostics.IsCollecting)
                return;

            string target = "<none>";
            string colour = "<none>";
            string reason = "No active border/highlight rule applies.";
            State state = inputHandler.getState();

            if (layout == Layout.Classic)
            {
                if (state == State.Filter && bottomList.Items.Count > 0)
                {
                    target = "bottomListBorder";
                    colour = BrushText(librarian.CurrentProfile.BottomListConfig.Accent);
                    reason = "Classic Filter state with visible bottom-list items.";
                }
                else if (state == State.Choice && inputHandler.SearchResultsAvailable && rightList.Items.Count > 0)
                {
                    target = "rightListBorder";
                    colour = BrushText(librarian.CurrentProfile.RightListConfig.Accent);
                    reason = "Classic Choice state with available search results.";
                }
                else if (state == State.Query)
                {
                    target = "bufferBoxBorder";
                    colour = BrushText(librarian.CurrentProfile.BufferBoxConfig.Accent);
                    reason = "Classic Query state highlights the command buffer.";
                }
            }
            else
            {
                if (state == State.B || state == State.C || state == State.V)
                {
                    target = state switch { State.B => "bBorder", State.C => "cBorder", _ => "vBorder" };
                    colour = BrushText(librarian.CurrentProfile.GuidedHudConfig.Accent);
                    reason = $"Guided navigation state {state} activates its mode indicator.";
                }
                else if (state == State.S)
                {
                    target = "semicolonCommandBorder";
                    colour = BrushText(librarian.CurrentProfile.GuidedHudConfig.Accent);
                    reason = "Guided Semicolon command buffer is active.";
                }
                else if (state == State.Filter)
                {
                    if (bottomList.Items.Count > 0)
                    {
                        target = "bottomListBorder";
                        colour = BrushText(librarian.CurrentProfile.BottomListConfig.Accent);
                        reason = "Guided Filter state highlights the filter list.";
                    }
                    else
                    {
                        target = "searchBorder";
                        colour = BrushText(librarian.CurrentProfile.GuidedSearchBoxConfig.Accent);
                        reason = "Guided Filter state highlights the Search panel when no filter rows exist.";
                    }
                }
                else if (state == State.Choice && searchUiRequestedVisible &&
                         inputHandler.SearchResultsAvailable && rightList.Items.Count > 0)
                {
                    target = "rightListBorder";
                    colour = BrushText(librarian.CurrentProfile.RightListConfig.Accent);
                    reason = "Guided Choice state with available search results.";
                }
                else if (state is State.Query or State.Choice)
                {
                    target = "searchBorder";
                    colour = BrushText(librarian.CurrentProfile.GuidedSearchBoxConfig.Accent);
                    reason = state == State.Query
                        ? "Guided Query state highlights the query box."
                        : "Guided Choice state falls back to the query box when no choices exist.";
                }
            }

            if (target != "<none>")
                colour = BrushText(GetActualHighlightBrush(target));

            string visibility = target == "<none>"
                ? "n/a"
                : $"{IsHighlightVisible(target)} (IsVisible)";
            string description = $"Target={target}; Colour={colour}; Visible={visibility}; Reason={reason}; Layout={layout}; State={state}";
            if (force || !string.Equals(_lastHighlightDescription, description, StringComparison.Ordinal))
            {
                _diagnostics.Record(nameof(MainWindow), "HIGHLIGHT", "Active UI highlight evaluated.", description);
                _lastHighlightDescription = description;
                _lastHighlightTarget = target;
            }
        }

        // =========================================================
        // LAYOUT VISIBILITY
        // =========================================================

        private void SwitchLayouts()
        {
            Layout previousLayout = layout;
            if (layout == Layout.Classic)
            {
                layout = Layout.Guided;
                ShowGuidedLayout(Visibility.Visible);
                UpdateGuidedVersePosition();
            }
            else
            {
                layout = Layout.Classic;
                ShowClassicLayout(Visibility.Visible);
            }

            _diagnostics.Record(nameof(MainWindow), "LAYOUT", $"Layout changed: {previousLayout} -> {layout}");
            RecordActiveHighlight();
        }

        private void ShowGuidedLayout(Visibility visibility)
        {
            modeBox.Visibility = Visibility.Collapsed;
            bufferBox.Visibility = Visibility.Collapsed;

            hintBoxTwo.Visibility = Visibility.Collapsed;

            bookModeIndicator.Visibility = visibility;
            chapterModeIndicator.Visibility = visibility;
            verseModeIndicator.Visibility = visibility;

            guidedBookBox.Visibility = visibility;
            guidedChapterBox.Visibility = visibility;
            guidedVerseBox.Visibility = visibility;
            semiColonBox.Visibility = visibility;
            SetGuidedSearchBoxVisibility();

            hintBoxOne.Visibility = visibility;
        }

        private void ShowClassicLayout(Visibility visibility)
        {
            modeBox.Visibility = visibility;
            bufferBox.Visibility = visibility;
            hintBoxOne.Visibility = visibility;
            hintBoxTwo.Visibility = visibility;

            bookModeIndicator.Visibility = Visibility.Collapsed;
            chapterModeIndicator.Visibility = Visibility.Collapsed;
            verseModeIndicator.Visibility = Visibility.Collapsed;

            guidedBookBox.Visibility = Visibility.Collapsed;
            guidedChapterBox.Visibility = Visibility.Collapsed;
            guidedVerseBox.Visibility = Visibility.Collapsed;
            semiColonBox.Visibility = Visibility.Collapsed;

            // Invalidate an in-flight guided Search entrance before starting
            // its hide transition. Otherwise its completion callback could
            // restore opacity and interrupt the fade-out.
            ResetGuidedSearchAnimation();
            SetAnimatedVisibility(searchBorder, Visibility.Collapsed);
            SetAnimatedVisibility(semicolonCommandBorder, Visibility.Collapsed);
        }

        private void SetGlobalUiVisibility(bool visible)
        {
            // BibleNavigator raises this event after toggling its own flag,
            // so the event argument is already the new visibility.
            SetGlobalUiVisibilityCore(visible);
        }

        private void SetGlobalUiVisibilityCore(bool visible)
        {
            bool previous = globalUiVisible;
            globalUiVisible = visible;
            _diagnostics.Record(nameof(MainWindow), "VISIBILITY",
                $"Global UI visibility: {previous} -> {visible}",
                $"SearchRequested={searchUiRequestedVisible}; MarksVisible={marksVisible}; EnterVisible={enterVisible}");

            Visibility ordinaryControlsVisibility = visible
                ? Visibility.Visible
                : Visibility.Hidden;

            aliasBox.Visibility = ordinaryControlsVisibility;

            if (layout == Layout.Classic)
                ShowClassicLayout(ordinaryControlsVisibility);
            else
                ShowGuidedLayout(ordinaryControlsVisibility);

            ApplySearchUiVisibility();
        }

        // =========================================================
        // SEARCH AND MARK LIST VISIBILITY
        // =========================================================

        private Visibility GetGuidedSearchBoxVisibility()
        {
            if (layout != Layout.Guided ||
                !globalUiVisible ||
                !searchUiRequestedVisible)
            {
                return Visibility.Collapsed;
            }

            // Search mode is an active editing workflow: keep its query field
            // visible alongside the filter list even if this profile normally
            // hides the Guided search panel.
            return Visibility.Visible;
        }

        private void SetGuidedSearchBoxVisibility()
        {
            Visibility visibility = GetGuidedSearchBoxVisibility();

            // Stop the custom entrance animation before SetAnimatedVisibility
            // starts a fade-out. Resetting it afterwards would cancel that fade.
            if (visibility != Visibility.Visible)
                ResetGuidedSearchAnimation();

            SetAnimatedVisibility(searchBorder, visibility);
        }

        private void SetSearchUiRequestedVisibility(bool visible)
        {
            bool previous = searchUiRequestedVisible;
            searchUiRequestedVisible = visible;
            _diagnostics.Record(nameof(MainWindow), "VISIBILITY",
                $"Search UI requested visibility: {previous} -> {visible}",
                $"GlobalUiVisible={globalUiVisible}; MarksVisible={marksVisible}; EnterVisible={enterVisible}");

            if (visible)
            {
                _lastInstantSearchDraft = null;
                _searchCoordinator.Invalidate();

                // A previous chapter/verse suggestion list (or an old search)
                // must never masquerade as this session's search results.
                inputHandler.SetSearchResultsAvailable(false);
                rightList.SelectedItem = null;
                rightList.ItemsSource = null;
                rightList.ItemTemplate =
                    (DataTemplate)FindResource("SearchVerseTemplate");
                rightListBorder.SetCurrentValue(
                    Border.BorderBrushProperty,
                    librarian.CurrentProfile.RightListConfig.BorderBrush);
                bottomListBorder.SetCurrentValue(
                    Border.BorderBrushProperty,
                    librarian.CurrentProfile.BottomListConfig.BorderBrush);
                frequencyBox.Text = string.Empty;
            }
            else
            {
                // A search session has ended. Reject queued/in-flight results
                // even when the parser exits through a non-keyboard path.
                _searchCoordinator.Invalidate();

                // Restore whichever right-hand list belonged to the mode
                // that was active before search was opened.
                if (marksVisible)
                    ApplyMarksVisibility();
                else
                    UpdateAliasSuggestions();
            }

            ApplySearchUiVisibility();
        }

        private void ShowMarks(bool visible)
        {
            bool previous = marksVisible;
            marksVisible = visible;
            _diagnostics.Record(nameof(MainWindow), "VISIBILITY", $"Marks visibility: {previous} -> {visible}");
            ApplyMarksVisibility();
        }

        private void SetPressEnterVisibility(bool visible)
        {
            // This is the single source of truth for the Enter prompt.
            // Always update the backing state before refreshing the UI.
            bool previous = enterVisible;
            enterVisible = visible;
            _diagnostics.Record(nameof(MainWindow), "VISIBILITY", $"Enter prompt visibility: {previous} -> {visible}");
            ApplySearchUiVisibility();
        }

        private void ApplySearchUiVisibility()
        {
            Visibility visibility = globalUiVisible && searchUiRequestedVisible
                ? Visibility.Visible
                : Visibility.Collapsed;

            ApplyBottomListVisibility();
            SetGuidedSearchBoxVisibility();

            SetAnimatedVisibility(frequencyBox, visibility);

            SetAnimatedVisibility(
                refreshSearchBox,
                globalUiVisible && searchUiRequestedVisible && enterVisible
                    ? Visibility.Visible
                    : Visibility.Collapsed);

            if (searchUiRequestedVisible)
            {
                hintBoxTwo.Text = string.Empty;
                hintBoxOne.Text = "Press '/' again to exit Search Mode";
            }
            else
            {
                hintBoxOne.Text = "[space];f for help";
                hintBoxTwo.Text = "[space];e to toggle UI";
            }

            ApplyRightListVisibility();
        }

        private void ApplyBottomListVisibility()
        {
            List<string>? activeFilters = searchUiRequestedVisible
                ? navigator.GetActiveSearchFilters()
                : null;

            bool showSearchFilters =
                globalUiVisible &&
                searchUiRequestedVisible &&
                (activeFilters?.Count ?? 0) > 0;

            bool showMovementEnders =
                globalUiVisible &&
                optionsVisible &&
                !searchUiRequestedVisible &&
                IsChapterOrVerseMode();

            if (showMovementEnders)
            {
                SetItemTemplateIfChanged(
                    bottomList,
                    (DataTemplate)FindResource("MovementEnderTemplate"));
                SetItemsSourceIfChanged(bottomList, movementEnderOptions);
            }
            else if (showSearchFilters)
            {
                SetItemTemplateIfChanged(
                    bottomList,
                    (DataTemplate)FindResource("BottomListTextTemplate"));
                SetItemsSourceIfChanged(bottomList, activeFilters);
            }
            else
            {
                // Do not leave movement-enders or filters in an inactive view.
                bottomList.SelectedItem = null;
                SetItemsSourceIfChanged(bottomList, null);
            }

            Visibility visibility =
                showSearchFilters || showMovementEnders
                    ? Visibility.Visible
                    : Visibility.Collapsed;

            // Animate the container too: otherwise its BorderBrush can remain
            // visible as a small empty outline after the ListView collapses.
            SetAnimatedVisibility(bottomListBorder, visibility);
            SetAnimatedVisibility(bottomList, visibility);
        }

        private void ApplyMarksVisibility()
        {
            if (marksVisible)
            {
                SetItemTemplateIfChanged(
                    rightList,
                    (DataTemplate)FindResource("MarkedVerseTemplate"));

                SetItemsSourceIfChanged(rightList, navigator.BookMarks()
                    .OrderBy(pair => pair.Key)
                    .Select(pair => new MarkedVerseItem
                    {
                        KeyCode = pair.Key,
                        BookId = pair.Value.BookId,
                        Chapter = pair.Value.Chapter,
                        VerseNumber = pair.Value.VerseNumber
                    })
                    .ToList());
            }

            // Clearing is handled by ApplyRightListVisibility after the fade-out.
            ApplyRightListVisibility();
        }

        private void ClearRightListIfUnused()
        {
            // Search results and marked verses must never be cleared here.
            if (marksVisible || searchUiRequestedVisible)
                return;

            // Navigation suggestions are only in use while their option is enabled.
            if (optionsVisible &&
                (IsChapterOrVerseMode() ||
                 inputHandler.BookAliasSuggestionPrefix() != null ||
                 inputHandler.AliasSuggestionPrefix() != null))
            {
                return;
            }

            rightList.SelectedItem = null;
            rightList.ItemsSource = null;
        }

        private void UpdateAliasSuggestions()
        {
            // Don't interfere with other uses of the right-hand list.
            // Also avoid generating suggestions when the entire UI is hidden.
            if (!globalUiVisible || !optionsVisible || marksVisible || searchUiRequestedVisible)
                return;


            // =========================================================
            // BOOK MODE SUGGESTIONS
            // =========================================================

            string? bookPrefix = inputHandler.BookAliasSuggestionPrefix();

            if (bookPrefix != null)
            {
                SetItemTemplateIfChanged(
                    rightList,
                    (DataTemplate)FindResource("BookAliasSuggestionTemplate"));
                SetItemsSourceIfChanged(
                    rightList,
                    GetCachedBookSuggestions(bookPrefix));

                return;
            }

            // =========================================================
            // CHAPTER / VERSE MOVEMENT OPTIONS
            // =========================================================

            if (IsChapterOrVerseMode())
            {
                SetItemTemplateIfChanged(
                    rightList,
                    (DataTemplate)FindResource("MovementQuantifierTemplate"));
                SetItemsSourceIfChanged(
                    rightList,
                    GetCachedMovementSuggestions());

                return;
            }


            // =========================================================
            // SEMICOLON MODE SUGGESTIONS
            // =========================================================

            string? prefix = inputHandler.AliasSuggestionPrefix();

            if (prefix == null)
                return;

            SetItemTemplateIfChanged(
                rightList,
                (DataTemplate)FindResource("AliasSuggestionTemplate"));
            SetItemsSourceIfChanged(
                rightList,
                GetCachedAliasSuggestions(prefix));
        }

        private List<BookAliasSuggestionItem> GetCachedBookSuggestions(string prefix)
        {
            int translationId = _database.TranslationNumber();
            var key = (prefix, translationId);
            if (_bookSuggestionCache.TryGetValue(key, out List<BookAliasSuggestionItem>? cached))
                return cached;

            List<BookAliasSuggestionItem> items = inputHandler.GetBookAliasSuggestions(prefix)
                .Select(pair => new BookAliasSuggestionItem
                {
                    Alias = pair.Key,
                    BookId = pair.Value,
                    BookTitle = Verse.GetBookTitle(pair.Value, translationId)
                })
                .ToList();

            _bookSuggestionCache[key] = items;
            return items;
        }

        private List<MovementQuantifierOptionItem> GetCachedMovementSuggestions()
        {
            List<KeyValuePair<char, int>> options = inputHandler.GetMovementQuantifierOptions();
            if (_movementSuggestionCache.TryGetValue(options, out List<MovementQuantifierOptionItem>? cached))
                return cached;

            List<MovementQuantifierOptionItem> items = options
                .Select(pair => new MovementQuantifierOptionItem
                {
                    Character = pair.Key,
                    Shortcut = pair.Key.ToString(),
                    QuantityText = pair.Value >= 10
                        ? $" - {pair.Value} (fast)"
                        : $" - {pair.Value}"
                })
                .ToList();

            _movementSuggestionCache[options] = items;
            return items;
        }

        private List<AliasSuggestion> GetCachedAliasSuggestions(string prefix)
        {
            int translationId = _database.TranslationNumber();
            var key = (prefix, translationId);
            if (_aliasSuggestionCache.TryGetValue(key, out List<AliasSuggestion>? cached))
                return cached;

            List<AliasSuggestion> items = navigator.GetAliasSuggestions(prefix);
            _aliasSuggestionCache[key] = items;
            return items;
        }

        private static void SetItemsSourceIfChanged(ListView list, System.Collections.IEnumerable? source)
        {
            if (!ReferenceEquals(list.ItemsSource, source))
                list.ItemsSource = source;
        }

        private static void SetItemTemplateIfChanged(ListView list, DataTemplate template)
        {
            if (!ReferenceEquals(list.ItemTemplate, template))
                list.ItemTemplate = template;
        }

        private void ApplyRightListVisibility()
        {
            State currentState = inputHandler.getState();
            bool showSearchResults =
                searchUiRequestedVisible &&
                inputHandler.SearchResultsAvailable &&
                rightList.Items.Count > 0 &&
                (layout == Layout.Guided || currentState == State.Choice);

            bool showNavigationOptions =
                optionsVisible &&
                (
                    IsChapterOrVerseMode() ||
                    inputHandler.BookAliasSuggestionPrefix() != null ||
                    inputHandler.AliasSuggestionPrefix() != null
                );

            bool shouldBeVisible =
                globalUiVisible &&
                (
                    showSearchResults ||
                    (!searchUiRequestedVisible && marksVisible) ||
                    showNavigationOptions
                );

            if (shouldBeVisible)
            {
                SetAnimatedVisibility(
                    rightListBorder,
                    Visibility.Visible);

                return;
            }

            bool alreadyHidden =
                rightListBorder.Visibility != Visibility.Visible;

            SetAnimatedVisibility(
                rightListBorder,
                Visibility.Collapsed,
                ClearRightListIfUnused);

            // If the list was already hidden, there won't be another
            // animation completion to invoke the clearing callback.
            if (alreadyHidden)
                ClearRightListIfUnused();
        }

        private bool IsChapterOrVerseMode()
        {
            State currentState = inputHandler.getState();

            return currentState == State.C ||
                   currentState == State.V;
        }

        // =========================================================
        // COMMAND-STATE PRESENTATION
        // =========================================================

        private void InterfaceUpdate(bool commandWasProcessedByNavigator)
        {
            if (layout == Layout.Classic)
                UpdateClassicInterface(commandWasProcessedByNavigator);
            else
                UpdateGuidedInterface(commandWasProcessedByNavigator);

            UpdateAliasSuggestions();

            ApplyRightListVisibility();

            ApplyBottomListVisibility();
            RecordActiveHighlight();
            RecordControlSnapshots();

            QueueTestBoundsRefresh();
        }

        private void UpdateClassicInterface(bool commandWasProcessedByNavigator)
        {
            modeBox.Text = inputHandler.GetStateText();
            bufferBox.Text = inputHandler.CommandInfo();

            State currentState = inputHandler.getState();
            UpdateClassicBorders(currentState);

            bufferBox.Background = GetCommandBrush(
                commandWasProcessedByNavigator,
                classic: true);
        }

        private void UpdateClassicBorders(State currentState)
        {
            rightListBorder.SetCurrentValue(
                Border.BorderBrushProperty,
                librarian.CurrentProfile.RightListConfig.BorderBrush);
            bottomListBorder.SetCurrentValue(
                Border.BorderBrushProperty,
                librarian.CurrentProfile.BottomListConfig.BorderBrush);
            bufferBoxBorder.SetCurrentValue(
                Border.BorderBrushProperty,
                librarian.CurrentProfile.BufferBoxConfig.BorderBrush);

            switch (currentState)
            {
                case State.Filter:
                    if (bottomList.Items.Count > 0)
                    {
                        bottomListBorder.SetCurrentValue(
                            Border.BorderBrushProperty,
                            librarian.CurrentProfile.BottomListConfig.Accent);
                    }
                    break;

                case State.Choice:
                    if (inputHandler.SearchResultsAvailable &&
                        rightList.Items.Count > 0)
                    {
                        rightListBorder.SetCurrentValue(
                            Border.BorderBrushProperty,
                            librarian.CurrentProfile.RightListConfig.Accent);
                    }
                    break;

                case State.Query:
                    bufferBoxBorder.SetCurrentValue(
                        Border.BorderBrushProperty,
                        librarian.CurrentProfile.BufferBoxConfig.Accent);
                    break;
            }
        }

        private void UpdateGuidedInterface(bool commandWasProcessedByNavigator)
        {
            UpdateGuidedVersePosition();

            State currentState = inputHandler.getState();
            string commandInfo = inputHandler.CommandInfo();

            switch (currentState)
            {
                case State.B:
                    bsBox.Text = commandInfo;
                    csBox.Text = string.Empty;
                    vsBox.Text = string.Empty;
                    guidedLabel.Text = string.Empty;

                    SetGuidedModeAppearance(
                        State.B,
                        GetCommandBrush(commandWasProcessedByNavigator, classic: false));
                    ResetGuidedSearchAnimation();
                    SetAnimatedVisibility(semicolonCommandBorder, Visibility.Collapsed);
                    SetAnimatedVisibility(searchBorder, Visibility.Collapsed);
                    break;

                case State.C:
                    bsBox.Text = string.Empty;
                    csBox.Text = commandInfo;
                    vsBox.Text = string.Empty;
                    guidedLabel.Text = string.Empty;

                    SetGuidedModeAppearance(
                        State.C,
                        GetCommandBrush(commandWasProcessedByNavigator, classic: false));
                    ResetGuidedSearchAnimation();
                    SetAnimatedVisibility(semicolonCommandBorder, Visibility.Collapsed);
                    SetAnimatedVisibility(searchBorder, Visibility.Collapsed);
                    break;

                case State.V:
                    bsBox.Text = string.Empty;
                    csBox.Text = string.Empty;
                    vsBox.Text = commandInfo;
                    guidedLabel.Text = string.Empty;

                    SetGuidedModeAppearance(
                        State.V,
                        GetCommandBrush(commandWasProcessedByNavigator, classic: false));
                    ResetGuidedSearchAnimation();
                    SetAnimatedVisibility(semicolonCommandBorder, Visibility.Collapsed);
                    SetAnimatedVisibility(searchBorder, Visibility.Collapsed);
                    break;

                case State.S:
                    bsBox.Text = string.Empty;
                    csBox.Text = string.Empty;
                    vsBox.Text = string.Empty;
                    guidedLabel.Text = commandInfo;

                    SetGuidedModeAppearance(
                        State.S,
                        GetCommandBrush(commandWasProcessedByNavigator, classic: false));
                    ResetGuidedSearchAnimation();
                    SetAnimatedVisibility(searchBorder, Visibility.Collapsed);
                    SetAnimatedVisibility(
                        semicolonCommandBorder,
                        globalUiVisible ? Visibility.Visible : Visibility.Collapsed);
                    break;

                case State.Choice:
                case State.Query:
                case State.Filter:
                    UpdateGuidedSearchInterface(
                        currentState,
                        commandInfo);
                    break;
            }
        }

        private void SetGuidedModeAppearance(State activeState, Brush activeCommandBrush)
        {
            rightListBorder.SetCurrentValue(
                Border.BorderBrushProperty,
                librarian.CurrentProfile.RightListConfig.BorderBrush);
            bottomListBorder.SetCurrentValue(
                Border.BorderBrushProperty,
                librarian.CurrentProfile.BottomListConfig.BorderBrush);
            searchBorder.SetCurrentValue(
                Border.BorderBrushProperty,
                librarian.CurrentProfile.GuidedSearchBoxConfig.BorderBrush);
            semicolonCommandBorder.SetCurrentValue(
                Border.BorderBrushProperty,
                activeState == State.S
                    ? librarian.CurrentProfile.GuidedHudConfig.Accent
                    : librarian.CurrentProfile.GuidedHudConfig.BorderBrush);
            semicolonCommandBorder.SetCurrentValue(
                Border.BackgroundProperty,
                activeState == State.S ? activeCommandBrush : normalBackgroundColor);

            bookModeIndicator.SetCurrentValue(
                Border.BackgroundProperty,
                activeState == State.B ? activeCommandBrush : normalBackgroundColor);
            chapterModeIndicator.SetCurrentValue(
                Border.BackgroundProperty,
                activeState == State.C ? activeCommandBrush : normalBackgroundColor);
            verseModeIndicator.SetCurrentValue(
                Border.BackgroundProperty,
                activeState == State.V ? activeCommandBrush : normalBackgroundColor);

            bBorder.SetCurrentValue(
                Border.BorderBrushProperty,
                activeState == State.B ? activeBorderBrush : normalBorderBrush);
            cBorder.SetCurrentValue(
                Border.BorderBrushProperty,
                activeState == State.C ? activeBorderBrush : normalBorderBrush);
            vBorder.SetCurrentValue(
                Border.BorderBrushProperty,
                activeState == State.V ? activeBorderBrush : normalBorderBrush);
        }

        private void UpdateGuidedSearchInterface(State currentState, string commandInfo)
        {
            Visibility visibility = GetGuidedSearchBoxVisibility();

            bool wasVisible = searchBorder.Visibility == Visibility.Visible;
            if (visibility != Visibility.Visible)
                ResetGuidedSearchAnimation();

            SetAnimatedVisibility(searchBorder, visibility);
            SetAnimatedVisibility(semicolonCommandBorder, Visibility.Collapsed);

            if (visibility == Visibility.Visible && !wasVisible)
            {
                // The dedicated Search panel sits above the bottom list and
                // enters with its own restrained slide/fade animation.
                AnimateGuidedSearchEntrance(fromScreen: true);
            }

            string searchDisplay = commandInfo;
            if (string.IsNullOrWhiteSpace(searchDisplay))
            {
                searchDisplay = inputHandler.SearchResultsAvailable
                    ? $"{inputHandler.GetStateText()}  ·  {rightList.Items.Count:N0} results ready"
                    : inputHandler.GetStateText();
            }
            guidedSearchText.Text = searchDisplay;

            bsBox.Text = string.Empty;
            csBox.Text = string.Empty;
            vsBox.Text = string.Empty;

            bookModeIndicator.SetCurrentValue(
                Border.BackgroundProperty, normalBackgroundColor);
            chapterModeIndicator.SetCurrentValue(
                Border.BackgroundProperty, normalBackgroundColor);
            verseModeIndicator.SetCurrentValue(
                Border.BackgroundProperty, normalBackgroundColor);

            bBorder.SetCurrentValue(
                Border.BorderBrushProperty, normalBorderBrush);
            cBorder.SetCurrentValue(
                Border.BorderBrushProperty, normalBorderBrush);
            vBorder.SetCurrentValue(
                Border.BorderBrushProperty, normalBorderBrush);

            rightListBorder.SetCurrentValue(
                Border.BorderBrushProperty,
                librarian.CurrentProfile.RightListConfig.BorderBrush);
            bottomListBorder.SetCurrentValue(
                Border.BorderBrushProperty,
                librarian.CurrentProfile.BottomListConfig.BorderBrush);
            searchBorder.SetCurrentValue(
                Border.BorderBrushProperty,
                librarian.CurrentProfile.GuidedSearchBoxConfig.BorderBrush);

            bool hasVisibleSearchResults =
                searchUiRequestedVisible &&
                inputHandler.SearchResultsAvailable &&
                rightList.Items.Count > 0;

            switch (currentState)
            {
                case State.Filter:
                    if (bottomList.Items.Count > 0)
                    {
                        bottomListBorder.SetCurrentValue(
                            Border.BorderBrushProperty,
                            librarian.CurrentProfile.BottomListConfig.Accent);
                    }
                    else
                    {
                        searchBorder.SetCurrentValue(
                            Border.BorderBrushProperty,
                            librarian.CurrentProfile.GuidedSearchBoxConfig.Accent);
                    }
                    break;

                case State.Choice:
                    if (hasVisibleSearchResults)
                    {
                        rightListBorder.SetCurrentValue(
                            Border.BorderBrushProperty,
                            librarian.CurrentProfile.RightListConfig.Accent);
                    }
                    else
                    {
                        searchBorder.SetCurrentValue(
                            Border.BorderBrushProperty,
                            librarian.CurrentProfile.GuidedSearchBoxConfig.Accent);
                    }
                    break;

                case State.Query:
                    // Query mode always identifies the query editor, even when
                    // instant-search results are already being displayed.
                    searchBorder.SetCurrentValue(
                        Border.BorderBrushProperty,
                        librarian.CurrentProfile.GuidedSearchBoxConfig.Accent);
                    break;

                default:
                    searchBorder.SetCurrentValue(
                        Border.BorderBrushProperty,
                        librarian.CurrentProfile.GuidedSearchBoxConfig.Accent);
                    break;
            }
        }

        private Brush GetCommandBrush(bool commandWasProcessedByNavigator, bool classic)
        {
            Color color = commandWasProcessedByNavigator
                ? navigator.CommandColor()
                : inputHandler.CommandColor(classic);

            return GetCachedBrush(color);
        }

        private Brush GetCachedBrush(Color color)
        {
            if (commandBrushes.TryGetValue(color, out Brush? brush))
                return brush;

            Brush newBrush = CreateFrozenBrush(color);
            commandBrushes[color] = newBrush;
            return newBrush;
        }

        // =========================================================
        // VERSE DISPLAY
        // =========================================================

        private void UpdateVerseDisplay(bool force = false)
        {
            Verse currentVerse = navigator.CurrentVerse;
            int translationNumber = _database.TranslationNumber();

            bool verseIsUnchanged =
                currentVerse.BookId == lastDisplayedBook &&
                currentVerse.Chapter == lastDisplayedChapter &&
                currentVerse.VerseNumber == lastDisplayedVerse &&
                translationNumber == lastDisplayedTranslation;

            if (!force && verseIsUnchanged)
            {
                // A resize can require a new font size even when the verse
                // itself has not changed. This method skips measuring unless
                // the available text area has actually changed.
                AdjustVerseFontSize();
                UpdateGuidedVersePosition();
                return;
            }

            titleBox.Text = currentVerse.ToString();
            verseBox.Text = currentVerse.Text;
            translationBox.Text = _database.TranslationDisplayName();
            aliasBox.Text = navigator.AliasForCurrentVerse();

            AdjustVerseFontSize(force: true);

            lastDisplayedBook = currentVerse.BookId;
            lastDisplayedChapter = currentVerse.Chapter;
            lastDisplayedVerse = currentVerse.VerseNumber;
            lastDisplayedTranslation = translationNumber;

            UpdateGuidedVersePosition();
        }

        private void UpdateGuidedVersePosition()
        {
            if (layout != Layout.Guided)
                return;

            Verse currentVerse = navigator.CurrentVerse;
            int translationNumber = _database.TranslationNumber();

            if (currentVerse.BookId == lastGuidedBook &&
                currentVerse.Chapter == lastGuidedChapter &&
                currentVerse.VerseNumber == lastGuidedVerse &&
                translationNumber == lastGuidedTranslation)
            {
                return;
            }

            string[] bookCodes = GetGuidedBookCodes(translationNumber);
            string bookCode = bookCodes[currentVerse.BookId - 1];

            guidedBookBox.Text = bookCode;
            guidedChapterBox.Text = currentVerse.Chapter.ToString();
            guidedVerseBox.Text = currentVerse.VerseNumber.ToString();

            lastGuidedBook = currentVerse.BookId;
            lastGuidedChapter = currentVerse.Chapter;
            lastGuidedVerse = currentVerse.VerseNumber;
            lastGuidedTranslation = translationNumber;
        }

        private string[] GetGuidedBookCodes(int translationNumber)
        {
            if (guidedBookCodes.TryGetValue(translationNumber, out string[]? cachedCodes))
                return cachedCodes;

            string[] titles = Enumerable.Range(1, 66)
                .Select(id => Verse.GetBookTitle(id, translationNumber))
                .ToArray();

            string[] names = titles
                .Select(title => new string(
                    title.Where(char.IsLetterOrDigit).ToArray()))
                .ToArray();

            // If a complete book name begins with another complete book name,
            // use its initials to avoid ambiguous prefixes (for example AWIT).
            for (int i = 0; i < names.Length; i++)
            {
                bool startsWithAnotherTitle = false;

                for (int j = 0; j < names.Length; j++)
                {
                    if (i == j)
                        continue;

                    if (names[i].Length > names[j].Length &&
                        names[i].StartsWith(names[j], StringComparison.Ordinal))
                    {
                        startsWithAnotherTitle = true;
                        break;
                    }
                }

                if (startsWithAnotherTitle)
                {
                    names[i] = string.Concat(
                        titles[i]
                            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                            .Select(word => word[0]));
                }
            }

            int codeLength = 1;

            for (; codeLength <= 5; codeLength++)
            {
                string[] candidateCodes = names
                    .Select(name => name[..Math.Min(codeLength, name.Length)])
                    .ToArray();

                if (candidateCodes.Distinct(StringComparer.Ordinal).Count() == 66)
                    break;
            }

            if (codeLength > 5)
            {
                throw new InvalidOperationException(
                    "Could not uniquely identify every book.");
            }

            string[] result = names
                .Select(name => name[..Math.Min(codeLength, name.Length)])
                .ToArray();

            guidedBookCodes[translationNumber] = result;
            return result;
        }

        private void verseContainer_SizeChanged(
            object sender,
            SizeChangedEventArgs e)
        {
            if (e.WidthChanged || e.HeightChanged)
            {
                lastMeasuredVerseWidth = -1;
                lastMeasuredVerseHeight = -1;
                AdjustVerseFontSize(force: true);
            }
        }

        private void AdjustVerseFontSize(bool force = false)
        {
            if (verseBox == null || verseContainer == null)
                return;

            if (string.IsNullOrWhiteSpace(verseBox.Text))
                return;

            double availableWidth = verseContainer.ActualWidth;
            double availableHeight = verseContainer.ActualHeight;

            if (availableWidth <= 0 || availableHeight <= 0)
                return;

            if (!force &&
                availableWidth == lastMeasuredVerseWidth &&
                availableHeight == lastMeasuredVerseHeight)
            {
                return;
            }

            double low = MinVerseFontSize;
            double high = MaxVerseFontSize;

            while (high - low > 1)
            {
                double middle = (low + high) / 2;
                verseBox.FontSize = middle;

                verseBox.Measure(new Size(
                    availableWidth,
                    double.PositiveInfinity));

                if (verseBox.DesiredSize.Height <= availableHeight)
                    low = middle;
                else
                    high = middle;
            }

            verseBox.FontSize = Math.Clamp(
                low + verseFontSizeAdjustment,
                MinVerseFontSize,
                MaxManualVerseFontSize);
            lastMeasuredVerseWidth = availableWidth;
            lastMeasuredVerseHeight = availableHeight;
        }

        // =========================================================
        // SEARCH RESULTS AND FILTERS
        // =========================================================

        private void DisplaySearch(State state)
        {
            List<Verse> searchResults = navigator.LocatedVerses();

            rightList.SelectedItem = null;
            SetItemTemplateIfChanged(
                rightList,
                (DataTemplate)FindResource("SearchVerseTemplate"));
            SetItemsSourceIfChanged(rightList, searchResults);
            inputHandler.SetSearchResultsAvailable(searchResults.Count > 0);

            int frequency = searchResults.Count;
            string query = navigator.ActualSearchQuery();

            if (frequency == 1)
            {
                frequencyBox.Text = $"\"{query}\" : 1 result found";
            }
            else if (frequency > 1)
            {
                frequencyBox.Text = $"\"{query}\" : {frequency} results found";
            }
            else
            {
                frequencyBox.Text = $"\"{query}\" : No results found";
            }
        }

        private void DisplayFilters()
        {
            SetItemTemplateIfChanged(
                bottomList,
                (DataTemplate)FindResource("BottomListTextTemplate"));
            SetItemsSourceIfChanged(
                bottomList,
                navigator.GetActiveSearchFilters());
        }

        private void ScrollRightList()
        {
            int selectedSearchIndex = navigator.SelectedSearchIndex();

            if (selectedSearchIndex >= 0 &&
                selectedSearchIndex < rightList.Items.Count)
            {
                rightList.ScrollIntoView(rightList.Items[selectedSearchIndex]);
            }
        }

        private void rightList_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            DependencyObject? clickedElement = e.OriginalSource as DependencyObject;

            ListViewItem? clickedItem = FindParent<ListViewItem>(clickedElement);

            if (clickedItem == null)
                return;

            object item = rightList.ItemContainerGenerator
                .ItemFromContainer(clickedItem);

            // SEARCH RESULT CLICK
            if (item is Verse clickedVerse)
            {
                navigator.SetCurrentVerse(clickedVerse);
                ApplyNavigationAnimations(State.V);
                UpdateVerseDisplay();
            }

            // BOOK ALIAS SUGGESTION CLICK
            else if (item is BookAliasSuggestionItem clickedBookAlias)
            {
                // Clear the unfinished book alias from the input parser.
                inputHandler.BookAliasSuggestionSelected();

                // Execute the same navigation command as a completed book alias.
                navigator.ProcessCommand(new Command
                {
                    Mode = State.B,
                    Quantity = clickedBookAlias.BookId,
                    Direction = Direct.Absolute
                });
                ApplyNavigationAnimations(State.B);

                // Update the displayed verse.
                UpdateVerseDisplay();

                // Refresh the interface and remove the suggestions.
                InterfaceUpdate(commandWasProcessedByNavigator: false);
            }

            // CHAPTER / VERSE QUANTIFIER CLICK
            else if (item is MovementQuantifierOptionItem clickedQuantifier)
            {
                ProcessInputCharacter(clickedQuantifier.Character);

                e.Handled = true;
            }

            // ALIAS SUGGESTION CLICK
            else if (item is AliasSuggestion clickedAlias)
            {
                // Navigate using the selected alias.
                bool successful = navigator.SetCurrentVerseByAlias(clickedAlias.Alias);

                if (!successful)
                    return;
                ApplyNavigationAnimations(State.B);

                // Clear the unfinished alias command.
                inputHandler.AliasSuggestionSelected();

                // Refresh the displayed verse.
                UpdateVerseDisplay();

                // Refresh the interface and remove the alias suggestions.
                InterfaceUpdate(commandWasProcessedByNavigator: false);
            }
        }

        private void titleBox_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            ToggleOptions();

            // A mouse click bypasses the normal keyboard update cycle.
            // Keep search and marked-verse views completely untouched.
            if (!searchUiRequestedVisible && !marksVisible)
            {
                // Only generate suggestions when turning the hints back on.
                if (optionsVisible)
                    UpdateAliasSuggestions();

                ApplyRightListVisibility();
                ApplyBottomListVisibility();
            }

            e.Handled = true;
        }

        private void translationBox_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            navigator.ProcessCommand(new Command
            {
                Mode = State.S,
                Quantity = 300,
                Direction = Direct.Absolute
            });
            ApplyNavigationAnimations(State.S);
            e.Handled = true;
        }

        private void verseBox_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            ChangeVerseFontSize(-VerseFontSizeStep);
            e.Handled = true;
        }

        private void verseBox_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            ChangeVerseFontSize(VerseFontSizeStep);
            e.Handled = true;
        }

        private void bottomList_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            DependencyObject? clickedElement =
                e.OriginalSource as DependencyObject;

            ListViewItem? clickedItem =
                FindParent<ListViewItem>(clickedElement);

            if (clickedItem == null)
                return;

            object item = bottomList.ItemContainerGenerator
                .ItemFromContainer(clickedItem);


            // CHAPTER / VERSE COMMAND ENDER CLICK
            if (item is MovementEnderOptionItem clickedEnder)
            {
                ProcessInputCharacter(clickedEnder.Character);

                e.Handled = true;
                return;
            }

            // Clicking a search-filter chip toggles its value or removes the
            // selected content restriction. This uses the parser's own draft
            // representation so keyboard and mouse edits stay synchronized.
            if (item is string filterLabel && searchUiRequestedVisible &&
                inputHandler.RemoveSearchFilter(filterLabel))
            {
                Command? refreshCommand = inputHandler.GetCommand();
                if (refreshCommand != null)
                    navigator.ProcessCommand(refreshCommand);

                _lastInstantSearchDraft = null;
                RunInstantSearchIfNeeded();
                InterfaceUpdate(commandWasProcessedByNavigator: false);
                e.Handled = true;
            }
        }

        private static T? FindParent<T>(DependencyObject? child) where T : DependencyObject
        {
            while (child != null)
            {
                if (child is T parent)
                    return parent;

                child = VisualTreeHelper.GetParent(child);
            }

            return null;
        }

        // =========================================================
        // BACKGROUND, HELP, AND CLIPBOARD
        // =========================================================

        private IReadOnlyList<string> GetBackgroundCycle()
        {
            IEnumerable<string> imported = librarian.CurrentProfile.Designs
                .Where(design => design.Kind == DesignKind.Image &&
                                 design.IncludeInBackgroundCycle &&
                                 !string.IsNullOrWhiteSpace(design.ImagePath) &&
                                 File.Exists(design.ImagePath))
                .OrderBy(design => design.ZIndex)
                .Select(design => design.ImagePath);

            return BuiltInBackgrounds.Concat(imported)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private void ChangeBackgroundImage(Direct direction)
        {
            IReadOnlyList<string> backgrounds = GetBackgroundCycle();
            if (backgrounds.Count == 0)
                return;

            int index = -1;
            for (int i = 0; i < backgrounds.Count; i++)
            {
                if (string.Equals(backgrounds[i], backgroundImagePath,
                    StringComparison.OrdinalIgnoreCase))
                {
                    index = i;
                    break;
                }
            }

            int step = direction switch
            {
                Direct.Up => 1,
                Direct.Down => -1,
                _ => 0
            };

            if (index < 0)
                index = step > 0 ? -1 : step < 0 ? 0 : 0;

            index = (index + step + backgrounds.Count) % backgrounds.Count;
            SetBackgroundImage(backgrounds[index]);
        }

        private void SetBackgroundImage(string imagePath, bool updateProfile = true)
        {
            if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
                throw new FileNotFoundException("The selected background image could not be found.", imagePath);

            // Always create an absolute URI. This works for imported images
            // and for built-in relative paths under the application's working directory.
            global::System.Uri imageUri = new global::System.Uri(
                System.IO.Path.GetFullPath(imagePath));

            BitmapImage source = new();
            source.BeginInit();
            source.CacheOption = BitmapCacheOption.OnLoad;
            source.UriSource = imageUri;
            source.EndInit();
            source.Freeze();

            backgroundImagePath = imagePath;
            BackgroundBrush.ImageSource = source;
            plumber.LastImageFilePath = imagePath;
            if (updateProfile)
                librarian.CurrentProfile.BackgroundImagePath = imagePath;
        }

        private string? PasteImageFromClipboard(string designName)
        {
            if (Clipboard.ContainsImage())
            {
                BitmapSource? bitmap = Clipboard.GetImage();
                if (bitmap != null)
                    return DesignAssetStore.SaveBitmapSource(bitmap, designName);
            }

            if (Clipboard.ContainsFileDropList())
            {
                System.Collections.Specialized.StringCollection files = Clipboard.GetFileDropList();
                string? imageFile = files.Cast<string>().FirstOrDefault(DesignAssetStore.IsImageFile);
                if (!string.IsNullOrWhiteSpace(imageFile))
                    return DesignAssetStore.ImportFile(imageFile, designName);
            }

            if (Clipboard.ContainsText())
            {
                string candidate = Clipboard.GetText().Trim().Trim('"');
                if (File.Exists(candidate) && DesignAssetStore.IsImageFile(candidate))
                    return DesignAssetStore.ImportFile(candidate, designName);
            }

            return null;
        }

        private void ApplyNavigationAnimations(State mode)
        {
            IReadOnlyList<AnimationRule> rules = librarian.CurrentProfile.AnimationRules;
            if (rules.Count == 0)
                return;

            string trigger = mode.ToString();
            foreach (AnimationRule rule in rules)
            {
                if (!rule.Trigger.Equals("all", StringComparison.OrdinalIgnoreCase) &&
                    !rule.Trigger.Equals(trigger, StringComparison.OrdinalIgnoreCase))
                    continue;

                IEnumerable<UIElement> targets = rule.Target.Equals("all", StringComparison.OrdinalIgnoreCase)
                    ? GetAllAnimationTargets()
                    : new[] { FindAnimationTarget(rule.Target) }.Where(element => element != null).Cast<UIElement>();

                foreach (UIElement target in targets)
                    AnimateElement(target, rule.Effect, rule.DurationMs);
            }
        }

        private IEnumerable<UIElement> GetAllAnimationTargets()
        {
            UIElement[] builtIn =
            {
                titleBox, translationBox, verseContainer, frequencyBox, aliasBox,
                modeBox, rightListViewport, bottomListViewport, guidedHudRegion,
                searchBorder, bufferBox
            };

            return builtIn.Concat(customDesignRenderer.RenderedElements)
                .Distinct();
        }

        private UIElement? FindAnimationTarget(string target)
        {
            string key = target.Replace("_", string.Empty).Replace("-", string.Empty);
            UIElement? builtIn = key.ToLowerInvariant() switch
            {
                "titlebox" => titleBox,
                "translationbox" => translationBox,
                "versebox" => verseContainer,
                "frequencybox" => frequencyBox,
                "aliasbox" => aliasBox,
                "modebox" => modeBox,
                "rightlist" => rightListViewport,
                "bottomlist" => bottomListViewport,
                "guidedhud" => guidedHudRegion,
                "guidedsearchbox" => searchBorder,
                "bufferbox" => bufferBox,
                _ => null
            };

            return builtIn ?? customDesignRenderer.Find(target);
        }

        private static void AnimateElement(UIElement element, string effect, int durationMs)
        {
            Duration duration = new(TimeSpan.FromMilliseconds(durationMs));
            IEasingFunction easing = new CubicEase { EasingMode = EasingMode.EaseOut };
            double baseOpacity = element.Opacity;

            switch (effect.ToLowerInvariant())
            {
                case "fade":
                    element.BeginAnimation(UIElement.OpacityProperty, null);
                    element.BeginAnimation(UIElement.OpacityProperty,
                        new DoubleAnimation(baseOpacity * 0.15, baseOpacity, duration)
                        { EasingFunction = easing, FillBehavior = FillBehavior.Stop });
                    break;

                case "pulse":
                    element.BeginAnimation(UIElement.OpacityProperty, null);
                    element.BeginAnimation(UIElement.OpacityProperty,
                        new DoubleAnimation(baseOpacity, baseOpacity * 0.45,
                            new Duration(TimeSpan.FromMilliseconds(durationMs / 2.0)))
                        { AutoReverse = true, EasingFunction = easing, FillBehavior = FillBehavior.Stop });
                    break;

                case "zoom":
                    ScaleTransform scale = new(1, 1);
                    element.RenderTransformOrigin = new Point(0.5, 0.5);
                    element.RenderTransform = scale;
                    scale.BeginAnimation(ScaleTransform.ScaleXProperty,
                        new DoubleAnimation(0.82, 1, duration) { EasingFunction = easing, FillBehavior = FillBehavior.Stop });
                    scale.BeginAnimation(ScaleTransform.ScaleYProperty,
                        new DoubleAnimation(0.82, 1, duration) { EasingFunction = easing, FillBehavior = FillBehavior.Stop });
                    break;

                case "slide-left":
                case "slide-right":
                    TranslateTransform translate = new();
                    element.RenderTransform = translate;
                    double start = effect.Equals("slide-left", StringComparison.OrdinalIgnoreCase) ? 32 : -32;
                    translate.BeginAnimation(TranslateTransform.XProperty,
                        new DoubleAnimation(start, 0, duration)
                        { EasingFunction = easing, FillBehavior = FillBehavior.Stop });
                    break;

                case "bounce":
                    TranslateTransform bounce = new();
                    element.RenderTransform = bounce;
                    element.RenderTransformOrigin = new Point(0.5, 0.5);
                    bounce.BeginAnimation(TranslateTransform.YProperty,
                        new DoubleAnimation(0, 22,
                            new Duration(TimeSpan.FromMilliseconds(durationMs / 2.0)))
                        {
                            AutoReverse = true,
                            EasingFunction = new BounceEase
                            {
                                Bounces = 3,
                                Bounciness = 2,
                                EasingMode = EasingMode.EaseOut
                            },
                            FillBehavior = FillBehavior.Stop
                        });
                    break;

                case "rotate":
                    RotateTransform rotate = new();
                    element.RenderTransformOrigin = new Point(0.5, 0.5);
                    element.RenderTransform = rotate;
                    rotate.BeginAnimation(RotateTransform.AngleProperty,
                        new DoubleAnimation(0, 360, duration) { EasingFunction = easing, FillBehavior = FillBehavior.Stop });
                    break;
            }
        }

        private void OpenHelpWindow()
        {
            HelpLoadingSplash loadingSplash = new HelpLoadingSplash();
            bool splashClosed = false;

            // Close it exactly once. This method is called both when the
            // HelpWindow first renders and as a safety net in finally.
            void CloseLoadingSplash()
            {
                if (splashClosed)
                    return;

                splashClosed = true;
                loadingSplash.Close();
            }

            try
            {
                // The splash has its own STA thread, so its animation keeps
                // running while the main UI thread constructs the help UI.
                loadingSplash.Show();

                // Keep creating WPF controls on the main window's UI thread.
                HelpWindow helpWindow = new HelpWindow
                {
                    Owner = this
                };

                // InitializeComponent() only constructs the XAML tree. WPF
                // still has to measure, arrange and render the window after
                // ShowDialog(). ContentRendered marks that first real render.
                helpWindow.ContentRendered += (_, _) => CloseLoadingSplash();

                // WPF may activate the owner as part of closing a modal dialog,
                // before ShowDialog() returns. Suppress the resident admin
                // terminal's normal owner-activation refocus from this point.
                suppressAdminTerminalRefocusAfterHelp = true;
                helpWindow.ShowDialog();
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    this,
                    "The help manual could not be opened.\n\n" + ex.Message,
                    "Help window error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            finally
            {
                // Also close the splash if construction/rendering failed.
                CloseLoadingSplash();

                // ShowDialog normally reactivates its owner. Re-arm the
                // one-shot guard because the modal-close activation may already
                // have consumed the first guard before ShowDialog returned.
                // Then queue the final focus hand-off after the splash dispatcher
                // has shut down too.
                suppressAdminTerminalRefocusAfterHelp = true;
                Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                {
                    if (!IsVisible)
                    {
                        suppressAdminTerminalRefocusAfterHelp = false;
                        return;
                    }

                    if (WindowState == WindowState.Minimized)
                        WindowState = WindowState.Normal;

                    // Temporarily raising this owner above other windows makes
                    // the modal-dialog hand-off reliable when another app was
                    // activated while the Help window was open. Restore the
                    // user's original Topmost setting immediately afterwards.
                    bool wasTopmost = Topmost;
                    Topmost = true;
                    Activate();
                    Topmost = wasTopmost;
                    Focus();
                    MainCanvas.Focus();
                    Keyboard.Focus(MainCanvas);

                    // Normally Activated consumes the one-shot flag. Clear it
                    // as a fallback for the case where the owner was already
                    // active and WPF did not raise another Activated event.
                    Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle,
                        new Action(() => suppressAdminTerminalRefocusAfterHelp = false));
                }));
            }
        }

        private void CopyVerse()
        {
            Clipboard.SetText(verseBox.Text);
        }

        private void CopyTitle()
        {
            Clipboard.SetText(titleBox.Text);
        }

        private void CopyAll()
        {
            Clipboard.SetText(titleBox.Text + "\n" + verseBox.Text);
        }

        private sealed class HelpLoadingSplash
        {
            private readonly ManualResetEventSlim _ready = new(false);

            private Dispatcher? _dispatcher;
            private Window? _window;
            private Exception? _startupException;

            public void Show()
            {
                Thread splashThread = new Thread(() =>
                {
                    try
                    {
                        // Every WPF UI thread needs its own Dispatcher.
                        Dispatcher dispatcher = Dispatcher.CurrentDispatcher;

                        _dispatcher = dispatcher;

                        Window splash = CreateWindow();

                        _window = splash;

                        // Automatically shut down this thread when the
                        // loading window closes.
                        splash.Closed += (_, _) =>
                        {
                            if (!dispatcher.HasShutdownStarted &&
                                !dispatcher.HasShutdownFinished)
                            {
                                dispatcher.BeginInvokeShutdown(
                                    DispatcherPriority.Background);
                            }
                        };

                        splash.Show();

                        // Signal readiness after the dispatcher has had
                        // an opportunity to process the initial rendering.
                        dispatcher.BeginInvoke(
                            DispatcherPriority.ApplicationIdle,
                            new Action(_ready.Set));

                        // Keep the splash window's animation running.
                        Dispatcher.Run();
                    }
                    catch (Exception ex)
                    {
                        _startupException = ex;
                        _ready.Set();
                    }
                });

                // WPF requires an STA thread.
                splashThread.SetApartmentState(ApartmentState.STA);

                splashThread.IsBackground = true;

                splashThread.Start();

                // Wait only until the loading window is ready,
                // NOT until the HelpWindow has finished loading.
                _ready.Wait();

                if (_startupException != null)
                {
                    throw new InvalidOperationException(
                        "Could not start the help loading screen.",
                        _startupException);
                }
            }


            public void Close()
            {
                Dispatcher? dispatcher = _dispatcher;

                if (dispatcher == null ||
                    dispatcher.HasShutdownStarted ||
                    dispatcher.HasShutdownFinished)
                {
                    return;
                }

                // Close the window on its own UI thread.
                dispatcher.Invoke(() =>
                {
                    if (_window?.IsVisible == true)
                        _window.Close();
                });
            }

            private static Window CreateWindow()
            {
                // =====================================================
                // HEADING
                // =====================================================

                TextBlock heading = new TextBlock
                {
                    Text = "OPENING HELP MANUAL",

                    Foreground = Brushes.White,

                    FontFamily = new FontFamily("Consolas"),

                    FontSize = 21,

                    FontWeight = FontWeights.Bold,

                    HorizontalAlignment = HorizontalAlignment.Center
                };


                // =====================================================
                // MAIN MESSAGE
                // =====================================================

                TextBlock message = new TextBlock
                {
                    Text = "Preparing your navigation reference.",

                    Foreground = new SolidColorBrush(
                        Color.FromRgb(190, 200, 215)),

                    FontFamily = new FontFamily("Consolas"),

                    FontSize = 13,

                    Margin = new Thickness(0, 10, 0, 0),

                    HorizontalAlignment = HorizontalAlignment.Center
                };


                // =====================================================
                // ANIMATED PROGRESS BAR
                // =====================================================

                ProgressBar progress = new ProgressBar
                {
                    IsIndeterminate = true,

                    Height = 8,

                    Margin = new Thickness(0, 24, 0, 14),

                    Foreground = new SolidColorBrush(
                        Color.FromRgb(255, 213, 79)),

                    Background = new SolidColorBrush(
                        Color.FromRgb(55, 63, 75)),

                    BorderThickness = new Thickness(0)
                };


                // =====================================================
                // FOOTER
                // =====================================================

                TextBlock footer = new TextBlock
                {
                    Text = "...",

                    Foreground = new SolidColorBrush(
                        Color.FromRgb(125, 140, 160)),

                    FontFamily = new FontFamily("Consolas"),

                    FontSize = 11,

                    HorizontalAlignment = HorizontalAlignment.Center
                };


                // =====================================================
                // CONTENT LAYOUT
                // =====================================================

                StackPanel content = new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center,

                    HorizontalAlignment = HorizontalAlignment.Stretch
                };

                content.Children.Add(heading);
                content.Children.Add(message);
                content.Children.Add(progress);
                content.Children.Add(footer);


                Border panel = new Border
                {
                    Background = new SolidColorBrush(
                        Color.FromRgb(18, 24, 34)),

                    BorderBrush = new SolidColorBrush(
                        Color.FromRgb(75, 88, 108)),

                    BorderThickness = new Thickness(1),

                    CornerRadius = new CornerRadius(12),

                    Padding = new Thickness(32),

                    Child = content
                };


                // =====================================================
                // LOADING WINDOW
                // =====================================================

                return new Window
                {
                    Title = "Opening Help",

                    Width = 480,

                    Height = 210,

                    WindowStyle = WindowStyle.None,

                    ResizeMode = ResizeMode.NoResize,

                    WindowStartupLocation = WindowStartupLocation.CenterScreen,

                    ShowInTaskbar = false,

                    ShowActivated = true,

                    Topmost = true,

                    Background = new SolidColorBrush(
                        Color.FromRgb(18, 24, 34)),

                    Content = panel
                };
            }
        }


        // =========================================================
        // WPF RESOURCE HELPERS
        // =========================================================

        private void SetAnimatedVisibility(UIElement element, Visibility targetVisibility, Action? afterHidden = null)
        {
            // Avoid repeatedly restarting an animation when the requested
            // visibility has not changed.
            if (visibilityAnimationTargets.TryGetValue(
                    element,
                    out Visibility previousTarget) &&
                previousTarget == targetVisibility)
            {
                return;
            }

            visibilityAnimationTargets[element] = targetVisibility;

            // Give every new transition its own generation number.
            int version = visibilityAnimationVersions.TryGetValue(
                element,
                out int previousVersion)
                    ? previousVersion + 1
                    : 1;

            visibilityAnimationVersions[element] = version;

            bool wasVisible = element.Visibility == Visibility.Visible;
            double currentOpacity = element.Opacity;

            // Stop any animation currently running on this element.
            element.BeginAnimation(UIElement.OpacityProperty, null);


            // =========================================================
            // FADE IN
            // =========================================================

            if (targetVisibility == Visibility.Visible)
            {
                element.Visibility = Visibility.Visible;

                if (ReferenceEquals(element, searchBorder) &&
    searchBorder.RenderTransform is TranslateTransform otherSlide)
                {
                    otherSlide.BeginAnimation(
                        TranslateTransform.YProperty,
                        new DoubleAnimation
                        {
                            To = 0,
                            Duration = TimeSpan.FromMilliseconds(160),
                            EasingFunction = new QuadraticEase
                            {
                                EasingMode = EasingMode.EaseOut
                            }
                        });
                }
                double fromOpacity = wasVisible
                    ? currentOpacity
                    : 0.0;

                element.Opacity = fromOpacity;

                if (fromOpacity >= 0.999)
                {
                    element.Opacity = 1.0;
                    return;
                }

                DoubleAnimation fadeIn = new DoubleAnimation
                {
                    From = fromOpacity,
                    To = 1.0,
                    Duration = new Duration(
                        TimeSpan.FromMilliseconds(160)),

                    EasingFunction = new QuadraticEase
                    {
                        EasingMode = EasingMode.EaseOut
                    }
                };

                fadeIn.Completed += (sender, args) =>
                {
                    if (!visibilityAnimationVersions.TryGetValue(
                            element,
                            out int activeVersion) ||
                        activeVersion != version)
                    {
                        return;
                    }

                    element.BeginAnimation(UIElement.OpacityProperty, null);
                    element.Opacity = 1.0;
                };

                element.BeginAnimation(
                    UIElement.OpacityProperty,
                    fadeIn,
                    HandoffBehavior.SnapshotAndReplace);

                return;
            }


            // =========================================================
            // IMMEDIATE HIDE IF ALREADY INVISIBLE
            // =========================================================

            if (!wasVisible)
            {
                element.Opacity = 1.0;
                element.Visibility = targetVisibility;

                afterHidden?.Invoke();
                return;
            }


            // =========================================================
            // FADE OUT
            // =========================================================

            element.Opacity = currentOpacity;

            if (ReferenceEquals(element, searchBorder) &&
    searchBorder.RenderTransform is TranslateTransform slide)
            {
                slide.BeginAnimation(
                    TranslateTransform.YProperty,
                    new DoubleAnimation
                    {
                        To = 14,
                        Duration = TimeSpan.FromMilliseconds(130),
                        EasingFunction = new QuadraticEase
                        {
                            EasingMode = EasingMode.EaseIn
                        }
                    });
            }

            DoubleAnimation fadeOut = new DoubleAnimation
            {
                From = currentOpacity,
                To = 0.0,
                Duration = new Duration(
                    TimeSpan.FromMilliseconds(130)),

                EasingFunction = new QuadraticEase
                {
                    EasingMode = EasingMode.EaseIn
                }
            };

            fadeOut.Completed += (sender, args) =>
            {
                // Ignore an outdated animation if the visibility has changed.
                if (!visibilityAnimationVersions.TryGetValue(
                        element,
                        out int activeVersion) ||
                    activeVersion != version)
                {
                    return;
                }

                element.BeginAnimation(UIElement.OpacityProperty, null);

                element.Opacity = 1.0;
                element.Visibility = targetVisibility;


                afterHidden?.Invoke();
            };

            element.BeginAnimation(
                UIElement.OpacityProperty,
                fadeOut,
                HandoffBehavior.SnapshotAndReplace);
        }

        private static Brush CreateFrozenBrush(Color color)
        {
            SolidColorBrush brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
    }
}
