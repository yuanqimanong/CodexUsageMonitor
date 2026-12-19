using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Web.Script.Serialization;

#if UPDATED
[assembly: AssemblyVersion("2.2.0.0")]
#else
[assembly: AssemblyVersion("1.0.0.0")]
#endif

namespace CodexUsageMonitor
{
    internal static class BuildInfo
    {
#if UPDATED
        public const string Version = "2.2.0";
#else
        public const string Version = "1.0.0";
#endif
    }

    internal static class ReleaseUpdaterTests
    {
        private static void Reject(Action work)
        {
            try { work(); }
            catch (InvalidDataException) { return; }
            catch (InvalidOperationException) { return; }
            throw new Exception("Expected update to be rejected.");
        }

        private static string Metadata(string tag, string hash)
        {
            return new JavaScriptSerializer().Serialize(new
            {
                tag_name = tag, draft = false, prerelease = false,
                assets = new[] { new { name = "CodexUsageMonitor.exe", digest = "sha256:" + hash } }
            });
        }

        private static int Main(string[] args)
        {
            try
            {
                if (args.Length > 0 && args[0] == "--after-update")
                {
                    if (!ReleaseUpdater.AwaitPrevious(args)) return 2;
                    File.WriteAllText("ready.txt", BuildInfo.Version);
                    return 0;
                }
                if (args.Length == 1 && args[0] == "--verify-latest")
                {
                    var latest = ReleaseUpdater.Check();
                    Console.WriteLine("PASS verified GitHub release v" + latest.Version + ", bytes " + latest.Download().Length);
                    return 0;
                }

                string path = Assembly.GetExecutingAssembly().Location;
                byte[] original = File.ReadAllBytes(path);
                byte[] bytes = File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(path), "next", "CodexUsageMonitor.exe"));
                string hash;
                using (var sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
                Version current = new Version(BuildInfo.Version);
                var release = ReleaseUpdater.Parse(Metadata("v2.2.0", hash), current);
                var same = ReleaseUpdater.Parse(Metadata("v1.0.0", hash), current);
                if (!same.Matches(bytes) || same.Matches(original) || same.Matches(new byte[0]))
                    throw new Exception("Same-version file comparison failed.");
                Reject(() => same.Replace(path, bytes, delegate { }));
                if (release.Version != new Version("2.2.0") ||
                    ReleaseUpdater.Parse(Metadata("v0.9.1", hash), current) != null) throw new Exception("Version ordering");
                Reject(() => ReleaseUpdater.Parse(Metadata("v2.3.0-preview", hash), current));
                Reject(() => ReleaseUpdater.Parse(Metadata("v2.3.0", ""), current));
                Reject(() => ReleaseUpdater.Parse(Metadata("v2.3.0", hash).Replace("false", "true"), current));
                if (ReleaseUpdater.Allowed(new Uri("http://github.com/")) ||
                    ReleaseUpdater.Allowed(new Uri("https://github.com.example.org/")) ||
                    !ReleaseUpdater.Allowed(new Uri("https://release-assets.githubusercontent.com/example")))
                    throw new Exception("Download host allowlist");
                string manifest = hash + " *CodexUsageMonitor.exe";
                release.CheckManifest(manifest + "\r\n");
                Reject(() => release.CheckManifest("0" + manifest));
                Reject(() => release.CheckManifest(manifest + "\n" + manifest));
                Reject(() => release.Replace(path, original, delegate { }));
                Reject(() => ReleaseUpdater.Parse(Metadata("v2.3.1", hash), current).Replace(path, bytes, delegate { }));
                Console.WriteLine("PASS version, hosts, manifest, digest, incompatible assembly and downgrade checks");
                string marker = Path.Combine(Path.GetDirectoryName(path), ".codex-usage-monitor-install.json");
                File.WriteAllText(marker, "{}");
                Reject(() => release.Replace(path, bytes, delegate { }));
                File.Delete(marker);
                bool launched = false;
                Reject(() => release.Replace(path, bytes, delegate
                {
                    launched = true;
                    throw new InvalidOperationException("injected startup failure");
                }));
                if (!launched || !File.ReadAllBytes(path).SequenceEqual(original))
                    throw new Exception("Startup failure did not restore the old executable.");
                Console.WriteLine("PASS managed install guard and rollback on injected startup failure");
                release.Install(bytes);
                if (!File.ReadAllBytes(path).SequenceEqual(bytes)) throw new Exception("Installation failed");
                return 0;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(e);
                return 1;
            }
        }
    }
}
