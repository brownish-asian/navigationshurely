using navigationshurely.models;
using System;
using System.Security.Cryptography;

namespace navigationshurely.services
{
    /// <summary>
    /// Owns the per-Windows-account revocation password and persisted admin grant.
    /// Passwords are verified using a salted PBKDF2 hash; the raw value is never
    /// written to settings or exposed to terminal history.
    /// </summary>
    public sealed class AdminSecurityService
    {
        private const int PasswordIterations = 600_000;
        private const int SaltSize = 16;
        private const int HashSize = 32;
        public const int MinimumPasswordLength = 8;

        private readonly AppSettings _settings;
        private readonly string _windowsUserIdentity;
        private readonly Action _persistSettings;

        public AdminSecurityService(
            AppSettings settings,
            string windowsUserIdentity,
            Action persistSettings)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _windowsUserIdentity = windowsUserIdentity ??
                throw new ArgumentNullException(nameof(windowsUserIdentity));
            _persistSettings = persistSettings ??
                throw new ArgumentNullException(nameof(persistSettings));
        }

        // Treat a partially damaged verifier as configured so it fails closed
        // rather than allowing an unauthenticated replacement password.
        public bool HasRevocationPassword =>
            !string.IsNullOrWhiteSpace(_settings.AdminRevocationPasswordHash) ||
            !string.IsNullOrWhiteSpace(_settings.AdminRevocationPasswordSalt);

        public bool VerifyRevocationPassword(string password)
        {
            if (string.IsNullOrEmpty(password) || !HasRevocationPassword)
                return false;

            string? saltText = _settings.AdminRevocationPasswordSalt;
            string? hashText = _settings.AdminRevocationPasswordHash;
            if (string.IsNullOrWhiteSpace(saltText) ||
                string.IsNullOrWhiteSpace(hashText))
            {
                return false;
            }

            try
            {
                byte[] salt = Convert.FromBase64String(saltText);
                byte[] expectedHash = Convert.FromBase64String(hashText);

                if (salt.Length != SaltSize || expectedHash.Length != HashSize)
                    return false;

                byte[] actualHash = DeriveHash(password, salt);
                try
                {
                    return CryptographicOperations.FixedTimeEquals(
                        expectedHash, actualHash);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(actualHash);
                }
            }
            catch (FormatException)
            {
                // A damaged verifier must fail closed rather than silently
                // allowing a replacement password to be installed.
                return false;
            }
        }

        public bool ChangeRevocationPassword(
            string? currentPassword,
            string newPassword,
            out string error)
        {
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(newPassword) ||
                newPassword.Length < MinimumPasswordLength)
            {
                error = $"Choose a password containing at least {MinimumPasswordLength} characters.";
                return false;
            }

            if (HasRevocationPassword)
            {
                if (!VerifyRevocationPassword(currentPassword ?? string.Empty))
                {
                    error = "The current revocation password was not accepted.";
                    return false;
                }
            }
            else if (!string.IsNullOrEmpty(currentPassword))
            {
                error = "A current password was supplied, but no revocation password is configured.";
                return false;
            }

            byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
            byte[] hash = DeriveHash(newPassword, salt);

            string oldHash = _settings.AdminRevocationPasswordHash ?? string.Empty;
            string oldSalt = _settings.AdminRevocationPasswordSalt ?? string.Empty;

            _settings.AdminRevocationPasswordSalt = Convert.ToBase64String(salt);
            _settings.AdminRevocationPasswordHash = Convert.ToBase64String(hash);

            CryptographicOperations.ZeroMemory(hash);

            try
            {
                _persistSettings();
                return true;
            }
            catch
            {
                // Keep memory and disk consistent if persistence fails.
                _settings.AdminRevocationPasswordHash = oldHash;
                _settings.AdminRevocationPasswordSalt = oldSalt;
                throw;
            }
        }

        public bool RevokeAdminPrivileges()
        {
            if (string.IsNullOrWhiteSpace(_windowsUserIdentity) ||
                !string.Equals(
                    _settings.AdminVerifiedUserIdentity,
                    _windowsUserIdentity,
                    StringComparison.Ordinal))
            {
                return false;
            }

            string previousIdentity = _settings.AdminVerifiedUserIdentity;
            _settings.AdminVerifiedUserIdentity = string.Empty;

            try
            {
                _persistSettings();
                return true;
            }
            catch
            {
                // A failed save must not leave the running session de-elevated
                // while the persisted settings still grant access.
                _settings.AdminVerifiedUserIdentity = previousIdentity;
                throw;
            }
        }

        private static byte[] DeriveHash(string password, byte[] salt) =>
            Rfc2898DeriveBytes.Pbkdf2(
                password,
                salt,
                PasswordIterations,
                HashAlgorithmName.SHA256,
                HashSize);
    }
}
