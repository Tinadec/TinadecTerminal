using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TinadecTerminal.Tools;

public sealed record PtyStartRequest(
    string Executable,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    int Columns = 120,
    int Rows = 30,
    IReadOnlyDictionary<string, string?>? EnvironmentOverrides = null);

public sealed record PtyReadSnapshot(
    string SessionId,
    string Output,
    bool Truncated,
    bool HasExited,
    int? ExitCode);

/// <summary>
/// Cross-platform native PTY session manager (Windows ConPTY + Linux/macOS POSIX PTY) with
/// zero third-party dependencies, NativeAOT compatibility, bounded output ring buffers,
/// secret environment stripping, and concurrency caps.
/// Shared by SandboxedToolHost (`pty_*` tools) and Layer 0 ACP (`terminal/*` callbacks).
/// </summary>
public sealed class PtySessionManager : IDisposable
{
    public const int MaxConcurrentSessions = 16;
    public const int MaxRingBufferChars = 131_072;

    private static readonly string[] SensitiveEnvPrefixes =
    [
        "TINADEC_NODE_TOKEN",
        "DENV_NODE_TOKEN",
        "TINADEC_HOST_CONTROL",
        "TINADEC_DENV_TOKEN",
        "TINADEC_SECRET"
    ];

    private readonly ConcurrentDictionary<string, ManagedPtySession> _sessions = new(StringComparer.Ordinal);
    private int _disposed;

    public static bool IsNativePtySupported =>
        OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    public IReadOnlyCollection<string> ActiveSessionIds => _sessions.Keys.ToArray();

    public (string SessionId, int ProcessId) StartSession(PtyStartRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(PtySessionManager));
        if (string.IsNullOrWhiteSpace(request.Executable) || request.Executable.Contains('\0'))
            throw new ArgumentException("Executable must be a non-empty string without NUL bytes.", nameof(request));
        foreach (var arg in request.Arguments)
        {
            if (arg.Contains('\0'))
                throw new ArgumentException("Arguments must not contain NUL bytes.", nameof(request));
        }
        if (!Directory.Exists(request.WorkingDirectory))
            throw new DirectoryNotFoundException($"Working directory '{request.WorkingDirectory}' does not exist.");

        PruneStaleIfFull();
        if (_sessions.Count >= MaxConcurrentSessions)
            throw new InvalidOperationException($"Maximum concurrent PTY sessions ({MaxConcurrentSessions}) reached.");

        var cols = Math.Clamp(request.Columns, 2, short.MaxValue);
        var rows = Math.Clamp(request.Rows, 2, short.MaxValue);
        var sanitizedEnv = BuildSanitizedEnvironment(request.EnvironmentOverrides);

        INativePtyHandle handle = OperatingSystem.IsWindows()
            ? WinConPtyHandle.Start(request.Executable, request.Arguments, request.WorkingDirectory, sanitizedEnv, cols, rows)
            : (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                ? PosixPtyHandle.Start(request.Executable, request.Arguments, request.WorkingDirectory, sanitizedEnv, cols, rows)
                : throw new PlatformNotSupportedException("Native PTY is only supported on Windows, Linux, and macOS.");

        var sessionId = $"pty_{Guid.NewGuid():N}"[..16];
        var managed = new ManagedPtySession(sessionId, handle);
        _sessions[sessionId] = managed;
        return (sessionId, handle.ProcessId);
    }

    public async Task WriteAsync(string sessionId, string input, CancellationToken cancellationToken = default)
    {
        var session = GetSessionOrThrow(sessionId);
        await session.WriteAsync(input, cancellationToken).ConfigureAwait(false);
    }

    public PtyReadSnapshot Read(string sessionId, bool consumeUnread = true)
    {
        var session = GetSessionOrThrow(sessionId);
        return session.ReadSnapshot(consumeUnread);
    }

