using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace StyleOS
{
    /// <summary>
    /// A per-device identifier the registry uses to ban a device, not just an account (so a
    /// banned account can't come straight back under a new name from the same machine).
    ///
    /// What is sent: a SHA-256 of a few hardware identifiers (CPU id, motherboard, BIOS,
    /// system UUID) mixed with a StyleOS-specific tag. The hash can't be turned back into the
    /// serial numbers, and is not the same value any other service would compute. It leaves
    /// the machine only for registry registration, login and publishing, and the user is
    /// told that before registering.
    ///
    /// Worth saying plainly: a hardware id is a speed bump, not a lock. A Windows reinstall
    /// or a virtual machine can change it. When none of the identifiers can be read (not
    /// Windows, WMI unavailable) a random id is generated once and kept in the StyleOS
    /// folder instead, which is even weaker - deleting that file gives a new device.
    /// </summary>
    public static class HardwareFingerprint
    {
        private const string Tag = "styleos-device-v1";
        private static string _cached;

        public static string Get()
        {
            if (_cached != null) return _cached;

            string combined = Kernel.IsWindows
                ? string.Join("|", Wmi("Win32_Processor", "ProcessorId"), Wmi("Win32_BaseBoard", "SerialNumber"),
                                   Wmi("Win32_BIOS", "SerialNumber"), Wmi("Win32_ComputerSystemProduct", "UUID"))
                : "";

            if (string.IsNullOrWhiteSpace(combined.Replace("|", "")) || IsPlaceholder(combined))
                combined = "fallback|" + FallbackId();

            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(Tag + "|" + combined));
            var sb = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash) sb.Append(b.ToString("x2"));
            _cached = sb.ToString();
            return _cached;
        }

        /// <summary>Many boards report "To Be Filled By O.E.M." / all zeros - not an identity.</summary>
        private static bool IsPlaceholder(string combined)
        {
            string lower = combined.ToLowerInvariant();
            return lower.Contains("to be filled") && lower.Replace("to be filled by o.e.m.", "").Replace("|", "").Trim().Length < 4;
        }

        private static string FallbackId()
        {
            string file = Path.Combine(Kernel.SysDir, "device_id.txt");
            try
            {
                if (File.Exists(file)) { string existing = File.ReadAllText(file).Trim(); if (existing.Length >= 16) return existing; }
                string id = Guid.NewGuid().ToString("N");
                Directory.CreateDirectory(Kernel.SysDir);
                File.WriteAllText(file, id);
                return id;
            }
            catch { return Guid.NewGuid().ToString("N"); }
        }

        private static string Wmi(string wmiClass, string property)
        {
            try
            {
#pragma warning disable CA1416
                using var searcher = new System.Management.ManagementObjectSearcher($"select {property} from {wmiClass}");
                foreach (var item in searcher.Get())
                {
                    var value = item[property]?.ToString()?.Trim();
                    if (!string.IsNullOrEmpty(value)) return value;
                }
#pragma warning restore CA1416
            }
            catch { }
            return "";
        }
    }
}
