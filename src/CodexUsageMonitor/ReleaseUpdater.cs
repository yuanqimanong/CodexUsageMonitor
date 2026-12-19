using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace CodexUsageMonitor
{
    internal sealed class ReleaseUpdater
    {
        private const string Repository = "yuanqimanong/CodexUsageMonitor";
        private const string Latest = "https://api.github.com/repos/" + Repository + "/releases/latest";
        private const string FileName = "CodexUsageMonitor.exe";
        private const string SignalPrefix = @"Local\CodexUsageMonitor-Update-";
        private const int MaxBinary = 32 * 1024 * 1024;
        public Version Version { get; private set; }
        public bool? MatchesPublishedFile { get; private set; }
        private string digest;

        public static ReleaseUpdater Check()
        {
            var current = new Version(BuildInfo.Version);
            var release = Parse(Encoding.UTF8.GetString(Fetch(Latest, 1024 * 1024)), current);
            if (release != null && release.Version == current)
            {
                release.VerifyManifest();
                release.MatchesPublishedFile = release.Matches(File.ReadAllBytes(Assembly.GetExecutingAssembly().Location));
            }
            return release;
        }

        internal static ReleaseUpdater Parse(string json, Version current)
        {
            var release = JsonValue.AsObject(new JavaScriptSerializer().DeserializeObject(json));
            string tag = JsonValue.GetString(release, "tag_name") ?? "";
            Version version;
            if (!Equals(JsonValue.Get(release, "draft"), false) || !Equals(JsonValue.Get(release, "prerelease"), false) ||
                !Regex.IsMatch(tag, @"\Av[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\z") ||
                !System.Version.TryParse(tag.Substring(1), out version) || tag != "v" + version)
                throw new InvalidDataException("Invalid release metadata.");
            if (version < current) return null;
            var files = JsonValue.Get(release, "assets") as object[];
            if (files == null) throw new InvalidDataException();
            var executable = files.Select(JsonValue.AsObject).Single(x => JsonValue.GetString(x, "name") == FileName);
            string hash = JsonValue.GetString(executable, "digest") ?? "";
            if (!Regex.IsMatch(hash, @"\Asha256:[0-9a-fA-F]{64}\z")) throw new InvalidDataException();
            return new ReleaseUpdater { Version = version, digest = hash.Substring(7) };
        }

        private string VerifyManifest()
        {
            // Construct both URLs locally. Never treat release text or an asset
            // name supplied by a server as an executable path or command.
            string root = "https://github.com/" + Repository + "/releases/download/v" + Version + "/";
            string manifest = Encoding.UTF8.GetString(Fetch(root + "SHA256SUMS.txt", 16384));
            CheckManifest(manifest);
            return root;
        }

        public byte[] Download()
        {
            byte[] bytes = Fetch(VerifyManifest() + FileName, MaxBinary);
            VerifyHash(bytes);
            return bytes;
        }

        internal void CheckManifest(string text)
        {
            var lines = text.TrimStart('\uFEFF').Split('\n').Select(line => line.TrimEnd('\r'))
                .Where(line => line.EndsWith(" *" + FileName, StringComparison.Ordinal)).ToArray();
            if (lines.Length != 1 || !string.Equals(lines[0], digest + " *" + FileName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Release checksums disagree.");
        }

        internal bool Matches(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                return bytes.Length > 0 && bytes.Length <= MaxBinary &&
                    string.Equals(BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", ""), digest,
                        StringComparison.OrdinalIgnoreCase);
        }

        private void VerifyHash(byte[] bytes)
        {
            if (!Matches(bytes)) throw new InvalidDataException("Invalid executable digest.");
        }

        internal static bool Allowed(Uri url)
        {
            return url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && url.UserInfo.Length == 0 &&
                (url.Host == "api.github.com" || url.Host == "github.com" ||
                 url.Host == "release-assets.githubusercontent.com" || url.Host == "objects.githubusercontent.com");
        }

        private static byte[] Fetch(string address, int limit)
        {
            // .NET 4.0's default protocol list can predate TLS 1.2.
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
            Uri url = new Uri(address);
            for (int hop = 0; hop < 5 && Allowed(url); hop++)
            {
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.AllowAutoRedirect = false;
                request.UserAgent = "CodexUsageMonitor/" + BuildInfo.Version;
                request.Timeout = request.ReadWriteTimeout = 15000;
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    if ((int)response.StatusCode >= 300 && (int)response.StatusCode < 400)
                    {
                        url = new Uri(url, response.Headers["Location"]);
                        continue;
                    }
                    if (response.StatusCode != HttpStatusCode.OK || response.ContentLength > limit)
                        throw new InvalidDataException();
                    using (var input = response.GetResponseStream())
                    using (var buffer = new MemoryStream())
                    {
                        byte[] block = new byte[16384];
                        int count;
                        while ((count = input.Read(block, 0, block.Length)) > 0)
                        {
                            if (buffer.Length + count > limit) throw new InvalidDataException();
                            buffer.Write(block, 0, count);
                        }
                        return buffer.ToArray();
                    }
                }
            }
            throw new InvalidDataException("Unexpected download redirect.");
        }

        internal static bool Portable(string path)
        {
            string folder = Path.GetDirectoryName(path);
            if (!string.Equals(Path.GetFileName(path), FileName, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(@"\\", StringComparison.Ordinal) ||
                new DriveInfo(Path.GetPathRoot(path)).DriveType != DriveType.Fixed ||
                File.Exists(Path.Combine(folder, ".codex-usage-monitor-install.json")) ||
                File.Exists(Path.Combine(folder, @"..\.codex-plugin\plugin.json"))) return false;
            for (string current = path; current != null; current = Path.GetDirectoryName(current))
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
            return true;
        }

        public void Install(byte[] bytes)
        {
            Replace(Assembly.GetExecutingAssembly().Location, bytes, StartReplacement);
        }

        internal void Replace(string path, byte[] bytes, Action<string> start)
        {
            if (!Portable(path) || Version <= new Version(BuildInfo.Version))
                throw new InvalidOperationException("Only newer portable builds can be installed.");
            VerifyHash(bytes);
            string suffix = Guid.NewGuid().ToString("N");
            string stage = path + "." + suffix + ".tmp";
            string backup = path + "." + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "." + suffix.Substring(0, 8) + ".bak";
            try
            {
                using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    output.Write(bytes, 0, bytes.Length);
                    output.Flush(true);
                }
                AssemblyName name = AssemblyName.GetAssemblyName(stage);
                if (name.Name != "CodexUsageMonitor" || name.Version != new Version(Version.Major, Version.Minor, Version.Build, 0))
                    throw new InvalidDataException("Executable version does not match the release.");
                File.Replace(stage, path, backup);
                try
                {
                    using (var guard = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        VerifyHash(File.ReadAllBytes(path));
                        start(path);
                    }
                }
                catch
                {
                    // The running image still maps the backup. Copy, then replace.
                    File.Copy(backup, stage);
                    File.Replace(stage, path, null);
                    throw;
                }
            }
            finally { if (File.Exists(stage)) File.Delete(stage); }
        }

        private static void StartReplacement(string path)
        {
            string key = Guid.NewGuid().ToString("N");
            using (var ready = new EventWaitHandle(false, EventResetMode.ManualReset, SignalPrefix + key))
            using (var self = Process.GetCurrentProcess())
            using (var child = Process.Start(new ProcessStartInfo(path, "--after-update " + self.Id + " " + key)
                { WorkingDirectory = Path.GetDirectoryName(path), UseShellExecute = false }))
            {
                if (child == null || !ready.WaitOne(6000) || child.HasExited)
                    throw new IOException("New monitor did not acknowledge startup.");
            }
        }

        // Called before the single-instance mutex. Only a live updater can open
        // this random event. The command line supplies no file or command paths.
        public static bool AwaitPrevious(string[] args)
        {
            int pid;
            if (args.Length != 3 || !int.TryParse(args[1], out pid) || !Regex.IsMatch(args[2], @"\A[a-f0-9]{32}\z"))
                return false;
            try
            {
                using (var previous = Process.GetProcessById(pid))
                using (var ready = EventWaitHandle.OpenExisting(SignalPrefix + args[2]))
                {
                    ready.Set();
                    return previous.WaitForExit(20000);
                }
            }
            catch (Exception) { return false; }
        }
    }
}
