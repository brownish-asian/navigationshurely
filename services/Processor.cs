using navigationshurely.models;
using navigationshurely.terminal;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace navigationshurely.services
{
    public class Processor
    {
        private string _response = string.Empty;

        private readonly Librarian _librarian;
        private readonly Func<string> _historyProvider;
        private readonly ShiftManager _shiftManager;
        private DiagnosticsService? _diagnostics;

        // The terminal may be open before the user's saved admin privilege is
        // verified. Translation operations are re-authorised at execution time.
        public Func<bool>? AdminPrivilegeCheck { get; set; }
        public Func<IReadOnlyList<string>, string>? TranslationCommandHandler { get; set; }

        // Bible-specific delegates are supplied by MainWindow through AdminWindow.
        // Processor owns terminal syntax and confirmation; the application owns data.
        public Func<int>? CurrentVerseReferenceProvider { get; set; }
        public Func<int, string>? VerseReferenceFormatter { get; set; }
        public Func<string, int?>? AliasReferenceLookup { get; set; }
        public Func<int, string?>? AliasForVerseLookup { get; set; }
        public Action<string, int>? AliasAssignmentHandler { get; set; }
        public Action<string>? AliasRemovalHandler { get; set; }

        public bool InstantSearchEnabled { get; set; }
        public bool ScrollWheelNavigationEnabled { get; set; }

        public DiagnosticsService? Diagnostics
        {
            get => _diagnostics;
            set
            {
                _diagnostics = value;
                _librarian.Diagnostics = value;
                _shiftManager.Diagnostics = value;
            }
        }

        public string DiagnosticsSnapshot() =>
            $"ExitRequested={exitRequested}; PendingResponseLength={_response.Length}; WorkingDirectory={_librarian.WorkingDirectory()}; " +
            $"ActiveProfile={_librarian.CurrentProfile.Name}";

        private void RecordEvent(string eventName, string? payload = null) =>
            _diagnostics?.RecordEvent(nameof(Processor), eventName, payload);

        public event Action? ExitTerminal;
        public event Action? ClearTerminal;
        public event Action<string, string>? VimRequested;
        public event Action? FreeMoveRequested;
        public event Action? TestModeRequested;
        public event Action<string>? AdminSecurityCommandRequested;
        public event Func<string, string?>? ImagePasteRequested;
        public event Action<string>? SetBackgroundRequested;
        public event Action<bool>? InstantSearchChanged;
        public event Action<bool>? ScrollWheelNavigationChanged;

        private sealed record PendingAliasChange(string Alias, int TargetReference, bool IsRemoval);
        private PendingAliasChange? _pendingAliasChange;

        private bool exitRequested;

        public Processor(
            Librarian librarian,
            Func<string>? historyProvider = null)
        {
            _librarian = librarian ??
                throw new ArgumentNullException(nameof(librarian));

            _historyProvider = historyProvider ?? (() => string.Empty);

            _shiftManager = new ShiftManager(_librarian);
        }

        public string Response()
        {
            string result = _response;
            _diagnostics?.Record(nameof(Processor), "RESPONSE CONSUMED", result);
            _response = string.Empty;
            return result;
        }

        // ----------------------------------------------------
        // COMMAND PROCESSING
        // ----------------------------------------------------

        public void ProcessCommand(List<Token> pieceWiseCommand)
        {
            ArgumentNullException.ThrowIfNull(pieceWiseCommand);

            _response = string.Empty;
            exitRequested = false;
            _diagnostics?.Record(nameof(Processor), "COMMAND RECEIVED",
                $"{pieceWiseCommand.Count} token(s) received.",
                string.Join(Environment.NewLine, pieceWiseCommand.Select(token =>
                    $"{token.Type} '{token.Value}' @ {token.Position} len={token.Length}")));

            var statement = new List<Token>();

            foreach (Token token in pieceWiseCommand)
            {
                if (token.Type == TokenType.EndOfInput)
                    break;

                if (token.Type == TokenType.Semicolon)
                {
                    _diagnostics?.Record(nameof(Processor), "STATEMENT BOUNDARY",
                        "Semicolon ended the current statement.", DescribeTokens(statement));
                    ProcessStatement(statement);
                    statement.Clear();

                    if (exitRequested)
                        break;

                    continue;
                }

                statement.Add(token);
            }

            if (!exitRequested)
            {
                _diagnostics?.Record(nameof(Processor), "END OF INPUT",
                    "Final statement reached EndOfInput.", DescribeTokens(statement));
                ProcessStatement(statement);
            }
            _diagnostics?.Record(nameof(Processor), "PROCESS COMPLETE", "Command pipeline completed.", DiagnosticsSnapshot());
        }

        private static string DescribeTokens(IEnumerable<Token> tokens) =>
            string.Join(" | ", tokens.Select(token =>
                $"{token.Type}:{token.Value} (pos {token.Position}, len {token.Length})"));

        private void ProcessStatement(List<Token> tokens)
        {
            if (tokens.Count == 0 || exitRequested)
                return;

            _diagnostics?.Record(nameof(Processor), "STATEMENT", "Processing statement.", DescribeTokens(tokens));

            int redirectIndex = tokens.FindIndex(
                token => token.Type is
                    TokenType.OutputRedirect or
                    TokenType.AppendRedirect);

            if (redirectIndex >= 0)
            {
                if (redirectIndex == 0 ||
                    redirectIndex != tokens.Count - 2)
                {
                    AddResponse(
                        "Syntax error: redirection requires one destination filename.");
                    return;
                }

                Token destination = tokens[^1];

                if (destination.Type is not (TokenType.Word or TokenType.String))
                {
                    AddResponse("Syntax error: invalid redirection destination.");
                    return;
                }

                bool append =
                    tokens[redirectIndex].Type == TokenType.AppendRedirect;

                var commandTokens = tokens
                    .Take(redirectIndex)
                    .ToList();

                _diagnostics?.Record(nameof(Processor), "REDIRECTION", $"Operator={tokens[redirectIndex].Value}; destination={destination.Value}");
                string output = ExecuteSimple(commandTokens);

                if (exitRequested)
                {
                    // Exit/test terminal-control commands must still leave
                    // their response in the normal response buffer. They do
                    // not perform a redirected filesystem write.
                    AddResponse(output);
                    return;
                }

                string error = _librarian.WriteFile(
                    destination.Value,
                    output,
                    append);

                AddResponse(error);
                return;
            }

            string statementOutput = ExecuteSimple(tokens);
            _diagnostics?.Record(nameof(Processor), "STATEMENT RESULT", statementOutput);
            AddResponse(statementOutput);
        }

        private string ExecuteSimple(List<Token> tokens)
        {
            if (tokens.Count == 0)
                return string.Empty;

            // Alias replacement/removal is deliberately a two-step operation.
            // While a confirmation is pending, only y/yes or n/no is accepted.
            if (_pendingAliasChange != null)
                return HandlePendingAliasConfirmation(tokens);

            if (tokens[0].Type != TokenType.Word)
                return "Invalid command.";

            foreach (Token token in tokens)
            {
                if (token.Type is not (TokenType.Word or TokenType.String))
                    return "Invalid command syntax.";
            }

            string command = tokens[0].Value.ToLowerInvariant();
            _diagnostics?.Record(nameof(Processor), "EXECUTE", $"Command={command}", DescribeTokens(tokens));

            List<string> args = tokens
                .Skip(1)
                .Select(token => token.Value)
                .ToList();

            switch (command)
            {
                // ------------------------------------------------
                // TERMINAL CONTROL
                // ------------------------------------------------

                case "exit":
                case "quit":
                    exitRequested = true;
                    RecordEvent(nameof(ExitTerminal), $"Command={command}");
                    ExitTerminal?.Invoke();
                    return string.Empty;

                case "clear":
                case "cls":
                    RecordEvent(nameof(ClearTerminal));
                    ClearTerminal?.Invoke();
                    return string.Empty;

                case "help":
                case "--help":
                    return GetHelp(args);

                case "man":
                    return GetManual(args);

                case "history":
                    return _historyProvider();

                case "whoami":
                    return args.Count == 0
                        ? "admin"
                        : "whoami: too many arguments.";

                case "neofetch":
                    return args.Count == 0
                        ? GetNeofetchMessage()
                        : "Usage: neofetch";

                case "instant-search":
                case "instantsearch":
                case "isearch":
                    return ExecuteFeatureToggle(
                        args,
                        "instant search",
                        InstantSearchEnabled,
                        value =>
                        {
                            InstantSearchEnabled = value;
                            InstantSearchChanged?.Invoke(value);
                        });

                case "scrollwheel":
                case "scroll-wheel":
                case "wheel":
                    return ExecuteFeatureToggle(
                        args,
                        "scroll-wheel Bible navigation",
                        ScrollWheelNavigationEnabled,
                        value =>
                        {
                            ScrollWheelNavigationEnabled = value;
                            ScrollWheelNavigationChanged?.Invoke(value);
                        });

                case "alias":
                    return ExecuteAlias(args);

                case "sudo":
                    if (args.Count != 1 ||
                        !args[0].Equals("-k", StringComparison.OrdinalIgnoreCase))
                    {
                        return "Usage: sudo -k";
                    }

                    // Treat this as a terminal-control command so no later
                    // semicolon-separated statement runs while authentication
                    // is being handled by the masked input prompt.
                    exitRequested = true;
                    RecordEvent(nameof(AdminSecurityCommandRequested), "revoke");
                    AdminSecurityCommandRequested?.Invoke("revoke");
                    return string.Empty;

                case "passwd":
                    if (args.Count != 0)
                        return "Usage: passwd";

                    exitRequested = true;
                    RecordEvent(nameof(AdminSecurityCommandRequested), "passwd");
                    AdminSecurityCommandRequested?.Invoke("passwd");
                    return string.Empty;

                case "translate":
                    if (AdminPrivilegeCheck?.Invoke() != true)
                        return "Permission denied: translate requires verified administrator privilege. Authenticate first.";
                    if (TranslationCommandHandler == null)
                        return "Translation management is unavailable in this terminal session.";
                    return TranslationCommandHandler(args);

                case "freemove":
                    if (args.Count != 0)
                        return "Usage: freemove";

                    RecordEvent(nameof(FreeMoveRequested));
                    FreeMoveRequested?.Invoke();
                    return "Entering free-move layout editor...";

                // ------------------------------------------------
                // PROFILE MANAGEMENT
                // ------------------------------------------------

                case "profiles":
                    return args.Count == 0
                        ? _librarian.ListProfiles()
                        : "Usage: profiles";

                case "mkprofile":
                    return args.Count == 1
                        ? _librarian.CreateProfile(args[0])
                        : "Usage: mkprofile [profile_name]";

                case "useprofile":
                    return args.Count == 1
                        ? _librarian.SelectProfile(args[0])
                        : "Usage: useprofile [profile_name]";

                case "reset":
                    return ExecuteReset(args);

                case "colour":
                case "color":
                    return ExecuteColour(args);

                case "pstn":
                    return ExecutePosition(args, relative: false);

                case "shift":
                    return ExecutePosition(args, relative: true);

                case "design":
                    return ExecuteDesign(args);

                case "animate":
                    return ExecuteAnimate(args);


                // ------------------------------------------------
                // DIRECTORY NAVIGATION
                // ------------------------------------------------

                case "pwd":
                    return args.Count == 0
                        ? _librarian.WorkingDirectory()
                        : "Usage: pwd";

                case "cd":
                    if (args.Count > 1)
                        return "Usage: cd [directory]";

                    return _librarian.ChangeDirectory(
                        args.Count == 0 ? null : args[0]);

                // ------------------------------------------------
                // DIRECTORY LISTING
                // ------------------------------------------------

                case "ls":
                    return ExecuteLs(args);

                case "tree":
                    return args.Count <= 1
                        ? _librarian.Tree(
                            args.Count == 0 ? "." : args[0])
                        : "Usage: tree [directory]";

                case "find":
                    return ExecuteFind(args);

                // ------------------------------------------------
                // DIRECTORY CREATION AND REMOVAL
                // ------------------------------------------------

                case "mkdir":
                    return ExecuteMkdir(args);

                case "rmdir":
                    if (args.Count == 0)
                        return "Usage: rmdir [directory]";

                    return ExecuteMultiple(
                        args,
                        path => _librarian.RemoveDirectory(path));

                // ------------------------------------------------
                // FILE CREATION AND REMOVAL
                // ------------------------------------------------

                case "touch":
                    if (args.Count == 0)
                        return "Usage: touch [filename]";

                    return ExecuteMultiple(
                        args,
                        path => _librarian.Touch(path));

                case "rm":
                    return ExecuteRm(args);

                // ------------------------------------------------
                // READING AND WRITING
                // ------------------------------------------------

                case "cat":
                    return ExecuteCat(args);
                case "vim":
                    return ExecuteVim(args);

                case "echo":
                    return string.Join(" ", args);

                // ------------------------------------------------
                // COPYING AND MOVING
                // ------------------------------------------------

                case "cp":
                    return ExecuteCp(args);

                case "mv":
                    return args.Count == 2
                        ? _librarian.Move(args[0], args[1])
                        : "Usage: mv [source] [destination]";

                // ------------------------------------------------
                // FILE INFORMATION
                // ------------------------------------------------

                case "stat":
                    return args.Count == 1
                        ? _librarian.Stat(args[0])
                        : "Usage: stat [path]";

                case "basename":
                    return ExecuteBasename(args);

                case "dirname":
                    return ExecuteDirname(args);

                // ------------------------------------------------
                // TEXT UTILITIES
                // ------------------------------------------------

                case "grep":
                    return ExecuteGrep(args);

                case "head":
                    return ExecuteHeadTail(args, false);

                case "tail":
                    return ExecuteHeadTail(args, true);

                case "wc":
                    return ExecuteWc(args);

                case "test":
                    if (args.Count != 0)
                        return "Usage: test";

                    // Treat test mode as a terminal-control command: any later
                    // semicolon-separated statements are intentionally skipped,
                    // but this statement's response is still collected normally.
                    exitRequested = true;
                    RecordEvent(nameof(TestModeRequested), "User entered the test command.");
                    TestModeRequested?.Invoke();
                    return "Entering test diagnostics mode...";

                default:
                    return $"{command}: command not found.";
            }
        }

        private static string ExecuteFeatureToggle(
            List<string> args,
            string featureName,
            bool currentValue,
            Action<bool> setValue)
        {
            if (args.Count == 0 ||
                (args.Count == 1 && args[0].Equals("status", StringComparison.OrdinalIgnoreCase)))
            {
                return $"{featureName}: {(currentValue ? "enabled" : "disabled")}.";
            }

            if (args.Count != 1)
                return $"Usage: {featureName switch
                {
                    "instant search" => "instant-search",
                    _ => "scrollwheel"
                }} on|off|toggle|status";

            bool nextValue;
            if (args[0].Equals("on", StringComparison.OrdinalIgnoreCase) ||
                args[0].Equals("enable", StringComparison.OrdinalIgnoreCase) ||
                args[0].Equals("activate", StringComparison.OrdinalIgnoreCase) ||
                args[0].Equals("activated", StringComparison.OrdinalIgnoreCase))
            {
                nextValue = true;
            }
            else if (args[0].Equals("off", StringComparison.OrdinalIgnoreCase) ||
                     args[0].Equals("disable", StringComparison.OrdinalIgnoreCase) ||
                     args[0].Equals("deactivate", StringComparison.OrdinalIgnoreCase) ||
                     args[0].Equals("deactivated", StringComparison.OrdinalIgnoreCase))
            {
                nextValue = false;
            }
            else if (args[0].Equals("toggle", StringComparison.OrdinalIgnoreCase))
            {
                nextValue = !currentValue;
            }
            else
            {
                return "Expected on/activate, off/deactivate, toggle, or status.";
            }

            setValue(nextValue);
            return $"{featureName}: {(nextValue ? "enabled" : "disabled")}.";
        }

        private string ExecuteAlias(List<string> args)
        {
            if (AdminPrivilegeCheck?.Invoke() != true)
                return "Permission denied: alias changes require verified administrator privilege.";

            if (args.Count == 0)
                return "Usage: alias this <four-letter-alias> | alias <four-letter-alias> | alias remove <four-letter-alias>";

            if (args[0].Equals("remove", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Count != 2)
                    return "Usage: alias remove <four-letter-alias>";

                string removeAlias = args[1].Trim().ToLowerInvariant();
                if (!AliasCatalogue.IsValidAlias(removeAlias))
                    return "alias: the alias must contain exactly four lowercase letters.";

                int? existingReference = AliasReferenceLookup?.Invoke(removeAlias);
                if (!existingReference.HasValue)
                    return $"alias: '{removeAlias}' does not exist.";

                _pendingAliasChange = new PendingAliasChange(removeAlias, existingReference.Value, true);
                // Do not allow a semicolon-chained `y` to answer the prompt in
                // the same terminal submission.
                exitRequested = true;
                return $"Remove alias '{removeAlias}' from {FormatVerseReference(existingReference.Value)}? [y/n]";
            }

            string alias = args.Count == 2 && args[0].Equals("this", StringComparison.OrdinalIgnoreCase)
                ? args[1].Trim().ToLowerInvariant()
                : args.Count == 1
                    ? args[0].Trim().ToLowerInvariant()
                    : string.Empty;

            if (!AliasCatalogue.IsValidAlias(alias))
                return "Usage: alias this <four-letter-alias> (or alias <four-letter-alias>)";

            if (CurrentVerseReferenceProvider == null || AliasAssignmentHandler == null ||
                AliasReferenceLookup == null || VerseReferenceFormatter == null)
            {
                return "alias: Bible alias editing is unavailable in this terminal session.";
            }

            int targetReference = CurrentVerseReferenceProvider();
            int? previousReference = AliasReferenceLookup(alias);
            if (previousReference == targetReference)
                return $"alias: '{alias}' already points to {FormatVerseReference(targetReference)}.";

            string targetAlias = AliasForVerseLookup?.Invoke(targetReference) ?? string.Empty;
            _pendingAliasChange = new PendingAliasChange(alias, targetReference, false);
            // Confirmation must be a separate terminal submission.
            exitRequested = true;

            string prompt = previousReference.HasValue
                ? $"Alias '{alias}' currently points to {FormatVerseReference(previousReference.Value)}. Replace it with {FormatVerseReference(targetReference)}?"
                : $"Add alias '{alias}' for {FormatVerseReference(targetReference)}?";

            if (!string.IsNullOrWhiteSpace(targetAlias) &&
                !string.Equals(targetAlias, alias, StringComparison.OrdinalIgnoreCase))
            {
                prompt += $" This also replaces the current verse's alias '{targetAlias}'.";
            }

            return prompt + " [y/n]";
        }

        private string HandlePendingAliasConfirmation(List<Token> tokens)
        {
            if (tokens.Count != 1 || tokens[0].Type != TokenType.Word)
                return "Please answer y or n to confirm the pending alias operation.";

            string answer = tokens[0].Value.ToLowerInvariant();
            if (answer is "n" or "no")
            {
                _pendingAliasChange = null;
                return "alias: operation cancelled.";
            }

            if (answer is not ("y" or "yes"))
                return "Please answer y or n to confirm the pending alias operation.";

            if (AdminPrivilegeCheck?.Invoke() != true)
            {
                _pendingAliasChange = null;
                return "Permission denied: administrator privilege is no longer active.";
            }

            PendingAliasChange pending = _pendingAliasChange
                ?? throw new InvalidOperationException("No alias operation is pending.");
            _pendingAliasChange = null;

            if (pending.IsRemoval)
            {
                if (AliasRemovalHandler == null)
                    return "alias: removal is unavailable in this terminal session.";

                AliasRemovalHandler(pending.Alias);
                return $"alias: removed '{pending.Alias}'.";
            }

            if (AliasAssignmentHandler == null)
                return "alias: assignment is unavailable in this terminal session.";

            AliasAssignmentHandler(pending.Alias, pending.TargetReference);
            return $"alias: '{pending.Alias}' now points to {FormatVerseReference(pending.TargetReference)}.";
        }

        private string FormatVerseReference(int encodedReference) =>
            VerseReferenceFormatter?.Invoke(encodedReference) ?? encodedReference.ToString();

        public static string GetNeofetchMessage() => string.Join(
            Environment.NewLine,
            "Welcome to the NavigationShurely Admin Terminal.",
            "Please note that using this terminal may break the app.",
            "",
            "If the app crashes, press Windows Key + R, enter:",
            "%localappdata%\\navigationshurely",
            "Then delete settings.json to restore a clean default settings file.",
            "",
            "Use / rather than \\ in virtual terminal directory paths.",
            "",
            @" /\_/\",
            "( o.o )",
            " > ^ <",
            "",
            "Have a great rest of your day :)" );

        // ----------------------------------------------------
        // LS
        // ----------------------------------------------------

        // ----------------------------------------------------
        // CUSTOM DESIGNS / IMAGES
        // ----------------------------------------------------

        private string ExecuteDesign(List<string> args)
        {
            if (args.Count == 0)
                return DesignUsage();

            string action = args[0].ToLowerInvariant();
            Profile profile = _librarian.CurrentProfile;

            switch (action)
            {
                case "list":
                    if (args.Count != 1) return "Usage: design list";
                    return profile.Designs.Count == 0
                        ? "No custom designs in this profile."
                        : string.Join(Environment.NewLine, profile.Designs
                            .OrderBy(item => item.ZIndex)
                            .Select(item =>
                                $"{item.Name}  {item.Kind}  ({item.Left:0.##},{item.Top:0.##})  " +
                                $"{item.Width:0.##}x{item.Height:0.##}  z={item.ZIndex}"));

                case "add":
                    if (args.Count != 3 && args.Count != 4)
                        return "Usage: design add <name> <type> [text]";
                    if (!TryParseDesignKind(args[2], out DesignKind kind))
                        return $"design: unsupported type '{args[2]}'. Use: {DesignKindsText()}";
                    if (profile.FindDesign(args[1]) != null)
                        return $"design: '{args[1]}' already exists.";
                    DesignElement created = new(args[1], kind);
                    if (args.Count == 4) created.Text = args[3];
                    string addResult = profile.AddDesign(created);
                    return string.IsNullOrEmpty(addResult)
                        ? $"design: created {kind} '{created.Name}'."
                        : addResult;

                case "duplicate":
                    if (args.Count != 3)
                        return "Usage: design duplicate <existing-name> <new-name>";
                    DesignElement? original = profile.FindDesign(args[1]);
                    if (original == null)
                        return $"design: '{args[1]}' does not exist.";
                    DesignElement duplicate = original.Clone(args[2]);
                    string duplicateResult = profile.AddDesign(duplicate);
                    return string.IsNullOrEmpty(duplicateResult)
                        ? $"design: duplicated '{original.Name}' as '{duplicate.Name}'."
                        : duplicateResult;

                case "remove":
                    if (args.Count != 2)
                        return "Usage: design remove <name>";
                    if (!profile.RemoveDesign(args[1], out DesignElement? removed))
                        return $"design: '{args[1]}' does not exist.";
                    if (removed!.Kind == DesignKind.Image)
                        DesignAssetStore.DeleteIfUnused(removed.ImagePath,
                            _librarian.Children.OfType<Profile>());
                    return $"design: removed '{removed.Name}'.";

                case "set":
                    if (args.Count != 4)
                        return "Usage: design set <name> <property> <value>";
                    DesignElement? element = profile.FindDesign(args[1]);
                    if (element == null)
                        return $"design: '{args[1]}' does not exist.";
                    try
                    {
                        SetDesignProperty(element, args[2], args[3]);
                        return $"design: {element.Name}.{args[2]} updated.";
                    }
                    catch (Exception ex) when (ex is ArgumentException || ex is FormatException ||
                                               ex is InvalidOperationException || ex is OverflowException)
                    {
                        return $"design: {ex.Message}";
                    }

                case "image":
                    return ExecuteDesignImage(args.Skip(1).ToList());

                default:
                    return DesignUsage();
            }
        }

        private string ExecuteDesignImage(List<string> args)
        {
            if (args.Count == 0)
                return "Usage: design image import|paste|cycle|background|remove ...";

            string action = args[0].ToLowerInvariant();
            Profile profile = _librarian.CurrentProfile;

            switch (action)
            {
                case "import":
                case "add":
                    if (args.Count != 3)
                        return "Usage: design image import <name> <image-file-path>";
                    string? nameError = ValidateImageDesignName(profile, args[1]);
                    if (nameError != null) return nameError;
                    string? importedPath = null;
                    try
                    {
                        importedPath = DesignAssetStore.ImportFile(args[2], args[1]);
                        string result = SetImageDesign(profile, args[1], importedPath);
                        if (!profile.Designs.Any(item => string.Equals(item.ImagePath, importedPath, StringComparison.OrdinalIgnoreCase)))
                            DesignAssetStore.DeleteIfUnused(importedPath,
                                _librarian.Children.OfType<Profile>());
                        return result;
                    }
                    catch (Exception ex) when (ex is ArgumentException || ex is IOException ||
                                               ex is NotSupportedException || ex is UnauthorizedAccessException ||
                                               ex is FormatException)
                    {
                        if (importedPath != null)
                            DesignAssetStore.DeleteIfUnused(importedPath,
                                _librarian.Children.OfType<Profile>());
                        return $"design image: {ex.Message}";
                    }

                case "paste":
                    if (args.Count != 2)
                        return "Usage: design image paste <name>";
                    string? pasteNameError = ValidateImageDesignName(profile, args[1]);
                    if (pasteNameError != null) return pasteNameError;
                    string? pastedPath = null;
                    try
                    {
                        pastedPath = ImagePasteRequested?.Invoke(args[1]);
                        if (string.IsNullOrWhiteSpace(pastedPath))
                            return "design image: clipboard does not contain an image or image file.";
                        string result = SetImageDesign(profile, args[1], pastedPath);
                        if (!profile.Designs.Any(item => string.Equals(item.ImagePath, pastedPath, StringComparison.OrdinalIgnoreCase)))
                            DesignAssetStore.DeleteIfUnused(pastedPath,
                                _librarian.Children.OfType<Profile>());
                        return result;
                    }
                    catch (Exception ex)
                    {
                        if (!string.IsNullOrWhiteSpace(pastedPath))
                            DesignAssetStore.DeleteIfUnused(pastedPath,
                                _librarian.Children.OfType<Profile>());
                        return $"design image: paste failed: {ex.Message}";
                    }

                case "cycle":
                    if (args.Count != 3 || !TryParseBoolean(args[2], out bool include))
                        return "Usage: design image cycle <name> <on|off>";
                    DesignElement? cycleImage = profile.FindDesign(args[1]);
                    if (cycleImage == null || cycleImage.Kind != DesignKind.Image)
                        return $"design image: '{args[1]}' is not an imported image design.";
                    cycleImage.IncludeInBackgroundCycle = include;
                    return $"design image: '{cycleImage.Name}' background-cycle inclusion {(include ? "enabled" : "disabled")}.";

                case "background":
                    if (args.Count != 2)
                        return "Usage: design image background <name>";
                    DesignElement? background = profile.FindDesign(args[1]);
                    if (background == null || background.Kind != DesignKind.Image ||
                        string.IsNullOrWhiteSpace(background.ImagePath) || !File.Exists(background.ImagePath))
                        return $"design image: '{args[1]}' is not a usable imported image.";
                    if (SetBackgroundRequested == null)
                        return "design image: background selection is unavailable.";
                    try
                    {
                        SetBackgroundRequested.Invoke(background.ImagePath);
                        return $"design image: '{background.Name}' is now the application background.";
                    }
                    catch (Exception ex)
                    {
                        return $"design image: could not set the background: {ex.Message}";
                    }

                case "remove":
                    if (args.Count != 2)
                        return "Usage: design image remove <name>";
                    DesignElement? imageToRemove = profile.FindDesign(args[1]);
                    if (imageToRemove == null || imageToRemove.Kind != DesignKind.Image)
                        return $"design image: '{args[1]}' is not an image design.";
                    profile.RemoveDesign(args[1], out DesignElement? removed);
                    DesignAssetStore.DeleteIfUnused(removed!.ImagePath,
                        _librarian.Children.OfType<Profile>());
                    return $"design image: removed '{removed.Name}'.";

                case "background-import":
                    if (args.Count != 2)
                        return "Usage: design image background-import <image-file-path>";

                    if (SetBackgroundRequested == null)
                        return "design image: background selection is unavailable.";

                    string? importedBackground = null;

                    try
                    {
                        importedBackground = DesignAssetStore.ImportFile(
                            args[1],
                            $"{profile.Name}_background");

                        SetBackgroundRequested.Invoke(importedBackground);

                        // Background-only imports are referenced by the profile,
                        // not by a DesignElement. This also removes old duplicate
                        // copies left by previous imports when nothing else uses them.
                        DesignAssetStore.CleanupUnusedAssets(_librarian.Children.OfType<Profile>());

                        return "design image: imported and selected as profile background. No design element created.";
                    }
                    catch (Exception ex)
                    {
                        if (!string.IsNullOrWhiteSpace(importedBackground))
                        {
                            DesignAssetStore.DeleteIfUnused(
                                importedBackground,
                                _librarian.Children.OfType<Profile>());
                        }

                        return $"design image: background import failed: {ex.Message}";
                    }

                default:
                    return "Usage: design image import|paste|cycle|background|remove ...";
            }
        }

        private static string? ValidateImageDesignName(Profile profile, string name)
        {
            DesignElement? existingDesign = profile.FindDesign(name);
            if (existingDesign != null)
                return existingDesign.Kind == DesignKind.Image
                    ? null
                    : $"design image: '{name}' already exists and is not an image.";

            bool occupied = profile.Children.Any(item =>
                string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(item.Title, name, StringComparison.OrdinalIgnoreCase));
            return occupied ? $"design image: '{name}' is already used by another profile item." : null;
        }

        private string SetImageDesign(Profile profile, string name, string path)
        {
            DesignElement? existing = profile.FindDesign(name);
            if (existing != null && existing.Kind != DesignKind.Image)
                return $"design image: '{name}' already exists and is not an image.";

            if (existing == null)
            {
                existing = new DesignElement(name, DesignKind.Image);
                existing.ImagePath = path;
                string result = profile.AddDesign(existing);
                return string.IsNullOrEmpty(result)
                    ? $"design image: imported '{name}'. Use 'design set' to position and style it."
                    : result;
            }

            string oldPath = existing.ImagePath;
            bool wasSelectedBackground = string.Equals(
                profile.BackgroundImagePath,
                oldPath,
                StringComparison.OrdinalIgnoreCase);

            existing.ImagePath = path;
            if (wasSelectedBackground)
                SetBackgroundRequested?.Invoke(path);

            DesignAssetStore.DeleteIfUnused(oldPath,
                _librarian.Children.OfType<Profile>());
            return $"design image: updated '{name}'.";
        }

        private static void SetDesignProperty(DesignElement element, string property, string value)
        {
            switch (property.ToLowerInvariant())
            {
                case "x": case "left": element.Left = ParseFiniteDouble(value, property); break;
                case "y": case "top": element.Top = ParseFiniteDouble(value, property); break;
                case "width": element.Width = ParseFiniteDouble(value, property); break;
                case "height": element.Height = ParseFiniteDouble(value, property); break;
                case "z": case "zindex": element.ZIndex = ParseInteger(value, property); break;
                case "text": element.Text = value; break;
                case "foreground": case "fg": element.Foreground = value; break;
                case "background": case "fill": element.Background = value; break;
                case "border": case "stroke": element.Border = value; break;
                case "borderthickness": case "stroke-width": element.BorderThickness = ParseFiniteDouble(value, property); break;
                case "corner": case "cornerradius": element.CornerRadius = ParseFiniteDouble(value, property); break;
                case "fontsize": element.FontSize = ParseFiniteDouble(value, property); break;
                case "opacity": element.Opacity = ParseFiniteDouble(value, property); break;
                case "shadowcolor": element.ShadowColor = value; break;
                case "shadowblur": element.ShadowBlur = ParseFiniteDouble(value, property); break;
                case "shadowdepth": element.ShadowDepth = ParseFiniteDouble(value, property); break;
                case "value": element.Value = ParseFiniteDouble(value, property); break;
                case "cycle":
                    if (!TryParseBoolean(value, out bool cycle)) throw new FormatException("Use 'on' or 'off' for cycle.");
                    element.IncludeInBackgroundCycle = cycle;
                    break;
                default:
                    throw new ArgumentException(
                        "Properties: x, y, width, height, zindex, text, foreground, background, border, " +
                        "borderthickness, corner, fontsize, opacity, shadowcolor, shadowblur, shadowdepth, value, cycle.");
            }
        }

        private static bool TryParseDesignKind(string value, out DesignKind kind)
        {
            string normalized = value.Replace("-", string.Empty).Replace("_", string.Empty);
            if (normalized.Equals("textblock", StringComparison.OrdinalIgnoreCase)) normalized = "Text";
            if (normalized.Equals("scroll", StringComparison.OrdinalIgnoreCase) ||
                normalized.Equals("scrollviewer", StringComparison.OrdinalIgnoreCase)) normalized = "ScrollView";
            if (normalized.Equals("ellipse", StringComparison.OrdinalIgnoreCase)) normalized = "Circle";
            if (normalized.Equals("imageview", StringComparison.OrdinalIgnoreCase)) normalized = "Image";
            if (normalized.Equals("tri", StringComparison.OrdinalIgnoreCase)) normalized = "Triangle";
            if (normalized.Equals("dropdown", StringComparison.OrdinalIgnoreCase)) normalized = "ComboBox";
            if (normalized.Equals("list", StringComparison.OrdinalIgnoreCase)) normalized = "ListBox";
            return Enum.TryParse(normalized, true, out kind) && Enum.IsDefined(typeof(DesignKind), kind);
        }

        private static string DesignKindsText() =>
            "rectangle, circle/ellipse, triangle, diamond, line, text/textblock, border, scrollview, image, button, textbox, checkbox, radiobutton, label, listbox, combobox, groupbox, progressbar, slider, panel";

        private static string DesignUsage() =>
            "Usage: design list | add <name> <type> [text] | duplicate <name> <new-name> | " +
            "remove <name> | set <name> <property> <value> | image <operation>";

        // ----------------------------------------------------
        // NAVIGATION ANIMATION RULES
        // ----------------------------------------------------

        private string ExecuteAnimate(List<string> args)
        {
            Profile profile = _librarian.CurrentProfile;
            if (args.Count == 0 || args[0].Equals("list", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Count > 1) return "Usage: animate list";
                return profile.AnimationRules.Count == 0
                    ? "No navigation animations configured."
                    : string.Join(Environment.NewLine, profile.AnimationRules.Select(rule =>
                        $"{rule.Target} on {rule.Trigger} -> {rule.Effect} ({rule.DurationMs}ms)"));
            }

            string action = args[0].ToLowerInvariant();
            if (action == "remove" || action == "clear")
            {
                if (args.Count is not (2 or 3))
                    return "Usage: animate remove <target> [trigger]";
                bool removed = profile.RemoveAnimationRule(args[1], args.Count == 3 ? args[2] : null);
                return removed ? "animate: rule(s) removed." : "animate: no matching rule was found.";
            }

            if (action != "add" || args.Count is not (4 or 5))
                return "Usage: animate add <target|all> <trigger|all> <fade|pulse|zoom|slide-left|slide-right|bounce|rotate> [duration-ms]";

            string target = args[1];
            string trigger = args[2].ToLowerInvariant();
            string effect = args[3].ToLowerInvariant();

            bool validTarget = target.Equals("all", StringComparison.OrdinalIgnoreCase) ||
                               profile.FindDesign(target) != null || IsBuiltInAnimationTarget(target);
            if (!validTarget)
                return $"animate: target '{target}' is not a built-in control or named custom design.";

            bool validTrigger = trigger == "all" ||
                Enum.GetNames(typeof(State)).Any(name => name.Equals(trigger, StringComparison.OrdinalIgnoreCase));
            if (!validTrigger)
                return "animate: trigger must be all, b, c, v, s, query, filter or choice.";

            if (effect is not ("fade" or "pulse" or "zoom" or "slide-left" or "slide-right" or "bounce" or "rotate"))
                return "animate: effects are fade, pulse, zoom, slide-left, slide-right, bounce and rotate.";

            int duration = 350;
            if (args.Count == 5 && (!int.TryParse(args[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out duration) || duration < 50 || duration > 10000))
                return "animate: duration must be an integer from 50 to 10000 milliseconds.";

            profile.SetAnimationRule(new AnimationRule(target, trigger, effect, duration));
            return $"animate: {target} will {effect} after {trigger} navigation commands ({duration}ms).";
        }

        private static bool IsBuiltInAnimationTarget(string value)
        {
            string[] names =
            {
                "titlebox", "translationbox", "versebox", "frequencybox", "aliasbox",
                "modebox", "rightlist", "bottomlist", "guidedhud", "guidedsearchbox", "bufferbox"
            };
            return names.Contains(value, StringComparer.OrdinalIgnoreCase);
        }

        private static int ParseInteger(string value, string property)
        {
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result))
                throw new FormatException($"'{value}' is not a valid integer for {property}.");
            return result;
        }

        private static double ParseFiniteDouble(string value, string property)
        {
            if (!TryParseFiniteDouble(value, out double result))
                throw new FormatException($"'{value}' is not a valid finite number for {property}.");
            return result;
        }

        private static bool TryParseBoolean(string value, out bool result)
        {
            if (value.Equals("on", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("true", StringComparison.OrdinalIgnoreCase) || value == "1")
            { result = true; return true; }
            if (value.Equals("off", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("false", StringComparison.OrdinalIgnoreCase) || value == "0")
            { result = false; return true; }
            result = false;
            return false;
        }

        // ----------------------------------------------------
        // CONTROL POSITIONING
        // ----------------------------------------------------

        private string ExecuteReset(List<string> args)
        {
            if (args.Count == 0)
                return _librarian.ResetProfile();

            if (args.Count == 1 && string.Equals(
                args[0], "--all", StringComparison.OrdinalIgnoreCase))
            {
                return _librarian.ResetFileSystem();
            }

            if (args.Count == 1 && !args[0].StartsWith("-", StringComparison.Ordinal))
                return _librarian.ResetProfile(args[0]);

            return "Usage: reset [profile_name] | reset --all";
        }

        private string ExecuteColour(List<string> args)
        {
            const string usage =
                "Usage: colour <control> [--foreground <colour>] [--background <colour>] " +
                "[--border <colour>] [--accent <colour>]";

            if (args.Count < 3)
                return usage;

            if (!TryParseControl(args[0], out Controls control))
                return $"colour: '{args[0]}' is not a recognised control.";

            string? foreground = null;
            string? background = null;
            string? border = null;
            string? accent = null;

            for (int i = 1; i < args.Count; i++)
            {
                string option = args[i].ToLowerInvariant();

                if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    return $"colour: missing value for '{args[i]}'.";

                string value = args[++i];
                string? existing;
                switch (option)
                {
                    case "--foreground":
                        existing = foreground;
                        if (existing != null)
                            return "colour: '--foreground' was supplied more than once.";
                        foreground = value;
                        break;

                    case "--background":
                        existing = background;
                        if (existing != null)
                            return "colour: '--background' was supplied more than once.";
                        background = value;
                        break;

                    case "--border":
                    case "--borderbrush":
                        existing = border;
                        if (existing != null)
                            return "colour: '--border' was supplied more than once.";
                        border = value;
                        break;

                    case "--accent":
                        existing = accent;
                        if (existing != null)
                            return "colour: '--accent' was supplied more than once.";
                        accent = value;
                        break;

                    default:
                        return $"colour: unknown option '{args[i - 1]}'.";
                }
            }

            try
            {
                Config config = _librarian.CurrentProfile.GetControlConfig(control);
                config.SetColours(foreground, background, border, accent);
            }
            catch (Exception ex) when (
                ex is ArgumentException ||
                ex is FormatException ||
                ex is InvalidOperationException)
            {
                return $"colour: {ex.Message}";
            }

            return $"colour: {control} colours updated.";
        }

        private string ExecutePosition(
            List<string> args,
            bool relative)
        {
            string commandName = relative ? "shift" : "pstn";

            string usage = relative
                ? "Usage: shift <control> [--dx <deltaX>] [--dy <deltaY>]"
                : "Usage: pstn <control> [--x <left>] [--y <top>]";

            if (args.Count < 3)
                return usage;

            if (!TryParseControl(args[0], out Controls control))
            {
                return
                    $"{commandName}: '{args[0]}' is not a recognised control.";
            }

            string horizontalOption = relative ? "--dx" : "--x";
            string verticalOption = relative ? "--dy" : "--y";

            double? horizontal = null;
            double? vertical = null;

            // Parse and validate all arguments before making any changes.
            for (int i = 1; i < args.Count; i++)
            {
                string option = args[i];

                bool isHorizontal = string.Equals(
                    option,
                    horizontalOption,
                    StringComparison.Ordinal);

                bool isVertical = string.Equals(
                    option,
                    verticalOption,
                    StringComparison.Ordinal);

                if (!isHorizontal && !isVertical)
                {
                    return
                        $"{commandName}: unknown option '{option}'.";
                }

                if (isHorizontal && horizontal.HasValue)
                {
                    return
                        $"{commandName}: option '{option}' was supplied more than once.";
                }

                if (isVertical && vertical.HasValue)
                {
                    return
                        $"{commandName}: option '{option}' was supplied more than once.";
                }

                if (i + 1 >= args.Count ||
                    args[i + 1].StartsWith(
                        "--",
                        StringComparison.Ordinal))
                {
                    return
                        $"{commandName}: missing value for '{option}'.";
                }

                string rawValue = args[++i];

                if (!TryParseFiniteDouble(rawValue, out double value))
                {
                    return
                        $"{commandName}: '{rawValue}' is not a valid finite coordinate.";
                }

                if (isHorizontal)
                    horizontal = value;
                else
                    vertical = value;
            }

            // At least one coordinate must have been provided.
            if (!horizontal.HasValue && !vertical.HasValue)
                return usage;

            // No configuration has been modified before this point.
            try
            {
                if (relative)
                {
                    _shiftManager.Shift(
                        control,
                        horizontal,
                        vertical);
                }
                else
                {
                    _shiftManager.SetPosition(
                        control,
                        horizontal,
                        vertical);
                }
            }
            catch (Exception ex) when (
                ex is ArgumentException ||
                ex is InvalidOperationException)
            {
                return $"{commandName}: {ex.Message}";
            }

            return string.Empty;
        }

        private static bool TryParseControl(
            string value,
            out Controls control)
        {
            // Match actual enum names rather than allowing numeric enum values.
            string? matchingName = Enum.GetNames(typeof(Controls))
                .FirstOrDefault(name =>
                    string.Equals(
                        name,
                        value,
                        StringComparison.OrdinalIgnoreCase));

            if (matchingName == null)
            {
                control = default;
                return false;
            }

            control = (Controls)Enum.Parse(
                typeof(Controls),
                matchingName);

            return true;
        }

        private static bool TryParseFiniteDouble(
            string value,
            out double result)
        {
            return double.TryParse(
                    value,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out result) &&
                !double.IsNaN(result) &&
                !double.IsInfinity(result);
        }

        private string ExecuteLs(List<string> args)
        {
            bool showHidden = false;
            bool longFormat = false;

            var paths = new List<string>();
            bool optionsEnded = false;

            foreach (string arg in args)
            {
                if (!optionsEnded && arg == "--")
                {
                    optionsEnded = true;
                    continue;
                }

                if (!optionsEnded && arg.StartsWith("--"))
                {
                    switch (arg)
                    {
                        case "--all":
                            showHidden = true;
                            break;

                        case "--long":
                            longFormat = true;
                            break;

                        default:
                            return $"ls: unrecognised option '{arg}'.";
                    }

                    continue;
                }

                if (!optionsEnded && arg.StartsWith("-") && arg.Length > 1)
                {
                    foreach (char flag in arg[1..])
                    {
                        switch (flag)
                        {
                            case 'a':
                                showHidden = true;
                                break;

                            case 'l':
                                longFormat = true;
                                break;

                            default:
                                return $"ls: invalid option '-{flag}'.";
                        }
                    }

                    continue;
                }

                paths.Add(arg);
            }

            if (paths.Count == 0)
                return _librarian.List(".", showHidden, longFormat);

            var output = new List<string>();

            foreach (string path in paths)
            {
                string listing = _librarian.List(
                    path,
                    showHidden,
                    longFormat);

                if (paths.Count > 1)
                    output.Add($"{path}:\n{listing}");
                else
                    output.Add(listing);
            }

            return string.Join(Environment.NewLine, output);
        }

        // ----------------------------------------------------
        // MKDIR
        // ----------------------------------------------------

        private string ExecuteMkdir(List<string> args)
        {
            bool parents = false;
            var paths = new List<string>();

            foreach (string arg in args)
            {
                if (arg == "-p" || arg == "--parents")
                    parents = true;
                else
                    paths.Add(arg);
            }

            if (paths.Count == 0)
                return "Usage: mkdir [-p] [directory]";

            return ExecuteMultiple(
                paths,
                path => _librarian.CreateDirectory(path, parents));
        }

        // ----------------------------------------------------
        // RM
        // ----------------------------------------------------

        private string ExecuteRm(List<string> args)
        {
            bool recursive = false;
            bool force = false;

            var paths = new List<string>();

            foreach (string arg in args)
            {
                if (arg == "--recursive")
                {
                    recursive = true;
                    continue;
                }

                if (arg == "--force")
                {
                    force = true;
                    continue;
                }

                if (arg.StartsWith("-") && arg.Length > 1)
                {
                    foreach (char flag in arg[1..])
                    {
                        switch (flag)
                        {
                            case 'r':
                            case 'R':
                                recursive = true;
                                break;

                            case 'f':
                                force = true;
                                break;

                            default:
                                return $"rm: invalid option '-{flag}'.";
                        }
                    }

                    continue;
                }

                paths.Add(arg);
            }

            if (paths.Count == 0)
                return "Usage: rm [-rf] [path]";

            return ExecuteMultiple(
                paths,
                path => _librarian.Remove(path, recursive, force));
        }

        // ----------------------------------------------------
        // CP
        // ----------------------------------------------------

        private string ExecuteCp(List<string> args)
        {
            bool recursive = false;

            var paths = new List<string>();

            foreach (string arg in args)
            {
                if (arg is "-r" or "-R" or "--recursive")
                {
                    recursive = true;
                    continue;
                }

                paths.Add(arg);
            }

            if (paths.Count != 2)
                return "Usage: cp [-r] [source] [destination]";

            return _librarian.Copy(
                paths[0],
                paths[1],
                recursive);
        }

        // ----------------------------------------------------
        // CAT
        // ----------------------------------------------------

        private string ExecuteCat(List<string> args)
        {
            if (args.Count == 0)
                return "Usage: cat [file]";

            var output = new List<string>();

            foreach (string path in args)
            {
                if (!_librarian.TryReadFile(
                    path,
                    out string content,
                    out string error))
                {
                    output.Add(error);
                    continue;
                }

                output.Add(content);
            }

            return string.Join(Environment.NewLine, output);
        }


        private string ExecuteVim(List<string> args)
        {
            if (args.Count != 1)
                return "Usage: vim [filename]";

            string path = args[0];

            if (!_librarian.TryOpenForEditing(
                path,
                out string content,
                out string error))
            {
                return error;
            }

            if (VimRequested == null)
                return "vim: editor interface is unavailable.";

            RecordEvent(nameof(VimRequested), $"path={path}; initialCharacters={content.Length}");
            VimRequested.Invoke(path, content);

            return string.Empty;
        }

        // ----------------------------------------------------
        // FIND
        // ----------------------------------------------------

        private string ExecuteFind(List<string> args)
        {
            string path = ".";
            string pattern = "*";

            bool pathProvided = false;

            for (int i = 0; i < args.Count; i++)
            {
                if (args[i] is "-name" or "-iname")
                {
                    if (i + 1 >= args.Count)
                        return "find: missing search pattern.";

                    pattern = args[++i];
                }
                else if (args[i].StartsWith("-"))
                {
                    return $"find: unsupported option '{args[i]}'.";
                }
                else if (!pathProvided)
                {
                    path = args[i];
                    pathProvided = true;
                }
                else
                {
                    return "Usage: find [path] [-name pattern]";
                }
            }

            return _librarian.Find(path, pattern);
        }

        // ----------------------------------------------------
        // BASENAME
        // ----------------------------------------------------

        private string ExecuteBasename(List<string> args)
        {
            if (args.Count != 1)
                return "Usage: basename [path]";

            string normalized = args[0].Replace('\\', '/').TrimEnd('/');

            if (normalized.Length == 0)
                return "/";

            return normalized.Split('/').Last();
        }

        // ----------------------------------------------------
        // DIRNAME
        // ----------------------------------------------------

        private string ExecuteDirname(List<string> args)
        {
            if (args.Count != 1)
                return "Usage: dirname [path]";

            string normalized = args[0].Replace('\\', '/').TrimEnd('/');

            if (normalized.Length == 0)
                return "/";

            int separator = normalized.LastIndexOf('/');

            if (separator < 0)
                return ".";

            if (separator == 0)
                return "/";

            return normalized[..separator];
        }

        // ----------------------------------------------------
        // GREP
        // ----------------------------------------------------

        private string ExecuteGrep(List<string> args)
        {
            bool ignoreCase = false;
            bool showLineNumbers = false;

            int index = 0;

            while (index < args.Count && args[index].StartsWith("-"))
            {
                string option = args[index++];

                if (option == "--")
                    break;

                foreach (char flag in option[1..])
                {
                    switch (flag)
                    {
                        case 'i':
                            ignoreCase = true;
                            break;

                        case 'n':
                            showLineNumbers = true;
                            break;

                        default:
                            return $"grep: invalid option '-{flag}'.";
                    }
                }
            }

            if (args.Count - index < 2)
                return "Usage: grep [-in] [pattern] [file]";

            string pattern = args[index++];

            var output = new List<string>();

            foreach (string path in args.Skip(index))
            {
                if (!_librarian.TryReadFile(
                    path,
                    out string content,
                    out string error))
                {
                    output.Add(error);
                    continue;
                }

                string[] lines = content.Split('\n');

                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].TrimEnd('\r');

                    StringComparison comparison = ignoreCase
                        ? StringComparison.OrdinalIgnoreCase
                        : StringComparison.Ordinal;

                    if (line.Contains(pattern, comparison))
                    {
                        string prefix = showLineNumbers
                            ? $"{i + 1}:"
                            : string.Empty;

                        output.Add(prefix + line);
                    }
                }
            }

            return string.Join(Environment.NewLine, output);
        }

        // ----------------------------------------------------
        // HEAD AND TAIL
        // ----------------------------------------------------

        private string ExecuteHeadTail(
            List<string> args,
            bool takeLast)
        {
            int count = 10;
            string? path = null;

            for (int i = 0; i < args.Count; i++)
            {
                if (args[i] is "-n" or "--lines")
                {
                    if (++i >= args.Count ||
                        !int.TryParse(args[i], out count) ||
                        count < 0)
                    {
                        return "Invalid line count.";
                    }
                }
                else if (args[i].StartsWith("-") &&
                         int.TryParse(args[i][1..], out int shortCount))
                {
                    if (shortCount < 0)
                        return "Invalid line count.";

                    count = shortCount;
                }
                else if (path == null)
                {
                    path = args[i];
                }
                else
                {
                    return "Only one filename is supported.";
                }
            }

            if (path == null)
                return takeLast
                    ? "Usage: tail [-n number] [file]"
                    : "Usage: head [-n number] [file]";

            if (!_librarian.TryReadFile(
                path,
                out string content,
                out string error))
            {
                return error;
            }

            string[] lines = content.Split('\n');

            if (lines.Length > 0 && lines[^1].Length == 0)
                lines = lines[..^1];

            IEnumerable<string> selected = takeLast
                ? lines.TakeLast(count)
                : lines.Take(count);

            return string.Join(Environment.NewLine, selected)
                .Replace("\r", "");
        }

        // ----------------------------------------------------
        // WC
        // ----------------------------------------------------

        private string ExecuteWc(List<string> args)
        {
            bool showLines = false;
            bool showWords = false;
            bool showCharacters = false;

            var paths = new List<string>();

            foreach (string arg in args)
            {
                if (arg.StartsWith("-") && arg.Length > 1)
                {
                    foreach (char flag in arg[1..])
                    {
                        switch (flag)
                        {
                            case 'l':
                                showLines = true;
                                break;

                            case 'w':
                                showWords = true;
                                break;

                            case 'c':
                            case 'm':
                                showCharacters = true;
                                break;

                            default:
                                return $"wc: invalid option '-{flag}'.";
                        }
                    }
                }
                else
                {
                    paths.Add(arg);
                }
            }

            if (paths.Count == 0)
                return "Usage: wc [-lwm] [file]";

            if (!showLines && !showWords && !showCharacters)
            {
                showLines = true;
                showWords = true;
                showCharacters = true;
            }

            var output = new List<string>();

            foreach (string path in paths)
            {
                if (!_librarian.TryReadFile(
                    path,
                    out string content,
                    out string error))
                {
                    output.Add(error);
                    continue;
                }

                int lines = content.Count(c => c == '\n');

                if (content.Length > 0 && !content.EndsWith("\n"))
                    lines++;

                int words = Regex.Matches(content, @"\S+").Count;
                int characters = content.Length;

                var values = new List<string>();

                if (showLines)
                    values.Add(lines.ToString());

                if (showWords)
                    values.Add(words.ToString());

                if (showCharacters)
                    values.Add(characters.ToString());

                values.Add(path);

                output.Add(string.Join("\t", values));
            }

            return string.Join(Environment.NewLine, output);
        }

        // ----------------------------------------------------
        // MULTIPLE PATHS
        // ----------------------------------------------------

        private static string ExecuteMultiple(
            IEnumerable<string> paths,
            Func<string, string> operation)
        {
            var errors = new List<string>();

            foreach (string path in paths)
            {
                string response = operation(path);

                if (!string.IsNullOrWhiteSpace(response))
                    errors.Add(response);
            }

            return string.Join(Environment.NewLine, errors);
        }

        // ----------------------------------------------------
        // HELP AND MANUAL
        // ----------------------------------------------------

        private string GetHelp(List<string> args)
        {
            if (args.Count == 1)
                return GetManual(args);

            return
                "NavigationShurely Terminal\n\n" +

                "Navigation:\n" +
                "  pwd                 Print working directory\n" +
                "  ls [-la] [path]     List directory contents\n" +
                "  cd [path]           Change directory\n" +
                "  tree [path]         Display directory tree\n" +
                "  find [path] -name X Search for an item\n\n" +

                "Files and directories:\n" +
                "  mkdir [-p] path     Create directory\n" +
                "  rmdir path          Remove empty directory\n" +
                "  touch file          Create file\n" +
                "  cat file            Display file contents\n" +
                "  rm [-rf] path       Remove file/directory\n" +
                "  cp [-r] src dest    Copy file/directory\n" +
                "  mv src dest         Move or rename item\n" +
                "  stat path           Display item information\n\n" +

                "Text utilities:\n" +
                "  echo text           Print text\n" +
                "  grep [-in] p file   Search file contents\n" +
                "  head [-n N] file    Display first lines\n" +
                "  tail [-n N] file    Display last lines\n" +
                "  wc [-lwm] file      Count lines, words, characters\n\n" +
                "  vim file            Edit file using Vim-style commands\n" +

                "Profiles:\n" +
                "  profiles            List profiles\n" +
                "  mkprofile name      Create profile\n" +
                "  useprofile name     Select active profile\n" +
                "  reset [name]        Reset active or named profile\n" +
                "  reset --all         Restore the entire virtual filesystem\n\n" +

                "Control appearance and positioning:\n" +
"  colour control [colour options] Change profile-backed colours\n" +
"  pstn control [--x L] [--y T] Set absolute position\n" +
"  shift control [--dx X] [--dy Y] Move relative to current position\n\n" +
                "Custom designs and images:\n" +
"  design list                                      List custom visuals\n" +
"  design add name type [text]                    Create a visual\n" +
"  design duplicate name new-name                Duplicate a visual\n" +
"  design set name property value                Style or position a visual\n" +
"  design remove name                             Remove a visual\n" +
"  design image import name path                  Import an image file\n" +
"  design image paste name                        Paste an image from clipboard\n" +
"  design image cycle name on|off                 Include image in background cycle\n" +
"  design image background name                   Use image as app background\n" +
"  animate add target trigger effect [duration]   Animate after navigation\n" +
"  animate list | remove target [trigger]         Manage animation rules\n\n" +

                "Elevated layout editing:\n" +
"  freemove            Enter interactive layout editing\n\n" +

                "Bible and navigation features:\n" +
"  instant-search on|off|toggle|status  Search as query text changes\n" +
"  scrollwheel on|off|toggle|status     Toggle wheel-based Bible navigation\n" +
"  alias this <code>                   Assign a four-letter alias to the current verse\n" +
"  alias remove <code>                 Remove an alias after confirmation\n" +
"  neofetch                            Show terminal safety notes\n\n" +

                "Other:\n" +
                "  history             Display command history\n" +
                "  whoami              Display current user\n" +
                "  passwd              Set/change the hidden revocation password\n" +
                "  translate list      List installed Bible translations (verified admin only)\n" +
                "  translate add PATH  Import one Bible database or a legacy Bibles folder\n" +
                "  translate add-all PATH  Import every .db3 in a legacy app/Bibles folder\n" +
                "  translate use ID    Select an installed translation\n" +
                "  translate info ID   Show translation details and coverage\n" +
                "  translate remove ID Remove an imported translation\n" +
                "  man translate       Show translation-management help\n" +
                "  sudo -k             Revoke this account's saved admin access\n" +
                "  clear               Clear terminal\n" +
                "  help                Display this manual\n" +
                "  man command         Display command information\n" +
                "  exit                Exit terminal\n\n" +

                "Special syntax:\n" +
                "  ~                   Active profile directory\n" +
                "  /                   Filesystem root\n" +
                "  .                   Current directory\n" +
                "  ..                  Parent directory\n" +
                "  ;                   Separate commands\n" +
                "  >                   Write command output to file\n" +
                "  >>                  Append command output to file\n";
        }

        private string GetManual(List<string> args)
        {
            if (args.Count != 1)
                return GetHelp(new List<string>());

            string command = args[0].ToLowerInvariant();

            return command switch
            {
                "cd" => "cd [directory]\nChanges the current working directory. Without an argument, changes to the active profile.",

                "translate" => TranslationCommandService.HelpTextForManual,

                "ls" => "ls [-la] [path]\nLists directory contents. -a includes hidden items. -l uses long format.",

                "mkdir" => "mkdir [-p] [directory]\nCreates a directory. -p creates missing parent directories.",

                "rm" => "rm [-rf] [path]\nRemoves files. -r allows recursive directory removal. -f ignores missing paths.",

                "cp" => "cp [-r] [source] [destination]\nCopies files. -r enables directory copying.",

                "mv" => "mv [source] [destination]\nMoves or renames files and directories.",

                "touch" => "touch [file]\nCreates an empty text file.",

                "vim" =>
                "vim [filename]\n" +
                "Opens an existing file or a new temporary buffer.\n\n" +
                "Modes:\n" +
                "  Normal       Navigate and manipulate text.\n" +
                "  Insert       Insert or remove text.\n" +
                "  Command      Execute editor commands.\n\n" +
                "Normal mode:\n" +
                "  h j k l      Move left, down, up and right.\n" +
                "  w b e        Word motions.\n" +
                "  0 ^ $        Line motions.\n" +
                "  gg G         First and last line.\n" +
                "  d c y        Delete, change and yank.\n" +
                "  iw aw        Inner and around word.\n" +
                "  i I a A      Insert and append.\n" +
                "  o O          Open a line below or above.\n" +
                "  x p P        Delete and paste.\n" +
                "  u Ctrl+R     Undo and redo.\n\n" +
                "Colon commands:\n" +
                "  :w           Save.\n" +
                "  :wq          Save and quit.\n" +
                "  :q           Quit if there are no unsaved changes.\n" +
                "  :q!          Quit without saving.",


                "pstn" =>
                "pstn <control> [--x <left>] [--y <top>]\n" +
                "Sets the absolute position of a control in the active profile.\n" +
                "Use --x to set Left and --y to set Top.\n" +
                "At least one coordinate is required. Unspecified coordinates remain unchanged.",

                "shift" =>
                    "shift <control> [--dx <deltaX>] [--dy <deltaY>]\n" +
                    "Moves a control relative to its current position in the active profile.\n" +
                    "Positive dx moves right. Positive dy moves down.\n" +
                    "At least one shift value is required. Unspecified axes remain unchanged.",

                "design" =>
                    "design list | add <name> <type> [text] | duplicate <name> <new-name> | remove <name>\n" +
                    "design set <name> <property> <value>\n" +
                    "Types: rectangle, circle, triangle, diamond, line, text, border, scrollview, image, button, textbox, checkbox, radiobutton, label, listbox, combobox, groupbox, progressbar, slider and panel.\n" +
                    "ListBox and ComboBox items are separated by | characters or new lines.\n" +
                    "Properties include x, y, width, height, zindex, text, foreground, background, border, fontsize, opacity, corner, shadowcolor, shadowblur and shadowdepth.\n" +
                    "Colour values accept WPF names, hexadecimal colours, accent, theme-foreground, theme-background and theme-border; palette tokens track the active profile's Guided HUD colours.\n" +
                    "design image import <name> <path> copies the file into app storage; design image paste <name> reads an image or image file from the clipboard.\n" +
                    "Use design image cycle <name> on|off to include it in the x background cycle, or design image background <name> to select it immediately.",

                "animate" =>
                    "animate add <target|all> <trigger|all> <effect> [duration-ms]\n" +
                    "Triggers: b, c, v, s, query, filter, choice or all. Targets can be built-in controls, custom design names, or all.\n" +
                    "Effects: fade, pulse, zoom, slide-left, slide-right, bounce, rotate. Duration: 50-10000ms.\n" +
                    "animate list displays rules; animate remove <target> [trigger] removes rules.",

                "freemove" =>
                    "freemove\n" +
                    "Enters the interactive layout editor. This elevated command is available only in the admin terminal.\n" +
                    "The admin terminal is temporarily hidden while the main interface is edited. Press Esc to leave the editor and restore the terminal.",

                "cat" => "cat [file]\nDisplays file contents.",

                "pwd" => "pwd\nDisplays the absolute current directory.",

                "tree" => "tree [path]\nDisplays a recursive directory tree.",

                "find" => "find [path] [-name pattern]\nFinds directory entries using * and ? wildcards.",

                "grep" => "grep [-in] [pattern] [file]\nSearches for text in a file. -i ignores case. -n displays line numbers.",

                "head" => "head [-n number] [file]\nDisplays the first lines of a file.",

                "tail" => "tail [-n number] [file]\nDisplays the last lines of a file.",

                "wc" => "wc [-lwm] [file]\nCounts lines, words, and characters.",

                "profiles" => "profiles\nLists all available profiles and identifies the active profile.",

                "mkprofile" => "mkprofile [name]\nCreates a profile with a configuration for every Controls enum member.",

                "useprofile" => "useprofile [name]\nSelects a profile and changes the working directory to it.",

                "reset" =>
                    "reset [profile_name] | reset --all\n" +
                    "Without an argument, restores the active profile to its factory control configurations and removes custom files/directories inside it.\n" +
                    "With a profile name, resets only that profile. Other profiles remain unchanged.\n" +
                    "--all rebuilds the virtual filesystem to its original baseline: one default_profile with default configurations.",

                "colour" or "color" =>
                    "colour <control> [--foreground <colour>] [--background <colour>] [--border <colour>] [--accent <colour>]\n" +
                    "Changes one or more solid colours in the active profile's control configuration.\n" +
                    "Colours accept WPF colour names or hexadecimal values, for example #FF54C8FF or CornflowerBlue.\n" +
                    "The changes are stored in that profile and follow it when switching profiles.",

                "history" => "history\nDisplays previously entered commands.",

                "passwd" =>
                    "passwd\n" +
                    "Sets the hidden admin-revocation password, or changes it after verifying the current password.\n" +
                    $"The password must contain at least {AdminSecurityService.MinimumPasswordLength} characters. Input is masked and excluded from terminal history and diagnostics.",

                "sudo" =>
                    "sudo -k\n" +
                    "Prompts for the hidden admin-revocation password, removes the current Windows account's saved admin identity from settings.json, and closes the terminal.\n" +
                    "Configure the revocation password with 'passwd' before handing the admin session to someone else.",

                "clear" => "clear\nClears the terminal transcript without deleting command history.",

                "neofetch" => "neofetch\nDisplays the NavigationShurely terminal warning and settings recovery instructions.",

                "instant-search" or "instantsearch" or "isearch" =>
                    "instant-search on|off|toggle|status\nSearches the Bible as the search query changes. The setting is saved to application settings.",

                "scrollwheel" or "scroll-wheel" or "wheel" =>
                    "scrollwheel on|off|toggle|status\nWhen enabled, the mouse wheel navigates books, chapters or verses according to the active navigation mode. List and ScrollViewer scrolling is left alone.",

                "alias" =>
                    "alias this <four-letter-alias> | alias <four-letter-alias> | alias remove <four-letter-alias>\nAssigns/removes a semicolon-mode alias. Assignment and removal require administrator privilege and y/n confirmation. Changes are persisted.",

                _ => $"No manual entry for '{command}'."
            };
        }

        private void AddResponse(string response)
        {
            if (string.IsNullOrEmpty(response))
                return;

            _diagnostics?.Record(nameof(Processor), "RESPONSE", response);
            if (!string.IsNullOrEmpty(_response))
                _response += Environment.NewLine;

            _response += response;
        }
    }
}