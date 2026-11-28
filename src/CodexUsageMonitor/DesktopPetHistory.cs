using System;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace CodexUsageMonitor
{
    internal static class DesktopPetHistory
    {
        // Desktop hashes [userId, accountId] for the SQLite scope, then keys the
        // observed selection map by [accountId, userId] within that scope.
        internal static string Read(string home, string accountId, string userId)
        {
            if (string.IsNullOrEmpty(home) || string.IsNullOrWhiteSpace(accountId) ||
                string.IsNullOrWhiteSpace(userId)) return null;
            try
            {
                string path = Path.Combine(home, ".codex-global-state.sqlite");
                if (!File.Exists(path)) return null;
                var json = new JavaScriptSerializer { MaxJsonLength = 32768 };
                string owner = json.Serialize(new[] { userId, accountId });
                string scope;
                using (SHA256 sha = SHA256.Create())
                    scope = "electron-owner-atoms:" + BitConverter.ToString(sha.ComputeHash(
                        Encoding.UTF8.GetBytes(owner))).Replace("-", "").ToLowerInvariant();
                string map = ReadSelectionMap(path, scope);
                if (string.IsNullOrEmpty(map)) return null;
                string key = json.Serialize(new[] { accountId, userId });
                string pet = JsonValue.Get(JsonValue.AsObject(json.DeserializeObject(map)), key) as string;
                return pet != null && Regex.IsMatch(pet, @"\A[A-Za-z][A-Za-z0-9_-]{0,127}\z") ? pet : null;
            }
            catch (Exception error)
            {
                if (!(error is IOException || error is UnauthorizedAccessException || error is SecurityException ||
                      error is ArgumentException || error is InvalidOperationException || error is NotSupportedException ||
                      error is DllNotFoundException || error is EntryPointNotFoundException || error is BadImageFormatException))
                    throw;
                return null;
            }
        }

        private static string ReadSelectionMap(string path, string scope)
        {
            IntPtr database;
            int status = LocalSqlite.sqlite3_open_v2(LocalSqlite.Utf8(path), out database, 1, IntPtr.Zero);
            try
            {
                if (status != 0) return null;
                LocalSqlite.sqlite3_busy_timeout(database, 250);
                const string query = "SELECT value FROM settings WHERE scope = ?1 AND " +
                    "key = 'last-observed-cloud-pet-selection-v1' AND length(CAST(value AS BLOB)) <= 32768";
                IntPtr statement;
                if (LocalSqlite.sqlite3_prepare_v2(database, LocalSqlite.Utf8(query), -1, out statement, IntPtr.Zero) != 0)
                    return null;
                try
                {
                    // SQLITE_TRANSIENT copies the UTF-8 bytes before the managed array is unpinned.
                    if (LocalSqlite.sqlite3_bind_text(statement, 1, LocalSqlite.Utf8(scope), -1, new IntPtr(-1)) != 0)
                        return null;
                    return LocalSqlite.sqlite3_step(statement) == 100 ? LocalSqlite.Text(statement, 0) : null;
                }
                finally { LocalSqlite.sqlite3_finalize(statement); }
            }
            finally { if (database != IntPtr.Zero) LocalSqlite.sqlite3_close(database); }
        }
    }
}
