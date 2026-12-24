using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace CodexUsageMonitor
{
    internal sealed partial class AccountProfileService
    {
        private string PetPreferencePath(string id)
        {
            string path = Path.ChangeExtension(ProfilePath(id), ".pet.json");
            CheckPath(path);
            return path;
        }

        private string AppliedPetPath
        {
            get
            {
                string path = Path.Combine(vault, "applied-pet.json");
                CheckPath(path);
                return path;
            }
        }

        private string PendingPetPath
        {
            get
            {
                string path = Path.Combine(vault, "pending-pet-switch.json");
                CheckPath(path);
                return path;
            }
        }

        private static Dictionary<string, string> ReadPetRecord(string path, params string[] keys)
        {
            try
            {
                byte[] data = ReadBytes(path, 8192);
                var record = new JavaScriptSerializer().DeserializeObject(Encoding.UTF8.GetString(data)) as Dictionary<string, object>;
                if (record == null) return null;
                var values = new Dictionary<string, string>();
                foreach (string key in keys)
                {
                    object field;
                    if (!record.TryGetValue(key, out field)) return null;
                    string id = field as string;
                    if (field != null && (string.IsNullOrWhiteSpace(id) || id.Length > 512 || id.Any(char.IsControl)))
                        return null;
                    values.Add(key, id);
                }
                return values;
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            // Treat damaged optional metadata as absent. Access and sharing errors
            // must still reach the caller so a retry preserves the original intent.
            catch (EndOfStreamException) { return null; }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        private static void WritePetRecord(string path, Dictionary<string, string> values)
        {
            byte[] data = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(values));
            WriteAtomic(path, data, File.Exists(path), null);
        }

        private string ObservedPet(Credential credential)
        {
            if (credential == null || string.IsNullOrWhiteSpace(credential.ChatGptUserId)) return null;
            return DesktopPetHistory.Read(home, credential.AccountId, credential.ChatGptUserId);
        }

        private static string DesktopSelection(string observed)
        {
            return observed == "default" ? null : observed;
        }

        // Codex keeps one desktop.selected-avatar-id for the entire home. Its cloud
        // observations are per account and user. Keep only stable IDs in this vault.
        private void PreparePetSwitch(Credential outgoing, Credential incoming)
        {
            string observed = ObservedPet(incoming);
            string incomingPath = PetPreferencePath(incoming.Info.Id);
            var saved = ReadPetRecord(incomingPath, "observed", "selection");
            string desired = DesktopSelection(observed);
            if (saved != null && (observed == null || observed == saved["observed"]))
                desired = saved["selection"];

            string configPath = Path.Combine(home, "config.toml");
            CheckPath(configPath);
            string selected = null;
            if (File.Exists(configPath))
            {
                using (var client = new AppServerClient())
                {
                    client.Start(home);
                    selected = client.ReadDesktopPetConfig().Selection;
                }
            }

            // An external login can change auth.json without touching the shared
            // desktop selection. Do not attribute the previous owner's pet to it.
            var applied = ReadPetRecord(AppliedPetPath, "owner", "selection");
            if (outgoing != null && (applied == null || applied["owner"] == outgoing.Info.Id ||
                applied["selection"] != selected))
            {
                string path = PetPreferencePath(outgoing.Info.Id);
                bool firstSnapshot = !File.Exists(path);
                string ownObservation = ObservedPet(outgoing);
                if (selected != null || ownObservation != null || !firstSnapshot)
                {
                    string ownChoice = selected;
                    // On upgrade, the shared key may still contain the other account's
                    // cloud pet. Seed this first snapshot from the owner's observation.
                    if (firstSnapshot && (selected == null || selected.StartsWith("pet_", StringComparison.Ordinal)) &&
                        ownObservation != null && ownObservation != selected)
                        ownChoice = DesktopSelection(ownObservation);
                    else if (firstSnapshot && ownObservation == null && selected != null &&
                        selected.StartsWith("pet_", StringComparison.Ordinal) && selected == observed)
                        ownChoice = null;
                    WritePetRecord(path, new Dictionary<string, string>
                    {
                        { "selection", ownChoice }, { "observed", ownObservation }
                    });
                }
            }
            // Mark the first activation: from here on the user's desktop choice wins
            // when the cloud observation hasn't caught up with a recent selection.
            if (saved == null)
                WritePetRecord(incomingPath, new Dictionary<string, string>
                {
                    { "selection", desired }, { "observed", observed }
                });
            WritePetRecord(PendingPetPath, new Dictionary<string, string>
            {
                { "target", incoming.Info.Id }, { "before", selected }, { "after", desired }
            });
        }

        // The auth and TOML files are committed separately. Record intent before the
        // auth commit; on a retry the actual live identity decides which step remains.
        private void FinishPendingPetSwitch(Credential active)
        {
            string path = PendingPetPath;
            var pending = ReadPetRecord(path, "target", "before", "after");
            if (pending == null)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            string target = pending["target"];
            if (active != null && ValidProfileId(target) && active.Info.Id == target)
            {
                string before = pending["before"];
                string after = pending["after"];
                try
                {
                    checkClients();
                    Credential live = ReadLive(AuthPath);
                    if (live == null || live.Info.Id != target)
                        throw new InvalidOperationException("当前登录已在外部更换。");
                    CheckPath(Path.Combine(home, "config.toml"));
                    if (before != after)
                    {
                        using (var client = new AppServerClient())
                        {
                            client.Start(home);
                            var config = client.ReadDesktopPetConfig();
                            // A different local choice made since the switch takes precedence.
                            if (config.Selection == before)
                            {
                                client.WriteDesktopPetSelection(config, after);
                                if (client.ReadDesktopPetConfig().Selection != after)
                                    throw new InvalidOperationException("宠物配置写入后未生效。");
                            }
                            else
                                after = config.Selection;
                        }
                    }
                    WritePetRecord(AppliedPetPath, new Dictionary<string, string>
                    {
                        { "owner", target }, { "selection", after }
                    });
                }
                catch (Exception ex)
                {
                    if (!(ex is InvalidOperationException || ex is IOException || ex is UnauthorizedAccessException ||
                          ex is TimeoutException || ex is Win32Exception || ex is System.Security.SecurityException))
                        throw;
                    throw new InvalidOperationException("账号已切换，宠物样式尚未恢复。退出 Codex 后，在当前账号点击“从存档应用”重试。", ex);
                }
            }
            File.Delete(path);
        }
    }
}
