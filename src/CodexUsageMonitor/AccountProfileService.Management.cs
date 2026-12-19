using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace CodexUsageMonitor
{
    internal sealed partial class AccountProfileService
    {
        private string LabelPath(string id)
        {
            string path = Path.ChangeExtension(ProfilePath(id), ".label");
            CheckPath(path);
            return path;
        }

        private string ReadLabel(string id)
        {
            try
            {
                byte[] data = ProtectedData.Unprotect(ReadBytes(LabelPath(id), 8192), null,
                    DataProtectionScope.CurrentUser);
                string label = Encoding.UTF8.GetString(data);
                return ValidLabel(label) ? label : null;
            }
            catch (IOException) { }
            catch (CryptographicException) { }
            catch (InvalidOperationException) { }
            catch (UnauthorizedAccessException) { }
            return null;
        }

        private static bool ValidLabel(string value)
        {
            return value.Length <= 24 && !value.Any(char.IsControl);
        }

        public void RenameSaved(string id, string label)
        {
            label = (label ?? "").Trim();
            if (!ValidLabel(label)) throw new InvalidOperationException("备注最多 24 个字符，不允许换行。");
            using (LockVault())
            {
                string path = LabelPath(id);
                if (!File.Exists(ProfilePath(id)) && !File.Exists(PreviousPath(id)))
                    throw new InvalidOperationException("账号存档已变化，请刷新后重试。");
                if (label.Length == 0) File.Delete(path);
                else WriteAtomic(path, ProtectedData.Protect(Encoding.UTF8.GetBytes(label), null,
                    DataProtectionScope.CurrentUser), File.Exists(path), null);
            }
        }

        public void RemoveSaved(string id)
        {
            CheckFileStore(true);
            using (LockVault())
            {
                string primary = ProfilePath(id);
                string previous = PreviousPath(id);
                string label = LabelPath(id);
                string pet = PetPreferencePath(id);
                Credential live = ReadLive(AuthPath);
                if (live != null && live.Info.Id == id)
                    throw new InvalidOperationException("不能移除当前账号，请先切换到其他账号。");
                // Delete the backup first so it cannot resurrect the profile. The
                // live login, sandbox, native pet files and sessions are never targets.
                File.Delete(label);
                File.Delete(pet);
                File.Delete(previous);
                File.Delete(primary);
            }
        }
    }
}
