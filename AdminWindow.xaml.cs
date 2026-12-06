using navigationshurely.data;
using navigationshurely.services;
using navigationshurely.models;
using navigationshurely.terminal;
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace navigationshurely
{
    /// <summary>
    /// Interaction logic for AdminWindow.xaml
    /// </summary>
    public partial class AdminWindow : Window
    {
        private readonly AdminInputHandler _inputHandler = new();
        private readonly TerminalOrganiser _organiser = new();
        private readonly Tokeniser _tokeniser = new();
        private readonly Processor processor;
        private readonly AdminSecurityService _adminSecurity;
        private readonly Func<IReadOnlyList<string>, IProgress<string>, Task<string>>? _translationCommandAsyncHandler;
        private bool _translationImportRunning;
        private VimEditorSession? _vimEditor;

        private enum SecurityInputStage
        {
            None,
            VerifyForRevocation,
            VerifyCurrentPassword,
            EnterNewPassword,
            ConfirmNewPassword
        }

        private SecurityInputStage _securityInputStage;
        private string? _pendingCurrentPassword;
        private string? _pendingNewPassword;

        private VimMode? _lastVimMode;

        private bool _hiddenForFreeMove;
        private bool _freeMoveTransitionInProgress;

        public event Action? FreeMoveRequested;
        public event Action? FreeMoveTerminalHidden;

        private KingState kingState;
        private Librarian librarian;
        private readonly DiagnosticsService? _diagnostics;

        public event Action? TestModeRequested;
        public event Func<string, string?>? ImagePasteRequested;
        public event Action<string>? SetBackgroundRequested;
        public event Action<bool>? InstantSearchChanged;
        public event Action<bool>? ScrollWheelNavigationChanged;

        public string DiagnosticsSnapshot() =>
            $"{processor.DiagnosticsSnapshot()}; TranscriptRows={_organiser.Transcript.Count}; " +
            $"HistoryEntries={_organiser.History.Count}; VimOpen={_vimEditor != null}; " +
            $"VimMode={_vimEditor?.Mode.ToString() ?? "<closed>"}; Visible={IsVisible}; " +
            $"InputBuffer=\"{(_inputHandler.IsSecretInputMode ? "<hidden>" : _inputHandler.CommandString())}\"";

        public AdminWindow(
            KingState kingState,
            Librarian librarian,
            AdminSecurityService adminSecurity,
            DiagnosticsService? diagnostics = null,
            Func<bool>? adminPrivilegeCheck = null,
            Func<IReadOnlyList<string>, string>? translationCommandHandler = null,
            Func<IReadOnlyList<string>, IProgress<string>, Task<string>>? translationCommandAsyncHandler = null)
        {
            InitializeComponent();
            PreviewKeyDown += AdminWindow_PreviewKeyDown;
            VimCommandInput.PreviewTextInput += VimCommandInput_PreviewTextInput;
            _diagnostics = diagnostics;
            _adminSecurity = adminSecurity ??
                throw new ArgumentNullException(nameof(adminSecurity));
            TerminalOutput.ItemsSource = _organiser.Transcript;
            this.kingState = kingState;
            this.librarian = librarian;
            _translationCommandAsyncHandler = translationCommandAsyncHandler;
            DataContext = kingState;

            _inputHandler.WorkingDirectoryProvider =
    librarian.WorkingDirectory;

            processor = new Processor(librarian, _organiser.GetAllCommands)
            {
                Diagnostics = _diagnostics,
                AdminPrivilegeCheck = adminPrivilegeCheck,
                TranslationCommandHandler = translationCommandHandler
            };
            _tokeniser.Diagnostics = _diagnostics;

            TerminalCompleter completer = new TerminalCompleter(librarian);

            _inputHandler.HistoryProvider = () => _organiser.History;
            _inputHandler.CompletionProvider = completer.GetCompletions;

            processor.ExitTerminal += Exit;
            processor.ClearTerminal += _organiser.ClearScreen;
            processor.VimRequested += OpenVimEditor;
            processor.FreeMoveRequested += QueueFreeMoveRequested;
            processor.TestModeRequested += QueueTestModeRequested;
            processor.AdminSecurityCommandRequested += BeginAdminSecurityCommand;
            processor.ImagePasteRequested += name => ImagePasteRequested?.Invoke(name);
            processor.SetBackgroundRequested += path => SetBackgroundRequested?.Invoke(path);
            processor.InstantSearchChanged += enabled => InstantSearchChanged?.Invoke(enabled);
            processor.ScrollWheelNavigationChanged += enabled => ScrollWheelNavigationChanged?.Invoke(enabled);

            UpdateCommandLine();
            AdminInputDisplay.Focus();

            _inputHandler.PassTheMessageToSession += SendOffToZsh;
            _inputHandler.SecretInputCancelled += HandleSecretInputCancelled;

            Closed += (_, _) =>
            {
                _inputHandler.CancelSecretInput(notify: false);
                ClearPendingSecuritySecrets();
            };
        }

        /// <summary>
        /// Loads the persisted feature switches into the terminal command
        /// processor so `status` and `toggle` reflect the actual application state.
        /// </summary>
        public void ConfigureTerminalFeatures(
            bool instantSearchEnabled,
            bool scrollWheelNavigationEnabled)
        {
            processor.InstantSearchEnabled = instantSearchEnabled;
            processor.ScrollWheelNavigationEnabled = scrollWheelNavigationEnabled;
        }

        /// <summary>
        /// Supplies the Bible-specific operations used by the terminal alias
        /// command. The terminal owns command parsing and confirmation; MainWindow
        /// owns the live catalogue and persistence.
        /// </summary>
        public void ConfigureBibleAliases(
            Func<int> currentVerseReferenceProvider,
            Func<int, string> verseReferenceFormatter,
            Func<string, int?> aliasReferenceLookup,
            Func<int, string?> aliasForVerseLookup,
            Action<string, int> aliasAssignmentHandler,
            Action<string> aliasRemovalHandler)
        {
            processor.CurrentVerseReferenceProvider = currentVerseReferenceProvider
                ?? throw new ArgumentNullException(nameof(currentVerseReferenceProvider));
            processor.VerseReferenceFormatter = verseReferenceFormatter
                ?? throw new ArgumentNullException(nameof(verseReferenceFormatter));
            processor.AliasReferenceLookup = aliasReferenceLookup
                ?? throw new ArgumentNullException(nameof(aliasReferenceLookup));
            processor.AliasForVerseLookup = aliasForVerseLookup
                ?? throw new ArgumentNullException(nameof(aliasForVerseLookup));
            processor.AliasAssignmentHandler = aliasAssignmentHandler
                ?? throw new ArgumentNullException(nameof(aliasAssignmentHandler));
            processor.AliasRemovalHandler = aliasRemovalHandler
                ?? throw new ArgumentNullException(nameof(aliasRemovalHandler));
        }

        /// <summary>
        /// Hides the modeless terminal after a completed test command. The
        /// instance is retained so transcript/history/Vim state survive.
        /// </summary>
        public void HideForTestMode()
        {
            if (!IsVisible)
                return;

            _diagnostics?.Record(nameof(AdminWindow), "WINDOW", "Terminal hidden for test mode.",
                "The window instance is retained; terminal transcript and Vim state remain in memory.");
            Hide();
        }

        private void QueueTestModeRequested()
        {
            // Begin capturing now so Processor.Response(), transcript append,
            // input cleanup and the final scroll are all part of the session.
            _diagnostics?.StartSession();

            // SendOffToZsh still needs to consume Processor.Response(), append
            // it to the transcript, clear the input and scroll to the bottom.
            // The owner transition therefore runs only after this input event.
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (IsVisible)
                {
                    _diagnostics?.Record(nameof(AdminWindow), "WINDOW", "Test-mode handoff dispatched.");
                    TestModeRequested?.Invoke();
                }
            }));
        }

        /// <summary>
        /// Gives the terminal input focus after it has been shown or restored.
        /// </summary>
        public void FocusCommandLine()
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (!IsVisible || !IsLoaded)
                    return;

                // Restore a minimised terminal when the user explicitly returns
                // to this window, then focus the current Vim/command surface.
                if (WindowState == WindowState.Minimized)
                    WindowState = WindowState.Normal;

                Activate();

                if (_vimEditor != null)
                {
                    if (_vimEditor.Mode == VimMode.CommandLine)
                    {
                        VimCommandInput.Focus();
                        Keyboard.Focus(VimCommandInput);
                    }
                    else
                    {
                        VimBuffer.Focus();
                        Keyboard.Focus(VimBuffer);
                    }

                    return;
                }

                UpdateCommandLine();
                AdminInputDisplay.Focus();
                Keyboard.Focus(AdminInputDisplay);
            }));
        }

        private void QueueFreeMoveRequested()
        {
            // Defer the owner transition until command processing has finished
            // appending the response and clearing the terminal input line.
            Dispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() =>
                {
                    // A later command in the same command line may have closed
                    // the terminal before this queued transition is dispatched.
                    if (IsVisible && !_hiddenForFreeMove &&
                        !_freeMoveTransitionInProgress)
                    {
                        FreeMoveRequested?.Invoke();
                    }
                }));
        }

        /// <summary>
        /// Slides the terminal away, then hides (but does not close) this
        /// window so the owner can receive mouse input during free-move.
        /// </summary>
        public void AnimateOutForFreeMove()
        {
            if (_hiddenForFreeMove || _freeMoveTransitionInProgress || !IsVisible)
                return;

            _freeMoveTransitionInProgress = true;

            DoubleAnimation slideOut = new DoubleAnimation(
                0,
                ActualWidth + 40,
                TimeSpan.FromMilliseconds(260))
            {
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseIn
                },
                FillBehavior = FillBehavior.Stop
            };

            slideOut.Completed += (_, _) =>
            {
                PopupSlide.BeginAnimation(TranslateTransform.XProperty, null);
                PopupSlide.X = 0;

                _hiddenForFreeMove = true;
                _freeMoveTransitionInProgress = false;

                Hide();
                FreeMoveTerminalHidden?.Invoke();
            };

            PopupSlide.BeginAnimation(TranslateTransform.XProperty, slideOut);
        }

        /// <summary>
        /// Shows the same terminal instance again and restores command-line focus.
        /// </summary>
        public void RestoreFromFreeMove()
        {
            if (!_hiddenForFreeMove || _freeMoveTransitionInProgress)
                return;

            _hiddenForFreeMove = false;
            _freeMoveTransitionInProgress = true;

            double slideDistance = ActualWidth > 0 ? ActualWidth + 40 : Width + 40;

            PopupSlide.BeginAnimation(TranslateTransform.XProperty, null);
            PopupSlide.X = slideDistance;

            Show();

            DoubleAnimation slideIn = new DoubleAnimation(
                slideDistance,
                0,
                TimeSpan.FromMilliseconds(260))
            {
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseOut
                },
                FillBehavior = FillBehavior.Stop
            };

            slideIn.Completed += (_, _) =>
            {
                PopupSlide.BeginAnimation(TranslateTransform.XProperty, null);
                PopupSlide.X = 0;
                _freeMoveTransitionInProgress = false;

                Activate();
                FocusCommandLine();
            };

            PopupSlide.BeginAnimation(TranslateTransform.XProperty, slideIn);
        }

        private void TerminalMinimise_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void TerminalClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void UpdateCommandLine()
        {
            AdminInputDisplay.Text = _inputHandler.DisplayString();

            AdminInputDisplay.CaretIndex = _inputHandler.CursorIndex();

            if (_vimEditor == null)
                AdminInputDisplay.Focus();
        }

        private void OpenVimEditor(string path, string content)
        {
            _diagnostics?.Record(nameof(AdminWindow), "VIM", $"Open requested: {path}");
            if (_vimEditor != null)
                return;

            _vimEditor = new VimEditorSession(
                path,
                content,
                editedContent => librarian.WriteFile(path, editedContent));

            VimLayout.Visibility = Visibility.Visible;

            _lastVimMode = null;

            UpdateVimDisplay();
        }

        private void UpdateVimDisplay()
        {
            if (_vimEditor == null)
                return;

            // Convert the editor's internal line endings for WPF.
            string displayText = _vimEditor.Text.Replace("\n", "\r\n");

            if (!string.Equals(
                VimBuffer.Text,
                displayText,
                StringComparison.Ordinal))
            {
                VimBuffer.Text = displayText;
            }

            // Convert the editor's cursor index into the TextBox index.
            int displayCursor = _vimEditor.CursorPosition;

            for (int i = 0; i < _vimEditor.CursorPosition; i++)
            {
                if (_vimEditor.Text[i] == '\n')
                    displayCursor++;
            }

            VimBuffer.CaretIndex = Math.Clamp(
                displayCursor,
                0,
                VimBuffer.Text.Length);

            // Keep the cursor visible.
            int line = VimBuffer.GetLineIndexFromCharacterIndex(
                VimBuffer.CaretIndex);

            VimBuffer.ScrollToLine(line);

            // Update filename.
            string modifiedMarker = _vimEditor.IsModified
                ? " [+]"
                : string.Empty;

            VimFileTitle.Text =
                _vimEditor.FilePath + modifiedMarker;

            // Update mode.
            VimModeText.Text = _vimEditor.Mode switch
            {
                VimMode.Normal => "-- NORMAL --",
                VimMode.Insert => "-- INSERT --",
                VimMode.CommandLine => "-- COMMAND --",
                _ => string.Empty
            };

            // Update status.
            string position =
                $"Ln {_vimEditor.LineNumber}, Col {_vimEditor.ColumnNumber}";

            VimStatusText.Text = string.IsNullOrWhiteSpace(
                _vimEditor.StatusMessage)
                ? position
                : $"{_vimEditor.StatusMessage}    {position}";

            // Toggle command-line interface.
            bool commandMode =
                _vimEditor.Mode == VimMode.CommandLine;

            VimCommandRow.Visibility = commandMode
                ? Visibility.Visible
                : Visibility.Collapsed;

            // Only change focus when changing modes.
            if (_lastVimMode != _vimEditor.Mode)
            {
                if (commandMode)
                {
                    VimCommandInput.Clear();
                    VimCommandInput.Focus();
                }
                else
                {
                    VimBuffer.Focus();
                }

                _lastVimMode = _vimEditor.Mode;
            }
        }

        private void VimBuffer_PreviewKeyDown(
    object sender,
    KeyEventArgs e)
        {
            if (_vimEditor == null)
                return;

            Key key = e.Key == Key.System
                ? e.SystemKey
                : e.Key;

            bool control = Keyboard.Modifiers.HasFlag(
                ModifierKeys.Control);

            // Ctrl+R: redo.
            if (control)
            {
                if (_vimEditor.IsWaitingForFindCharacter)
                    _vimEditor.CancelPendingFind();

                if (key == Key.R &&
                    _vimEditor.Mode == VimMode.Normal)
                {
                    _vimEditor.Redo();
                }

                e.Handled = true;

                UpdateVimDisplay();

                return;
            }

            // Escape.
            if (key == Key.Escape)
            {
                _vimEditor.Escape();

                e.Handled = true;

                UpdateVimDisplay();

                return;
            }

            // ---------------------------------------------------------
            // INSERT MODE
            // ---------------------------------------------------------

            if (_vimEditor.Mode == VimMode.Insert)
            {
                switch (key)
                {
                    case Key.Enter:
                        _vimEditor.InsertNewLine();
                        break;

                    case Key.Back:
                        _vimEditor.InsertBackspace();
                        break;

                    case Key.Delete:
                        _vimEditor.InsertDelete();
                        break;

                    case Key.Tab:
                        _vimEditor.InsertTab();
                        break;

                    case Key.Left:
                        _vimEditor.MoveInsertHorizontal(-1);
                        break;

                    case Key.Right:
                        _vimEditor.MoveInsertHorizontal(1);
                        break;

                    case Key.Up:
                        _vimEditor.MoveInsertVertical(-1);
                        break;

                    case Key.Down:
                        _vimEditor.MoveInsertVertical(1);
                        break;

                    case Key.Home:
                        _vimEditor.MoveInsertToLineStart();
                        break;

                    case Key.End:
                        _vimEditor.MoveInsertToLineEnd();
                        break;

                    default:
                        // Ordinary character input is handled by
                        // PreviewTextInput.
                        return;
                }

                e.Handled = true;

                UpdateVimDisplay();

                return;
            }

            // ---------------------------------------------------------
            // NORMAL MODE
            // ---------------------------------------------------------

            // f/F waits for printable text. Navigation and editing keys are
            // not valid find targets, so cancel the pending motion rather
            // than accidentally treating an arrow key as its letter alias.
            if (_vimEditor.IsWaitingForFindCharacter &&
                key is Key.Enter or Key.Tab or Key.Back or Key.Delete or
                    Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End)
            {
                _vimEditor.CancelPendingFind();
                e.Handled = true;
                UpdateVimDisplay();
                return;
            }

            switch (key)
            {
                case Key.Left:
                    _vimEditor.HandleNormalCharacter('h');
                    break;

                case Key.Down:
                    _vimEditor.HandleNormalCharacter('j');
                    break;

                case Key.Up:
                    _vimEditor.HandleNormalCharacter('k');
                    break;

                case Key.Right:
                    _vimEditor.HandleNormalCharacter('l');
                    break;

                case Key.Home:
                    _vimEditor.HandleNormalCharacter('0');
                    break;

                case Key.End:
                    _vimEditor.HandleNormalCharacter('$');
                    break;

                case Key.Delete:
                    _vimEditor.HandleNormalCharacter('x');
                    break;

                case Key.Enter:
                case Key.Tab:
                case Key.Back:
                    break;

                default:
                    return;
            }

            e.Handled = true;

            UpdateVimDisplay();
        }

        private void VimBuffer_PreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            _diagnostics?.RecordTextInput("Vim", e.Text, e.OriginalSource);
            if (_vimEditor == null)
                return;

            if (_vimEditor.Mode == VimMode.Insert)
            {
                _vimEditor.InsertText(e.Text);
            }
            else if (_vimEditor.Mode == VimMode.Normal)
            {
                foreach (char character in e.Text)
                {
                    _vimEditor.HandleNormalCharacter(character);
                }
            }

            e.Handled = true;

            UpdateVimDisplay();
        }

        private void VimCommandInput_PreviewKeyDown(
    object sender,
    KeyEventArgs e)
        {
            if (_vimEditor == null)
                return;

            if (e.Key == Key.Escape)
            {
                _vimEditor.CancelCommandLine();

                e.Handled = true;

                UpdateVimDisplay();

                return;
            }

            if (e.Key == Key.Enter)
            {
                bool shouldClose = _vimEditor.ExecuteColonCommand(
                    VimCommandInput.Text);

                e.Handled = true;

                if (shouldClose)
                {
                    CloseVimEditor();
                }
                else
                {
                    UpdateVimDisplay();
                }
            }
        }

        private void VimCommandInput_PreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            _diagnostics?.RecordTextInput("Vim Command", e.Text, e.OriginalSource);
        }

        private void CloseVimEditor()
        {
            _vimEditor = null;

            _lastVimMode = null;

            VimLayout.Visibility = Visibility.Collapsed;

            UpdateCommandLine();

            AdminInputDisplay.Focus();
        }

        private void AdminWindow_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            // Never record password keystrokes, even in the temporary diagnostics
            // console. The masked prompt still receives them through the normal
            // AdminInputHandler key-event path.
            if (!_inputHandler.IsSecretInputMode)
                _diagnostics?.RecordKey("Terminal", e);
        }

        private void AdminInputDisplay_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            _inputHandler.ProcessKey(e);
            UpdateCommandLine();
        }

        private void AdminInputDisplay_PreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            if (!_inputHandler.IsSecretInputMode)
                _diagnostics?.RecordTextInput("Terminal", e.Text, e.OriginalSource);
        }

        private void AdminScreen_Loaded(object sender, RoutedEventArgs e)
        {
            var workArea = SystemParameters.WorkArea;
            Left = workArea.Right - Width;
            Top = workArea.Top + (workArea.Height - Height) / 2;


            DoubleAnimation scale = new DoubleAnimation
            {
                From = 400,
                To = 0,
                Duration = TimeSpan.FromMilliseconds(500),
                EasingFunction = new CubicEase
                {
                    EasingMode = EasingMode.EaseOut,
                }
            };
            PopupSlide.BeginAnimation(TranslateTransform.XProperty, scale);

        }

        private async void SendOffToZsh()
        {
            // Do not accept another submission while a background import is
            // using the shared BibleDatabase connection.
            if (_translationImportRunning)
                return;

            // Secret submissions are deliberately handled before ordinary
            // command processing: do not add them to history, transcript or
            // diagnostics, even when the submitted value is empty.
            if (_inputHandler.IsSecretInputMode)
            {
                HandleSecretInputSubmission();
                return;
            }

            string userCommand = _inputHandler.CommandString().Trim();

            if (string.IsNullOrWhiteSpace(userCommand))
            {
                _inputHandler.Clear();
                UpdateCommandLine();
                return;
            }

            _diagnostics?.Record(nameof(AdminWindow), "TERMINAL SUBMISSION", userCommand,
                $"WorkingDirectory={librarian.WorkingDirectory()}; VimOpen={_vimEditor != null}");
            _organiser.AddCommand(userCommand);

            bool translationImportStarted = false;
            bool? ownerWasEnabled = null;

            try
            {
                List<Token> command = _tokeniser.ParseToken(userCommand);
                _diagnostics?.Record(nameof(AdminWindow), "TOKENISER OUTPUT",
                    $"{command.Count} token(s) returned.",
                    string.Join(Environment.NewLine, command.Select(token =>
                        $"{token.Type} '{token.Value}' @ {token.Position} len={token.Length}")));

                if (_translationCommandAsyncHandler != null &&
                    TryGetFolderTranslationArguments(command, out IReadOnlyList<string> translationArgs))
                {
                    // Keep the same administrator check as Processor's normal
                    // translate command path. Do not bypass terminal security.
                    if (processor.AdminPrivilegeCheck?.Invoke() != true)
                    {
                        processor.ProcessCommand(command);
                        string deniedResponse = processor.Response();
                        _organiser.AddResponse(deniedResponse);
                        _diagnostics?.Record(nameof(AdminWindow), "TERMINAL RESPONSE", deniedResponse);
                    }
                    else
                    {
                        translationImportStarted = true;
                        _translationImportRunning = true;
                        AdminInputDisplay.IsEnabled = false;

                        // BibleDatabase uses one shared SQLite connection. Keep
                        // the owning Bible window from querying it until the
                        // background import has finished.
                        ownerWasEnabled = Owner?.IsEnabled ?? true;
                        if (Owner != null)
                            Owner.IsEnabled = false;

                        var progress = new Progress<string>(message =>
                        {
                            _organiser.AddResponse(message);
                            ScrollTerminalToBottom();
                        });

                        string response = await _translationCommandAsyncHandler(translationArgs, progress);
                        _organiser.AddResponse(response);
                        _diagnostics?.Record(nameof(AdminWindow), "TERMINAL RESPONSE", response);
                    }
                }
                else
                {
                    processor.ProcessCommand(command);
                    string response = processor.Response();
                    _organiser.AddResponse(response);
                    _diagnostics?.Record(nameof(AdminWindow), "TERMINAL RESPONSE", response);
                }

                if (_inputHandler.IsSecretInputMode)
                {
                    UpdateCommandLine();
                    ScrollTerminalToBottom();
                    return;
                }
            }
            catch (Exception ex)
            {
                _diagnostics?.Record(nameof(AdminWindow), "ERROR", "Terminal command failed.", ex.ToString());
                _organiser.AddResponse($"Error: {ex.Message}");
            }
            finally
            {
                if (translationImportStarted)
                {
                    if (Owner != null && ownerWasEnabled.HasValue)
                        Owner.IsEnabled = ownerWasEnabled.Value;

                    AdminInputDisplay.IsEnabled = true;
                    _translationImportRunning = false;
                }
            }

            _inputHandler.Clear();
            UpdateCommandLine();

            ScrollTerminalToBottom();
            if (_diagnostics?.IsCollecting == true)
            {
                _diagnostics.Record(nameof(AdminWindow), "TERMINAL STATE",
                    "Input cleaned and transcript updated.",
                    $"TranscriptRows={_organiser.Transcript.Count}; HistoryEntries={_organiser.History.Count}; {librarian.DiagnosticsSnapshot()}");
            }
        }

        /// <summary>
        /// Detects a simple folder-import command so it can use the live,
        /// asynchronous progress path. Other terminal commands still go
        /// through Processor unchanged.
        /// </summary>
        private static bool TryGetFolderTranslationArguments(
            IReadOnlyList<Token> tokens,
            out IReadOnlyList<string> translationArgs)
        {
            translationArgs = Array.Empty<string>();

            List<Token> meaningfulTokens = tokens
                .Where(token => token.Type != TokenType.EndOfInput)
                .ToList();

            // Only a single, plain translate folder command is handled here.
            // Commands with semicolons or redirection retain normal Processor
            // semantics rather than being partially intercepted.
            if (meaningfulTokens.Count != 3 ||
                meaningfulTokens[0].Type != TokenType.Word ||
                meaningfulTokens[1].Type != TokenType.Word ||
                meaningfulTokens[2].Type is not (TokenType.Word or TokenType.String) ||
                !meaningfulTokens[0].Value.Equals("translate", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string subcommand = meaningfulTokens[1].Value;
            string sourcePath = meaningfulTokens[2].Value;

            bool isAddAll = subcommand.Equals("add-all", StringComparison.OrdinalIgnoreCase) ||
                subcommand.Equals("addall", StringComparison.OrdinalIgnoreCase) ||
                subcommand.Equals("import-all", StringComparison.OrdinalIgnoreCase);

            bool isAddFolder =
                (subcommand.Equals("add", StringComparison.OrdinalIgnoreCase) ||
                 subcommand.Equals("import", StringComparison.OrdinalIgnoreCase)) &&
                Directory.Exists(sourcePath);

            if (!isAddAll && !isAddFolder)
                return false;

            translationArgs = new[] { subcommand, sourcePath };
            return true;
        }

        private void BeginAdminSecurityCommand(string operation)
        {
            ClearPendingSecuritySecrets();

            if (operation.Equals("revoke", StringComparison.OrdinalIgnoreCase))
            {
                if (!_adminSecurity.HasRevocationPassword)
                {
                    _organiser.AddResponse(
                        "No revocation password is configured. Run 'passwd' before using 'sudo -k'.");
                    return;
                }

                _securityInputStage = SecurityInputStage.VerifyForRevocation;
                BeginSecretPrompt("Revocation password: ");
                return;
            }

            if (operation.Equals("passwd", StringComparison.OrdinalIgnoreCase))
            {
                _securityInputStage = _adminSecurity.HasRevocationPassword
                    ? SecurityInputStage.VerifyCurrentPassword
                    : SecurityInputStage.EnterNewPassword;

                BeginSecretPrompt(
                    _securityInputStage == SecurityInputStage.VerifyCurrentPassword
                        ? "Current revocation password: "
                        : "New revocation password: ");
                return;
            }

            _organiser.AddResponse($"Unknown security operation: {operation}");
        }

        private void BeginSecretPrompt(string prompt)
        {
            _inputHandler.BeginSecretInput(prompt);
            UpdateCommandLine();
            AdminInputDisplay.Focus();
            Keyboard.Focus(AdminInputDisplay);
        }

        private void HandleSecretInputSubmission()
        {
            string secret = _inputHandler.ConsumeSecretInput();

            try
            {
                switch (_securityInputStage)
                {
                    case SecurityInputStage.VerifyForRevocation:
                        HandleRevocationPassword(secret);
                        break;

                    case SecurityInputStage.VerifyCurrentPassword:
                        if (!_adminSecurity.VerifyRevocationPassword(secret))
                        {
                            _organiser.AddResponse("Authentication failed. The password was not changed.");
                            _securityInputStage = SecurityInputStage.None;
                            break;
                        }

                        _pendingCurrentPassword = secret;
                        _securityInputStage = SecurityInputStage.EnterNewPassword;
                        BeginSecretPrompt("New revocation password: ");
                        break;

                    case SecurityInputStage.EnterNewPassword:
                        if (string.IsNullOrWhiteSpace(secret) ||
                            secret.Length < AdminSecurityService.MinimumPasswordLength)
                        {
                            _organiser.AddResponse(
                                $"Choose a non-blank password containing at least {AdminSecurityService.MinimumPasswordLength} characters. Nothing was changed.");
                            _securityInputStage = SecurityInputStage.None;
                            _pendingCurrentPassword = null;
                            break;
                        }

                        _pendingNewPassword = secret;
                        _securityInputStage = SecurityInputStage.ConfirmNewPassword;
                        BeginSecretPrompt("Confirm new revocation password: ");
                        break;

                    case SecurityInputStage.ConfirmNewPassword:
                        if (!string.Equals(
                            _pendingNewPassword,
                            secret,
                            StringComparison.Ordinal))
                        {
                            _organiser.AddResponse("The passwords did not match. Nothing was changed.");
                            _securityInputStage = SecurityInputStage.None;
                            ClearPendingSecuritySecrets();
                            break;
                        }

                        if (_adminSecurity.ChangeRevocationPassword(
                            _pendingCurrentPassword,
                            secret,
                            out string error))
                        {
                            _organiser.AddResponse("Revocation password saved.");
                        }
                        else
                        {
                            _organiser.AddResponse(error);
                        }

                        _securityInputStage = SecurityInputStage.None;
                        ClearPendingSecuritySecrets();
                        break;

                    default:
                        _organiser.AddResponse("There is no active password operation.");
                        break;
                }
            }
            catch (Exception ex)
            {
                _diagnostics?.Record(
                    nameof(AdminWindow),
                    "SECURITY ERROR",
                    "A password operation failed.",
                    ex.ToString());
                _organiser.AddResponse(
                    "The security change could not be saved. Your current admin access was left unchanged.");
                _securityInputStage = SecurityInputStage.None;
                ClearPendingSecuritySecrets();
            }
            finally
            {
                UpdateCommandLine();
                ScrollTerminalToBottom();
            }
        }

        private void HandleRevocationPassword(string suppliedPassword)
        {
            if (!_adminSecurity.VerifyRevocationPassword(suppliedPassword))
            {
                _diagnostics?.Record(
                    nameof(AdminWindow),
                    "SECURITY",
                    "Admin revocation authentication failed.");
                _organiser.AddResponse("Authentication failed. Admin privileges were not changed.");
                _securityInputStage = SecurityInputStage.None;
                return;
            }

            if (!_adminSecurity.RevokeAdminPrivileges())
            {
                _organiser.AddResponse("No matching saved admin identity was found; access was not changed.");
                _securityInputStage = SecurityInputStage.None;
                return;
            }

            _diagnostics?.Record(
                nameof(AdminWindow),
                "SECURITY",
                "Saved admin identity revoked for the current Windows account.");
            _organiser.AddResponse(
                "Admin privileges revoked for this Windows account. Closing the terminal...");
            _securityInputStage = SecurityInputStage.None;
            Exit();
        }

        private void HandleSecretInputCancelled()
        {
            _securityInputStage = SecurityInputStage.None;
            ClearPendingSecuritySecrets();
            _organiser.AddResponse("Password operation cancelled.");
            UpdateCommandLine();
            ScrollTerminalToBottom();
        }

        private void ClearPendingSecuritySecrets()
        {
            _pendingCurrentPassword = null;
            _pendingNewPassword = null;

            _securityInputStage = SecurityInputStage.None;
        }

        private void ScrollTerminalToBottom()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                TerminalScrollViewer.ScrollToEnd();
            }));
        }

        public void ShowStartupMessage()
        {
            _organiser.AddResponse(Processor.GetNeofetchMessage());

            // Let WPF finish rendering the transcript, then show its beginning.
            Dispatcher.BeginInvoke(
                DispatcherPriority.ContextIdle,
                new Action(() =>
                {
                    TerminalScrollViewer.ScrollToTop();
                }));
        }

        private bool _exitQueued;

        private void Exit()
        {
            if (_exitQueued)
                return;

            _exitQueued = true;

            // The processor is called from the input event. Closing the owned
            // window inside that event can interrupt WPF's focus/activation
            // hand-off while the command handler is still unwinding. Queue the
            // close so SendOffToZsh can finish updating the terminal first.
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (IsLoaded)
                {
                    DoubleAnimation scale = new DoubleAnimation
                    {
                        From = 0,
                        To = 900,
                        Duration = TimeSpan.FromMilliseconds(500),
                        FillBehavior = FillBehavior.HoldEnd,
                        EasingFunction = new CubicEase
                        {
                            EasingMode = EasingMode.EaseOut,
                        }
                    };
                    scale.Completed += (s, e) =>
                    {
                        this.Visibility = Visibility.Hidden;
                        Close();
                    };
                    PopupSlide.BeginAnimation(TranslateTransform.XProperty, scale);
                }

            }));
        }
    }
}
