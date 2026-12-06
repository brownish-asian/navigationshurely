using navigationshurely.models;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace navigationshurely.services;

/// <summary>
/// Streams rows from the original application's legacy encrypted SQLite
/// database through a small .NET Framework helper process. The helper uses
/// the exact System.Data.SQLite provider that created these files. Keeping
/// that provider in its own Framework process avoids loading its old mixed-
/// mode assembly into the .NET 8 WPF process.
/// </summary>
internal sealed class LegacyEncryptedDatabaseReader
{
    private const string StreamHeader = "NAVIGATIONSHURELY-LEGACY-BIBLE-1";

    public static LegacyEncryptedDatabaseReader Open(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "The legacy encrypted Bible reader is supported on Windows x64 only.");
        }

        if (!Environment.Is64BitProcess)
        {
            throw new PlatformNotSupportedException(
                "The legacy encrypted Bible reader is x64-only. Run the x64 build of NavigationShurely.");
        }

        return new LegacyEncryptedDatabaseReader(Path.GetFullPath(path));
    }

    private readonly string _sourcePath;

    private LegacyEncryptedDatabaseReader(string sourcePath)
    {
        _sourcePath = sourcePath;
    }

    public IEnumerable<ImportedVerse> ReadVerses()
    {
        string helperPath = Path.Combine(
            AppContext.BaseDirectory,
            "legacy-reader",
            "LegacyBibleReader.exe");

        if (!File.Exists(helperPath))
        {
            throw new FileNotFoundException(
                "The legacy Bible reader helper was not found beside the application. Rebuild or republish NavigationShurely so the legacy-reader folder is copied.",
                helperPath);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = helperPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
        };
        startInfo.ArgumentList.Add(_sourcePath);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("The legacy Bible reader helper could not be started.");
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new InvalidOperationException(
                "The legacy Bible reader helper could not start. This requires the Microsoft .NET Framework 4.8 runtime and the Microsoft Visual C++ 2010 x64 runtime (MSVCR100.dll).",
                exception);
        }

        try
        {
            Task<string> standardErrorTask = process.StandardError.ReadToEndAsync();
            string? header = process.StandardOutput.ReadLine();
            if (!string.Equals(header, StreamHeader, StringComparison.Ordinal))
            {
                process.WaitForExit();
                string error = standardErrorTask.GetAwaiter().GetResult();
                throw new InvalidDataException(
                    string.IsNullOrWhiteSpace(error)
                        ? "The legacy reader could not unlock or query this encrypted SQLite database."
                        : error.Trim());
            }

            string? line;
            while ((line = process.StandardOutput.ReadLine()) != null)
            {
                string[] fields = line.Split('\t');
                if (fields.Length != 4 ||
                    !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out int bookId) ||
                    !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out int chapter) ||
                    !int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out int verse))
                {
                    process.Kill();
                    process.WaitForExit();
                    _ = standardErrorTask.GetAwaiter().GetResult();
                    throw new InvalidDataException("The legacy reader returned a malformed verse record.");
                }

                string text;
                try
                {
                    text = Encoding.UTF8.GetString(Convert.FromBase64String(fields[3]));
                }
                catch (FormatException exception)
                {
                    process.Kill();
                    process.WaitForExit();
                    _ = standardErrorTask.GetAwaiter().GetResult();
                    throw new InvalidDataException("The legacy reader returned invalid encoded verse text.", exception);
                }

                yield return new ImportedVerse(bookId, chapter, verse, text);
            }

            process.WaitForExit();
            string standardError = standardErrorTask.GetAwaiter().GetResult();
            if (process.ExitCode != 0)
            {
                throw new InvalidDataException(
                    string.IsNullOrWhiteSpace(standardError)
                        ? $"The legacy reader exited with code {process.ExitCode}."
                        : standardError.Trim());
            }
        }
        finally
        {
            // Import validation may stop enumeration early. Do not leave a
            // helper process running or blocked on a full stdout pipe.
            try
            {
                if (!process.HasExited)
                {
                    process.Kill();
                    process.WaitForExit();
                }
            }
            catch (InvalidOperationException)
            {
                // The child may have exited between HasExited and Kill.
            }
        }
    }
}
