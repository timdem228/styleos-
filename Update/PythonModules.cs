using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace StyleOS
{
    public class ModuleManifest
    {
        public string Name { get; set; }
        public string Version { get; set; } = "0.0.0";
        public string Description { get; set; } = "";
        public string Entry { get; set; } = "main.py";
        public List<string> Requires { get; set; } = new List<string>();

        /// <summary>network, process, filesystem, filesystem:read, cwd - see ModuleRules.</summary>
        public List<string> Permissions { get; set; } = new List<string>();

        [JsonPropertyName("timeout_seconds")]
        public int TimeoutSeconds { get; set; } = 0;

        [JsonPropertyName("memory_mb")]
        public int MemoryMb { get; set; } = 0;
    }

    public class InstalledModule
    {
        public string Name { get; set; }
        public string Version { get; set; }
        public string Description { get; set; }
        public string Entry { get; set; }
        public string Source { get; set; } = "local";
        public List<string> Permissions { get; set; } = new List<string>();
        public List<string> Requires { get; set; } = new List<string>();
        public int TimeoutSeconds { get; set; }
        public int MemoryMb { get; set; }
        public string InstalledPath { get; set; }
        public DateTime InstalledAt { get; set; }
    }

    /// <summary>A manifest that passed every check, plus what was learned while checking.</summary>
    public class ValidatedModule
    {
        public ModuleManifest Manifest;
        public string Folder;
        public string Entry;
        public List<string> Permissions;
        public List<string> Requires;
        public int TimeoutSeconds;
        public int MemoryMb;
        public FolderScan Scan;
    }

    /// <summary>
    /// A Python we can invoke: either a plain executable or the Windows py.exe launcher
    /// plus a version selector ("-3.12"). After bootstrap this is normally the resolved
    /// interpreter itself, so there is no launcher process sitting between StyleOS and the
    /// module.
    /// </summary>
    public class PythonInvocation
    {
        public string Exe;
        public string ExtraArg = "";

        public string Display => string.IsNullOrEmpty(ExtraArg) ? Exe : $"{Exe} {ExtraArg}";
    }

    /// <summary>
    /// Installs and runs small Python "modules" for StyleOS - from a local folder or from
    /// the module registry.
    ///
    /// Trust model: setup.module is untrusted input. Names, entry paths and pip
    /// requirements are validated before they touch a path or a command line, anything a
    /// module asks for (permissions, pip packages, native code) is shown and has to be
    /// approved, and a run happens in a confined process: scrubbed environment, an audit
    /// hook sandbox (Resources/styleos.py), a timeout, and on Windows a job object with a
    /// memory cap. It is not a perfect sandbox - see the notes in styleos.py.
    /// </summary>
    public static class PythonModules
    {
        public const int DefaultTimeoutSeconds = 60;
        public const long MaxPushBytes = 10L * 1024 * 1024;

        public static readonly string PyLibDir = Path.Combine(Kernel.SysDir, "pylib");
        public static readonly string ModulesDir = Path.Combine(Kernel.SysDir, "modules");
        public static readonly string RegistryFile = Path.Combine(Kernel.SysDir, "modules_installed.json");
        private static readonly string PythonPathFile = Path.Combine(Kernel.SysDir, "python_path.txt");

        private static readonly JsonSerializerOptions ManifestOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        // ---- "modules install modules" - one-time bootstrap ----------------------

        public static async Task Bootstrap(string version = null)
        {
            Console.WriteLine(version == null ? ":: Checking for Python..." : $":: Checking for Python {version}...");

            var python = await FindPython(version);
            if (python == null)
            {
                if (version != null)
                    Io.Error("modules", $"Python {version} was not found. On Windows, run 'py --list' to see installed versions.");
                else
                    Io.Error("modules", "Python was not found on PATH. Install Python 3 from python.org, then try again.");
                return;
            }

            // Ask the interpreter who it really is: its real path (so modules are started
            // directly, not through the py launcher) and its version (the sandbox needs 3.8+).
            var info = await RunCapture(python, "-c", "import sys; print(sys.executable); print('%d.%d' % sys.version_info[:2])");
            string resolvedExe = null;
            string pyVersion = "?";
            if (info.Exit == 0)
            {
                var lines = info.Out.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length >= 2)
                {
                    resolvedExe = lines[0].Trim();
                    pyVersion = lines[1].Trim();
                }
            }

            if (Version.TryParse(pyVersion, out var parsed) && (parsed.Major < 3 || (parsed.Major == 3 && parsed.Minor < 8)))
            {
                Io.Error("modules", $"Python {pyVersion} is too old - the module sandbox needs Python 3.8 or newer (audit hooks).");
                return;
            }

            if (!string.IsNullOrEmpty(resolvedExe) && File.Exists(resolvedExe))
                python = new PythonInvocation { Exe = resolvedExe };

            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"   found: Python {pyVersion} ({python.Display})");
            Console.ResetColor();

            Console.WriteLine(":: Checking for pip...");
            if (!await RunOk(python, "-m", "pip", "--version"))
            {
                Io.Error("modules", "pip is not available for this Python install.");
                return;
            }
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("   found: pip");
            Console.ResetColor();

            Directory.CreateDirectory(PyLibDir);
            Directory.CreateDirectory(ModulesDir);

            var utf8 = new UTF8Encoding(false);
            File.WriteAllText(Path.Combine(PyLibDir, "styleos.py"), LoadResource("styleos.py"), utf8);
            File.WriteAllText(Path.Combine(PyLibDir, "sitecustomize.py"), LoadResource("sitecustomize.py"), utf8);
            SavePython(python);

            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($":: The 'styleos' Python library is ready ({PyLibDir}).");
            Console.WriteLine("   Modules can now do: import styleos as s");
            Console.ResetColor();
            Console.WriteLine("   Check that the sandbox works on this machine with: module selftest");
            Console.WriteLine("   Next: put a setup.module file in your module's folder, then run");
            Console.WriteLine("         module install <path to that folder>");

            SystemLogger.Log("PYMOD", $"Bootstrap complete using {python.Display} (Python {pyVersion})");
        }

        public static bool IsBootstrapped() =>
            File.Exists(Path.Combine(PyLibDir, "styleos.py")) && File.Exists(PythonPathFile);

        private static void SavePython(PythonInvocation python) =>
            File.WriteAllText(PythonPathFile, python.Exe + "\n" + python.ExtraArg);

        private static PythonInvocation LoadKnownPython()
        {
            if (!File.Exists(PythonPathFile)) return null;
            var lines = File.ReadAllLines(PythonPathFile);
            return new PythonInvocation
            {
                Exe = lines.Length > 0 ? lines[0].Trim() : null,
                ExtraArg = lines.Length > 1 ? lines[1].Trim() : ""
            };
        }

        private static string LoadResource(string name)
        {
            var assembly = typeof(PythonModules).Assembly;
            using var stream = assembly.GetManifestResourceStream(name)
                               ?? throw new InvalidOperationException($"embedded resource '{name}' is missing from this build");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }

        // ---- reading and validating a module folder ---------------------------------

        public static ModuleManifest ReadManifest(string folder, out string error)
        {
            error = null;
            string manifestPath = Path.Combine(folder, "setup.module");
            if (!File.Exists(manifestPath))
            {
                error = "no setup.module file - see 'man module' for the format";
                return null;
            }
            if (new FileInfo(manifestPath).Length > 64 * 1024)
            {
                error = "setup.module is unreasonably large (over 64 KB)";
                return null;
            }

            try
            {
                var manifest = JsonSerializer.Deserialize<ModuleManifest>(File.ReadAllText(manifestPath), ManifestOptions);
                if (manifest == null) { error = "setup.module is empty"; return null; }
                return manifest;
            }
            catch (Exception ex)
            {
                error = $"invalid setup.module: {ex.Message}";
                return null;
            }
        }

        /// <summary>
        /// All the checks, shared by install and push, so the same rules apply to a folder
        /// from disk, one downloaded from the registry and one about to be published.
        /// Prints every problem it finds and returns null if there is any.
        /// </summary>
        public static ValidatedModule Validate(string folder, string label)
        {
            var manifest = ReadManifest(folder, out string readError);
            if (manifest == null) { Io.Error("module", $"{label}: {readError}"); return null; }

            var errors = new List<string>();

            if (!ModuleRules.IsValidName(manifest.Name))
                errors.Add("\"name\" must be 2-40 characters: lowercase letters, digits, '-' and '_', starting with a letter or digit");
            if (!ModuleRules.IsValidVersion(manifest.Version))
                errors.Add("\"version\" must look like 1.2.3 (digits, letters, '.', '+', '-', up to 32 characters)");

            string entry = string.IsNullOrWhiteSpace(manifest.Entry) ? "main.py" : manifest.Entry.Trim();
            if (!ModuleRules.TryResolveEntry(folder, entry, out _, out string entryError))
                errors.Add(entryError);

            // PowerShell's `echo ... > main.py` writes UTF-16, which Python can't run at all
            // ("source code string cannot contain null bytes") - say so now, not at run time.
            if (ModuleRules.TryResolveEntry(folder, entry, out string entryFull, out _) && LooksLikeUtf16(entryFull))
                errors.Add($"'{entry}' is saved as UTF-16 (it contains NUL bytes), which Python can't run - re-save it as UTF-8");

            if (!ModuleRules.TryNormalizePermissions(manifest.Permissions, out var permissions, out string permError))
                errors.Add(permError);

            var requires = (manifest.Requires ?? new List<string>()).Select(r => (r ?? "").Trim()).Where(r => r.Length > 0).Distinct().ToList();
            foreach (var requirement in requires)
                if (!ModuleRules.IsValidRequirement(requirement))
                    errors.Add($"requirement '{requirement}' is not a plain package name with an optional version (no URLs, paths, options or spaces)");

            if (manifest.TimeoutSeconds < 0 || manifest.TimeoutSeconds > 3600)
                errors.Add("\"timeout_seconds\" must be between 1 and 3600");
            if (manifest.MemoryMb != 0 && (manifest.MemoryMb < 64 || manifest.MemoryMb > 8192))
                errors.Add("\"memory_mb\" must be between 64 and 8192");

            var scan = ModuleRules.Scan(folder);
            if (scan.FileCount > ModuleRules.MaxFiles)
                errors.Add($"too many files ({scan.FileCount}, the limit is {ModuleRules.MaxFiles})");
            if (scan.TotalBytes > ModuleRules.MaxBytes)
                errors.Add($"too large ({PathUtil.HumanSize(scan.TotalBytes)}, the limit is {PathUtil.HumanSize(ModuleRules.MaxBytes)})");

            if (errors.Count > 0)
            {
                foreach (var e in errors) Io.Error("module", $"{label}: {e}");
                return null;
            }

            return new ValidatedModule
            {
                Manifest = manifest,
                Folder = folder,
                Entry = entry,
                Permissions = permissions,
                Requires = requires,
                TimeoutSeconds = manifest.TimeoutSeconds,
                MemoryMb = manifest.MemoryMb,
                Scan = scan
            };
        }

        private static bool LooksLikeUtf16(string path)
        {
            try
            {
                using var stream = File.OpenRead(path);
                var head = new byte[2048];
                int read = stream.Read(head, 0, head.Length);
                for (int i = 0; i < read; i++) if (head[i] == 0) return true;
            }
            catch { }
            return false;
        }

        // ---- "module install <path or name[@version]>" ------------------------------

        /// <summary>
        /// An existing folder installs from disk. Anything else that is a valid module name
        /// is fetched from the registry. A path that doesn't exist is reported as such
        /// rather than being sent over the network as a "name".
        /// </summary>
        public static async Task Install(string sourceOrName)
        {
            if (!IsBootstrapped())
            {
                Io.Error("module", "run 'modules install modules' first to set up the Python bridge.");
                return;
            }

            string folder = PathUtil.Resolve(sourceOrName);
            if (Directory.Exists(folder))
            {
                await InstallFromFolder(folder, sourceOrName, "local");
                return;
            }

            string name = sourceOrName;
            string version = null;
            int at = sourceOrName.IndexOf('@');
            if (at > 0) { name = sourceOrName.Substring(0, at); version = sourceOrName.Substring(at + 1); }

            if (!ModuleRules.IsValidName(name) || (version != null && !ModuleRules.IsValidVersion(version)))
            {
                Io.Error("module", $"'{sourceOrName}': no such directory (and it isn't a module name or name@version)");
                return;
            }

            await InstallFromRegistry(name, version);
        }

        private static async Task InstallFromRegistry(string name, string version)
        {
            Console.WriteLine($":: '{name}' is not a local folder - looking it up in the registry...");
            var download = await ModuleRegistryClient.Download(name, version);
            if (download == null) return;

            try
            {
                var validated = Validate(download.Folder, name);
                if (validated == null) return;

                if (!string.Equals(validated.Manifest.Name, name, StringComparison.Ordinal))
                {
                    Io.Error("module", $"the registry sent a module called '{validated.Manifest.Name}' when '{name}' was requested - refusing to install it");
                    return;
                }

                await InstallValidated(validated, name, "registry");
            }
            finally
            {
                try { Directory.Delete(download.TempRoot, true); } catch { }
            }
        }

        private static async Task<bool> InstallFromFolder(string folder, string displayName, string source)
        {
            var validated = Validate(folder, displayName);
            if (validated == null) return false;
            return await InstallValidated(validated, displayName, source);
        }

        private static async Task<bool> InstallValidated(ValidatedModule module, string displayName, string source)
        {
            var manifest = module.Manifest;
            var permissions = module.Permissions;
            var requires = module.Requires;
            var native = module.Scan.NativeFiles;

            if (native.Count > 0 && !permissions.Contains("process"))
            {
                Io.Error("module", $"{displayName}: contains native or executable files ({string.Join(", ", native.Take(5))}{(native.Count > 5 ? ", ..." : "")}). " +
                                   "Native code runs outside the Python sandbox, so a module that ships it has to declare the \"process\" permission.");
                return false;
            }

            var registry = LoadRegistry();
            var previous = registry.FirstOrDefault(m => m.Name == manifest.Name);

            var newPermissions = permissions.Except(previous?.Permissions ?? new List<string>()).ToList();
            var newRequires = requires.Except(previous?.Requires ?? new List<string>()).ToList();
            bool anythingAsked = permissions.Count > 0 || requires.Count > 0 || native.Count > 0;
            bool needsApproval = previous == null ? anythingAsked : (newPermissions.Count > 0 || newRequires.Count > 0);

            if (needsApproval)
            {
                Console.WriteLine($":: '{manifest.Name}' v{manifest.Version}{(source == "registry" ? " (from the registry)" : "")} asks for:");
                foreach (var permission in permissions)
                {
                    bool isNew = previous != null && newPermissions.Contains(permission);
                    Console.ForegroundColor = ModuleRules.IsDangerous(permission) ? ConsoleColor.Yellow : Console.ForegroundColor;
                    Console.WriteLine($"   permission{(ModuleRules.IsDangerous(permission) ? " (!)" : "")} - {ModuleRules.Describe(permission)}{(isNew ? "   [NEW]" : "")}");
                    Console.ResetColor();
                    ConfigManager.ApplyTheme(false);
                }
                foreach (var package in requires)
                {
                    bool isNew = previous != null && newRequires.Contains(package);
                    Console.WriteLine($"   pip package - {package}{(isNew ? "   [NEW]" : "")}");
                }
                foreach (var file in native.Take(5))
                    Console.WriteLine($"   native/executable file - {file}");

                Console.Write("   Install and grant this? [y/N]: ");
                string answer = Console.ReadLine()?.Trim().ToLowerInvariant();
                if (answer != "y" && answer != "yes")
                {
                    Console.WriteLine("Install cancelled.");
                    return false;
                }
            }

            Console.WriteLine($":: Installing module '{manifest.Name}' v{manifest.Version}...");

            var python = LoadKnownPython();
            foreach (var requirement in requires)
            {
                Console.Write($"   dependency {requirement}: ");

                if (!ModuleRules.HasSpecifier(requirement) &&
                    await RunOk(python, "-m", "pip", "show", ModuleRules.RequirementName(requirement)))
                {
                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine("already installed");
                    Console.ResetColor();
                    ConfigManager.ApplyTheme(false);
                    continue;
                }

                Console.WriteLine("installing...");

                // Wheels only: an sdist runs arbitrary build code during install, outside any
                // sandbox. A wheel only runs when the module imports it - inside the sandbox.
                var pip = await RunCapture(python, "-m", "pip", "install", "--disable-pip-version-check",
                    "--no-input", "--only-binary=:all:", requirement);
                if (pip.Exit != 0)
                {
                    Io.Error("module", $"failed to install dependency '{requirement}', aborting");
                    foreach (var line in (pip.Err + "\n" + pip.Out).Split('\n').Where(l => l.Trim().Length > 0).TakeLast(4))
                        Console.WriteLine("      " + line.TrimEnd());
                    Console.WriteLine("   (only prebuilt wheels are installed automatically - if this package has none,");
                    Console.WriteLine("    install it yourself with pip and run this install again)");
                    return false;
                }

                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"   dependency {requirement}: installed");
                Console.ResetColor();
                ConfigManager.ApplyTheme(false);
            }

            string destination = Path.Combine(ModulesDir, manifest.Name);
            if (!ModuleRules.IsInside(ModulesDir, destination) || ModuleRules.IsInside(destination, ModulesDir))
            {
                Io.Error("module", "refusing to install outside the modules folder");
                return false;
            }

            string staging = Path.Combine(ModulesDir, ".staging-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(ModulesDir);
                CopyModuleTree(module.Folder, staging, true);

                // Keep the module's own data across reinstalls and updates.
                string oldData = Path.Combine(destination, "data");
                if (Directory.Exists(destination))
                {
                    if (Directory.Exists(oldData))
                    {
                        string newData = Path.Combine(staging, "data");
                        if (Directory.Exists(newData)) Directory.Delete(newData, true);
                        Directory.Move(oldData, newData);
                    }
                    Directory.Delete(destination, true);
                }
                Directory.Move(staging, destination);
            }
            catch (Exception ex)
            {
                try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
                Io.Error("module", $"could not copy module files: {ex.Message}");
                return false;
            }

            registry.RemoveAll(m => m.Name == manifest.Name);
            registry.Add(new InstalledModule
            {
                Name = manifest.Name,
                Version = manifest.Version,
                Description = manifest.Description,
                Entry = module.Entry,
                Source = source,
                Permissions = permissions,
                Requires = requires,
                TimeoutSeconds = module.TimeoutSeconds,
                MemoryMb = module.MemoryMb,
                InstalledPath = destination,
                InstalledAt = DateTime.Now
            });
            SaveRegistry(registry);

            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($":: Module '{manifest.Name}' installed. Run it with: module run {manifest.Name}");
            Console.ResetColor();
            ConfigManager.ApplyTheme(false);
            SystemLogger.Log("PYMOD", $"Installed {manifest.Name} v{manifest.Version} from {source} (permissions: {string.Join(",", permissions)})");
            return true;
        }

        /// <summary>Copies a module without following links and without runtime leftovers.</summary>
        private static void CopyModuleTree(string source, string target, bool top)
        {
            Directory.CreateDirectory(target);
            foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
            {
                if (entry.LinkTarget != null) continue;

                if (entry is DirectoryInfo dir)
                {
                    if (top && ModuleRules.IsSkippedTopLevel(dir.Name)) continue;
                    if (dir.Name == "__pycache__" || dir.Name == ".git") continue;
                    CopyModuleTree(dir.FullName, Path.Combine(target, dir.Name), false);
                }
                else if (!ModuleRules.IsSkippedFile(entry.Name))
                {
                    File.Copy(entry.FullName, Path.Combine(target, entry.Name), true);
                }
            }
        }

        // ---- registry-backed commands -----------------------------------------------

        public static async Task Search(string query)
        {
            var results = await ModuleRegistryClient.Search(query);
            if (results == null) return;
            if (results.Count == 0) { Console.WriteLine("No modules found."); return; }

            Console.WriteLine($"{"Name",-22}{"Version",-10}{"Author",-16}Description");
            foreach (var m in results)
                Console.WriteLine($"{m.Name,-22}{m.Version,-10}{m.Owner,-16}{m.Description}");
            Console.WriteLine($"\nInstall one with: module install <name>");
        }

        public static async Task Info(string name)
        {
            var info = await ModuleRegistryClient.Info(name);
            if (info == null) return;

            Console.WriteLine($"{info.Name} {info.Version}  by {info.Owner}");
            if (!string.IsNullOrWhiteSpace(info.Description)) Console.WriteLine($"  {info.Description}");
            Console.WriteLine($"  versions: {string.Join(", ", info.Versions)}");
            Console.WriteLine($"  permissions: {(info.Permissions.Count == 0 ? "none" : string.Join(", ", info.Permissions))}");
        }

        /// <summary>module update [name] - reinstalls registry modules that have a newer version.</summary>
        public static async Task Update(string nameOrNull)
        {
            if (!IsBootstrapped()) { Io.Error("module", "run 'modules install modules' first."); return; }

            var candidates = LoadRegistry().Where(m => m.Source == "registry" && (nameOrNull == null || m.Name == nameOrNull)).ToList();
            if (candidates.Count == 0)
            {
                Console.WriteLine(nameOrNull == null ? "No modules installed from the registry." : $"'{nameOrNull}' was not installed from the registry.");
                return;
            }

            foreach (var installed in candidates)
            {
                var info = await ModuleRegistryClient.Info(installed.Name);
                if (info == null) continue;

                if (!UpdateSystem.IsNewerVersion(installed.Version, info.Version))
                {
                    Console.WriteLine($"   {installed.Name}: up to date ({installed.Version})");
                    continue;
                }

                Console.WriteLine($":: {installed.Name}: {installed.Version} -> {info.Version}");
                await InstallFromRegistry(installed.Name, info.Version);
            }
        }

        /// <summary>module push [path] - publish a module folder to the registry.</summary>
        public static async Task Push(string pathArg)
        {
            var session = RegistryAccount.LoadSession();
            if (session == null)
            {
                Io.Error("push", "you need an account to publish - run 'module reg' (new) or 'module login'.");
                return;
            }

            string folder = PathUtil.Resolve(string.IsNullOrWhiteSpace(pathArg) ? "." : pathArg);
            if (!Directory.Exists(folder)) { Io.Error("push", $"'{pathArg}': no such directory"); return; }

            var module = Validate(folder, pathArg ?? ".");
            if (module == null) return;

            if (module.Scan.NativeFiles.Count > 0)
            {
                Io.Error("push", $"registry modules must be pure Python - remove {string.Join(", ", module.Scan.NativeFiles.Take(5))} " +
                                 "(native dependencies belong in \"requires\", installed through pip)");
                return;
            }
            if (module.Scan.SecretLookingFiles.Count > 0)
            {
                Io.Error("push", $"this folder contains files that look like secrets: {string.Join(", ", module.Scan.SecretLookingFiles.Take(5))}. " +
                                 "Remove them before publishing - everything in the folder becomes public.");
                return;
            }
            if (module.Scan.TotalBytes > MaxPushBytes)
            {
                Io.Error("push", $"too large to publish ({PathUtil.HumanSize(module.Scan.TotalBytes)}, the limit is {PathUtil.HumanSize(MaxPushBytes)})");
                return;
            }

            Console.WriteLine($":: {module.Manifest.Name} v{module.Manifest.Version}: {module.Scan.FileCount} files, {PathUtil.HumanSize(module.Scan.TotalBytes)}");
            Console.WriteLine($"   permissions: {(module.Permissions.Count == 0 ? "none" : string.Join(", ", module.Permissions))}");
            Console.Write($"   Publish publicly as '{session.Username}'? [y/N]: ");
            string answer = Console.ReadLine()?.Trim().ToLowerInvariant();
            if (answer != "y" && answer != "yes") { Console.WriteLine("Cancelled."); return; }

            await ModuleRegistryClient.Publish(module, session);
        }

        // ---- list / remove ---------------------------------------------------------------

        public static void List()
        {
            var registry = LoadRegistry();
            if (registry.Count == 0) { Console.WriteLine("No modules installed. See 'man module'."); return; }

            Console.WriteLine($"{"Name",-20}{"Version",-10}{"Source",-10}{"Permissions",-26}Description");
            foreach (var m in registry)
            {
                string perms = m.Permissions == null || m.Permissions.Count == 0 ? "-" : string.Join(",", m.Permissions);
                Console.WriteLine($"{m.Name,-20}{m.Version,-10}{m.Source,-10}{perms,-26}{m.Description}");
            }
        }

        public static void Remove(string name)
        {
            var registry = LoadRegistry();
            var found = registry.FirstOrDefault(m => m.Name == name);
            if (found == null) { Io.Error("module", $"'{name}' is not installed"); return; }

            string path = SafeInstalledPath(found);
            if (path == null) { Io.Error("module", $"'{name}' has an install path outside the modules folder - refusing to delete it"); return; }

            try { if (Directory.Exists(path)) Directory.Delete(path, true); }
            catch (Exception ex) { Io.Error("module", ex.Message); return; }

            registry.Remove(found);
            SaveRegistry(registry);
            Console.WriteLine($":: Module '{name}' removed.");
        }

        private static string SafeInstalledPath(InstalledModule module)
        {
            if (string.IsNullOrWhiteSpace(module.InstalledPath)) return null;
            string full = Path.GetFullPath(module.InstalledPath);
            return ModuleRules.IsInside(ModulesDir, full) && !ModuleRules.IsInside(full, ModulesDir) ? full : null;
        }

        // ---- "module run <name>" --------------------------------------------------------------

        private static readonly HashSet<string> EnvAllowList = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "PATH", "PATHEXT", "SYSTEMROOT", "SYSTEMDRIVE", "WINDIR", "COMSPEC",
            "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "APPDATA", "LOCALAPPDATA", "PROGRAMDATA",
            "PROGRAMFILES", "PROGRAMFILES(X86)", "COMMONPROGRAMFILES", "NUMBER_OF_PROCESSORS",
            "PROCESSOR_ARCHITECTURE", "OS", "USERNAME", "HOME", "USER", "LOGNAME",
            "LANG", "LANGUAGE", "TZ", "TERM", "COLORTERM"
        };

        /// <summary>
        /// A module gets a rebuilt environment, not a copy of ours: tokens and keys that happen
        /// to be in the user's environment (GITHUB_TOKEN, cloud credentials, API keys...) are
        /// simply not there. Only what Python needs to start, plus the STYLEOS_* variables.
        /// </summary>
        private static void BuildEnvironment(ProcessStartInfo psi, InstalledModule module, string moduleDir, string dataDir, string tmpDir)
        {
            psi.Environment.Clear();
            foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                string name = entry.Key as string;
                if (name == null) continue;
                if (EnvAllowList.Contains(name) || name.StartsWith("LC_", StringComparison.OrdinalIgnoreCase))
                    psi.Environment[name] = entry.Value as string ?? "";
            }

            psi.Environment["PYTHONPATH"] = PyLibDir;
            psi.Environment["PYTHONUTF8"] = "1";
            psi.Environment["PYTHONIOENCODING"] = "utf-8";
            psi.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
            psi.Environment["TEMP"] = tmpDir;
            psi.Environment["TMP"] = tmpDir;
            psi.Environment["TMPDIR"] = tmpDir;

            psi.Environment["STYLEOS_SANDBOX"] = "1";
            psi.Environment["STYLEOS_USER"] = Kernel.CurrentUser?.Username ?? "";
            psi.Environment["STYLEOS_CWD"] = Kernel.CurrentDirectory;
            psi.Environment["STYLEOS_VERSION"] = Kernel.Version;
            psi.Environment["STYLEOS_MODULE_DIR"] = moduleDir;
            psi.Environment["STYLEOS_DATA_DIR"] = dataDir;
            psi.Environment["STYLEOS_PERMISSIONS"] = string.Join(",", module.Permissions ?? new List<string>());
        }

        public static async Task Run(string name, List<string> args, bool verbose = false)
        {
            if (!IsBootstrapped()) { Io.Error("module", "run 'modules install modules' first."); return; }

            var found = LoadRegistry().FirstOrDefault(m => m.Name == name);
            if (found == null) { Io.Error("module", $"'{name}' is not installed. Try 'module list'."); return; }

            string moduleDir = SafeInstalledPath(found);
            if (moduleDir == null) { Io.Error("module", $"'{name}' has an install path outside the modules folder - refusing to run it"); return; }

            if (!ModuleRules.TryResolveEntry(moduleDir, found.Entry, out string entryPath, out string entryError))
            {
                Io.Error("module", $"cannot run '{name}': {entryError}");
                return;
            }

            var python = LoadKnownPython();
            if (python == null || string.IsNullOrEmpty(python.Exe)) { Io.Error("module", "no Python recorded - run 'modules install modules' again."); return; }

            string dataDir = Path.Combine(moduleDir, "data");
            string tmpDir = Path.Combine(dataDir, "tmp");
            try { Directory.CreateDirectory(tmpDir); } catch { }

            var psi = new ProcessStartInfo
            {
                FileName = python.Exe,
                WorkingDirectory = moduleDir,
                UseShellExecute = false
            };
            if (!string.IsNullOrEmpty(python.ExtraArg)) psi.ArgumentList.Add(python.ExtraArg);
            psi.ArgumentList.Add(entryPath);
            foreach (var a in args) psi.ArgumentList.Add(a);

            BuildEnvironment(psi, found, moduleDir, dataDir, tmpDir);

            int timeoutSeconds = found.TimeoutSeconds > 0 ? found.TimeoutSeconds : DefaultTimeoutSeconds;
            int memoryMb = found.MemoryMb > 0 ? found.MemoryMb : ModuleRules.DefaultMemoryMb;

            try
            {
                using var process = Process.Start(psi);

                using var jail = ProcessJail.TryAttach(process, memoryMb, out string jailProblem);
                if (jail != null)
                {
                    if (verbose) Console.WriteLine($"[sandbox] OS limits: job object active ({memoryMb} MB per process, kill-on-close, UI restrictions)");
                }
                else if (verbose || Kernel.IsWindows)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine($"[sandbox] OS-level limits are not active: {jailProblem}. The Python sandbox still applies.");
                    ConfigManager.ApplyTheme(false);
                    SystemLogger.Log("PYMOD", $"Job object unavailable for {name}: {jailProblem}");
                }

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
                try
                {
                    await process.WaitForExitAsync(cts.Token);
                    ShellEnv.ExitCode = process.ExitCode;

                    if (process.ExitCode == 97)
                        Io.Error("module", "the module sandbox failed to start, so the module was not run (see the message above)");
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(true); } catch { }
                    Io.Error("module", $"'{name}' was killed after running longer than {timeoutSeconds}s " +
                                       "(set \"timeout_seconds\" in setup.module to change this)");
                    ShellEnv.ExitCode = 124;
                }
            }
            catch (Exception ex) { Io.Error("module", $"failed to launch: {ex.Message}"); }
        }

        // ---- "module selftest" ----------------------------------------------------------------

        /// <summary>Installs a throw-away module with no permissions, has it try to break
        /// out, and removes it again. The way to find out whether the sandbox actually works
        /// on this machine and this Python version.</summary>
        public static async Task SelfTest()
        {
            if (!IsBootstrapped()) { Io.Error("module", "run 'modules install modules' first."); return; }

            Console.WriteLine(":: Sandbox self-test (a module with no permissions tries to get out)");
            string source = Path.Combine(Path.GetTempPath(), "styleos_selftest_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(source);
                File.WriteAllText(Path.Combine(source, "setup.module"),
                    "{ \"name\": \"sandbox-selftest\", \"version\": \"1.0.0\", \"description\": \"built-in sandbox self-test\", \"entry\": \"main.py\", \"timeout_seconds\": 60 }");
                File.WriteAllText(Path.Combine(source, "main.py"), LoadResource("selftest.py"), new UTF8Encoding(false));

                if (!await InstallFromFolder(source, "selftest", "local")) return;
                Console.WriteLine();
                await Run("sandbox-selftest", new List<string>(), verbose: true);
                int code = ShellEnv.ExitCode;
                Console.WriteLine();
                if (code == 0) { Console.ForegroundColor = ConsoleColor.Green; Console.WriteLine(":: Sandbox self-test passed."); }
                else { Console.ForegroundColor = ConsoleColor.Red; Console.WriteLine(":: Sandbox self-test FAILED - do not run modules you don't trust on this setup."); }
                Console.ResetColor();
                ConfigManager.ApplyTheme(false);
            }
            finally
            {
                try { Remove("sandbox-selftest"); } catch { }
                try { Directory.Delete(source, true); } catch { }
            }
        }

        // ---- helpers --------------------------------------------------------------------------------

        private static List<InstalledModule> LoadRegistry()
        {
            try
            {
                if (!File.Exists(RegistryFile)) return new List<InstalledModule>();
                return JsonSerializer.Deserialize<List<InstalledModule>>(File.ReadAllText(RegistryFile)) ?? new List<InstalledModule>();
            }
            catch { return new List<InstalledModule>(); }
        }

        private static void SaveRegistry(List<InstalledModule> registry)
        {
            try { File.WriteAllText(RegistryFile, JsonSerializer.Serialize(registry, new JsonSerializerOptions { WriteIndented = true })); }
            catch (Exception ex) { SystemLogger.Log("PYMOD", "Cannot save registry: " + ex.Message); }
        }

        /// <summary>
        /// No version given: tries the usual candidates in order and uses the first that runs.
        /// Version given (e.g. "3.12"): on Windows this asks the py.exe launcher for exactly
        /// that install ("py -3.12"); on Linux/macOS it looks for the versioned binary name
        /// ("python3.12"). An explicit version that isn't found is reported, not silently
        /// swapped for a different install.
        /// </summary>
        private static async Task<PythonInvocation> FindPython(string version)
        {
            if (!string.IsNullOrEmpty(version))
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(version, @"^3\.[0-9]{1,2}$")) return null;

                var candidate = Kernel.IsWindows
                    ? new PythonInvocation { Exe = "py", ExtraArg = $"-{version}" }
                    : new PythonInvocation { Exe = $"python{version}" };

                return await RunOk(candidate, "--version") ? candidate : null;
            }

            string[] names = Kernel.IsWindows ? new[] { "py", "python", "python3" } : new[] { "python3", "python" };

            foreach (var name in names)
            {
                var candidate = new PythonInvocation { Exe = name };
                if (await RunOk(candidate, "--version")) return candidate;
            }
            return null;
        }

        /// <summary>Runs Python with each argument as its own argv entry - never through a
        /// shell and never by pasting strings together, so nothing in an argument can turn
        /// into a second argument.</summary>
        private static async Task<(int Exit, string Out, string Err)> RunCapture(PythonInvocation python, params string[] args)
        {
            var psi = new ProcessStartInfo
            {
                FileName = python.Exe,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            if (!string.IsNullOrEmpty(python.ExtraArg)) psi.ArgumentList.Add(python.ExtraArg);
            foreach (var a in args) psi.ArgumentList.Add(a);

            try
            {
                using var process = Process.Start(psi);
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
                try { await process.WaitForExitAsync(cts.Token); }
                catch (OperationCanceledException) { try { process.Kill(true); } catch { } return (-1, "", "timed out"); }
                return (process.ExitCode, await stdout, await stderr);
            }
            catch { return (-1, "", ""); }
        }

        private static async Task<bool> RunOk(PythonInvocation python, params string[] args) =>
            (await RunCapture(python, args)).Exit == 0;
    }
}
