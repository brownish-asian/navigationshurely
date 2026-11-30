using navigationshurely.models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace navigationshurely.services
{
    public class Tokeniser
    {
        public DiagnosticsService? Diagnostics { get; set; }

        public List<Token> ParseToken(string input)
        {
            ArgumentNullException.ThrowIfNull(input);
            try
            {
                List<Token> tokens = ParseTokenCore(input);
                if (Diagnostics?.IsCollecting == true)
                {
                    Diagnostics.Record(nameof(Tokeniser), "TOKENISED",
                        $"Parsed {tokens.Count} token(s) from {input.Length} character(s).",
                        string.Join(Environment.NewLine, tokens.Select(token =>
                            $"{token.Type}: \"{token.Value}\" @ {token.Position}, length={token.Length}")));
                }
                return tokens;
            }
            catch (Exception ex)
            {
                if (Diagnostics?.IsCollecting == true)
                    Diagnostics.Record(nameof(Tokeniser), "ERROR", "Tokenisation failed.", ex.ToString());
                throw;
            }
        }

        private List<Token> ParseTokenCore(string input)
        {

            var tokens = new List<Token>();
            int i = 0;

            while (i < input.Length)
            {
                char current = input[i];

                if (char.IsWhiteSpace(current))
                {
                    i++;
                    continue;
                }

                // Comments begin at the start of a token. A valid WPF-style
                // hexadecimal colour is treated as a value only immediately
                // after a colour option, so ordinary hash comments keep working.
                bool isColourValue = current == '#' &&
                    IsHexColourToken(input, i) &&
                    IsColourOptionValue(tokens);

                if (current == '#' && !isColourValue)
                {
                    while (i < input.Length && input[i] != '\n')
                        i++;

                    continue;
                }

                if (TryReadSymbol(input, ref i, out Token symbol))
                {
                    tokens.Add(symbol);
                    continue;
                }

                if (current is '"' or '\'')
                {
                    tokens.Add(ReadString(input, ref i));
                    continue;
                }

                tokens.Add(ReadWord(input, ref i));
            }

            tokens.Add(new Token
            {
                Type = TokenType.EndOfInput,
                Value = string.Empty,
                Position = input.Length,
                Length = 0
            });

            return tokens;
        }

        private static bool IsDelimiter(char c)
        {
            return char.IsWhiteSpace(c) || c is ';' or '>';
        }

        private static bool IsColourOptionValue(List<Token> tokens)
        {
            int commandStart = tokens.FindLastIndex(
                token => token.Type == TokenType.Semicolon) + 1;

            if (tokens.Count - commandStart < 3)
                return false;

            string command = tokens[commandStart].Value.ToLowerInvariant();
            string option = tokens[^1].Value.ToLowerInvariant();

            bool isColourCommand = command is "colour" or "color";
            bool isColourOption = option is
                "--foreground" or "--background" or "--border" or
                "--borderbrush" or "--accent";

            if (isColourCommand && isColourOption)
                return true;

            // design set <name> <colour-property> #AARRGGBB
            // Hex colours begin with '#', which otherwise starts a comment.
            // Recognise them only in the known colour-property position so
            // ordinary terminal comments retain their existing behaviour.
            if (command == "design" && tokens.Count - commandStart >= 4 &&
                tokens[commandStart + 1].Value.Equals("set", StringComparison.OrdinalIgnoreCase))
            {
                return option is "foreground" or "fg" or
                    "background" or "fill" or "border" or "stroke" or "shadowcolor";
            }

            return false;
        }

        private static bool IsHexColourToken(string input, int start)
        {
            if (start >= input.Length || input[start] != '#')
                return false;

            int end = start + 1;
            while (end < input.Length && Uri.IsHexDigit(input[end]))
                end++;

            int digitCount = end - start - 1;
            bool supportedLength = digitCount is 3 or 4 or 6 or 8;
            bool endsToken = end == input.Length || IsDelimiter(input[end]);

            return supportedLength && endsToken;
        }

        private static bool TryReadSymbol(
            string input,
            ref int i,
            out Token token)
        {
            int start = i;
            char current = input[i];

            TokenType? type = current switch
            {
                ';' => TokenType.Semicolon,
                '>' => TokenType.OutputRedirect,
                _ => null
            };

            if (!type.HasValue)
            {
                token = default!;
                return false;
            }

            if (current == '>' &&
                i + 1 < input.Length &&
                input[i + 1] == '>')
            {
                type = TokenType.AppendRedirect;
                i += 2;
            }
            else
            {
                i++;
            }

            token = new Token
            {
                Type = type.Value,
                Value = input.Substring(start, i - start),
                Position = start,
                Length = i - start
            };

            return true;
        }

        private static Token ReadWord(string input, ref int i)
        {
            int start = i;
            var builder = new StringBuilder();

            while (i < input.Length)
            {
                char current = input[i];

                if (IsDelimiter(current))
                    break;

                if (current is '"' or '\'')
                {
                    throw new FormatException(
                        $"Unexpected quote at position {i}.");
                }

                if (current == '\\')
                {
                    i++;

                    if (i >= input.Length)
                        throw new FormatException("Incomplete escape sequence.");

                    builder.Append(input[i]);
                    i++;
                    continue;
                }

                builder.Append(current);
                i++;
            }

            if (builder.Length == 0)
                throw new FormatException(
                    $"Could not parse input at position {i}.");

            return new Token
            {
                Type = TokenType.Word,
                Value = builder.ToString(),
                Position = start,
                Length = i - start
            };
        }

        private static Token ReadString(string input, ref int i)
        {
            int start = i;
            char quote = input[i++];

            var builder = new StringBuilder();
            bool closed = false;

            while (i < input.Length)
            {
                char current = input[i];

                if (current == quote)
                {
                    i++;
                    closed = true;
                    break;
                }

                if (current == '\\')
                {
                    i++;

                    if (i >= input.Length)
                        throw new FormatException(
                            $"Incomplete escape sequence at position {i - 1}.");

                    char escaped = input[i++];

                    switch (escaped)
                    {
                        case 'n':
                            builder.Append('\n');
                            break;

                        case 'r':
                            builder.Append('\r');
                            break;

                        case 't':
                            builder.Append('\t');
                            break;

                        default:
                            builder.Append(escaped);
                            break;
                    }

                    continue;
                }

                builder.Append(current);
                i++;
            }

            if (!closed)
                throw new FormatException(
                    $"Unterminated string beginning at position {start}.");

            if (i < input.Length && !IsDelimiter(input[i]))
            {
                throw new FormatException(
                    $"Unexpected character after quoted string at position {i}.");
            }

            return new Token
            {
                Type = TokenType.String,
                Value = builder.ToString(),
                Position = start,
                Length = i - start
            };
        }
    }
}