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

        public static void DeleteIfUnused(string path, System.Collections.Generic.IEnumerable<DesignElement> remaining)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            foreach (DesignElement element in remaining)
                if (string.Equals(element.ImagePath, path, StringComparison.OrdinalIgnoreCase))
                    return;

            try
            {
                string full = Path.GetFullPath(path);
                string root = Path.GetFullPath(AssetDirectory) + Path.DirectorySeparatorChar;
                if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(full))
                    File.Delete(full);
            }
            catch { /* An unused asset can be cleaned up later; UI removal must still succeed. */ }
        }

        private static string MakeSafeFileName(string name)
        {
            foreach (char invalid in Path.GetInvalidFileNameChars())
                name = name.Replace(invalid, '_');
            name = name.Replace(' ', '_');
            return string.IsNullOrWhiteSpace(name) ? "image" : name;
        }
    }
}
