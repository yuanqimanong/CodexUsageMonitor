using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace CodexUsageMonitor
{
    internal sealed class LocalSession
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public string Path { get; set; }
        public string Model { get; set; }
        public long UpdatedAtUnixSeconds { get; set; }
    }

    // Windows 10/11 provide winsqlite3. Open the live catalog read-only, including its WAL.
    internal static class LocalThreadCatalog
    {
        public static List<LocalSession> Read(string home, CancellationToken cancellation = default(CancellationToken))
        {
            cancellation.ThrowIfCancellationRequested();
            string databasePath = Directory.GetFiles(home, "state_*.sqlite")
                .OrderByDescending(path => Version(path)).FirstOrDefault();
            if (databasePath == null) throw new InvalidDataException("没有找到 Codex 会话清单，请选择包含 state_*.sqlite 的数据目录。");
            IntPtr database;
            int opened = LocalSqlite.sqlite3_open_v2(LocalSqlite.Utf8(databasePath), out database, 1, IntPtr.Zero);
            try
            {
                if (opened != 0) throw new IOException("无法读取 Codex 会话清单。");
                LocalSqlite.sqlite3_busy_timeout(database, 250);
                IntPtr statement;
                string displayName = HasNameColumn(database)
                    ? "CASE WHEN name IS NULL OR TRIM(name) = '' THEN title ELSE name END"
                    : "title";
                // A legacy title may contain the whole first prompt. Limit display fields
                // before copying them to managed memory; never truncate paths or IDs.
                string query = "SELECT id, substr(" + displayName + ",1,1024), rollout_path, substr(model,1,256), updated_at FROM threads " +
                    "WHERE archived = 0 AND source NOT LIKE '%\"subagent\"%' ORDER BY updated_at DESC";
                if (LocalSqlite.sqlite3_prepare_v2(database, LocalSqlite.Utf8(query), -1, out statement, IntPtr.Zero) != 0)
                    throw new InvalidDataException("当前 Codex 会话清单格式暂不支持。");
                try
                {
                    List<LocalSession> sessions = new List<LocalSession>();
                    string sessionRoot = System.IO.Path.GetFullPath(System.IO.Path.Combine(home, "sessions")) + System.IO.Path.DirectorySeparatorChar;
                    int status;
                    while ((status = LocalSqlite.sqlite3_step(statement)) == 100)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        string path = NormalizeRolloutPath(LocalSqlite.Text(statement, 2));
                        if (path == null || !path.StartsWith(sessionRoot, StringComparison.OrdinalIgnoreCase)) continue;
                        string id = LocalSqlite.Text(statement, 0);
                        string title = LocalSqlite.Text(statement, 1);
                        long updatedAt;
                        long.TryParse(LocalSqlite.Text(statement, 4), out updatedAt);
                        sessions.Add(new LocalSession
                        {
                            Id = id,
                            Title = string.IsNullOrWhiteSpace(title) ? "未命名会话" : title,
                            Path = path,
                            Model = LocalSqlite.Text(statement, 3),
                            UpdatedAtUnixSeconds = updatedAt
                        });
                    }
                    if (status != 101) throw new IOException("Codex 会话清单正忙，将稍后重试。");
                    return sessions;
                }
                finally { LocalSqlite.sqlite3_finalize(statement); }
            }
            finally { if (database != IntPtr.Zero) LocalSqlite.sqlite3_close(database); }
        }

        private static int Version(string path)
        {
            int version;
            return int.TryParse(System.IO.Path.GetFileNameWithoutExtension(path).Substring(6), out version) ? version : 0;
        }

        private static bool HasNameColumn(IntPtr database)
        {
            IntPtr statement;
            if (LocalSqlite.sqlite3_prepare_v2(database, LocalSqlite.Utf8("PRAGMA table_info(threads)"), -1, out statement, IntPtr.Zero) != 0)
                throw new IOException("无法读取 Codex 会话清单字段。");
            try
            {
                int status;
                while ((status = LocalSqlite.sqlite3_step(statement)) == 100)
                    if (string.Equals(LocalSqlite.Text(statement, 1), "name", StringComparison.OrdinalIgnoreCase)) return true;
                if (status != 101) throw new IOException("Codex 会话清单正忙，将稍后重试。");
                return false;
            }
            finally { LocalSqlite.sqlite3_finalize(statement); }
        }

        private static string NormalizeRolloutPath(string path)
        {
            if (string.IsNullOrEmpty(path) || !path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) return null;
            // Codex can persist Win32 extended paths that .NET Framework 4 rejects.
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                path = @"\\" + path.Substring(8);
            else if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
                path = path.Substring(4);
            try { return System.IO.Path.GetFullPath(path); }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (PathTooLongException) { return null; }
        }
    }
}