    public async Task<PtyReadSnapshot> WaitAndReadAsync(string sessionId, TimeSpan waitDuration, bool consumeUnread = true, CancellationToken cancellationToken = default)
    {
        var session = GetSessionOrThrow(sessionId);
        // A fast process can exit before the reader runs. Its final bytes still
        // belong to this read, within the caller's original wait budget.
        if (waitDuration > TimeSpan.Zero && !session.OutputDrained.IsCompleted)
        {
            await Task.WhenAny(session.OutputDrained, Task.Delay(waitDuration, cancellationToken)).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        return session.ReadSnapshot(consumeUnread);
    }

    public async Task<int> WaitForExitAsync(string sessionId, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var session = GetSessionOrThrow(sessionId);
        return await session.WaitForExitAsync(timeout, cancellationToken).ConfigureAwait(false);
    }

    public void Resize(string sessionId, int columns, int rows)
    {
        var session = GetSessionOrThrow(sessionId);
        session.Resize(Math.Clamp(columns, 2, short.MaxValue), Math.Clamp(rows, 2, short.MaxValue));
    }

    public bool KillAndRelease(string sessionId)
    {
        if (_sessions.TryRemove(sessionId, out var session))
        {
            session.Dispose();
            return true;
        }
        return false;
    }

    public void KillOnly(string sessionId)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
            session.Kill();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        foreach (var (_, session) in _sessions)
            session.Dispose();
        _sessions.Clear();
    }

