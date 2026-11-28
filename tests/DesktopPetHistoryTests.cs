using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;

namespace CodexUsageMonitor
{
    internal static class DesktopPetHistoryTests
    {
        // Expected hashes were independently generated with Node's desktop SHA-256/JSON.stringify.
        private const string ScopeA = "electron-owner-atoms:eeb67c8dbcb7e918851528a8f99f974afda21d54f912a49ed2110fd857281c99";
        private const string ScopeB = "electron-owner-atoms:5a283083a86b7cad453b4664537fc8528a4b89b6975cdf63fb6c38d2e11677fd";

        internal static IntPtr CreateSelectionDatabase(string home, string petA, string petB)
        {
            IntPtr db;
            string path = Path.Combine(home, ".codex-global-state.sqlite");
            if (LocalSqlite.sqlite3_open_v2(LocalSqlite.Utf8(path), out db, 6, IntPtr.Zero) != 0)
            {
                if (db != IntPtr.Zero) LocalSqlite.sqlite3_close(db);
                throw new Exception("Cannot create pet fixture.");
            }
            try
            {
                Exec(db, "CREATE TABLE settings (scope TEXT, key TEXT, value TEXT, PRIMARY KEY(scope,key)) WITHOUT ROWID");
                Put(db, ScopeA, Map("user-A", petA));
                Put(db, ScopeB, Map("user-B", petB));
                return db;
            }
            catch
            {
                LocalSqlite.sqlite3_close(db);
                throw;
            }
        }

        internal static void Run(string root)
        {
            string home = Directory.CreateDirectory(Path.Combine(root, "pet-history")).FullName;
            string path = Path.Combine(home, ".codex-global-state.sqlite");
            Read(home, "user-A", null);
            if (File.Exists(path)) throw new Exception("Pet lookup created a desktop database.");

            IntPtr db = CreateSelectionDatabase(home, "pet_a", "pet_b");
            try
            {
                Read(home, "user-A", "pet_a");
                Read(home, "user-B", "pet_b");
                Read(home, "unknown", null);
                Put(db, ScopeA, Map("user-B", "pet_b"));
                Read(home, "user-A", null);
                Read(home, "user-B", "pet_b");
                Put(db, ScopeA, "{malformed");
                Read(home, "user-A", null);
                Put(db, ScopeA, Map("user-A", "https://invalid.example/spritesheet"));
                Read(home, "user-A", null);
                Put(db, ScopeA, Map("user-A", "codex"));
                Read(home, "user-A", "codex");
                Exec(db, "BEGIN EXCLUSIVE");
                Read(home, "user-A", null);
                Exec(db, "ROLLBACK");
                Exec(db, "PRAGMA journal_mode=WAL");
                Put(db, ScopeA, Map("user-A", "default"));
                Read(home, "user-A", "default");
            }
            finally { LocalSqlite.sqlite3_close(db); }
            byte[] before = File.ReadAllBytes(path);
            Read(home, "user-A", "default");
            if (!File.ReadAllBytes(path).SequenceEqual(before)) throw new Exception("Pet lookup changed native state.");
            File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
            Read(home, "user-A", null);
            Console.WriteLine("PASS read-only desktop pet history, exact owner, disabled/built-in, WAL, lock and corruption");
        }

        private static void Read(string home, string user, string expected)
        {
            if (DesktopPetHistory.Read(home, "work", user) != expected)
                throw new Exception("Pet history lookup returned the wrong selection.");
        }

        private static string Map(string user, string pet)
        {
            var json = new JavaScriptSerializer();
            return json.Serialize(new Dictionary<string, string> { { json.Serialize(new[] { "work", user }), pet } });
        }

        private static void Put(IntPtr db, string scope, string json)
        {
            Exec(db, "INSERT OR REPLACE INTO settings VALUES('" + scope +
                "', 'last-observed-cloud-pet-selection-v1', '" + json.Replace("'", "''") + "')");
        }

        private static void Exec(IntPtr db, string sql)
        {
            if (sqlite3_exec(db, LocalSqlite.Utf8(sql), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) != 0)
                throw new Exception("Pet fixture SQL failed.");
        }

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_exec(IntPtr database, byte[] sql, IntPtr callback, IntPtr argument, IntPtr error);
    }
}
