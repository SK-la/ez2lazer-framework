// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Security.Cryptography;
using System.Text;

namespace osu.Framework.Input
{
    /// <summary>
    /// Builds stable per-device identifiers so identical controller models sharing the same SDL GUID remain distinct.
    /// </summary>
    public static class JoystickDeviceIdentity
    {
        /// <summary>
        /// Builds a stable device key from SDL GUID plus hardware serial or OS device path.
        /// </summary>
        public static string BuildDeviceKey(string? guid, string? serial, string? path, uint instanceId)
        {
            string baseGuid = string.IsNullOrWhiteSpace(guid) ? $"id:{instanceId}" : guid.Trim();

            if (!string.IsNullOrWhiteSpace(serial))
            {
                string cleanSerial = serial.Trim().Replace('|', '_').Replace('#', '_');
                return $"{baseGuid}#s:{cleanSerial}";
            }

            if (!string.IsNullOrWhiteSpace(path))
            {
                string normalizedPath = path.Trim().ToLowerInvariant();
                byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedPath));
                string shortHash = Convert.ToHexString(hash.AsSpan(0, 4));
                return $"{baseGuid}#p:{shortHash}";
            }

            return baseGuid;
        }

        /// <summary>
        /// Extracts the model GUID portion before any <c>#s:</c> or <c>#p:</c> disambiguator.
        /// </summary>
        public static string ExtractBaseGuid(string? deviceKey)
        {
            if (string.IsNullOrWhiteSpace(deviceKey))
                return string.Empty;

            int sep = deviceKey.IndexOf('#');
            return sep > 0 ? deviceKey[..sep] : deviceKey;
        }

        /// <summary>
        /// Extracts a short human-readable disambiguator tag when the device key includes a serial or path suffix.
        /// </summary>
        public static string? ExtractShortTag(string? deviceKey)
        {
            if (string.IsNullOrWhiteSpace(deviceKey))
                return null;

            int serialIdx = deviceKey.IndexOf("#s:", StringComparison.Ordinal);
            if (serialIdx >= 0)
            {
                string serial = deviceKey[(serialIdx + 3)..];
                if (string.IsNullOrEmpty(serial))
                    return null;

                return serial.Length <= 6 ? serial : serial[^4..];
            }

            int pathIdx = deviceKey.IndexOf("#p:", StringComparison.Ordinal);
            if (pathIdx >= 0)
            {
                string hash = deviceKey[(pathIdx + 3)..];
                if (string.IsNullOrEmpty(hash))
                    return null;

                return hash.Length <= 4 ? hash : hash[..4];
            }

            return null;
        }
    }
}
