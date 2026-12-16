using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace StyleOS
{
    public class FolderScan
    {
        public int FileCount;
        public long TotalBytes;
        public List<string> NativeFiles = new List<string>();
        public List<string> SecretLookingFiles = new List<string>();
        public int SymlinksSkipped;
    }

    /// <summary>
    /// Everything that decides whether a module's metadata and files are acceptable.
    /// setup.module is untrusted input - it can come from a folder someone sent you or from
    /// the registry - so every value that ends up in a path, a command line or a prompt goes
    /// through here first.
    /// </summary>
    public static class ModuleRules
    {
        public const int MaxFiles = 2000;
        public const long MaxBytes = 50L * 1024 * 1024;
        public const int DefaultMemoryMb = 1024;

        private static readonly Regex NameRx = new Regex("^[a-z0-9][a-z0-9_-]{1,39}$", RegexOptions.Compiled);
        private static readonly Regex VersionRx = new Regex(@"^[0-9][0-9A-Za-z.+-]{0,31}$", RegexOptions.Compiled);

        // name, optional [extras], optional version specifiers. No spaces, no ';', no '@',
        // no slashes or colons - so a requirement can never be a URL, a path, an option
        // like --index-url, or a second command smuggled in after the package name.
        private static readonly Regex RequirementRx = new Regex(
            @"^[A-Za-z0-9](?:[A-Za-z0-9._-]*[A-Za-z0-9])?" +
            @"(?:\[[A-Za-z0-9._,-]+\])?" +
            @"(?:(?:==|>=|<=|~=|!=|<|>)[A-Za-z0-9.*+!_-]+(?:,(?:==|>=|<=|~=|!=|<|>)[A-Za-z0-9.*+!_-]+)*)?$",
            RegexOptions.Compiled);

        public static readonly string[] AllPermissions = { "network", "process", "filesystem", "filesystem:read", "cwd" };

        // Native code loads straight into the Python process and walks around an in-process
        // sandbox, and the rest are things you launch by double-clicking.
        private static readonly HashSet<string> NativeExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".pyd", ".dll", ".so", ".dylib", ".exe", ".com", ".scr", ".msi", ".bat", ".cmd",
            ".ps1", ".vbs", ".vbe", ".wsf", ".jse", ".lnk", ".hta", ".cpl", ".jar"
        };

        private static readonly string[] SkippedTopLevel = { "data", "__pycache__", ".git", ".svn", ".hg" };

        private static readonly string[] SecretNames =
        {
            ".env", "id_rsa", "id_ed25519", "id_ecdsa", "credentials", "credentials.json",
            "secrets.json", "private.pem", ".npmrc", ".pypirc", "registry_session.json"
        };
        private static readonly string[] SecretExtensions = { ".pem", ".key", ".pfx", ".p12", ".kdbx", ".ppk" };

        public static bool IsValidName(string name) => name != null && NameRx.IsMatch(name);
        public static bool IsValidVersion(string version) => version != null && VersionRx.IsMatch(version);
        public static bool IsValidRequirement(string requirement) => requirement != null && RequirementRx.IsMatch(requirement);

        public static bool HasSpecifier(string requirement) =>
            requirement.IndexOfAny(new[] { '=', '<', '>', '!', '~', '[' }) >= 0;

        /// <summary>"requests[socks]>=2" -> "requests" (what `pip show` wants).</summary>
        public static string RequirementName(string requirement)
        {
            int end = requirement.IndexOfAny(new[] { '=', '<', '>', '!', '~', '[' });
            return end < 0 ? requirement : requirement.Substring(0, end);
        }

        public static bool TryNormalizePermissions(IEnumerable<string> raw, out List<string> permissions, out string error)
        {
            permissions = new List<string>();
            error = null;

            var cleaned = (raw ?? new List<string>())
                .Select(p => (p ?? "").Trim().ToLowerInvariant())
                .Where(p => p.Length > 0)
                .Distinct()
                .ToList();

            var unknown = cleaned.Where(p => !AllPermissions.Contains(p)).ToList();
            if (unknown.Count > 0)
            {
                error = $"unknown permission(s): {string.Join(", ", unknown)} (valid: {string.Join(", ", AllPermissions)})";
                return false;
            }

            permissions = cleaned;
            return true;
        }

        public static bool IsDangerous(string permission) => permission == "process" || permission == "filesystem";

        public static string Describe(string permission)
        {
            switch (permission)
            {
                case "network": return "network access (internet and local network)";
                case "process": return "launching other programs and loading native code";
                case "filesystem": return "reading AND writing any file your account can reach (and the registry)";
                case "filesystem:read": return "reading any file your account can read (writes stay in its data folder)";
                case "cwd": return "reading and writing files in the folder you run it from, and below";
                default: return permission;
            }
        }

        public static bool IsInside(string root, string path)
        {
            try
            {
                string r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string p = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var comparison = Kernel.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                return p.Equals(r, comparison) || p.StartsWith(r + Path.DirectorySeparatorChar, comparison);
            }
            catch { return false; }
        }

        /// <summary>The entry script must be a relative .py file that really lives inside the module folder.</summary>
        public static bool TryResolveEntry(string folder, string entry, out string fullPath, out string error)
        {
            fullPath = null;
            error = null;

            if (string.IsNullOrWhiteSpace(entry)) { error = "\"entry\" is empty"; return false; }
            if (Path.IsPathRooted(entry) || entry.StartsWith("/") || entry.StartsWith("\\") || entry.Contains(":"))
            {
                error = $"\"entry\" must be a relative path inside the module (got '{entry}')";
                return false;
            }
            if (!entry.EndsWith(".py", StringComparison.OrdinalIgnoreCase))
            {
                error = $"\"entry\" must be a .py file (got '{entry}')";
                return false;
            }

            string combined;
            try { combined = Path.GetFullPath(Path.Combine(folder, entry)); }
            catch { error = $"\"entry\" is not a valid path ('{entry}')"; return false; }

            if (!IsInside(folder, combined))
            {
                error = $"\"entry\" points outside the module folder ('{entry}')";
                return false;
            }
            if (!File.Exists(combined)) { error = $"entry file '{entry}' not found"; return false; }

            fullPath = combined;
            return true;
        }

        public static bool IsSkippedTopLevel(string name) =>
            SkippedTopLevel.Contains(name, StringComparer.OrdinalIgnoreCase);

        public static bool IsSkippedFile(string name) =>
            name.EndsWith(".pyc", StringComparison.OrdinalIgnoreCase) || name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)
            || name.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase);

        /// <summary>Walks the folder the same way copying and zipping will, without following links.</summary>
        public static FolderScan Scan(string folder)
        {
            var scan = new FolderScan();
            Walk(folder, folder, scan, 0);
            return scan;
        }

        private static void Walk(string root, string current, FolderScan scan, int depth)
        {
            IEnumerable<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(current).EnumerateFileSystemInfos().ToList(); }
            catch { return; }

            foreach (var entry in entries)
            {
                bool top = depth == 0;

                if (entry.LinkTarget != null) { scan.SymlinksSkipped++; continue; }

                if (entry is DirectoryInfo dir)
                {
                    if (top && IsSkippedTopLevel(dir.Name)) continue;
                    if (dir.Name == "__pycache__" || dir.Name == ".git") continue;
                    Walk(root, dir.FullName, scan, depth + 1);
                    continue;
                }

                var file = (FileInfo)entry;
                if (IsSkippedFile(file.Name)) continue;

                scan.FileCount++;
                scan.TotalBytes += file.Length;

                string relative = Path.GetRelativePath(root, file.FullName).Replace('\\', '/');
                if (NativeExtensions.Contains(file.Extension)) scan.NativeFiles.Add(relative);

                string lower = file.Name.ToLowerInvariant();
                if (SecretNames.Contains(lower) || SecretExtensions.Contains(file.Extension.ToLowerInvariant()))
                    scan.SecretLookingFiles.Add(relative);
            }
        }
    }
}
