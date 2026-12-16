using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace StyleOS
{
    /// <summary>
    /// "settings" - one place for boot behaviour, appearance and a few other options.
    ///
    ///   settings                       interactive menu (arrows, Enter, R to reset, Esc to leave)
    ///   settings list                  every setting with its value
    ///   settings boot-animation off    set one            settings boot-animation   show one
    ///   settings reset [key|all]       back to defaults
    ///   settings theme list            the built-in themes
    ///   settings theme matrix          switch theme       settings theme load my.json
    ///
    /// Every change is saved immediately.
    /// </summary>
    public static class SettingsCommands
    {
        private enum Kind { Toggle, Choice, Text }

        private class Setting
        {
            public string Key;
            public string Description;
            public Kind Kind;
            public Func<string[]> Choices = () => new string[0];
            public Func<string> Get;
            /// <summary>Applies a value. Returns an error message, or null when it worked.</summary>
            public Func<string, string> Set;
            public string Default;
        }

        private static readonly Dictionary<string, (ConsoleColor Prompt, ConsoleColor Dir, ConsoleColor Text, ConsoleColor Bg)> Themes =
            new Dictionary<string, (ConsoleColor, ConsoleColor, ConsoleColor, ConsoleColor)>(StringComparer.OrdinalIgnoreCase)
            {
                ["default"] = (ConsoleColor.Green, ConsoleColor.Blue, ConsoleColor.White, ConsoleColor.Black),
                ["matrix"] = (ConsoleColor.Green, ConsoleColor.DarkGreen, ConsoleColor.Green, ConsoleColor.Black),
                ["ocean"] = (ConsoleColor.Cyan, ConsoleColor.Yellow, ConsoleColor.Gray, ConsoleColor.DarkBlue),
                ["amber"] = (ConsoleColor.Yellow, ConsoleColor.DarkYellow, ConsoleColor.Yellow, ConsoleColor.Black),
                ["mono"] = (ConsoleColor.White, ConsoleColor.Gray, ConsoleColor.Gray, ConsoleColor.Black),
                ["light"] = (ConsoleColor.DarkBlue, ConsoleColor.DarkMagenta, ConsoleColor.Black, ConsoleColor.White),
            };

        private static readonly List<Setting> All = Build();

        private static string OnOff(bool value) => value ? "on" : "off";

        private static bool TryBool(string text, out bool value)
        {
            switch ((text ?? "").Trim().ToLowerInvariant())
            {
                case "on": case "true": case "yes": case "1": case "y": value = true; return true;
                case "off": case "false": case "no": case "0": case "n": value = false; return true;
                default: value = false; return false;
            }
        }

        private static Setting Toggle(string key, string description, Func<bool> get, Action<bool> set)
        {
            return new Setting
            {
                Key = key,
                Description = description,
                Kind = Kind.Toggle,
                Choices = () => new[] { "on", "off" },
                Get = () => OnOff(get()),
                Set = text =>
                {
                    if (!TryBool(text, out bool value)) return "expected on or off";
                    set(value);
                    return null;
                }
            };
        }

        private static Setting Choice(string key, string description, string[] choices, Func<string> get, Action<string> set)
        {
            return new Setting
            {
                Key = key,
                Description = description,
                Kind = Kind.Choice,
                Choices = () => choices,
                Get = get,
                Set = text =>
                {
                    string match = choices.FirstOrDefault(c => string.Equals(c, (text ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
                    if (match == null) return $"expected one of: {string.Join(", ", choices)}";
                    set(match);
                    return null;
                }
            };
        }

        private static List<Setting> Build()
        {
            var defaults = new SystemConfig();
            var list = new List<Setting>
            {
                Toggle("boot-animation", "Logo and spinner while starting up",
                    () => Kernel.Config.BootAnimation, v => Kernel.Config.BootAnimation = v),
                Toggle("quiet-boot", "Hide the kernel module log during boot",
                    () => Kernel.Config.QuietBoot, v => Kernel.Config.QuietBoot = v),
                Choice("boot-speed", "How fast the boot steps run",
                    new[] { "fast", "normal", "slow" }, () => Kernel.Config.BootSpeed, v => Kernel.Config.BootSpeed = v),
                Choice("splash", "Boot logo: your picture or the ASCII one",
                    new[] { "image", "ascii" }, () => Kernel.Config.SplashStyle, v => Kernel.Config.SplashStyle = v),
                new Setting
                {
                    Key = "theme",
                    Description = "Colour scheme (also: settings theme load file.json)",
                    Kind = Kind.Choice,
                    Choices = () => Themes.Keys.ToArray(),
                    Get = () => Kernel.Config.ThemeName,
                    Set = text =>
                    {
                        string name = (text ?? "").Trim();
                        if (!Themes.TryGetValue(name, out var theme)) return $"unknown theme '{name}' (try: {string.Join(", ", Themes.Keys)})";
                        ApplyColors(theme.Prompt, theme.Dir, theme.Text, theme.Bg, name.ToLowerInvariant());
                        return null;
                    }
                },
                Toggle("check-updates", "Look for a new release while booting",
                    () => Kernel.Config.CheckUpdatesOnBoot, v => Kernel.Config.CheckUpdatesOnBoot = v),
                Choice("update-channel", "Which releases pacman follows",
                    new[] { "stable", "beta" }, () => Kernel.Config.UpdateChannel, v => Kernel.Config.UpdateChannel = v),
                new Setting
                {
                    Key = "hostname",
                    Description = "The name shown in the prompt",
                    Kind = Kind.Text,
                    Get = () => ShellEnv.HostName,
                    Set = text =>
                    {
                        string name = (text ?? "").Trim();
                        if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?$"))
                            return "a host name is 1-63 letters, digits or '-', not starting or ending with '-'";
                        Kernel.Config.Hostname = name;
                        ShellEnv.Set("HOSTNAME", name);
                        return null;
                    }
                },
                new Setting
                {
                    Key = "registry-url",
                    Description = "Module registry address (https only)",
                    Kind = Kind.Text,
                    Get = () => ModuleRegistryClient.BaseUrl,
                    Set = text =>
                    {
                        string previous = Kernel.Config.RegistryUrl;
                        Kernel.Config.RegistryUrl = (text ?? "").Trim().TrimEnd('/');
                        if (!ModuleRegistryClient.TryBase(out _, out string error))
                        {
                            Kernel.Config.RegistryUrl = previous;
                            return error;
                        }
                        return null;
                    }
                },
            };

            list.First(s => s.Key == "boot-animation").Default = OnOff(defaults.BootAnimation);
            list.First(s => s.Key == "quiet-boot").Default = OnOff(defaults.QuietBoot);
            list.First(s => s.Key == "boot-speed").Default = defaults.BootSpeed;
            list.First(s => s.Key == "splash").Default = defaults.SplashStyle;
            list.First(s => s.Key == "theme").Default = "default";
            list.First(s => s.Key == "check-updates").Default = OnOff(defaults.CheckUpdatesOnBoot);
            list.First(s => s.Key == "update-channel").Default = defaults.UpdateChannel;
            list.First(s => s.Key == "hostname").Default = Environment.MachineName.ToLowerInvariant();
            list.First(s => s.Key == "registry-url").Default = defaults.RegistryUrl;
            return list;
        }

        private static void ApplyColors(ConsoleColor prompt, ConsoleColor dir, ConsoleColor text, ConsoleColor bg, string name)
        {
            Kernel.Config.PromptUserColor = prompt;
            Kernel.Config.PromptDirColor = dir;
            Kernel.Config.DefaultTextColor = text;
            Kernel.Config.DefaultBgColor = bg;
            Kernel.Config.ThemeName = name;
        }

        // ---- command ---------------------------------------------------------------------

        public static void Run(List<string> args)
        {
            var operands = args.ToList();

            if (operands.Count == 0)
            {
                if (CanUseMenu()) Menu();
                else List();
                return;
            }

            string first = operands[0].ToLowerInvariant();

            if (first == "list") { List(); return; }
            if (first == "reset") { Reset(operands.Skip(1).FirstOrDefault()); return; }
            if (first == "get" && operands.Count > 1) { Show(operands[1]); return; }
            if (first == "set" && operands.Count > 2) { Change(operands[1], string.Join(" ", operands.Skip(2))); return; }

            if (first == "theme" && operands.Count > 1)
            {
                string sub = operands[1].ToLowerInvariant();
                if (sub == "list") { ListThemes(); return; }
                if (sub == "load")
                {
                    if (operands.Count < 3) { Io.Error("settings", "usage: settings theme load <file.json>"); return; }
                    LoadThemeFile(operands[2]);
                    return;
                }
            }

            if (operands.Count == 1) Show(first);
            else Change(first, string.Join(" ", operands.Skip(1)));
        }

        private static Setting Find(string key) =>
            All.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));

        private static void List()
        {
            Console.WriteLine($"{"SETTING",-16}{"VALUE",-30}DESCRIPTION");
            foreach (var setting in All)
                Console.WriteLine($"{setting.Key,-16}{Clip(setting.Get(), 28),-30}{setting.Description}");
            Console.WriteLine("\nChange one with: settings <setting> <value>      Menu: run 'settings' with no arguments");
        }

        private static string Clip(string text, int max) =>
            text != null && text.Length > max ? text.Substring(0, max - 1) + "…" : text;

        private static void Show(string key)
        {
            var setting = Find(key);
            if (setting == null) { Io.Error("settings", $"no such setting '{key}' (see: settings list)"); return; }

            Console.WriteLine($"{setting.Key} = {setting.Get()}   ({setting.Description})");
            var choices = setting.Choices();
            if (choices.Length > 0) Console.WriteLine($"  values: {string.Join(", ", choices)}");
            Console.WriteLine($"  default: {setting.Default}");
        }

        private static bool Apply(Setting setting, string value, out string error)
        {
            error = setting.Set(value);
            if (error != null) return false;
            ConfigManager.SaveConfig();
            if (setting.Key == "theme") ConfigManager.ApplyTheme();
            return true;
        }

        private static void Change(string key, string value)
        {
            var setting = Find(key);
            if (setting == null) { Io.Error("settings", $"no such setting '{key}' (see: settings list)"); return; }

            if (!Apply(setting, value, out string error)) { Io.Error("settings", $"{setting.Key}: {error}"); return; }
            Console.WriteLine($"{setting.Key} = {setting.Get()}");
        }

        private static void Reset(string what)
        {
            if (string.IsNullOrEmpty(what) || what.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var setting in All.Where(s => s.Key != "hostname")) setting.Set(setting.Default);
                Kernel.Config.Hostname = "";
                ConfigManager.SaveConfig();
                ConfigManager.ApplyTheme();
                Console.WriteLine("All settings are back to their defaults.");
                return;
            }

            var one = Find(what);
            if (one == null) { Io.Error("settings", $"no such setting '{what}'"); return; }
            if (one.Key == "hostname") { Kernel.Config.Hostname = ""; ConfigManager.SaveConfig(); }
            else Apply(one, one.Default, out _);
            Console.WriteLine($"{one.Key} = {one.Get()}");
        }

        // ---- themes ----------------------------------------------------------------------

        private static void ListThemes()
        {
            Console.WriteLine($"Current theme: {Kernel.Config.ThemeName}\n");
            foreach (var theme in Themes)
            {
                Console.ForegroundColor = theme.Value.Prompt;
                Console.Write($"  {theme.Key,-10}");
                Console.ForegroundColor = theme.Value.Dir;
                Console.WriteLine($" prompt {theme.Value.Prompt}, folder {theme.Value.Dir}, text {theme.Value.Text}, background {theme.Value.Bg}");
            }
            ConfigManager.ApplyTheme(false);
            Console.WriteLine("\nSwitch with: settings theme <name>     Your own: settings theme load my-theme.json");
            Console.WriteLine("A theme file looks like:  { \"name\": \"mine\", \"prompt\": \"Magenta\", \"dir\": \"Cyan\", \"text\": \"White\", \"bg\": \"Black\" }");
        }

        private static void LoadThemeFile(string pathArg)
        {
            string path = PathUtil.Resolve(pathArg);
            if (!File.Exists(path)) { Io.Error("settings", $"{pathArg}: no such file"); return; }
            if (new FileInfo(path).Length > 4096) { Io.Error("settings", "a theme file is a few lines - this one is far too large"); return; }

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path),
                    new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                var root = doc.RootElement;

                ConsoleColor Read(string key, ConsoleColor fallback)
                {
                    if (!root.TryGetProperty(key, out var e) || e.ValueKind != JsonValueKind.String) return fallback;
                    if (!Enum.TryParse(e.GetString(), true, out ConsoleColor color) || !Enum.IsDefined(typeof(ConsoleColor), color))
                        throw new FormatException($"\"{key}\": '{e.GetString()}' is not a colour ({string.Join(", ", Enum.GetNames(typeof(ConsoleColor)))})");
                    return color;
                }

                var current = Kernel.Config;
                var prompt = Read("prompt", current.PromptUserColor);
                var dir = Read("dir", current.PromptDirColor);
                var text = Read("text", current.DefaultTextColor);
                var bg = Read("bg", current.DefaultBgColor);

                if (text == bg) { Io.Error("settings", "the text and background colours are the same - you couldn't read anything"); return; }

                string name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : Path.GetFileNameWithoutExtension(path);
                name = new string((name ?? "custom").Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').Take(24).ToArray());
                if (name.Length == 0) name = "custom";

                ApplyColors(prompt, dir, text, bg, name);
                ConfigManager.SaveConfig();
                ConfigManager.ApplyTheme();
                Console.WriteLine($"Theme '{name}' loaded.");
            }
            catch (Exception ex)
            {
                Io.Error("settings", $"{pathArg}: {ex.Message}");
            }
        }

        // ---- interactive menu --------------------------------------------------------------

        private static bool CanUseMenu()
        {
            try
            {
                return !Console.IsInputRedirected && !Console.IsOutputRedirected && ConsoleHost.Height >= All.Count + 7 && ConsoleHost.Width >= 64;
            }
            catch { return false; }
        }

        private static void Menu()
        {
            int selected = 0;
            string status = "";
            bool statusIsError = false;

            ConsoleHost.SetCursorVisible(false);
            try
            {
                while (true)
                {
                    DrawMenu(selected, status, statusIsError);
                    status = "";
                    statusIsError = false;

                    var key = Console.ReadKey(true);
                    var setting = All[selected];

                    switch (key.Key)
                    {
                        case ConsoleKey.UpArrow: selected = (selected + All.Count - 1) % All.Count; break;
                        case ConsoleKey.DownArrow: selected = (selected + 1) % All.Count; break;
                        case ConsoleKey.Home: selected = 0; break;
                        case ConsoleKey.End: selected = All.Count - 1; break;

                        case ConsoleKey.Escape:
                        case ConsoleKey.Q:
                            return;

                        case ConsoleKey.R:
                            if (setting.Key == "hostname") { Kernel.Config.Hostname = ""; ConfigManager.SaveConfig(); }
                            else Apply(setting, setting.Default, out _);
                            status = $"{setting.Key} reset to {setting.Get()}";
                            break;

                        case ConsoleKey.LeftArrow:
                        case ConsoleKey.RightArrow:
                        case ConsoleKey.Enter:
                        case ConsoleKey.Spacebar:
                            if (setting.Kind == Kind.Text)
                            {
                                if (key.Key == ConsoleKey.LeftArrow || key.Key == ConsoleKey.RightArrow) break;
                                string typed = PromptText(setting);
                                if (typed == null) break;
                                if (Apply(setting, typed, out string error)) status = $"{setting.Key} = {setting.Get()}";
                                else { status = error; statusIsError = true; }
                            }
                            else
                            {
                                var choices = setting.Choices();
                                int index = Array.FindIndex(choices, c => string.Equals(c, setting.Get(), StringComparison.OrdinalIgnoreCase));
                                int step = key.Key == ConsoleKey.LeftArrow ? -1 : 1;
                                string next = choices[((index < 0 ? 0 : index) + step + choices.Length) % choices.Length];
                                Apply(setting, next, out _);
                                status = $"{setting.Key} = {setting.Get()}";
                            }
                            break;
                    }
                }
            }
            finally
            {
                ConsoleHost.SetCursorVisible(true);
                ConfigManager.ApplyTheme();
            }
        }

        private static string PromptText(Setting setting)
        {
            int row = ConsoleHost.Height - 2;
            ConsoleHost.WriteAt(0, row, ConsoleHost.FullLine($" New value for {setting.Key} (empty = cancel): "));
            ConsoleHost.SetCursor(Math.Min(ConsoleHost.Width - 2, 40 + setting.Key.Length), row);
            ConsoleHost.SetCursorVisible(true);
            string text = Console.ReadLine();
            ConsoleHost.SetCursorVisible(false);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }

        private static void DrawMenu(int selected, string status, bool statusIsError)
        {
            int width = Math.Min(ConsoleHost.Width - 1, 96);
            int keyCol = 2, valueCol = 20, descCol = 40;

            Console.BackgroundColor = Kernel.Config.DefaultBgColor;
            Console.ForegroundColor = Kernel.Config.DefaultTextColor;
            try { Console.Clear(); } catch { }

            Console.ForegroundColor = Kernel.Config.PromptUserColor;
            ConsoleHost.WriteAt(0, 0, "┌" + new string('─', width - 2) + "┐");
            string title = $" StyleOS {Kernel.Version} - Settings ";
            ConsoleHost.WriteAt(Math.Max(2, (width - title.Length) / 2), 0, title);
            ConsoleHost.WriteAt(0, 1, "│" + new string(' ', width - 2) + "│");
            for (int i = 0; i < All.Count; i++) ConsoleHost.WriteAt(0, 2 + i, "│" + new string(' ', width - 2) + "│");
            ConsoleHost.WriteAt(0, 2 + All.Count, "└" + new string('─', width - 2) + "┘");

            for (int i = 0; i < All.Count; i++)
            {
                var setting = All[i];
                int row = 2 + i;
                bool isSelected = i == selected;

                if (isSelected)
                {
                    Console.BackgroundColor = Kernel.Config.DefaultTextColor;
                    Console.ForegroundColor = Kernel.Config.DefaultBgColor;
                    ConsoleHost.WriteAt(1, row, new string(' ', width - 2));
                }
                else
                {
                    Console.BackgroundColor = Kernel.Config.DefaultBgColor;
                    Console.ForegroundColor = Kernel.Config.DefaultTextColor;
                }

                string value = setting.Kind == Kind.Text ? Clip(setting.Get(), 18) : $"< {setting.Get()} >";
                ConsoleHost.WriteAt(keyCol, row, (isSelected ? "> " : "  ") + setting.Key);
                ConsoleHost.WriteAt(valueCol + 1, row, Clip(value, 18));
                ConsoleHost.WriteAt(descCol, row, Clip(setting.Description, width - descCol - 2));
            }

            Console.BackgroundColor = Kernel.Config.DefaultBgColor;
            Console.ForegroundColor = ConsoleColor.DarkGray;
            ConsoleHost.WriteAt(1, ConsoleHost.Height - 4, " Up/Down  choose      Left/Right/Enter  change      R  reset this one      Esc  done");
            ConsoleHost.WriteAt(1, ConsoleHost.Height - 3, " Everything is saved the moment you change it.");

            if (status.Length > 0)
            {
                Console.ForegroundColor = statusIsError ? ConsoleColor.Red : ConsoleColor.Green;
                ConsoleHost.WriteAt(1, ConsoleHost.Height - 2, " " + status);
            }
            Console.ForegroundColor = Kernel.Config.DefaultTextColor;
        }
    }
}
