using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace CodexUsageMonitor
{
    // Only complete lines are delivered. A split UTF-8 character stays in the byte buffer.
    internal sealed class IncrementalJsonlReader
    {
        private const int MaximumLineBytes = 2 * 1024 * 1024;
        internal const int BufferSize = 64 * 1024;
        private MemoryStream pending;
        private long offset;
        private DateTime created;
        private DateTime written;
        private bool skipLine;
        private readonly bool tailOnly;
        private bool initialized;

        public IncrementalJsonlReader(bool tailOnly = false)
        {
            this.tailOnly = tailOnly;
        }

        public bool Read(string path, Action<string> accept, Action reset, Action skipped)
        {
            return Read(new FileInfo(path), new byte[BufferSize], accept, reset, skipped, CancellationToken.None);
        }

        internal bool Read(FileInfo file, byte[] buffer, Action<string> accept, Action reset, Action skipped,
            CancellationToken cancellation)
        {
            if (file.Length < offset || (offset > 0 &&
                (file.CreationTimeUtc != created || (file.Length == offset && file.LastWriteTimeUtc != written))))
            {
                offset = 0;
                pending = null;
                skipLine = false;
                initialized = false;
                reset();
            }
            if (initialized && file.Length == offset) return false;
            created = file.CreationTimeUtc;
            written = file.LastWriteTimeUtc;
            using (FileStream stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete))
            {
                if (!initialized)
                {
                    offset = tailOnly ? Math.Max(0, file.Length - 1024 * 1024) : 0;
                    if (offset > 0)
                    {
                        stream.Seek(offset - 1, SeekOrigin.Begin);
                        skipLine = stream.ReadByte() != '\n';
                    }
                    initialized = true;
                }
                stream.Seek(offset, SeekOrigin.Begin);
                long limit = Math.Min(file.Length, offset + 8 * 1024 * 1024);
                int count;
                while (offset < limit && (count = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, limit - offset))) > 0)
                {
                    cancellation.ThrowIfCancellationRequested();
                    int start = 0;
                    while (start < count)
                    {
                        int newline = Array.IndexOf(buffer, (byte)10, start, count - start);
                        int length = (newline < 0 ? count : newline) - start;
                        if (!skipLine)
                        {
                            if ((pending == null ? 0 : pending.Length) + length > MaximumLineBytes)
                            {
                                pending = null;
                                skipLine = true;
                                skipped();
                            }
                            else if (pending == null && newline >= 0)
                            {
                                // Most JSON records fit in the shared block. Decode them in place.
                                if (length > 0) accept(Encoding.UTF8.GetString(buffer, start, length).TrimStart('\uFEFF'));
                            }
                            else
                            {
                                if (pending == null) pending = new MemoryStream(length);
                                pending.Write(buffer, start, length);
                                if (newline >= 0)
                                {
                                    accept(Encoding.UTF8.GetString(pending.GetBuffer(), 0, (int)pending.Length).TrimStart('\uFEFF'));
                                    pending = null;
                                }
                            }
                        }
                        if (newline < 0) break;
                        skipLine = false;
                        start = newline + 1;
                    }
                    offset += count;
                }
            }
            return offset < file.Length;
        }
    }

    internal sealed class RunningSession
    {
        public LocalSession Session { get; set; }
        public SessionMetrics Metrics { get; set; }
    }

    internal sealed class SessionReadResult
    {
        public List<RunningSession> Sessions { get; set; }
        public string Error { get; set; }
        public bool UnreadableSession { get; set; }
    }

    // Read only recent, existing main threads. Orphaned rollout files never enter this list.
    internal sealed class LocalSessionReader
    {
        private readonly string home;
        private const int MaxIdleEntries = 64;
        private Dictionary<string, SessionCache> cache = new Dictionary<string, SessionCache>();
        // A single reader is driven by one worker, processing the logs serially.
        private byte[] buffer;

        public LocalSessionReader(string home) { this.home = home; }

        public static string DefaultHome()
        {
            string configured = Environment.GetEnvironmentVariable("CODEX_HOME");
            return string.IsNullOrWhiteSpace(configured)
                ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex")
                : configured;
        }

        public SessionReadResult Read(CancellationToken cancellation = default(CancellationToken))
        {
            SessionReadResult result = new SessionReadResult { Sessions = new List<RunningSession>() };
            try
            {
                List<LocalSession> sessions = LocalThreadCatalog.Read(home, cancellation);
                var retained = new Dictionary<string, SessionCache>();
                int idleEntries = 0;
                DateTime now = DateTime.UtcNow;
                double recentSince = (now - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds - 300;
                foreach (LocalSession session in sessions)
                {
                    cancellation.ThrowIfCancellationRequested();
                    FileInfo file = new FileInfo(session.Path);
                    // Windows can defer LastWriteTime while Codex keeps the log open.
                    // Catalog activity admits candidates; JSONL events decide whether they are running.
                    if (!file.Exists || (session.UpdatedAtUnixSeconds < recentSince &&
                        (now - file.LastWriteTimeUtc).TotalMinutes > 5) ||
                        (file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    SessionCache current;
                    if (!cache.TryGetValue(session.Id, out current) || current.Path != session.Path)
                        current = new SessionCache { Path = session.Path };
                    try
                    {
                        if (buffer == null) buffer = new byte[IncrementalJsonlReader.BufferSize];
                        current.Reader.Read(file, buffer, current.Accept, current.Reset, current.Skipped, cancellation);
                        if (current.Parser.IsRunning(now))
                        {
                            if (current.Snapshot == null) current.Snapshot = current.Parser.Snapshot(now);
                            result.Sessions.Add(new RunningSession { Session = session, Metrics = current.Snapshot });
                        }
                        // All active threads remain incremental. Limit retention after a
                        // burst of completed threads without excluding any from the scan.
                        else if (++idleEntries > MaxIdleEntries) continue;
                        retained[session.Id] = current;
                    }
                    catch (IOException) { result.UnreadableSession = true; }
                    catch (UnauthorizedAccessException) { result.UnreadableSession = true; }
                }
                cache = retained;
            }
            catch (InvalidDataException error) { result.Error = error.Message; }
            catch (UnauthorizedAccessException) { result.Error = "无法读取 Codex 会话清单，请检查数据目录权限。"; }
            catch (IOException) { result.Error = "暂时读不到 Codex 会话清单，将自动重试。"; }
            catch (ArgumentException) { result.Error = "数据目录无效，请重新选择。"; }
            catch (DllNotFoundException) { result.Error = "此功能需要 Windows 10 或更新版本的系统 SQLite。"; }
            return result;
        }

        private sealed class SessionCache
        {
            public string Path;
            public readonly IncrementalJsonlReader Reader = new IncrementalJsonlReader(true);
            public SessionMetricsParser Parser = new SessionMetricsParser();
            public SessionMetrics Snapshot;

            public void Accept(string line) { Snapshot = null; Parser.ReadLine(line); }
            public void Reset() { Snapshot = null; Parser = new SessionMetricsParser(); }
            public void Skipped() { Snapshot = null; Parser.MarkIncomplete(); }
        }
    }
}
