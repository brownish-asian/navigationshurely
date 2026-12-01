using System;
using System.IO;
using navigationshurely.terminal;
using System.Windows.Media.Imaging;

namespace navigationshurely.services
{
    /// <summary>Stores imported visual assets outside the application install folder.</summary>
    public static class DesignAssetStore
    {
        public static string AssetDirectory => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "navigationshurely", "design-assets");

        public static string ImportFile(string sourcePath, string designName)
        {
            if (string.IsNullOrWhiteSpace(sourcePath))
                throw new ArgumentException("An image path is required.");

            string fullSource = Path.GetFullPath(sourcePath.Trim().Trim('"'));
            if (!File.Exists(fullSource))
                throw new FileNotFoundException("The image file does not exist.", fullSource);

            string extension = Path.GetExtension(fullSource).ToLowerInvariant();
            if (extension is not (".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tif" or ".tiff"))
                throw new NotSupportedException("Supported image types: PNG, JPG, BMP, GIF and TIFF.");

            // Decode before copying so a corrupt or mislabeled file cannot
            // crash the main canvas when the active profile is refreshed.
            BitmapImage validation = new();
            validation.BeginInit();
            validation.CacheOption = BitmapCacheOption.OnLoad;
            validation.UriSource = new Uri(fullSource, UriKind.Absolute);
            validation.EndInit();
            validation.Freeze();

            Directory.CreateDirectory(AssetDirectory);
            string safeName = MakeSafeFileName(designName);
            string destination = Path.Combine(AssetDirectory, $"{safeName}_{Guid.NewGuid():N}{extension}");
            File.Copy(fullSource, destination, overwrite: false);
            return destination;
        }

        public static string SaveBitmapSource(BitmapSource bitmap, string designName)
        {
            if (bitmap == null) throw new ArgumentNullException(nameof(bitmap));
            Directory.CreateDirectory(AssetDirectory);
            string destination = Path.Combine(
                AssetDirectory,
                $"{MakeSafeFileName(designName)}_{Guid.NewGuid():N}.png");
            PngBitmapEncoder encoder = new();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using FileStream stream = File.Create(destination);
            encoder.Save(stream);
            return destination;
        }

        public static bool IsImageFile(string path)
        {
            string extension = Path.GetExtension(path).ToLowerInvariant();
            return extension is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tif" or ".tiff";
        }

        /// <summary>
        /// Deletes a managed asset only when no profile background or image design
        /// still refers to it. Background-only imports are profile references too;
        /// considering designs alone can otherwise delete a wallpaper still in use.
        /// </summary>
        public static void DeleteIfUnused(string path, System.Collections.Generic.IEnumerable<Profile> profiles)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            if (IsReferencedByProfiles(path, profiles))
                return;

            TryDeleteManagedAsset(path);
        }

        /// <summary>
        /// Removes abandoned imports from the managed asset folder. This is safe
        /// to run after profile restoration because every live profile background
        /// and image design is checked before an asset is removed.
        /// </summary>
        public static void CleanupUnusedAssets(System.Collections.Generic.IEnumerable<Profile> profiles)
        {
            ArgumentNullException.ThrowIfNull(profiles);
            if (!Directory.Exists(AssetDirectory))
                return;

            var referencedAssets = new System.Collections.Generic.HashSet<string>(
                StringComparer.OrdinalIgnoreCase);

            foreach (Profile profile in profiles)
            {
                AddManagedPath(referencedAssets, profile.BackgroundImagePath);

                foreach (DesignElement design in profile.Designs)
                {
                    if (design.Kind == navigationshurely.models.DesignKind.Image)
                        AddManagedPath(referencedAssets, design.ImagePath);
                }
            }

            string[] assetFiles;
            try
            {
                assetFiles = Directory.GetFiles(AssetDirectory);
            }
            catch
            {
                // Cleanup is best-effort. An inaccessible folder must not stop startup.
                return;
            }

            foreach (string assetPath in assetFiles)
            {
                try
                {
                    string fullPath = Path.GetFullPath(assetPath);
                    if (IsImageFile(fullPath) && !referencedAssets.Contains(fullPath))
                        File.Delete(fullPath);
                }
                catch
                {
                    // A locked asset must not stop startup.
                }
            }
        }

        private static bool IsReferencedByProfiles(
            string path,
            System.Collections.Generic.IEnumerable<Profile> profiles)
        {
            ArgumentNullException.ThrowIfNull(profiles);

            foreach (Profile profile in profiles)
            {
                if (PathsEqual(profile.BackgroundImagePath, path))
                    return true;

                foreach (DesignElement design in profile.Designs)
                {
                    if (design.Kind == navigationshurely.models.DesignKind.Image &&
                        PathsEqual(design.ImagePath, path))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static void AddManagedPath(
            System.Collections.Generic.HashSet<string> paths,
            string? path)
        {
            if (!IsStoredAsset(path))
                return;

            try
            {
                paths.Add(Path.GetFullPath(path!));
            }
            catch
            {
                // Ignore malformed references; they cannot identify a managed file.
            }
        }

        private static bool PathsEqual(string? first, string second)
        {
            if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second))
                return false;

            try
            {
                return string.Equals(
                    Path.GetFullPath(first),
                    Path.GetFullPath(second),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
            }
        }

        private static void TryDeleteManagedAsset(string path)
        {
            try
            {
                string full = Path.GetFullPath(path);
                string root = Path.GetFullPath(AssetDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;

                if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(full))
                    File.Delete(full);
            }
            catch
            {
                // An unused asset can be cleaned up later; UI removal must still succeed.
            }
        }

        private static string MakeSafeFileName(string name)
        {
            foreach (char invalid in Path.GetInvalidFileNameChars())
                name = name.Replace(invalid, '_');
            name = name.Replace(' ', '_');
            return string.IsNullOrWhiteSpace(name) ? "image" : name;
        }

        public static bool IsStoredAsset(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return false;

            try
            {
                string fullPath = Path.GetFullPath(path);

                string root = Path.GetFullPath(AssetDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;

                return fullPath.StartsWith(
                    root,
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }
    }
}
