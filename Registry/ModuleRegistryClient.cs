using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace StyleOS
{
    public class RegistryModuleInfo
    {
        public string Name;
        public string Version;
        public string Description = "";
        public string Owner = "";
        public List<string> Versions = new List<string>();
        public List<string> Permissions = new List<string>();
    }

    public class DownloadResult
    {
        public string Folder;    // where setup.module is
        public string TempRoot;  // delete this when done
        public string Version;
    }

    public class RegistryReply
    {
        public bool Ok;
        public int Status;
        public string Message;
        public JsonElement? Json;
    }

    /// <summary>
    /// Talks to the module registry (default https://styleapi.timd.site): search, info,
    /// download, publish. Everything coming back is treated as untrusted - the archive is
    /// checked against the checksum the server states, inspected before it is unpacked, and
    /// then goes through exactly the same validation and approval as a folder from disk.
    /// </summary>
    public static class ModuleRegistryClient
    {
        public const string DefaultUrl = "https://styleapi.timd.site";
        private const long MaxDownloadBytes = 25L * 1024 * 1024;

        public static string BaseUrl =>
            (string.IsNullOrWhiteSpace(Kernel.Config.RegistryUrl) ? DefaultUrl : Kernel.Config.RegistryUrl.Trim()).TrimEnd('/');

        /// <summary>HTTPS only - the one exception is a registry on this very machine, for
        /// developing or testing a server.</summary>
        public static bool TryBase(out Uri uri, out string error)
        {
            error = null;
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out uri))
            {
                error = $"the registry address '{BaseUrl}' is not a valid URL (see: settings registry-url)";
                return false;
            }

            bool loopback = uri.IsLoopback;
            if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && loopback))
            {
                error = "the registry address must use https:// (plain http is only accepted for localhost)";
                return false;
            }
            return true;
        }

        private static HttpClient NewClient(TimeSpan timeout)
        {
            var client = new HttpClient { Timeout = timeout };
            client.DefaultRequestHeaders.Add("User-Agent", $"StyleOS/{Kernel.Version}");
            client.DefaultRequestHeaders.Add("Accept", "application/json, application/zip");
            return client;
        }

        /// <summary>One line of what a server actually said, for error messages: tags and
        /// whitespace squeezed out, cut short.</summary>
        private static string Snippet(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return "(empty reply)";
            string text = System.Text.RegularExpressions.Regex.Replace(body, "<[^>]+>", " ");
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
            return text.Length > 160 ? text.Substring(0, 160) + "..." : text;
        }

        private static RegistryReply ParseReply(HttpResponseMessage response, string body)
        {
            var reply = new RegistryReply { Status = (int)response.StatusCode };
            try
            {
                // A byte-order mark or stray whitespace in front of the JSON (a PHP file saved
                // with a BOM does this) shouldn't make a good answer unreadable.
                var doc = JsonDocument.Parse((body ?? "").TrimStart('\uFEFF', ' ', '\t', '\r', '\n'));
                reply.Json = doc.RootElement.Clone();
                string status = doc.RootElement.TryGetProperty("status", out var s) ? s.GetString() : null;
                reply.Message = doc.RootElement.TryGetProperty("message", out var m) ? m.GetString() : null;
                reply.Ok = response.IsSuccessStatusCode && status == "ok";
            }
            catch
            {
                string server = response.Headers.Server != null ? response.Headers.Server.ToString() : "unknown";
                reply.Ok = false;
                reply.Message = $"the registry did not answer in the expected format (HTTP {(int)response.StatusCode}, server: {server}). It said: {Snippet(body)}";
                SystemLogger.Log("REGISTRY", $"Unreadable reply, HTTP {(int)response.StatusCode}, server {server}: {(body ?? "").Substring(0, Math.Min(2000, (body ?? "").Length))}");
            }
            return reply;
        }

        /// <summary>
        /// A multipart body with the boundary written WITHOUT quotes. .NET quotes it by default
        /// (boundary="..."), which is valid, but some firewalls and proxies in front of shared
        /// hosting choke on that and answer 400 before PHP ever sees the request.
        /// </summary>
        private static MultipartFormDataContent NewForm()
        {
            string boundary = "styleos-" + Guid.NewGuid().ToString("N");
            var form = new MultipartFormDataContent(boundary);
            form.Headers.Remove("Content-Type");
            form.Headers.TryAddWithoutValidation("Content-Type", "multipart/form-data; boundary=" + boundary);
            return form;
        }

        public static async Task<RegistryReply> Post(string path, Action<MultipartFormDataContent> fill, bool quiet = false)
        {
            if (!TryBase(out _, out string baseError)) { if (!quiet) Io.Error("module", baseError); return null; }

            try
            {
                using var client = NewClient(TimeSpan.FromSeconds(60));
                using var form = NewForm();
                fill(form);
                using var response = await client.PostAsync(BaseUrl + path, form);
                return ParseReply(response, await response.Content.ReadAsStringAsync());
            }
            catch (Exception ex)
            {
                if (!quiet) Io.Error("module", $"could not reach the registry ({BaseUrl}): {ex.Message}");
                return null;
            }
        }

        private static async Task<RegistryReply> Get(string pathAndQuery)
        {
            if (!TryBase(out _, out string baseError)) { Io.Error("module", baseError); return null; }

            try
            {
                using var client = NewClient(TimeSpan.FromSeconds(30));
                using var response = await client.GetAsync(BaseUrl + pathAndQuery);
                return ParseReply(response, await response.Content.ReadAsStringAsync());
            }
            catch (Exception ex)
            {
                Io.Error("module", $"could not reach the registry ({BaseUrl}): {ex.Message}");
                return null;
            }
        }

        private static List<string> StringList(JsonElement parent, string property)
        {
            var list = new List<string>();
            if (parent.TryGetProperty(property, out var array) && array.ValueKind == JsonValueKind.Array)
                foreach (var item in array.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String) list.Add(item.GetString());
            return list;
        }

        private static RegistryModuleInfo ReadInfo(JsonElement e) => new RegistryModuleInfo
        {
            Name = e.TryGetProperty("name", out var n) ? n.GetString() : "",
            Version = e.TryGetProperty("version", out var v) ? v.GetString() : (e.TryGetProperty("latest", out var l) ? l.GetString() : ""),
            Description = e.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "",
            Owner = e.TryGetProperty("owner", out var o) ? o.GetString() ?? "" : "",
            Versions = StringList(e, "versions"),
            Permissions = StringList(e, "permissions")
        };

        public static async Task<List<RegistryModuleInfo>> Search(string query)
        {
            var reply = await Get("/modules/search?q=" + Uri.EscapeDataString(query ?? ""));
            if (reply == null) return null;
            if (!reply.Ok || !reply.Json.HasValue) { Io.Error("module", reply.Message ?? "search failed"); return null; }

            var list = new List<RegistryModuleInfo>();
            if (reply.Json.Value.TryGetProperty("modules", out var modules) && modules.ValueKind == JsonValueKind.Array)
                foreach (var item in modules.EnumerateArray()) list.Add(ReadInfo(item));
            return list;
        }

        public static async Task<RegistryModuleInfo> Info(string name)
        {
            var reply = await Get("/modules/info?name=" + Uri.EscapeDataString(name));
            if (reply == null) return null;
            if (!reply.Ok || !reply.Json.HasValue)
            {
                Io.Error("module", reply.Status == 404 ? $"'{name}' is not in the registry" : (reply.Message ?? "lookup failed"));
                return null;
            }
            return ReadInfo(reply.Json.Value);
        }

        /// <summary>Downloads, verifies and unpacks a module into a fresh temp folder.</summary>
        public static async Task<DownloadResult> Download(string name, string version)
        {
            if (!TryBase(out _, out string baseError)) { Io.Error("module", baseError); return null; }

            string query = "?name=" + Uri.EscapeDataString(name) + (version != null ? "&version=" + Uri.EscapeDataString(version) : "");
            byte[] data;
            string expectedHash;
            string gotVersion;

            try
            {
                using var client = NewClient(TimeSpan.FromMinutes(2));
                using var response = await client.GetAsync(BaseUrl + "/modules/download" + query, HttpCompletionOption.ResponseHeadersRead);

                if (!response.IsSuccessStatusCode)
                {
                    string body = await response.Content.ReadAsStringAsync();
                    var reply = ParseReply(response, body);
                    Io.Error("module", (int)response.StatusCode == 404
                        ? $"'{name}{(version != null ? "@" + version : "")}' was not found in the registry"
                        : (reply.Message ?? $"download failed (HTTP {(int)response.StatusCode})"));
                    return null;
                }

                if (response.Content.Headers.ContentLength > MaxDownloadBytes)
                {
                    Io.Error("module", "the registry sent a file that is far larger than any module should be - refusing it");
                    return null;
                }

                expectedHash = response.Headers.TryGetValues("X-Content-SHA256", out var h) ? h.FirstOrDefault()?.Trim().ToLowerInvariant() : null;
                gotVersion = response.Headers.TryGetValues("X-Module-Version", out var v) ? v.FirstOrDefault()?.Trim() : version;

                using var stream = await response.Content.ReadAsStreamAsync();
                using var buffer = new MemoryStream();
                var chunk = new byte[81920];
                int read;
                while ((read = await stream.ReadAsync(chunk, 0, chunk.Length)) > 0)
                {
                    buffer.Write(chunk, 0, read);
                    if (buffer.Length > MaxDownloadBytes) { Io.Error("module", "the download is larger than allowed - aborting"); return null; }
                }
                data = buffer.ToArray();
            }
            catch (Exception ex)
            {
                Io.Error("module", $"could not reach the registry ({BaseUrl}): {ex.Message}");
                return null;
            }

            if (string.IsNullOrEmpty(expectedHash))
            {
                Io.Error("module", "the registry did not state a checksum for this download - refusing to install it");
                return null;
            }
            using (var sha = SHA256.Create())
            {
                var sb = new StringBuilder();
                foreach (byte b in sha.ComputeHash(data)) sb.Append(b.ToString("x2"));
                if (!string.Equals(sb.ToString(), expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    Io.Error("module", "CHECKSUM MISMATCH - the download is not what the registry said it would be. Nothing was installed.");
                    SystemLogger.Log("REGISTRY", $"Checksum mismatch downloading {name}");
                    return null;
                }
            }

            string tempRoot = Path.Combine(Path.GetTempPath(), "styleos_dl_" + Guid.NewGuid().ToString("N"));
            try
            {
                // Look inside before unpacking anything: entry count, total unpacked size, and
                // names that try to leave the folder.
                using (var archive = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read))
                {
                    if (archive.Entries.Count > ModuleRules.MaxFiles) { Io.Error("module", "the archive contains too many files - refusing it"); return null; }
                    long total = 0;
                    foreach (var entry in archive.Entries)
                    {
                        total += entry.Length;
                        string n = entry.FullName;
                        if (n.Contains("..") || n.StartsWith("/") || n.StartsWith("\\") || n.Contains(":") || n.Contains("\\"))
                        {
                            Io.Error("module", $"the archive contains an unsafe path ('{n}') - refusing it");
                            return null;
                        }
                    }
                    if (total > ModuleRules.MaxBytes) { Io.Error("module", "the archive would unpack to more than the allowed size - refusing it"); return null; }
                }

                Directory.CreateDirectory(tempRoot);
                ZipFile.ExtractToDirectory(new MemoryStream(data), tempRoot);
                return new DownloadResult { Folder = tempRoot, TempRoot = tempRoot, Version = gotVersion };
            }
            catch (Exception ex)
            {
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
                Io.Error("module", $"could not unpack the download: {ex.Message}");
                return null;
            }
        }

        // ---- request bodies -----------------------------------------------------------------

        /// <summary>
        /// A form field written the way curl and browsers write it:
        ///   Content-Disposition: form-data; name="x"        (name in quotes, nothing else)
        /// .NET's default adds "Content-Type: text/plain; charset=utf-8" to every field and leaves
        /// the name unquoted - valid, but unusual enough that some firewalls reject the request.
        /// </summary>
        private static void AddField(MultipartFormDataContent form, string name, string value)
        {
            var content = new StringContent(value, new UTF8Encoding(false));
            content.Headers.ContentType = null;
            content.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("form-data")
            {
                Name = "\"" + name + "\""
            };
            form.Add(content);
        }

        private static void FillPush(MultipartFormDataContent form, RegistrySession session, ValidatedModule module, byte[] archive, bool asFile)
        {
            AddField(form, "username", session.Username);
            AddField(form, "token", session.Token);
            AddField(form, "hwid", HardwareFingerprint.Get());
            AddField(form, "name", module.Manifest.Name);
            AddField(form, "version", module.Manifest.Version);

            if (asFile)
            {
                // Exactly curl's wording: Content-Disposition first, quoted name and file name, and
                // none of the extra filename*=utf-8''... parameter .NET adds on its own (the usual
                // reason a firewall answers an upload from a .NET program with a bare 400).
                var file = new ByteArrayContent(archive);
                file.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("form-data")
                {
                    Name = "\"archive\"",
                    FileName = "\"" + module.Manifest.Name + "-" + module.Manifest.Version + ".zip\""
                };
                file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/zip");
                form.Add(file);
            }
            else
            {
                AddField(form, "archive_b64", Convert.ToBase64String(archive));
            }
        }

        // ---- publishing -----------------------------------------------------------------

        public static async Task Publish(ValidatedModule module, RegistrySession session)
        {
            byte[] archive;
            try { archive = BuildArchive(module.Folder, NormalizedManifest(module)); }
            catch (Exception ex) { Io.Error("push", $"could not pack the module: {ex.Message}"); return; }

            if (archive.Length > PythonModules.MaxPushBytes)
            {
                Io.Error("push", $"the packed archive is {PathUtil.HumanSize(archive.Length)} - over the {PathUtil.HumanSize(PythonModules.MaxPushBytes)} limit");
                return;
            }
            Console.WriteLine($":: Packed {PathUtil.HumanSize(archive.Length)}, uploading to {BaseUrl}...");

            var reply = await Post("/modules/push", form => FillPush(form, session, module, archive, asFile: true));

            // Some firewalls in front of shared hosting refuse a file part outright. If the reply
            // is not the registry's own JSON, try once more with the archive sent as an ordinary
            // text field instead (base64) - no file part for a rule to object to.
            if (reply != null && !reply.Json.HasValue && reply.Status >= 400 && reply.Status < 500)
            {
                Console.WriteLine(":: Something in front of the registry refused the file upload - trying again without a file part...");
                reply = await Post("/modules/push", form => FillPush(form, session, module, archive, asFile: false));
            }
            if (reply == null) return;

            if (reply.Ok)
            {
                bool first = reply.Json.HasValue && reply.Json.Value.TryGetProperty("first_push", out var f) && f.ValueKind == JsonValueKind.True;
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($":: Published {module.Manifest.Name} v{module.Manifest.Version}{(first ? " (first release - the name is now yours)" : "")}.");
                Console.ResetColor();
                ConfigManager.ApplyTheme(false);
                Console.WriteLine($"   Anyone can now install it with: module install {module.Manifest.Name}");
                SystemLogger.Log("REGISTRY", $"Published {module.Manifest.Name} v{module.Manifest.Version}");
            }
            else
            {
                Io.Error("push", reply.Message ?? "the registry refused the upload");
                if (reply.Status == 401) Console.WriteLine("   (your session may have expired - run: module login)");
            }
        }

        /// <summary>
        /// setup.module exactly as the server wants to read it: strict JSON, UTF-8, no byte-order
        /// mark. This client reads the file leniently (comments, trailing commas, a BOM, UTF-16 -
        /// all easy to get from Notepad or PowerShell), the server's parser does not, so what
        /// gets published is a clean rewrite of what was validated, not the raw file.
        /// </summary>
        private static string NormalizedManifest(ValidatedModule module)
        {
            var m = module.Manifest;
            var data = new Dictionary<string, object>
            {
                ["name"] = m.Name,
                ["version"] = m.Version,
                ["description"] = m.Description ?? "",
                ["entry"] = module.Entry,
                ["requires"] = module.Requires,
                ["permissions"] = module.Permissions
            };
            if (module.TimeoutSeconds > 0) data["timeout_seconds"] = module.TimeoutSeconds;
            if (module.MemoryMb > 0) data["memory_mb"] = module.MemoryMb;
            return JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
        }

        /// <summary>The module as a zip: files at the root, nothing that is only runtime
        /// leftovers, and no links followed. The root setup.module is replaced by
        /// <paramref name="manifestJson"/>.</summary>
        private static byte[] BuildArchive(string folder, string manifestJson)
        {
            using var buffer = new MemoryStream();
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
            {
                var entry = zip.CreateEntry("setup.module", CompressionLevel.Optimal);
                using (var stream = entry.Open())
                {
                    var bytes = new UTF8Encoding(false).GetBytes(manifestJson);
                    stream.Write(bytes, 0, bytes.Length);
                }
                AddTree(zip, folder, folder, true);
            }
            return buffer.ToArray();
        }

        private static void AddTree(ZipArchive zip, string root, string current, bool top)
        {
            foreach (var entry in new DirectoryInfo(current).EnumerateFileSystemInfos())
            {
                if (entry.LinkTarget != null) continue;

                if (entry is DirectoryInfo dir)
                {
                    if (top && ModuleRules.IsSkippedTopLevel(dir.Name)) continue;
                    if (dir.Name == "__pycache__" || dir.Name == ".git") continue;
                    AddTree(zip, root, dir.FullName, false);
                }
                else if (!ModuleRules.IsSkippedFile(entry.Name))
                {
                    string name = Path.GetRelativePath(root, entry.FullName).Replace('\\', '/');
                    if (name == "setup.module") continue;   // written separately, normalised
                    zip.CreateEntryFromFile(entry.FullName, name, CompressionLevel.Optimal);
                }
            }
        }
    }
}
