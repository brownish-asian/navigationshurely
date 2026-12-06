using navigationshurely.models;
using System.Collections.Generic;
using System;
using System.IO;
using System.Text.Json;

namespace navigationshurely.services
{
    public class SettingsGuy
    {
        private static readonly string folderPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "navigationshurely");

        private static readonly string filePath = Path.Combine(folderPath, "settings.json");

        public SettingsGuy() { }

        public void saVe(AppSettings guy)
        {
            ArgumentNullException.ThrowIfNull(guy);

            Directory.CreateDirectory(folderPath);

            // AliasMappings is retained only as a read-compatible migration
            // property. Never write its potentially 3,694-entry legacy payload.
            // Keep the in-memory legacy value if a save fails so migration can
            // be retried, and clear it only after the replacement is committed.
            Dictionary<string, int>? legacyAliasMappings = guy.AliasMappings;
            guy.AliasMappings = null;

            string temporaryPath = filePath + ".tmp";
            try
            {
                string appJson = JsonSerializer.Serialize(
                    guy,
                    new JsonSerializerOptions { WriteIndented = true });

                // Write beside the destination, flush the complete temporary
                // file, then atomically replace the old snapshot. A crash before
                // replacement leaves the previous settings intact and the
                // legacy migration can be repeated on the next launch.
                using (var stream = new FileStream(
                    temporaryPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None))
                using (var writer = new StreamWriter(stream))
                {
                    writer.Write(appJson);
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }

                File.Move(temporaryPath, filePath, overwrite: true);
            }
            catch
            {
                guy.AliasMappings = legacyAliasMappings;
                throw;
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }

        public AppSettings loAd()
        {
            if (!File.Exists(filePath))
                return new AppSettings();

            try
            {
                string appJson = File.ReadAllText(filePath);
                return JsonSerializer.Deserialize<AppSettings>(appJson)
                    ?? new AppSettings();
            }
            catch (Exception ex)
            {
                // Do not silently destroy a damaged or partially written
                // settings file. The application can still start with defaults,
                // but retain the original bytes for manual recovery.
                try
                {
                    string backupPath = filePath + ".corrupt-" +
                        DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff") + ".json";
                    File.Copy(filePath, backupPath, overwrite: false);
                }
                catch (Exception backupException)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"Could not preserve the unreadable settings file: {backupException}");
                }

                System.Diagnostics.Debug.WriteLine(
                    $"Settings could not be loaded; defaults will be used: {ex}");
                return new AppSettings();
            }
        }
    }
} 