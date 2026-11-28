using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

internal static class ConfigReadStub
{
    // Only model the test fixtures' literal selection line. The actual TOML parser is the CLI's.
    private static readonly Regex PetLine = new Regex("(?m)^selected-avatar-id = \"([A-Za-z0-9_-]+)\"\\n");

    private static string ConfigVersion(string text)
    {
        using (SHA256 hash = SHA256.Create())
            return "sha256:" + BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "");
    }

    private static object ReadConfig(string path, string text)
    {
        string mode = text.Trim() == "\"cli_auth_credentials_store\" = \"keyring\"" ? "keyring" : "file";
        if (File.Exists(Path.Combine(Path.GetDirectoryName(path), "managed-keyring"))) mode = "keyring";
        var userConfig = new Dictionary<string, object>();
        Match pet = PetLine.Match(text);
        if (pet.Success)
            userConfig["desktop"] = new Dictionary<string, object> { { "selected-avatar-id", pet.Groups[1].Value } };
        var layer = new { name = new { type = "user", file = path }, version = ConfigVersion(text), config = userConfig };
        // Older supported CLIs omit desktop from the merged config but still expose the user layer.
        return new { config = new { cli_auth_credentials_store = mode }, layers = new[] { layer } };
    }

    private static object WriteConfig(object id, Dictionary<string, object> parameters, string path, string text)
    {
        object file, key, expectedVersion, strategy, value;
        if (!parameters.TryGetValue("filePath", out file) || !Equals(file, path) ||
            !parameters.TryGetValue("keyPath", out key) || !Equals(key, "desktop.selected-avatar-id") ||
            !parameters.TryGetValue("mergeStrategy", out strategy) || !Equals(strategy, "replace") ||
            !parameters.TryGetValue("expectedVersion", out expectedVersion) || !Equals(expectedVersion, ConfigVersion(text)) ||
            !parameters.TryGetValue("value", out value) ||
            (value != null && (!(value is string) || !Regex.IsMatch((string)value, @"\A[A-Za-z][A-Za-z0-9_-]*\z"))))
            return new { id = id, error = new { code = -32600, message = "unexpected or stale pet configuration write" } };
        if (File.Exists(Path.Combine(Path.GetDirectoryName(path), "reject-pet-write")))
            return new { id = id, error = new { code = -32603, message = "injected pet write failure" } };
        string updated = PetLine.Replace(text, "");
        if (value != null)
        {
            if (!updated.Contains("[desktop]\n")) throw new InvalidOperationException("Test desktop table missing.");
            updated = updated.Replace("[desktop]\n", "[desktop]\nselected-avatar-id = \"" + value + "\"\n");
        }
        File.WriteAllText(path, updated, new UTF8Encoding(false));
        return new { id = id, result = new { status = "ok", filePath = path, version = ConfigVersion(updated) } };
    }

    public static int Run()
    {
        string home = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!string.Equals(home, Environment.CurrentDirectory, StringComparison.OrdinalIgnoreCase) ||
            Environment.GetEnvironmentVariable("OPENAI_API_KEY") != null)
            return 2;
        // Model the CLI's UTF-8 JSONL protocol independently of the Windows console code page.
        var utf8 = new UTF8Encoding(false, true);
        Console.SetIn(new StreamReader(Console.OpenStandardInput(), utf8, false));
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true });
        string config = Path.Combine(home, "config.toml");
        var json = new JavaScriptSerializer();
        string line;
        while ((line = Console.ReadLine()) != null)
        {
            if (line.Length != 0 && line[0] == '\uFEFF') return 3;
            var request = json.Deserialize<Dictionary<string, object>>(line);
            object id;
            if (!request.TryGetValue("id", out id)) continue;
            string text = File.Exists(config) ? File.ReadAllText(config) : string.Empty;
            if (Equals(request["method"], "initialize"))
                Console.WriteLine(json.Serialize(new { id = id, result = new { } }));
            else if (Equals(request["method"], "config/read"))
                Console.WriteLine(json.Serialize(new { id = id, result = ReadConfig(config, text) }));
            else if (Equals(request["method"], "config/value/write"))
                Console.WriteLine(json.Serialize(WriteConfig(id, (Dictionary<string, object>)request["params"], config, text)));
            else
                Console.WriteLine(json.Serialize(new { id = id, error = new { code = -32601, message = "fixture method unavailable" } }));
        }
        return 0;
    }
}