    private ManagedPtySession GetSessionOrThrow(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId, out var session))
            throw new KeyNotFoundException($"PTY session '{sessionId}' was not found.");
        return session;
    }

    private void PruneStaleIfFull()
    {
        if (_sessions.Count < MaxConcurrentSessions) return;
        var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(2);
        foreach (var (id, sess) in _sessions)
        {
            if (sess.HasExited && sess.LastActivityUtc < cutoff)
            {
                if (_sessions.TryRemove(id, out var removed))
                    removed.Dispose();
            }
        }
    }

    private static Dictionary<string, string> BuildSanitizedEnvironment(IReadOnlyDictionary<string, string?>? overrides)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var env = new Dictionary<string, string>(cmp);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is not string k || entry.Value is not string v) continue;
            if (SensitiveEnvPrefixes.Any(p => k.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                continue;
            env[k] = v;
        }

        if (!env.ContainsKey("TERM"))
            env["TERM"] = "xterm-256color";

        if (overrides is not null)
        {
            foreach (var (k, v) in overrides)
            {
                if (v is null) env.Remove(k);
                else env[k] = v;
            }
        }

        return env;
    }

    private interface INativePtyHandle : IDisposable
    {
        int ProcessId { get; }
        Stream Output { get; }
        Stream Input { get; }
        bool HasExited { get; }
        int ExitCode { get; }
        void Resize(int columns, int rows);
        bool WaitForExit(TimeSpan timeout);
        void Kill();
    }

    internal static async Task ReadOutputAsync(Stream output, Action<char[], int> append)
    {
        var bytes = new byte[4096];
        var decoder = Encoding.UTF8.GetDecoder();
        // A four-byte scalar split across reads can produce two chars from one new byte.
        var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        while (true)
        {
            int n;
            try
            {
                n = await output.ReadAsync(bytes.AsMemory()).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // A closed PTY may report EIO rather than EOF.
                n = 0;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            var count = decoder.GetChars(bytes, 0, n, chars, 0, flush: n == 0);
            if (count != 0) append(chars, count);
            if (n == 0) return;
        }
    }

    internal static void AppendBounded(StringBuilder sb, ReadOnlySpan<char> text, ref bool truncated)
    {
        var overflow = sb.Length + text.Length - MaxRingBufferChars;
        if (overflow > 0)
        {
            truncated = true;
            if (overflow < sb.Length)
            {
                if (char.IsLowSurrogate(sb[overflow])) overflow++;
                sb.Remove(0, overflow);
            }
            else
            {
                sb.Clear();
                text = text[^MaxRingBufferChars..];
                if (char.IsLowSurrogate(text[0])) text = text[1..];
            }
        }
        sb.Append(text);
    }

    private sealed class ManagedPtySession : IDisposable
    {
        private readonly string _sessionId;
        private readonly INativePtyHandle _handle;
        private readonly StringBuilder _allOutput = new();
        private readonly StringBuilder _unreadOutput = new();
        private readonly object _lock = new();
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private bool _truncated;
        private int _disposed;

        public ManagedPtySession(string sessionId, INativePtyHandle handle)
        {
            _sessionId = sessionId;
            _handle = handle;
            LastActivityUtc = DateTimeOffset.UtcNow;
            OutputDrained = Task.Run(() => ReadOutputAsync(handle.Output, AppendOutput));
        }

        public Task OutputDrained { get; }
        public DateTimeOffset LastActivityUtc { get; private set; }
        public bool HasExited => _handle.HasExited;

        private void AppendOutput(char[] chars, int count)
        {
            var text = chars.AsSpan(0, count);
            lock (_lock)
            {
                LastActivityUtc = DateTimeOffset.UtcNow;
                AppendBounded(_allOutput, text, ref _truncated);
                AppendBounded(_unreadOutput, text, ref _truncated);
            }
        }

        public async Task WriteAsync(string input, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(input);
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                LastActivityUtc = DateTimeOffset.UtcNow;
                await _handle.Input.WriteAsync(bytes, ct).ConfigureAwait(false);
                await _handle.Input.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public PtyReadSnapshot ReadSnapshot(bool consumeUnread)
        {
            lock (_lock)
            {
                var exited = _handle.HasExited;
                int? code = exited ? _handle.ExitCode : null;
                string text;
                if (consumeUnread)
                {
                    text = _unreadOutput.ToString();
                    _unreadOutput.Clear();
                }
                else
                {
                    text = _allOutput.ToString();
                }
                return new PtyReadSnapshot(_sessionId, text, _truncated, exited, code);
            }
        }

        public async Task<int> WaitForExitAsync(TimeSpan? timeout, CancellationToken ct)
        {
            var deadline = timeout.HasValue ? DateTime.UtcNow + timeout.Value : DateTime.MaxValue;
            while (!ct.IsCancellationRequested)
            {
                if (_handle.HasExited)
                    return _handle.ExitCode;
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException($"PTY session '{_sessionId}' did not exit before timeout.");
                await Task.Delay(25, ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            return _handle.ExitCode;
        }

        public void Resize(int cols, int rows) => _handle.Resize(cols, rows);
        public void Kill() => _handle.Kill();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try { _handle.Kill(); } catch { }
            try { _handle.Dispose(); } catch { }
            _writeLock.Dispose();
        }
    }

    // ─── Windows ConPTY native implementation ────────────────────────────────

    private sealed class WinConPtyHandle : INativePtyHandle
    {
        private const uint ExtendedStartupInfoPresent = 0x0008_0000;
        private const uint CreateUnicodeEnvironment = 0x0000_0400;
        private const uint StartfUseStdHandles = 0x0000_0100;
        private const uint WaitObject0 = 0x0000_0000;
        private const nuint ProcThreadAttributePseudoConsole = 0x0002_0016;

        private readonly SafeProcessHandle _processHandle;
        private readonly IntPtr _pseudoConsole;
        private readonly FileStream _output;
        private readonly FileStream _input;
        private int _disposed;

        private WinConPtyHandle(SafeProcessHandle processHandle, IntPtr pseudoConsole, FileStream output, FileStream input, int processId)
        {
            _processHandle = processHandle;
            _pseudoConsole = pseudoConsole;
            _output = output;
            _input = input;
            ProcessId = processId;
        }

        public int ProcessId { get; }
        public Stream Output => _output;
        public Stream Input => _input;
        public bool HasExited => WaitForSingleObject(_processHandle, 0) == WaitObject0;

        public int ExitCode
        {
            get
            {
                if (!GetExitCodeProcess(_processHandle, out var code))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "GetExitCodeProcess failed");
                return (int)code;
            }
        }

        public void Resize(int columns, int rows)
        {
            var hr = ResizePseudoConsole(_pseudoConsole, new COORD((short)columns, (short)rows));
            if (hr != 0)
                throw new Win32Exception(hr, $"ResizePseudoConsole({columns}x{rows}) failed");
        }

        public bool WaitForExit(TimeSpan timeout)
        {
            var ms = (uint)Math.Clamp(timeout.TotalMilliseconds, 0, uint.MaxValue - 1);
            return WaitForSingleObject(_processHandle, ms) == WaitObject0;
        }

        public void Kill()
        {
            if (!HasExited)
                _ = TerminateProcess(_processHandle, 1);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { Kill(); } catch { }
            try { _input.Dispose(); } catch { }
            try { _output.Dispose(); } catch { }
            if (_pseudoConsole != IntPtr.Zero)
                ClosePseudoConsole(_pseudoConsole);
            _processHandle.Dispose();
        }

        public static WinConPtyHandle Start(
            string executable,
            IReadOnlyList<string> args,
            string workingDirectory,
            Dictionary<string, string> env,
            int columns,
            int rows)
        {
            if (!CreatePipe(out var inRead, out var inWrite, IntPtr.Zero, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe (input) failed");
            if (!CreatePipe(out var outRead, out var outWrite, IntPtr.Zero, 0))
            {
                inRead.Dispose();
                inWrite.Dispose();
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe (output) failed");
            }

            IntPtr hPC = IntPtr.Zero;
            IntPtr attrList = IntPtr.Zero;
            IntPtr envBlock = IntPtr.Zero;
            try
            {
                var hr = CreatePseudoConsole(new COORD((short)columns, (short)rows), inRead, outWrite, 0, out hPC);
                if (hr != 0)
                    throw new Win32Exception(hr, "CreatePseudoConsole failed");

                // PseudoConsole now owns duplicates of inRead/outWrite.
                inRead.Dispose();
                outWrite.Dispose();

                nuint attrSize = 0;
                InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attrSize);
                attrList = Marshal.AllocHGlobal((nint)attrSize);
                if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref attrSize))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "InitializeProcThreadAttributeList failed");

                if (!UpdateProcThreadAttribute(attrList, 0, ProcThreadAttributePseudoConsole, hPC, (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "UpdateProcThreadAttribute failed");

                var startupInfo = new STARTUPINFOEX();
                startupInfo.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();
                startupInfo.StartupInfo.dwFlags = StartfUseStdHandles;
                startupInfo.lpAttributeList = attrList;

                var cmdLine = BuildWin32CommandLine(executable, args);
                envBlock = BuildUnicodeEnvBlock(env);

                if (!CreateProcessW(
                    null,
                    new StringBuilder(cmdLine),
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    ExtendedStartupInfoPresent | CreateUnicodeEnvironment,
                    envBlock,
                    workingDirectory,
                    ref startupInfo,
                    out var procInfo))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateProcessW('{executable}') failed");
                }

                _ = CloseHandle(procInfo.hThread);
                var procHandle = new SafeProcessHandle(procInfo.hProcess, ownsHandle: true);
                var outputStream = new FileStream(outRead, FileAccess.Read, 4096, isAsync: false);
                var inputStream = new FileStream(inWrite, FileAccess.Write, 4096, isAsync: false);
                var res = new WinConPtyHandle(procHandle, hPC, outputStream, inputStream, (int)procInfo.dwProcessId);
                hPC = IntPtr.Zero; // ownership transferred
                return res;
            }
            catch
            {
                if (hPC != IntPtr.Zero) ClosePseudoConsole(hPC);
                inRead.Dispose();
                inWrite.Dispose();
                outRead.Dispose();
                outWrite.Dispose();
                throw;
            }
            finally
            {
                if (attrList != IntPtr.Zero)
                {
                    DeleteProcThreadAttributeList(attrList);
                    Marshal.FreeHGlobal(attrList);
                }
                if (envBlock != IntPtr.Zero)
                    Marshal.FreeHGlobal(envBlock);
            }
        }

        private static IntPtr BuildUnicodeEnvBlock(Dictionary<string, string> env)
        {
            var sb = new StringBuilder();
            foreach (var (k, v) in env.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                sb.Append(k).Append('=').Append(v).Append('\0');
            }
            sb.Append('\0');
            var bytes = Encoding.Unicode.GetBytes(sb.ToString());
            var ptr = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            return ptr;
        }

        private static string BuildWin32CommandLine(string executable, IReadOnlyList<string> args)
        {
            var sb = new StringBuilder();
            AppendWin32Arg(sb, executable);
            foreach (var arg in args)
            {
                sb.Append(' ');
                AppendWin32Arg(sb, arg);
            }
            return sb.ToString();
        }

        private static void AppendWin32Arg(StringBuilder sb, string arg)
        {
            if (arg.Length > 0 && !arg.Any(c => c is ' ' or '\t' or '\n' or '\v' or '"'))
            {
                sb.Append(arg);
                return;
            }
            sb.Append('"');
            var backslashes = 0;
            foreach (var c in arg)
            {
                if (c == '\\')
                {
                    backslashes++;
                }
                else if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1).Append('"');
                    backslashes = 0;
                }
                else
                {
                    if (backslashes > 0)
                    {
                        sb.Append('\\', backslashes);
                        backslashes = 0;
                    }
                    sb.Append(c);
                }
            }
            if (backslashes > 0)
                sb.Append('\\', backslashes * 2);
            sb.Append('"');
        }

        [StructLayout(LayoutKind.Sequential)]
        private readonly struct COORD(short x, short y)
        {
            public readonly short X = x;
            public readonly short Y = y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct STARTUPINFO
        {
            public int cb;
            public IntPtr lpReserved;
            public IntPtr lpDesktop;
            public IntPtr lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute;
            public uint dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct STARTUPINFOEX
        {
            public STARTUPINFO StartupInfo;
            public IntPtr lpAttributeList;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public uint dwProcessId;
            public uint dwThreadId;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, IntPtr lpPipeAttributes, int nSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int CreatePseudoConsole(COORD size, SafeFileHandle hInput, SafeFileHandle hOutput, uint dwFlags, out IntPtr phPC);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int ResizePseudoConsole(IntPtr hPC, COORD size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern void ClosePseudoConsole(IntPtr hPC);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref nuint lpSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, nuint attribute, IntPtr lpValue, nuint cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcessW(
            string? lpApplicationName,
            StringBuilder lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string? lpCurrentDirectory,
            ref STARTUPINFOEX lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(SafeHandle hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeProcess(SafeHandle hProcess, out uint lpExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(SafeHandle hProcess, uint uExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);
    }

    // ─── POSIX (Linux / macOS) native PTY implementation ─────────────────────

    private sealed class PosixPtyHandle : INativePtyHandle
    {
        private const int O_RDWR = 2;
        private const int WNOHANG = 1;
        private const int SIGKILL = 9;
        private const int SIGTERM = 15;
        private static int O_NOCTTY => OperatingSystem.IsMacOS() ? 0x20000 : 0x100;
        private static ulong TIOCSWINSZ => OperatingSystem.IsMacOS() ? 0x80087467UL : 0x5414UL;

        private readonly SafeFileHandle _masterHandle;
        private readonly FileStream _output;
        private readonly FileStream _input;
        private readonly object _waitLock = new();
        private bool _exited;
        private int _exitCode;
        private int _disposed;

        private PosixPtyHandle(SafeFileHandle masterHandle, FileStream output, FileStream input, int pid)
        {
            _masterHandle = masterHandle;
            _output = output;
            _input = input;
            ProcessId = pid;
        }

        public int ProcessId { get; }
        public Stream Output => _output;
        public Stream Input => _input;

        public bool HasExited
        {
            get { lock (_waitLock) { return _exited || PollExitLocked(); } }
        }

        public int ExitCode
        {
            get
            {
                lock (_waitLock)
                {
                    if (!_exited && !PollExitLocked())
                        throw new InvalidOperationException("PTY process has not exited yet.");
                    return _exitCode;
                }
            }
        }

        public void Resize(int columns, int rows)
        {
            var ws = new WinSize { ws_row = (ushort)rows, ws_col = (ushort)columns };
            var fd = (int)_masterHandle.DangerousGetHandle();
            if (ioctl_posix(fd, TIOCSWINSZ, ref ws) != 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "ioctl(TIOCSWINSZ) failed");
        }

        public bool WaitForExit(TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + (timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout);
            while (true)
            {
                lock (_waitLock) { if (_exited || PollExitLocked()) return true; }
                var rem = deadline - DateTime.UtcNow;
                if (rem <= TimeSpan.Zero) return false;
                Thread.Sleep(rem < TimeSpan.FromMilliseconds(20) ? rem : TimeSpan.FromMilliseconds(20));
            }
        }

        public void Kill()
        {
            lock (_waitLock)
            {
                if (_exited) return;
                _ = kill_posix(ProcessId, SIGTERM);
                _ = kill_posix(ProcessId, SIGKILL);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { Kill(); } catch { }
            try { _input.Dispose(); } catch { }
            try { _output.Dispose(); } catch { }
            try { _masterHandle.Dispose(); } catch { }
        }

        private bool PollExitLocked()
        {
            var rc = waitpid_posix(ProcessId, out var status, WNOHANG);
            if (rc == ProcessId)
            {
                _exited = true;
                var sig = status & 0x7f;
                _exitCode = sig == 0 ? (status >> 8) & 0xff : 128 + sig;
                return true;
            }
            if (rc < 0)
            {
                _exited = true;
                _exitCode = -1;
                return true;
            }
            return false;
        }

        public static PosixPtyHandle Start(
            string executable,
            IReadOnlyList<string> args,
            string workingDirectory,
            Dictionary<string, string> env,
            int columns,
            int rows)
        {
            var masterFd = posix_openpt(O_RDWR | O_NOCTTY);
            if (masterFd < 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), "posix_openpt failed");
            var slaveFd = -1;
            try
            {
                if (grantpt(masterFd) != 0 || unlockpt(masterFd) != 0)
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "grantpt/unlockpt failed");
                var slavePtr = ptsname(masterFd);
                var slavePath = Marshal.PtrToStringUTF8(slavePtr) ?? throw new InvalidOperationException("ptsname failed");
                slaveFd = open_posix(slavePath, O_RDWR | O_NOCTTY, 0);
                if (slaveFd < 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), "open(slave) failed");

                var ws = new WinSize { ws_row = (ushort)rows, ws_col = (ushort)columns };
                _ = ioctl_posix(masterFd, TIOCSWINSZ, ref ws);

                var argv = new List<string> { "/bin/sh", "-c", "cd -- \"$1\" && shift && exec \"$@\"", "--", workingDirectory, executable };
                argv.AddRange(args);
                var envList = env.Select(kv => $"{kv.Key}={kv.Value}").ToList();

                var actions = Marshal.AllocHGlobal(128);
                var argvPtr = AllocUtf8Array(argv, out var argvAllocs);
                var envPtr = AllocUtf8Array(envList, out var envAllocs);
                int pid;
                try
                {
                    if (posix_spawn_file_actions_init(actions) != 0)
                        throw new Win32Exception(Marshal.GetLastPInvokeError(), "posix_spawn_file_actions_init failed");
                    try
                    {
                        _ = posix_spawn_file_actions_adddup2(actions, slaveFd, 0);
                        _ = posix_spawn_file_actions_adddup2(actions, slaveFd, 1);
                        _ = posix_spawn_file_actions_adddup2(actions, slaveFd, 2);
                        _ = posix_spawn_file_actions_addclose(actions, masterFd);
                        _ = posix_spawn_file_actions_addclose(actions, slaveFd);
                        var rc = posix_spawn(out pid, "/bin/sh", actions, IntPtr.Zero, argvPtr, envPtr);
                        if (rc != 0) throw new Win32Exception(rc, $"posix_spawn('{executable}') failed");
                    }
                    finally
                    {
                        _ = posix_spawn_file_actions_destroy(actions);
                    }
                }
                finally
                {
                    FreeUtf8Array(argvPtr, argvAllocs);
                    FreeUtf8Array(envPtr, envAllocs);
                    Marshal.FreeHGlobal(actions);
                }

                _ = close_posix(slaveFd);
                slaveFd = -1;

                var masterHandle = new SafeFileHandle((IntPtr)masterFd, ownsHandle: true);
                masterFd = -1;
                var dupFd = dup_posix((int)masterHandle.DangerousGetHandle());
                if (dupFd < 0)
                {
                    masterHandle.Dispose();
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "dup failed");
                }
                var writeHandle = new SafeFileHandle((IntPtr)dupFd, ownsHandle: true);
                return new PosixPtyHandle(
                    masterHandle,
                    new FileStream(masterHandle, FileAccess.Read, 4096, isAsync: false),
                    new FileStream(writeHandle, FileAccess.Write, 4096, isAsync: false),
                    pid);
            }
            catch
            {
                if (slaveFd >= 0) _ = close_posix(slaveFd);
                if (masterFd >= 0) _ = close_posix(masterFd);
                throw;
            }
        }

        private static IntPtr AllocUtf8Array(IReadOnlyList<string> items, out List<IntPtr> allocs)
        {
            allocs = new List<IntPtr>(items.Count);
            var arr = Marshal.AllocHGlobal((items.Count + 1) * IntPtr.Size);
            for (var i = 0; i < items.Count; i++)
            {
                var bytes = Encoding.UTF8.GetBytes(items[i]);
                var p = Marshal.AllocHGlobal(bytes.Length + 1);
                Marshal.Copy(bytes, 0, p, bytes.Length);
                Marshal.WriteByte(p, bytes.Length, 0);
                allocs.Add(p);
                Marshal.WriteIntPtr(arr, i * IntPtr.Size, p);
            }
            Marshal.WriteIntPtr(arr, items.Count * IntPtr.Size, IntPtr.Zero);
            return arr;
        }

        private static void FreeUtf8Array(IntPtr arr, List<IntPtr> allocs)
        {
            foreach (var p in allocs) Marshal.FreeHGlobal(p);
            Marshal.FreeHGlobal(arr);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WinSize { public ushort ws_row, ws_col, ws_xpixel, ws_ypixel; }

        [DllImport("libc", SetLastError = true)] private static extern int posix_openpt(int flags);
        [DllImport("libc", SetLastError = true)] private static extern int grantpt(int fd);
        [DllImport("libc", SetLastError = true)] private static extern int unlockpt(int fd);
        [DllImport("libc", SetLastError = true)] private static extern IntPtr ptsname(int fd);
        [DllImport("libc", EntryPoint = "open", SetLastError = true)] private static extern int open_posix([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, int mode);
        [DllImport("libc", EntryPoint = "close", SetLastError = true)] private static extern int close_posix(int fd);
        [DllImport("libc", EntryPoint = "dup", SetLastError = true)] private static extern int dup_posix(int fd);
        [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)] private static extern int ioctl_posix(int fd, ulong req, ref WinSize ws);
        [DllImport("libc", EntryPoint = "waitpid", SetLastError = true)] private static extern int waitpid_posix(int pid, out int status, int options);
        [DllImport("libc", EntryPoint = "kill", SetLastError = true)] private static extern int kill_posix(int pid, int sig);
        [DllImport("libc", SetLastError = true)] private static extern int posix_spawn_file_actions_init(IntPtr actions);
        [DllImport("libc", SetLastError = true)] private static extern int posix_spawn_file_actions_destroy(IntPtr actions);
        [DllImport("libc", SetLastError = true)] private static extern int posix_spawn_file_actions_adddup2(IntPtr actions, int fd, int newFd);
        [DllImport("libc", SetLastError = true)] private static extern int posix_spawn_file_actions_addclose(IntPtr actions, int fd);
        [DllImport("libc", SetLastError = true)] private static extern int posix_spawn(out int pid, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr actions, IntPtr attr, IntPtr argv, IntPtr envp);
    }
}
