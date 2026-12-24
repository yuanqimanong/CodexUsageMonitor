using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace CodexUsageMonitor
{
    internal sealed class DesktopPetConfig
    {
        internal DesktopPetConfig(string filePath, string version, string selection)
        {
            FilePath = filePath;
            Version = version;
            Selection = selection;
        }

        public string FilePath { get; private set; }
        public string Version { get; private set; }
        public string Selection { get; private set; }
    }

    internal sealed class AppServerClient : IDisposable
    {
        private const int MaximumMessageLength = 4 * 1024 * 1024;
        private const int ErrorDrainBufferLength = 4096;
        private static readonly object processStartGate = new object();
        private readonly object writeGate = new object();
        private readonly object pendingGate = new object();
        private readonly Dictionary<long, PendingRequest> pending =
            new Dictionary<long, PendingRequest>();
        private readonly JavaScriptSerializer readSerializer;
        private readonly JavaScriptSerializer writeSerializer;
        private readonly ManualResetEvent closedEvent = new ManualResetEvent(false);

        private Process process;
        private string userConfigPath;
        private StreamWriter input;
        private Thread outputThread;
        private Thread errorThread;
        private long nextRequestId;
        private int malformedMessageCount;
        private int closedSignaled;
        private int stopRequested;
        private int disposeState;
        private bool initialized;
        private bool legacyRateParams;

        public AppServerClient()
        {
            readSerializer = CreateSerializer();
            writeSerializer = CreateSerializer();
        }

        public event EventHandler RateLimitsUpdated;
        public event EventHandler ConnectionClosed;

        public WaitHandle ClosedWaitHandle
        {
            get { return closedEvent; }
        }

        public bool IsConnected
        {
            get
            {
                return initialized &&
                    process != null &&
                    !SafeHasExited(process) &&
                    !closedEvent.WaitOne(0);
            }
        }

        public void Start()
        {
            Start(null);
        }

        public void Start(string codexHome)
        {
            ThrowIfDisposed();
            if (process != null)
            {
                throw new InvalidOperationException("The Codex app-server is already started.");
            }

            string codexPath = CodexLocator.FindExecutable();
            ProcessStartInfo startInfo = new ProcessStartInfo
            {
                FileName = codexPath,
                // Stdio is the default transport, including on CLIs predating the --stdio alias.
                Arguments = "app-server",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            if (codexHome != null)
            {
                userConfigPath = Path.Combine(Path.GetFullPath(codexHome), "config.toml");
                startInfo.EnvironmentVariables["CODEX_HOME"] = codexHome;
                startInfo.WorkingDirectory = codexHome;
            }
            // Query the desktop login even when the monitor was launched from a developer shell.
            startInfo.EnvironmentVariables.Remove("OPENAI_API_KEY");
            startInfo.EnvironmentVariables.Remove("CODEX_API_KEY");
            startInfo.EnvironmentVariables.Remove("CODEX_ACCESS_TOKEN");

            process = new Process();
            process.StartInfo = startInfo;

            try
            {
                if (!StartWithBomFreeInput(process))
                {
                    throw new InvalidOperationException("Codex app-server did not start.");
                }

                input = new StreamWriter(
                    process.StandardInput.BaseStream,
                    new UTF8Encoding(false));
                input.AutoFlush = true;

                outputThread = new Thread(ReadOutputLoop);
                outputThread.IsBackground = true;
                outputThread.Name = "Codex Usage Monitor JSONL Reader";
                outputThread.Start();

                errorThread = new Thread(DrainErrorLoop);
                errorThread.IsBackground = true;
                errorThread.Name = "Codex Usage Monitor Error Drain";
                errorThread.Start();

                Dictionary<string, object> initializeResult = Call(
                    "initialize",
                    new Dictionary<string, object>
                    {
                        {
                            "clientInfo",
                            new Dictionary<string, object>
                            {
                                { "name", "codex-usage-monitor" },
                                { "title", "Codex Usage Monitor" },
                                { "version", BuildInfo.Version }
                            }
                        },
                        {
                            "capabilities",
                            new Dictionary<string, object>
                            {
                                { "experimentalApi", true }
                            }
                        }
                    },
                    TimeSpan.FromSeconds(15));

                if (initializeResult == null)
                {
                    throw new InvalidOperationException(
                        "Codex app-server returned an invalid initialize response.");
                }

                Send(new Dictionary<string, object>
                {
                    { "method", "initialized" }
                });
                initialized = true;
            }
            catch
            {
                DisposeProcess();
                throw;
            }
        }

        // .NET Framework flushes Console.InputEncoding's preamble into the redirected
        // stdin pipe inside Process.Start, before our own UTF-8 writer can take over.
        private static bool StartWithBomFreeInput(Process child)
        {
            lock (processStartGate)
            {
                Encoding original = Console.InputEncoding;
                if (original.GetPreamble().Length == 0) return child.Start();
                Console.InputEncoding = new UTF8Encoding(false);
                try { return child.Start(); }
                finally { Console.InputEncoding = original; }
            }
        }

        public IDictionary<string, object> ReadRateLimits(TimeSpan timeout)
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Codex app-server is not connected.");
            }

            const string method = "account/rateLimits/read";
            if (legacyRateParams) return Call(method, null, timeout);

            // We display ordinary usage and workspace credits, never the separate
            // list of redeemable reset credits. Older CLIs can require no params.
            var elapsed = Stopwatch.StartNew();
            try { return Call(method, new { excludeResetCreditDetails = true }, timeout); }
            catch (InvalidParamsException)
            {
                legacyRateParams = true;
                TimeSpan remaining = timeout - elapsed.Elapsed;
                if (remaining <= TimeSpan.Zero) throw new TimeoutException("Codex quota request timed out.");
                return Call(method, null, remaining);
            }
        }

        // A standalone CLI can use a different runner from the Store desktop.
        // In particular, a desktop restart happens after switch verification.
        public const string SandboxProbePassed = "CLI 只读回显通过，桌面端未验证";

        internal static bool? PreferMxc(IDictionary<string, object> config)
        {
            return JsonValue.GetBoolean(JsonValue.AsObject(JsonValue.Get(config, "features")), "prefer_mxc");
        }

        // Only ask the official Windows sandbox to echo a fixed marker. Never
        // provision it, modify its permissions, or retry with a weaker policy.
        public string ProbeWindowsSandbox()
        {
            try
            {
                var result = Call("windowsSandbox/readiness", null, TimeSpan.FromSeconds(5));
                string state = JsonValue.GetString(result, "status");
                if (state == "notConfigured") return "CLI 沙箱未设置，请在 Codex 完成 Windows 设置";
                if (state == "updateRequired") return "CLI 沙箱需要更新，请在 Codex 检查 Windows 设置";
                if (state != "ready") return "CLI 沙箱就绪状态未知";
            }
            catch (Exception) { return "无法读取 CLI 沙箱就绪状态，请检查 CLI 版本"; }

            const string marker = "CodexUsageMonitor-PROBE";
            try
            {
                var reply = Call("command/exec", new
                {
                    command = new[] { Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d", "/c", "echo", marker },
                    cwd = Path.GetTempPath(),
                    timeoutMs = 6000,
                    sandboxPolicy = new { type = "readOnly", networkAccess = false }
                }, TimeSpan.FromSeconds(10));
                if (JsonValue.GetInt32(reply, "exitCode") == 0 &&
                    (JsonValue.GetString(reply, "stdout") ?? "").Trim() == marker)
                    return SandboxProbePassed;
            }
            catch (InvalidOperationException error)
            {
                // Whitelist the Windows error number. RPC text can contain paths or credentials.
                Match failure = Regex.Match(error.Message, @"\bCreateProcessWithLogonW failed:\s*(3|1920)\b");
                if (failure.Success)
                    return "CLI 只读回显失败（Windows 错误 " + failure.Groups[1].Value +
                        "），请检查 Codex 沙箱启动路径和应用包注册";
            }
            catch (Exception) { }
            return "CLI 只读回显失败，请在 Codex 检查 Windows 设置";
        }

        public string ReadCredentialStore()
        {
            return CredentialStore(ReadConfiguration());
        }

        public IDictionary<string, object> ReadConfiguration()
        {
            var result = Call("config/read", new Dictionary<string, object> { { "includeLayers", false } },
                TimeSpan.FromSeconds(8));
            return JsonValue.AsObject(JsonValue.Get(result, "config"));
        }

        internal static string CredentialStore(IDictionary<string, object> config)
        {
            object value;
            if (config == null || !config.TryGetValue("cli_auth_credentials_store", out value))
                throw new InvalidOperationException("Codex 未返回凭据存储配置。");
            // Older Codex releases serialize an unset option as null. Their documented
            // AuthCredentialsStoreMode default is file; a missing property is not a valid response.
            if (value == null) return "file";
            string store = value as string;
            if (string.IsNullOrWhiteSpace(store))
                throw new InvalidOperationException("Codex 未返回实际使用的凭据存储方式。");
            return store;
        }

        public DesktopPetConfig ReadDesktopPetConfig()
        {
            var result = Call("config/read", new Dictionary<string, object> { { "includeLayers", true } },
                TimeSpan.FromSeconds(8));
            // Older official CLIs omit desktop settings from the merged config. The raw user
            // layer contains both the TOML value and the version required for a guarded write.
            var layers = JsonValue.Get(result, "layers") as object[];
            if (layers != null && userConfigPath != null)
            {
                foreach (object item in layers)
                {
                    var layer = JsonValue.AsObject(item);
                    var name = JsonValue.AsObject(JsonValue.Get(layer, "name"));
                    if (JsonValue.Get(name, "type") as string != "user" || JsonValue.Get(name, "profile") != null ||
                        !string.Equals(JsonValue.Get(name, "file") as string, userConfigPath, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var config = JsonValue.AsObject(JsonValue.Get(layer, "config"));
                    string version = JsonValue.Get(layer, "version") as string;
                    if (config == null || string.IsNullOrWhiteSpace(version) || JsonValue.Get(layer, "disabledReason") != null)
                        break;
                    object rawDesktop = JsonValue.Get(config, "desktop");
                    var desktop = JsonValue.AsObject(rawDesktop);
                    object value = JsonValue.Get(desktop, "selected-avatar-id");
                    if ((rawDesktop != null && desktop == null) || (value != null && !(value is string)))
                        break;
                    return new DesktopPetConfig(userConfigPath, version, (string)value);
                }
            }
            throw new InvalidOperationException("Codex 未返回可用的用户宠物配置。");
        }

        public DesktopPetConfig WriteDesktopPetSelection(DesktopPetConfig expected, string selection)
        {
            if (expected == null || userConfigPath == null ||
                !string.Equals(expected.FilePath, userConfigPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("宠物配置不属于当前 Codex 目录。");
            var result = Call("config/value/write", new Dictionary<string, object>
            {
                { "keyPath", "desktop.selected-avatar-id" }, { "value", selection }, { "mergeStrategy", "replace" },
                { "filePath", userConfigPath }, { "expectedVersion", expected.Version }
            }, TimeSpan.FromSeconds(8));
            string version = JsonValue.Get(result, "version") as string;
            string status = JsonValue.Get(result, "status") as string;
            if ((status != "ok" && status != "okOverridden") || string.IsNullOrWhiteSpace(version) ||
                !string.Equals(JsonValue.Get(result, "filePath") as string, userConfigPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Codex 未确认宠物配置写入结果。");
            return new DesktopPetConfig(userConfigPath, version, selection);
        }

        private Dictionary<string, object> Call(
            string method,
            object parameters,
            TimeSpan timeout)
        {
            ThrowIfDisposed();
            long id = Interlocked.Increment(ref nextRequestId);
            PendingRequest request;
            lock (pendingGate)
            {
                if (closedSignaled != 0)
                    throw new IOException("The Codex app-server connection closed.");
                request = new PendingRequest();
                pending.Add(id, request);
            }

            Dictionary<string, object> message = new Dictionary<string, object>
            {
                { "id", id },
                { "method", method }
            };
            if (parameters != null)
            {
                message.Add("params", parameters);
            }

            try
            {
                Send(message);
                if (!request.Completed.Wait(timeout))
                {
                    throw new TimeoutException(
                        string.Format("Codex request '{0}' timed out.", method));
                }

                if (request.Error != null)
                {
                    string description = string.Format("Codex request '{0}' failed: {1}", method, DescribeRpcError(request.Error));
                    if (JsonValue.GetInt32(request.Error, "code") == -32602)
                        throw new InvalidParamsException(description);
                    throw new InvalidOperationException(description);
                }

                return request.Result ?? new Dictionary<string, object>();
            }
            finally
            {
                lock (pendingGate)
                {
                    pending.Remove(id);
                }
                request.Dispose();
            }
        }

        private void Send(IDictionary<string, object> message)
        {
            string line = writeSerializer.Serialize(message);
            lock (writeGate)
            {
                if (input == null || SafeHasExited(process))
                {
                    throw new IOException("The Codex app-server input stream is closed.");
                }

                input.WriteLine(line);
                input.Flush();
            }
        }

        private void ReadOutputLoop()
        {
            try
            {
                StreamReader reader = process.StandardOutput;
                var buffer = new StringBuilder(512, MaximumMessageLength);
                string line;
                while ((line = ReadBoundedLine(reader, buffer)) != null)
                {
                    // Reuse the common small buffer, but do not pin large config
                    // responses for the lifetime of an idle monitoring process.
                    if (buffer.Capacity > 16384) buffer = new StringBuilder(512, MaximumMessageLength);
                    else buffer.Clear();
                    if (line.Length == 0)
                    {
                        continue;
                    }

                    try
                    {
                        HandleMessage(readSerializer.DeserializeObject(line));
                        malformedMessageCount = 0;
                    }
                    catch (ArgumentException)
                    {
                        malformedMessageCount++;
                    }
                    catch (InvalidOperationException)
                    {
                        malformedMessageCount++;
                    }

                    if (malformedMessageCount >= 3)
                    {
                        throw new InvalidDataException(
                            "Codex app-server returned repeated malformed messages.");
                    }
                }
            }
            catch (Exception error)
            {
                FailPending(error);
            }
            finally
            {
                // Process exit can precede the last buffered reply. Signal closure after stdout drains.
                SignalClosed();
            }
        }

        private void HandleMessage(object rawMessage)
        {
            IDictionary<string, object> message = JsonValue.AsObject(rawMessage);
            if (message == null)
            {
                throw new InvalidDataException("Expected a JSON object.");
            }

            object rawId = JsonValue.Get(message, "id");
            object rawMethod = JsonValue.Get(message, "method");
            object rawResult = JsonValue.Get(message, "result");
            object rawError = JsonValue.Get(message, "error");

            if (rawId != null && rawMethod == null)
            {
                long id;
                if (!long.TryParse(Convert.ToString(rawId), out id))
                {
                    return;
                }

                PendingRequest request;
                lock (pendingGate)
                {
                    if (!pending.TryGetValue(id, out request))
                    {
                        return;
                    }

                    pending.Remove(id);
                    request.Result =
                        JsonValue.AsObject(rawResult) as Dictionary<string, object>;
                    if (request.Result == null && rawResult != null)
                    {
                        IDictionary<string, object> resultObject =
                            JsonValue.AsObject(rawResult);
                        if (resultObject != null)
                        {
                            request.Result =
                                new Dictionary<string, object>(resultObject);
                        }
                    }
                    request.Error = JsonValue.AsObject(rawError);
                    request.Completed.Set();
                }
                return;
            }

            string method = Convert.ToString(rawMethod);
            if (string.Equals(
                method,
                "account/rateLimits/updated",
                StringComparison.Ordinal))
            {
                EventHandler handler = RateLimitsUpdated;
                if (handler != null)
                {
                    handler(this, EventArgs.Empty);
                }
            }
        }

        private void DrainErrorLoop()
        {
            try
            {
                StreamReader reader = process.StandardError;
                char[] buffer = new char[ErrorDrainBufferLength];
                while (reader.Read(buffer, 0, buffer.Length) > 0)
                {
                    // Discard bounded chunks. Stderr can contain environment details.
                }
            }
            catch (Exception)
            {
                // Connection health is determined by stdout.
            }
        }

        private static string ReadBoundedLine(StreamReader reader, StringBuilder line)
        {
            while (true)
            {
                int value = reader.Read();
                if (value < 0)
                {
                    return line.Length == 0 ? null : line.ToString();
                }

                char character = (char)value;
                if (character == '\r')
                {
                    if (reader.Peek() == '\n')
                    {
                        reader.Read();
                    }
                    return line.ToString();
                }
                if (character == '\n')
                {
                    return line.ToString();
                }

                if (line.Length >= MaximumMessageLength)
                {
                    throw new InvalidDataException(
                        "Codex app-server returned an oversized message.");
                }

                line.Append(character);
            }
        }

        private static string DescribeRpcError(IDictionary<string, object> error)
        {
            if (error == null)
            {
                return "unknown error";
            }

            string code = JsonValue.GetString(error, "code");
            string message = JsonValue.GetString(error, "message");
            if (string.IsNullOrWhiteSpace(code))
            {
                return message ?? "unknown error";
            }

            return string.IsNullOrWhiteSpace(message)
                ? code
                : code + " — " + message;
        }

        private void SignalClosed()
        {
            lock (pendingGate)
            {
                if (closedSignaled != 0) return;
                closedSignaled = 1;
                closedEvent.Set();
                FailPending(new IOException("The Codex app-server connection closed."));
            }
            EventHandler handler = ConnectionClosed;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        private void FailPending(Exception error)
        {
            lock (pendingGate)
            {
                foreach (PendingRequest request in pending.Values)
                {
                    request.Error = new Dictionary<string, object>
                    {
                        { "message", error.Message }
                    };
                    request.Completed.Set();
                }
            }
        }

        private static bool SafeHasExited(Process candidate)
        {
            if (candidate == null)
            {
                return true;
            }

            try
            {
                return candidate.HasExited;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }

        public void RequestStop()
        {
            if (Interlocked.Exchange(ref stopRequested, 1) != 0)
            {
                return;
            }

            SignalClosed();
            DisposeProcess();
        }

        // The worker owns process creation and disposal. Other threads only wake its RPC.
        public void InterruptQueries()
        {
            SignalClosed();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposeState, 1) != 0)
            {
                return;
            }

            RequestStop();
            bool outputStopped = true;
            bool errorStopped = true;
            if (outputThread != null && outputThread != Thread.CurrentThread)
            {
                outputStopped = outputThread.Join(3000);
            }
            if (errorThread != null && errorThread != Thread.CurrentThread)
            {
                errorStopped = errorThread.Join(3000);
            }
            if (outputStopped && errorStopped)
            {
                closedEvent.Close();
            }
        }

        private void DisposeProcess()
        {
            initialized = false;

            try
            {
                if (input != null)
                {
                    input.Close();
                }
            }
            catch (Exception)
            {
            }

            Process candidate = process;
            process = null;
            input = null;

            if (candidate != null)
            {
                try
                {
                    if (!candidate.HasExited)
                    {
                        if (!candidate.WaitForExit(750))
                        {
                            candidate.Kill();
                            candidate.WaitForExit(2000);
                        }
                    }
                }
                catch (Exception)
                {
                }
                finally
                {
                    candidate.Dispose();
                }
            }
        }

        private void ThrowIfDisposed()
        {
            if (Interlocked.CompareExchange(ref disposeState, 0, 0) != 0 ||
                Interlocked.CompareExchange(ref stopRequested, 0, 0) != 0)
            {
                throw new ObjectDisposedException(GetType().FullName);
            }
        }

        private static JavaScriptSerializer CreateSerializer()
        {
            JavaScriptSerializer serializer = new JavaScriptSerializer();
            serializer.MaxJsonLength = MaximumMessageLength;
            serializer.RecursionLimit = 64;
            return serializer;
        }

        private sealed class InvalidParamsException : InvalidOperationException
        {
            public InvalidParamsException(string message) : base(message) { }
        }

        private sealed class PendingRequest : IDisposable
        {
            public PendingRequest()
            {
                Completed = new ManualResetEventSlim(false);
            }

            public ManualResetEventSlim Completed { get; private set; }
            public Dictionary<string, object> Result { get; set; }
            public IDictionary<string, object> Error { get; set; }

            public void Dispose()
            {
                Completed.Dispose();
            }
        }
    }
}
