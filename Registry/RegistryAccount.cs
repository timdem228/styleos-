using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace StyleOS
{
    public class RegistrySession
    {
        public string Url { get; set; }
        public string Username { get; set; }
        public string Token { get; set; }
    }

    /// <summary>
    /// Registry accounts: module reg / login / logout / whoami. Only publishing needs one -
    /// searching, downloading and installing stay open to everybody.
    ///
    /// The password goes to the server over HTTPS and is hashed there (password_hash); the
    /// client keeps only a session token, in .styleos/registry_session.json, which the
    /// server can revoke (module logout) and which expires on its own.
    /// </summary>
    public static class RegistryAccount
    {
        private static readonly string SessionFile = Path.Combine(Kernel.SysDir, "registry_session.json");

        public static RegistrySession LoadSession()
        {
            try
            {
                if (!File.Exists(SessionFile)) return null;
                var session = JsonSerializer.Deserialize<RegistrySession>(File.ReadAllText(SessionFile));
                if (session == null || string.IsNullOrEmpty(session.Token) || string.IsNullOrEmpty(session.Username)) return null;
                // A session belongs to the registry it was issued by.
                return string.Equals(session.Url?.TrimEnd('/'), ModuleRegistryClient.BaseUrl, StringComparison.OrdinalIgnoreCase) ? session : null;
            }
            catch { return null; }
        }

        private static void SaveSession(RegistrySession session)
        {
            try
            {
                Directory.CreateDirectory(Kernel.SysDir);
                File.WriteAllText(SessionFile, JsonSerializer.Serialize(session));
            }
            catch (Exception ex) { SystemLogger.Log("REGISTRY", "Cannot save session: " + ex.Message); }
        }

        private static void ClearSession()
        {
            try { if (File.Exists(SessionFile)) File.Delete(SessionFile); } catch { }
        }

        public static async Task Register()
        {
            if (!ModuleRegistryClient.TryBase(out _, out string baseError)) { Io.Error("module", baseError); return; }

            Console.WriteLine($":: Creating an account on {ModuleRegistryClient.BaseUrl}");
            Console.WriteLine("   To keep the registry free of abuse, bans apply to a device, not just an account.");
            Console.WriteLine("   A hashed device ID (made from your CPU / motherboard / BIOS identifiers - it can't be");
            Console.WriteLine("   turned back into them) is sent when you register, log in and publish.");
            Console.Write("   Continue? [y/N]: ");
            string agree = Console.ReadLine()?.Trim().ToLowerInvariant();
            if (agree != "y" && agree != "yes") { Console.WriteLine("Cancelled."); return; }

            Console.Write("Choose a username (3-24 letters, digits, - or _): ");
            string username = Console.ReadLine()?.Trim();
            if (string.IsNullOrEmpty(username)) { Io.Error("module", "registration cancelled"); return; }

            Console.Write("Choose a password (at least 8 characters): ");
            string password = AuthSystem.ReadPassword();
            Console.Write("\nRetype password: ");
            string confirm = AuthSystem.ReadPassword();
            Console.WriteLine();

            if (password != confirm) { Io.Error("module", "passwords do not match"); return; }
            if (password.Length < 8) { Io.Error("module", "the password must be at least 8 characters"); return; }

            var reply = await ModuleRegistryClient.Post("/profiles/register", form =>
            {
                form.Add(new StringContent(username), "username");
                form.Add(new StringContent(password), "password");
                form.Add(new StringContent(HardwareFingerprint.Get()), "hwid");
            });
            if (reply == null) return;

            if (reply.Ok)
            {
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($":: {reply.Message ?? "Account created."}");
                Console.ResetColor();
                ConfigManager.ApplyTheme(false);
                Console.WriteLine("   Log in with: module login");
            }
            else Io.Error("module", reply.Message ?? "registration failed");
        }

        public static async Task Login()
        {
            if (!ModuleRegistryClient.TryBase(out _, out string baseError)) { Io.Error("module", baseError); return; }

            Console.Write("Username: ");
            string username = Console.ReadLine()?.Trim();
            if (string.IsNullOrEmpty(username)) { Io.Error("module", "login cancelled"); return; }

            Console.Write("Password: ");
            string password = AuthSystem.ReadPassword();
            Console.WriteLine();

            var reply = await ModuleRegistryClient.Post("/profiles/login", form =>
            {
                form.Add(new StringContent(username), "username");
                form.Add(new StringContent(password), "password");
                form.Add(new StringContent(HardwareFingerprint.Get()), "hwid");
            });
            if (reply == null) return;

            string token = reply.Json.HasValue && reply.Json.Value.TryGetProperty("token", out var t) ? t.GetString() : null;
            if (!reply.Ok || string.IsNullOrEmpty(token))
            {
                Io.Error("module", reply.Message ?? "login failed");
                return;
            }

            SaveSession(new RegistrySession { Url = ModuleRegistryClient.BaseUrl, Username = username, Token = token });
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($":: Logged in as {username}.");
            Console.ResetColor();
            ConfigManager.ApplyTheme(false);
        }

        public static async Task Logout()
        {
            var session = LoadSession();
            if (session != null)
            {
                // Best effort: revoke the token on the server too, not just forget it here.
                await ModuleRegistryClient.Post("/profiles/logout", form =>
                {
                    form.Add(new StringContent(session.Username), "username");
                    form.Add(new StringContent(session.Token), "token");
                }, quiet: true);
            }
            ClearSession();
            Console.WriteLine(":: Logged out.");
        }

        public static void WhoAmI()
        {
            var session = LoadSession();
            Console.WriteLine(session == null
                ? $"Not logged in to {ModuleRegistryClient.BaseUrl}. Try: module login"
                : $"{session.Username} ({session.Url})");
        }
    }
}
